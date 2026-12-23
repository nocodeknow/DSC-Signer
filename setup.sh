#!/usr/bin/env bash
# One time, after a fresh clone: installs the .NET SDK inside this folder.
set -euo pipefail
cd "$(dirname "$0")"
mkdir -p .tools
curl -fsSL https://dot.net/v1/dotnet-install.sh -o .tools/dotnet-install.sh
bash .tools/dotnet-install.sh --channel 10.0 --install-dir "$PWD/.tools/dotnet" --no-path
