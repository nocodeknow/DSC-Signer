#!/usr/bin/env bash
# Builds one self-contained Windows program: dist/DSC Signer.exe
set -euo pipefail
cd "$(dirname "$0")"
source ./env.sh
dotnet publish src -c Release -r win-x64 --self-contained -o dist \
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true \
  -p:EnableCompressionInSingleFile=true -p:DebugType=none
rm -f dist/libHarfBuzzSharp.pdb dist/libSkiaSharp.pdb # debug files, not needed to run
