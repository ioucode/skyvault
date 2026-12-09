// 用 spec/crypto-vectors.json(Python 参考实现生成)校验浏览器端加密实现。CI 中以 `node --test` 运行。
import { test } from "node:test";
import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import * as c from "../web/crypto.js";

const v = JSON.parse(readFileSync(new URL("../../spec/crypto-vectors.json", import.meta.url), "utf8"));

test("由密码派生 authKey / wrapKey", async () => {
  const { authKey, wrapKey } = await c.deriveLogin(v.password, v.kdfSalt, v.iterations);
  assert.equal(c.b64e(authKey), v.authKey);
  assert.equal(c.b64e(wrapKey), v.wrapKey);
});

test("由恢复码派生,大小写与分隔符不敏感", async () => {
  const r = await c.deriveRecovery(v.recoveryCode.toLowerCase().replaceAll("-", " "), v.kdfSalt);
  assert.equal(c.b64e(r.recoveryAuth), v.recoveryAuth);
  assert.equal(c.b64e(r.recoveryWrap), v.recoveryWrap);
});

test("固定 nonce 的封装结果与参考实现逐字节一致", async () => {
  const dk = c.b64d(v.dataKey);
  assert.equal(await c.seal(c.b64d(v.wrapKey), dk, c.AAD_DATAKEY, c.b64d(v.nonceWrap)), v.wrappedKey);
  assert.equal(await c.seal(c.b64d(v.recoveryWrap), dk, c.AAD_DATAKEY, c.b64d(v.nonceRecovery)), v.wrappedKeyRecovery);
  assert.equal(await c.seal(dk, new TextEncoder().encode(v.secretsJson), c.AAD_SECRETS, c.b64d(v.nonceSecrets)), v.sealedSecrets);
});

test("能解开参考实现的密文;AAD 不对就失败", async () => {
  const dk = await c.open(c.b64d(v.wrapKey), v.wrappedKey, c.AAD_DATAKEY);
  assert.equal(c.b64e(dk), v.dataKey);
  assert.deepEqual(await c.openSecrets(dk, v.sealedSecrets), JSON.parse(v.secretsJson));
  await assert.rejects(c.open(c.b64d(v.wrapKey), v.wrappedKey, c.AAD_SECRETS));
});

test("恢复码格式", () => {
  const code = c.newRecoveryCode();
  assert.match(code, /^([ABCDEFGHJKMNPQRSTUVWXYZ2-9]{4}-){7}[ABCDEFGHJKMNPQRSTUVWXYZ2-9]{4}$/);
});

test("笔记加解密与参考实现一致", async () => {
  const dk = c.b64d(v.dataKey);
  assert.equal(await c.seal(dk, new TextEncoder().encode(v.noteJson), c.AAD_NOTE, c.b64d(v.nonceNote)), v.sealedNote);
  assert.deepEqual(await c.openNote(dk, v.sealedNote), JSON.parse(v.noteJson));
  const blob = await c.sealNote(dk, { title: "t", content: "c" });
  assert.deepEqual(await c.openNote(dk, blob), { title: "t", content: "c" });
  await assert.rejects(c.open(dk, v.sealedNote, c.AAD_SECRETS));
});
