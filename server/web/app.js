import * as c from "./crypto.js";

// ───────── 状态:登录态放 sessionStorage(关掉标签页即失效),数据密钥只在内存与本标签页 ─────────
const S = {
  get token() { return sessionStorage.getItem("token"); },
  get dataKey() { const k = sessionStorage.getItem("dataKey"); return k ? c.b64d(k) : null; },
  get username() { return sessionStorage.getItem("username") || ""; },
  get isAdmin() { return sessionStorage.getItem("isAdmin") === "1"; },
  set(token, dataKey, username, isAdmin) {
    sessionStorage.setItem("token", token);
    sessionStorage.setItem("dataKey", c.b64e(dataKey));
    sessionStorage.setItem("username", username);
    sessionStorage.setItem("isAdmin", isAdmin ? "1" : "0");
  },
  clear() { sessionStorage.clear(); },
};

const $ = (sel, root = document) => root.querySelector(sel);
const $$ = (sel, root = document) => [...root.querySelectorAll(sel)];
const DEVICE = "网页后台";
// 经统一认证网关(Authentik)访问时服务端认得出的管理员用户名;只开放用户管理,存档数据仍要密码登录
let GW = null;
// 服务端是否开了统一认证(OIDC)登录;开了就在登录页给按钮,密码登录后自动托管数据密钥
let OIDC = false;

const SCOPES = [
  ["saves", "城市存档", "Saves/**"],
  ["maps", "地图", "Maps/**"],
  ["mods_pdx", "Paradox Mods 订阅", ".cache/Mods/mods_subscribed/**"],
  ["mods_local", "本地 Mod", "Mods/**"],
  ["mods_settings", "Mod 设置与数据", "ModsSettings/** ModsData/**"],
  ["game_settings", "游戏设置", "*.coc"],
];

class ApiError extends Error {
  constructor(status, code, message) { super(message); this.status = status; this.code = code; }
}

async function api(method, path, body) {
  const headers = { "Content-Type": "application/json" };
  if (S.token) headers.Authorization = "Bearer " + S.token;
  const resp = await fetch(path, { method, headers, body: body === undefined ? undefined : JSON.stringify(body) });
  const data = await resp.json().catch(() => ({}));
  if (!resp.ok) {
    if (resp.status === 401 && S.token) { S.clear(); route(); }
    throw new ApiError(resp.status, data.error || "http_" + resp.status, data.message || "请求失败(HTTP " + resp.status + ")");
  }
  return data;
}

function toast(msg, bad = false) {
  const t = $("#toast");
  t.textContent = msg;
  t.classList.toggle("bad", bad);
  t.hidden = false;
  clearTimeout(toast.timer);
  toast.timer = setTimeout(() => (t.hidden = true), 3200);
}

function modal(title, body, actions) {
  return new Promise((resolve) => {
    $("#modal-title").textContent = title;
    const b = $("#modal-body");
    b.replaceChildren(typeof body === "string" ? Object.assign(document.createElement("p"), { textContent: body }) : body);
    const a = $("#modal-actions");
    a.replaceChildren(...actions.map(([label, value, primary]) => {
      const btn = document.createElement("button");
      btn.textContent = label;
      if (primary) btn.className = "primary";
      btn.onclick = () => { $("#modal").hidden = true; resolve(value); };
      return btn;
    }));
    $("#modal").hidden = false;
  });
}

const confirmBox = (title, text, ok = "确定") => modal(title, text, [["取消", false], [ok, true, true]]);

function showCode(title, text, code) {
  const box = document.createElement("div");
  box.append(Object.assign(document.createElement("p"), { textContent: text }));
  const pre = Object.assign(document.createElement("pre"), { className: "code", textContent: code });
  box.append(pre);
  const copy = Object.assign(document.createElement("button"), { textContent: "复制", className: "small" });
  copy.onclick = async () => { await navigator.clipboard.writeText(code); copy.textContent = "已复制"; };
  box.append(copy);
  return modal(title, box, [["我已妥善保存", true, true]]);
}

