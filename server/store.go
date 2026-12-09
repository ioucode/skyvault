package main

import (
	"context"
	"crypto/rand"
	"database/sql"
	"encoding/base64"
	"errors"
	"fmt"
	"log"
	"strings"
	"time"

	"github.com/jackc/pgx/v5/pgconn"
	_ "github.com/jackc/pgx/v5/stdlib"
)

const schema = `
CREATE TABLE IF NOT EXISTS meta(k TEXT PRIMARY KEY, v TEXT NOT NULL);
CREATE TABLE IF NOT EXISTS users(
  id BIGSERIAL PRIMARY KEY,
  username TEXT UNIQUE NOT NULL,
  is_admin BOOLEAN NOT NULL DEFAULT FALSE,
  disabled BOOLEAN NOT NULL DEFAULT FALSE,
  kdf_salt TEXT NOT NULL,
  kdf_iter INTEGER NOT NULL,
  auth_hash TEXT, auth_salt TEXT,
  wrapped_key_pw TEXT, wrapped_key_rc TEXT,
  recovery_hash TEXT, recovery_salt TEXT,
  activation_hash TEXT, activation_expires BIGINT,
  created BIGINT NOT NULL, updated BIGINT NOT NULL);
CREATE TABLE IF NOT EXISTS sessions(
  id BIGSERIAL PRIMARY KEY,
  user_id BIGINT NOT NULL REFERENCES users(id) ON DELETE CASCADE,
  token_hash TEXT UNIQUE NOT NULL,
  kind TEXT NOT NULL DEFAULT 'session',
  device TEXT NOT NULL,
  created BIGINT NOT NULL, last_seen BIGINT NOT NULL, expires BIGINT NOT NULL);
CREATE INDEX IF NOT EXISTS sessions_user ON sessions(user_id);
CREATE TABLE IF NOT EXISTS profiles(
  user_id BIGINT PRIMARY KEY REFERENCES users(id) ON DELETE CASCADE,
  settings TEXT NOT NULL, secrets TEXT NOT NULL,
  version BIGINT NOT NULL, updated BIGINT NOT NULL, updated_by TEXT NOT NULL);
ALTER TABLE users ADD COLUMN IF NOT EXISTS quota_bytes BIGINT;
-- 统一认证(OIDC)登录用的托管数据密钥:OIDC_ESCROW_KEY 封装,密钥本身不在库里
CREATE TABLE IF NOT EXISTS key_escrow(user_id BIGINT PRIMARY KEY REFERENCES users(id) ON DELETE CASCADE, sealed TEXT NOT NULL, updated BIGINT NOT NULL);
CREATE TABLE IF NOT EXISTS storage_objects(
  user_id BIGINT NOT NULL REFERENCES users(id) ON DELETE CASCADE,
  path TEXT NOT NULL, size BIGINT NOT NULL, updated BIGINT NOT NULL,
  PRIMARY KEY(user_id, path));
CREATE TABLE IF NOT EXISTS mod_lists(
  user_id BIGINT NOT NULL REFERENCES users(id) ON DELETE CASCADE,
  device_id TEXT NOT NULL, device_name TEXT NOT NULL, mods TEXT NOT NULL, updated BIGINT NOT NULL,
  PRIMARY KEY(user_id, device_id));
CREATE TABLE IF NOT EXISTS notes(
  id BIGSERIAL PRIMARY KEY,
  user_id BIGINT NOT NULL REFERENCES users(id) ON DELETE CASCADE,
  blob TEXT NOT NULL, created BIGINT NOT NULL, updated BIGINT NOT NULL);
CREATE INDEX IF NOT EXISTS notes_user ON notes(user_id);
CREATE TABLE IF NOT EXISTS releases(
  version TEXT PRIMARY KEY,
  sha256 TEXT NOT NULL, size BIGINT NOT NULL, notes TEXT NOT NULL DEFAULT '',
  object_key TEXT NOT NULL, created BIGINT NOT NULL);
CREATE TABLE IF NOT EXISTS devices(
  user_id BIGINT NOT NULL REFERENCES users(id) ON DELETE CASCADE,
  device_id TEXT NOT NULL, name TEXT NOT NULL,
  app_version TEXT NOT NULL DEFAULT '', state TEXT NOT NULL DEFAULT '',
  last_sync BIGINT NOT NULL DEFAULT 0, last_manifest TEXT NOT NULL DEFAULT '',
  last_seen BIGINT NOT NULL,
  PRIMARY KEY(user_id, device_id));
CREATE TABLE IF NOT EXISTS update_reports(
  id BIGSERIAL PRIMARY KEY,
  from_version TEXT NOT NULL, to_version TEXT NOT NULL,
  outcome TEXT NOT NULL, reason TEXT NOT NULL DEFAULT '',
  created BIGINT NOT NULL);
CREATE INDEX IF NOT EXISTS update_reports_to ON update_reports(to_version);
`

