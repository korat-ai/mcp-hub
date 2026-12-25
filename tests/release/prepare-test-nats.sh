#!/usr/bin/env bash
# Dedicated to the Linux x64 product checks. Keep the broker on the same
# release line as the local nats:2.9 test container.
set -euo pipefail
umask 077
mkdir -- "${1:?new test directory required}"
cd -- "$1"
name=nats-server-v2.9.25-linux-amd64
# https://github.com/nats-io/nats-server/releases/download/v2.9.25/SHA256SUMS
digest=2da5e9ba29ec29a5e44775c1cfe8ade6e3506606b4b361276dfd8a08f273da99
curl --fail --silent --show-error --location --proto '=https' --proto-redir '=https' \
  --connect-timeout 30 --max-time 120 --retry 2 \
  "https://github.com/nats-io/nats-server/releases/download/v2.9.25/$name.tar.gz" > server.tar.gz
printf '%s  server.tar.gz\n' "$digest" | sha256sum --check
tar -xzf server.tar.gz --strip-components=1 "$name/nats-server"
test -x nats-server
