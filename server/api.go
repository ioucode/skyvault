package main

import (
	"encoding/json"
	"errors"
	"log"
	"net/http"
	"strconv"
	"strings"
	"sync"
	"time"
)

const (
	sessionTTL    = 90 * 24 * time.Hour // 滑动续期
	resetTTL      = 10 * time.Minute
	activationTTL = 7 * 24 * time.Hour
	maxBody       = 1 << 20
	maxSettings   = 256 << 10
	maxSecrets    = 64 << 10
)

type Server struct {
	store   *Store
	secret  []byte
	trustCF bool
	// 登录类接口限流:按 IP 和按用户名各一套
	ipLimit   *limiter
	userLimit *limiter
	// 匿名的更新结果回报:按 IP 限流
	reportLimit *limiter
	// 托管存储(可选):未配置时相关接口返回 storage_disabled
	s3           *S3
	defaultQuota int64
	// 版本同步(可选):从 GitHub Releases 拉取新版本转存到托管存储
	github      *GitHubReleases
	releaseMu   sync.Mutex
	releaseKick chan struct{}
	// Authentik 网关登录(可选):/api/admin/* 认 Traefik forwardAuth 下发的 X-authentik-jwt,
	// 映射成 gwAdmin 这个管理员账号;只管管理接口,存档数据仍要密码派生的密钥
	gw      *gatewayVerifier
	gwAdmin string
	// 统一认证(OIDC)登录 + 服务端托管数据密钥(可选,见 oidc.go)
	oidc *oidcState
}

func NewServer(st *Store, secret []byte, trustCF bool) *Server {
	return &Server{
		store: st, secret: secret, trustCF: trustCF, defaultQuota: 10 << 30,
		ipLimit:   newLimiter(30, 10*time.Minute),
		userLimit: newLimiter(10, 10*time.Minute),
		reportLimit: newLimiter(20, time.Hour),
		releaseKick: make(chan struct{}, 1),
	}
}

type apiError struct {
	status int
	code   string
	msg    string
}

func (e *apiError) Error() string { return e.msg }

func fail(status int, code, msg string) error { return &apiError{status, code, msg} }

var (
	errUnauthorized = fail(http.StatusUnauthorized, "unauthorized", "未登录或登录已过期")
	errCredentials  = fail(http.StatusUnauthorized, "invalid_credentials", "用户名或密码不对")
	errForbidden    = fail(http.StatusForbidden, "forbidden", "没有权限")
	errRateLimited  = fail(http.StatusTooManyRequests, "rate_limited", "尝试次数太多,请稍后再试")
)

func badRequest(msg string) error { return fail(http.StatusBadRequest, "bad_request", msg) }

type handler func(w http.ResponseWriter, r *http.Request) (any, error)

func (s *Server) wrap(h handler) http.HandlerFunc {
	return s.wrapWith(h, true)
}


func (s *Server) wrapWith(h handler, limitBody bool) http.HandlerFunc {
	return func(w http.ResponseWriter, r *http.Request) {
		if limitBody {
			r.Body = http.MaxBytesReader(w, r.Body, maxBody)
		}
		out, err := h(w, r)
		w.Header().Set("Content-Type", "application/json; charset=utf-8")
		w.Header().Set("Cache-Control", "no-store")
		if err != nil {
			var ae *apiError
			if !errors.As(err, &ae) {
				log.Printf("%s %s: %v", r.Method, r.URL.Path, err)
				ae = &apiError{http.StatusInternalServerError, "internal", "服务器内部错误"}
			}
			w.WriteHeader(ae.status)
			json.NewEncoder(w).Encode(map[string]string{"error": ae.code, "message": ae.msg})
			return
		}
		if out == nil {
			out = map[string]bool{"ok": true}
		}
		json.NewEncoder(w).Encode(out)
	}
}

func decode(r *http.Request, v any) error {
	d := json.NewDecoder(r.Body)
	d.DisallowUnknownFields()
	if err := d.Decode(v); err != nil {
		return badRequest("请求格式不对")
	}
	return nil
}

