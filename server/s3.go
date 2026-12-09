package main

import (
	"context"
	"crypto/hmac"
	"crypto/sha256"
	"encoding/hex"
	"fmt"
	"io"
	"net/http"
	"net/url"
	"sort"
	"strconv"
	"strings"
	"time"
)

// S3 是只够本服务用的最小 S3 客户端(Cloudflare R2 兼容):SigV4 预签名 URL,以及 HEAD / DELETE。
// 文件本体由客户端拿预签名 URL 直连存储,不经过本服务和 Cloudflare 代理。
type S3 struct {
	endpoint *url.URL // 如 https://<account>.r2.cloudflarestorage.com
	bucket   string   // path-style;为空表示 endpoint 已是虚拟主机形式
	region   string
	ak, sk   string
	http     *http.Client
}

func NewS3(endpoint, bucket, region, ak, sk string) (*S3, error) {
	u, err := url.Parse(strings.TrimRight(endpoint, "/"))
	if err != nil || u.Scheme != "https" && u.Scheme != "http" || u.Host == "" {
		return nil, fmt.Errorf("存储 endpoint 无效: %q", endpoint)
	}
	if region == "" {
		region = "auto"
	}
	return &S3{endpoint: u, bucket: bucket, region: region, ak: ak, sk: sk, http: &http.Client{Timeout: 30 * time.Second}}, nil
}

// uriEncode 按 SigV4 规则编码:只保留 A-Z a-z 0-9 - _ . ~,keepSlash 时保留 '/'。
func uriEncode(s string, keepSlash bool) string {
	var b strings.Builder
	for i := 0; i < len(s); i++ {
		c := s[i]
		switch {
		case c >= 'A' && c <= 'Z', c >= 'a' && c <= 'z', c >= '0' && c <= '9', c == '-', c == '_', c == '.', c == '~':
			b.WriteByte(c)
		case c == '/' && keepSlash:
			b.WriteByte(c)
		default:
			fmt.Fprintf(&b, "%%%02X", c)
		}
	}
	return b.String()
}

func (c *S3) canonicalURI(key string) string {
	p := strings.TrimRight(c.endpoint.Path, "/")
	if c.bucket != "" {
		p += "/" + uriEncode(c.bucket, false)
	}
	return p + "/" + uriEncode(key, true)
}

func canonicalQuery(q url.Values) string {
	keys := make([]string, 0, len(q))
	for k := range q {
		keys = append(keys, k)
	}
	sort.Strings(keys)
	parts := make([]string, 0, len(keys))
	for _, k := range keys {
		for _, v := range q[k] {
			parts = append(parts, uriEncode(k, false)+"="+uriEncode(v, false))
		}
	}
	return strings.Join(parts, "&")
}

func hmacSHA256(key []byte, data string) []byte {
	m := hmac.New(sha256.New, key)
	m.Write([]byte(data))
	return m.Sum(nil)
}

func sha256Hex(s string) string {
	h := sha256.Sum256([]byte(s))
	return hex.EncodeToString(h[:])
}

func (c *S3) signature(t time.Time, canonicalRequest string) (scope, sig string) {
	date := t.Format("20060102")
	scope = date + "/" + c.region + "/s3/aws4_request"
	sts := "AWS4-HMAC-SHA256\n" + t.Format("20060102T150405Z") + "\n" + scope + "\n" + sha256Hex(canonicalRequest)
	k := hmacSHA256([]byte("AWS4"+c.sk), date)
	k = hmacSHA256(k, c.region)
	k = hmacSHA256(k, "s3")
	k = hmacSHA256(k, "aws4_request")
	return scope, hex.EncodeToString(hmacSHA256(k, sts))
}

// Presign 生成预签名 URL(只签 host 头,载荷不签)。
func (c *S3) Presign(method, key string, expires time.Duration, now time.Time) string {
	t := now.UTC()
	date := t.Format("20060102")
	q := url.Values{
		"X-Amz-Algorithm":     {"AWS4-HMAC-SHA256"},
		"X-Amz-Credential":    {c.ak + "/" + date + "/" + c.region + "/s3/aws4_request"},
		"X-Amz-Date":          {t.Format("20060102T150405Z")},
		"X-Amz-Expires":       {strconv.Itoa(int(expires.Seconds()))},
		"X-Amz-SignedHeaders": {"host"},
	}
	uri := c.canonicalURI(key)
	cq := canonicalQuery(q)
	creq := method + "\n" + uri + "\n" + cq + "\nhost:" + c.endpoint.Host + "\n\nhost\nUNSIGNED-PAYLOAD"
	_, sig := c.signature(t, creq)
	return c.endpoint.Scheme + "://" + c.endpoint.Host + uri + "?" + cq + "&X-Amz-Signature=" + sig
}

