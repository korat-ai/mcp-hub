#!/usr/bin/env bash
# Run in a clean checkout. No npm publish, account or remote transport.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT

cd "$here/../typescript"
export npm_config_audit=false npm_config_fund=false
npm ci --ignore-scripts
npm test
npm pack --offline --ignore-scripts --pack-destination "$tmp"

# Reuse only the locked dependencies. No link to the source package or its dist/.
cp package.json package-lock.json "$here/runbooks-v1.json" "$here/consume.mts" "$tmp"
cd "$tmp"
export npm_config_offline=true
npm pkg set name=standalone-consumer
npm ci --ignore-scripts
npm install --ignore-scripts --no-save ./*.tgz
test -f node_modules/@korat-ai/publisher/dist/LICENSE
./node_modules/.bin/tsc --strict --target ES2022 --module NodeNext consume.mts
node consume.mjs