func (s *Server) Routes() *http.ServeMux {
	m := http.NewServeMux()
	m.HandleFunc("POST /api/prelogin", s.wrap(s.prelogin))
	m.HandleFunc("POST /api/login", s.wrap(s.login))
	m.HandleFunc("POST /api/activate", s.wrap(s.activate))
	m.HandleFunc("POST /api/recover/start", s.wrap(s.recoverStart))
	m.HandleFunc("POST /api/recover/finish", s.wrap(s.recoverFinish))

	m.HandleFunc("GET /api/me", s.auth(s.me))
	m.HandleFunc("GET /api/oidc/status", s.wrap(s.oidcStatus))
	m.HandleFunc("GET /api/oidc/login", s.oidcLogin)
	m.HandleFunc("GET /api/oidc/callback", s.oidcCallback)
	m.HandleFunc("POST /api/oidc/exchange", s.wrap(s.oidcExchange))
	m.HandleFunc("PUT /api/escrow", s.auth(s.putEscrow))
	m.HandleFunc("POST /api/logout", s.auth(s.logout))
	m.HandleFunc("POST /api/password", s.auth(s.changePassword))
	m.HandleFunc("POST /api/recovery", s.auth(s.rotateRecovery))
	m.HandleFunc("GET /api/profile", s.auth(s.getProfile))
	m.HandleFunc("PUT /api/profile", s.auth(s.putProfile))
	m.HandleFunc("GET /api/devices", s.auth(s.listDevices))
	m.HandleFunc("POST /api/devices", s.auth(s.reportDevice))
	m.HandleFunc("DELETE /api/devices/{id}", s.auth(s.deleteDevice))
	m.HandleFunc("GET /api/sessions", s.auth(s.listSessions))
	m.HandleFunc("DELETE /api/sessions/{id}", s.auth(s.deleteSession))

	m.HandleFunc("GET /api/storage/usage", s.auth(s.storageUsage))
	m.HandleFunc("GET /api/storage/list", s.auth(s.storageList))
	m.HandleFunc("POST /api/storage/upload-url", s.auth(s.storageUploadURL))
	m.HandleFunc("POST /api/storage/commit", s.auth(s.storageCommit))
	m.HandleFunc("POST /api/storage/download-url", s.auth(s.storageDownloadURL))
	m.HandleFunc("POST /api/storage/delete", s.auth(s.storageDelete))
	m.HandleFunc("GET /api/mods", s.auth(s.getMods))
	m.HandleFunc("PUT /api/mods", s.auth(s.putMods))

	m.HandleFunc("GET /api/update/latest", s.wrap(s.updateLatest))
	m.HandleFunc("GET /api/update/download/{version}", s.updateDownload)
	m.HandleFunc("POST /api/update/report", s.wrap(s.updateReport))
	m.HandleFunc("GET /api/admin/whoami", s.admin(s.adminWhoami))
	m.HandleFunc("GET /api/admin/releases", s.admin(s.adminReleases))
	m.HandleFunc("POST /api/admin/releases/sync", s.admin(s.adminSyncReleases))

	m.HandleFunc("GET /api/notes", s.auth(s.listNotes))
	m.HandleFunc("POST /api/notes", s.auth(s.createNote))
	m.HandleFunc("PUT /api/notes/{id}", s.auth(s.updateNote))
	m.HandleFunc("DELETE /api/notes/{id}", s.auth(s.deleteNote))

	m.HandleFunc("POST /api/admin/users/{id}/quota", s.admin(s.adminSetQuota))
	m.HandleFunc("GET /api/admin/users", s.admin(s.adminListUsers))
	m.HandleFunc("POST /api/admin/users", s.admin(s.adminCreateUser))
	m.HandleFunc("POST /api/admin/users/{id}/reset", s.admin(s.adminResetUser))
	m.HandleFunc("POST /api/admin/users/{id}/disable", s.admin(s.adminDisableUser))
	m.HandleFunc("DELETE /api/admin/users/{id}", s.admin(s.adminDeleteUser))
	return m
}

// ── 认证中间件

type authedHandler func(w http.ResponseWriter, r *http.Request, u *User, se *Session) (any, error)

