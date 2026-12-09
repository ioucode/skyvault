// cs2sync-server:天际线2 云同步的配置后台。
//
//	cs2sync-server                    启动服务(默认子命令 serve)
//	cs2sync-server create-user NAME [--admin]   建号并打印一次性激活码
//	cs2sync-server reset-user NAME    清空该用户的密钥材料与凭据,打印新激活码
//
// 环境变量:DATABASE_URL(必填,PostgreSQL)、LISTEN(默认 :8080)、TRUST_CF_HEADERS(默认 true);
// 托管存储(可选,Cloudflare R2 等 S3 兼容):STORAGE_ENDPOINT、STORAGE_BUCKET、STORAGE_ACCESS_KEY、STORAGE_SECRET_KEY、
// STORAGE_REGION(默认 auto)、DEFAULT_QUOTA_GB(默认 10);GITHUB_REPO(可选,如 owner/repo)、GITHUB_TOKEN(可选,只读令牌,私有仓库必填)、
// RELEASE_SYNC_INTERVAL(默认 10m):从 GitHub Releases 拉取新版本,需同时启用托管存储。
package main

import (
	"context"
	"embed"
	"encoding/base64"
	"errors"
	"fmt"
	"io/fs"
	"log"
	"net/http"
	"os"
	"os/signal"
	"strconv"
	"strings"
	"sync/atomic"
	"syscall"
	"time"
)

//go:embed web
var webFS embed.FS

func env(k, def string) string {
	if v := os.Getenv(k); v != "" {
		return v
	}
	return def
}

func main() {
	log.SetFlags(log.LstdFlags | log.Lmsgprefix)
	log.SetPrefix("cs2sync ")
	dsn := os.Getenv("DATABASE_URL")
	if dsn == "" {
		log.Fatal("缺少环境变量 DATABASE_URL")
	}
	cmd := "serve"
	if len(os.Args) > 1 {
		cmd = os.Args[1]
	}
	ctx, stop := signal.NotifyContext(context.Background(), os.Interrupt, syscall.SIGTERM)
	defer stop()

	switch cmd {
	case "serve":
		serve(ctx, dsn)
	case "create-user", "reset-user":
		if len(os.Args) < 3 {
			log.Fatalf("用法: %s %s NAME [--admin]", os.Args[0], cmd)
		}
		cctx, cancel := context.WithTimeout(ctx, 30*time.Second)
		defer cancel()
		st, err := OpenStore(cctx, dsn)
		if err != nil {
			log.Fatal(err)
		}
		defer st.Close()
		if cmd == "create-user" {
			admin := len(os.Args) > 3 && os.Args[3] == "--admin"
			code, err := CreateUserWithCode(st, os.Args[2], admin)
			if err != nil {
				log.Fatal(err)
			}
			fmt.Printf("已创建用户 %s(管理员:%v)\n激活码:%s (7 天内有效,只显示这一次)\n", normalizeUsername(os.Args[2]), admin, code)
			return
		}
		u, err := st.UserByName(normalizeUsername(os.Args[2]))
		if err != nil {
			log.Fatalf("找不到用户 %s: %v", os.Args[2], err)
		}
		code, hash := newActivationCode()
		if err := st.ResetUser(u.ID, hash, now()+activationTTL.Milliseconds()); err != nil {
			log.Fatal(err)
		}
		fmt.Printf("已重置用户 %s:密钥材料、会话和云端凭据已清空(偏好保留)\n新激活码:%s (7 天内有效)\n", u.Username, code)
	default:
		log.Fatalf("未知子命令 %q", cmd)
	}
}