// DefaultKdfIterations 是 PBKDF2-SHA256 的迭代次数(OWASP 建议值)。客户端按服务器返回的值派生。
const DefaultKdfIterations = 600000

var (
	ErrNotFound  = errors.New("not found")
	ErrDuplicate = errors.New("duplicate")
)

type Store struct{ db *sql.DB }

type User struct {
	ID                int64
	Username          string
	IsAdmin           bool
	Disabled          bool
	KdfSalt           string
	KdfIter           int
	AuthHash          sql.NullString
	AuthSalt          sql.NullString
	WrappedKeyPw      sql.NullString
	WrappedKeyRc      sql.NullString
	RecoveryHash      sql.NullString
	RecoverySalt      sql.NullString
	ActivationHash    sql.NullString
	ActivationExpires sql.NullInt64
	Created           int64
}

func (u *User) Activated() bool { return u.AuthHash.Valid && u.AuthHash.String != "" }

type Session struct {
	ID       int64
	UserID   int64
	Kind     string
	Device   string
	Created  int64
	LastSeen int64
	Expires  int64
}

type Profile struct {
	Settings  string
	Secrets   string
	Version   int64
	Updated   int64
	UpdatedBy string
}

type Device struct {
	DeviceID     string `json:"deviceId"`
	Name         string `json:"name"`
	AppVersion   string `json:"appVersion"`
	State        string `json:"state"`
	LastSync     int64  `json:"lastSync"`
	LastManifest string `json:"lastManifest"`
	LastSeen     int64  `json:"lastSeen"`
}

// OpenStore 连接 PostgreSQL。数据库是集群共享的,可能暂时不可用:
// 这里会一直退避重试直到连上(或 ctx 取消),而不是直接退出导致 CrashLoop。
func OpenStore(ctx context.Context, dsn string) (*Store, error) {
	db, err := sql.Open("pgx", dsn)
	if err != nil {
		return nil, err
	}
	db.SetMaxOpenConns(10)
	db.SetMaxIdleConns(2)
	db.SetConnMaxIdleTime(5 * time.Minute)
	delay := time.Second
	for {
		pctx, cancel := context.WithTimeout(ctx, 5*time.Second)
		err = db.PingContext(pctx)
		cancel()
		if err == nil {
			break
		}
		log.Printf("数据库暂不可用,%s 后重试: %v", delay, err)
		select {
		case <-ctx.Done():
			db.Close()
			return nil, ctx.Err()
		case <-time.After(delay):
		}
		if delay < 30*time.Second {
			delay *= 2
		}
	}
	if _, err := db.ExecContext(ctx, schema); err != nil {
		db.Close()
		return nil, fmt.Errorf("init schema: %w", err)
	}
	return &Store{db: db}, nil
}

func (s *Store) Close() error { return s.db.Close() }

func (s *Store) Ping(ctx context.Context) error { return s.db.PingContext(ctx) }

func now() int64 { return time.Now().UnixMilli() }

func randomB64(n int) string {
	b := make([]byte, n)
	if _, err := rand.Read(b); err != nil {
		panic(err)
	}
	return base64.StdEncoding.EncodeToString(b)
}