func (s *Server) authenticate(r *http.Request) (*User, *Session, error) {
	h := r.Header.Get("Authorization")
	tok, ok := strings.CutPrefix(h, "Bearer ")
	if !ok || tok == "" {
		return nil, nil, errUnauthorized
	}
	se, err := s.store.SessionByHash(tokenHash(tok), "session")
	if errors.Is(err, ErrNotFound) || (err == nil && se.Expires < now()) {
		return nil, nil, errUnauthorized
	}
	if err != nil {
		return nil, nil, err
	}
	u, err := s.store.UserByID(se.UserID)
	if errors.Is(err, ErrNotFound) || (err == nil && u.Disabled) {
		return nil, nil, errUnauthorized
	}
	if err != nil {
		return nil, nil, err
	}
	// 每分钟最多续期一次,少写库
	if t := now(); t-se.LastSeen > 60_000 {
		_ = s.store.TouchSession(se.ID, t, t+sessionTTL.Milliseconds())
	}
	return u, se, nil
}

func (s *Server) auth(h authedHandler) http.HandlerFunc {
	return s.wrap(func(w http.ResponseWriter, r *http.Request) (any, error) {
		u, se, err := s.authenticate(r)
		if err != nil {
			return nil, err
		}
		return h(w, r, u, se)
	})
}

func (s *Server) admin(h authedHandler) http.HandlerFunc {
	viaSession := s.auth(func(w http.ResponseWriter, r *http.Request, u *User, se *Session) (any, error) {
		if !u.IsAdmin {
			return nil, errForbidden
		}
		return h(w, r, u, se)
	})
	return func(w http.ResponseWriter, r *http.Request) {
		if u := s.gatewayAdmin(r); u != nil {
			s.wrap(func(w http.ResponseWriter, r *http.Request) (any, error) { return h(w, r, u, nil) })(w, r)
			return
		}
		viaSession(w, r)
	}
}

// gatewayAdmin 返回网关认证对应的管理员账号;未启用、令牌无效或账号不是在用的管理员时返回 nil
func (s *Server) gatewayAdmin(r *http.Request) *User {
	if s.gw == nil || s.gwAdmin == "" {
		return nil
	}
	tok := r.Header.Get(gatewayHeader)
	if tok == "" {
		return nil
	}
	if _, err := s.gw.Verify(tok); err != nil {
		return nil
	}
	u, err := s.store.UserByName(s.gwAdmin)
	if err != nil || !u.IsAdmin || u.Disabled || !u.Activated() {
		return nil
	}
	return u
}

// adminWhoami 让网页判断能否免密码进入管理(经网关或管理员会话均可)
func (s *Server) adminWhoami(_ http.ResponseWriter, _ *http.Request, u *User, se *Session) (any, error) {
	return map[string]any{"username": u.Username, "viaGateway": se == nil}, nil
}

func (s *Server) throttle(r *http.Request, username string) error {
	if !s.ipLimit.Allow("ip:"+clientIP(r, s.trustCF)) || (username != "" && !s.userLimit.Allow("user:"+username)) {
		return errRateLimited
	}
	return nil
}

func deviceName(d string) string {
	d = strings.TrimSpace(d)
	if d == "" {
		return "未命名设备"
	}
	if len(d) > 64 {
		d = d[:64]
	}
	return d
}

func (s *Server) issueSession(u *User, device string) (map[string]any, error) {
	tok, hash := newToken()
	if _, err := s.store.CreateSession(u.ID, hash, "session", deviceName(device), sessionTTL); err != nil {
		return nil, err
	}
	return map[string]any{"token": tok, "username": u.Username, "isAdmin": u.IsAdmin, "wrappedKey": u.WrappedKeyPw.String}, nil
}

// ── 登录 / 激活 / 找回

type preloginReq struct {
	Username string `json:"username"`
}

func (s *Server) prelogin(_ http.ResponseWriter, r *http.Request) (any, error) {
	var req preloginReq
	if err := decode(r, &req); err != nil {
		return nil, err
	}
	name := normalizeUsername(req.Username)
	if err := s.throttle(r, ""); err != nil {
		return nil, err
	}
	u, err := s.store.UserByName(name)
	if errors.Is(err, ErrNotFound) {
		return map[string]any{"salt": fakeSalt(s.secret, name), "iterations": DefaultKdfIterations}, nil
	}
	if err != nil {
		return nil, err
	}
	return map[string]any{"salt": u.KdfSalt, "iterations": u.KdfIter}, nil
}

