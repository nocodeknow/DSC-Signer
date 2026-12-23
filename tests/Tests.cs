// Exits with 1 if any check fails. Usage: dotnet run --project tests -- <signing|window|real> <output folder> [folder of PDFs, for "real"]
// Uses throwaway certificates; no token is needed. It cannot test the token driver or its PIN prompt.
using System.Diagnostics;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using DscSigner;
using PDFtoImage;
using PdfSharp.Drawing;
using PdfSharp.Pdf;
using PdfSharp.Pdf.IO;
using SkiaSharp;

var group = args[0];
var output = Directory.CreateDirectory(args[1]).FullName;
var failures = 0;
var chain = TestCertificates.Create();
var signing = chain.Signing;
var box = new SignatureBox(0.55, 0.1, 0.35, 0.1);

if (group == "signing")
{
    foreach (var rotation in new[] { 0, 90, 180, 270 })
        foreach (var crop in new[] { false, true })
            await Check($"rotation {rotation}{(crop ? ", cropped" : "")}: box lands where drawn, signature valid", async () =>
            {
                var pdf = Samples.Page(rotation, crop);
                var signed = await PdfSigner.SignAsync(pdf, 0, box, signing);
                var file = Path.Combine(output, $"r{rotation}{(crop ? "c" : "")}.pdf");
                File.WriteAllBytes(file, signed);
                ExpectPdfsigValid(file);
                var area = ChangedArea(pdf, signed);
                Expect(Near(area.X, box.X) && Near(area.Y, box.Y) && Near(area.Width, box.Width) && Near(area.Height, box.Height), $"drawn at {area}");
            });

    await Check("TDS certificate: empty cell found on page 2", () =>
    {
        var place = SignaturePlaces.Find(Samples.TdsCertificate(0)).Single();
        Expect(place.Page == 1, $"found on page {place.Page + 1}");
        // The empty row runs from 420 to 440.
        Expect(place.Box.Y > 419 / 842.0 && place.Box.Y + place.Box.Height < 441 / 842.0 && Near(place.Box.X, 285 / 595.0), $"found at {place.Box}");
        return Task.CompletedTask;
    });
    await Check("TDS certificate shown sideways is left for manual placing", () =>
    {
        Expect(SignaturePlaces.Find(Samples.TdsCertificate(90)).Count == 0, "a place was guessed");
        return Task.CompletedTask;
    });
    await Check("other PDFs and a missing Name row give no automatic place", () =>
    {
        Expect(SignaturePlaces.Find(Samples.Page(0, false)).Count == 0, "found in a plain page");
        Expect(SignaturePlaces.Find(Samples.TdsCertificate(0, withName: false)).Count == 0, "found without the Name row");
        return Task.CompletedTask;
    });
    await Check("tampered file fails the final check", async () =>
    {
        var signed = await PdfSigner.SignAsync(Samples.Page(0, false), 0, box, signing);
        signed[20] ^= 1;
        ExpectRefusal(() => PdfSigner.VerifySignature(signed), "final check");
    });
    await Check("only usable signing certificates are offered", () =>
    {
        Expect(Certificates.CanSign(signing), "signing certificate was hidden");
        Expect(!Certificates.CanSign(chain.Encryption), "encryption certificate was offered");
        Expect(!Certificates.CanSign(X509CertificateLoader.LoadCertificate(signing.RawData)), "certificate without key was offered");
        return Task.CompletedTask;
    });
    await Check("already signed PDF is refused", async () =>
    {
        var signed = await PdfSigner.SignAsync(Samples.Page(0, false), 0, box, signing);
        ExpectRefusal(() => PdfSigner.CheckCanSign(signed), "already signed");
    });
    await Check("PDF with open password is refused", () => { ExpectRefusal(() => PdfSigner.CheckCanSign(Samples.Encrypted("user", "owner")), "password"); return Task.CompletedTask; });
    await Check("PDF with only an owner password is refused", () => { ExpectRefusal(() => PdfSigner.CheckCanSign(Samples.Encrypted("", "owner")), "password"); return Task.CompletedTask; });
    await Check("file that is not a PDF is refused", () => { ExpectRefusal(() => PdfSigner.CheckCanSign("hello"u8.ToArray()), "could not be opened"); return Task.CompletedTask; });
    await Check("very small box and very long name still sign", async () =>
    {
        var signed = await PdfSigner.SignAsync(Samples.Page(0, false), 0, new SignatureBox(0.1, 0.1, 0.04, 0.02), chain.LongName);
        var file = Path.Combine(output, "tiny.pdf");
        File.WriteAllBytes(file, signed);
        ExpectPdfsigValid(file);
    });
}

