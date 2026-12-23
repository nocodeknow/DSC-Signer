#!/usr/bin/env bash
# Builds the Windows program: dist/DSC-Signer.zip, holding one folder with the program and its DLLs.
# Not compressed into one self-unpacking exe on purpose: antivirus programs distrust those.
set -euo pipefail
cd "$(dirname "$0")"
source ./env.sh
app="dist/DSC Signer"
dotnet publish src -c Release -r win-x64 --self-contained -o "$app" \
  -p:PublishSingleFile=true -p:DebugType=none # no ReadyToRun: PDFtoImage then fails to open PDFs
rm -f "$app/libHarfBuzzSharp.pdb" "$app/libSkiaSharp.pdb" dist/DSC-Signer.zip # debug files and the previous zip
cp THIRD-PARTY-NOTICES.txt src/Assets/LiberationSans-LICENSE.txt "$app/"
(cd dist && zip -qr DSC-Signer.zip "DSC Signer")
