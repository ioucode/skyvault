package main

import (
	"context"
	"encoding/json"
	"log"
	"net/http"
	"regexp"
	"strconv"
	"time"
)

// 托管存储:对象按 users/<uid>/<path> 存在 R2,客户端拿预签名 URL 直连上传下载。
// 客户端在上传前已用账号数据密钥加密,服务器和 R2 都只见密文。

const presignTTL = 15 * time.Minute

// 只允许同步引擎用到的三类路径,防止任意写入。
var storagePath = regexp.MustCompile(`^(manifests/[A-Za-z0-9._-]{1,128}\.json\.gz|blobs/[0-9a-f]{2}/[0-9a-f]{64}|_probe/[A-Za-z0-9._-]{1,128})$`)

var storageDir = regexp.MustCompile(`^(manifests|blobs/[0-9a-f]{2}|_probe)$`)

var errStorageOff = fail(http.StatusServiceUnavailable, "storage_disabled", "服务器未启用云端存储")

func objectKey(uid int64, path string) string { return "users/" + strconv.FormatInt(uid, 10) + "/" + path }

func (s *Server) quotaOf(u *User) (int64, error) { return s.store.Quota(u.ID, s.defaultQuota) }

func (s *Server) storageUsage(_ http.ResponseWriter, _ *http.Request, u *User, _ *Session) (any, error) {
	if s.s3 == nil {
		return map[string]any{"enabled": false}, nil
	}
	used, err := s.store.Usage(u.ID)
	if err != nil {
		return nil, err
	}
	q, err := s.quotaOf(u)
	if err != nil {
		return nil, err
	}
	return map[string]any{"enabled": true, "used": used, "quota": q}, nil
}

func (s *Server) storageList(_ http.ResponseWriter, r *http.Request, u *User, _ *Session) (any, error) {
	if s.s3 == nil {
		return nil, errStorageOff
	}
	dir := r.URL.Query().Get("dir")
	if !storageDir.MatchString(dir) {
		return nil, badRequest("目录不对")
	}
	return s.store.ListObjects(u.ID, dir)
}

type uploadReq struct {
	Path string `json:"path"`
	Size int64  `json:"size"`
}

func (s *Server) storageUploadURL(_ http.ResponseWriter, r *http.Request, u *User, _ *Session) (any, error) {
	if s.s3 == nil {
		return nil, errStorageOff
	}
	var req uploadReq
	if err := decode(r, &req); err != nil {
		return nil, err
	}
	if !storagePath.MatchString(req.Path) || req.Size < 0 {
		return nil, badRequest("路径不对")
	}
	if err := s.checkQuota(u, req.Path, req.Size); err != nil {
		return nil, err
	}
	return map[string]any{"url": s.s3.Presign(http.MethodPut, objectKey(u.ID, req.Path), presignTTL, time.Now())}, nil
}

// checkQuota:已用量(扣掉同名旧对象)+ 新大小不得超过配额。
func (s *Server) checkQuota(u *User, path string, size int64) error {
	used, err := s.store.Usage(u.ID)
	if err != nil {
		return err
	}
	old, _, err := s.store.ObjectSize(u.ID, path)
	if err != nil {
		return err
	}
	q, err := s.quotaOf(u)
	if err != nil {
		return err
	}
	if used-old+size > q {
		return fail(http.StatusInsufficientStorage, "quota_exceeded",
			"云端空间不够了(已用 "+humanBytes(used)+" / 配额 "+humanBytes(q)+"),请清理旧版本或联系管理员加配额")
	}
	return nil
}

type pathReq struct {
	Path string `json:"path"`
}

// storageCommit:客户端上传完成后调用;服务器向 R2 核实对象存在与大小后才登记,列目录只看登记过的对象。
func (s *Server) storageCommit(_ http.ResponseWriter, r *http.Request, u *User, _ *Session) (any, error) {
	if s.s3 == nil {
		return nil, errStorageOff
	}
	var req pathReq
	if err := decode(r, &req); err != nil {
		return nil, err
	}
	if !storagePath.MatchString(req.Path) {
		return nil, badRequest("路径不对")
	}
	key := objectKey(u.ID, req.Path)
	size, err := s.s3.Head(r.Context(), key)
	if err != nil {
		return nil, err
	}
	if size < 0 {
		return nil, fail(http.StatusConflict, "not_uploaded", "云端没有找到刚上传的文件,请重试")
	}
	if err := s.checkQuota(u, req.Path, size); err != nil {
		_ = s.s3.Delete(r.Context(), key) // 实际上传的比声明的大:超出配额的对象不留
		return nil, err
	}
	if err := s.store.PutObject(u.ID, req.Path, size); err != nil {
		return nil, err
	}
	return map[string]any{"size": size}, nil
}

