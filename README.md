# DSC Signer

Windows app that signs a PDF with a DSC on a USB token. First target: ePass2003.

**Status:** version 0.2.0. Tests pass with throwaway certificates. **Not yet confirmed with a real USB token.**

## Download

Get `DSC-Signer.exe` from the [Releases page](https://github.com/nocodeknow/DSC-Signer/releases). GitHub Actions builds it from this code. It is not code-signed, so Windows may show a SmartScreen warning.

## Use

1. Plug in the token. Its driver (ePass2003 software) must be installed.
2. Run `DSC-Signer.exe`. Nothing else needs installing.
3. Open a PDF and drag a box where the signature should go. In TDS certificates the box is placed for you (see below).
4. Choose the certificate and press **Sign and save**.
5. Enter the PIN in the token's own window. This app never sees the PIN.

The original PDF is never changed. The signed copy is checked before it is saved.

Adobe Reader may say "validity unknown" until the Indian CCA root certificate is trusted on that PC. That is about trust settings, not a broken signature.

## Automatic placing

In TDS certificates (tested with Form 131) the app finds the empty cell under "Signature of person responsible for deduction of tax", opens that page and puts the box there. You can still drag a different box. If the layout is not the expected one, nothing is placed and you drag the box yourself.

## Not supported yet

It refuses these, with a message, instead of damaging them:

- PDFs that are already signed
- PDFs with a password or restrictions
- XFA forms, and PDFs with an empty signature field named `Signature1`

Later: bulk signing, trusted timestamp, multiple signers.

## How it works

| Part | Choice |
| --- | --- |
| Token access | Windows certificate store, so it is not tied to one token brand |
| Signature | SHA-256, `adbe.pkcs7.detached`, CA chain included |
| UI | Avalonia (.NET 10), MIT |
| PDF signing | PDFsharp **6.2.4**, MIT. Do not upgrade: 6.5 and later are AGPL |
| PDF display | PDFtoImage 5.2.0 / PDFium |

## Build and test (Linux)

The .NET SDK and all packages live in `.tools/` (not in git). After a fresh clone, run `./setup.sh` once.

```bash
source ./env.sh
./build.sh                                   # makes dist/DSC Signer.exe
dotnet build tests
tests/bin/Debug/net10.0/Tests signing /tmp/dsc-test
tests/bin/Debug/net10.0/Tests window  /tmp/dsc-test
tests/bin/Debug/net10.0/Tests real    /tmp/dsc-test "<folder of PDFs>"
```

The tests need `pdfsig` (package `poppler-utils`).

## Release

Run the tests, update `<Version>` in `src/DscSigner.csproj`, commit, then push a matching tag such as `v0.2.1`. GitHub builds and publishes it. It does not run the tests.
