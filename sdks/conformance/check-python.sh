#!/usr/bin/env bash
# Build a wheel, then use it outside the checkout without the dev environment.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT

cd "$here/../python"
export UV_PROJECT_ENVIRONMENT="$tmp/build"
uv sync --locked
uv run --no-sync python -m pytest -q
uv build --offline --wheel --out-dir "$tmp"
export UV_PROJECT_ENVIRONMENT="$tmp/consumer"
uv sync --locked --offline --no-dev --no-install-project
python="$UV_PROJECT_ENVIRONMENT/bin/python"
uv pip install --offline --python "$python" --no-deps "$tmp"/*.whl
uv pip check --python "$python"
cp "$here/consume.py" "$here/runbooks-v1.json" "$tmp"
cd "$tmp"
"$python" -I consume.py