async function busy(btn, fn) {
  const old = btn.textContent;
  btn.disabled = true;
  btn.textContent = "处理中…";
  try { return await fn(); } finally { btn.disabled = false; btn.textContent = old; }
}

const fmtTime = (ms) => (ms ? new Date(ms).toLocaleString("zh-CN", { hour12: false }) : "—");

// ───────── 路由 ─────────
const AUTH_VIEWS = { login: "登录后管理同步配置", activate: "用管理员给的激活码首次登录", recover: "用恢复码重设密码" };

function route() {
  const hash = location.hash.slice(1) || (S.token ? "config" : GW && !OIDC ? "admin" : "login");
  if ((!S.token || !S.dataKey) && GW && !AUTH_VIEWS[hash] && (!OIDC || hash === "admin")) {
    if (hash !== "admin") { location.hash = "#admin"; return; }
    $("#auth").hidden = true;
    $("#app").hidden = false;
    $("#who").textContent = GW + " · 管理员(统一认证)";
    for (const a of $$(".sidebar a")) {
      a.hidden = a.dataset.page !== "admin";
      a.classList.toggle("active", a.dataset.page === "admin");
    }
    $("#btn-logout").textContent = "登录个人账号";
    for (const p of $$(".page")) p.hidden = p.id !== "page-admin";
    loadAdmin().catch((e) => toast(e.message, true));
    return;
  }
  if (!S.token || !S.dataKey) {
    const view = AUTH_VIEWS[hash] ? hash : "login";
    $("#app").hidden = true;
    $("#auth").hidden = false;
    $("#auth-sub").textContent = AUTH_VIEWS[view];
    $("#auth-error").textContent = "";
    for (const v of Object.keys(AUTH_VIEWS)) $("#form-" + v).hidden = v !== view;
    $("#oidc-box").hidden = !OIDC || view !== "login";
    gatewayHint();
    return;
  }
  const page = ["config", "devices", "notes", "security", "admin"].includes(hash) ? hash : "config";
  if (page === "admin" && !S.isAdmin) { location.hash = "#config"; return; }
  $("#auth").hidden = true;
  $("#app").hidden = false;
  $("#who").textContent = S.username + (S.isAdmin ? " · 管理员" : "");
  for (const a of $$(".sidebar a")) a.hidden = false;
  $("#btn-logout").textContent = "退出登录";
  $("#nav-admin").hidden = !S.isAdmin;
  for (const p of $$(".page")) p.hidden = p.id !== "page-" + page;
  for (const a of $$(".sidebar a")) a.classList.toggle("active", a.dataset.page === page);
  ({ config: loadConfig, devices: loadDevices, notes: loadNotes, security: loadSessions, admin: loadAdmin })[page]().catch((e) => toast(e.message, true));
}

window.addEventListener("hashchange", route);

// 登录页上给经统一认证进来的管理员一个回到用户管理的入口
function gatewayHint() {
  let a = $("#auth-gw");
  if (!a) {
    a = document.createElement("a");
    a.id = "auth-gw";
    a.href = "#admin";
    a.className = "link";
    a.style.cssText = "display:block;margin-top:12px;text-align:center";
    $("#auth-error").after(a);
  }
  a.hidden = !GW;
  a.textContent = GW ? `已通过统一认证,以管理员 ${GW} 进入用户管理 →` : "";
}