func isUnique(err error) bool {
	var pg *pgconn.PgError
	return errors.As(err, &pg) && pg.Code == "23505"
}

// Secret 返回(首次则生成)持久化在库里的服务端密钥,用于为不存在的用户名生成确定性的伪盐值。
func (s *Store) Secret() ([]byte, error) {
	if _, err := s.db.Exec(`INSERT INTO meta(k,v) VALUES('server_secret',$1) ON CONFLICT (k) DO NOTHING`, randomB64(32)); err != nil {
		return nil, err
	}
	var v string
	if err := s.db.QueryRow(`SELECT v FROM meta WHERE k='server_secret'`).Scan(&v); err != nil {
		return nil, err
	}
	return base64.StdEncoding.DecodeString(v)
}

const userCols = `id, username, is_admin, disabled, kdf_salt, kdf_iter, auth_hash, auth_salt, wrapped_key_pw, wrapped_key_rc,
  recovery_hash, recovery_salt, activation_hash, activation_expires, created`

func scanUser(row interface{ Scan(...any) error }) (*User, error) {
	u := &User{}
	err := row.Scan(&u.ID, &u.Username, &u.IsAdmin, &u.Disabled, &u.KdfSalt, &u.KdfIter, &u.AuthHash, &u.AuthSalt,
		&u.WrappedKeyPw, &u.WrappedKeyRc, &u.RecoveryHash, &u.RecoverySalt, &u.ActivationHash, &u.ActivationExpires, &u.Created)
	if errors.Is(err, sql.ErrNoRows) {
		return nil, ErrNotFound
	}
	return u, err
}

func (s *Store) UserByName(name string) (*User, error) {
	return scanUser(s.db.QueryRow(`SELECT `+userCols+` FROM users WHERE username=$1`, name))
}

func (s *Store) UserByID(id int64) (*User, error) {
	return scanUser(s.db.QueryRow(`SELECT `+userCols+` FROM users WHERE id=$1`, id))
}

func (s *Store) ListUsers() ([]*User, error) {
	rows, err := s.db.Query(`SELECT ` + userCols + ` FROM users ORDER BY id`)
	if err != nil {
		return nil, err
	}
	defer rows.Close()
	var list []*User
	for rows.Next() {
		u, err := scanUser(rows)
		if err != nil {
			return nil, err
		}
		list = append(list, u)
	}
	return list, rows.Err()
}

// CreateUser 建一个待激活的用户;激活码的哈希与有效期由调用方给出。
func (s *Store) CreateUser(name string, admin bool, activationHash string, expires int64) (int64, error) {
	t := now()
	var id int64
	err := s.db.QueryRow(`INSERT INTO users(username,is_admin,kdf_salt,kdf_iter,activation_hash,activation_expires,created,updated)
		VALUES($1,$2,$3,$4,$5,$6,$7,$7) RETURNING id`, name, admin, randomB64(16), DefaultKdfIterations, activationHash, expires, t).Scan(&id)
	if isUnique(err) {
		return 0, ErrDuplicate
	}
	return id, err
}

// ResetUser 清掉用户的全部密钥材料、会话和加密凭据(偏好保留),换一个新激活码。
func (s *Store) ResetUser(id int64, activationHash string, expires int64) error {
	tx, err := s.db.Begin()
	if err != nil {
		return err
	}
	defer tx.Rollback()
	t := now()
	if _, err := tx.Exec(`UPDATE users SET kdf_salt=$1, auth_hash=NULL, auth_salt=NULL, wrapped_key_pw=NULL, wrapped_key_rc=NULL,
		recovery_hash=NULL, recovery_salt=NULL, activation_hash=$2, activation_expires=$3, updated=$4 WHERE id=$5`,
		randomB64(16), activationHash, expires, t, id); err != nil {
		return err
	}
	if _, err := tx.Exec(`DELETE FROM sessions WHERE user_id=$1`, id); err != nil {
		return err
	}
	// 数据密钥作废,托管的那份也一起删
	if _, err := tx.Exec(`DELETE FROM key_escrow WHERE user_id=$1`, id); err != nil {
		return err
	}
	if _, err := tx.Exec(`UPDATE profiles SET secrets='', version=version+1, updated=$1, updated_by='admin-reset' WHERE user_id=$2`, t, id); err != nil {
		return err
	}
	return tx.Commit()
}

