// 端到端加密(规范见 tools/crypto_vectors.py 顶部注释)。只用浏览器原生 WebCrypto,不依赖任何第三方库。
const te = new TextEncoder();
const td = new TextDecoder();

export const RECOVERY_ITERATIONS = 100000;
export const AAD_DATAKEY = "cs2sync/v1/datakey";
export const AAD_SECRETS = "cs2sync/v1/secrets";
export const AAD_NOTE = "cs2sync/v1/note";
const CODE_ALPHABET = "ABCDEFGHJKMNPQRSTUVWXYZ23456789";

export function b64e(u8) {
  let s = "";
  for (const b of u8) s += String.fromCharCode(b);
  return btoa(s);
}

export function b64d(s) {
  return Uint8Array.from(atob(s), (c) => c.charCodeAt(0));
}

export async function pbkdf2(secret, saltB64, iterations) {
  const key = await crypto.subtle.importKey("raw", te.encode(secret.normalize("NFC")), "PBKDF2", false, ["deriveBits"]);
  const bits = await crypto.subtle.deriveBits({ name: "PBKDF2", hash: "SHA-256", salt: b64d(saltB64), iterations }, key, 256);
  return new Uint8Array(bits);
}

export async function hkdf(ikm, info) {
  const key = await crypto.subtle.importKey("raw", ikm, "HKDF", false, ["deriveBits"]);
  const bits = await crypto.subtle.deriveBits(
    { name: "HKDF", hash: "SHA-256", salt: new Uint8Array(0), info: te.encode(info) }, key, 256);
  return new Uint8Array(bits);
}

/** 由密码派生 authKey(发给服务器)与 wrapKey(包裹数据密钥,只留在本地)。 */
export async function deriveLogin(password, saltB64, iterations) {
  const mk = await pbkdf2(password, saltB64, iterations);
  return { authKey: await hkdf(mk, "cs2sync/v1/auth"), wrapKey: await hkdf(mk, "cs2sync/v1/wrap") };
}

export const normalizeCode = (c) => c.toUpperCase().replace(/[-\s]/g, "");

export async function deriveRecovery(code, saltB64) {
  const rm = await pbkdf2(normalizeCode(code), saltB64, RECOVERY_ITERATIONS);
  return { recoveryAuth: await hkdf(rm, "cs2sync/v1/recovery-auth"), recoveryWrap: await hkdf(rm, "cs2sync/v1/recovery-wrap") };
}

export async function seal(keyBytes, plaintext, aad, nonce) {
  nonce ??= crypto.getRandomValues(new Uint8Array(12));
  const key = await crypto.subtle.importKey("raw", keyBytes, "AES-GCM", false, ["encrypt"]);
  const ct = new Uint8Array(await crypto.subtle.encrypt({ name: "AES-GCM", iv: nonce, additionalData: te.encode(aad) }, key, plaintext));
  const out = new Uint8Array(13 + ct.length);
  out[0] = 1;
  out.set(nonce, 1);
  out.set(ct, 13);
  return b64e(out);
}

export async function open(keyBytes, blobB64, aad) {
  const b = b64d(blobB64);
  if (b.length < 29 || b[0] !== 1) throw new Error("密文格式不对");
  const key = await crypto.subtle.importKey("raw", keyBytes, "AES-GCM", false, ["decrypt"]);
  const pt = await crypto.subtle.decrypt({ name: "AES-GCM", iv: b.slice(1, 13), additionalData: te.encode(aad) }, key, b.slice(13));
  return new Uint8Array(pt);
}

export const sealSecrets = async (dataKey, obj) => seal(dataKey, te.encode(JSON.stringify(obj)), AAD_SECRETS);

export async function openSecrets(dataKey, blob) {
  if (!blob) return {};
  return JSON.parse(td.decode(await open(dataKey, blob, AAD_SECRETS)));
}

/** 笔记:标题与正文一起加密,服务器看不到任何明文。 */
export const sealNote = async (dataKey, note) => seal(dataKey, te.encode(JSON.stringify({ title: note.title, content: note.content })), AAD_NOTE);

export async function openNote(dataKey, blob) {
  return JSON.parse(td.decode(await open(dataKey, blob, AAD_NOTE)));
}

export const randomKey = () => crypto.getRandomValues(new Uint8Array(32));

/** 32 位恢复码(约 158 bit),拒绝采样保证均匀。 */
export function newRecoveryCode() {
  let s = "";
  while (s.length < 32) {
    for (const v of crypto.getRandomValues(new Uint8Array(40))) {
      if (v < 248 && s.length < 32) s += CODE_ALPHABET[v % 31];
    }
  }
  return s.match(/.{4}/g).join("-");
}
