# SkyVault (天际存档箱)

《都市：天际线 2》（Cities: Skylines II）专用的**云存档 + Mod 全量同步**工具，Windows 桌面程序（WPF / .NET 10），可选配自建配置与托管存储后台（Go + PostgreSQL）。

灵感来自 [Kiowx/save_manager](https://github.com/Kiowx/save_manager)，专注解决多台电脑之间的《天际线 2》存档、地图和 Mod 一致性问题——特别是 Paradox Mods 下载慢时，同步过去即可免去在另一台机器上重复下载。

## 同步范围

以游戏数据目录 `%USERPROFILE%\AppData\LocalLow\Colossal Order\Cities Skylines II` 为根：

| 范围 | 路径 | 默认 |
| --- | --- | --- |
| 城市存档 | `Saves/**`（`.cok` + `.cok.cid`） | ✅ |
| 地图 | `Maps/**` | ✅ |
| Paradox Mods 订阅 | `.cache/Mods/mods_subscribed/**`、`.cache/Mods/playsets_metadata/**` | ✅ |
| 本地 Mod | `Mods/**`（文件夹名以 `.` 开头 = 已禁用，照样同步） | ✅ |
| Mod 设置与数据 | `ModsSettings/**`、`ModsData/**` | ✅ |
| 游戏设置 | 根目录 `*.coc`（画质/键位等本机相关） | ❌ |

另可在设置里追加自定义 glob。日志（`*.log`、`Logs/`）永不同步。

> Paradox Mods 的订阅关系保存在 Paradox 账号里。多台电脑请登录**同一个 Paradox 账号**，
> 否则游戏启动时可能按账号的 playset 把"未订阅"的 Mod 清理掉。

## 云端存储

客户端默认以**本地模式**独立运行，无需任何后端服务器，支持以下存储方式：

- **同步盘文件夹**（默认）：指向网盘 PC 客户端的本地同步目录（如 OneDrive、坚果云、中国移动云盘同步盘等）。所有写入均为不可变新文件、从不覆盖，不会产生网盘冲突副本；另一台电脑未同步完时自动中止且不动本地文件。
- **WebDAV / NAS**：内置坚果云、Nextcloud、群晖、QNAP、TrueNAS、OpenMediaVault 地址模板。
- **S3 兼容**：AWS S3 / Cloudflare R2 / MinIO 等。
- **自建云端账号后台**（可选）：部署本仓库的 `server/` 后，可在客户端登录框填入自己的服务器地址，实现端到端加密的配置同步、托管对象存储、云端备忘与自动更新。

本地密码类配置使用 Windows DPAPI（当前用户）加密保存在 `%LOCALAPPDATA%\CS2CloudSync\config.json`。

## 主要特性

- **内容寻址 + 不可变版本**：文件按 SHA-256 存 `blobs/`，内容相同只传一次；每次同步生成新清单，自带历史版本，可一键恢复。
- **三方比对**：只同步单边变化；双边冲突可选「两者都保留 / 用本机 / 用云端」。
- **不丢本地数据**：覆盖/删除前先挪进本地备份；下载后校验 SHA-256 并还原修改时间。
- **游戏联动**：游戏运行中拒绝同步；退出游戏自动同步；支持 **Steam 启动项** `"…\SkyVault.exe" --steam-launch %command%`。
- **后台常驻**：系统托盘、关闭缩到托盘、开机自启（`--minimized`）、单实例；失败自动退避重试。
- **本地备份与快照**：游戏中定时给有变化且已写完的存档拍快照 + 同步前备份，按份数与总容量轮转，支持导入外部 `.cok` 存档。
- **游玩时长统计**：概览页统计今日 / 近 7 天 / 累计时长与局数（仅本机 `playtime.json`）。
- **关机保护与格式保护**：同步进行中向 Windows 登记暂缓关机；遇到更新版本写入的清单格式时拒绝覆盖并提示升级。
- **界面**：浅色 / 深色 / 跟随系统，中文 / English。

## 可选：自建服务端 (`server/`)

服务端为单二进制 Go 程序，内嵌 Web 界面，用于多机端到端加密配置同步与可选的 S3/R2 托管存储。

### 环境变量

| 变量 | 必填 | 说明 |
| --- | --- | --- |
| `DATABASE_URL` | ✅ | PostgreSQL 连接串 |
| `LISTEN` | ❌ | 监听地址，默认 `:8080` |
| `TRUST_CF_HEADERS` | ❌ | 是否信任 `CF-Connecting-IP`，默认 `true` |
| `STORAGE_ENDPOINT` / `STORAGE_BUCKET` / `STORAGE_ACCESS_KEY` / `STORAGE_SECRET_KEY` | ❌ | 启用托管 S3/R2 存储 |
| `STORAGE_REGION` / `DEFAULT_QUOTA_GB` | ❌ | 默认 `auto` / `10` |
| `GITHUB_REPO` / `GITHUB_TOKEN` / `RELEASE_SYNC_INTERVAL` | ❌ | 从 GitHub Releases 自动同步客户端版本（需同时启用托管存储） |
| `OIDC_ISSUER` / `OIDC_CLIENT_ID` / `OIDC_CLIENT_SECRET` / `PUBLIC_URL` / `OIDC_USERS` / `OIDC_ESCROW_KEY` | ❌ | 启用 OIDC 统一认证登录 |

创建首个管理员账号：

```bash
cs2sync-server create-user <username> --admin
```

容器镜像与 Kubernetes Helm Chart 位于 `server/Dockerfile` 与 `chart/cs2sync/`。

## 构建与测试

推送后由 GitHub Actions 自动完成：

1. **Linux**：运行 `CS2Sync.Core` xUnit 单元测试、Go + PostgreSQL 服务端测试、Web 加密向量测试及 Helm Chart 检查；
2. **Windows**：发布单文件 `SkyVault.exe` 与 `.sha256`，运行 UI 冒烟测试并生成中英文/深浅色界面截图；打 `v*` tag 时自动发布 GitHub Release。

```text
src/CS2Sync.Core    同步核心（跨平台）：扫描、规划、执行、存储后端
src/CS2Sync.App     Windows WPF 客户端
server/             可选配置与托管存储后台（Go + Web）
chart/cs2sync/      Kubernetes Helm Chart
spec/               跨语言加密测试向量
tests/              xUnit 单元测试
```

## 许可证

本项目基于 [Apache-2.0](LICENSE) 许可证开源。
