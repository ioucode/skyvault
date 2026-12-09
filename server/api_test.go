package main

import (
	"bytes"
	"context"
	"crypto/rand"
	"encoding/base64"
	"encoding/json"
	"net/http"
	"net/http/httptest"
	"os"
	"testing"
	"time"
)

// 集成测试需要 PostgreSQL:CI 里由 services 容器提供,本地没有 TEST_DATABASE_URL 就跳过。
func newTestServer(t *testing.T) (*httptest.Server, *Store) {
	t.Helper()
	return newTestServerWith(t, nil)
}

func newTestServerWith(t *testing.T, tweak func(*Server)) (*httptest.Server, *Store) {
	t.Helper()
	dsn := os.Getenv("TEST_DATABASE_URL")
	if dsn == "" {
		t.Skip("未设置 TEST_DATABASE_URL")
	}
	ctx, cancel := context.WithTimeout(context.Background(), 30*time.Second)
	defer cancel()
	st, err := OpenStore(ctx, dsn)
	if err != nil {
		t.Fatal(err)
	}
	if _, err := st.db.Exec(`DROP TABLE IF EXISTS key_escrow, update_reports, devices, profiles, sessions, users, meta CASCADE`); err != nil {
		t.Fatal(err)
	}
	st.Close()
	if st, err = OpenStore(ctx, dsn); err != nil {
		t.Fatal(err)
	}
	secret, err := st.Secret()
	if err != nil {
		t.Fatal(err)
	}
	srv := NewServer(st, secret, false)
	if tweak != nil {
		tweak(srv)
	}
	ts := httptest.NewServer(srv.Routes())
	t.Cleanup(func() { ts.Close(); st.Close() })
	return ts, st
}

func key() string {
	b := make([]byte, 32)
	rand.Read(b)
	return base64.StdEncoding.EncodeToString(b)
}

type client struct {
	t     *testing.T
	base  string
	token string
}

func (c *client) do(method, path string, body any) (int, map[string]any) {
	c.t.Helper()
	var buf bytes.Buffer
	if body != nil {
		json.NewEncoder(&buf).Encode(body)
	}
	req, _ := http.NewRequest(method, c.base+path, &buf)
	req.Header.Set("Content-Type", "application/json")
	if c.token != "" {
		req.Header.Set("Authorization", "Bearer "+c.token)
	}
	resp, err := http.DefaultClient.Do(req)
	if err != nil {
		c.t.Fatal(err)
	}
	defer resp.Body.Close()
	var v any
	json.NewDecoder(resp.Body).Decode(&v)
	if m, ok := v.(map[string]any); ok {
		return resp.StatusCode, m
	}
	return resp.StatusCode, map[string]any{"list": v}
}

func expect(t *testing.T, got, want int, body map[string]any) {
	t.Helper()
	if got != want {
		t.Fatalf("HTTP %d, want %d: %v", got, want, body)
	}
}

// activate 用给定密钥材料激活账号并返回已登录的客户端。
func activate(t *testing.T, base, user, code, authKey, recoveryAuth string) *client {
	c := &client{t: t, base: base}
	st, body := c.do("POST", "/api/activate", map[string]any{
		"username": user, "activationCode": code, "authKey": authKey,
		"wrappedKey": "AQwrapped", "wrappedKeyRecovery": "AQrecovery", "recoveryAuth": recoveryAuth, "device": "test",
	})
	expect(t, st, 200, body)
	c.token = body["token"].(string)
	return c
}

