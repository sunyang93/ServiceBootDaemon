#!/usr/bin/env bash
# 停止并卸载 ServiceBootDaemon Linux systemd 服务。
set -euo pipefail

if [[ $EUID -ne 0 ]]; then
    echo "请使用 root 权限运行（sudo $0）" >&2
    exit 1
fi

SERVICE_NAME="servicebootdaemon"
INSTALL_DIR="/opt/servicebootdaemon"
SERVICE_USER="servicebootdaemon"

systemctl disable --now "$SERVICE_NAME" 2>/dev/null || true
rm -f "/etc/systemd/system/${SERVICE_NAME}.service"
systemctl daemon-reload

rm -rf "$INSTALL_DIR"
if id -u "$SERVICE_USER" >/dev/null 2>&1; then
    userdel "$SERVICE_USER" || true
fi

echo "服务 ${SERVICE_NAME} 已卸载。"
