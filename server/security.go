package main

import (
	"crypto/hmac"
	"crypto/rand"
	"crypto/sha256"
	"crypto/subtle"
	"encoding/base64"
	"encoding/hex"
	"errors"
	"net"
	"net/http"
	"strings"
	"sync"
	"time"

	"golang.org/x/crypto/argon2"
)

// 客户端提交的 authKey 是 HKDF(PBKDF2(密码)) 派生出的 32 字节;服务器只存它的 Argon2id 哈希,
// 这样即便数据库泄露,攻击者也要同时跑 PBKDF2 + Argon2 才能尝试猜密码。
const (
	argonTime    = 2
	argonMemory  = 19 * 1024 // KiB,OWASP 推荐的 Argon2id 最低参数
	argonThreads = 1
	keyLen       = 32
)

var errBadKey = errors.New("invalid key")

// decodeKey 解析客户端发来的 base64 32 字节密钥材料。
func decodeKey(b64 string) ([]byte, error) {
	k, err := base64.StdEncoding.DecodeString(b64)
	if err != nil || len(k) != keyLen {
		return nil, errBadKey
	}
	return k, nil
}

// hashKey 返回 (哈希, 盐),均为 base64。
func hashKey(key []byte) (string, string) {
	salt := make([]byte, 16)
	if _, err := rand.Read(salt); err != nil {
		panic(err)
	}
	h := argon2.IDKey(key, salt, argonTime, argonMemory, argonThreads, keyLen)
	return base64.StdEncoding.EncodeToString(h), base64.StdEncoding.EncodeToString(salt)
}

// hmacEqual 常量时间比较两个哈希字符串。
func hmacEqual(a, b string) bool { return subtle.ConstantTimeCompare([]byte(a), []byte(b)) == 1 }

func verifyKey(key []byte, hashB64, saltB64 string) bool {
	salt, err1 := base64.StdEncoding.DecodeString(saltB64)
	want, err2 := base64.StdEncoding.DecodeString(hashB64)
	if err1 != nil || err2 != nil {
		return false
	}
	got := argon2.IDKey(key, salt, argonTime, argonMemory, argonThreads, keyLen)
	return subtle.ConstantTimeCompare(got, want) == 1
}

// dummyVerify 在用户不存在/未激活时也跑一次 Argon2,避免通过响应时间判断用户名是否存在。
func dummyVerify(key []byte) {
	argon2.IDKey(key, []byte("cs2sync-dummy-salt"), argonTime, argonMemory, argonThreads, keyLen)
}

// newToken 生成会话令牌:返回 (给客户端的令牌, 存库的 SHA-256)。令牌本身高熵,SHA-256 足够。
func newToken() (string, string) {
	b := make([]byte, 32)
	if _, err := rand.Read(b); err != nil {
		panic(err)
	}
	t := base64.RawURLEncoding.EncodeToString(b)
	return t, tokenHash(t)
}

func tokenHash(t string) string {
	h := sha256.Sum256([]byte(t))
	return hex.EncodeToString(h[:])
}

// 激活码:去掉易混字符的 12 位,形如 ABCD-EFGH-JKMN。
const codeAlphabet = "ABCDEFGHJKMNPQRSTUVWXYZ23456789"

func newActivationCode() (string, string) {
	b := make([]byte, 12)
	if _, err := rand.Read(b); err != nil {
		panic(err)
	}
	var sb strings.Builder
	for i, v := range b {
		if i > 0 && i%4 == 0 {
			sb.WriteByte('-')
		}
		sb.WriteByte(codeAlphabet[int(v)%len(codeAlphabet)])
	}
	code := sb.String()
	return code, tokenHash(normalizeCode(code))
}

func normalizeCode(c string) string {
	return strings.ToUpper(strings.NewReplacer("-", "", " ", "").Replace(strings.TrimSpace(c)))
}

// fakeSalt 为不存在的用户名生成确定性的伪盐值,prelogin 对存在与否表现一致。
func fakeSalt(secret []byte, username string) string {
	m := hmac.New(sha256.New, secret)
	m.Write([]byte("kdf-salt:" + username))
	return base64.StdEncoding.EncodeToString(m.Sum(nil)[:16])
}

func normalizeUsername(u string) string { return strings.ToLower(strings.TrimSpace(u)) }

func validUsername(u string) bool {
	if len(u) < 2 || len(u) > 32 {
		return false
	}
	for _, c := range u {
		if !(c >= 'a' && c <= 'z' || c >= '0' && c <= '9' || c == '_' || c == '-' || c == '.') {
			return false
		}
	}
	return true
}

// ── 限流:固定窗口计数,够用即可(单副本部署)

type limiter struct {
	mu     sync.Mutex
	window time.Duration
	max    int
	hits   map[string]*bucket
}

type bucket struct {
	start time.Time
	n     int
}

func newLimiter(max int, window time.Duration) *limiter {
	return &limiter{window: window, max: max, hits: map[string]*bucket{}}
}

// Allow 记一次并返回是否仍在限额内。
func (l *limiter) Allow(key string) bool {
	l.mu.Lock()
	defer l.mu.Unlock()
	t := time.Now()
	b := l.hits[key]
	if b == nil || t.Sub(b.start) > l.window {
		b = &bucket{start: t}
		l.hits[key] = b
	}
	b.n++
	if len(l.hits) > 10000 { // 防止被刷爆内存:顺手清掉过期桶
		for k, v := range l.hits {
			if t.Sub(v.start) > l.window {
				delete(l.hits, k)
			}
		}
	}
	return b.n <= l.max
}

// clientIP 取真实客户端地址。入口只放行 Cloudflare 回源(cloudflare-only 中间件),因此信任 CF-Connecting-IP。
func clientIP(r *http.Request, trustCF bool) string {
	if trustCF {
		if ip := strings.TrimSpace(r.Header.Get("CF-Connecting-IP")); ip != "" {
			return ip
		}
	}
	host, _, err := net.SplitHostPort(r.RemoteAddr)
	if err != nil {
		return r.RemoteAddr
	}
	return host
}