type loginReq struct {
	Username string `json:"username"`
	AuthKey  string `json:"authKey"`
	Device   string `json:"device"`
}

func (s *Server) login(_ http.ResponseWriter, r *http.Request) (any, error) {
	var req loginReq
	if err := decode(r, &req); err != nil {
		return nil, err
	}
	name := normalizeUsername(req.Username)
	if err := s.throttle(r, name); err != nil {
		return nil, err
	}
	key, err := decodeKey(req.AuthKey)
	if err != nil {
		return nil, badRequest("authKey 格式不对")
	}
	u, err := s.store.UserByName(name)
	if errors.Is(err, ErrNotFound) || (err == nil && !u.Activated()) {
		dummyVerify(key)
		if err == nil {
			return nil, fail(http.StatusForbidden, "not_activated", "账号还没激活,请用管理员给的激活码完成激活")
		}
		return nil, errCredentials
	}
	if err != nil {
		return nil, err
	}
	if !verifyKey(key, u.AuthHash.String, u.AuthSalt.String) {
		return nil, errCredentials
	}
	if u.Disabled {
		return nil, fail(http.StatusForbidden, "disabled", "账号已被停用")
	}
	return s.issueSession(u, req.Device)
}

type activateReq struct {
	Username           string `json:"username"`
	ActivationCode     string `json:"activationCode"`
	AuthKey            string `json:"authKey"`
	WrappedKey         string `json:"wrappedKey"`
	WrappedKeyRecovery string `json:"wrappedKeyRecovery"`
	RecoveryAuth       string `json:"recoveryAuth"`
	Device             string `json:"device"`
}

func validBlob(b string, max int) bool { return b != "" && len(b) <= max }

func (s *Server) activate(_ http.ResponseWriter, r *http.Request) (any, error) {
	var req activateReq
	if err := decode(r, &req); err != nil {
		return nil, err
	}
	name := normalizeUsername(req.Username)
	if err := s.throttle(r, name); err != nil {
		return nil, err
	}
	authKey, err1 := decodeKey(req.AuthKey)
	rcKey, err2 := decodeKey(req.RecoveryAuth)
	if err1 != nil || err2 != nil || !validBlob(req.WrappedKey, 512) || !validBlob(req.WrappedKeyRecovery, 512) {
		return nil, badRequest("密钥材料格式不对")
	}
	invalid := fail(http.StatusForbidden, "activation_invalid", "激活码无效或已过期")
	u, err := s.store.UserByName(name)
	if errors.Is(err, ErrNotFound) {
		return nil, invalid
	}
	if err != nil {
		return nil, err
	}
	if u.Activated() || !u.ActivationHash.Valid || u.ActivationExpires.Int64 < now() ||
		!hmacEqual(u.ActivationHash.String, tokenHash(normalizeCode(req.ActivationCode))) {
		return nil, invalid
	}
	ah, as := hashKey(authKey)
	rh, rs := hashKey(rcKey)
	if err := s.store.Activate(u.ID, ah, as, req.WrappedKey, req.WrappedKeyRecovery, rh, rs); err != nil {
		return nil, err
	}
	u.WrappedKeyPw.String, u.WrappedKeyPw.Valid = req.WrappedKey, true
	return s.issueSession(u, req.Device)
}

type recoverStartReq struct {
	Username     string `json:"username"`
	RecoveryAuth string `json:"recoveryAuth"`
}

// recoverStart:凭恢复码证明身份,拿到用恢复密钥包裹的数据密钥和一个 10 分钟有效的重设令牌。
func (s *Server) recoverStart(_ http.ResponseWriter, r *http.Request) (any, error) {
	var req recoverStartReq
	if err := decode(r, &req); err != nil {
		return nil, err
	}
	name := normalizeUsername(req.Username)
	if err := s.throttle(r, name); err != nil {
		return nil, err
	}
	key, err := decodeKey(req.RecoveryAuth)
	if err != nil {
		return nil, badRequest("恢复凭据格式不对")
	}
	invalid := fail(http.StatusForbidden, "recovery_invalid", "用户名或恢复码不对")
	u, err := s.store.UserByName(name)
	if errors.Is(err, ErrNotFound) || (err == nil && (!u.Activated() || !u.RecoveryHash.Valid)) {
		dummyVerify(key)
		return nil, invalid
	}
	if err != nil {
		return nil, err
	}
	if !verifyKey(key, u.RecoveryHash.String, u.RecoverySalt.String) || u.Disabled {
		return nil, invalid
	}
	tok, hash := newToken()
	if _, err := s.store.CreateSession(u.ID, hash, "reset", "password-reset", resetTTL); err != nil {
		return nil, err
	}
	return map[string]any{"resetToken": tok, "wrappedKeyRecovery": u.WrappedKeyRc.String}, nil
}

