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
    const string form = "FORM NO. 131";
    foreach (var (what, pdf) in new (string, byte[])[]
    {
        ("as usual", Samples.TdsCertificate(heading: form)),
        ("much further up the page", Samples.TdsCertificate(heading: form, down: -350)),
        ("rows 30% taller", Samples.TdsCertificate(heading: form, row: 26)),
        ("rows 20% shorter", Samples.TdsCertificate(heading: form, row: 16)),
        ("larger text", Samples.TdsCertificate(heading: form, size: 8.5)),
        ("left column moved by 1 cm", Samples.TdsCertificate(heading: form, leftColumn: 53)),
        ("printed on a page 20% larger", Samples.TdsCertificate(heading: form, zoom: 1.2)),
    })
        await Check($"Form 131, small change still signs: {what}", async () =>
        {
            var place = SignaturePlaces.Find(pdf).Single();
            ExpectOnlyInside(pdf, await PdfSigner.SignAsync(pdf, place.Page, place.Box, signing, key), place);
        });
    foreach (var (what, reason, pdf) in new (string, string, byte[])[]
    {
        ("no Name row", "\"Name:\"", Samples.TdsCertificate(heading: form, withName: false)),
        ("Place is missing", "\"Place\"", Samples.TdsCertificate(heading: form, left: "City")),
        ("cell already filled", "already text", Samples.TdsCertificate(heading: form, inCell: "Signed manually")),
        ("cell four times as tall", "space for the signature", Samples.TdsCertificate(heading: form, row: 80)),
        ("cell squeezed", "space for the signature", Samples.TdsCertificate(heading: form, row: 9)),
        ("columns moved", "columns", Samples.TdsCertificate(heading: form, leftColumn: 200)),
        ("shown sideways", "size or direction", Samples.TdsCertificate(heading: form, rotation: 90)),
    })
        await Check($"Form 131, big change is refused: {what}", () => { ExpectRefusal(() => SignaturePlaces.Find(pdf), reason); return Task.CompletedTask; });
    await Check("Form 131 without its signature row is refused; a letter that mentions it is not", () =>
    {
        ExpectRefusal(() => SignaturePlaces.Find(Samples.Letter("", words: [form, "Other text"])), "not found");
        Expect(SignaturePlaces.Find(Samples.Letter("", words: ["Please find our Form No. 131 attached"])).Count == 0, "a place was guessed");
        return Task.CompletedTask;
    });
    await Check("a box is copied only to the same layout", () =>
    {
        var at = new SignatureBox(0.4, 0.2, 0.2, 0.05);
        var letter = Samples.Letter("Asha Traders");
        bool Same(byte[] other) => SignaturePlaces.SameLayout(letter, other, 0, at);
        Expect(Same(Samples.Letter("A Much Longer Company Name Limited")), "different details were treated as a different layout");
        Expect(Same(Samples.Letter("Asha Traders", down: 6)), "a 2 mm shift was treated as a different layout");
        Expect(!Same(Samples.Letter("Asha Traders", down: 90)), "a 3 cm shift was accepted");
        Expect(!Same(Samples.Letter("Asha Traders", words: ["Invoice total", "Bank details follow", "Thank you", "Terms apply here"])), "another document was accepted");
        Expect(!Same(Samples.Page(0, false)), "a page without text was accepted");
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
        // Give a folder, or a ZIP or RAR file with TDS certificates.
        var paths = Directory.Exists(args[2]) ? Directory.GetFiles(args[2], "*.pdf").Order().ToList() : [args[2]];
        var folder = Directory.CreateDirectory(Path.Combine(output, "signed " + Guid.NewGuid().ToString("N"))).FullName;
        var session = HeadlessUnitTestSession.StartNew(typeof(TestApp)); // not disposed, see below
        await session.Dispatch(async () =>
        {
            var window = new MainWindow(() => [signing], new Settings(Path.Combine(output, Guid.NewGuid().ToString("N"), "c.txt")));
            window.Show();
            await window.OpenAsync(paths);
            for (var i = 0; i < 40 && !window.FindControl<Image>("BoxPreview")!.IsVisible; i++) await Task.Delay(50);
            window.CaptureRenderedFrame()!.Save(Path.Combine(output, "bulk-open.png"));
            var count = window.FindControl<ListBox>("FileList")!.ItemCount;
            Expect(count > 1, "nothing was opened: " + window.FindControl<TextBlock>("Status")!.Text);
            await window.SignAllAsync(folder);
            Expect(window.FindControl<TextBlock>("Status")!.Text == $"Signed {count} of {count} PDFs.", window.FindControl<TextBlock>("Status")!.Text!);
            return true;
        }, CancellationToken.None);
        foreach (var file in Directory.GetFiles(folder)) ExpectPdfsigValid(file);
        Console.WriteLine($"  signed {Directory.GetFiles(folder).Length} files");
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
            foreach (var name in new[] { "a.pdf", "b.PDF", "c.pdf" }) File.WriteAllBytes(Path.Combine(many, name), Samples.Letter(name));
            File.WriteAllBytes(Path.Combine(many, "d.pdf"), Samples.Letter("d", down: 90)); // different: must not get the copied box
            File.WriteAllText(Path.Combine(many, "notes.txt"), "not a PDF");
            await edit.OpenAsync([many]);
            Expect(edit.FindControl<ListBox>("FileList")!.ItemCount == 4, "wrong number of files from the folder");
            Pull(100, 100, 300, 160);
            Expect(edit.FindControl<Button>("CopyBoxButton")!.Content as string == "Use this box for 3 other PDFs", "copy button missing");
            await edit.CopyBoxToOthersAsync();
            Expect(edit.FindControl<TextBlock>("Status")!.Text!.StartsWith("Box used for 2 of 3 PDFs. 1 looks"), "status: " + edit.FindControl<TextBlock>("Status")!.Text);
            edit.CaptureRenderedFrame()!.Save(Path.Combine(output, "ui-9-different.png"));
            Expect(edit.FindControl<Button>("SignButton")!.Content as string == "Sign 3 PDFs…", "box was not copied");
            await edit.RemoveCurrentAsync();
            Expect(edit.FindControl<Button>("SignButton")!.Content as string == "Sign 2 PDFs…" && File.Exists(Path.Combine(many, "a.pdf")), "remove went wrong");

            // A ZIP file: PDFs from every folder in it, other files ignored, results are plain PDFs.
            var zip = Path.Combine(output, "certificates.zip");
            void Zip(params (string Name, byte[] Content)[] items)
            {
                using var archive = new System.IO.Compression.ZipArchive(File.Create(zip), System.IO.Compression.ZipArchiveMode.Create);
                foreach (var (name, content) in items) { using var entry = archive.CreateEntry(name).Open(); entry.Write(content); }
            }
            var certificate = Samples.TdsCertificate(heading: "FORM NO. 131");
            Zip(("one/a.pdf", certificate), ("two/a.PDF", certificate), ("..\\..\\outside.pdf", certificate), ("readme.txt", [1, 2]), ("__MACOSX/._a.pdf", [1, 2]));
            var results = Directory.CreateDirectory(Path.Combine(output, "from zip " + Guid.NewGuid().ToString("N"))).FullName;
            await edit.OpenAsync([zip]);
            Expect(edit.FindControl<Button>("SignButton")!.Content as string == "Sign 3 PDFs…", "ZIP: " + edit.FindControl<TextBlock>("Status")!.Text);
            await edit.SignAllAsync(results);
            Expect(Directory.GetFiles(results).Select(f => Path.GetFileName(f)!).Order(StringComparer.Ordinal).SequenceEqual(["a - signed (2).pdf", "a - signed.pdf", "outside - signed.pdf"]), "ZIP results: " + string.Join(", ", Directory.GetFiles(results)));
            foreach (var file in Directory.GetFiles(results)) ExpectPdfsigValid(file);
            // One PDF inside: saved like a single PDF, and never over the ZIP itself.
            Zip(("only.pdf", certificate));
            await edit.OpenAsync([zip]);
            await edit.SignToAsync(zip);
            Expect(edit.FindControl<TextBlock>("Status")!.Text!.Contains("different file name"), "the ZIP could be overwritten");
            // Archives that cannot be used say why, and do not stop the other files.
            Zip(("readme.txt", [1]));
            var damaged = Path.Combine(output, "damaged.rar");
            File.WriteAllBytes(damaged, "Rar!\x1a\x07\x01\0 nonsense"u8.ToArray());
            await edit.OpenAsync([zip, damaged, source]);
            var rows = edit.FindControl<ListBox>("FileList")!.Items.OfType<ListBoxItem>().Select(i => ((TextBlock)((StackPanel)i.Content!).Children[1]).Text!).ToList();
            Expect(rows.Count == 3 && rows[0].Contains("no PDFs") && (rows[1].Contains("could not be read") || rows[1].Contains("no PDFs")) && rows[2].Contains("Needs"), "rows: " + string.Join(" | ", rows));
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

static void ExpectOnlyInside(byte[] before, byte[] after, SignaturePlace place)
{
    var outside = ChangedOutside(before, after, place.Box, place.Page);
    Expect(outside is null, $"page changed outside the box at {outside}");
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
    public static byte[] TdsCertificate(int rotation = 0, bool withName = true, string heading = "", double row = 20, double down = 0,
        double leftColumn = 25, double size = 7.5, double zoom = 1, string left = "Place", string inCell = "")
    {
        using var document = new PdfDocument();
        PdfSigner.CheckCanSign(Page(0, false)); // makes the app's font available here too
        var font = new XFont("Signature", size);
        var first = document.AddPage();
        (first.Width, first.Height) = (XUnit.FromPoint(595 * zoom), XUnit.FromPoint(842 * zoom));
        using (var gfx = XGraphics.FromPdfPage(first)) gfx.DrawString(heading, font, XBrushes.Black, 250, 60);
        var page = document.AddPage();
        (page.Width, page.Height) = (first.Width, first.Height);
        using (var gfx = XGraphics.FromPdfPage(page))
        {
            gfx.ScaleTransform(zoom);
            double top = 400 + down;
            for (var i = 0; i <= 3; i++) gfx.DrawLine(XPens.Black, 22, top + i * row, 573, top + i * row);
            foreach (var x in new[] { 22, 282, 573 }) gfx.DrawLine(XPens.Black, x, top, x, top + 3 * row);
            void Write(string text, double x, int line) => gfx.DrawString(text, font, XBrushes.Black, x, top + line * row + 12);
            Write(left, leftColumn, 0);
            Write("Signature of person responsible for deduction of tax", 285, 0);
            Write("Date", leftColumn, 1);
            Write(inCell, 300, 1);
            Write("Designation:", leftColumn, 2);
            if (withName) Write("Name: TEST SIGNER KUMAR", 285, 2);
        }
        if (rotation != 0) page.Elements.SetInteger("/Rotate", rotation);
        return Save(document);
    }

    /// <summary>A letter whose fixed words can move and whose details change.</summary>
    public static byte[] Letter(string name, double down = 0, string[]? words = null)
    {
        using var document = new PdfDocument();
        PdfSigner.CheckCanSign(Page(0, false));
        var page = document.AddPage();
        (page.Width, page.Height) = (XUnit.FromPoint(595), XUnit.FromPoint(842));
        using (var gfx = XGraphics.FromPdfPage(page))
        {
            var font = new XFont("Signature", 10);
            words ??= ["We confirm the balance stated below", "For the company", "Authorised signatory", "Stamp and seal"];
            for (var i = 0; i < words.Length; i++) gfx.DrawString(words[i], font, XBrushes.Black, 80, 100 + down + 40 * i);
            gfx.DrawString(name, font, XBrushes.Black, 300, 100 + down);
        }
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
