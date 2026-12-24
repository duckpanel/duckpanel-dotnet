#!/usr/bin/env bash
set -euo pipefail
if [[ -n "${DUCKPANEL_CONTRACT:-}" ]]; then
    DUCKPANEL_CONTRACT=$(cd "$DUCKPANEL_CONTRACT" && pwd)
    export DUCKPANEL_CONTRACT
fi
cd "$(dirname "$0")/.."
[[ -n "${DUCKPANEL_CONTRACT:-}" ]] || [[ -d ".cache/sdk-contract-$(cat CONTRACT_VERSION)/fixtures" ]] || ./scripts/contract.sh >/dev/null
dotnet test