type recoverFinishReq struct {
	ResetToken string `json:"resetToken"`
	AuthKey    string `json:"authKey"`
	WrappedKey string `json:"wrappedKey"`
	Device     string `json:"device"`
}

func (s *Server) recoverFinish(_ http.ResponseWriter, r *http.Request) (any, error) {
	var req recoverFinishReq
	if err := decode(r, &req); err != nil {
		return nil, err
	}
	if err := s.throttle(r, ""); err != nil {
		return nil, err
	}
	key, err := decodeKey(req.AuthKey)
	if err != nil || !validBlob(req.WrappedKey, 512) {
		return nil, badRequest("密钥材料格式不对")
	}
	se, err := s.store.SessionByHash(tokenHash(req.ResetToken), "reset")
	if errors.Is(err, ErrNotFound) || (err == nil && se.Expires < now()) {
		return nil, fail(http.StatusForbidden, "reset_expired", "重设已过期,请重新输入恢复码")
	}
	if err != nil {
		return nil, err
	}
	u, err := s.store.UserByID(se.UserID)
	if err != nil {
		return nil, err
	}
	ah, as := hashKey(key)
	if err := s.store.SetPassword(u.ID, ah, as, req.WrappedKey); err != nil {
		return nil, err
	}
	// 找回密码后注销所有旧会话(含本次重设令牌)
	if err := s.store.DeleteSessionsExcept(u.ID, 0); err != nil {
		return nil, err
	}
	u.WrappedKeyPw.String = req.WrappedKey
	return s.issueSession(u, req.Device)
}

// ── 已登录接口

func (s *Server) me(_ http.ResponseWriter, _ *http.Request, u *User, _ *Session) (any, error) {
	// escrow:false 且 oidc 开着时,客户端会把数据密钥交给服务端托管(供统一认证登录)
	return map[string]any{"username": u.Username, "isAdmin": u.IsAdmin, "wrappedKey": u.WrappedKeyPw.String,
		"oidc": s.oidc != nil, "escrow": s.oidc != nil && s.store.HasEscrow(u.ID)}, nil
}

func (s *Server) logout(_ http.ResponseWriter, _ *http.Request, u *User, se *Session) (any, error) {
	return nil, s.store.DeleteSession(u.ID, se.ID)
}

type passwordReq struct {
	AuthKey    string `json:"authKey"`
	NewAuthKey string `json:"newAuthKey"`
	WrappedKey string `json:"wrappedKey"`
}

func (s *Server) changePassword(_ http.ResponseWriter, r *http.Request, u *User, se *Session) (any, error) {
	var req passwordReq
	if err := decode(r, &req); err != nil {
		return nil, err
	}
	if err := s.throttle(r, u.Username); err != nil {
		return nil, err
	}
	oldKey, err1 := decodeKey(req.AuthKey)
	newKey, err2 := decodeKey(req.NewAuthKey)
	if err1 != nil || err2 != nil || !validBlob(req.WrappedKey, 512) {
		return nil, badRequest("密钥材料格式不对")
	}
	if !verifyKey(oldKey, u.AuthHash.String, u.AuthSalt.String) {
		return nil, fail(http.StatusForbidden, "invalid_credentials", "当前密码不对")
	}
	ah, as := hashKey(newKey)
	if err := s.store.SetPassword(u.ID, ah, as, req.WrappedKey); err != nil {
		return nil, err
	}
	return nil, s.store.DeleteSessionsExcept(u.ID, se.ID)
}

type recoveryReq struct {
	AuthKey            string `json:"authKey"`
	RecoveryAuth       string `json:"recoveryAuth"`
	WrappedKeyRecovery string `json:"wrappedKeyRecovery"`
}

