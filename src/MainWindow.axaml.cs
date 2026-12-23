using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using PDFtoImage;

namespace DscSigner;

public partial class MainWindow : Window
{
    const double PageWidth = 820;   // on-screen width of the page
    const double MinimumBox = 20;   // smaller drags are treated as accidental clicks

    /// <summary>One opened PDF. The signature goes at Page and Box, whichever page is being viewed.</summary>
    sealed class Document(string path)
    {
        public string Path => path;
        public string Name => System.IO.Path.GetFileName(path);
        public byte[] Hash = [];    // to notice if the file changes between checking and signing
        public int PageCount, Page, PlacesFound;
        public SignatureBox? Box;
        public string? Problem, SavedAs;
        public bool Refused;        // cannot be signed at all
        public bool Ready => !Refused && SavedAs is null && Box is not null;
        public readonly TextBlock Note = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap };
    }

    readonly Func<IReadOnlyList<X509Certificate2>> _loadCertificates;
    readonly List<Document> _documents = [];
    Document? _current;
    int _page; // the page being viewed
    Point? _dragStart;
    bool _busy, _stop;

    public MainWindow() : this(Certificates.FromWindowsStore) { }

    public MainWindow(Func<IReadOnlyList<X509Certificate2>> loadCertificates)
    {
        _loadCertificates = loadCertificates;
        InitializeComponent();
        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DropEvent, OnDrop);
        RefreshCertificates();
        UpdateButtons();
    }

    X509Certificate2? SelectedCertificate => (CertificateList.SelectedItem as ComboBoxItem)?.Tag as X509Certificate2;

    // ---- Certificates ----

    void RefreshCertificates()
    {
        var previous = SelectedCertificate?.Thumbprint;
        CertificateList.Items.Clear();
        try
        {
            foreach (var certificate in _loadCertificates())
            {
                var issuer = certificate.GetNameInfo(X509NameType.SimpleName, forIssuer: true);
                var validity = Certificates.IsInDate(certificate) ? $"valid to {certificate.NotAfter:dd-MM-yyyy}" : "NOT VALID TODAY";
                CertificateList.Items.Add(new ComboBoxItem
                {
                    Content = $"{Certificates.NameOf(certificate)}  |  {issuer}  |  {validity}",
                    Tag = certificate,
                });
            }
        }
        catch (CryptographicException e)
        {
            ShowError($"Windows certificates could not be read. {e.Message}");
        }
        // Choose for the user only when there is no doubt about which certificate to use.
        CertificateList.SelectedItem = CertificateList.Items.OfType<ComboBoxItem>()
            .FirstOrDefault(i => ((X509Certificate2)i.Tag!).Thumbprint == previous)
            ?? (CertificateList.Items.Count == 1 ? CertificateList.Items[0] : null);
        CertificateList.PlaceholderText = CertificateList.Items.Count > 0
            ? "Choose your certificate"
            : "No certificate found. Plug in the token, then press Refresh.";
    }

    void OnRefreshClick(object? sender, RoutedEventArgs e)
    {
        RefreshCertificates();
        UpdateButtons();
    }

    void OnCertificateChanged(object? sender, SelectionChangedEventArgs e) => UpdateButtons();

    // ---- Opening and showing PDFs ----

    async void OnOpenClick(object? sender, RoutedEventArgs e)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Open PDFs",
            AllowMultiple = true,
            FileTypeFilter = [FilePickerFileTypes.Pdf],
        });
        await OpenAsync(LocalPaths(files));
    }

    async void OnDrop(object? sender, DragEventArgs e)
    {
        if (!_busy && e.DataTransfer.TryGetFiles() is { } files) await OpenAsync(LocalPaths(files));
    }

    static List<string> LocalPaths(IEnumerable<IStorageItem> items) =>
        items.OfType<IStorageFile>().Select(f => f.TryGetLocalPath()).OfType<string>().ToList();

    /// <summary>Replaces the PDFs that are open now.</summary>
    public async Task OpenAsync(IReadOnlyList<string> paths)
    {
        if (paths.Count == 0) return;
        _documents.Clear();
        FileList.Items.Clear();
        FilePanel.IsVisible = paths.Count > 1;
        ClearView();

        await RunBusy("Opening…", async () =>
        {
            foreach (var path in paths.Distinct())
            {
                ShowStatus($"Opening {_documents.Count + 1} of {paths.Count}…");
                var document = new Document(path);
                try
                {
                    await Task.Run(() => Inspect(document));
                }
                catch (Exception e)
                {
                    (document.Refused, document.Problem) = (true, Explain(e));
                }
                _documents.Add(document);
                FileList.Items.Add(new ListBoxItem
                {
                    Tag = document,
                    Content = new StackPanel { Children = { new TextBlock { Text = document.Name, TextTrimming = TextTrimming.CharacterEllipsis }, document.Note } },
                });
            }
        });
        // Show what needs attention first.
        await ShowAsync(_documents.FirstOrDefault(d => !d.Refused && d.Box is null) ?? _documents.FirstOrDefault(d => !d.Refused) ?? _documents[0]);
    }

    static void Inspect(Document document)
    {
        var pdf = File.ReadAllBytes(document.Path);
        document.Hash = SHA256.HashData(pdf);
        PdfSigner.CheckCanSign(pdf);
        document.PageCount = Conversion.GetPageCount(pdf);
        var places = SignaturePlaces.Find(pdf);
        document.PlacesFound = places.Count;
        if (places.Count > 0) (document.Page, document.Box) = (places[0].Page, places[0].Box);
    }

    async void OnFileSelected(object? sender, SelectionChangedEventArgs e)
    {
        if (!_busy && (FileList.SelectedItem as ListBoxItem)?.Tag is Document document && document != _current) await ShowAsync(document);
    }

    async Task ShowAsync(Document document)
    {
        ClearView();
        _current = document;
        Title = $"{document.Name} - DSC Signer";
        FileList.SelectedIndex = _documents.IndexOf(document);
        if (document.Refused)
        {
            EmptyText.Text = "This PDF cannot be signed.";
            UpdateButtons();
            return;
        }
        await ShowPageAsync(document.Page);
    }

    void ClearView()
    {
        _current = null;
        Title = "DSC Signer";
        PageFrame.IsVisible = PageControls.IsVisible = false;
        EmptyText.IsVisible = true;
        EmptyText.Text = "Open one or more PDFs, or drop them here.";
    }

    async Task ShowPageAsync(int page) => await RunBusy("Loading page…", async () =>
    {
        var document = _current!;
        var image = await Task.Run(() => Render(ReadUnchanged(document), page));
        _page = page;
        (PageImage.Source as Bitmap)?.Dispose();
        PageImage.Source = image;
        PageFrame.Width = PageWidth;
        PageFrame.Height = PageWidth * image.PixelSize.Height / image.PixelSize.Width;
        PageFrame.IsVisible = true;
        EmptyText.IsVisible = false;
        PageControls.IsVisible = document.PageCount > 1;
        PageText.Text = $"Page {page + 1} of {document.PageCount}";
        Scroller.Offset = default;
        if (BoxOnThisPage is { } area)
        {
            UpdateLayout(); // the new page height must be known before scrolling
            Scroller.Offset = new Vector(0, Math.Max(0, area.Center.Y - Scroller.Viewport.Height / 2));
        }
        DrawCurrentBox();
    });

    async void OnPreviousClick(object? sender, RoutedEventArgs e) => await ShowPageAsync(_page - 1);
    async void OnNextClick(object? sender, RoutedEventArgs e) => await ShowPageAsync(_page + 1);

    /// <summary>Makes sure that what gets signed is what was checked and shown.</summary>
    static byte[] ReadUnchanged(Document document)
    {
        var pdf = File.ReadAllBytes(document.Path);
        return SHA256.HashData(pdf).AsSpan().SequenceEqual(document.Hash) ? pdf
            : throw new SigningException("This PDF was changed after it was opened. Open it again.");
    }

    static Bitmap Render(byte[] pdf, int page)
    {
        using var png = new MemoryStream();
        Conversion.SavePng(png, pdf, page: page, options: new PDFtoImage.RenderOptions(Width: (int)(PageWidth * 1.5), WithAspectRatio: true, WithAnnotations: true, WithFormFill: true));
        png.Position = 0;
        return new Bitmap(png);
    }

    // ---- Drawing the signature box ----

    void OnBoxStart(object? sender, PointerPressedEventArgs e)
    {
        if (_busy || _current is null || !e.GetCurrentPoint(Overlay).Properties.IsLeftButtonPressed) return;
        _dragStart = e.GetPosition(Overlay);
        e.Pointer.Capture(Overlay);
    }

    void OnBoxMove(object? sender, PointerEventArgs e)
    {
        if (_dragStart is { } start) DrawBox(BoxFrom(start, e.GetPosition(Overlay)));
    }

    void OnBoxEnd(object? sender, PointerReleasedEventArgs e)
    {
        if (_dragStart is not { } start) return;
        _dragStart = null;
        e.Pointer.Capture(null);
        var r = BoxFrom(start, e.GetPosition(Overlay));
        // An accidental click keeps the previous box.
        if (_current is { } document && r.Width >= MinimumBox && r.Height >= MinimumBox)
        {
            document.Page = _page;
            document.Box = new SignatureBox(r.X / PageFrame.Width, r.Y / PageFrame.Height, r.Width / PageFrame.Width, r.Height / PageFrame.Height);
            (document.PlacesFound, document.Problem, document.SavedAs) = (0, null, null);
        }
        DrawCurrentBox();
        UpdateButtons();
    }

    Rect? BoxOnThisPage => _current is { Box: { } b } document && document.Page == _page
        ? new Rect(b.X * PageFrame.Width, b.Y * PageFrame.Height, b.Width * PageFrame.Width, b.Height * PageFrame.Height)
        : null;

    void DrawCurrentBox()
    {
        BoxView.IsVisible = false;
        if (BoxOnThisPage is { } area) DrawBox(area);
    }

    Rect BoxFrom(Point a, Point b)
    {
        Point Clamp(Point p) => new(Math.Clamp(p.X, 0, Overlay.Bounds.Width), Math.Clamp(p.Y, 0, Overlay.Bounds.Height));
        return new Rect(Clamp(a), Clamp(b)).Normalize();
    }

    void DrawBox(Rect r)
    {
        Canvas.SetLeft(BoxView, r.X);
        Canvas.SetTop(BoxView, r.Y);
        (BoxView.Width, BoxView.Height) = (r.Width, r.Height);
        BoxView.IsVisible = true;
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

    static string SignedName(Document document) => Path.GetFileNameWithoutExtension(document.Path) + " - signed";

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
                    ShowStatus($"Signing {signed + 1} of {ready.Count}… Enter the token PIN if Windows asks for it. Check behind this window if you do not see it.");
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
                    ShowNote(document);
                }
            }
            finally
            {
                key?.Dispose();
            }
        });
        StopButton.IsVisible = false;

        if (_documents.Count == 1)
        {
            if (_documents[0].Problem is { } problem) ShowError(problem);
            else ShowStatus($"Signed and saved: {_documents[0].SavedAs}");
            return;
        }
        var left = _documents.Count - _documents.Count(d => d.SavedAs is not null);
        var summary = $"Signed {signed} of {ready.Count} PDFs." + (left > 0 ? $" {left} not signed; see the list." : "");
        if (stoppedBy is null && signed == ready.Count) ShowStatus(summary);
        else ShowError($"{stoppedBy} {summary}".Trim());
    }

    // ---- Status ----

    async Task RunBusy(string message, Func<Task> work)
    {
        _busy = true;
        UpdateButtons();
        ShowStatus(message);
        string? error = null;
        try { await work(); }
        catch (Exception e) { error = Explain(e); }
        _busy = false;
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
        OpenButton.IsEnabled = RefreshButton.IsEnabled = CertificateList.IsEnabled = FileList.IsEnabled = !_busy;
        PreviousButton.IsEnabled = !_busy && _page > 0;
        NextButton.IsEnabled = !_busy && _current is not null && _page < _current.PageCount - 1;
        SignButton.IsEnabled = !_busy && ready > 0 && inDate;
        SignButton.Content = _documents.Count > 1 ? $"Sign {ready} PDFs…" : "Sign and save…";
        foreach (var document in _documents) ShowNote(document);
        if (_busy) return;

        if (_current is null) ShowStatus("Open the PDFs you want to sign.");
        else if (_current.Problem is { } problem) ShowError(problem);
        else if (_current.SavedAs is { } saved) ShowStatus($"Signed and saved: {saved}");
        else if (_current.Box is null) ShowStatus("Drag on the page to place the signature box.");
        else if (certificate is null)
            ShowError(CertificateList.Items.Count > 0
                ? "Choose your certificate from the list at the top to turn on signing."
                : "No certificate found. Plug in the token, wait a few seconds, then press Refresh.");
        else if (!inDate) ShowError("This certificate is expired or not valid yet, so it cannot be used.");
        else if (_current.PlacesFound > 1) ShowStatus($"Found {_current.PlacesFound} signature places in this PDF. Only the one on page {_current.Page + 1} will be signed.");
        else if (_current.Page != _page) ShowStatus($"The signature box is on page {_current.Page + 1}. Drag here to move it to this page.");
        else ShowStatus((_current.PlacesFound == 1 ? "Signature place found. " : "") + "Ready to sign. Drag on the page to use a different place.");
    }

    static void ShowNote(Document d) => (d.Note.Text, d.Note.Foreground) =
        d.SavedAs is not null ? ("Signed", Brushes.DarkGreen)
        : d.Problem is not null ? (d.Problem, Brushes.Firebrick)
        : d.Box is null ? ("Needs a signature box", Brushes.Firebrick)
        : d.PlacesFound > 1 ? ($"Ready, page {d.Page + 1} only ({d.PlacesFound} places found)", Brushes.Firebrick)
        : ($"Ready, page {d.Page + 1}", (IBrush)Brushes.DimGray);

    void ShowStatus(string text) => (Status.Text, Status.Foreground) = (text, Brushes.Black);
    void ShowError(string text) => (Status.Text, Status.Foreground) = (text, Brushes.Firebrick);
}
