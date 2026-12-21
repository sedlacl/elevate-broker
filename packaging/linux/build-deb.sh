#!/usr/bin/env bash
# Packs a built Linux binary into a .deb:
#   packaging/linux/build-deb.sh <version> <path/to/elevate-broker> [output folder]
# Installs /usr/bin/elevate-broker (root:root 0755) and /var/log/elevate-broker (root, 0700).
# Needs dpkg-deb and objdump (binutils).
set -euo pipefail
umask 022   # folders in the package get 0755 whatever the builder's umask is

version=${1:?version, e.g. 1.2.3}
binary=${2:?path to the elevate-broker binary}
out=${3:-dist}
repo=$(cd "$(dirname "$0")/../.." && pwd)

case "$(file -b "$binary")" in
  *x86-64*) arch=amd64 ;;
  *aarch64*) arch=arm64 ;;
  *) echo "cannot tell the architecture of $binary: $(file -b "$binary")" >&2; exit 1 ;;
esac

# The newest glibc symbol version the binary needs is the libc6 version it depends on.
glibc=$(objdump -T "$binary" | grep -o 'GLIBC_[0-9.]*' | sed 's/GLIBC_//' | sort -Vu | tail -n 1)
[ -n "$glibc" ] || { echo "no GLIBC symbols found in $binary" >&2; exit 1; }

root=$(mktemp -d)
trap 'rm -rf "$root"' EXIT
chmod 0755 "$root"   # mktemp -d makes it 0700; it becomes / in the package
install -d -m 0755 "$root/DEBIAN" "$root/usr/bin" "$root/usr/share/doc/elevate-broker"
install -m 0755 "$binary" "$root/usr/bin/elevate-broker"
# The audit log holds every script that ran; root only.
install -d -m 0700 "$root/var/log/elevate-broker"
install -m 0644 "$repo/README.md" "$root/usr/share/doc/elevate-broker/README.md"
install -m 0644 "$repo/LICENSE" "$root/usr/share/doc/elevate-broker/copyright"

cat > "$root/DEBIAN/control" <<EOF
Package: elevate-broker
Version: $version
Architecture: $arch
Maintainer: sedlacl <sedlacl@users.noreply.github.com>
Installed-Size: $(du -sk "$root" | cut -f1)
Depends: libc6 (>= $glibc), sudo | sudo-rs
Recommends: screen
Section: admin
Priority: optional
Homepage: https://github.com/sedlacl/elevate-broker
Description: run root bash scripts for AI coding agents after human approval
 The agent sends bash scripts; a broker started once through sudo shows each
 script in full (with the reason and the requesting process chain) in a
 terminal - an ssh session or a root-owned screen session - and runs it as
 root only after a key press. Output and exit code go back to the agent, and
 every request is written to /var/log/elevate-broker/audit.jsonl.
EOF

mkdir -p "$out"
deb="$out/elevate-broker_${version}_${arch}.deb"
# --root-owner-group: files belong to root in the package, whoever builds it. A binary
# owned by an ordinary user would let that user swap code that later runs as root.
dpkg-deb --root-owner-group -Zxz --build "$root" "$deb" >/dev/null
echo "$deb"