// rotateRecovery 生成新的恢复码(旧的立即失效);需要再次输入当前密码。
func (s *Server) rotateRecovery(_ http.ResponseWriter, r *http.Request, u *User, _ *Session) (any, error) {
	var req recoveryReq
	if err := decode(r, &req); err != nil {
		return nil, err
	}
	if err := s.throttle(r, u.Username); err != nil {
		return nil, err
	}
	authKey, err1 := decodeKey(req.AuthKey)
	rcKey, err2 := decodeKey(req.RecoveryAuth)
	if err1 != nil || err2 != nil || !validBlob(req.WrappedKeyRecovery, 512) {
		return nil, badRequest("密钥材料格式不对")
	}
	if !verifyKey(authKey, u.AuthHash.String, u.AuthSalt.String) {
		return nil, fail(http.StatusForbidden, "invalid_credentials", "当前密码不对")
	}
	rh, rs := hashKey(rcKey)
	return nil, s.store.SetRecovery(u.ID, req.WrappedKeyRecovery, rh, rs)
}

func (s *Server) getProfile(_ http.ResponseWriter, _ *http.Request, u *User, _ *Session) (any, error) {
	p, err := s.store.GetProfile(u.ID)
	if err != nil {
		return nil, err
	}
	return map[string]any{
		"settings": json.RawMessage(p.Settings), "secrets": p.Secrets,
		"version": p.Version, "updated": p.Updated, "updatedBy": p.UpdatedBy,
	}, nil
}

type profileReq struct {
	Settings    json.RawMessage `json:"settings"`
	Secrets     string          `json:"secrets"`
	BaseVersion int64           `json:"baseVersion"`
	Device      string          `json:"device"`
}

func (s *Server) putProfile(w http.ResponseWriter, r *http.Request, u *User, _ *Session) (any, error) {
	var req profileReq
	if err := decode(r, &req); err != nil {
		return nil, err
	}
	var obj map[string]any
	if len(req.Settings) > maxSettings || json.Unmarshal(req.Settings, &obj) != nil {
		return nil, badRequest("settings 必须是 JSON 对象")
	}
	if len(req.Secrets) > maxSecrets {
		return nil, badRequest("secrets 太大")
	}
	ver, ok, err := s.store.PutProfile(u.ID, req.BaseVersion, string(req.Settings), req.Secrets, deviceName(req.Device))
	if err != nil {
		return nil, err
	}
	if !ok {
		return nil, &apiError{http.StatusConflict, "conflict", "配置已被其他设备修改(当前版本 " + strconv.FormatInt(ver, 10) + "),请先拉取最新配置"}
	}
	return map[string]any{"version": ver}, nil
}

func (s *Server) listDevices(_ http.ResponseWriter, _ *http.Request, u *User, _ *Session) (any, error) {
	return s.store.ListDevices(u.ID)
}

func (s *Server) reportDevice(_ http.ResponseWriter, r *http.Request, u *User, _ *Session) (any, error) {
	var d Device
	if err := decode(r, &d); err != nil {
		return nil, err
	}
	if d.DeviceID == "" || len(d.DeviceID) > 64 || len(d.State) > 200 || len(d.LastManifest) > 128 || len(d.AppVersion) > 32 {
		return nil, badRequest("设备信息不对")
	}
	d.Name = deviceName(d.Name)
	return nil, s.store.UpsertDevice(u.ID, d)
}

func (s *Server) deleteDevice(_ http.ResponseWriter, r *http.Request, u *User, _ *Session) (any, error) {
	return nil, s.store.DeleteDevice(u.ID, r.PathValue("id"))
}

func (s *Server) listSessions(_ http.ResponseWriter, _ *http.Request, u *User, cur *Session) (any, error) {
	list, err := s.store.ListSessions(u.ID)
	if err != nil {
		return nil, err
	}
	out := []map[string]any{}
	for _, se := range list {
		out = append(out, map[string]any{"id": se.ID, "device": se.Device, "created": se.Created, "lastSeen": se.LastSeen, "current": se.ID == cur.ID})
	}
	return out, nil
}