if (group == "real")
{
    int ok = 0, refused = 0;
    await Parallel.ForEachAsync(Directory.EnumerateFiles(args[2], "*.pdf", SearchOption.AllDirectories).Take(60),
        new ParallelOptions { MaxDegreeOfParallelism = 3 }, async (path, _) =>
        {
            var pdf = await File.ReadAllBytesAsync(path);
            try { PdfSigner.CheckCanSign(pdf); }
            catch (SigningException e) { Interlocked.Increment(ref refused); Console.WriteLine($"  refused: {e.Message}"); return; }
            await Check($"real PDF #{Interlocked.Increment(ref ok)}", async () =>
            {
                IReadOnlyList<SignaturePlace> places;
                lock (output) places = SignaturePlaces.Find(pdf);
                Console.WriteLine($"  {Path.GetFileName(path)}: places on pages [{string.Join(", ", places.Select(p => p.Page + 1))}]");
                var (page, at) = places.Count > 0 ? (places[0].Page, places[0].Box) : (0, box);
                var signed = await PdfSigner.SignAsync(pdf, page, at, signing);
                var file = Path.Combine(output, "signed-" + Path.GetFileName(path));
                File.WriteAllBytes(file, signed);
                ExpectPdfsigValid(file);
                lock (output) Expect(Conversion.GetPageCount(pdf) == Conversion.GetPageCount(signed), "page count changed");
                SKRectI? outside;
                lock (output) outside = ChangedOutside(pdf, signed, at, page);
                Expect(outside is null, $"page content changed at {outside}");
            });
        });
    Console.WriteLine($"real PDFs: {ok} tried, {refused} refused");
}

if (group == "window")
{
    await Check("window: open, drag, sign, save", async () =>
    {
        var source = Path.Combine(output, "window source.pdf");
        var target = Path.Combine(output, "window signed.pdf");
        File.WriteAllBytes(source, Samples.Page(0, false, pages: 2));
        // Not disposed: disposing waits forever here. The process exits right after.
        var session = HeadlessUnitTestSession.StartNew(typeof(TestApp));
        await session.Dispatch(async () =>
        {
            var window = new MainWindow(() => [signing]);
            window.Show();
            window.CaptureRenderedFrame()!.Save(Path.Combine(output, "ui-1-empty.png"));
            await window.OpenAsync(source);
            var overlay = window.FindControl<Canvas>("Overlay")!;
            var sign = window.FindControl<Button>("SignButton")!;
            var status = window.FindControl<TextBlock>("Status")!;
            window.CaptureRenderedFrame();
            Expect(!sign.IsEnabled, "Sign was enabled before a box was drawn");

            var origin = overlay.TranslatePoint(default, window)!.Value;
            void Drag(Point from, Point to)
            {
                window.MouseDown(from, MouseButton.Left);
                window.MouseMove(to);
                window.MouseUp(to, MouseButton.Left);
            }
            Drag(origin + new Point(450, 200), origin + new Point(750, 300));
            Expect(sign.IsEnabled, "Sign stayed disabled after drawing a box: " + status.Text);
            Drag(origin + new Point(50, 50), origin + new Point(52, 52)); // an accidental click keeps the box
            Expect(sign.IsEnabled, "a click removed the box");
            window.CaptureRenderedFrame()!.Save(Path.Combine(output, "ui-2-box.png"));

            await window.SignToAsync(source);
            Expect(status.Text!.Contains("different file name"), "overwriting the original was allowed");
            await window.SignToAsync(target);
            Expect(status.Text!.StartsWith("Signed and saved"), "status: " + status.Text);
            window.CaptureRenderedFrame()!.Save(Path.Combine(output, "ui-3-signed.png"));

            await window.OpenAsync(target); // already signed
            Expect(status.Text!.Contains("already signed"), "status: " + status.Text);
            Expect(!sign.IsEnabled, "the previous PDF could still be signed after a refusal");
            window.CaptureRenderedFrame()!.Save(Path.Combine(output, "ui-4-refused.png"));
            var tds = Path.Combine(output, "tds source.pdf");
            File.WriteAllBytes(tds, Samples.TdsCertificate(0));
            await window.OpenAsync(tds); // no dragging: the box must already be in place
            Expect(sign.IsEnabled && status.Text!.StartsWith("Signature place found"), "status: " + status.Text);
            Expect(window.FindControl<TextBlock>("PageText")!.Text == "Page 2 of 2", "wrong page shown");
            window.CaptureRenderedFrame()!.Save(Path.Combine(output, "ui-5-auto.png"));
            await window.SignToAsync(Path.Combine(output, "tds signed.pdf"));
            Expect(status.Text!.StartsWith("Signed and saved"), "status: " + status.Text);
            window.Close();
            return true;
        }, CancellationToken.None);
        ExpectPdfsigValid(target);
    ExpectPdfsigValid(Path.Combine(output, "tds signed.pdf"));
        var area = ChangedArea(File.ReadAllBytes(source), File.ReadAllBytes(target));
        Expect(Near(area.X, 450 / 820.0) && Near(area.Width, 300 / 820.0), $"drawn at {area}");
        Expect(!File.Exists(target + ".part"), "temporary file left behind");
    });
}

