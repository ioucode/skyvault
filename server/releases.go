package main

import (
	"bufio"
	"context"
	"crypto/sha256"
	"encoding/hex"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"log"
	"net/http"
	"os"
	"regexp"
	"sort"
	"strconv"
	"strings"
	"time"
)

// 客户端更新由本服务分发:CI 打 tag 后只在 GitHub 建 Release(附 SkyVault.exe 与 SkyVault.exe.sha256),
// 本服务定时拉取新版本,下载时边收边算 SHA-256,必须同时对上 GitHub 登记的资产摘要与 .sha256 文件才入库,
// 再转存到 R2;客户端从 /api/update/* 获取版本信息与下载地址,下载后按服务器给出的 SHA-256 与大小校验。
// 这样 CI 不需要穿过 Cloudflare 往回推,R2 凭据也只留在服务器上。

const (
	maxReleaseSize  = 300 << 20
	minReleaseSize  = 1 << 20
	releaseExeName  = "SkyVault.exe"
	releaseHashName = "SkyVault.exe.sha256"
)

var releaseVersion = regexp.MustCompile(`^[0-9]{1,4}\.[0-9]{1,4}\.[0-9]{1,6}$`)

// semverLess 按数字比较 a.b.c。
func semverLess(a, b string) bool {
	pa, pb := strings.Split(a, "."), strings.Split(b, ".")
	for i := 0; i < 3; i++ {
		x, _ := strconv.Atoi(pa[i])
		y, _ := strconv.Atoi(pb[i])
		if x != y {
			return x < y
		}
	}
	return false
}

func (s *Server) latestRelease() (*Release, error) {
	list, err := s.store.Releases()
	if err != nil || len(list) == 0 {
		return nil, err
	}
	sort.Slice(list, func(i, j int) bool { return semverLess(list[i].Version, list[j].Version) })
	return &list[len(list)-1], nil
}

// ── 从 GitHub Releases 拉取

type GitHubReleases struct {
	api   string // 默认 https://api.github.com,测试时替换
	repo  string // owner/name
	token string // 私有仓库需要(只读 Contents 权限即可)
	http  *http.Client
}

func NewGitHubReleases(repo, token string) *GitHubReleases {
	c := &http.Client{Timeout: 10 * time.Minute, CheckRedirect: func(req *http.Request, via []*http.Request) error {
		if len(via) >= 5 {
			return errors.New("重定向次数过多")
		}
		// 资产下载会 302 到存储域名:主机(含端口)一变就去掉令牌,不依赖 net/http 的同域判断
		if req.URL.Host != via[0].URL.Host {
			req.Header.Del("Authorization")
		}
		return nil
	}}
	return &GitHubReleases{api: "https://api.github.com", repo: repo, token: token, http: c}
}

type ghAsset struct {
	Name   string `json:"name"`
	URL    string `json:"url"` // API 地址,带 Accept: application/octet-stream 时 302 到下载地址
	Size   int64  `json:"size"`
	Digest string `json:"digest"` // GitHub 服务端算的 "sha256:<hex>"
}

type ghRelease struct {
	Tag        string    `json:"tag_name"`
	Body       string    `json:"body"`
	Draft      bool      `json:"draft"`
	Prerelease bool      `json:"prerelease"`
	Assets     []ghAsset `json:"assets"`
}

func (g *GitHubReleases) get(ctx context.Context, url, accept string) (*http.Response, error) {
	req, err := http.NewRequestWithContext(ctx, http.MethodGet, url, nil)
	if err != nil {
		return nil, err
	}
	req.Header.Set("Accept", accept)
	req.Header.Set("X-GitHub-Api-Version", "2022-11-28")
	if g.token != "" {
		req.Header.Set("Authorization", "Bearer "+g.token)
	}
	resp, err := g.http.Do(req)
	if err != nil {
		return nil, err
	}
	if resp.StatusCode != http.StatusOK {
		b, _ := io.ReadAll(io.LimitReader(resp.Body, 300))
		resp.Body.Close()
		return nil, fmt.Errorf("GitHub %s: HTTP %d %s", url, resp.StatusCode, b)
	}
	return resp, nil
}

func (g *GitHubReleases) list(ctx context.Context) ([]ghRelease, error) {
	resp, err := g.get(ctx, g.api+"/repos/"+g.repo+"/releases?per_page=20", "application/vnd.github+json")
	if err != nil {
		return nil, err
	}
	defer resp.Body.Close()
	var list []ghRelease
	return list, json.NewDecoder(io.LimitReader(resp.Body, 8<<20)).Decode(&list)
}

