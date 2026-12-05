#!/bin/bash
# KTP File Distributor Installation Script for Ubuntu 24

set -e

INSTALL_DIR="/opt/ktp-file-distributor"
SERVICE_USER="ftpuser"
SERVICE_GROUP="ftpuser"
WATCH_DIR="/home/dod/distribute"

echo "=== KTP File Distributor Installation ==="

# Check if running as root
if [ "$EUID" -ne 0 ]; then
    echo "Please run as root (sudo)"
    exit 1
fi

# The unit runs as this user; systemd refuses to start a unit whose user is missing.
if ! id "$SERVICE_USER" >/dev/null 2>&1; then
    echo "Service user $SERVICE_USER does not exist; create it first"
    exit 1
fi

# Re-running this over a live install is not an update: that is the binary-only procedure in CLAUDE.md.
if [ -e "$INSTALL_DIR/KTPFileDistributor" ] && [ "${1:-}" != "--reinstall" ]; then
    echo "$INSTALL_DIR already holds an install. To update it, replace the binary only (CLAUDE.md, Update Procedure)."
    echo "To run this anyway, pass --reinstall; the existing appsettings.json and servers.json are kept."
    exit 1
fi

# Install .NET 8 runtime if not present
if ! command -v dotnet &> /dev/null; then
    echo "Installing .NET 8 runtime..."
    apt-get update
    apt-get install -y dotnet-runtime-8.0
fi

# Create installation directory
echo "Creating installation directory..."
mkdir -p "$INSTALL_DIR"
mkdir -p "$INSTALL_DIR/logs"

# Published files are either in ./publish (run from the build output's parent) or beside
# this script (build-linux.ps1 copies install.sh into publish/ and says to run it there).
if [ -f ./publish/KTPFileDistributor ]; then
    SRC_DIR=./publish
else
    SRC_DIR="$(cd "$(dirname "$0")" && pwd)"
fi
[ -f "$SRC_DIR/KTPFileDistributor" ] || { echo "No KTPFileDistributor binary in $SRC_DIR"; exit 1; }
echo "Copying application files from $SRC_DIR..."
# The published appsettings.json carries placeholders; copying it over a configured one would
# leave the service running with no Discord relay and the default patterns.
if [ -f "$INSTALL_DIR/appsettings.json" ]; then
    echo "Keeping the existing appsettings.json"
    find "$SRC_DIR" -mindepth 1 -maxdepth 1 ! -name appsettings.json -exec cp -r {} "$INSTALL_DIR/" \;
else
    cp -r "$SRC_DIR"/. "$INSTALL_DIR/"
fi

# Create the watch directory only if it is missing. An existing tree keeps its owner:
# on the data server it is distributor:distributor, and the service user is in that group.
if [ ! -d "$WATCH_DIR" ]; then
    echo "Creating watch directory..."
    mkdir -p "$WATCH_DIR"
    chown "$SERVICE_USER:$SERVICE_GROUP" "$WATCH_DIR"
fi

# Set permissions
echo "Setting permissions..."
chown -R "$SERVICE_USER:$SERVICE_GROUP" "$INSTALL_DIR"
chmod +x "$INSTALL_DIR/KTPFileDistributor"

# Install systemd service
echo "Installing systemd service..."
cp "$INSTALL_DIR/ktp-file-distributor.service" /etc/systemd/system/
systemctl daemon-reload

# Enable and start service
echo "Enabling service..."
systemctl enable ktp-file-distributor

echo ""
echo "=== Installation Complete ==="
echo ""
echo "Next steps:"
echo "1. Edit configuration: nano $INSTALL_DIR/appsettings.json"
echo "2. Edit server list: nano $INSTALL_DIR/servers.json"
echo "3. Start service: sudo systemctl start ktp-file-distributor"
echo "4. Check status: sudo systemctl status ktp-file-distributor"
echo "5. View logs: sudo journalctl -u ktp-file-distributor -f"
echo ""
echo "Watch directory: $WATCH_DIR"
echo "Logs directory: $INSTALL_DIR/logs"
