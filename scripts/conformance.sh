#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."
contract=${DUCKPANEL_CONTRACT:-$(./scripts/contract.sh)}

./scripts/build-native.sh
dotnet build -c Release -warnaserror
exec node "$contract/dist/cli.js" --adapter \
  'dotnet conformance/Duckpanel.ConformanceAdapter/bin/Release/net11.0/Duckpanel.ConformanceAdapter.dll'