func (s *Store) Activate(id int64, authHash, authSalt, wrappedPw, wrappedRc, recoveryHash, recoverySalt string) error {
	_, err := s.db.Exec(`UPDATE users SET auth_hash=$1, auth_salt=$2, wrapped_key_pw=$3, wrapped_key_rc=$4, recovery_hash=$5, recovery_salt=$6,
		activation_hash=NULL, activation_expires=NULL, updated=$7 WHERE id=$8`,
		authHash, authSalt, wrappedPw, wrappedRc, recoveryHash, recoverySalt, now(), id)
	return err
}

func (s *Store) SetPassword(id int64, authHash, authSalt, wrappedPw string) error {
	_, err := s.db.Exec(`UPDATE users SET auth_hash=$1, auth_salt=$2, wrapped_key_pw=$3, updated=$4 WHERE id=$5`, authHash, authSalt, wrappedPw, now(), id)
	return err
}

func (s *Store) SetRecovery(id int64, wrappedRc, recoveryHash, recoverySalt string) error {
	_, err := s.db.Exec(`UPDATE users SET wrapped_key_rc=$1, recovery_hash=$2, recovery_salt=$3, updated=$4 WHERE id=$5`,
		wrappedRc, recoveryHash, recoverySalt, now(), id)
	return err
}

func (s *Store) SetDisabled(id int64, disabled bool) error {
	if _, err := s.db.Exec(`UPDATE users SET disabled=$1, updated=$2 WHERE id=$3`, disabled, now(), id); err != nil {
		return err
	}
	if disabled {
		_, err := s.db.Exec(`DELETE FROM sessions WHERE user_id=$1`, id)
		return err
	}
	return nil
}

func (s *Store) DeleteUser(id int64) error {
	_, err := s.db.Exec(`DELETE FROM users WHERE id=$1`, id)
	return err
}

// ── 会话

func (s *Store) CreateSession(userID int64, tokenHash, kind, device string, ttl time.Duration) (int64, error) {
	t := now()
	var id int64
	err := s.db.QueryRow(`INSERT INTO sessions(user_id,token_hash,kind,device,created,last_seen,expires) VALUES($1,$2,$3,$4,$5,$5,$6) RETURNING id`,
		userID, tokenHash, kind, device, t, t+ttl.Milliseconds()).Scan(&id)
	return id, err
}

func (s *Store) SessionByHash(tokenHash, kind string) (*Session, error) {
	se := &Session{}
	err := s.db.QueryRow(`SELECT id,user_id,kind,device,created,last_seen,expires FROM sessions WHERE token_hash=$1 AND kind=$2`,
		tokenHash, kind).Scan(&se.ID, &se.UserID, &se.Kind, &se.Device, &se.Created, &se.LastSeen, &se.Expires)
	if errors.Is(err, sql.ErrNoRows) {
		return nil, ErrNotFound
	}
	return se, err
}

func (s *Store) TouchSession(id int64, lastSeen, expires int64) error {
	_, err := s.db.Exec(`UPDATE sessions SET last_seen=$1, expires=$2 WHERE id=$3`, lastSeen, expires, id)
	return err
}

func (s *Store) ListSessions(userID int64) ([]*Session, error) {
	rows, err := s.db.Query(`SELECT id,user_id,kind,device,created,last_seen,expires FROM sessions
		WHERE user_id=$1 AND kind='session' ORDER BY last_seen DESC`, userID)
	if err != nil {
		return nil, err
	}
	defer rows.Close()
	var list []*Session
	for rows.Next() {
		se := &Session{}
		if err := rows.Scan(&se.ID, &se.UserID, &se.Kind, &se.Device, &se.Created, &se.LastSeen, &se.Expires); err != nil {
			return nil, err
		}
		list = append(list, se)
	}
	return list, rows.Err()
}

