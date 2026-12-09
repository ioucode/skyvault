<div align="center">

<img src="site/app.png" alt="SkyVault" width="80" height="80" />

# SkyVault

**Cloud Save & Mod Full Sync Tool for *Cities: Skylines II***

[![Platform](https://img.shields.io/badge/platform-Windows%2010%20%2F%2011%20x64-0078D4?style=flat-square)](https://github.com/ioucode/skyvault/releases/latest)
[![.NET](https://img.shields.io/badge/.NET-10%20WPF-512BD4?style=flat-square)](src/CS2Sync.App)
[![Docker](https://img.shields.io/badge/GHCR-amd64%20%7C%20arm64-2496ED?style=flat-square)](https://github.com/ioucode/skyvault/pkgs/container/skyvault-server)
[![License](https://img.shields.io/badge/license-Apache--2.0-059669?style=flat-square)](LICENSE)

[简体中文](README.md) · **English** · [Website & Manual](https://ioucode.github.io/skyvault/) · [Download (.exe)](https://github.com/ioucode/skyvault/releases/latest) · [Changelog](CHANGELOG.md)

</div>

---

## Overview

**SkyVault** is an open-source Windows desktop tool (WPF / .NET 10) designed specifically for *Cities: Skylines II*. Inspired by [Kiowx/save_manager](https://github.com/Kiowx/save_manager), it keeps your **city saves, maps, Paradox Mods cache, local mods, and mod settings** in sync across multiple PCs—so you never have to re-download gigabytes of mods on another machine.

- **Zero Steam intrusion**: No DLL injection or Steam client modification. Works directly on the game user-data directory.
- **Standalone by default**: Runs in local mode out of the box with Sync Folders (OneDrive, etc.), WebDAV/NAS, or S3/R2.
- **Content-addressed & safe**: SHA-256 deduplicated `blobs/`, immutable version manifests, 3-way conflict resolution, in-game save snapshots, Windows shutdown guard, and automatic GitHub Releases updates with 90-second startup rollback protection.
- **Optional self-hosted server**: Single-binary Go + PostgreSQL backend with multi-arch GHCR images (`linux/amd64`, `linux/arm64`) for E2E-encrypted config sync, optional hosted S3/R2 storage, and OIDC SSO.

<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="site/assets/screenshots/home-dark.png" />
    <source media="(prefers-color-scheme: light)" srcset="site/assets/screenshots/home.png" />
    <img src="site/assets/screenshots/home.png" alt="SkyVault Overview" width="880" />
  </picture>
</p>

## What Gets Synced

Root directory: `%USERPROFILE%\AppData\LocalLow\Colossal Order\Cities Skylines II`

| Scope | Paths | Default |
| --- | --- | --- |
| City Saves | `Saves/**` (`.cok` + `.cok.cid`) | ✅ |
| Maps | `Maps/**` | ✅ |
| Paradox Mods Cache | `.cache/Mods/mods_subscribed/**`, `.cache/Mods/playsets_metadata/**` | ✅ |
| Local Mods | `Mods/**` (including disabled `.`-prefixed folders) | ✅ |
| Mod Settings & Data | `ModsSettings/**`, `ModsData/**` | ✅ |
| Game Settings | `*.coc` (machine-specific graphics/keybinds) | ❌ |

Logs (`*.log`, `Logs/`) are never synced. Sign into the **same Paradox account** on all PCs so the game keeps your active playset intact.

## Quick Start (Windows Client)

1. Download `SkyVault.exe` from [GitHub Releases](https://github.com/ioucode/skyvault/releases/latest) (or install via Scoop: `scoop install https://raw.githubusercontent.com/ioucode/skyvault/main/packaging/scoop/skyvault.json`).
2. Launch `SkyVault.exe` and choose a storage backend in **Settings → Storage**:
   - **Sync Folder** (default): Point to your local OneDrive / cloud sync folder.
   - **WebDAV / NAS**: Built-in templates for Nextcloud, Synology, QNAP, TrueNAS, OpenMediaVault, etc.
   - **S3-compatible**: AWS S3, Cloudflare R2, MinIO, etc.
   - **Self-hosted Server** (optional): Sign in with your server URL, username, and password.
3. *(Recommended)* Configure **Steam Launch Options** for *Cities: Skylines II* so launching from Steam automatically syncs before and after playing:
   ```text
   "D:\Tools\SkyVault\SkyVault.exe" --steam-launch %command%
   ```

## Optional: Self-Hosted Server

Multi-arch container image (`linux/amd64` & `linux/arm64`):

```bash
docker pull ghcr.io/ioucode/skyvault-server:latest
```

### One-Command Quickstart

```bash
curl -fsSL https://raw.githubusercontent.com/ioucode/skyvault/main/deploy/quickstart.sh | bash
```

### Production HTTPS (Caddy + PostgreSQL + SkyVault)

Use [deploy/docker-compose.caddy.yml](deploy/docker-compose.caddy.yml) with `SKYVAULT_DOMAIN` and `POSTGRES_PASSWORD` set in `.env`:

```bash
docker compose -f deploy/docker-compose.caddy.yml up -d
docker compose -f deploy/docker-compose.caddy.yml exec skyvault /cs2sync-server create-user admin --admin
```

### Kubernetes Helm Chart

```bash
kubectl create secret generic skyvault-db \
  --from-literal=DATABASE_URL='postgres://user:pass@postgres:5432/skyvault?sslmode=require'

helm upgrade --install skyvault ./chart/cs2sync \
  --set env.PUBLIC_URL=https://skyvault.example.com
```

## Security & License

- Security policy & vulnerability reporting: [SECURITY.md](SECURITY.md)
- Third-party notices: [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md)
- Licensed under the [Apache-2.0 License](LICENSE).