func findAsset(rel ghRelease, name string) *ghAsset {
	for i := range rel.Assets {
		if rel.Assets[i].Name == name {
			return &rel.Assets[i]
		}
	}
	return nil
}

// expectedHash 汇总 GitHub 登记的摘要与 .sha256 文件,两者都有时必须一致;都没有则拒绝。
func (g *GitHubReleases) expectedHash(ctx context.Context, rel ghRelease, exe *ghAsset) (string, error) {
	var want []string
	if h, ok := strings.CutPrefix(exe.Digest, "sha256:"); ok {
		want = append(want, strings.ToLower(h))
	}
	if a := findAsset(rel, releaseHashName); a != nil {
		resp, err := g.get(ctx, a.URL, "application/octet-stream")
		if err != nil {
			return "", err
		}
		line, _ := bufio.NewReader(io.LimitReader(resp.Body, 1024)).ReadString('\n')
		resp.Body.Close()
		if f := strings.Fields(line); len(f) > 0 {
			want = append(want, strings.ToLower(f[0]))
		}
	}
	if len(want) == 0 {
		return "", fmt.Errorf("没有可用于校验的 SHA-256(缺少资产摘要与 %s)", releaseHashName)
	}
	for _, h := range want {
		if len(h) != 64 || h != want[0] {
			return "", fmt.Errorf("SHA-256 声明互相矛盾或格式不对: %v", want)
		}
	}
	return want[0], nil
}

// importRelease 下载、校验并转存一个版本。
func (s *Server) importRelease(ctx context.Context, rel ghRelease, version string) (*Release, error) {
	g := s.github
	exe := findAsset(rel, releaseExeName)
	if exe == nil {
		return nil, fmt.Errorf("缺少资产 %s", releaseExeName)
	}
	if exe.Size < minReleaseSize || exe.Size > maxReleaseSize {
		return nil, fmt.Errorf("%s 大小异常: %d", releaseExeName, exe.Size)
	}
	want, err := g.expectedHash(ctx, rel, exe)
	if err != nil {
		return nil, err
	}
	resp, err := g.get(ctx, exe.URL, "application/octet-stream")
	if err != nil {
		return nil, err
	}
	defer resp.Body.Close()
	tmp, err := os.CreateTemp("", "release-*.exe")
	if err != nil {
		return nil, err
	}
	defer os.Remove(tmp.Name())
	defer tmp.Close()
	h := sha256.New()
	size, err := io.Copy(io.MultiWriter(tmp, h), io.LimitReader(resp.Body, maxReleaseSize+1))
	if err != nil {
		return nil, err
	}
	got := hex.EncodeToString(h.Sum(nil))
	if got != want || size != exe.Size {
		return nil, fmt.Errorf("校验失败:下载到 %d 字节 sha256=%s,期望 %d 字节 sha256=%s", size, got, exe.Size, want)
	}
	if _, err := tmp.Seek(0, io.SeekStart); err != nil {
		return nil, err
	}
	key := "releases/" + version + "/" + releaseExeName
	if err := s.s3.Put(ctx, key, tmp, size); err != nil {
		return nil, err
	}
	notes := strings.TrimSpace(rel.Body)
	if len(notes) > 8000 {
		notes = notes[:8000]
	}
	r := Release{Version: version, SHA256: got, Size: size, Notes: notes, ObjectKey: key}
	if err := s.store.PutRelease(r); err != nil {
		return nil, err
	}
	log.Printf("已从 GitHub 导入版本 %s(%s,%d 字节)", version, got[:12], size)
	return &r, nil
}

// syncReleases 拉取尚未入库的正式版本。已入库的版本不会被覆盖(防止 tag 被改后悄悄换包)。
func (s *Server) syncReleases(ctx context.Context) ([]string, error) {
	if !s.releaseMu.TryLock() {
		return nil, nil // 另一轮正在跑
	}
	defer s.releaseMu.Unlock()
	list, err := s.github.list(ctx)
	if err != nil {
		return nil, err
	}
	have, err := s.store.Releases()
	if err != nil {
		return nil, err
	}
	known := map[string]bool{}
	for _, r := range have {
		known[r.Version] = true
	}
	added := []string{}
	for _, rel := range list {
		version := strings.TrimPrefix(rel.Tag, "v")
		if rel.Draft || rel.Prerelease || !releaseVersion.MatchString(version) || known[version] {
			continue
		}
		if _, err := s.importRelease(ctx, rel, version); err != nil {
			log.Printf("导入版本 %s 失败: %v", rel.Tag, err)
			continue
		}
		added = append(added, version)
	}
	return added, nil
}