func serve(ctx context.Context, dsn string) {
	// 先起 HTTP(/healthz 立即可用,/readyz 与 /api 在连上库之前返回 503),再在后台连库:
	// 共享的 postgres 暂时不可用时本服务只是不就绪,而不会 CrashLoop。
	var ready atomic.Pointer[Server]
	var routes atomic.Pointer[http.ServeMux]
	unavailable := func(w http.ResponseWriter) {
		w.Header().Set("Content-Type", "application/json; charset=utf-8")
		w.WriteHeader(http.StatusServiceUnavailable)
		w.Write([]byte(`{"error":"unavailable","message":"服务正在启动或数据库暂不可用,请稍后再试"}`))
	}
	mux := http.NewServeMux()
	mux.HandleFunc("GET /healthz", func(w http.ResponseWriter, _ *http.Request) { w.Write([]byte("ok")) })
	mux.HandleFunc("GET /readyz", func(w http.ResponseWriter, r *http.Request) {
		srv := ready.Load()
		if srv == nil {
			unavailable(w)
			return
		}
		c, cancel := context.WithTimeout(r.Context(), 2*time.Second)
		defer cancel()
		if err := srv.store.Ping(c); err != nil {
			unavailable(w)
			return
		}
		w.Write([]byte("ok"))
	})
	mux.HandleFunc("/api/", func(w http.ResponseWriter, r *http.Request) {
		if m := routes.Load(); m != nil {
			m.ServeHTTP(w, r)
			return
		}
		unavailable(w)
	})
	web, _ := fs.Sub(webFS, "web")
	mux.Handle("/", securityHeaders(http.FileServerFS(web)))

	httpSrv := &http.Server{
		Addr:              env("LISTEN", ":8080"),
		Handler:           mux,
		ReadHeaderTimeout: 10 * time.Second,
		ReadTimeout:       30 * time.Second,
		WriteTimeout:      60 * time.Second,
		IdleTimeout:       120 * time.Second,
	}
	go func() {
		log.Printf("listening on %s", httpSrv.Addr)
		if err := httpSrv.ListenAndServe(); err != nil && !errors.Is(err, http.ErrServerClosed) {
			log.Fatal(err)
		}
	}()

	st, err := OpenStore(ctx, dsn)
	if err != nil {
		log.Printf("数据库初始化失败: %v", err)
		shutdown(httpSrv)
		return
	}
	defer st.Close()
	secret, err := st.Secret()
	if err != nil {
		log.Fatalf("读取服务端密钥失败: %v", err)
	}
	srv := NewServer(st, secret, env("TRUST_CF_HEADERS", "true") == "true")
	if ep := os.Getenv("STORAGE_ENDPOINT"); ep != "" {
		s3, err := NewS3(ep, os.Getenv("STORAGE_BUCKET"), env("STORAGE_REGION", "auto"), os.Getenv("STORAGE_ACCESS_KEY"), os.Getenv("STORAGE_SECRET_KEY"))
		if err != nil {
			log.Fatal(err)
		}
		srv.s3 = s3
		if gb, err := strconv.ParseFloat(env("DEFAULT_QUOTA_GB", "10"), 64); err == nil && gb > 0 {
			srv.defaultQuota = int64(gb * (1 << 30))
		}
		log.Printf("托管存储已启用:%s/%s,默认配额 %s", ep, os.Getenv("STORAGE_BUCKET"), humanBytes(srv.defaultQuota))
	}
	if key := os.Getenv("AUTHENTIK_JWT_SECRET"); key != "" {
		gw := &gatewayVerifier{
			Secret:   []byte(key),
			Issuer:   os.Getenv("AUTHENTIK_JWT_ISSUER"),
			Audience: os.Getenv("AUTHENTIK_JWT_AUDIENCE"),
		}
		for _, e := range strings.Split(os.Getenv("AUTHENTIK_ALLOWED_EMAILS"), ",") {
			if e = strings.ToLower(strings.TrimSpace(e)); e != "" {
				gw.Emails = append(gw.Emails, e)
			}
		}
		if gw.Issuer == "" || gw.Audience == "" || len(gw.Emails) == 0 || os.Getenv("AUTHENTIK_ADMIN_USERNAME") == "" {
			log.Fatal("设了 AUTHENTIK_JWT_SECRET 还需要 AUTHENTIK_JWT_ISSUER / AUTHENTIK_JWT_AUDIENCE / AUTHENTIK_ALLOWED_EMAILS / AUTHENTIK_ADMIN_USERNAME")
		}
		srv.gw, srv.gwAdmin = gw, normalizeUsername(os.Getenv("AUTHENTIK_ADMIN_USERNAME"))
		log.Printf("网关登录已启用:管理接口映射到管理员 %s", srv.gwAdmin)
	}
	if id := os.Getenv("OIDC_CLIENT_ID"); id != "" {
		key, err := base64.StdEncoding.DecodeString(os.Getenv("OIDC_ESCROW_KEY"))
		if err != nil || len(key) != 32 {
			log.Fatal("OIDC_ESCROW_KEY 必须是 base64 编码的 32 字节")
		}
		users := map[string]string{}
		// OIDC_USERS: 邮箱=用户名,逗号分隔,如 admin@example.com=admin
		for _, pair := range strings.Split(os.Getenv("OIDC_USERS"), ",") {
			if email, name, ok := strings.Cut(strings.TrimSpace(pair), "="); ok {
				users[strings.ToLower(strings.TrimSpace(email))] = normalizeUsername(name)
			}
		}
		pub := strings.TrimRight(os.Getenv("PUBLIC_URL"), "/")
		if os.Getenv("OIDC_ISSUER") == "" || os.Getenv("OIDC_CLIENT_SECRET") == "" || pub == "" || len(users) == 0 {
			log.Fatal("统一认证登录需要 OIDC_ISSUER / OIDC_CLIENT_SECRET / PUBLIC_URL / OIDC_USERS")
		}
		srv.oidc = newOIDC(oidcConfig{Issuer: os.Getenv("OIDC_ISSUER"), ClientID: id, ClientSecret: os.Getenv("OIDC_CLIENT_SECRET"),
			PublicURL: pub, Users: users, EscrowKey: key})
		log.Printf("统一认证登录已启用:%s,%d 个绑定账号", os.Getenv("OIDC_ISSUER"), len(users))
	}
	routes.Store(srv.Routes())
	ready.Store(srv)
	log.Print("数据库已就绪")
	if repo := strings.TrimSpace(os.Getenv("GITHUB_REPO")); srv.s3 != nil && repo != "" {
		srv.github = NewGitHubReleases(repo, os.Getenv("GITHUB_TOKEN"))
		every, err := time.ParseDuration(env("RELEASE_SYNC_INTERVAL", "10m"))
		if err != nil || every < time.Minute {
			every = 10 * time.Minute
		}
		go srv.releaseLoop(ctx, every)
		log.Printf("版本同步已启用:github.com/%s,每 %s 拉取一次", srv.github.repo, every)
	}

	go func() {
		t := time.NewTicker(time.Hour)
		defer t.Stop()
		for {
			select {
			case <-ctx.Done():
				return
			case <-t.C:
				if err := st.PurgeExpired(); err != nil {
					log.Printf("清理过期会话失败: %v", err)
				}
			}
		}
	}()
	<-ctx.Done()
	shutdown(httpSrv)
}

func shutdown(s *http.Server) {
	c, cancel := context.WithTimeout(context.Background(), 10*time.Second)
	defer cancel()
	_ = s.Shutdown(c)
}

// securityHeaders:网页后台在浏览器里处理明文凭据,CSP 只允许同源脚本,杜绝第三方脚本注入。
func securityHeaders(h http.Handler) http.Handler {
	return http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		hd := w.Header()
		hd.Set("Content-Security-Policy", "default-src 'self'; script-src 'self'; style-src 'self'; img-src 'self' data:; "+
			"connect-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action 'self'")
		hd.Set("X-Content-Type-Options", "nosniff")
		hd.Set("Referrer-Policy", "no-referrer")
		hd.Set("X-Frame-Options", "DENY")
		hd.Set("Strict-Transport-Security", "max-age=31536000")
		h.ServeHTTP(w, r)
	})
}
