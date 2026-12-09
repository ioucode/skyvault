package main

// OIDC 登录(统一认证 Authentik):服务端做机密客户端走授权码流程,认证后签一次性兑换码,
// 网页 / 桌面端凭兑换码 + 自己的 PKCE verifier 换会话。数据密钥由服务端托管:
// 客户端用密码登录后把数据密钥交上来,用 OIDC_ESCROW_KEY(只在 k8s Secret,不进数据库)封装存 key_escrow 表,
// OIDC 登录时解出来下发。代价是放弃零知识:拿到数据库 + 托管密钥就能解开存档(用户已知并选择)。

import (
	"crypto/aes"
	"crypto/cipher"
	"crypto/rand"
	"crypto/sha256"
	"encoding/base64"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"net/http"
	"net/url"
	"strconv"
	"strings"
	"sync"
	"time"
)

type oidcConfig struct {
	Issuer       string            // 如 https://auth.example.com/application/o/skyvault/
	ClientID     string            //
	ClientSecret string            //
	PublicURL    string            // 如 https://skyvault.example.com(回调与网页跳转都基于它)
	Users        map[string]string // 邮箱(小写) → 用户名
	EscrowKey    []byte            // 32 字节 AES-256 托管密钥
}

type oidcPending struct {
	desktopPort int    // 0 = 网页
	clientState string // 原样带回给客户端,防 CSRF
	challenge   string // 客户端 PKCE challenge(S256)
	verifier    string // 本服务对 Authentik 的 PKCE verifier
	expires     time.Time
}

type oidcGrant struct {
	userID    int64
	challenge string
	expires   time.Time
}

type oidcEndpoints struct {
	Authorization string `json:"authorization_endpoint"`
	Token         string `json:"token_endpoint"`
	UserInfo      string `json:"userinfo_endpoint"`
}

type oidcState struct {
	cfg     oidcConfig
	hc      *http.Client
	mu      sync.Mutex
	pending map[string]*oidcPending
	grants  map[string]*oidcGrant
	ep      *oidcEndpoints
}

const (
	oidcPendingTTL = 10 * time.Minute
	oidcGrantTTL   = 2 * time.Minute
	escrowAADPfx   = "cs2sync/v1/escrow/"
)

func newOIDC(cfg oidcConfig) *oidcState {
	return &oidcState{cfg: cfg, hc: &http.Client{Timeout: 15 * time.Second},
		pending: map[string]*oidcPending{}, grants: map[string]*oidcGrant{}}
}

func (o *oidcState) redirectURL() string { return o.cfg.PublicURL + "/api/oidc/callback" }

func (o *oidcState) endpoints() (*oidcEndpoints, error) {
	o.mu.Lock()
	ep := o.ep
	o.mu.Unlock()
	if ep != nil {
		return ep, nil
	}
	resp, err := o.hc.Get(strings.TrimRight(o.cfg.Issuer, "/") + "/.well-known/openid-configuration")
	if err != nil {
		return nil, err
	}
	defer resp.Body.Close()
	if resp.StatusCode != http.StatusOK {
		return nil, fmt.Errorf("discovery HTTP %d", resp.StatusCode)
	}
	ep = &oidcEndpoints{}
	if err := json.NewDecoder(io.LimitReader(resp.Body, 1<<20)).Decode(ep); err != nil {
		return nil, err
	}
	if ep.Authorization == "" || ep.Token == "" || ep.UserInfo == "" {
		return nil, errors.New("discovery 缺少端点")
	}
	o.mu.Lock()
	o.ep = ep
	o.mu.Unlock()
	return ep, nil
}

func randomURLToken(n int) string {
	b := make([]byte, n)
	rand.Read(b)
	return base64.RawURLEncoding.EncodeToString(b)
}

func s256(verifier string) string {
	sum := sha256.Sum256([]byte(verifier))
	return base64.RawURLEncoding.EncodeToString(sum[:])
}

// gc 清理过期条目(调用方持锁)
func (o *oidcState) gc(t time.Time) {
	for k, p := range o.pending {
		if t.After(p.expires) {
			delete(o.pending, k)
		}
	}
	for k, g := range o.grants {
		if t.After(g.expires) {
			delete(o.grants, k)
		}
	}
}

// ── 托管密钥 ──

func sealEscrow(key []byte, userID int64, dataKey []byte) (string, error) {
	block, err := aes.NewCipher(key)
	if err != nil {
		return "", err
	}
	gcm, err := cipher.NewGCM(block)
	if err != nil {
		return "", err
	}
	nonce := make([]byte, gcm.NonceSize())
	rand.Read(nonce)
	out := gcm.Seal(nonce, nonce, dataKey, []byte(escrowAADPfx+strconv.FormatInt(userID, 10)))
	return base64.StdEncoding.EncodeToString(out), nil
}

