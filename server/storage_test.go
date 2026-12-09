package main

import (
	"bytes"
	"context"
	"crypto/sha256"
	"encoding/hex"
	"encoding/json"
	"io"
	"net/http"
	"net/http/httptest"
	"strconv"
	"strings"
	"sync"
	"testing"
	"time"
)

// AWS 文档中的预签名 URL 示例(GET examplebucket/test.txt,2013-05-24,有效 86400 秒)。
func TestPresignMatchesAWSExample(t *testing.T) {
	c, err := NewS3("https://examplebucket.s3.amazonaws.com", "", "us-east-1",
		"AKIAIOSFODNN7EXAMPLE", "wJalrXUtnFEMI/K7MDENG/bPxRfiCYEXAMPLEKEY")
	if err != nil {
		t.Fatal(err)
	}
	u := c.Presign(http.MethodGet, "test.txt", 86400*time.Second, time.Date(2013, 5, 24, 0, 0, 0, 0, time.UTC))
	want := "X-Amz-Signature=aeeed9bbccd4d02ee5c0109b86d86835f995330da4c265957d157751f604d404"
	if !strings.HasSuffix(u, want) || !strings.HasPrefix(u, "https://examplebucket.s3.amazonaws.com/test.txt?X-Amz-Algorithm=AWS4-HMAC-SHA256") {
		t.Fatalf("presign = %s", u)
	}
}

// fakeS3:只认 path-style 的 PUT/GET/HEAD/DELETE,不校验签名。
type fakeS3 struct {
	mu   sync.Mutex
	objs map[string][]byte
}

func (f *fakeS3) ServeHTTP(w http.ResponseWriter, r *http.Request) {
	f.mu.Lock()
	defer f.mu.Unlock()
	k := r.URL.Path
	switch r.Method {
	case http.MethodPut:
		b, _ := io.ReadAll(r.Body)
		f.objs[k] = b
	case http.MethodGet, http.MethodHead:
		b, ok := f.objs[k]
		if !ok {
			w.WriteHeader(http.StatusNotFound)
			return
		}
		w.Header().Set("Content-Length", strconv.Itoa(len(b)))
		if r.Method == http.MethodGet {
			w.Write(b)
		}
	case http.MethodDelete:
		delete(f.objs, k)
		w.WriteHeader(http.StatusNoContent)
	}
}


func put(t *testing.T, url string, body []byte) {
	t.Helper()
	req, _ := http.NewRequest(http.MethodPut, url, bytes.NewReader(body))
	resp, err := http.DefaultClient.Do(req)
	if err != nil {
		t.Fatal(err)
	}
	resp.Body.Close()
}