func (s *Server) deleteSession(_ http.ResponseWriter, r *http.Request, u *User, _ *Session) (any, error) {
	id, err := strconv.ParseInt(r.PathValue("id"), 10, 64)
	if err != nil {
		return nil, badRequest("id 不对")
	}
	return nil, s.store.DeleteSession(u.ID, id)
}

// ── 管理员

func userView(u *User) map[string]any {
	return map[string]any{
		"id": u.ID, "username": u.Username, "isAdmin": u.IsAdmin, "disabled": u.Disabled,
		"activated": u.Activated(), "created": u.Created,
	}
}

func (s *Server) adminListUsers(_ http.ResponseWriter, _ *http.Request, _ *User, _ *Session) (any, error) {
	list, err := s.store.ListUsers()
	if err != nil {
		return nil, err
	}
	out := []map[string]any{}
	for _, u := range list {
		v := userView(u)
		if used, err := s.store.Usage(u.ID); err == nil {
			v["used"] = used
		}
		if q, err := s.quotaOf(u); err == nil {
			v["quota"] = q
		}
		out = append(out, v)
	}
	return out, nil
}

type createUserReq struct {
	Username string `json:"username"`
	IsAdmin  bool   `json:"isAdmin"`
}

func (s *Server) adminCreateUser(_ http.ResponseWriter, r *http.Request, _ *User, _ *Session) (any, error) {
	var req createUserReq
	if err := decode(r, &req); err != nil {
		return nil, err
	}
	code, err := CreateUserWithCode(s.store, req.Username, req.IsAdmin)
	if err != nil {
		return nil, err
	}
	return map[string]any{"activationCode": code, "expiresInDays": int(activationTTL.Hours() / 24)}, nil
}

// CreateUserWithCode 供 API 和命令行共用。
func CreateUserWithCode(st *Store, username string, admin bool) (string, error) {
	name := normalizeUsername(username)
	if !validUsername(name) {
		return "", badRequest("用户名只能是 2~32 位小写字母、数字、_ - .")
	}
	code, hash := newActivationCode()
	if _, err := st.CreateUser(name, admin, hash, now()+activationTTL.Milliseconds()); err != nil {
		if errors.Is(err, ErrDuplicate) {
			return "", fail(http.StatusConflict, "duplicate", "用户名已存在")
		}
		return "", err
	}
	return code, nil
}

func (s *Server) targetUser(r *http.Request) (*User, error) {
	id, err := strconv.ParseInt(r.PathValue("id"), 10, 64)
	if err != nil {
		return nil, badRequest("id 不对")
	}
	u, err := s.store.UserByID(id)
	if errors.Is(err, ErrNotFound) {
		return nil, fail(http.StatusNotFound, "not_found", "用户不存在")
	}
	return u, err
}

func (s *Server) adminResetUser(_ http.ResponseWriter, r *http.Request, _ *User, _ *Session) (any, error) {
	u, err := s.targetUser(r)
	if err != nil {
		return nil, err
	}
	code, hash := newActivationCode()
	if err := s.store.ResetUser(u.ID, hash, now()+activationTTL.Milliseconds()); err != nil {
		return nil, err
	}
	go s.purgeStorage(u.ID) // 旧数据密钥已作废,云端存档再也解不开了
	return map[string]any{"activationCode": code, "expiresInDays": int(activationTTL.Hours() / 24)}, nil
}

type disableReq struct {
	Disabled bool `json:"disabled"`
}

func (s *Server) adminDisableUser(_ http.ResponseWriter, r *http.Request, me *User, _ *Session) (any, error) {
	var req disableReq
	if err := decode(r, &req); err != nil {
		return nil, err
	}
	u, err := s.targetUser(r)
	if err != nil {
		return nil, err
	}
	if u.ID == me.ID {
		return nil, badRequest("不能停用自己")
	}
	return nil, s.store.SetDisabled(u.ID, req.Disabled)
}

func (s *Server) adminDeleteUser(_ http.ResponseWriter, r *http.Request, me *User, _ *Session) (any, error) {
	u, err := s.targetUser(r)
	if err != nil {
		return nil, err
	}
	if u.ID == me.ID {
		return nil, badRequest("不能删除自己")
	}
	s.purgeStorage(u.ID)
	return nil, s.store.DeleteUser(u.ID)
}
