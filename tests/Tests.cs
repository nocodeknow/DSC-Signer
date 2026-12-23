// Exits with 1 if any check fails. Usage: dotnet run --project tests -- <signing|window|real|bulk> <output folder> [folder of PDFs, for "real" and "bulk"]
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
var key = signing.GetRSAPrivateKey()!;
var box = new SignatureBox(0.55, 0.1, 0.35, 0.1);

if (group == "signing")
{
    foreach (var rotation in new[] { 0, 90, 180, 270 })
        foreach (var crop in new[] { false, true })
            await Check($"rotation {rotation}{(crop ? ", cropped" : "")}: box lands where drawn, signature valid", async () =>
            {
                var pdf = Samples.Page(rotation, crop);
                var signed = await PdfSigner.SignAsync(pdf, 0, box, signing, key);
                var file = Path.Combine(output, $"r{rotation}{(crop ? "c" : "")}.pdf");
                File.WriteAllBytes(file, signed);
                ExpectPdfsigValid(file);
                var area = ChangedArea(pdf, signed);
                Expect(Inside(area, box) && area.X - box.X < 0.01 && area.Width > box.Width * 0.7, $"drawn at {area}");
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
        var signed = await PdfSigner.SignAsync(Samples.Page(0, false), 0, box, signing, key);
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
        var signed = await PdfSigner.SignAsync(Samples.Page(0, false), 0, box, signing, key);
        ExpectRefusal(() => PdfSigner.CheckCanSign(signed), "already signed");
    });
    await Check("PDF with open password is refused", () => { ExpectRefusal(() => PdfSigner.CheckCanSign(Samples.Encrypted("user", "owner")), "password"); return Task.CompletedTask; });
    await Check("PDF with only an owner password is refused", () => { ExpectRefusal(() => PdfSigner.CheckCanSign(Samples.Encrypted("", "owner")), "password"); return Task.CompletedTask; });
    await Check("file that is not a PDF is refused", () => { ExpectRefusal(() => PdfSigner.CheckCanSign("hello"u8.ToArray()), "could not be opened"); return Task.CompletedTask; });
    await Check("very small box and very long name still sign", async () =>
    {
        var signed = await PdfSigner.SignAsync(Samples.Page(0, false), 0, new SignatureBox(0.1, 0.1, 0.04, 0.02), chain.LongName, chain.LongName.GetRSAPrivateKey()!);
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
                var signed = await PdfSigner.SignAsync(pdf, page, at, signing, key);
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

// Signs a whole folder through the window. Usage: bulk <output folder> <folder of PDFs>
if (group == "bulk")
    await Check("bulk: every PDF in the folder is placed and signed", async () =>
    {
        var paths = Directory.GetFiles(args[2], "*.pdf").Order().ToList();
        var folder = Directory.CreateDirectory(Path.Combine(output, "signed " + Guid.NewGuid().ToString("N"))).FullName;
        var session = HeadlessUnitTestSession.StartNew(typeof(TestApp)); // not disposed, see below
        await session.Dispatch(async () =>
        {
            var window = new MainWindow(() => [signing], new Settings(Path.Combine(output, Guid.NewGuid().ToString("N"), "c.txt")));
            window.Show();
            await window.OpenAsync(paths);
            for (var i = 0; i < 40 && !window.FindControl<Image>("BoxPreview")!.IsVisible; i++) await Task.Delay(50);
            window.CaptureRenderedFrame()!.Save(Path.Combine(output, "bulk-open.png"));
            await window.SignAllAsync(folder);
            Expect(window.FindControl<TextBlock>("Status")!.Text == $"Signed {paths.Count} of {paths.Count} PDFs.", window.FindControl<TextBlock>("Status")!.Text!);
            return true;
        }, CancellationToken.None);
        foreach (var file in Directory.GetFiles(folder)) ExpectPdfsigValid(file);
        Expect(Directory.GetFiles(folder).Length == paths.Count, "wrong number of files");
    });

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
            var window = new MainWindow(() => [signing], new Settings(Path.Combine(output, Guid.NewGuid().ToString("N"), "c.txt")));
            window.Show();
            window.CaptureRenderedFrame()!.Save(Path.Combine(output, "ui-1-empty.png"));
            await window.OpenAsync([source]);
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

            await window.OpenAsync([target]); // already signed
            Expect(status.Text!.Contains("already signed"), "status: " + status.Text);
            Expect(!sign.IsEnabled, "the previous PDF could still be signed after a refusal");
            window.CaptureRenderedFrame()!.Save(Path.Combine(output, "ui-4-refused.png"));
            var tds = Path.Combine(output, "tds source.pdf");
            File.WriteAllBytes(tds, Samples.TdsCertificate(0));
            await window.OpenAsync([tds]); // no dragging: the box must already be in place
            Expect(sign.IsEnabled && status.Text!.StartsWith("Signature place found"), "status: " + status.Text);
            Expect(window.FindControl<TextBlock>("PageText")!.Text == "Page 2 of 2", "wrong page shown");
            window.CaptureRenderedFrame()!.Save(Path.Combine(output, "ui-5-auto.png"));
            await window.SignToAsync(Path.Combine(output, "tds signed.pdf"));
            Expect(status.Text!.StartsWith("Signed and saved"), "status: " + status.Text);

            // Bulk: two certificates, one PDF that needs a box, one that is already signed.
            var tds2 = Path.Combine(output, "tds second.pdf");
            File.Copy(tds, tds2, true);
            var bulk = Path.Combine(output, "bulk " + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(bulk);
            File.WriteAllText(Path.Combine(bulk, "tds source - signed.pdf"), "existing file");
            await window.OpenAsync([tds, tds2, source, target]);
            Expect(sign.Content as string == "Sign 2 PDFs…", "button: " + sign.Content);
            Expect(status.Text!.StartsWith("Drag on the page"), "the PDF that needs a box was not shown first: " + status.Text);
            window.CaptureRenderedFrame()!.Save(Path.Combine(output, "ui-6-bulk.png"));
            origin = overlay.TranslatePoint(default, window)!.Value;
            Drag(origin + new Point(100, 100), origin + new Point(400, 200));
            Expect(sign.Content as string == "Sign 3 PDFs…", "button: " + sign.Content);
            await window.SignAllAsync(bulk);
            Expect(status.Text!.StartsWith("Signed 3 of 3"), "status: " + status.Text);
            window.CaptureRenderedFrame()!.Save(Path.Combine(output, "ui-7-bulk-signed.png"));
            Expect(File.ReadAllText(Path.Combine(bulk, "tds source - signed.pdf")) == "existing file", "an existing file was replaced");
            foreach (var name in new[] { "tds source - signed (2)", "tds second - signed", "window source - signed" })
                ExpectPdfsigValid(Path.Combine(bulk, name + ".pdf"));

            await window.OpenAsync([tds, tds2]);
            File.AppendAllText(tds2, "changed");
            await window.SignAllAsync(bulk);
            Expect(status.Text!.StartsWith("Signed 1 of 2"), "a changed file was signed: " + status.Text);
            window.Close();

            // A token that fails must stop the batch, so a wrong PIN is not tried again and again.
            var broken = new MainWindow(() => [X509CertificateLoader.LoadCertificate(signing.RawData)], new Settings(Path.Combine(output, Guid.NewGuid().ToString("N"), "c.txt")));
            broken.Show();
            File.Copy(tds, tds2, true);
            var before = Directory.GetFiles(bulk).Length;
            await broken.OpenAsync([tds, tds2]);
            await broken.SignAllAsync(bulk);
            var text = broken.FindControl<TextBlock>("Status")!.Text!;
            Expect(text.StartsWith("The token did not sign") && text.Contains("Signed 0 of 2") && Directory.GetFiles(bulk).Length == before, "status: " + text);
            var notes = broken.FindControl<ListBox>("FileList")!.Items.OfType<ListBoxItem>().Select(i => ((TextBlock)((StackPanel)i.Content!).Children[1]).Text!).ToList();
            Expect(notes[0].StartsWith("The token") && notes[1].StartsWith("Ready"), "second file was tried: " + notes[1]);
            broken.Close();

            // Move the box, then drag a corner.
            var edit = new MainWindow(() => [signing], new Settings(Path.Combine(output, "none", "c.txt")));
            edit.Show();
            await edit.OpenAsync([source]);
            var canvas = edit.FindControl<Canvas>("Overlay")!;
            var view = edit.FindControl<Panel>("BoxView")!;
            void Pull(double x1, double y1, double x2, double y2)
            {
                Point At(double x, double y) => canvas.TranslatePoint(new Point(x, y), edit)!.Value;
                edit.MouseDown(At(x1, y1), MouseButton.Left);
                edit.MouseMove(At(x2, y2));
                edit.MouseUp(At(x2, y2), MouseButton.Left);
            }
            void ExpectBox(double x, double y, double w, double h)
            {
                var is_ = (Canvas.GetLeft(view), Canvas.GetTop(view), view.Width, view.Height);
                Expect(Math.Abs(is_.Item1 - x) < 1 && Math.Abs(is_.Item2 - y) < 1 && Math.Abs(is_.Width - w) < 1 && Math.Abs(is_.Height - h) < 1, $"box is {is_}, expected {(x, y, w, h)}");
            }
            Pull(100, 100, 300, 160); ExpectBox(100, 100, 200, 60);
            Pull(200, 130, 250, 180); ExpectBox(150, 150, 200, 60);
            Pull(350, 210, 450, 260); ExpectBox(150, 150, 300, 110);
            Pull(150, 150, 120, 130); ExpectBox(120, 130, 330, 130);
            Pull(200, 200, -900, 200); ExpectBox(0, 130, 330, 130); // stays on the page
            for (var i = 0; i < 40 && !edit.FindControl<Image>("BoxPreview")!.IsVisible; i++) await Task.Delay(50);
            Expect(edit.FindControl<Image>("BoxPreview")!.IsVisible, "no signature preview");
            await edit.ZoomAsync(1); ExpectBox(0, 162.5, 412.5, 162.5);
            await edit.ZoomAsync(-1);
            edit.CaptureRenderedFrame()!.Save(Path.Combine(output, "ui-8-edited.png"));

            // A folder, using one box for all, and removing a file from the list.
            var many = Directory.CreateDirectory(Path.Combine(output, "folder " + Guid.NewGuid().ToString("N"))).FullName;
            foreach (var name in new[] { "a.pdf", "b.PDF", "c.pdf" }) File.WriteAllBytes(Path.Combine(many, name), Samples.Page(0, false));
            File.WriteAllText(Path.Combine(many, "notes.txt"), "not a PDF");
            await edit.OpenAsync([many]);
            Expect(edit.FindControl<ListBox>("FileList")!.ItemCount == 3, "wrong number of files from the folder");
            Pull(100, 100, 300, 160);
            Expect(edit.FindControl<Button>("CopyBoxButton")!.Content as string == "Use this box for 2 other PDFs", "copy button missing");
            edit.CopyBoxToOthers();
            Expect(edit.FindControl<Button>("SignButton")!.Content as string == "Sign 3 PDFs…", "box was not copied");
            await edit.RemoveCurrentAsync();
            Expect(edit.FindControl<Button>("SignButton")!.Content as string == "Sign 2 PDFs…" && File.Exists(Path.Combine(many, "a.pdf")), "remove went wrong");
            edit.Close();

            // A token plugged in later shows up by itself, and the last used certificate is remembered.
            var settings = new Settings(Path.Combine(output, Guid.NewGuid().ToString("N"), "c.txt"));
            IReadOnlyList<X509Certificate2> plugged = [];
            var token = new MainWindow(() => plugged, settings);
            token.Show();
            var list = token.FindControl<ComboBox>("CertificateList")!;
            Expect(list.ItemCount == 0, "certificates without a token");
            plugged = [signing, chain.LongName];
            await token.CheckTokenAsync();
            Expect(list.ItemCount == 2 && list.SelectedItem is null, "token not noticed, or a certificate was guessed");
            list.SelectedIndex = 1;
            token.Close();
            var again = new MainWindow(() => plugged, settings);
            again.Show();
            Expect(again.FindControl<ComboBox>("CertificateList")!.SelectedIndex == 1, "last certificate not remembered");
            again.Close();

            // Two certificates: the app must ask, not guess.
            var choose = new MainWindow(() => [signing, chain.LongName], new Settings(Path.Combine(output, Guid.NewGuid().ToString("N"), "c.txt")));
            choose.Show();
            await choose.OpenAsync([tds]);
            Expect(choose.FindControl<TextBlock>("Status")!.Text!.StartsWith("Choose your certificate"), "no hint to choose a certificate");
            choose.Close();
            return true;
        }, CancellationToken.None);
        ExpectPdfsigValid(target);
    ExpectPdfsigValid(Path.Combine(output, "tds signed.pdf"));
        var area = ChangedArea(File.ReadAllBytes(source), File.ReadAllBytes(target));
        Expect(area.X > 449 / 820.0 && area.X < 458 / 820.0 && area.Right < 751 / 820.0, $"drawn at {area}");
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
static bool Inside(Rect a, SignatureBox b) => a.X > b.X - 0.003 && a.Y > b.Y - 0.003 && a.Right < b.X + b.Width + 0.003 && a.Bottom < b.Y + b.Height + 0.003;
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
