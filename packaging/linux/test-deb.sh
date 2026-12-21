#!/usr/bin/env bash
# Installs a built .deb into a clean system and checks it; run as root in a throwaway
# container, e.g.:  docker run --rm -v "$PWD:/src" -w /src ubuntu:24.04 packaging/linux/test-deb.sh dist/x.deb 1.2.3
set -euo pipefail
deb=$(realpath "${1:?path to the .deb}")
want=${2:-}
fail() { echo "FAIL: $*" >&2; exit 1; }

# Every entry root/root, nothing writable by group or others.
bad=$(dpkg-deb -c "$deb" | awk '$2 != "root/root" || substr($1, 6, 1) == "w" || substr($1, 9, 1) == "w"')
[ -z "$bad" ] || fail "package entries with wrong owner or mode:
$bad"

export DEBIAN_FRONTEND=noninteractive
apt-get update -qq
apt-get install -y -qq "$deb" >/dev/null   # pulls in the dependencies (sudo)

[ "$(stat -c '%U:%G %a' /usr/bin/elevate-broker)" = "root:root 755" ] || fail "binary: $(stat -c '%U:%G %a' /usr/bin/elevate-broker)"
[ "$(stat -c '%U:%G %a' /var/log/elevate-broker)" = "root:root 700" ] || fail "log folder: $(stat -c '%U:%G %a' /var/log/elevate-broker)"
[ -x /usr/bin/sudo ] || fail "sudo was not installed as a dependency"

got=$(elevate-broker version)
echo "$got"
[ -z "$want" ] || [ "$got" = "elevate-broker $want" ] || fail "version: $got, want $want"

useradd -m tester
rc=0; su tester -c 'elevate-broker status' || rc=$?
[ "$rc" = 79 ] || fail "status as a user: rc $rc, want 79 (not running)"
rc=0; su tester -c 'elevate-broker run --reason test --command id' || rc=$?
[ "$rc" = 79 ] || fail "run without a broker: rc $rc, want 79"
rc=0; elevate-broker serve </dev/null || rc=$?
[ "$rc" = 70 ] || fail "serve without a terminal: rc $rc, want 70"

apt-get remove -y -qq elevate-broker >/dev/null
[ ! -e /usr/bin/elevate-broker ] || fail "binary left after remove"
echo "OK: $(basename "$deb")"