func TestFullFlow(t *testing.T) {
	ts, st := newTestServer(t)
	anon := &client{t: t, base: ts.URL}

	code, err := CreateUserWithCode(st, "Admin", true)
	if err != nil {
		t.Fatal(err)
	}

	// prelogin:不存在的用户也返回稳定的伪盐值
	_, p1 := anon.do("POST", "/api/prelogin", map[string]any{"username": "ghost"})
	_, p2 := anon.do("POST", "/api/prelogin", map[string]any{"username": "ghost"})
	if p1["salt"] != p2["salt"] || p1["iterations"].(float64) != DefaultKdfIterations {
		t.Fatalf("伪盐值不稳定: %v %v", p1, p2)
	}

	// 未激活不能登录;激活码错误不能激活
	authKey, rcKey := key(), key()
	s, b := anon.do("POST", "/api/login", map[string]any{"username": "admin", "authKey": authKey})
	expect(t, s, 403, b)
	s, b = anon.do("POST", "/api/activate", map[string]any{"username": "admin", "activationCode": "AAAA-BBBB-CCCC",
		"authKey": authKey, "wrappedKey": "x", "wrappedKeyRecovery": "y", "recoveryAuth": rcKey})
	expect(t, s, 403, b)

	admin := activate(t, ts.URL, "admin", code, authKey, rcKey)
	// 激活码只能用一次
	s, b = anon.do("POST", "/api/activate", map[string]any{"username": "admin", "activationCode": code,
		"authKey": authKey, "wrappedKey": "x", "wrappedKeyRecovery": "y", "recoveryAuth": rcKey})
	expect(t, s, 403, b)

	// 登录:错密码 401,对的返回令牌与包裹的数据密钥
	s, b = anon.do("POST", "/api/login", map[string]any{"username": "admin", "authKey": key()})
	expect(t, s, 401, b)
	s, b = anon.do("POST", "/api/login", map[string]any{"username": "ADMIN ", "authKey": authKey, "device": "pc-2"})
	expect(t, s, 200, b)
	if b["wrappedKey"] != "AQwrapped" || b["isAdmin"] != true {
		t.Fatalf("login: %v", b)
	}

	// 配置:乐观并发
	s, b = admin.do("GET", "/api/profile", nil)
	expect(t, s, 200, b)
	if b["version"].(float64) != 0 {
		t.Fatalf("初始版本应为 0: %v", b)
	}
	put := map[string]any{"settings": map[string]any{"backend": "WebDav"}, "secrets": "AQsealed", "baseVersion": 0, "device": "pc-1"}
	s, b = admin.do("PUT", "/api/profile", put)
	expect(t, s, 200, b)
	s, b = admin.do("PUT", "/api/profile", put)
	expect(t, s, 409, b)
	s, b = admin.do("GET", "/api/profile", nil)
	if b["version"].(float64) != 1 || b["secrets"] != "AQsealed" || b["settings"].(map[string]any)["backend"] != "WebDav" || b["updatedBy"] != "pc-1" {
		t.Fatalf("profile: %v", b)
	}
	s, b = admin.do("PUT", "/api/profile", map[string]any{"settings": "not-an-object", "secrets": "", "baseVersion": 1})
	expect(t, s, 400, b)

	// 设备上报
	s, b = admin.do("POST", "/api/devices", map[string]any{"deviceId": "d1", "name": "书房", "appVersion": "0.2.0", "state": "已就绪", "lastSync": 123})
	expect(t, s, 200, b)
	s, b = admin.do("GET", "/api/devices", nil)
	if list := b["list"]; list == nil {
		t.Fatalf("devices: %v", b)
	}

	// 管理员建普通用户;普通用户没有管理权限
	s, b = admin.do("POST", "/api/admin/users", map[string]any{"username": "bob"})
	expect(t, s, 200, b)
	bobKey, bobRc := key(), key()
	bob := activate(t, ts.URL, "bob", b["activationCode"].(string), bobKey, bobRc)
	s, b = bob.do("GET", "/api/admin/users", nil)
	expect(t, s, 403, b)
	s, b = admin.do("POST", "/api/admin/users", map[string]any{"username": "bob"})
	expect(t, s, 409, b)

	// 恢复码找回:旧会话全部失效
	s, b = anon.do("POST", "/api/recover/start", map[string]any{"username": "bob", "recoveryAuth": key()})
	expect(t, s, 403, b)
	s, b = anon.do("POST", "/api/recover/start", map[string]any{"username": "bob", "recoveryAuth": bobRc})
	expect(t, s, 200, b)
	if b["wrappedKeyRecovery"] != "AQrecovery" {
		t.Fatalf("recover start: %v", b)
	}
	newKey := key()
	s, b = anon.do("POST", "/api/recover/finish", map[string]any{"resetToken": b["resetToken"], "authKey": newKey, "wrappedKey": "AQnew"})
	expect(t, s, 200, b)
	s, b = bob.do("GET", "/api/me", nil)
	expect(t, s, 401, b)
	s, b = anon.do("POST", "/api/login", map[string]any{"username": "bob", "authKey": newKey})
	expect(t, s, 200, b)
	if b["wrappedKey"] != "AQnew" {
		t.Fatalf("新密码登录后应拿到新的包裹密钥: %v", b)
	}
	bob.token = b["token"].(string)

	// 改密码:当前密码不对拒绝
	s, b = bob.do("POST", "/api/password", map[string]any{"authKey": key(), "newAuthKey": key(), "wrappedKey": "AQx"})
	expect(t, s, 403, b)

	// 管理员重置:会话失效、凭据清空、偏好保留
	bob.do("PUT", "/api/profile", map[string]any{"settings": map[string]any{"theme": "dark"}, "secrets": "AQbobsecret", "baseVersion": 0})
	s, b = admin.do("GET", "/api/admin/users", nil)
	var bobID float64
	for _, u := range b["list"].([]any) {
		if m := u.(map[string]any); m["username"] == "bob" {
			bobID = m["id"].(float64)
		}
	}
	s, b = admin.do("POST", "/api/admin/users/"+jsonNum(bobID)+"/reset", nil)
	expect(t, s, 200, b)
	s, b = bob.do("GET", "/api/me", nil)
	expect(t, s, 401, b)
	bob = activate(t, ts.URL, "bob", b2s(admin.do("POST", "/api/admin/users/"+jsonNum(bobID)+"/reset", nil)), key(), key())
	_, b = bob.do("GET", "/api/profile", nil)
	if b["secrets"] != "" || b["settings"].(map[string]any)["theme"] != "dark" {
		t.Fatalf("重置后应清空凭据、保留偏好: %v", b)
	}

	// 不能停用/删除自己
	s, b = admin.do("DELETE", "/api/admin/users/1", nil)
	expect(t, s, 400, b)
}