func (s *Store) DeleteSession(userID, id int64) error {
	_, err := s.db.Exec(`DELETE FROM sessions WHERE user_id=$1 AND id=$2`, userID, id)
	return err
}

// DeleteSessionsExcept 注销该用户除 keep 以外的所有会话(含找回密码用的临时令牌)。
func (s *Store) DeleteSessionsExcept(userID, keep int64) error {
	_, err := s.db.Exec(`DELETE FROM sessions WHERE user_id=$1 AND id<>$2`, userID, keep)
	return err
}

func (s *Store) PurgeExpired() error {
	_, err := s.db.Exec(`DELETE FROM sessions WHERE expires<$1`, now())
	return err
}

// ── 配置

func (s *Store) GetProfile(userID int64) (*Profile, error) {
	p := &Profile{}
	err := s.db.QueryRow(`SELECT settings,secrets,version,updated,updated_by FROM profiles WHERE user_id=$1`, userID).
		Scan(&p.Settings, &p.Secrets, &p.Version, &p.Updated, &p.UpdatedBy)
	if errors.Is(err, sql.ErrNoRows) {
		return &Profile{Settings: "{}", Secrets: ""}, nil
	}
	return p, err
}

// PutProfile 乐观并发:只有当前版本等于 baseVersion 时才写入,返回写入后的版本;冲突返回 (当前版本, false)。
func (s *Store) PutProfile(userID, baseVersion int64, settings, secrets, by string) (int64, bool, error) {
	tx, err := s.db.Begin()
	if err != nil {
		return 0, false, err
	}
	defer tx.Rollback()
	var cur int64
	err = tx.QueryRow(`SELECT version FROM profiles WHERE user_id=$1 FOR UPDATE`, userID).Scan(&cur)
	if errors.Is(err, sql.ErrNoRows) {
		cur = 0
	} else if err != nil {
		return 0, false, err
	}
	if cur != baseVersion {
		return cur, false, nil
	}
	next := cur + 1
	if _, err := tx.Exec(`INSERT INTO profiles(user_id,settings,secrets,version,updated,updated_by) VALUES($1,$2,$3,$4,$5,$6)
		ON CONFLICT (user_id) DO UPDATE SET settings=EXCLUDED.settings, secrets=EXCLUDED.secrets, version=EXCLUDED.version,
		updated=EXCLUDED.updated, updated_by=EXCLUDED.updated_by`, userID, settings, secrets, next, now(), by); err != nil {
		if isUnique(err) { // 两个首次写入并发:另一个先插进去了
			return cur + 1, false, nil
		}
		return 0, false, err
	}
	return next, true, tx.Commit()
}

// ── 设备

func (s *Store) UpsertDevice(userID int64, d Device) error {
	_, err := s.db.Exec(`INSERT INTO devices(user_id,device_id,name,app_version,state,last_sync,last_manifest,last_seen) VALUES($1,$2,$3,$4,$5,$6,$7,$8)
		ON CONFLICT (user_id,device_id) DO UPDATE SET name=EXCLUDED.name, app_version=EXCLUDED.app_version, state=EXCLUDED.state,
		last_sync=CASE WHEN EXCLUDED.last_sync>0 THEN EXCLUDED.last_sync ELSE devices.last_sync END,
		last_manifest=CASE WHEN EXCLUDED.last_manifest<>'' THEN EXCLUDED.last_manifest ELSE devices.last_manifest END,
		last_seen=EXCLUDED.last_seen`,
		userID, d.DeviceID, d.Name, d.AppVersion, d.State, d.LastSync, d.LastManifest, now())
	return err
}

func (s *Store) ListDevices(userID int64) ([]Device, error) {
	rows, err := s.db.Query(`SELECT device_id,name,app_version,state,last_sync,last_manifest,last_seen FROM devices
		WHERE user_id=$1 ORDER BY last_seen DESC`, userID)
	if err != nil {
		return nil, err
	}
	defer rows.Close()
	list := []Device{}
	for rows.Next() {
		var d Device
		if err := rows.Scan(&d.DeviceID, &d.Name, &d.AppVersion, &d.State, &d.LastSync, &d.LastManifest, &d.LastSeen); err != nil {
			return nil, err
		}
		list = append(list, d)
	}
	return list, rows.Err()
}