func TestHostedStorageFlow(t *testing.T) {
	ts, st := newTestServer(t)
	fake := &fakeS3{objs: map[string][]byte{}}
	s3srv := httptest.NewServer(fake)
	defer s3srv.Close()

	// 重新挂一个带存储的服务器(newTestServer 默认不启用存储)
	secret, _ := st.Secret()
	srv := NewServer(st, secret, false)
	srv.s3, _ = NewS3(s3srv.URL, "skyvault", "auto", "ak", "sk")
	srv.defaultQuota = 100
	api := httptest.NewServer(srv.Routes())
	defer api.Close()
	_ = ts

	code, _ := CreateUserWithCode(st, "dave", false)
	c := activate(t, api.URL, "dave", code, key(), key())

	s, b := c.do("GET", "/api/storage/usage", nil)
	expect(t, s, 200, b)
	if b["enabled"] != true || b["quota"].(float64) != 100 || b["used"].(float64) != 0 {
		t.Fatalf("usage: %v", b)
	}

	blob := "blobs/ab/ab" + strings.Repeat("0", 62)
	s, b = c.do("POST", "/api/storage/upload-url", map[string]any{"path": "../etc/passwd", "size": 1})
	expect(t, s, 400, b)
	s, b = c.do("POST", "/api/storage/commit", map[string]any{"path": blob})
	expect(t, s, 409, b) // 还没上传

	s, b = c.do("POST", "/api/storage/upload-url", map[string]any{"path": blob, "size": 60})
	expect(t, s, 200, b)
	put(t, b["url"].(string), bytes.Repeat([]byte("x"), 60))
	s, b = c.do("POST", "/api/storage/commit", map[string]any{"path": blob})
	expect(t, s, 200, b)
	if _, ok := fake.objs["/skyvault/users/1/"+blob]; !ok {
		t.Fatalf("对象没按 users/<uid>/ 前缀存放: %v", fake.objs)
	}

	s, b = c.do("GET", "/api/storage/list?dir=blobs/ab", nil)
	expect(t, s, 200, b)
	if l := b["list"].([]any); len(l) != 1 || l[0].(map[string]any)["size"].(float64) != 60 || l[0].(map[string]any)["updated"].(float64) <= 0 {
		t.Fatalf("list: %v", b)
	}

	// 声明 60 字节时已超 100 字节配额
	other := "blobs/cd/cd" + strings.Repeat("1", 62)
	s, b = c.do("POST", "/api/storage/upload-url", map[string]any{"path": other, "size": 60})
	expect(t, s, 507, b)
	// 谎报大小:实际传超了,commit 时按实际大小拒绝并删除对象
	s, b = c.do("POST", "/api/storage/upload-url", map[string]any{"path": other, "size": 1})
	expect(t, s, 200, b)
	put(t, b["url"].(string), bytes.Repeat([]byte("y"), 60))
	s, b = c.do("POST", "/api/storage/commit", map[string]any{"path": other})
	expect(t, s, 507, b)
	if _, ok := fake.objs["/skyvault/users/1/"+other]; ok {
		t.Fatal("超配额的对象应被删除")
	}

	s, b = c.do("POST", "/api/storage/download-url", map[string]any{"path": blob})
	expect(t, s, 200, b)
	resp, _ := http.Get(b["url"].(string))
	body, _ := io.ReadAll(resp.Body)
	resp.Body.Close()
	if len(body) != 60 {
		t.Fatalf("download got %d bytes", len(body))
	}

	s, b = c.do("POST", "/api/storage/delete", map[string]any{"path": blob})
	expect(t, s, 200, b)
	_, b = c.do("GET", "/api/storage/usage", nil)
	if b["used"].(float64) != 0 {
		t.Fatalf("删除后用量应为 0: %v", b)
	}

	// mod 订阅清单
	s, b = c.do("PUT", "/api/mods", map[string]any{"deviceId": "d1", "deviceName": "书房", "mods": []map[string]string{{"id": "75863", "version": "2"}}})
	expect(t, s, 200, b)
	s, b = c.do("PUT", "/api/mods", map[string]any{"deviceId": "d1", "mods": []map[string]string{{"id": "x", "version": "1"}}})
	expect(t, s, 400, b)
	_, b = c.do("GET", "/api/mods", nil)
	if l := b["list"].([]any); len(l) != 1 || len(l[0].(map[string]any)["mods"].([]any)) != 1 {
		t.Fatalf("mods: %v", b)
	}
}

func TestStorageDisabled(t *testing.T) {
	ts, st := newTestServer(t)
	code, _ := CreateUserWithCode(st, "erin", false)
	c := activate(t, ts.URL, "erin", code, key(), key())
	s, b := c.do("GET", "/api/storage/usage", nil)
	expect(t, s, 200, b)
	if b["enabled"] != false {
		t.Fatalf("usage: %v", b)
	}
	s, b = c.do("POST", "/api/storage/upload-url", map[string]any{"path": "manifests/a.json.gz", "size": 1})
	expect(t, s, 503, b)
}

