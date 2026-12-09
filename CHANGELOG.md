# Changelog

All notable changes to SkyVault are documented in this file.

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