func (s *Store) DeleteDevice(userID int64, deviceID string) error {
	_, err := s.db.Exec(`DELETE FROM devices WHERE user_id=$1 AND device_id=$2`, userID, deviceID)
	return err
}

// ── 托管存储(对象本体在 R2,库里只记登记信息与用量)

type StoredObject struct {
	Path    string `json:"name"`
	Size    int64  `json:"size"`
	Updated int64  `json:"updated"` // 毫秒;客户端清理旧版本时据此避开刚上传的对象
}

func (s *Store) Quota(userID int64, def int64) (int64, error) {
	var q sql.NullInt64
	if err := s.db.QueryRow(`SELECT quota_bytes FROM users WHERE id=$1`, userID).Scan(&q); err != nil {
		return 0, err
	}
	if q.Valid {
		return q.Int64, nil
	}
	return def, nil
}

func (s *Store) SetQuota(userID int64, bytes *int64) error {
	_, err := s.db.Exec(`UPDATE users SET quota_bytes=$1, updated=$2 WHERE id=$3`, bytes, now(), userID)
	return err
}

func (s *Store) Usage(userID int64) (int64, error) {
	var n sql.NullInt64
	err := s.db.QueryRow(`SELECT SUM(size) FROM storage_objects WHERE user_id=$1`, userID).Scan(&n)
	return n.Int64, err
}

func (s *Store) ObjectSize(userID int64, path string) (int64, bool, error) {
	var n int64
	err := s.db.QueryRow(`SELECT size FROM storage_objects WHERE user_id=$1 AND path=$2`, userID, path).Scan(&n)
	if errors.Is(err, sql.ErrNoRows) {
		return 0, false, nil
	}
	return n, err == nil, err
}

func (s *Store) PutObject(userID int64, path string, size int64) error {
	_, err := s.db.Exec(`INSERT INTO storage_objects(user_id,path,size,updated) VALUES($1,$2,$3,$4)
		ON CONFLICT (user_id,path) DO UPDATE SET size=EXCLUDED.size, updated=EXCLUDED.updated`, userID, path, size, now())
	return err
}

func (s *Store) DeleteObject(userID int64, path string) error {
	_, err := s.db.Exec(`DELETE FROM storage_objects WHERE user_id=$1 AND path=$2`, userID, path)
	return err
}

// ListObjects 列出某目录下的直接子对象(不含更深层)。
func (s *Store) ListObjects(userID int64, dir string) ([]StoredObject, error) {
	prefix := strings.TrimSuffix(dir, "/") + "/"
	rows, err := s.db.Query(`SELECT path,size,updated FROM storage_objects WHERE user_id=$1 AND starts_with(path, $2) ORDER BY path`, userID, prefix)
	if err != nil {
		return nil, err
	}
	defer rows.Close()
	list := []StoredObject{}
	for rows.Next() {
		var o StoredObject
		if err := rows.Scan(&o.Path, &o.Size, &o.Updated); err != nil {
			return nil, err
		}
		rest := o.Path[len(prefix):]
		if rest == "" || strings.Contains(rest, "/") {
			continue
		}
		o.Path = rest
		list = append(list, o)
	}
	return list, rows.Err()
}

func (s *Store) AllObjectPaths(userID int64) ([]string, error) {
	rows, err := s.db.Query(`SELECT path FROM storage_objects WHERE user_id=$1`, userID)
	if err != nil {
		return nil, err
	}
	defer rows.Close()
	var list []string
	for rows.Next() {
		var p string
		if err := rows.Scan(&p); err != nil {
			return nil, err
		}
		list = append(list, p)
	}
	return list, rows.Err()
}

func (s *Store) DeleteAllObjects(userID int64) error {
	_, err := s.db.Exec(`DELETE FROM storage_objects WHERE user_id=$1`, userID)
	return err
}

