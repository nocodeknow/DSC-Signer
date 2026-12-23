# DSC Signer

Windows app that signs PDFs with a DSC on a USB token. First target: ePass2003.

**Status:** version 1.0.0. Finds the signature place by itself in one form, TDS certificate Form 131; in other PDFs you place the box. Signing one PDF is confirmed with a real ePass2003 token on Windows. **Bulk signing is not yet confirmed with a real token.**

## Download

Get `DSC-Signer.zip` from the [Releases page](https://github.com/nocodeknow/DSC-Signer/releases), **extract all of it**, and keep the files together. GitHub Actions builds it from this code.

It is not code-signed yet, so Windows SmartScreen or an antivirus may warn about it. Each release lists SHA-256 checksums, so you can check that your copy is the one built here. Report a wrong detection to the antivirus maker as a false positive.

## Use

1. Plug in the token. Its driver (ePass2003 software) must be installed. The certificate appears in the app by itself.
2. Run `DSC Signer.exe`. Nothing else needs installing.
3. Open PDFs, or a ZIP or RAR file with PDFs in it. You can also drop them, or a folder, on the window.
4. Drag on the page where the signature should go. In TDS certificates it is placed for you (see below). Drag the box to move it, or a corner to resize it; the box shows the real signature.
5. Choose the certificate and press **Sign**. The app remembers it for next time.
6. Enter the PIN in the token's own window. This app never sees the PIN.

| Key | Action |
| --- | --- |
| Ctrl+O / Ctrl+S | Open / sign |
| Page Up / Page Down | Previous / next page |
| Ctrl++ / Ctrl+- | Zoom |
| Delete | Remove the PDF from the list (the file stays) |

The original PDF is never changed. The signed copy is checked before it is saved.

Adobe Reader may say "validity unknown" until the Indian CCA root certificate is trusted on that PC. That is about trust settings, not a broken signature.

## Bulk signing

Select many PDFs, or a ZIP or RAR file, in **Open PDFs**, or drop them on the window. The list shows which are ready, which need a box, and which cannot be signed. **Sign PDFs** asks for a folder and signs all that are ready.

- **Use this box for … other PDFs** copies the box to PDFs that have none, at the same place on the same page number. It skips PDFs that look different or have no text to compare, such as scans.
- The token is opened once per batch, so most drivers should ask for the PIN once. This depends on the driver.
- The batch stops at the first token error, because repeated wrong PINs can lock a token.
- From a ZIP or RAR file, every PDF in it is used, also those in its folders. Other files are ignored. The results are ordinary PDFs. The contents stay in memory and are not unpacked to disk.
- Existing files are never replaced; a number is added to the name instead.

## Automatic placing

In TDS certificates (tested with Form 131) the app finds the empty cell under "Signature of person responsible for deduction of tax", opens that page and puts the box there. You can still drag a different box.

**Safety check:** a Form 131 whose signature table differs too much from the usual one is refused, with the reason. Small changes pass.

| Still signs | Refused |
| --- | --- |
| Table anywhere on any page | "Name:", "Place", "Date" or "Designation" missing or elsewhere |
| Rows from 0.6 to 2.5 times the usual height | Signature space smaller or larger than that |
| Columns moved a little, page or text scaled | Columns clearly in other places, page sideways |
| Different names, dates and amounts | Text already in the signature cell |

Other kinds of PDF are not checked, because you place the box yourself.

## Not supported yet

It refuses these, with a message, instead of damaging them:

- PDFs that are already signed
- PDFs with a password or restrictions
- ZIP and RAR files with a password, and split RAR files
- XFA forms, and PDFs with an empty signature field named `Signature1`

Later: trusted timestamp, multiple signers.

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
./build.sh                                   # makes dist/DSC-Signer.zip
dotnet build tests
tests/bin/Debug/net10.0/Tests signing /tmp/dsc-test
tests/bin/Debug/net10.0/Tests window  /tmp/dsc-test
tests/bin/Debug/net10.0/Tests real    /tmp/dsc-test "<folder of PDFs>"
tests/bin/Debug/net10.0/Tests bulk    /tmp/dsc-test "<folder of TDS certificates>"
```

The tests need `pdfsig` (package `poppler-utils`).

## Release

Run the tests, update `<Version>` in `src/DscSigner.csproj`, commit, then push a matching tag such as `v0.2.1`. GitHub builds and publishes it. It does not run the tests.