func openEscrow(key []byte, userID int64, sealed string) ([]byte, error) {
	raw, err := base64.StdEncoding.DecodeString(sealed)
	if err != nil {
		return nil, err
	}
	block, err := aes.NewCipher(key)
	if err != nil {
		return nil, err
	}
	gcm, err := cipher.NewGCM(block)
	if err != nil {
		return nil, err
	}
	if len(raw) < gcm.NonceSize() {
		return nil, errors.New("托管数据太短")
	}
	return gcm.Open(nil, raw[:gcm.NonceSize()], raw[gcm.NonceSize():], []byte(escrowAADPfx+strconv.FormatInt(userID, 10)))
}

// ── 接口 ──

// oidcStatus:客户端据此决定是否显示"统一认证登录"按钮
func (s *Server) oidcStatus(_ http.ResponseWriter, _ *http.Request) (any, error) {
	return map[string]any{"enabled": s.oidc != nil}, nil
}

// oidcLogin:GET /api/oidc/login?client=web|desktop&port=&state=&challenge= → 302 到 Authentik
func (s *Server) oidcLogin(w http.ResponseWriter, r *http.Request) {
	if s.oidc == nil {
		http.Error(w, "未启用统一认证登录", http.StatusNotFound)
		return
	}
	if !s.ipLimit.Allow("ip:" + clientIP(r, s.trustCF)) {
		http.Error(w, "请求太频繁,稍后再试", http.StatusTooManyRequests)
		return
	}
	q := r.URL.Query()
	p := &oidcPending{clientState: q.Get("state"), challenge: q.Get("challenge"), verifier: randomURLToken(32),
		expires: time.Now().Add(oidcPendingTTL)}
	if len(p.challenge) != 43 || len(p.clientState) < 8 || len(p.clientState) > 128 {
		http.Error(w, "缺少 state / challenge", http.StatusBadRequest)
		return
	}
	switch q.Get("client") {
	case "web":
	case "desktop":
		port, err := strconv.Atoi(q.Get("port"))
		if err != nil || port < 1024 || port > 65535 {
			http.Error(w, "端口不对", http.StatusBadRequest)
			return
		}
		p.desktopPort = port
	default:
		http.Error(w, "client 只能是 web 或 desktop", http.StatusBadRequest)
		return
	}
	ep, err := s.oidc.endpoints()
	if err != nil {
		http.Error(w, "连不上统一认证:"+err.Error(), http.StatusBadGateway)
		return
	}
	state := randomURLToken(24)
	s.oidc.mu.Lock()
	s.oidc.gc(time.Now())
	s.oidc.pending[state] = p
	s.oidc.mu.Unlock()
	v := url.Values{
		"response_type":         {"code"},
		"client_id":             {s.oidc.cfg.ClientID},
		"redirect_uri":          {s.oidc.redirectURL()},
		"scope":                 {"openid email profile"},
		"state":                 {state},
		"code_challenge":        {s256(p.verifier)},
		"code_challenge_method": {"S256"},
	}
	http.Redirect(w, r, ep.Authorization+"?"+v.Encode(), http.StatusFound)
}

// oidcCallback:Authentik 回调 → 换令牌、取 userinfo、映射账号 → 带一次性兑换码跳回客户端
func (s *Server) oidcCallback(w http.ResponseWriter, r *http.Request) {
	if s.oidc == nil {
		http.Error(w, "未启用统一认证登录", http.StatusNotFound)
		return
	}
	q := r.URL.Query()
	s.oidc.mu.Lock()
	p := s.oidc.pending[q.Get("state")]
	delete(s.oidc.pending, q.Get("state"))
	s.oidc.mu.Unlock()
	if p == nil || time.Now().After(p.expires) {
		http.Error(w, "登录已过期,请回到客户端重新发起", http.StatusBadRequest)
		return
	}
	back := func(params url.Values) {
		params.Set("state", p.clientState)
		if p.desktopPort != 0 {
			http.Redirect(w, r, fmt.Sprintf("http://127.0.0.1:%d/callback?%s", p.desktopPort, params.Encode()), http.StatusFound)
			return
		}
		http.Redirect(w, r, s.oidc.cfg.PublicURL+"/#oidc&"+params.Encode(), http.StatusFound)
	}
	failBack := func(msg string) { back(url.Values{"error": {msg}}) }
	if e := q.Get("error"); e != "" {
		failBack("统一认证返回错误:" + e)
		return
	}
	u, err := s.oidcUser(q.Get("code"), p.verifier)
	if err != nil {
		failBack(err.Error())
		return
	}
	code := randomURLToken(32)
	s.oidc.mu.Lock()
	s.oidc.grants[code] = &oidcGrant{userID: u.ID, challenge: p.challenge, expires: time.Now().Add(oidcGrantTTL)}
	s.oidc.mu.Unlock()
	back(url.Values{"code": {code}})
}

