#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."
[[ -d ".cache/sdk-contract-$(cat CONTRACT_VERSION)/fixtures" ]] || ./scripts/contract.sh >/dev/null
dotnet test