// ── Paradox Mods 订阅清单(只记 ID 与版本,不存 mod 文件)

type ModList struct {
	DeviceID   string `json:"deviceId"`
	DeviceName string `json:"deviceName"`
	Mods       string `json:"-"`
	Updated    int64  `json:"updated"`
}

func (s *Store) PutModList(userID int64, deviceID, deviceName, mods string) error {
	_, err := s.db.Exec(`INSERT INTO mod_lists(user_id,device_id,device_name,mods,updated) VALUES($1,$2,$3,$4,$5)
		ON CONFLICT (user_id,device_id) DO UPDATE SET device_name=EXCLUDED.device_name, mods=EXCLUDED.mods, updated=EXCLUDED.updated`,
		userID, deviceID, deviceName, mods, now())
	return err
}

func (s *Store) ModLists(userID int64) ([]ModList, error) {
	rows, err := s.db.Query(`SELECT device_id,device_name,mods,updated FROM mod_lists WHERE user_id=$1 ORDER BY updated DESC`, userID)
	if err != nil {
		return nil, err
	}
	defer rows.Close()
	var list []ModList
	for rows.Next() {
		var m ModList
		if err := rows.Scan(&m.DeviceID, &m.DeviceName, &m.Mods, &m.Updated); err != nil {
			return nil, err
		}
		list = append(list, m)
	}
	return list, rows.Err()
}

// ── 记事本(内容是端到端加密的密文,服务器看不到标题与正文)

type Note struct {
	ID      int64  `json:"id"`
	Blob    string `json:"blob"`
	Created int64  `json:"created"`
	Updated int64  `json:"updated"`
}

func (s *Store) ListNotes(userID int64) ([]Note, error) {
	rows, err := s.db.Query(`SELECT id,blob,created,updated FROM notes WHERE user_id=$1 ORDER BY updated DESC`, userID)
	if err != nil {
		return nil, err
	}
	defer rows.Close()
	list := []Note{}
	for rows.Next() {
		var n Note
		if err := rows.Scan(&n.ID, &n.Blob, &n.Created, &n.Updated); err != nil {
			return nil, err
		}
		list = append(list, n)
	}
	return list, rows.Err()
}

func (s *Store) CountNotes(userID int64) (int, error) {
	var n int
	err := s.db.QueryRow(`SELECT COUNT(*) FROM notes WHERE user_id=$1`, userID).Scan(&n)
	return n, err
}

func (s *Store) CreateNote(userID int64, blob string) (Note, error) {
	t := now()
	n := Note{Blob: blob, Created: t, Updated: t}
	err := s.db.QueryRow(`INSERT INTO notes(user_id,blob,created,updated) VALUES($1,$2,$3,$3) RETURNING id`, userID, blob, t).Scan(&n.ID)
	return n, err
}

// UpdateNote 乐观并发:只有库里的 updated 等于 baseUpdated 时才写入;返回 (新的 updated, 是否写入, 是否存在)。
func (s *Store) UpdateNote(userID, id, baseUpdated int64, blob string) (int64, bool, bool, error) {
	t := now()
	if t <= baseUpdated {
		t = baseUpdated + 1
	}
	res, err := s.db.Exec(`UPDATE notes SET blob=$1, updated=$2 WHERE id=$3 AND user_id=$4 AND updated=$5`, blob, t, id, userID, baseUpdated)
	if err != nil {
		return 0, false, false, err
	}
	if n, _ := res.RowsAffected(); n == 1 {
		return t, true, true, nil
	}
	var exists bool
	err = s.db.QueryRow(`SELECT EXISTS(SELECT 1 FROM notes WHERE id=$1 AND user_id=$2)`, id, userID).Scan(&exists)
	return 0, false, exists, err
}

func (s *Store) DeleteNote(userID, id int64) error {
	_, err := s.db.Exec(`DELETE FROM notes WHERE id=$1 AND user_id=$2`, id, userID)
	return err
}

