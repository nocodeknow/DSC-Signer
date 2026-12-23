using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using PDFtoImage;
using SkiaSharp;

namespace DscSigner;

public partial class MainWindow : Window
{
    const double PageWidth = 820;   // on-screen width of the page at 100%
    const double MinimumBox = 20;   // smaller drags are treated as accidental clicks
    const double HandleSize = 10;
    static readonly double[] ZoomLevels = [0.5, 0.75, 1, 1.25, 1.5, 2];

    readonly Func<IReadOnlyList<X509Certificate2>> _loadCertificates;
    readonly Settings _settings;
    readonly List<Document> _documents = [];
    readonly DispatcherTimer _tokenWatch = new() { Interval = TimeSpan.FromSeconds(3) };
    Document? _current;
    int _page;                      // the page being viewed
    Size _pagePoints;               // its size in points
    double _zoom = 1;
    Func<Point, Rect>? _drag;       // while the mouse is down: the box for a mouse position
    StandardCursorType _cursor = StandardCursorType.Cross;
    int _previewNumber;
    bool _busy, _stop, _fillingCertificates;

    public MainWindow() : this(Certificates.FromWindowsStore, Settings.ForThisUser()) { }

    public MainWindow(Func<IReadOnlyList<X509Certificate2>> loadCertificates, Settings settings)
    {
        (_loadCertificates, _settings) = (loadCertificates, settings);
        InitializeComponent();
        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DropEvent, OnDrop);
        // Tunnel: these keys must work wherever the focus is.
        AddHandler(KeyDownEvent, OnShortcut, RoutingStrategies.Tunnel);
        _tokenWatch.Tick += async (_, _) => await CheckTokenAsync();
        Opened += (_, _) => _tokenWatch.Start();
        Closed += (_, _) => _tokenWatch.Stop();
        ClearView();
        RefreshCertificates();
    }

    async void OnShortcut(object? sender, KeyEventArgs e)
    {
        var control = e.KeyModifiers == KeyModifiers.Control;
        Action? action = e.Key switch
        {
            Key.O when control => () => OnOpenClick(null, e),
            Key.S when control && SignButton.IsEnabled => () => OnSignClick(null, e),
            Key.OemPlus or Key.Add when control => () => OnZoomInClick(null, e),
            Key.OemMinus or Key.Subtract when control => () => OnZoomOutClick(null, e),
            Key.PageUp when PreviousButton.IsEnabled => () => OnPreviousClick(null, e),
            Key.PageDown when NextButton.IsEnabled => () => OnNextClick(null, e),
            Key.Delete when RemoveButton.IsVisible => () => OnRemoveClick(null, e),
            _ => null,
        };
        if (action is null || _busy) return;
        e.Handled = true;
        await Dispatcher.UIThread.InvokeAsync(action);
    }

    // ---- Certificates ----

    X509Certificate2? SelectedCertificate => (CertificateList.SelectedItem as ComboBoxItem)?.Tag as X509Certificate2;

    void RefreshCertificates()
    {
        try { ShowCertificates(_loadCertificates()); }
        catch (CryptographicException e)
        {
            ShowCertificates([]);
            ShowError($"Windows certificates could not be read. {e.Message}");
        }
    }

    /// <summary>Notices by itself when a token is plugged in or removed.</summary>
    public async Task CheckTokenAsync()
    {
        if (_busy || CertificateList.IsDropDownOpen) return;
        try
        {
            var found = await Task.Run(_loadCertificates);
            var shown = CertificateList.Items.OfType<ComboBoxItem>().Select(i => ((X509Certificate2)i.Tag!).Thumbprint);
            if (!_busy && !CertificateList.IsDropDownOpen && !found.Select(c => c.Thumbprint).SequenceEqual(shown)) ShowCertificates(found);
        }
        catch (CryptographicException) { } // the Refresh button reports it
    }

    void ShowCertificates(IReadOnlyList<X509Certificate2> certificates)
    {
        var wanted = SelectedCertificate?.Thumbprint ?? _settings.Certificate;
        _fillingCertificates = true;
        CertificateList.Items.Clear();
        foreach (var certificate in certificates)
        {
            var issuer = certificate.GetNameInfo(X509NameType.SimpleName, forIssuer: true);
            var inDate = Certificates.IsInDate(certificate);
            CertificateList.Items.Add(new ComboBoxItem
            {
                Tag = certificate,
                Content = new StackPanel
                {
                    Orientation = Avalonia.Layout.Orientation.Horizontal,
                    Spacing = 10,
                    Children =
                    {
                        new TextBlock { Text = Certificates.NameOf(certificate), FontWeight = FontWeight.SemiBold },
                        new TextBlock
                        {
                            Text = (inDate ? $"valid to {certificate.NotAfter:dd-MM-yyyy}" : "NOT VALID TODAY") + $", issued by {issuer}",
                            Foreground = inDate ? Brushes.DimGray : Brushes.Firebrick,
                        },
                    },
                },
            });
        }
        // Without a remembered choice, choose for the user only when there is no doubt.
        var items = CertificateList.Items.OfType<ComboBoxItem>().ToList();
        var valid = items.Where(i => Certificates.IsInDate((X509Certificate2)i.Tag!)).ToList();
        CertificateList.SelectedItem = items.FirstOrDefault(i => ((X509Certificate2)i.Tag!).Thumbprint == wanted) ?? (valid.Count == 1 ? valid[0] : null);
        CertificateList.PlaceholderText = items.Count > 0 ? "Choose your certificate" : "No certificate found. Plug in the token.";
        _fillingCertificates = false;
        UpdateButtons();
        UpdatePreview();
    }

    void OnRefreshClick(object? sender, RoutedEventArgs e) => RefreshCertificates();

    void OnCertificateChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_fillingCertificates) return;
        if (SelectedCertificate is { } certificate) _settings.Certificate = certificate.Thumbprint;
        UpdateButtons();
        UpdatePreview();
    }

    // ---- Opening PDFs ----

    async void OnOpenClick(object? sender, RoutedEventArgs e)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Open PDFs",
            AllowMultiple = true,
            FileTypeFilter = [new FilePickerFileType("PDF, ZIP or RAR") { Patterns = ["*.pdf", "*.zip", "*.rar"] }],
        });
        await OpenAsync(files.Select(f => f.TryGetLocalPath()).OfType<string>().ToList());
    }

    async void OnDrop(object? sender, DragEventArgs e)
    {
        if (_busy || e.DataTransfer.TryGetFiles() is not { } items) return;
        await OpenAsync(items.Select(f => f.TryGetLocalPath()).OfType<string>().ToList());
    }

    /// <summary>Replaces the PDFs that are open now. A folder stands for the PDFs directly inside it, a ZIP or RAR file for all PDFs in it.</summary>
    public async Task OpenAsync(IReadOnlyList<string> paths)
    {
        if (paths.Count == 0) return;
        _documents.Clear();
        FileList.Items.Clear();
        FilePanel.IsVisible = false;
        ShowResultButton.IsVisible = false;
        ClearView();

        await RunBusy("Opening…", async () =>
        {
            var files = paths.SelectMany(p => Directory.Exists(p)
                ? Directory.EnumerateFiles(p).Where(f => f.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)).Order()
                : Enumerable.Repeat(p, 1)).Distinct().ToList();
            if (files.Count == 0) throw new SigningException("There are no PDFs in that folder.");

            var opened = new List<Document>();
            foreach (var path in files)
            {
                if (!Archives.IsArchive(path)) { opened.Add(new Document(path)); continue; }
                ShowStatus($"Reading {Path.GetFileName(path)}…");
                try { opened.AddRange((await Task.Run(() => Archives.ReadPdfs(path))).Select(pdf => new Document(path, pdf))); }
                catch (Exception e) { opened.Add(new Document(path) { Refused = true, Problem = Explain(e) }); }
            }
            FilePanel.IsVisible = opened.Count > 1;
            foreach (var document in opened)
            {
                ShowProgress("Opening", _documents.Count, opened.Count);
                try { if (!document.Refused) await Task.Run(() => Inspect(document)); }
                catch (Exception e) { (document.Refused, document.Problem) = (true, Explain(e)); }
                _documents.Add(document);
                FileList.Items.Add(document.CreateRow());
            }
        });
        // Show what needs attention first.
        if (_documents.Count > 0)
            await ShowAsync(_documents.FirstOrDefault(d => d.NeedsBox) ?? _documents.FirstOrDefault(d => !d.Refused) ?? _documents[0]);
    }

    static void Inspect(Document document)
    {
        var pdf = document.Read();
        document.Hash = SHA256.HashData(pdf);
        PdfSigner.CheckCanSign(pdf);
        document.PageCount = Conversion.GetPageCount(pdf);
        var places = SignaturePlaces.Find(pdf);
        document.PlacesFound = places.Count;
        if (places.Count > 0) (document.Page, document.Box) = (places[0].Page, places[0].Box);
    }

    async void OnRemoveClick(object? sender, RoutedEventArgs e) => await RemoveCurrentAsync();

    public async Task RemoveCurrentAsync()
    {
        if (_current is null || _documents.Count < 2) return;
        var index = _documents.IndexOf(_current);
        _documents.RemoveAt(index);
        var next = _documents[Math.Min(index, _documents.Count - 1)];
        _current = null;
        FileList.Items.RemoveAt(index);
        FilePanel.IsVisible = _documents.Count > 1;
        await ShowAsync(next);
    }

    // ---- Showing a page ----

    async void OnFileSelected(object? sender, SelectionChangedEventArgs e)
    {
        if (!_busy && _current is not null && (FileList.SelectedItem as ListBoxItem)?.Tag is Document document && document != _current) await ShowAsync(document);
    }

    async Task ShowAsync(Document document)
    {
        _current = document;
        Title = $"{document.Name} - DSC Signer";
        FileName.Text = document.Name;
        FileList.SelectedIndex = _documents.IndexOf(document);
        FileList.ScrollIntoView(FileList.SelectedIndex);
        if (document.Refused)
        {
            ShowEmpty(Archives.IsArchive(document.Name) ? "This file cannot be opened" : "This PDF cannot be signed", document.Problem!);
            PageBar.IsVisible = true;
            UpdateButtons();
        }
        else await ShowPageAsync(document.Page);
    }

    void ClearView()
    {
        _current = null;
        Title = "DSC Signer";
        PageBar.IsVisible = false;
        ShowEmpty("Drop PDFs, a folder, or a ZIP or RAR file here", "Or press Open PDFs. In TDS certificates the signature is placed for you.");
    }

    void ShowEmpty(string title, string text)
    {
        PageFrame.IsVisible = false;
        EmptyView.IsVisible = true;
        (EmptyTitle.Text, EmptyText.Text) = (title, text);
    }

    async Task ShowPageAsync(int page, bool keepScroll = false) => await RunBusy(null, async () =>
    {
        var document = _current!;
        var width = PageWidth * _zoom;
        var pixels = (int)Math.Min(width * Math.Max(1.5, RenderScaling), 3000);
        var (image, points) = await Task.Run(() =>
        {
            var pdf = ReadUnchanged(document);
            return (Render(pdf, page, pixels), Conversion.GetPageSize(pdf, page));
        });
        (_page, _pagePoints) = (page, new Size(points.Width, points.Height));
        (PageImage.Source as Bitmap)?.Dispose();
        PageImage.Source = image;
        PageFrame.Width = width;
        PageFrame.Height = width * points.Height / points.Width;
        PageFrame.IsVisible = PageBar.IsVisible = true;
        EmptyView.IsVisible = false;
        PageText.Text = $"Page {page + 1} of {document.PageCount}";
        ZoomText.Text = $"{_zoom:P0}";
        UpdateLayout(); // the new page size must be known before scrolling
        if (BoxOnThisPage is { } area) Scroller.Offset = new Vector(Scroller.Offset.X, Math.Max(0, area.Center.Y - Scroller.Viewport.Height / 2));
        else if (!keepScroll) Scroller.Offset = default;
        DrawCurrentBox();
        UpdatePreview();
    });

    async void OnPreviousClick(object? sender, RoutedEventArgs e) => await ShowPageAsync(_page - 1);
    async void OnNextClick(object? sender, RoutedEventArgs e) => await ShowPageAsync(_page + 1);
    async void OnZoomOutClick(object? sender, RoutedEventArgs e) => await ZoomAsync(-1);
    async void OnZoomInClick(object? sender, RoutedEventArgs e) => await ZoomAsync(+1);

    public async Task ZoomAsync(int steps)
    {
        var level = Math.Clamp(Array.IndexOf(ZoomLevels, _zoom) + steps, 0, ZoomLevels.Length - 1);
        if (!PageFrame.IsVisible || ZoomLevels[level] == _zoom) return;
        _zoom = ZoomLevels[level];
        await ShowPageAsync(_page, keepScroll: true);
    }

    /// <summary>Makes sure that what gets signed is what was checked and shown.</summary>
    static byte[] ReadUnchanged(Document document)
    {
        var pdf = document.Read();
        return SHA256.HashData(pdf).AsSpan().SequenceEqual(document.Hash) ? pdf
            : throw new SigningException("This PDF was changed after it was opened. Open it again.");
    }

    static Bitmap Render(byte[] pdf, int page, int width, bool inkOnly = false)
    {
        using var image = Conversion.ToImage(pdf, page: page, options: new PDFtoImage.RenderOptions(Width: width, WithAspectRatio: true,
            WithAnnotations: true, WithFormFill: true, BackgroundColor: SKColors.White));
        if (inkOnly) WhiteToTransparent(image);
        // Copy the pixels directly: going through PNG took seven times as long.
        return new Bitmap(image.ColorType == SKColorType.Rgba8888 ? PixelFormats.Rgba8888 : PixelFormats.Bgra8888,
            image.AlphaType == SKAlphaType.Unpremul ? AlphaFormat.Unpremul : AlphaFormat.Premul,
            image.GetPixels(), new PixelSize(image.Width, image.Height), new Vector(96, 96), image.RowBytes);
    }

    /// <summary>For black text on white. PDFium leaves pale edges when it draws small text on a transparent page.</summary>
    static void WhiteToTransparent(SKBitmap image)
    {
        var bytes = image.GetPixelSpan(); // four bytes per pixel, alpha last
        for (var i = 0; i < bytes.Length; i += 4)
        {
            var ink = (byte)(255 - (bytes[i] + bytes[i + 1] + bytes[i + 2]) / 3);
            (bytes[i], bytes[i + 1], bytes[i + 2], bytes[i + 3]) = (0, 0, 0, ink);
        }
    }

    // ---- The signature box: draw a new one, move it, or drag a corner ----

    void OnBoxStart(object? sender, PointerPressedEventArgs e)
    {
        if (_busy || _current is null || !e.GetCurrentPoint(Overlay).Properties.IsLeftButtonPressed) return;
        var start = e.GetPosition(Overlay);
        if (CornerOpposite(start) is { } anchor) _drag = p => BoxBetween(anchor, p);
        else if (BoxOnThisPage is { } box && box.Contains(start)) _drag = p => Moved(box, p - start);
        else _drag = p => BoxBetween(start, p);
        e.Pointer.Capture(Overlay);
    }

    void OnBoxMove(object? sender, PointerEventArgs e)
    {
        var position = e.GetPosition(Overlay);
        if (_drag is { } drag)
        {
            BoxPreview.IsVisible = false; // it is redrawn for the final size
            DrawBox(drag(position));
            return;
        }
        var cursor = CornerOpposite(position) is { } o ? (o.X < position.X == o.Y < position.Y ? StandardCursorType.BottomRightCorner : StandardCursorType.BottomLeftCorner)
            : BoxOnThisPage is { } box && box.Contains(position) ? StandardCursorType.SizeAll
            : StandardCursorType.Cross;
        if (cursor == _cursor) return;
        _cursor = cursor;
        Overlay.Cursor = new Cursor(cursor);
    }

    void OnBoxEnd(object? sender, PointerReleasedEventArgs e)
    {
        if (_drag is not { } drag) return;
        _drag = null;
        e.Pointer.Capture(null);
        var r = drag(e.GetPosition(Overlay));
        // An accidental click keeps the previous box.
        if (_current is { } document && r.Width >= Math.Min(MinimumBox, BoxOnThisPage?.Width ?? MinimumBox) && r.Height >= Math.Min(MinimumBox, BoxOnThisPage?.Height ?? MinimumBox)
            && (BoxOnThisPage is not { } old || !Same(old, r)))
            document.Place(_page, new SignatureBox(r.X / PageFrame.Width, r.Y / PageFrame.Height, r.Width / PageFrame.Width, r.Height / PageFrame.Height));
        DrawCurrentBox();
        UpdateButtons();
        UpdatePreview();

        static bool Same(Rect a, Rect b) => Math.Abs(a.X - b.X) + Math.Abs(a.Y - b.Y) + Math.Abs(a.Width - b.Width) + Math.Abs(a.Height - b.Height) < 1;
    }

    /// <summary>When a corner of the box is at the position: the corner that stays put while it is dragged.</summary>
    Point? CornerOpposite(Point p)
    {
        if (BoxOnThisPage is not { } b) return null;
        foreach (var (corner, opposite) in new[] { (b.TopLeft, b.BottomRight), (b.TopRight, b.BottomLeft), (b.BottomLeft, b.TopRight), (b.BottomRight, b.TopLeft) })
            if (Math.Abs(p.X - corner.X) <= HandleSize && Math.Abs(p.Y - corner.Y) <= Math.Min(HandleSize, b.Height / 3)) return opposite;
        return null;
    }

    Rect BoxBetween(Point a, Point b)
    {
        Point Clamp(Point p) => new(Math.Clamp(p.X, 0, PageFrame.Width), Math.Clamp(p.Y, 0, PageFrame.Height));
        return new Rect(Clamp(a), Clamp(b)).Normalize();
    }

    Rect Moved(Rect box, Point by) => new(
        Math.Clamp(box.X + by.X, 0, PageFrame.Width - box.Width),
        Math.Clamp(box.Y + by.Y, 0, PageFrame.Height - box.Height), box.Width, box.Height);

    Rect? BoxOnThisPage => _current is { Box: { } b } document && document.Page == _page
        ? new Rect(b.X * PageFrame.Width, b.Y * PageFrame.Height, b.Width * PageFrame.Width, b.Height * PageFrame.Height)
        : null;

    void DrawCurrentBox()
    {
        BoxView.IsVisible = false;
        if (BoxOnThisPage is { } area) DrawBox(area);
    }

    void DrawBox(Rect r)
    {
        Canvas.SetLeft(BoxView, r.X);
        Canvas.SetTop(BoxView, r.Y);
        (BoxView.Width, BoxView.Height) = (r.Width, r.Height);
        BoxView.IsVisible = true;
    }

    /// <summary>Shows the real signature inside the box.</summary>
    async void UpdatePreview()
    {
        var number = ++_previewNumber;
        BoxPreview.IsVisible = false;
        if (_current?.Box is not { } box || BoxOnThisPage is not { } area) return;
        var name = SelectedCertificate is { } certificate ? Certificates.NameOf(certificate) : "Your name";
        var (width, height, pixels) = (box.Width * _pagePoints.Width, box.Height * _pagePoints.Height, (int)Math.Max(1, area.Width * 2));
        try
        {
            var image = await Task.Run(() => Render(PdfSigner.Preview(name, width, height), 0, pixels, inkOnly: true));
            if (number != _previewNumber) { image.Dispose(); return; } // a newer one is on its way
            (BoxPreview.Source as Bitmap)?.Dispose();
            BoxPreview.Source = image;
            BoxPreview.IsVisible = true;
        }
        catch (Exception) { } // the box works without it
    }

    async void OnCopyBoxClick(object? sender, RoutedEventArgs e) => await CopyBoxToOthersAsync();

    IEnumerable<Document> CanTakeBox => _current is { Box: not null } current ? _documents.Where(d => d.NeedsBox && d.DifferentFrom != current && d.PageCount > current.Page) : [];

    /// <summary>Only for PDFs with the same layout: elsewhere the box could land on top of something.</summary>
    public async Task CopyBoxToOthersAsync()
    {
        var (source, others) = (_current!, CanTakeBox.ToList());
        var (page, box) = (source.Page, source.Box!.Value);
        var different = 0;
        await RunBusy("Comparing layouts…", async () =>
        {
            var original = await Task.Run(() => ReadUnchanged(source));
            for (var i = 0; i < others.Count; i++)
            {
                ShowProgress("Comparing", i, others.Count);
                var document = others[i];
                if (await Task.Run(() => SignaturePlaces.SameLayout(original, ReadUnchanged(document), page, box))) document.Place(page, box);
                else (document.DifferentFrom, different) = (source, different + 1);
            }
        });
        var copied = others.Count(d => d.Box is not null);
        if (different > 0) ShowWarning($"Box used for {copied} of {others.Count} PDFs. {different} {(different == 1 ? "looks" : "look")} different, or had no text to compare. Open {(different == 1 ? "it" : "them")} and place the box yourself.");
        else if (copied == others.Count) ShowDone($"Box used for {copied} other {(copied == 1 ? "PDF" : "PDFs")}.");
    }

    // ---- Signing ----

    async void OnSignClick(object? sender, RoutedEventArgs e)
    {
        var source = Path.GetDirectoryName(Path.GetFullPath(_documents[0].Path))!;
        var start = await StorageProvider.TryGetFolderFromPathAsync(source);
        if (_documents.Count > 1)
        {
            var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = "Choose the folder for the signed PDFs",
                SuggestedStartLocation = start,
            });
            if (folders is [var folder] && folder.TryGetLocalPath() is { } path) await SignAllAsync(path);
            return;
        }
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Save signed PDF",
            SuggestedFileName = SignedName(_documents[0]) + ".pdf",
            SuggestedStartLocation = start,
            DefaultExtension = "pdf",
            FileTypeChoices = [FilePickerFileTypes.Pdf],
        });
        if (file?.TryGetLocalPath() is { } target) await SignToAsync(target);
    }

    void OnStopClick(object? sender, RoutedEventArgs e)
    {
        _stop = true;
        StopButton.IsEnabled = false;
    }

    static string SignedName(Document document) => Path.GetFileNameWithoutExtension(document.Name) + " - signed";

    /// <summary>Signs the single open PDF to the chosen file.</summary>
    public async Task SignToAsync(string target)
    {
        if (string.Equals(Path.GetFullPath(target), Path.GetFullPath(_documents[0].Path), StringComparison.OrdinalIgnoreCase))
        {
            ShowError("Choose a different file name, so the original PDF is kept.");
            return;
        }
        await SignAsync(_ => target);
    }

    /// <summary>Signs every PDF that has a box into the folder. Never replaces an existing file.</summary>
    public Task SignAllAsync(string folder) => SignAsync(document =>
    {
        var target = Path.Combine(folder, SignedName(document) + ".pdf");
        for (var i = 2; File.Exists(target); i++) target = Path.Combine(folder, $"{SignedName(document)} ({i}).pdf");
        return target;
    });

    async Task SignAsync(Func<Document, string> targetFor)
    {
        var ready = _documents.Where(d => d.Ready).ToList();
        if (SelectedCertificate is not { } certificate || ready.Count == 0) return;
        var signed = 0;
        string? stoppedBy = null;
        _stop = false;
        StopButton.IsEnabled = true;
        StopButton.IsVisible = ready.Count > 1;

        await RunBusy("Signing…", async () =>
        {
            RSA? key = null;
            try
            {
                foreach (var document in ready)
                {
                    if (_stop) { stoppedBy = "Stopped."; break; }
                    ShowProgress("Signing", ready.IndexOf(document), ready.Count);
                    if (signed == 0) ShowStatus("Signing… Enter the token PIN when asked. Look behind this window if you do not see it.");
                    FileList.ScrollIntoView(_documents.IndexOf(document));
                    document.Problem = null;
                    try
                    {
                        var target = targetFor(document);
                        await Task.Run(async () =>
                        {
                            var pdf = ReadUnchanged(document);
                            key ??= certificate.GetRSAPrivateKey() ?? throw new CryptographicException("The private key was not found.");
                            var result = await PdfSigner.SignAsync(pdf, document.Page, document.Box!.Value, certificate, key);
                            // Write beside the target first, so a failed save never leaves a half-written PDF.
                            var temporary = target + ".part";
                            await File.WriteAllBytesAsync(temporary, result);
                            File.Move(temporary, target, overwrite: true);
                        });
                        document.SavedAs = target;
                        signed++;
                    }
                    catch (CryptographicException e)
                    {
                        // Do not go on to the next file: repeated wrong PINs can lock the token.
                        document.Problem = Explain(e);
                        stoppedBy = document.Problem;
                        break;
                    }
                    catch (Exception e)
                    {
                        document.Problem = Explain(e); // only this file; the others can still be signed
                    }
                    document.UpdateRow();
                }
            }
            finally
            {
                key?.Dispose();
            }
        });
        StopButton.IsVisible = false;
        ShowResultButton.IsVisible = _documents.Any(d => d.SavedAs is not null);
        ShowResultButton.Content = _documents.Count == 1 ? "Open signed PDF" : "Open folder";

        if (_documents.Count == 1)
        {
            if (_documents[0].Problem is { } problem) ShowError(problem);
            else ShowDone($"Signed and saved: {_documents[0].SavedAs}");
            return;
        }
        var left = _documents.Count - _documents.Count(d => d.SavedAs is not null);
        var summary = $"Signed {signed} of {ready.Count} PDFs." + (left > 0 ? $" {left} not signed; see the list." : "");
        if (stoppedBy is null && signed == ready.Count) ShowDone(summary);
        else ShowError($"{stoppedBy} {summary}".Trim());
    }

    async void OnShowResultClick(object? sender, RoutedEventArgs e)
    {
        if (_documents.FirstOrDefault(d => d.SavedAs is not null)?.SavedAs is not { } saved) return;
        var opened = _documents.Count == 1
            ? await Launcher.LaunchFileInfoAsync(new FileInfo(saved))
            : await Launcher.LaunchDirectoryInfoAsync(new DirectoryInfo(Path.GetDirectoryName(Path.GetFullPath(saved))!));
        if (!opened) ShowError($"Windows could not open it. It is saved here: {saved}");
    }

    // ---- Status ----

    async Task RunBusy(string? message, Func<Task> work)
    {
        _busy = true;
        UpdateButtons();
        if (message is not null) ShowStatus(message);
        string? error = null;
        try { await work(); }
        catch (Exception e) { error = Explain(e); }
        _busy = false;
        Progress.IsVisible = false;
        UpdateButtons();
        if (error is not null) ShowError(error);
    }

    static string Explain(Exception e) => e switch
    {
        SigningException => e.Message,
        // Keep the code: it is what identifies a driver problem.
        CryptographicException => $"The token did not sign. Check that it is plugged in and the PIN is right. Details: {e.Message} (0x{e.HResult:X8})",
        IOException or UnauthorizedAccessException => $"The file could not be read or saved. {e.Message}",
        _ => $"Something went wrong. {e.Message}",
    };

    void UpdateButtons()
    {
        var certificate = SelectedCertificate;
        var inDate = certificate is not null && Certificates.IsInDate(certificate);
        var ready = _documents.Count(d => d.Ready);
        var many = _documents.Count > 1;
        var viewing = !_busy && _current is { Refused: false };
        OpenButton.IsEnabled = RefreshButton.IsEnabled = CertificateList.IsEnabled = FileList.IsHitTestVisible = !_busy;
        PreviousButton.IsEnabled = viewing && _page > 0;
        NextButton.IsEnabled = viewing && _page < _current!.PageCount - 1;
        ZoomOutButton.IsEnabled = viewing && _zoom > ZoomLevels[0];
        ZoomInButton.IsEnabled = viewing && _zoom < ZoomLevels[^1];
        PageControls.IsVisible = _current is { PageCount: > 1 };
        ZoomControls.IsVisible = _current is { Refused: false };
        RemoveButton.IsVisible = many;
        RemoveButton.IsEnabled = CopyBoxButton.IsEnabled = !_busy;
        var others = CanTakeBox.Count();
        CopyBoxButton.IsVisible = others > 0;
        CopyBoxButton.Content = others == 1 ? "Use this box for the other PDF" : $"Use this box for {others} other PDFs";
        SignButton.IsEnabled = !_busy && ready > 0 && inDate;
        SignButton.Content = !many ? "Sign and save…" : ready == 1 ? "Sign 1 PDF…" : ready > 0 ? $"Sign {ready} PDFs…" : "Sign PDFs…";
        foreach (var document in _documents) document.UpdateRow();
        FileSummary.Text = Summary();
        if (_busy) return;

        if (_current is null) ShowStatus(certificate is null ? "Plug in your token and open the PDFs you want to sign." : "Open the PDFs you want to sign.");
        else if (_current.Problem is { } problem) ShowError(problem);
        else if (_current.SavedAs is { } saved) ShowDone($"Signed and saved: {saved}");
        else if (_current.Box is null) ShowStatus("Drag on the page where the signature should go.");
        else if (certificate is null)
            ShowError(CertificateList.Items.Count > 0
                ? "Choose your certificate from the list at the top to turn on signing."
                : "No certificate found. Plug in the token; it appears here by itself after a few seconds.");
        else if (!inDate) ShowError("This certificate is expired or not valid yet, so it cannot be used.");
        else if (_current.PlacesFound > 1) ShowWarning($"Found {_current.PlacesFound} signature places in this PDF. Only the one on page {_current.Page + 1} will be signed.");
        else if (_current.Page != _page) ShowStatus($"The signature is on page {_current.Page + 1}. Drag here to put it on this page instead.");
        else ShowDone((_current.PlacesFound == 1 ? "Signature place found. " : "") + "Ready to sign. Drag the box to move it, or a corner to resize it.");
    }

    string Summary()
    {
        int signed = _documents.Count(d => d.SavedAs is not null), needBox = _documents.Count(d => d.NeedsBox), refused = _documents.Count(d => d.Refused);
        var parts = new List<string> { $"{_documents.Count} PDFs" };
        if (signed > 0) parts.Add($"{signed} signed");
        if (needBox > 0) parts.Add($"{needBox} need a box");
        if (refused > 0) parts.Add($"{refused} cannot be signed");
        return string.Join(", ", parts);
    }

    void ShowProgress(string action, int done, int total)
    {
        ShowStatus($"{action} {done + 1} of {total}…");
        (Progress.Maximum, Progress.Value, Progress.IsVisible) = (total, done, total > 1);
    }

    void ShowStatus(string text) => Show(text, Brushes.SteelBlue, Brushes.Black);
    void ShowDone(string text) => Show(text, Brushes.SeaGreen, Brushes.Black);
    void ShowWarning(string text) => Show(text, Brushes.Orange, Brushes.Black);
    void ShowError(string text) => Show(text, Brushes.Firebrick, Brushes.Firebrick);
    void Show(string text, IBrush dot, IBrush color) => (Status.Text, StatusDot.Fill, Status.Foreground) = (text, dot, color);
}