// fakeGitHub:模拟 releases 列表与资产下载(资产 API 302 到另一个"下载域名",并检查令牌不外带)。
func fakeGitHub(t *testing.T, exe []byte, sha string) (*httptest.Server, *httptest.Server) {
	dl := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		if r.Header.Get("Authorization") != "" {
			t.Error("令牌被带到了下载地址")
		}
		switch r.URL.Path {
		case "/exe":
			w.Write(exe)
		case "/sha":
			io.WriteString(w, sha+"  SkyVault.exe\n")
		case "/badsha":
			io.WriteString(w, strings.Repeat("0", 64)+"\n")
		}
	}))
	var gh *httptest.Server
	gh = httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		if r.Header.Get("Authorization") != "Bearer gh-token" {
			w.WriteHeader(401)
			return
		}
		if r.URL.Path == "/repos/o/r/releases" {
			a := func(id, name string, size int, digest string) map[string]any {
				return map[string]any{"name": name, "url": gh.URL + "/assets/" + id, "size": size, "digest": digest}
			}
			n := len(exe)
			json.NewEncoder(w).Encode([]map[string]any{
				{"tag_name": "v0.10.0", "body": "修复若干问题", "assets": []any{a("exe", "SkyVault.exe", n, "sha256:"+sha), a("sha", "SkyVault.exe.sha256", 80, "")}},
				{"tag_name": "v0.9.3", "assets": []any{a("exe", "SkyVault.exe", n, "")}},                                          // 缺摘要与 .sha256:拒绝
				{"tag_name": "v0.9.2", "assets": []any{a("exe", "SkyVault.exe", n, "sha256:"+sha), a("badsha", "SkyVault.exe.sha256", 80, "")}}, // 声明矛盾:拒绝
				{"tag_name": "v0.9.1", "assets": []any{a("exe", "SkyVault.exe", n, "sha256:"+strings.Repeat("1", 64))}},                   // 内容对不上:拒绝
				{"tag_name": "v0.9.0", "assets": []any{a("sha", "SkyVault.exe.sha256", 80, ""), a("exe", "SkyVault.exe", n, "")}},         // 只有 .sha256:接受
				{"tag_name": "v1.0.0", "draft": true, "assets": []any{a("exe", "SkyVault.exe", n, "sha256:"+sha)}},
				{"tag_name": "v1.1.0-rc1", "assets": []any{a("exe", "SkyVault.exe", n, "sha256:"+sha)}},
			})
			return
		}
		if id, ok := strings.CutPrefix(r.URL.Path, "/assets/"); ok && r.Header.Get("Accept") == "application/octet-stream" {
			http.Redirect(w, r, dl.URL+"/"+id, http.StatusFound)
			return
		}
		w.WriteHeader(404)
	}))
	return gh, dl
}

func TestReleasesSyncFromGitHub(t *testing.T) {
	_, st := newTestServer(t)
	fake := &fakeS3{objs: map[string][]byte{}}
	s3srv := httptest.NewServer(fake)
	defer s3srv.Close()
	secret, _ := st.Secret()
	srv := NewServer(st, secret, false)
	srv.s3, _ = NewS3(s3srv.URL, "skyvault", "auto", "ak", "sk")

	exe := bytes.Repeat([]byte("MZ"), 1<<20) // 2MB
	sum := sha256.Sum256(exe)
	good := hex.EncodeToString(sum[:])
	gh, dl := fakeGitHub(t, exe, good)
	defer gh.Close()
	defer dl.Close()
	srv.github = NewGitHubReleases("o/r", "gh-token")
	srv.github.api = gh.URL
	api := httptest.NewServer(srv.Routes())
	defer api.Close()

	added, err := srv.syncReleases(context.Background())
	if err != nil {
		t.Fatal(err)
	}
	if strings.Join(added, ",") != "0.10.0,0.9.0" {
		t.Fatalf("导入的版本 = %v(应只收通过校验的正式版)", added)
	}
	if again, _ := srv.syncReleases(context.Background()); len(again) != 0 {
		t.Fatalf("已入库版本不应重复导入: %v", again)
	}

	anon := &client{t: t, base: api.URL}
	s, b := anon.do("GET", "/api/update/latest", nil)
	expect(t, s, 200, b)
	if b["version"] != "0.10.0" || b["sha256"] != good || b["size"].(float64) != float64(len(exe)) || b["notes"] != "修复若干问题" {
		t.Fatalf("latest(应按数字比较版本): %v", b)
	}
	noRedirect := &http.Client{CheckRedirect: func(*http.Request, []*http.Request) error { return http.ErrUseLastResponse }}
	resp, err := noRedirect.Get(api.URL + "/api/update/download/0.10.0")
	if err != nil {
		t.Fatal(err)
	}
	resp.Body.Close()
	if resp.StatusCode != 302 || !strings.Contains(resp.Header.Get("Location"), "/skyvault/releases/0.10.0/SkyVault.exe") {
		t.Fatalf("download redirect: %d %s", resp.StatusCode, resp.Header.Get("Location"))
	}
	resp, _ = http.Get(api.URL + "/api/update/download/0.10.0")
	got, _ := io.ReadAll(resp.Body)
	resp.Body.Close()
	if !bytes.Equal(got, exe) {
		t.Fatal("下载内容与发布不一致")
	}
	if r, _ := http.Get(api.URL + "/api/update/download/9.9.9"); r.StatusCode != 404 {
		t.Fatalf("unknown version: %d", r.StatusCode)
	}
	if r, _ := http.Post(api.URL+"/api/releases", "application/octet-stream", nil); r.StatusCode != 404 && r.StatusCode != 405 {
		t.Fatalf("推送式发布接口应已移除: %d", r.StatusCode)
	}
}