// ── 版本发布(客户端更新由本服务分发与校验)

type Release struct {
	Version   string `json:"version"`
	SHA256    string `json:"sha256"`
	Size      int64  `json:"size"`
	Notes     string `json:"notes"`
	ObjectKey string `json:"-"`
	Created   int64  `json:"created"`
}

func (s *Store) PutRelease(r Release) error {
	_, err := s.db.Exec(`INSERT INTO releases(version,sha256,size,notes,object_key,created) VALUES($1,$2,$3,$4,$5,$6)
		ON CONFLICT (version) DO UPDATE SET sha256=EXCLUDED.sha256, size=EXCLUDED.size, notes=EXCLUDED.notes,
		object_key=EXCLUDED.object_key, created=EXCLUDED.created`, r.Version, r.SHA256, r.Size, r.Notes, r.ObjectKey, now())
	return err
}

func (s *Store) Releases() ([]Release, error) {
	rows, err := s.db.Query(`SELECT version,sha256,size,notes,object_key,created FROM releases`)
	if err != nil {
		return nil, err
	}
	defer rows.Close()
	list := []Release{}
	for rows.Next() {
		var r Release
		if err := rows.Scan(&r.Version, &r.SHA256, &r.Size, &r.Notes, &r.ObjectKey, &r.Created); err != nil {
			return nil, err
		}
		list = append(list, r)
	}
	return list, rows.Err()
}

// ── 客户端更新结果回报(匿名,只记版本号与结果,用来发现"新版一启动就崩被回滚"的发布)

const updateReportKeep = 90 * 24 * 3600 * 1000 // 毫秒,与 now() 一致

func (s *Store) AddUpdateReport(from, to, outcome, reason string) error {
	t := now()
	if _, err := s.db.Exec(`INSERT INTO update_reports(from_version,to_version,outcome,reason,created) VALUES($1,$2,$3,$4,$5)`,
		from, to, outcome, reason, t); err != nil {
		return err
	}
	_, err := s.db.Exec(`DELETE FROM update_reports WHERE created < $1`, t-updateReportKeep)
	return err
}

type UpdateStat struct {
	Success    int    `json:"success"`
	RolledBack int    `json:"rolledBack"`
	LastReason string `json:"lastReason,omitempty"`
}

// UpdateStats 按目标版本汇总;LastReason 是最近一次回滚的原因。
func (s *Store) UpdateStats() (map[string]*UpdateStat, error) {
	rows, err := s.db.Query(`SELECT to_version, outcome, reason FROM update_reports ORDER BY created`)
	if err != nil {
		return nil, err
	}
	defer rows.Close()
	out := map[string]*UpdateStat{}
	for rows.Next() {
		var v, outcome, reason string
		if err := rows.Scan(&v, &outcome, &reason); err != nil {
			return nil, err
		}
		st := out[v]
		if st == nil {
			st = &UpdateStat{}
			out[v] = st
		}
		if outcome == "success" {
			st.Success++
		} else {
			st.RolledBack++
			st.LastReason = reason
		}
	}
	return out, rows.Err()
}

// Escrow 返回托管的数据密钥(封装后);没有时返回 ErrNotFound
func (s *Store) Escrow(userID int64) (string, error) {
	var v string
	err := s.db.QueryRow(`SELECT sealed FROM key_escrow WHERE user_id=$1`, userID).Scan(&v)
	if errors.Is(err, sql.ErrNoRows) {
		return "", ErrNotFound
	}
	return v, err
}

func (s *Store) SetEscrow(userID int64, sealed string) error {
	_, err := s.db.Exec(`INSERT INTO key_escrow(user_id, sealed, updated) VALUES($1,$2,$3)
		ON CONFLICT(user_id) DO UPDATE SET sealed=EXCLUDED.sealed, updated=EXCLUDED.updated`, userID, sealed, now())
	return err
}

func (s *Store) HasEscrow(userID int64) bool {
	var one int
	return s.db.QueryRow(`SELECT 1 FROM key_escrow WHERE user_id=$1`, userID).Scan(&one) == nil
}