// do 发一个头部签名的请求(HEAD / DELETE,无请求体)。
func (c *S3) do(ctx context.Context, method, key string) (*http.Response, error) {
	t := time.Now().UTC()
	uri := c.canonicalURI(key)
	amzDate := t.Format("20060102T150405Z")
	creq := method + "\n" + uri + "\n\nhost:" + c.endpoint.Host + "\nx-amz-content-sha256:UNSIGNED-PAYLOAD\nx-amz-date:" + amzDate +
		"\n\nhost;x-amz-content-sha256;x-amz-date\nUNSIGNED-PAYLOAD"
	scope, sig := c.signature(t, creq)
	req, err := http.NewRequestWithContext(ctx, method, c.endpoint.Scheme+"://"+c.endpoint.Host+uri, nil)
	if err != nil {
		return nil, err
	}
	req.Header.Set("x-amz-content-sha256", "UNSIGNED-PAYLOAD")
	req.Header.Set("x-amz-date", amzDate)
	req.Header.Set("Authorization", "AWS4-HMAC-SHA256 Credential="+c.ak+"/"+scope+
		", SignedHeaders=host;x-amz-content-sha256;x-amz-date, Signature="+sig)
	return c.http.Do(req)
}

// Put 服务端直接上传(发布新版本时用),载荷不签名。
func (c *S3) Put(ctx context.Context, key string, body io.Reader, size int64) error {
	t := time.Now().UTC()
	uri := c.canonicalURI(key)
	amzDate := t.Format("20060102T150405Z")
	creq := "PUT\n" + uri + "\n\nhost:" + c.endpoint.Host + "\nx-amz-content-sha256:UNSIGNED-PAYLOAD\nx-amz-date:" + amzDate +
		"\n\nhost;x-amz-content-sha256;x-amz-date\nUNSIGNED-PAYLOAD"
	scope, sig := c.signature(t, creq)
	req, err := http.NewRequestWithContext(ctx, http.MethodPut, c.endpoint.Scheme+"://"+c.endpoint.Host+uri, body)
	if err != nil {
		return err
	}
	req.ContentLength = size
	req.Header.Set("Content-Type", "application/octet-stream")
	req.Header.Set("x-amz-content-sha256", "UNSIGNED-PAYLOAD")
	req.Header.Set("x-amz-date", amzDate)
	req.Header.Set("Authorization", "AWS4-HMAC-SHA256 Credential="+c.ak+"/"+scope+
		", SignedHeaders=host;x-amz-content-sha256;x-amz-date, Signature="+sig)
	client := &http.Client{Timeout: 10 * time.Minute}
	resp, err := client.Do(req)
	if err != nil {
		return err
	}
	defer resp.Body.Close()
	if resp.StatusCode >= 300 {
		b, _ := io.ReadAll(io.LimitReader(resp.Body, 300))
		return fmt.Errorf("存储 PUT %s: HTTP %d %s", key, resp.StatusCode, b)
	}
	return nil
}

// Head 返回对象大小;不存在返回 (-1, nil)。
func (c *S3) Head(ctx context.Context, key string) (int64, error) {
	resp, err := c.do(ctx, http.MethodHead, key)
	if err != nil {
		return 0, err
	}
	defer resp.Body.Close()
	switch {
	case resp.StatusCode == http.StatusNotFound:
		return -1, nil
	case resp.StatusCode >= 300:
		return 0, fmt.Errorf("存储 HEAD %s: HTTP %d", key, resp.StatusCode)
	}
	return resp.ContentLength, nil
}

func (c *S3) Delete(ctx context.Context, key string) error {
	resp, err := c.do(ctx, http.MethodDelete, key)
	if err != nil {
		return err
	}
	defer resp.Body.Close()
	if resp.StatusCode >= 300 && resp.StatusCode != http.StatusNotFound {
		return fmt.Errorf("存储 DELETE %s: HTTP %d", key, resp.StatusCode)
	}
	return nil
}
