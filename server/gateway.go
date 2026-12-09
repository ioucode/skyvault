package main

import (
	"crypto/hmac"
	"crypto/sha256"
	"encoding/base64"
	"encoding/json"
	"errors"
	"slices"
	"strings"
	"time"
)

// gatewayHeader is set by Traefik forwardAuth after Authentik has authenticated
// the browser. Traefik overwrites any client-supplied copy (authResponseHeaders),
// so only requests that went through the gateway carry a real one.
const gatewayHeader = "X-authentik-jwt"

// gatewayVerifier verifies the Authentik forwardAuth JWT. Authentik forces proxy
// providers to sign with HS256 using the provider's client_secret, so Secret
// is that value (FORWARD_AUTH_CLIENT_SECRET in the cluster).
type gatewayVerifier struct {
	Secret   []byte
	Issuer   string
	Audience string
	Emails   []string // allowed users (lowercase); empty = deny everyone
	Now      func() time.Time
}

type gatewayClaims struct {
	Iss   string          `json:"iss"`
	Aud   json.RawMessage `json:"aud"`
	Exp   int64           `json:"exp"`
	Nbf   int64           `json:"nbf"`
	Email string          `json:"email"`
}

// Verify returns the authenticated email when token is a valid, unexpired
// HS256 JWT for this issuer/audience whose email is allowed.
func (g *gatewayVerifier) Verify(token string) (string, error) {
	if g == nil || len(g.Secret) == 0 {
		return "", errors.New("gateway auth disabled")
	}
	parts := strings.Split(token, ".")
	if len(parts) != 3 {
		return "", errors.New("malformed token")
	}
	var hdr struct {
		Alg string `json:"alg"`
	}
	if err := decodeJWTSegment(parts[0], &hdr); err != nil || hdr.Alg != "HS256" {
		return "", errors.New("unsupported alg")
	}
	mac := hmac.New(sha256.New, g.Secret)
	mac.Write([]byte(parts[0] + "." + parts[1]))
	sig, err := base64.RawURLEncoding.DecodeString(parts[2])
	if err != nil || !hmac.Equal(sig, mac.Sum(nil)) {
		return "", errors.New("bad signature")
	}
	var c gatewayClaims
	if err := decodeJWTSegment(parts[1], &c); err != nil {
		return "", errors.New("bad claims")
	}
	now := time.Now
	if g.Now != nil {
		now = g.Now
	}
	const leeway = 60
	t := now().Unix()
	switch {
	case c.Iss != g.Issuer:
		return "", errors.New("wrong issuer")
	case !gatewayAudienceHas(c.Aud, g.Audience):
		return "", errors.New("wrong audience")
	case c.Exp == 0 || t > c.Exp+leeway:
		return "", errors.New("expired")
	case c.Nbf != 0 && t+leeway < c.Nbf:
		return "", errors.New("not yet valid")
	}
	email := strings.ToLower(strings.TrimSpace(c.Email))
	if email == "" || !slices.Contains(g.Emails, email) {
		return "", errors.New("user not allowed")
	}
	return email, nil
}

func decodeJWTSegment(seg string, v any) error {
	b, err := base64.RawURLEncoding.DecodeString(seg)
	if err != nil {
		return err
	}
	return json.Unmarshal(b, v)
}

// audienceHas accepts aud as a string or an array of strings (RFC 7519 §4.1.3).
func gatewayAudienceHas(raw json.RawMessage, want string) bool {
	if want == "" {
		return false
	}
	var one string
	if json.Unmarshal(raw, &one) == nil {
		return one == want
	}
	var many []string
	return json.Unmarshal(raw, &many) == nil && slices.Contains(many, want)
}