Console.WriteLine(failures == 0 ? "ALL PASSED" : $"{failures} FAILED");
Environment.Exit(failures == 0 ? 0 : 1); // also ends a check that is still hanging

async Task Check(string name, Func<Task> test)
{
    try { await Task.Run(test).WaitAsync(TimeSpan.FromSeconds(20)); Console.WriteLine($"ok    {name}"); }
    catch (Exception e) { Interlocked.Increment(ref failures); Console.WriteLine($"FAIL  {name}: {e.Message} {e.InnerException?.Message}"); }
}

static void Expect(bool condition, string message) { if (!condition) throw new Exception(message); }
static bool Near(double a, double b) => Math.Abs(a - b) < 0.006;

static void ExpectRefusal(Action action, string text)
{
    try { action(); }
    catch (SigningException e) { Expect(e.Message.Contains(text), "wrong message: " + e.Message); return; }
    throw new Exception("was accepted");
}

// Poppler's pdfsig is an independent check of the signature.
static void ExpectPdfsigValid(string file)
{
    var info = new ProcessStartInfo("pdfsig") { RedirectStandardOutput = true, RedirectStandardError = true };
    info.ArgumentList.Add("-nocert");
    info.ArgumentList.Add(file);
    using var process = Process.Start(info)!;
    var error = process.StandardError.ReadToEndAsync();
    var text = process.StandardOutput.ReadToEnd();
    process.WaitForExit();
    Expect(text.Contains("Signature is Valid") && text.Contains("Total document signed"), text + error.Result);
}

static SKBitmap Render(byte[] pdf, int page) => Conversion.ToImage(pdf, page: page, options: new PDFtoImage.RenderOptions(Width: 1000, WithAspectRatio: true, WithAnnotations: true, WithFormFill: true));

static IEnumerable<(int X, int Y, int W, int H)> Changes(byte[] before, byte[] after, int page = 0)
{
    using var a = Render(before, page);
    using var b = Render(after, page);
    if (a.Width != b.Width || a.Height != b.Height) throw new Exception("page size changed");
    for (var y = 0; y < a.Height; y++)
        for (var x = 0; x < a.Width; x++)
            if (a.GetPixel(x, y) != b.GetPixel(x, y)) yield return (x, y, a.Width, a.Height);
}

static Rect ChangedArea(byte[] before, byte[] after)
{
    var c = Changes(before, after).ToList();
    if (c.Count == 0) throw new Exception("nothing was drawn");
    double w = c[0].W, h = c[0].H;
    return new Rect(new Point(c.Min(p => p.X) / w, c.Min(p => p.Y) / h), new Point((c.Max(p => p.X) + 1) / w, (c.Max(p => p.Y) + 1) / h));
}

static SKRectI? ChangedOutside(byte[] before, byte[] after, SignatureBox box, int page)
{
    foreach (var (x, y, w, h) in Changes(before, after, page))
        if (x < box.X * w - 3 || x > (box.X + box.Width) * w + 3 || y < box.Y * h - 3 || y > (box.Y + box.Height) * h + 3)
            return new SKRectI(x, y, x, y);
    return null;
}