func (s *Server) oidcUser(code, verifier string) (*User, error) {
	if code == "" {
		return nil, errors.New("缺少授权码")
	}
	ep, err := s.oidc.endpoints()
	if err != nil {
		return nil, errors.New("连不上统一认证")
	}
	form := url.Values{"grant_type": {"authorization_code"}, "code": {code}, "redirect_uri": {s.oidc.redirectURL()},
		"code_verifier": {verifier}}
	req, _ := http.NewRequest(http.MethodPost, ep.Token, strings.NewReader(form.Encode()))
	req.Header.Set("Content-Type", "application/x-www-form-urlencoded")
	req.SetBasicAuth(url.QueryEscape(s.oidc.cfg.ClientID), url.QueryEscape(s.oidc.cfg.ClientSecret))
	resp, err := s.oidc.hc.Do(req)
	if err != nil {
		return nil, errors.New("换取令牌失败")
	}
	var tok struct {
		AccessToken string `json:"access_token"`
	}
	err = json.NewDecoder(io.LimitReader(resp.Body, 1<<20)).Decode(&tok)
	resp.Body.Close()
	if err != nil || resp.StatusCode != http.StatusOK || tok.AccessToken == "" {
		return nil, fmt.Errorf("换取令牌失败(HTTP %d)", resp.StatusCode)
	}
	// 直接向发行方取 userinfo(TLS 到 issuer),不必自己验 id_token 签名
	req, _ = http.NewRequest(http.MethodGet, ep.UserInfo, nil)
	req.Header.Set("Authorization", "Bearer "+tok.AccessToken)
	resp, err = s.oidc.hc.Do(req)
	if err != nil {
		return nil, errors.New("读取用户信息失败")
	}
	var info struct {
		Email string `json:"email"`
	}
	err = json.NewDecoder(io.LimitReader(resp.Body, 1<<20)).Decode(&info)
	resp.Body.Close()
	if err != nil || resp.StatusCode != http.StatusOK {
		return nil, fmt.Errorf("读取用户信息失败(HTTP %d)", resp.StatusCode)
	}
	name, ok := s.oidc.cfg.Users[strings.ToLower(strings.TrimSpace(info.Email))]
	if !ok {
		return nil, fmt.Errorf("%s 没有绑定天际存档箱账号", info.Email)
	}
	u, err := s.store.UserByName(name)
	if err != nil {
		return nil, errors.New("绑定的账号不存在")
	}
	if !u.Activated() || u.Disabled {
		return nil, errors.New("绑定的账号未激活或已停用")
	}
	return u, nil
}

type oidcExchangeReq struct {
	Code     string `json:"code"`
	Verifier string `json:"verifier"`
	Device   string `json:"device"`
}

// oidcExchange:兑换码 + PKCE verifier → 会话 + 数据密钥
func (s *Server) oidcExchange(_ http.ResponseWriter, r *http.Request) (any, error) {
	if s.oidc == nil {
		return nil, fail(http.StatusNotFound, "oidc_disabled", "未启用统一认证登录")
	}
	var req oidcExchangeReq
	if err := decode(r, &req); err != nil {
		return nil, err
	}
	if err := s.throttle(r, ""); err != nil {
		return nil, err
	}
	s.oidc.mu.Lock()
	g := s.oidc.grants[req.Code]
	delete(s.oidc.grants, req.Code)
	s.oidc.mu.Unlock()
	invalid := fail(http.StatusUnauthorized, "oidc_invalid", "登录凭据无效或已过期,请重新登录")
	if g == nil || time.Now().After(g.expires) || !hmacEqual(s256(req.Verifier), g.challenge) {
		return nil, invalid
	}
	u, err := s.store.UserByID(g.userID)
	if err != nil || !u.Activated() || u.Disabled {
		return nil, invalid
	}
	sealed, err := s.store.Escrow(u.ID)
	if errors.Is(err, ErrNotFound) {
		return nil, fail(http.StatusConflict, "escrow_missing", "首次使用统一认证前,请先用密码登录一次(会自动登记数据密钥)")
	}
	if err != nil {
		return nil, err
	}
	dataKey, err := openEscrow(s.oidc.cfg.EscrowKey, u.ID, sealed)
	if err != nil {
		return nil, fmt.Errorf("解开托管密钥失败: %w", err)
	}
	out, err := s.issueSession(u, req.Device)
	if err != nil {
		return nil, err
	}
	out["dataKey"] = base64.StdEncoding.EncodeToString(dataKey)
	return out, nil
}

type escrowReq struct {
	DataKey string `json:"dataKey"`
}

// putEscrow:密码登录后的客户端把数据密钥交给服务端托管(未启用 OIDC 时拒收)
func (s *Server) putEscrow(_ http.ResponseWriter, r *http.Request, u *User, _ *Session) (any, error) {
	if s.oidc == nil {
		return nil, fail(http.StatusNotFound, "oidc_disabled", "未启用统一认证登录")
	}
	var req escrowReq
	if err := decode(r, &req); err != nil {
		return nil, err
	}
	key, err := base64.StdEncoding.DecodeString(req.DataKey)
	if err != nil || len(key) != 32 {
		return nil, badRequest("数据密钥格式不对")
	}
	sealed, err := sealEscrow(s.oidc.cfg.EscrowKey, u.ID, key)
	if err != nil {
		return nil, err
	}
	return nil, s.store.SetEscrow(u.ID, sealed)
}