// releaseLoop 启动时拉一次,之后按间隔拉取;管理员可在网页后台立即触发。
func (s *Server) releaseLoop(ctx context.Context, every time.Duration) {
	t := time.NewTicker(every)
	defer t.Stop()
	for {
		c, cancel := context.WithTimeout(ctx, 15*time.Minute)
		if _, err := s.syncReleases(c); err != nil {
			log.Printf("拉取 GitHub 版本失败: %v", err)
		}
		cancel()
		select {
		case <-ctx.Done():
			return
		case <-t.C:
		case <-s.releaseKick:
		}
	}
}

// ── 对外接口

// updateLatest:公开接口(本地账号模式也能检查更新)。
func (s *Server) updateLatest(_ http.ResponseWriter, _ *http.Request) (any, error) {
	rel, err := s.latestRelease()
	if err != nil {
		return nil, err
	}
	if rel == nil {
		return map[string]any{"available": false}, nil
	}
	return map[string]any{"available": true, "version": rel.Version, "sha256": rel.SHA256, "size": rel.Size,
		"notes": rel.Notes, "published": rel.Created}, nil
}

// updateDownload:302 到 R2 的短时预签名地址,文件不经过本服务与 Cloudflare 代理。
func (s *Server) updateDownload(w http.ResponseWriter, r *http.Request) {
	if s.s3 == nil {
		http.Error(w, "releases disabled", http.StatusServiceUnavailable)
		return
	}
	list, err := s.store.Releases()
	if err != nil {
		http.Error(w, "internal error", http.StatusInternalServerError)
		return
	}
	v := r.PathValue("version")
	for _, rel := range list {
		if rel.Version == v {
			w.Header().Set("Cache-Control", "no-store")
			http.Redirect(w, r, s.s3.Presign(http.MethodGet, rel.ObjectKey, presignTTL, time.Now()), http.StatusFound)
			return
		}
	}
	http.NotFound(w, r)
}

func (s *Server) adminReleases(_ http.ResponseWriter, _ *http.Request, _ *User, _ *Session) (any, error) {
	list, err := s.store.Releases()
	if err != nil {
		return nil, err
	}
	sort.Slice(list, func(i, j int) bool { return semverLess(list[j].Version, list[i].Version) })
	stats, err := s.store.UpdateStats()
	if err != nil {
		return nil, err
	}
	return map[string]any{"releases": list, "source": s.releaseSource(), "updates": stats}, nil
}

// updateReport:客户端自更新后回报结果。新版启动失败时旧版会回滚并报 rolled_back,
// 管理页据此发现坏版本。匿名接口,只收版本号、结果和一句简短原因。
func (s *Server) updateReport(_ http.ResponseWriter, r *http.Request) (any, error) {
	if !s.reportLimit.Allow("ip:" + clientIP(r, s.trustCF)) {
		return nil, errRateLimited
	}
	var req struct {
		From    string `json:"from"`
		To      string `json:"to"`
		Outcome string `json:"outcome"`
		Reason  string `json:"reason"`
	}
	if err := decode(r, &req); err != nil {
		return nil, err
	}
	if !validVersion(req.From) || !validVersion(req.To) || (req.Outcome != "success" && req.Outcome != "rolled_back") {
		return nil, badRequest("参数不对")
	}
	if err := s.store.AddUpdateReport(req.From, req.To, req.Outcome, cleanReason(req.Reason)); err != nil {
		return nil, err
	}
	return nil, nil
}

// validVersion 只接受 1.2.3 这类版本号(客户端报的是 Version.ToString(3))。
func validVersion(v string) bool {
	if v == "" || len(v) > 32 {
		return false
	}
	for _, c := range v {
		if !(c >= '0' && c <= '9' || c == '.') {
			return false
		}
	}
	return true
}

// cleanReason 去掉控制字符并截到 200 个字符,原因只是给管理员看的提示。
func cleanReason(s string) string {
	out := make([]rune, 0, 200)
	for _, c := range s {
		if len(out) == 200 {
			break
		}
		if c < 0x20 || c == 0x7f {
			c = ' '
		}
		out = append(out, c)
	}
	return strings.TrimSpace(string(out))
}

func (s *Server) releaseSource() string {
	if s.github == nil || s.s3 == nil {
		return ""
	}
	return s.github.repo
}

// adminSyncReleases:让后台循环立刻拉一轮(异步,网页稍后刷新列表)。
func (s *Server) adminSyncReleases(_ http.ResponseWriter, _ *http.Request, _ *User, _ *Session) (any, error) {
	if s.releaseSource() == "" {
		return nil, fail(http.StatusServiceUnavailable, "releases_disabled", "服务器未启用版本同步")
	}
	select {
	case s.releaseKick <- struct{}{}:
	default: // 已经有一次待执行
	}
	return map[string]any{"ok": true}, nil
}
