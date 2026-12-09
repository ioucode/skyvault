"""端到端加密规范的参考实现 + 测试向量生成器(spec/crypto-vectors.json)。

规范(v1):
  masterKey    = PBKDF2-HMAC-SHA256(NFC(password), salt=b64d(kdfSalt), iterations, 32)
  authKey      = HKDF-SHA256(masterKey, salt=空, info="cs2sync/v1/auth", 32)       → 发给服务器(服务器再 Argon2id)
  wrapKey      = HKDF-SHA256(masterKey, salt=空, info="cs2sync/v1/wrap", 32)
  恢复码        = 32 位,字母表 ABCDEFGHJKMNPQRSTUVWXYZ23456789,每 4 位一个 "-";规范化 = 大写并去掉 "-"、空格
  recoveryMaster = PBKDF2-HMAC-SHA256(规范化恢复码, salt=b64d(kdfSalt), 100000, 32)
  recoveryAuth = HKDF(recoveryMaster, info="cs2sync/v1/recovery-auth")
  recoveryWrap = HKDF(recoveryMaster, info="cs2sync/v1/recovery-wrap")
  seal(key, pt, aad) = b64( 0x01 ‖ nonce(12) ‖ AES-256-GCM(key, nonce, pt, aad) 含 16 字节 tag )
  wrappedKey         = seal(wrapKey,      dataKey, "cs2sync/v1/datakey")
  wrappedKeyRecovery = seal(recoveryWrap, dataKey, "cs2sync/v1/datakey")
  secrets            = seal(dataKey, UTF-8(JSON), "cs2sync/v1/secrets")
  note               = seal(dataKey, UTF-8(JSON{title,content}), "cs2sync/v1/note")
"""
import base64, hashlib, hmac, json, os, unicodedata
from cryptography.hazmat.primitives.ciphers.aead import AESGCM

RECOVERY_ITER = 100000

def b64(b): return base64.b64encode(b).decode()

def pbkdf2(secret: str, salt_b64: str, iterations: int) -> bytes:
    return hashlib.pbkdf2_hmac("sha256", unicodedata.normalize("NFC", secret).encode(), base64.b64decode(salt_b64), iterations, 32)

def hkdf(ikm: bytes, info: str) -> bytes:
    prk = hmac.new(b"\0" * 32, ikm, hashlib.sha256).digest()  # salt 为空时按 RFC 5869 用 HashLen 个 0
    return hmac.new(prk, info.encode() + b"\x01", hashlib.sha256).digest()

def seal(key: bytes, pt: bytes, aad: str, nonce: bytes) -> str:
    return b64(b"\x01" + nonce + AESGCM(key).encrypt(nonce, pt, aad.encode()))

def normalize_code(c: str) -> str: return c.upper().replace("-", "").replace(" ", "")

def main():
    salt = b64(bytes(range(16)))
    password = "correct horse 电池 staple"
    iterations = 1000  # 测试用小迭代,生产为服务器下发的 600000
    code = "ABCD-EFGH-JKMN-PQRS-TUVW-XYZ2-3456-789A"
    data_key = bytes(range(32, 64))
    n1, n2, n3, n4 = bytes(range(12)), bytes(range(100, 112)), bytes(range(200, 212)), bytes(range(50, 62))
    note = json.dumps({"title": "家里 WiFi", "content": "密码：correct-horse\n第二行"}, ensure_ascii=False, separators=(",", ":"))
    secrets = json.dumps({"s3SecretKey": "sk-测试", "webdavPassword": "p@ss"}, ensure_ascii=False, separators=(",", ":"))

    mk = pbkdf2(password, salt, iterations)
    rm = pbkdf2(normalize_code(code), salt, RECOVERY_ITER)
    v = {
        "kdfSalt": salt, "password": password, "iterations": iterations,
        "recoveryCode": code, "recoveryIterations": RECOVERY_ITER,
        "dataKey": b64(data_key),
        "authKey": b64(hkdf(mk, "cs2sync/v1/auth")),
        "wrapKey": b64(hkdf(mk, "cs2sync/v1/wrap")),
        "recoveryAuth": b64(hkdf(rm, "cs2sync/v1/recovery-auth")),
        "recoveryWrap": b64(hkdf(rm, "cs2sync/v1/recovery-wrap")),
        "nonceWrap": b64(n1), "nonceRecovery": b64(n2), "nonceSecrets": b64(n3),
        "wrappedKey": seal(hkdf(mk, "cs2sync/v1/wrap"), data_key, "cs2sync/v1/datakey", n1),
        "wrappedKeyRecovery": seal(hkdf(rm, "cs2sync/v1/recovery-wrap"), data_key, "cs2sync/v1/datakey", n2),
        "secretsJson": secrets,
        "sealedSecrets": seal(data_key, secrets.encode(), "cs2sync/v1/secrets", n3),
        "nonceNote": b64(n4),
        "noteJson": note,
        "sealedNote": seal(data_key, note.encode(), "cs2sync/v1/note", n4),
    }
    out = os.path.join(os.path.dirname(__file__), "..", "spec", "crypto-vectors.json")
    with open(out, "w", encoding="utf-8") as f:
        json.dump(v, f, ensure_ascii=False, indent=2)
        f.write("\n")

if __name__ == "__main__":
    main()