// ───────── 统一认证(OIDC)登录 ─────────
const b64url = (u8) => c.b64e(u8).replace(/\+/g, "-").replace(/\//g, "_").replace(/=+$/, "");

$("#btn-oidc").onclick = async () => {
  const verifier = b64url(crypto.getRandomValues(new Uint8Array(32)));
  const state = b64url(crypto.getRandomValues(new Uint8Array(16)));
  const challenge = b64url(new Uint8Array(await crypto.subtle.digest("SHA-256", new TextEncoder().encode(verifier))));
  sessionStorage.setItem("oidcVerifier", verifier);
  sessionStorage.setItem("oidcState", state);
  location.href = "/api/oidc/login?" + new URLSearchParams({ client: "web", state, challenge });
};

// 从 /#oidc&code=…&state=… 回来:用兑换码 + verifier 换会话和数据密钥
async function finishOidc() {
  const q = new URLSearchParams(location.hash.slice("#oidc&".length));
  const verifier = sessionStorage.getItem("oidcVerifier");
  const state = sessionStorage.getItem("oidcState");
  sessionStorage.removeItem("oidcVerifier");
  sessionStorage.removeItem("oidcState");
  history.replaceState(null, "", location.pathname);
  if (q.get("error")) throw new Error(q.get("error"));
  if (!verifier || q.get("state") !== state) throw new Error("登录状态不匹配,请重新点击统一认证登录");
  const r = await api("POST", "/api/oidc/exchange", { code: q.get("code"), verifier, device: DEVICE });
  S.set(r.token, c.b64d(r.dataKey), r.username, r.isAdmin);
  location.hash = "#config";
}

// 密码登录后:服务端开了统一认证但还没托管本账号的数据密钥,就交上去(之后可只用统一认证登录)
async function ensureEscrow() {
  try {
    const me = await api("GET", "/api/me");
    if (me.oidc && !me.escrow && S.dataKey) await api("PUT", "/api/escrow", { dataKey: c.b64e(S.dataKey) });
  } catch { /* 托管失败不影响本次登录,下次密码登录再试 */ }
}

// ───────── 登录 / 激活 / 找回 ─────────
async function prelogin(username) {
  return api("POST", "/api/prelogin", { username });
}

function authFail(e) {
  $("#auth-error").textContent = e.message;
}

$("#form-login").onsubmit = (ev) => {
  ev.preventDefault();
  const f = ev.target;
  busy($("button", f), async () => {
    try {
      const username = f.username.value.trim().toLowerCase();
      const { salt, iterations } = await prelogin(username);
      const { authKey, wrapKey } = await c.deriveLogin(f.password.value, salt, iterations);
      const r = await api("POST", "/api/login", { username, authKey: c.b64e(authKey), device: DEVICE });
      const dataKey = await c.open(wrapKey, r.wrappedKey, c.AAD_DATAKEY);
      S.set(r.token, dataKey, r.username, r.isAdmin);
      ensureEscrow();
      f.reset();
      location.hash = "#config";
      route();
    } catch (e) { authFail(e); }
  });
};

function checkNewPassword(f) {
  if (f.password.value !== f.password2.value) throw new Error("两次输入的密码不一致");
  if (f.password.value.length < 10) throw new Error("密码至少 10 位");
}

$("#form-activate").onsubmit = (ev) => {
  ev.preventDefault();
  const f = ev.target;
  busy($("button", f), async () => {
    try {
      checkNewPassword(f);
      const username = f.username.value.trim().toLowerCase();
      const { salt, iterations } = await prelogin(username);
      const { authKey, wrapKey } = await c.deriveLogin(f.password.value, salt, iterations);
      const dataKey = c.randomKey();
      const code = c.newRecoveryCode();
      const { recoveryAuth, recoveryWrap } = await c.deriveRecovery(code, salt);
      const r = await api("POST", "/api/activate", {
        username, activationCode: f.code.value, authKey: c.b64e(authKey),
        wrappedKey: await c.seal(wrapKey, dataKey, c.AAD_DATAKEY),
        wrappedKeyRecovery: await c.seal(recoveryWrap, dataKey, c.AAD_DATAKEY),
        recoveryAuth: c.b64e(recoveryAuth), device: DEVICE,
      });
      await showCode("请保存恢复码", "忘记密码时，只有凭这串恢复码才能重设密码且保住已保存的凭据。它只显示这一次。", code);
      S.set(r.token, dataKey, r.username, r.isAdmin);
      ensureEscrow();
      f.reset();
      location.hash = "#config";
      route();
    } catch (e) { authFail(e); }
  });
};

$("#form-recover").onsubmit = (ev) => {
  ev.preventDefault();
  const f = ev.target;
  busy($("button", f), async () => {
    try {
      checkNewPassword(f);
      const username = f.username.value.trim().toLowerCase();
      const { salt, iterations } = await prelogin(username);
      const { recoveryAuth, recoveryWrap } = await c.deriveRecovery(f.code.value, salt);
      const start = await api("POST", "/api/recover/start", { username, recoveryAuth: c.b64e(recoveryAuth) });
      const dataKey = await c.open(recoveryWrap, start.wrappedKeyRecovery, c.AAD_DATAKEY);
      const { authKey, wrapKey } = await c.deriveLogin(f.password.value, salt, iterations);
      const r = await api("POST", "/api/recover/finish", {
        resetToken: start.resetToken, authKey: c.b64e(authKey),
        wrappedKey: await c.seal(wrapKey, dataKey, c.AAD_DATAKEY), device: DEVICE,
      });
      S.set(r.token, dataKey, r.username, r.isAdmin);
      ensureEscrow();
      f.reset();
      toast("密码已重设，其他设备需要重新登录");
      location.hash = "#config";
      route();
    } catch (e) { authFail(e); }
  });
};

$("#btn-logout").onclick = async () => {
  if (!S.token) { location.hash = "#login"; return; }
  try { await api("POST", "/api/logout"); } catch { /* 已失效也无妨 */ }
  S.clear();
  location.hash = "#login";
  route();
};

// ───────── 同步配置 ─────────
let profileVersion = 0;
let loadedSettings = {};

function renderScopes(enabled) {
  const box = $("#scopes");
  box.replaceChildren(...SCOPES.map(([id, name, glob]) => {
    const row = document.createElement("div");
    row.className = "row";
    row.innerHTML = `<label><span></span><small class="mono"></small></label><input type="checkbox" class="switch">`;
    row.querySelector("span").textContent = name;
    row.querySelector("small").textContent = glob;
    const cb = row.querySelector("input");
    cb.dataset.scope = id;
    cb.checked = enabled.includes(id);
    return row;
  }));
}

// 与桌面端 AppConfig.EffectiveModBackend 同一规则:云端账号不存 mod
function effectiveMods(backend, mods) {
  const k = mods === "none" ? null : mods === "same" ? backend : mods;
  return k === "Cloud" ? null : k;
}

function updateStorageRows() {
  const v = $("#backend .on")?.dataset.v || "SyncFolder";
  const m = effectiveMods(v, $("#mod-storage").value);
  for (const r of $$("[data-for]")) r.hidden = r.dataset.for !== v;
  for (const r of $$("[data-uses]")) r.hidden = r.dataset.uses !== v && r.dataset.uses !== m;
}

function setBackend(v) {
  for (const b of $$("#backend button")) b.classList.toggle("on", b.dataset.v === v);
  updateStorageRows();
}

$$("#backend button").forEach((b) => (b.onclick = () => setBackend(b.dataset.v)));
$("#mod-storage").onchange = updateStorageRows;

const val = (id) => $("#" + id).value.trim();
const num = (id, d) => { const n = parseInt($("#" + id).value, 10); return Number.isFinite(n) ? n : d; };

async function loadConfig() {
  const p = await api("GET", "/api/profile");
  profileVersion = p.version;
  loadedSettings = p.settings || {};
  const s = loadedSettings;
  let secrets = {};
  try { secrets = await c.openSecrets(S.dataKey, p.secrets); }
  catch { toast("云端凭据无法解密(可能被管理员重置过),请重新填写", true); }
  $("#mod-storage").value = s.modStorage || "same";
  $("#sync-folder").value = s.syncFolder?.path || "";
  setBackend(s.backend || "SyncFolder");
  $("#webdav-url").value = s.webdav?.url || "";
  $("#webdav-user").value = s.webdav?.username || "";
  $("#webdav-pass").value = secrets.webdavPassword || "";
  $("#s3-endpoint").value = s.s3?.endpoint || "";
  $("#s3-region").value = s.s3?.region || "auto";
  $("#s3-bucket").value = s.s3?.bucket || "";
  $("#s3-pathstyle").checked = s.s3?.forcePathStyle ?? true;
  $("#s3-access").value = secrets.s3AccessKey || "";
  $("#s3-secret").value = secrets.s3SecretKey || "";
  $("#remote-root").value = s.remoteRoot || "CS2CloudSync";
  renderScopes(s.enabledScopes || ["saves", "maps", "mods_pdx", "mods_local", "mods_settings"]);
  $("#custom-includes").value = (s.customIncludes || []).join("\n");
  $("#auto-exit").checked = s.autoSyncOnGameExit ?? true;
  $("#close-tray").checked = s.closeToTray ?? true;
  $("#snapshots").checked = s.snapshotsEnabled ?? true;
  $("#snapshot-interval").value = s.snapshotIntervalMinutes ?? 10;
  $("#parallelism").value = s.parallelism ?? 4;
  $("#keep-versions").value = s.keepVersions ?? 30;
  $("#backup-keep").value = s.localBackupKeep ?? 20;
  $("#backup-gb").value = s.localBackupMaxGB ?? 5;
  $("#auto-update").checked = s.autoCheckUpdate ?? true;
  $("#theme").value = s.theme || "system";
  $("#language").value = s.language || "zh";
  $("#config-meta").textContent = p.version ? `版本 ${p.version} · ${fmtTime(p.updated)} 由「${p.updatedBy}」保存` : "还没有保存过配置";
}

$("#btn-save").onclick = (ev) => busy(ev.target, async () => {
  const backend = $("#backend .on")?.dataset.v || "SyncFolder";
  const settings = {
    ...loadedSettings, // 保留网页不认识的字段(桌面端新版本可能新增)
    backend,
    modStorage: $("#mod-storage").value,
    syncFolder: { path: val("sync-folder") },
    remoteRoot: val("remote-root") || "CS2CloudSync",
    webdav: { url: val("webdav-url"), username: val("webdav-user") },
    s3: { endpoint: val("s3-endpoint"), region: val("s3-region") || "auto", bucket: val("s3-bucket"), forcePathStyle: $("#s3-pathstyle").checked },
    enabledScopes: $$("#scopes input").filter((x) => x.checked).map((x) => x.dataset.scope),
    customIncludes: $("#custom-includes").value.split("\n").map((x) => x.trim()).filter(Boolean),
    autoSyncOnGameExit: $("#auto-exit").checked,
    closeToTray: $("#close-tray").checked,
    snapshotsEnabled: $("#snapshots").checked,
    snapshotIntervalMinutes: Math.min(120, Math.max(5, num("snapshot-interval", 10))),
    parallelism: Math.min(16, Math.max(1, num("parallelism", 4))),
    keepVersions: Math.max(1, num("keep-versions", 30)),
    localBackupKeep: Math.min(200, Math.max(1, num("backup-keep", 20))),
    localBackupMaxGB: Math.min(500, Math.max(1, num("backup-gb", 5))),
    autoCheckUpdate: $("#auto-update").checked,
    theme: $("#theme").value,
    language: $("#language").value,
  };
  if (settings.enabledScopes.length === 0 && settings.customIncludes.length === 0) return toast("至少选择一项同步内容", true);
  const secrets = await c.sealSecrets(S.dataKey, {
    webdavPassword: $("#webdav-pass").value, s3AccessKey: val("s3-access"), s3SecretKey: $("#s3-secret").value,
  });
  try {
    const r = await api("PUT", "/api/profile", { settings, secrets, baseVersion: profileVersion, device: DEVICE });
    profileVersion = r.version;
    loadedSettings = settings;
    toast("已保存,桌面端下次启动或同步时会拉取");
    await loadConfig();
  } catch (e) {
    if (e.code !== "conflict") throw e;
    if (await confirmBox("配置已被其他设备修改", "要放弃这里的改动、载入最新配置吗?", "载入最新")) await loadConfig();
  }
}).catch((e) => toast(e.message, true));

// ───────── 设备 ─────────
async function loadDevices() {
  const list = await api("GET", "/api/devices");
  const box = $("#devices");
  if (!list.length) { box.innerHTML = `<div class="row"><p class="muted">还没有设备上报过状态。桌面端登录后每次同步都会更新这里。</p></div>`; return; }
  box.replaceChildren(...list.map((d) => {
    const row = document.createElement("div");
    row.className = "row";
    row.innerHTML = `<label><span></span><small></small></label><button class="small danger">移除</button>`;
    row.querySelector("span").textContent = d.name + (d.appVersion ? `  ·  v${d.appVersion}` : "");
    row.querySelector("small").textContent =
      `最近在线 ${fmtTime(d.lastSeen)} · 上次同步 ${fmtTime(d.lastSync)}${d.state ? " · " + d.state : ""}`;
    row.querySelector("button").onclick = async () => {
      if (!(await confirmBox("移除设备?", `只是从列表里移除「${d.name}」,它下次同步时会重新出现。`, "移除"))) return;
      await api("DELETE", "/api/devices/" + encodeURIComponent(d.deviceId));
      loadDevices();
    };
    return row;
  }));
}
$("#btn-devices-refresh").onclick = () => loadDevices().catch((e) => toast(e.message, true));

// ───────── 秘钥箱(端到端加密;列表默认遮住内容,复制不必先显示) ─────────
let notes = [];               // [{id, updated, content}]
const revealed = new Set();

function renderNotes() {
  const box = $("#note-list");
  if (!notes.length) { box.innerHTML = `<div class="row"><p class="muted">还没有保存任何内容,点「新建」添加。</p></div>`; return; }
  box.replaceChildren(...notes.map((n) => {
    const shown = revealed.has(n.id);
    const row = document.createElement("div");
    row.className = "row";
    row.innerHTML = `<label><span class="mono secret"></span><small></small></label><div class="actions"></div>`;
    row.querySelector("span").textContent = n.broken ? "⚠ 无法解密" : shown ? n.content : "••••••••••••";
    row.querySelector("small").textContent = "更新于 " + fmtTime(n.updated);
    const acts = row.querySelector(".actions");
    const add = (label, cls, fn) => {
      const b = Object.assign(document.createElement("button"), { className: "small " + cls, textContent: label });
      b.onclick = fn;
      acts.append(b);
    };
    add(shown ? "隐藏" : "显示", "", () => { shown ? revealed.delete(n.id) : revealed.add(n.id); renderNotes(); });
    add("复制", "", async () => { await navigator.clipboard.writeText(n.content); toast("已复制"); });
    add("编辑", "", () => editNote(n));
    add("删除", "danger", async () => {
      if (!(await confirmBox("删除这一条?", "删除后无法找回。", "删除"))) return;
      await api("DELETE", "/api/notes/" + n.id);
      revealed.delete(n.id);
      loadNotes();
    });
    return row;
  }));
}

async function loadNotes() {
  const list = await api("GET", "/api/notes");
  notes = [];
  for (const it of list) {
    try { notes.push({ id: it.id, updated: it.updated, content: (await c.openNote(S.dataKey, it.blob)).content }); }
    catch { notes.push({ id: it.id, updated: it.updated, content: "", broken: true }); }
  }
  renderNotes();
}

/** 新建 / 编辑都用弹框:一个多行输入框。 */
async function editNote(n) {
  const ta = Object.assign(document.createElement("textarea"), { rows: 8, value: n ? n.content : "" });
  ta.className = "mono";
  setTimeout(() => ta.focus(), 0);
  if (!(await modal(n ? "编辑" : "新建", ta, [["取消", false], ["保存", true, true]]))) return;
  const content = ta.value;
  if (!content.trim()) return toast("内容是空的", true);
  const blob = await c.sealNote(S.dataKey, { title: "", content });
  try {
    if (n) await api("PUT", "/api/notes/" + n.id, { blob, baseUpdated: n.updated });
    else await api("POST", "/api/notes", { blob });
    toast("已保存");
  } catch (e) {
    toast(e.code === "conflict" ? "这一条在其他设备改过了,已载入最新内容" : e.message, true);
  }
  loadNotes();
}

$("#btn-note-new").onclick = () => editNote(null).catch((e) => toast(e.message, true));

// ───────── 账号安全 ─────────
async function currentKeys(password) {
  const { salt, iterations } = await prelogin(S.username);
  return { salt, iterations, ...(await c.deriveLogin(password, salt, iterations)) };
}

$("#form-password").onsubmit = (ev) => {
  ev.preventDefault();
  const f = ev.target;
  busy($("button", f), async () => {
    try {
      checkNewPassword(f);
      const old = await currentKeys(f.old.value);
      const neu = await c.deriveLogin(f.password.value, old.salt, old.iterations);
      await api("POST", "/api/password", {
        authKey: c.b64e(old.authKey), newAuthKey: c.b64e(neu.authKey),
        wrappedKey: await c.seal(neu.wrapKey, S.dataKey, c.AAD_DATAKEY),
      });
      f.reset();
      toast("密码已修改，其他设备需要重新登录");
      loadSessions();
    } catch (e) { toast(e.message, true); }
  });
};

$("#form-recovery").onsubmit = (ev) => {
  ev.preventDefault();
  const f = ev.target;
  busy($("button", f), async () => {
    try {
      const old = await currentKeys(f.old.value);
      const code = c.newRecoveryCode();
      const { recoveryAuth, recoveryWrap } = await c.deriveRecovery(code, old.salt);
      await api("POST", "/api/recovery", {
        authKey: c.b64e(old.authKey), recoveryAuth: c.b64e(recoveryAuth),
        wrappedKeyRecovery: await c.seal(recoveryWrap, S.dataKey, c.AAD_DATAKEY),
      });
      f.reset();
      await showCode("新的恢复码", "旧的恢复码已失效。请保存好这一串，它只显示这一次。", code);
    } catch (e) { toast(e.message, true); }
  });
};

async function loadSessions() {
  const list = await api("GET", "/api/sessions");
  $("#sessions").replaceChildren(...list.map((se) => {
    const row = document.createElement("div");
    row.className = "row";
    row.innerHTML = `<label><span></span><small></small></label>`;
    row.querySelector("span").textContent = se.device + (se.current ? "(当前)" : "");
    row.querySelector("small").textContent = `登录于 ${fmtTime(se.created)} · 最近活动 ${fmtTime(se.lastSeen)}`;
    if (!se.current) {
      const b = Object.assign(document.createElement("button"), { className: "small danger", textContent: "注销" });
      b.onclick = async () => { await api("DELETE", "/api/sessions/" + se.id); loadSessions(); };
      row.append(b);
    }
    return row;
  }));
}

// ───────── 用户管理 ─────────
async function loadUsers() {
  const list = await api("GET", "/api/admin/users");
  $("#users").replaceChildren(...list.map((u) => {
    const row = document.createElement("div");
    row.className = "row";
    row.innerHTML = `<label><span></span><small></small></label><div class="actions"></div>`;
    row.querySelector("span").textContent = u.username + (u.isAdmin ? " · 管理员" : "");
    row.querySelector("small").textContent =
      `${u.activated ? "已激活" : "待激活"}${u.disabled ? " · 已停用" : ""} · 创建于 ${fmtTime(u.created)}`;
    const acts = row.querySelector(".actions");
    const add = (label, cls, fn) => {
      const b = Object.assign(document.createElement("button"), { className: "small " + cls, textContent: label });
      b.onclick = () => fn().then(loadUsers).catch((e) => toast(e.message, true));
      acts.append(b);
    };
    if (u.username !== S.username) {
      add("重置", "", async () => {
        if (!(await confirmBox("重置该用户?", "会清空他的密码、恢复码、所有登录会话和云端凭据(同步偏好保留),并生成新的激活码。", "重置"))) return;
        const r = await api("POST", `/api/admin/users/${u.id}/reset`);
        await showCode("新的激活码", `把它发给 ${u.username},${r.expiresInDays} 天内有效,只显示这一次。`, r.activationCode);
      });
      add(u.disabled ? "启用" : "停用", "", () => api("POST", `/api/admin/users/${u.id}/disable`, { disabled: !u.disabled }));
      add("删除", "danger", async () => {
        if (await confirmBox("删除该用户?", `「${u.username}」的账号和云端配置会被永久删除。`, "删除")) await api("DELETE", `/api/admin/users/${u.id}`);
      });
    }
    return row;
  }));
}

async function loadAdmin() {
  await Promise.all([loadUsers(), loadReleases()]);
}

async function loadReleases() {
  const r = await api("GET", "/api/admin/releases");
  $("#release-source").textContent = r.source
    ? `服务器每 10 分钟从 github.com/${r.source} 拉取新版本,SHA-256 与 GitHub 登记的一致才转存分发。`
    : "服务器未启用版本同步(需要托管存储)。";
  $("#btn-release-sync").hidden = !r.source;
  if (r.releases.length === 0) {
    $("#releases").innerHTML = `<div class="row"><label><small>还没有版本</small></label></div>`;
    return;
  }
  $("#releases").replaceChildren(...r.releases.map((v, i) => {
    const row = document.createElement("div");
    row.className = "row";
    row.innerHTML = `<label><span></span><small></small></label>`;
    row.querySelector("span").textContent = "v" + v.version + (i === 0 ? " · 最新" : "");
    const u = (r.updates || {})[v.version];
    const report = u ? ` · 更新成功 ${u.success}` + (u.rolledBack ? ` · ⚠ 回滚 ${u.rolledBack}` : "") : "";
    row.querySelector("small").textContent =
      `${(v.size / 1048576).toFixed(1)} MB · SHA-256 ${v.sha256.slice(0, 12)}… · 入库于 ${fmtTime(v.created)}${report}`;
    row.title = [v.notes, u && u.lastReason ? `最近一次回滚原因:${u.lastReason}` : ""].filter(Boolean).join("\n\n");
    return row;
  }));
}

$("#btn-release-sync").onclick = (ev) => busy(ev.target, async () => {
  try {
    await api("POST", "/api/admin/releases/sync");
    toast("已开始检查,下载与校验完成后会出现在列表里");
    setTimeout(() => loadReleases().catch(() => {}), 15000);
  } catch (e) { toast(e.message, true); }
});

$("#form-create-user").onsubmit = (ev) => {
  ev.preventDefault();
  const f = ev.target;
  busy($("button", f), async () => {
    try {
      const r = await api("POST", "/api/admin/users", { username: f.username.value.trim().toLowerCase(), isAdmin: f.isAdmin.checked });
      await showCode("激活码", `把它发给 ${f.username.value},${r.expiresInDays} 天内有效,只显示这一次。`, r.activationCode);
      f.reset();
      loadUsers();
    } catch (e) { toast(e.message, true); }
  });
};

// 先问一次服务端:经统一认证网关来的管理员可免密码进入用户管理
async function boot() {
  try {
    const r = await fetch("/api/admin/whoami", { redirect: "error", cache: "no-store" });
    if (r.ok) {
      const d = await r.json();
      if (d.viaGateway) GW = d.username;
    }
  } catch { /* 没走统一认证(或未登录网关):照常密码登录 */ }
  try {
    OIDC = (await (await fetch("/api/oidc/status", { cache: "no-store" })).json()).enabled === true;
  } catch { /* 拿不到就当没开 */ }
  if (location.hash.startsWith("#oidc&")) {
    try { await finishOidc(); } catch (e) { location.hash = "#login"; route(); authFail(e); return; }
  } else if (S.token && S.dataKey && OIDC) {
    ensureEscrow();
  }
  route();
}
boot();
