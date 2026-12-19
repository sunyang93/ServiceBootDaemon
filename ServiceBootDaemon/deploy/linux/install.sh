#!/usr/bin/env bash
# 将 ServiceBootDaemon 安装为 Linux systemd 系统服务。
# 用法：
#   dotnet publish -c Release -r linux-x64 --self-contained true -p:PublishSingleFile=true -o ./publish/linux-x64
#   sudo ./install.sh ./publish/linux-x64
set -euo pipefail

if [[ $EUID -ne 0 ]]; then
    echo "请使用 root 权限运行（sudo $0 ...）" >&2
    exit 1
fi

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
SOURCE_DIR="${1:-$SCRIPT_DIR/../../publish/linux-x64}"
INSTALL_DIR="/opt/servicebootdaemon"
SERVICE_NAME="servicebootdaemon"
SERVICE_USER="servicebootdaemon"
UNIT_FILE="/etc/systemd/system/${SERVICE_NAME}.service"

if [[ ! -f "$SOURCE_DIR/ServiceBootDaemon" ]]; then
    echo "未在 $SOURCE_DIR 找到已发布的 ServiceBootDaemon 可执行文件。" >&2
    echo "请先执行发布命令，或传入正确的发布目录。" >&2
    exit 1
fi

if ! id -u "$SERVICE_USER" >/dev/null 2>&1; then
    useradd --system --no-create-home --shell /usr/sbin/nologin "$SERVICE_USER"
fi

install -d -m 0755 "$INSTALL_DIR"
cp -a "$SOURCE_DIR"/. "$INSTALL_DIR"/
chmod +x "$INSTALL_DIR/ServiceBootDaemon"
# 运行账户需要写入 appsettings.json（更新 BinaryPath）以及 Package、Service、logs 目录。
install -d -o "$SERVICE_USER" -g "$SERVICE_USER" -m 0755 "$INSTALL_DIR/logs"
chown -R "$SERVICE_USER:$SERVICE_USER" "$INSTALL_DIR"

install -m 0644 "$SCRIPT_DIR/${SERVICE_NAME}.service" "$UNIT_FILE"

systemctl daemon-reload
systemctl enable "$SERVICE_NAME"
systemctl restart "$SERVICE_NAME"

echo "服务 ${SERVICE_NAME} 已安装并启动。"
systemctl --no-pager --full status "$SERVICE_NAME" || true
echo "查看日志：tail -f ${INSTALL_DIR}/logs/log-*.json"
