package main

import (
	"crypto/hmac"
	"crypto/sha256"
	"encoding/base64"
	"encoding/json"
	"net/http"
	"testing"
	"time"
)

const (
	gwTestIss = "https://auth.example/application/o/gw/"
	gwTestAud = "client-123"
)

func gwSignHS256(t *testing.T, secret string, claims map[string]any) string {
	t.Helper()
	enc := func(v any) string {
		b, err := json.Marshal(v)
		if err != nil {
			t.Fatal(err)
		}
		return base64.RawURLEncoding.EncodeToString(b)
	}
	head := enc(map[string]string{"alg": "HS256", "typ": "JWT"}) + "." + enc(claims)
	mac := hmac.New(sha256.New, []byte(secret))
	mac.Write([]byte(head))
	return head + "." + base64.RawURLEncoding.EncodeToString(mac.Sum(nil))
}

func TestGatewayVerify(t *testing.T) {
	now := time.Unix(1_800_000_000, 0)
	g := &gatewayVerifier{Secret: []byte("s3cret"), Issuer: gwTestIss, Audience: gwTestAud,
		Emails: []string{"admin@example.com"}, Now: func() time.Time { return now }}
	base := func() map[string]any {
		return map[string]any{"iss": gwTestIss, "aud": gwTestAud, "exp": now.Unix() + 300, "email": "Admin@Example.com"}
	}
	if email, err := g.Verify(gwSignHS256(t, "s3cret", base())); err != nil || email != "admin@example.com" {
		t.Fatalf("valid token: email=%q err=%v", email, err)
	}
	arr := base()
	arr["aud"] = []string{"other", gwTestAud}
	if _, err := g.Verify(gwSignHS256(t, "s3cret", arr)); err != nil {
		t.Fatalf("aud array: %v", err)
	}

	cases := map[string]func(map[string]any){
		"wrong issuer":   func(c map[string]any) { c["iss"] = "https://evil/" },
		"wrong audience": func(c map[string]any) { c["aud"] = "other" },
		"expired":        func(c map[string]any) { c["exp"] = now.Unix() - 120 },
		"no exp":         func(c map[string]any) { delete(c, "exp") },
		"not yet valid":  func(c map[string]any) { c["nbf"] = now.Unix() + 600 },
		"other user":     func(c map[string]any) { c["email"] = "someone@example.com" },
		"no email":       func(c map[string]any) { delete(c, "email") },
	}
	for name, mut := range cases {
		c := base()
		mut(c)
		if _, err := g.Verify(gwSignHS256(t, "s3cret", c)); err == nil {
			t.Errorf("%s: accepted", name)
		}
	}
	if _, err := g.Verify(gwSignHS256(t, "wrong", base())); err == nil {
		t.Error("wrong secret accepted")
	}
	if _, err := g.Verify("a.b"); err == nil {
		t.Error("malformed accepted")
	}
	// alg=none 必须拒绝
	none := base64.RawURLEncoding.EncodeToString([]byte(`{"alg":"none"}`)) + "." +
		base64.RawURLEncoding.EncodeToString([]byte(`{"iss":"`+gwTestIss+`"}`)) + "."
	if _, err := g.Verify(none); err == nil {
		t.Error("alg none accepted")
	}
	if _, err := (&gatewayVerifier{}).Verify(gwSignHS256(t, "", base())); err == nil {
		t.Error("disabled gateway accepted")
	}
	var nilGW *gatewayVerifier
	if _, err := nilGW.Verify("x.y.z"); err == nil {
		t.Error("nil gateway accepted")
	}
}


func TestGatewayAdminEndpoints(t *testing.T) {
	gw := &gatewayVerifier{Secret: []byte("k"), Issuer: gwTestIss, Audience: gwTestAud, Emails: []string{"a@x.com"}}
	ts, st := newTestServerWith(t, func(s *Server) { s.gw, s.gwAdmin = gw, "admin" })
	code, err := CreateUserWithCode(st, "Admin", true)
	if err != nil {
		t.Fatal(err)
	}
	activate(t, ts.URL, "admin", code, key(), key())

	exp := time.Now().Unix() + 60
	tok := func(email string) string {
		return gwSignHS256(t, "k", map[string]any{"iss": gwTestIss, "aud": gwTestAud, "exp": exp, "email": email})
	}
	get := func(path, jwt string) (int, map[string]any) {
		req, _ := http.NewRequest("GET", ts.URL+path, nil)
		if jwt != "" {
			req.Header.Set(gatewayHeader, jwt)
		}
		resp, err := http.DefaultClient.Do(req)
		if err != nil {
			t.Fatal(err)
		}
		defer resp.Body.Close()
		var m map[string]any
		json.NewDecoder(resp.Body).Decode(&m)
		return resp.StatusCode, m
	}

	s, b := get("/api/admin/whoami", tok("a@x.com"))
	expect(t, s, 200, b)
	if b["username"] != "admin" || b["viaGateway"] != true {
		t.Fatalf("whoami = %v", b)
	}
	s, b = get("/api/admin/users", tok("a@x.com"))
	expect(t, s, 200, b)
	s, b = get("/api/admin/users", tok("other@x.com"))
	expect(t, s, 401, b)
	s, b = get("/api/admin/users", "")
	expect(t, s, 401, b)
	// 网关令牌不能用来访问普通用户接口(存档数据仍需密码登录)
	s, b = get("/api/profile", tok("a@x.com"))
	expect(t, s, 401, b)

	// 映射到非管理员账号时不放行
	ts2, st2 := newTestServerWith(t, func(s *Server) { s.gw, s.gwAdmin = gw, "plain" })
	plainCode, err := CreateUserWithCode(st2, "plain", false)
	if err != nil {
		t.Fatal(err)
	}
	activate(t, ts2.URL, "plain", plainCode, key(), key())
	req, _ := http.NewRequest("GET", ts2.URL+"/api/admin/users", nil)
	req.Header.Set(gatewayHeader, tok("a@x.com"))
	resp, err := http.DefaultClient.Do(req)
	if err != nil {
		t.Fatal(err)
	}
	resp.Body.Close()
	if resp.StatusCode != 401 {
		t.Fatalf("non-admin mapping: HTTP %d", resp.StatusCode)
	}
}