func TestLoginRateLimit(t *testing.T) {
	ts, st := newTestServer(t)
	code, _ := CreateUserWithCode(st, "carol", false)
	good := key()
	activate(t, ts.URL, "carol", code, good, key())
	anon := &client{t: t, base: ts.URL}
	for i := 0; i < 9; i++ {
		s, b := anon.do("POST", "/api/login", map[string]any{"username": "carol", "authKey": key()})
		expect(t, s, 401, b)
	}
	s, b := anon.do("POST", "/api/login", map[string]any{"username": "carol", "authKey": key()})
	expect(t, s, 429, b)
	// 被限流时连正确密码也拒绝,防止在线爆破
	s, b = anon.do("POST", "/api/login", map[string]any{"username": "carol", "authKey": good})
	expect(t, s, 429, b)
}

func TestUnauthorized(t *testing.T) {
	ts, _ := newTestServer(t)
	anon := &client{t: t, base: ts.URL, token: "nope"}
	s, b := anon.do("GET", "/api/profile", nil)
	expect(t, s, 401, b)
}

func jsonNum(f float64) string { b, _ := json.Marshal(int64(f)); return string(b) }

func b2s(_ int, b map[string]any) string { return b["activationCode"].(string) }

func TestNotes(t *testing.T) {
	ts, st := newTestServer(t)
	code, _ := CreateUserWithCode(st, "frank", false)
	c := activate(t, ts.URL, "frank", code, key(), key())
	code2, _ := CreateUserWithCode(st, "gina", false)
	other := activate(t, ts.URL, "gina", code2, key(), key())

	s, b := c.do("POST", "/api/notes", map[string]any{"blob": "AQnote1"})
	expect(t, s, 200, b)
	id := jsonNum(b["id"].(float64))
	updated := b["updated"].(float64)

	// 乐观并发:基于旧版本改会冲突
	s, b = c.do("PUT", "/api/notes/"+id, map[string]any{"blob": "AQnote2", "baseUpdated": updated})
	expect(t, s, 200, b)
	s, b = c.do("PUT", "/api/notes/"+id, map[string]any{"blob": "AQnote3", "baseUpdated": updated})
	expect(t, s, 409, b)

	_, b = c.do("GET", "/api/notes", nil)
	if l := b["list"].([]any); len(l) != 1 || l[0].(map[string]any)["blob"] != "AQnote2" {
		t.Fatalf("notes: %v", b)
	}
	// 别人看不到、改不了
	_, b = other.do("GET", "/api/notes", nil)
	if l := b["list"].([]any); len(l) != 0 {
		t.Fatalf("其他用户不应看到: %v", b)
	}
	s, b = other.do("PUT", "/api/notes/"+id, map[string]any{"blob": "AQevil", "baseUpdated": 0})
	expect(t, s, 404, b)

	s, b = c.do("POST", "/api/notes", map[string]any{"blob": ""})
	expect(t, s, 400, b)
	s, b = c.do("DELETE", "/api/notes/"+id, nil)
	expect(t, s, 200, b)
	s, b = c.do("PUT", "/api/notes/"+id, map[string]any{"blob": "AQx", "baseUpdated": 0})
	expect(t, s, 404, b)
}

func TestUpdateReport(t *testing.T) {
	ts, st := newTestServer(t)
	anon := &client{t: t, base: ts.URL}

	st1, body := anon.do("POST", "/api/update/report", map[string]any{"from": "0.2.3", "to": "0.3.0", "outcome": "success"})
	expect(t, st1, 200, body)
	st1, body = anon.do("POST", "/api/update/report", map[string]any{
		"from": "0.2.3", "to": "0.3.0", "outcome": "rolled_back", "reason": "新版 60 秒内\n没有启动成功"})
	expect(t, st1, 200, body)

	for _, bad := range []map[string]any{
		{"from": "0.2.3", "to": "0.3.0", "outcome": "whatever"},
		{"from": "0.2.3", "to": "<script>", "outcome": "success"},
		{"from": "", "to": "0.3.0", "outcome": "success"},
	} {
		st1, body = anon.do("POST", "/api/update/report", bad)
		expect(t, st1, 400, body)
	}

	stats, err := st.UpdateStats()
	if err != nil {
		t.Fatal(err)
	}
	got := stats["0.3.0"]
	if got == nil || got.Success != 1 || got.RolledBack != 1 || got.LastReason != "新版 60 秒内 没有启动成功" {
		t.Fatalf("stats = %+v", got)
	}
}