public class TestApp
{
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>().UseSkia().UseHarfBuzz()
        .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
}

static class Samples
{
    public static byte[] Page(int rotation, bool crop, int pages = 1)
    {
        using var document = new PdfDocument();
        for (var i = 0; i < pages; i++)
        {
            var page = document.AddPage();
            page.Width = XUnit.FromPoint(595);
            page.Height = XUnit.FromPoint(842);
            using (var gfx = XGraphics.FromPdfPage(page))
                for (var y = 40; y < 842; y += 40) gfx.DrawLine(XPens.LightGray, 40, y, 555, y);
            if (crop) page.Elements.SetRectangle("/CropBox", new PdfRectangle(new XPoint(50, 100), new XPoint(500, 700)));
            if (rotation != 0) page.Elements.SetInteger("/Rotate", rotation);
        }
        return Save(document);
    }

    /// <summary>Same layout as a TDS certificate, with made-up details. Rows are 20 points apart.</summary>
    public static byte[] TdsCertificate(int rotation, bool withName = true)
    {
        using var document = new PdfDocument();
        document.AddPage();
        var page = document.AddPage();
        page.Width = XUnit.FromPoint(595);
        page.Height = XUnit.FromPoint(842);
        PdfSigner.CheckCanSign(Page(0, false)); // makes the app's font available here too
        using (var gfx = XGraphics.FromPdfPage(page))
        {
            var font = new XFont("Signature", 7.5);
            for (var y = 400; y <= 460; y += 20) gfx.DrawLine(XPens.Black, 22, y, 573, y);
            foreach (var x in new[] { 22, 282, 573 }) gfx.DrawLine(XPens.Black, x, 400, x, 460);
            gfx.DrawString("Place", font, XBrushes.Black, 25, 412);
            gfx.DrawString("Signature of person responsible for deduction of tax", font, XBrushes.Black, 285, 412);
            gfx.DrawString("Date", font, XBrushes.Black, 25, 432);
            gfx.DrawString("Designation:", font, XBrushes.Black, 25, 452);
            if (withName) gfx.DrawString("Name: TEST SIGNER KUMAR", font, XBrushes.Black, 285, 452);
        }
        if (rotation != 0) page.Elements.SetInteger("/Rotate", rotation);
        return Save(document);
    }

    public static byte[] Encrypted(string user, string owner)
    {
        using var document = new PdfDocument();
        document.AddPage();
        if (user != "") document.SecuritySettings.UserPassword = user;
        document.SecuritySettings.OwnerPassword = owner;
        return Save(document);
    }

    static byte[] Save(PdfDocument document)
    {
        using var stream = new MemoryStream();
        document.Save(stream, false);
        return stream.ToArray();
    }
}

record TestCertificates(X509Certificate2 Signing, X509Certificate2 Encryption, X509Certificate2 LongName)
{
    public static TestCertificates Create()
    {
        DateTimeOffset from = DateTimeOffset.Now.AddDays(-1), to = from.AddYears(1);
        using var rootKey = RSA.Create(2048);
        var rootRequest = Request("CN=Test Root", rootKey);
        rootRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        var root = rootRequest.CreateSelfSigned(from, to.AddDays(2));

        using var caKey = RSA.Create(2048);
        var caRequest = Request("CN=Test Sub CA for Class 3 Individual", caKey);
        caRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        var ca = caRequest.Create(root, from, to.AddDays(1), Serial()).CopyWithPrivateKey(caKey);

        return new(
            Leaf("CN=TEST SIGNER KUMAR", X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.NonRepudiation),
            Leaf("CN=TEST SIGNER KUMAR", X509KeyUsageFlags.KeyEncipherment),
            Leaf("CN=VENKATASUBRAMANIAN LAKSHMINARAYANAN KRISHNAMOORTHY OF TEST", X509KeyUsageFlags.DigitalSignature));

        X509Certificate2 Leaf(string name, X509KeyUsageFlags usage)
        {
            using var key = RSA.Create(2048);
            var request = Request(name, key);
            request.CertificateExtensions.Add(new X509KeyUsageExtension(usage, true));
            return request.Create(ca, from, to, Serial()).CopyWithPrivateKey(key);
        }
        static CertificateRequest Request(string name, RSA key) => new(name, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        static byte[] Serial() => RandomNumberGenerator.GetBytes(8);
    }
}
