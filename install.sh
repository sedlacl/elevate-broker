#!/usr/bin/env bash
# Installs elevate-broker into /usr/local/bin (owned by root: the broker runs as root, so
# no other user may be able to replace it) and creates the audit log folder.
#   sudo ./install.sh              install ./publish/linux-<arch>/elevate-broker
#   sudo ./install.sh --uninstall  remove it (the audit log stays in /var/log/elevate-broker)
set -euo pipefail
cd "$(dirname "$0")"

if [ "$(id -u)" -ne 0 ]; then
  echo "run it as root: sudo $0 $*" >&2
  exit 1
fi

bin=/usr/local/bin/elevate-broker
if [ "${1:-}" = "--uninstall" ]; then
  pkill -x elevate-broker || true
  rm -f "$bin" /run/elevate-broker/*.sock
  echo "Removed $bin"
  exit 0
fi

case "$(uname -m)" in
  x86_64) rid=linux-x64 ;;
  aarch64 | arm64) rid=linux-arm64 ;;
  *) echo "unsupported architecture: $(uname -m)" >&2; exit 1 ;;
esac
src="publish/$rid/elevate-broker"
[ -f "$src" ] || { echo "Not built yet: run ./build.sh first." >&2; exit 1; }
for tool in /usr/bin/sudo /usr/bin/setsid /bin/bash; do
  [ -x "$tool" ] || { echo "missing $tool" >&2; exit 1; }
done
[ -x /usr/bin/screen ] || echo "note: /usr/bin/screen is missing; 'start --screen' will not work" >&2

if pgrep -x elevate-broker >/dev/null; then
  echo "elevate-broker is running. Quit it (Q) and run the installer again." >&2
  exit 1
fi

install -o root -g root -m 0755 "$src" "$bin"
install -d -o root -g root -m 0700 /var/log/elevate-broker
echo "Installed $bin"
echo "Start it: elevate-broker start            (in this terminal, e.g. ssh -t <host> elevate-broker start)"
echo "      or: elevate-broker start --screen   (in a root-owned screen session)"
