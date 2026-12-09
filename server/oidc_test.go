package main

import (
	"bytes"
	"crypto/rand"
	"encoding/base64"
	"encoding/json"
	"net/http"
	"net/http/httptest"
	"net/url"
	"strings"
	"testing"
)

func TestEscrowSealRoundTrip(t *testing.T) {
	key := make([]byte, 32)
	rand.Read(key)
	dk := []byte("0123456789abcdef0123456789abcdef")
	sealed, err := sealEscrow(key, 7, dk)
	if err != nil {
		t.Fatal(err)
	}
	if got, err := openEscrow(key, 7, sealed); err != nil || !bytes.Equal(got, dk) {
		t.Fatalf("round trip: %v", err)
	}
	if _, err := openEscrow(key, 8, sealed); err == nil {
		t.Fatal("换了用户 id 还能解开(AAD 没绑定用户)")
	}
	other := make([]byte, 32)
	rand.Read(other)
	if _, err := openEscrow(other, 7, sealed); err == nil {
		t.Fatal("换了托管密钥还能解开")
	}
}

// fakeIdP 模拟 Authentik:code=good 换到 access token,userinfo 返回 email
func fakeIdP(t *testing.T, email *string) *httptest.Server {
	t.Helper()
	var srv *httptest.Server
	srv = httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		switch r.URL.Path {
		case "/.well-known/openid-configuration":
			json.NewEncoder(w).Encode(map[string]string{"authorization_endpoint": srv.URL + "/authorize",
				"token_endpoint": srv.URL + "/token", "userinfo_endpoint": srv.URL + "/userinfo"})
		case "/token":
			r.ParseForm()
			id, secret, _ := r.BasicAuth()
			if r.Form.Get("code") != "good" || r.Form.Get("code_verifier") == "" || id != "cid" || secret != "csecret" {
				w.WriteHeader(http.StatusBadRequest)
				return
			}
			json.NewEncoder(w).Encode(map[string]string{"access_token": "at"})
		case "/userinfo":
			if r.Header.Get("Authorization") != "Bearer at" {
				w.WriteHeader(http.StatusUnauthorized)
				return
			}
			json.NewEncoder(w).Encode(map[string]string{"email": *email})
		default:
			w.WriteHeader(http.StatusNotFound)
		}
	}))
	t.Cleanup(srv.Close)
	return srv
}

func TestOIDCLoginFlow(t *testing.T) {
	email := "Admin@Example.com"
	idp := fakeIdP(t, &email)
	escrowKey := make([]byte, 32)
	rand.Read(escrowKey)
	ts, st := newTestServerWith(t, func(s *Server) {
		s.oidc = newOIDC(oidcConfig{Issuer: idp.URL + "/", ClientID: "cid", ClientSecret: "csecret",
			PublicURL: "https://cs2.test", Users: map[string]string{"admin@example.com": "admin"}, EscrowKey: escrowKey})
	})
	code, err := CreateUserWithCode(st, "Admin", true)
	if err != nil {
		t.Fatal(err)
	}
	admin := activate(t, ts.URL, "admin", code, key(), key())
	noFollow := &http.Client{CheckRedirect: func(*http.Request, []*http.Request) error { return http.ErrUseLastResponse }}

	verifier := "verifier-verifier-verifier-verifier-verifier"
	start := func() string { // 走 login → 拿到发给 IdP 的 state
		u := ts.URL + "/api/oidc/login?client=desktop&port=5555&state=clientstate1&challenge=" + s256(verifier)
		resp, err := noFollow.Get(u)
		if err != nil {
			t.Fatal(err)
		}
		resp.Body.Close()
		if resp.StatusCode != http.StatusFound {
			t.Fatalf("login: HTTP %d", resp.StatusCode)
		}
		loc, _ := url.Parse(resp.Header.Get("Location"))
		if !strings.HasPrefix(loc.String(), idp.URL+"/authorize") || loc.Query().Get("code_challenge_method") != "S256" ||
			loc.Query().Get("redirect_uri") != "https://cs2.test/api/oidc/callback" {
			t.Fatalf("authorize 跳转不对: %s", loc)
		}
		return loc.Query().Get("state")
	}
	callback := func(state string) url.Values {
		resp, err := noFollow.Get(ts.URL + "/api/oidc/callback?code=good&state=" + url.QueryEscape(state))
		if err != nil {
			t.Fatal(err)
		}
		resp.Body.Close()
		loc, _ := url.Parse(resp.Header.Get("Location"))
		if loc.Host != "127.0.0.1:5555" || loc.Path != "/callback" || loc.Query().Get("state") != "clientstate1" {
			t.Fatalf("回调跳转不对: %s", loc)
		}
		return loc.Query()
	}
	exchange := func(code, verifier string) (int, map[string]any) {
		anon := &client{t: t, base: ts.URL}
		return anon.do("POST", "/api/oidc/exchange", map[string]any{"code": code, "verifier": verifier, "device": "t"})
	}

	// 还没托管数据密钥:能认证但换不到会话
	q := callback(start())
	s, b := exchange(q.Get("code"), verifier)
	expect(t, s, 409, b)

	// 密码会话托管数据密钥
	_, me := admin.do("GET", "/api/me", nil)
	if me["oidc"] != true || me["escrow"] != false {
		t.Fatalf("me = %v", me)
	}
	dk := make([]byte, 32)
	rand.Read(dk)
	s, b = admin.do("PUT", "/api/escrow", map[string]any{"dataKey": base64.StdEncoding.EncodeToString(dk)})
	expect(t, s, 200, b)
	if _, me = admin.do("GET", "/api/me", nil); me["escrow"] != true {
		t.Fatalf("托管后 me = %v", me)
	}

	q = callback(start())
	s, b = exchange(q.Get("code"), "wrong-verifier")
	expect(t, s, 401, b)
	// verifier 错一次兑换码就作废,重新走一遍
	q = callback(start())
	s, b = exchange(q.Get("code"), verifier)
	expect(t, s, 200, b)
	if b["dataKey"] != base64.StdEncoding.EncodeToString(dk) || b["username"] != "admin" {
		t.Fatalf("exchange = %v", b)
	}
	sess := &client{t: t, base: ts.URL, token: b["token"].(string)}
	s, b = sess.do("GET", "/api/profile", nil)
	expect(t, s, 200, b)
	// 兑换码只能用一次
	s, b = exchange(q.Get("code"), verifier)
	expect(t, s, 401, b)

	// 没绑定的邮箱:跳回客户端带 error
	email = "someone@x.com"
	if q = callback(start()); q.Get("error") == "" || q.Get("code") != "" {
		t.Fatalf("未绑定邮箱应报错: %v", q)
	}

	// 管理员重置账号后托管一并删除
	email = "admin@example.com"
	var id int64
	st.db.QueryRow(`SELECT id FROM users WHERE username='admin'`).Scan(&id)
	if _, err := newActivationCodeReset(st, id); err != nil {
		t.Fatal(err)
	}
	if st.HasEscrow(id) {
		t.Fatal("重置后托管密钥还在")
	}
}

func newActivationCodeReset(st *Store, id int64) (string, error) {
	code, hash := newActivationCode()
	return code, st.ResetUser(id, hash, now()+activationTTL.Milliseconds())
}
