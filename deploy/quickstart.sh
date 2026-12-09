#!/usr/bin/env bash
set -euo pipefail

# SkyVault Server 一键启动脚本
# 用法：
#   curl -fsSL https://raw.githubusercontent.com/ioucode/skyvault/main/deploy/quickstart.sh | bash
# 可选环境变量：
#   INSTALL_DIR=./skyvault-server  SKYVAULT_PORT=8080  ADMIN_USER=admin

INSTALL_DIR="${INSTALL_DIR:-./skyvault-server}"
SKYVAULT_PORT="${SKYVAULT_PORT:-8080}"
ADMIN_USER="${ADMIN_USER:-admin}"
REPO_RAW="https://raw.githubusercontent.com/ioucode/skyvault/main/deploy"

info()  { printf '\033[1;34m[SkyVault]\033[0m %s\n' "$*"; }
ok()    { printf '\033[1;32m[SkyVault]\033[0m %s\n' "$*"; }
warn()  { printf '\033[1;33m[SkyVault]\033[0m %s\n' "$*"; }
fail()  { printf '\033[1;31m[SkyVault]\033[0m %s\n' "$*" >&2; exit 1; }

command -v docker >/dev/null 2>&1 || fail "未检测到 docker，请先安装 Docker：https://docs.docker.com/engine/install/"
docker compose version >/dev/null 2>&1 || fail "未检测到 docker compose 插件（v2），请升级 Docker。"

mkdir -p "$INSTALL_DIR"
cd "$INSTALL_DIR"

if [ ! -f docker-compose.yml ]; then
  info "下载 docker-compose.yml..."
  curl -fsSLO "$REPO_RAW/docker-compose.yml"
fi

if [ ! -f .env.example ]; then
  curl -fsSLO "$REPO_RAW/.env.example"
fi

if [ ! -f .env ]; then
  info "生成随机数据库密码并写入 .env..."
  if command -v openssl >/dev/null 2>&1; then
    PG_PASS="$(openssl rand -hex 20)"
  else
    PG_PASS="$(tr -dc 'A-Za-z0-9' </dev/urandom | head -c 32)"
  fi
  cp .env.example .env
  sed -i.bak -e "s/^POSTGRES_PASSWORD=.*/POSTGRES_PASSWORD=${PG_PASS}/" \
             -e "s/^SKYVAULT_PORT=.*/SKYVAULT_PORT=${SKYVAULT_PORT}/" .env
  rm -f .env.bak
  chmod 600 .env
else
  warn "检测到已有 .env，保留现有配置。"
  # 读取已有端口用于健康检查
  EXISTING_PORT="$(grep -E '^SKYVAULT_PORT=' .env | tail -n1 | cut -d= -f2 || true)"
  if [ -n "$EXISTING_PORT" ]; then
    SKYVAULT_PORT="$EXISTING_PORT"
  fi
fi

info "拉取最新多架构镜像并启动服务..."
docker compose pull
docker compose up -d

info "等待服务就绪 (http://127.0.0.1:${SKYVAULT_PORT}/readyz)..."
READY=0
for _ in $(seq 1 30); do
  if curl -fsS "http://127.0.0.1:${SKYVAULT_PORT}/readyz" >/dev/null 2>&1; then
    READY=1
    break
  fi
  sleep 2
done

if [ "$READY" -ne 1 ]; then
  warn "等待就绪超时，请检查日志：docker compose logs -f"
  exit 1
fi

ok "服务已就绪！"
info "尝试创建首个管理员账号 (${ADMIN_USER})..."
if OUT="$(docker compose exec -T skyvault /cs2sync-server create-user "$ADMIN_USER" --admin 2>&1)"; then
  echo ""
  echo "$OUT"
  echo ""
else
  warn "管理员账号可能已存在或创建跳过：$OUT"
fi

ok "部署完成！常用信息："
echo "  - 本地访问地址：http://127.0.0.1:${SKYVAULT_PORT}"
echo "  - 配置文件路径：$(pwd)/.env"
echo "  - 查看运行日志：cd $(pwd) && docker compose logs -f"
echo "  - 生产环境建议前置 Caddy / Nginx / Traefik 配置 HTTPS 后，在 Windows 客户端登录框填入你的域名。"
