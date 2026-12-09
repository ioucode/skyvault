<div align="center">

<img src="site/app.png" alt="SkyVault" width="80" height="80" />

# SkyVault（天际存档箱）

**《都市：天际线 2》（Cities: Skylines II）专用云存档 + Mod 全量同步工具**

[![Platform](https://img.shields.io/badge/platform-Windows%2010%20%2F%2011%20x64-0078D4?style=flat-square)](https://github.com/ioucode/skyvault/releases/latest)
[![.NET](https://img.shields.io/badge/.NET-10%20WPF-512BD4?style=flat-square)](src/CS2Sync.App)
[![Docker](https://img.shields.io/badge/GHCR-amd64%20%7C%20arm64-2496ED?style=flat-square)](https://github.com/ioucode/skyvault/pkgs/container/skyvault-server)
[![License](https://img.shields.io/badge/license-Apache--2.0-059669?style=flat-square)](LICENSE)

**简体中文** · [English](README_EN.md) · [项目官网与完整手册](https://ioucode.github.io/skyvault/) · [下载客户端 (.exe)](https://github.com/ioucode/skyvault/releases/latest) · [更新日志](CHANGELOG.md) · [一键部署](#一键启动推荐) · [Kubernetes Helm 部署](#kubernetes-helm-部署)

</div>

---

## 简介

**SkyVault** 是面向 Windows 的单文件桌面同步工具（WPF / .NET 10），灵感来自 [Kiowx/save_manager](https://github.com/Kiowx/save_manager)，专注让多台电脑之间的《天际线 2》**城市存档、地图、Paradox Mods 订阅缓存与本地 Mod 配置**保持一致——避免 Paradox Mods 下载慢时在另一台电脑重复下载。

- **零侵入 Steam**：不注入 DLL、不改游戏本体，仅读写游戏数据目录与你选择的存储后端。
- **开箱即用**：默认本地模式，无需部署服务端即可直接配合同步盘 / WebDAV / S3 / R2 使用。
- **可选自建后台**：提供单二进制 Go 服务端与多架构 Docker 镜像（`linux/amd64`、`linux/arm64`），支持多机端到端加密配置同步、托管对象存储与客户端自动更新。

## 界面预览

<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="site/assets/screenshots/home-dark.png" />
    <source media="(prefers-color-scheme: light)" srcset="site/assets/screenshots/home.png" />
    <img src="site/assets/screenshots/home.png" alt="SkyVault 概览界面" width="880" />
  </picture>
</p>

> 更多截图（深色模式、历史版本、本地备份、设置页）请见 [项目官网](https://ioucode.github.io/skyvault/#screenshots)。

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

> Paradox Mods 的订阅关系保存在 Paradox 账号里。多台电脑请登录**同一个 Paradox 账号**，否则游戏启动时可能按账号的 playset 清理未订阅的 Mod。

## 快速开始（Windows 客户端）

1. 前往 [GitHub Releases](https://github.com/ioucode/skyvault/releases/latest) 下载单文件 `SkyVault.exe`（可核对同目录 `SkyVault.exe.sha256`），或通过 Scoop 安装：
   ```powershell
   scoop install https://raw.githubusercontent.com/ioucode/skyvault/main/packaging/scoop/skyvault.json
   ```
2. 双击运行，在「设置 → 存储方式」选择任一后端：
   - **同步盘文件夹**（默认）：指向 OneDrive / 坚果云 / 中国移动云盘等本地同步目录（写入均为不可变新文件，不会产生冲突副本）。
   - **WebDAV / NAS**：内置坚果云、Nextcloud、群晖、QNAP、TrueNAS、OpenMediaVault 模板。
   - **S3 兼容**：AWS S3 / Cloudflare R2 / MinIO 等。
   - **自建云端账号后台**：在登录框填写你的后台 URL、用户名和密码即可。
3. （推荐）配置 **Steam 启动项**，在 Steam 中右键游戏 → 属性 → 启动选项填入：
   ```text
   "D:\Tools\SkyVault\SkyVault.exe" --steam-launch %command%
   ```
   之后从 Steam 直接启动游戏也会先同步云端最新存档，退出游戏后自动同步回云端。

更多操作细节（冲突处理、历史版本回滚、游戏中快照、外部 `.cok` 导入、FAQ）请查看 **[项目官网与完整操作手册](https://ioucode.github.io/skyvault/)**。

---

## 服务端自部署（可选）

多架构容器镜像托管在 GitHub Container Registry，同时支持 `linux/amd64` 与 `linux/arm64`：

```bash
docker pull ghcr.io/ioucode/skyvault-server:latest
```

### 一键启动（推荐）

一行命令自动生成随机数据库密码、拉取多架构镜像启动服务，并自动创建首个管理员账号打印激活码：

```bash
curl -fsSL https://raw.githubusercontent.com/ioucode/skyvault/main/deploy/quickstart.sh | bash
```

> 可通过环境变量自定义端口或管理员名，例如：`SKYVAULT_PORT=9090 ADMIN_USER=myadmin curl -fsSL https://raw.githubusercontent.com/ioucode/skyvault/main/deploy/quickstart.sh | bash`

### 生产环境自动 HTTPS 部署（Caddy）

如果服务器已有公网域名并放行 80/443 端口，可直接使用自带 Caddy 自动证书的 [deploy/docker-compose.caddy.yml](deploy/docker-compose.caddy.yml)：

```bash
# 在 .env 中填入 SKYVAULT_DOMAIN=skyvault.example.com 与 POSTGRES_PASSWORD=...
docker compose -f deploy/docker-compose.caddy.yml up -d
docker compose -f deploy/docker-compose.caddy.yml exec skyvault /cs2sync-server create-user admin --admin
```

### 手动 Docker Compose 部署

```bash
mkdir -p skyvault-server && cd skyvault-server
curl -fsSLO https://raw.githubusercontent.com/ioucode/skyvault/main/deploy/docker-compose.yml
curl -fsSLO https://raw.githubusercontent.com/ioucode/skyvault/main/deploy/.env.example
cp .env.example .env

# 编辑 .env，修改 POSTGRES_PASSWORD（按需配置 S3/R2、OIDC、GITHUB_REPO）
vi .env

docker compose up -d
```

创建首个管理员账号（会输出一次性激活码，打开网页端激活并设置主密码）：

```bash
docker compose exec skyvault /cs2sync-server create-user admin --admin
```

建议前置 Caddy / Nginx / Traefik 提供 HTTPS，并在客户端登录框填入你的域名（如 `https://skyvault.example.com`）。

### Kubernetes Helm 部署

仓库内置通用 Helm Chart（[chart/cs2sync/](chart/cs2sync/)）：

```bash
kubectl create secret generic skyvault-db \
  --from-literal=DATABASE_URL='postgres://user:pass@postgres:5432/skyvault?sslmode=require'

helm upgrade --install skyvault ./chart/cs2sync \
  --set env.PUBLIC_URL=https://skyvault.example.com

# 创建首个管理员
kubectl exec deploy/skyvault -- /cs2sync-server create-user admin --admin
```

### 常用环境变量

| 变量 | 必填 | 说明 |
| --- | --- | --- |
| `DATABASE_URL` | ✅ | PostgreSQL 连接串 |
| `LISTEN` | ❌ | 监听地址，默认 `:8080` |
| `TRUST_CF_HEADERS` | ❌ | 是否信任 `CF-Connecting-IP` 用于限流，默认 `true` |
| `STORAGE_ENDPOINT` / `STORAGE_BUCKET` / `STORAGE_ACCESS_KEY` / `STORAGE_SECRET_KEY` | ❌ | 启用托管 S3 / Cloudflare R2 / MinIO 存储 |
| `STORAGE_REGION` / `DEFAULT_QUOTA_GB` | ❌ | 默认 `auto` / `10` |
| `GITHUB_REPO` / `GITHUB_TOKEN` / `RELEASE_SYNC_INTERVAL` | ❌ | 从 GitHub Releases 自动同步客户端更新（需同时启用托管存储） |
| `PUBLIC_URL` / `OIDC_ISSUER` / `OIDC_CLIENT_ID` / `OIDC_CLIENT_SECRET` / `OIDC_USERS` / `OIDC_ESCROW_KEY` | ❌ | 启用 OIDC 统一认证登录 |

---

## 目录结构

```text
src/CS2Sync.Core    同步核心（跨平台）：扫描、规划、执行、存储后端
src/CS2Sync.App     Windows WPF 客户端
server/             可选配置与托管存储后台（Go + 内嵌 Web）
deploy/             Docker Compose 与环境变量模板
chart/cs2sync/      Kubernetes Helm Chart
site/               GitHub Pages 项目官网与操作/部署手册
spec/               跨语言加密测试向量
tests/              xUnit 单元测试
```

## 安全与许可证

- 安全漏洞上报与加密机制请见 [SECURITY.md](SECURITY.md)。
- 第三方依赖及许可声明请见 [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md)。
- 本项目基于 [Apache-2.0](LICENSE) 许可证开源。