func (s *Server) storageDownloadURL(_ http.ResponseWriter, r *http.Request, u *User, _ *Session) (any, error) {
	if s.s3 == nil {
		return nil, errStorageOff
	}
	var req pathReq
	if err := decode(r, &req); err != nil {
		return nil, err
	}
	if !storagePath.MatchString(req.Path) {
		return nil, badRequest("路径不对")
	}
	if _, ok, err := s.store.ObjectSize(u.ID, req.Path); err != nil || !ok {
		if err != nil {
			return nil, err
		}
		return nil, fail(http.StatusNotFound, "not_found", "云端没有这个文件")
	}
	return map[string]any{"url": s.s3.Presign(http.MethodGet, objectKey(u.ID, req.Path), presignTTL, time.Now())}, nil
}

func (s *Server) storageDelete(_ http.ResponseWriter, r *http.Request, u *User, _ *Session) (any, error) {
	if s.s3 == nil {
		return nil, errStorageOff
	}
	var req pathReq
	if err := decode(r, &req); err != nil {
		return nil, err
	}
	if !storagePath.MatchString(req.Path) {
		return nil, badRequest("路径不对")
	}
	if err := s.s3.Delete(r.Context(), objectKey(u.ID, req.Path)); err != nil {
		return nil, err
	}
	return nil, s.store.DeleteObject(u.ID, req.Path)
}

// purgeStorage 删除某用户在 R2 上的全部对象(管理员重置/删除用户时;重置后旧数据密钥作废,旧数据已无法解密)。
func (s *Server) purgeStorage(uid int64) {
	if s.s3 == nil {
		return
	}
	paths, err := s.store.AllObjectPaths(uid)
	if err != nil {
		log.Printf("列出用户 %d 的云端对象失败: %v", uid, err)
		return
	}
	ctx, cancel := context.WithTimeout(context.Background(), 10*time.Minute)
	defer cancel()
	for _, p := range paths {
		if err := s.s3.Delete(ctx, objectKey(uid, p)); err != nil {
			log.Printf("删除 %s 失败: %v", objectKey(uid, p), err)
		}
	}
	_ = s.store.DeleteAllObjects(uid)
}

// ── Paradox Mods 订阅清单

type modEntry struct {
	ID      string `json:"id"`
	Version string `json:"version"`
}

type modListReq struct {
	DeviceID   string     `json:"deviceId"`
	DeviceName string     `json:"deviceName"`
	Mods       []modEntry `json:"mods"`
}

var digits = regexp.MustCompile(`^[0-9]{1,12}$`)

func (s *Server) putMods(_ http.ResponseWriter, r *http.Request, u *User, _ *Session) (any, error) {
	var req modListReq
	if err := decode(r, &req); err != nil {
		return nil, err
	}
	if req.DeviceID == "" || len(req.DeviceID) > 64 || len(req.Mods) > 5000 {
		return nil, badRequest("清单不对")
	}
	for _, m := range req.Mods {
		if !digits.MatchString(m.ID) || !digits.MatchString(m.Version) {
			return nil, badRequest("mod ID / 版本只能是数字")
		}
	}
	b, _ := json.Marshal(req.Mods)
	return nil, s.store.PutModList(u.ID, req.DeviceID, deviceName(req.DeviceName), string(b))
}

func (s *Server) getMods(_ http.ResponseWriter, _ *http.Request, u *User, _ *Session) (any, error) {
	lists, err := s.store.ModLists(u.ID)
	if err != nil {
		return nil, err
	}
	out := []map[string]any{}
	for _, l := range lists {
		var mods []modEntry
		_ = json.Unmarshal([]byte(l.Mods), &mods)
		out = append(out, map[string]any{"deviceId": l.DeviceID, "deviceName": l.DeviceName, "updated": l.Updated, "mods": mods})
	}
	return out, nil
}

// ── 管理员:配额

type quotaReq struct {
	GB *float64 `json:"gb"` // null = 恢复默认
}

func (s *Server) adminSetQuota(_ http.ResponseWriter, r *http.Request, _ *User, _ *Session) (any, error) {
	var req quotaReq
	if err := decode(r, &req); err != nil {
		return nil, err
	}
	u, err := s.targetUser(r)
	if err != nil {
		return nil, err
	}
	var bytes *int64
	if req.GB != nil {
		if *req.GB < 0 || *req.GB > 10000 {
			return nil, badRequest("配额应在 0~10000 GB")
		}
		b := int64(*req.GB * (1 << 30))
		bytes = &b
	}
	return nil, s.store.SetQuota(u.ID, bytes)
}

func humanBytes(n int64) string {
	const unit = 1024
	if n < unit {
		return strconv.FormatInt(n, 10) + " B"
	}
	f, i := float64(n), 0
	units := []string{"KB", "MB", "GB", "TB"}
	for f /= unit; f >= unit && i < len(units)-1; i++ {
		f /= unit
	}
	return strconv.FormatFloat(f, 'f', 1, 64) + " " + units[i]
}
