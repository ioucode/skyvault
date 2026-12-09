# Changelog

All notable changes to SkyVault are documented in this file.

## [v0.3.1] - 2026-12-09

### Added
- **无自建后台自动更新**：当客户端未配置自定义后台地址时，自动回退至 GitHub Releases API 检查新版，下载并校验 `SkyVault.exe.sha256`（与 GitHub 资产摘要双重核对）后原地升级，保留 90 秒启动失败自动回滚保护。
- **登录框后台地址体验优化**：未填协议时自动补全 `https://`；输入地址失焦后自动探测 OIDC 并动态展示统一认证按钮。
- **部署与分发增强**：新增一键启动脚本（`deploy/quickstart.sh`）、带 Caddy 自动 HTTPS 的生产 Compose 模板（`deploy/docker-compose.caddy.yml`）、Scoop 安装清单（`packaging/scoop/skyvault.json`）及英文文档（`README_EN.md`）。
- **官网与发布页**：GitHub Pages 官网新增 6 张 CI 实机截图灯箱画廊，GitHub Releases 自动生成标准校验说明与 GHCR 镜像拉取命令。

## [v0.3.0] - 2026-12-09

### Added
- 首个公开开源版本（Apache-2.0）。
- Windows 10/11 x64 单文件桌面客户端（`SkyVault.exe` + `.sha256`）：
  - 内容寻址（SHA-256）+ 不可变历史版本 + 三方比对冲突解决。
  - 支持同步盘文件夹、WebDAV / NAS、S3 / Cloudflare R2 / MinIO 及可选自建云端账号后台。
  - 支持游戏运行中定时快照备份、同步前本地备份、外部 `.cok` 存档导入、Steam 启动项联动与关机保护。
  - 浅色 / 深色 / 跟随系统主题，中文 / English 双语界面。
- 可选自建服务端（Go + PostgreSQL + 内嵌 Web 管理端）：
  - 端到端加密配置同步（PBKDF2 + Argon2id + AES-256-GCM）、可选 S3/R2 托管存储、OIDC 统一认证与客户端自动更新。
  - 发布 GHCR 多架构镜像（`ghcr.io/ioucode/skyvault-server`，支持 `linux/amd64`、`linux/arm64`）。
- 提供 Docker Compose 一键部署模板、Kubernetes Helm Chart 及 GitHub Pages 官网与完整操作/部署手册。
