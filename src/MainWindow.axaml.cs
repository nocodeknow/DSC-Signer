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

    readonly Func<IReadOnlyList<X509Certificate2>> _loadCertificates;
    byte[]? _pdf;
    string _path = "";
    int _page, _pageCount;
    SignatureBox? _box;
    IReadOnlyList<SignaturePlace> _places = []; // found automatically
    Point? _dragStart;
    bool _busy;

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

    // ---- Opening and showing the PDF ----

    async void OnOpenClick(object? sender, RoutedEventArgs e)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Open PDF",
            FileTypeFilter = [FilePickerFileTypes.Pdf],
        });
        if (files is [var file] && file.TryGetLocalPath() is { } path) await OpenAsync(path);
    }

    async void OnDrop(object? sender, DragEventArgs e)
    {
        var path = e.DataTransfer.TryGetFiles()?.FirstOrDefault()?.TryGetLocalPath();
        if (path is not null && !_busy) await OpenAsync(path);
    }

    public async Task OpenAsync(string path)
    {
        // Clear first: if this file is refused, the previous one must not stay open and get signed by mistake.
        (_pdf, _box, _places, _page, _pageCount, Title) = (null, null, [], 0, 0, "DSC Signer");
        PageFrame.IsVisible = PageControls.IsVisible = false;
        EmptyText.IsVisible = true;
        await RunBusy("Opening…", async () =>
        {
            var pdf = await File.ReadAllBytesAsync(path);
            var (count, places) = await Task.Run(() =>
            {
                PdfSigner.CheckCanSign(pdf);
                return (Conversion.GetPageCount(pdf), SignaturePlaces.Find(pdf));
            });
            var page = places.Count > 0 ? places[0].Page : 0;
            var image = await Render(pdf, page);
            (_pdf, _path, _page, _pageCount, _places) = (pdf, path, page, count, places);
            ShowPage(image);
            Title = $"{Path.GetFileName(path)} - DSC Signer";
        });
    }

    async Task GoToPage(int page)
    {
        await RunBusy("Loading page…", async () =>
        {
            var image = await Render(_pdf!, page);
            _page = page;
            ShowPage(image);
        });
    }

    async void OnPreviousClick(object? sender, RoutedEventArgs e) => await GoToPage(_page - 1);
    async void OnNextClick(object? sender, RoutedEventArgs e) => await GoToPage(_page + 1);

    static Task<Bitmap> Render(byte[] pdf, int page) => Task.Run(() =>
    {
        using var png = new MemoryStream();
        Conversion.SavePng(png, pdf, page: page, options: new PDFtoImage.RenderOptions(Width: (int)(PageWidth * 1.5), WithAspectRatio: true, WithAnnotations: true, WithFormFill: true));
        png.Position = 0;
        return new Bitmap(png);
    });

    void ShowPage(Bitmap image)
    {
        (PageImage.Source as Bitmap)?.Dispose();
        PageImage.Source = image;
        PageFrame.Width = PageWidth;
        PageFrame.Height = PageWidth * image.PixelSize.Height / image.PixelSize.Width;
        PageFrame.IsVisible = true;
        EmptyText.IsVisible = false;
        PageControls.IsVisible = _pageCount > 1;
        PageText.Text = $"Page {_page + 1} of {_pageCount}";

        _box = _places.Where(p => p.Page == _page).Select(p => (SignatureBox?)p.Box).FirstOrDefault();
        BoxView.IsVisible = false;
        if (_box is { } box)
        {
            var area = new Rect(box.X * PageFrame.Width, box.Y * PageFrame.Height, box.Width * PageFrame.Width, box.Height * PageFrame.Height);
            DrawBox(area);
            UpdateLayout(); // the new page height must be known before scrolling
            Scroller.Offset = new Vector(0, Math.Max(0, area.Center.Y - Scroller.Viewport.Height / 2));
        }
        else Scroller.Offset = default;
    }

    // ---- Drawing the signature box ----

    void OnBoxStart(object? sender, PointerPressedEventArgs e)
    {
        if (_busy || !e.GetCurrentPoint(Overlay).Properties.IsLeftButtonPressed) return;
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
        var size = Overlay.Bounds.Size;
        if (r.Width >= MinimumBox && r.Height >= MinimumBox)
            _box = new SignatureBox(r.X / size.Width, r.Y / size.Height, r.Width / size.Width, r.Height / size.Height);
        else if (_box is { } old) // keep the previous box after an accidental click
            r = new Rect(old.X * size.Width, old.Y * size.Height, old.Width * size.Width, old.Height * size.Height);

        if (_box is null) BoxView.IsVisible = false;
        else DrawBox(r);
        UpdateButtons();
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
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Save signed PDF",
            SuggestedFileName = Path.GetFileNameWithoutExtension(_path) + " - signed.pdf",
            SuggestedStartLocation = await StorageProvider.TryGetFolderFromPathAsync(Path.GetDirectoryName(Path.GetFullPath(_path))!),
            DefaultExtension = "pdf",
            FileTypeChoices = [FilePickerFileTypes.Pdf],
        });
        if (file?.TryGetLocalPath() is { } path) await SignToAsync(path);
    }

    public async Task SignToAsync(string target)
    {
        if (_pdf is null || _box is not { } box || SelectedCertificate is not { } certificate) return;
        if (string.Equals(Path.GetFullPath(target), Path.GetFullPath(_path), StringComparison.OrdinalIgnoreCase))
        {
            ShowError("Choose a different file name, so the original PDF is kept.");
            return;
        }

        await RunBusy("Signing… Enter the token PIN if Windows asks for it. Check behind this window if you do not see it.", async () =>
        {
            byte[] signed;
            try
            {
                signed = await Task.Run(() => PdfSigner.SignAsync(_pdf, _page, box, certificate));
            }
            catch (CryptographicException e)
            {
                // Keep the code: it is what identifies a driver problem.
                throw new SigningException($"The token did not sign. Check that it is plugged in and the PIN is right. Details: {e.Message} (0x{e.HResult:X8})", e);
            }
            // Write beside the target first, so a failed save never leaves a half-written PDF.
            var temporary = target + ".part";
            await File.WriteAllBytesAsync(temporary, signed);
            File.Move(temporary, target, overwrite: true);
        }, $"Signed and saved: {target}");
    }

    // ---- Status ----

    async Task RunBusy(string message, Func<Task> work, string? done = null)
    {
        _busy = true;
        UpdateButtons();
        ShowStatus(message);
        string? error = null;
        try
        {
            await work();
        }
        catch (SigningException e) { error = e.Message; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { error = $"The file could not be read or saved. {e.Message}"; }
        catch (Exception e) { error = $"Something went wrong. {e.Message}"; }
        _busy = false;
        UpdateButtons();
        if (error is not null) ShowError(error);
        else if (done is not null) ShowStatus(done);
    }

    void UpdateButtons()
    {
        var certificate = SelectedCertificate;
        var inDate = certificate is not null && Certificates.IsInDate(certificate);
        OpenButton.IsEnabled = RefreshButton.IsEnabled = CertificateList.IsEnabled = !_busy;
        PreviousButton.IsEnabled = !_busy && _page > 0;
        NextButton.IsEnabled = !_busy && _page < _pageCount - 1;
        SignButton.IsEnabled = !_busy && _pdf is not null && _box is not null && inDate;
        if (_busy) return;
        ShowStatus(
            _pdf is null ? "Open the PDF you want to sign."
            : _box is null ? "Drag on the page to place the signature box."
            : certificate is null ? "Choose the certificate to sign with."
            : !inDate ? "This certificate is expired or not valid yet, so it cannot be used."
            : !_places.Any(p => p.Page == _page && p.Box == _box) ? "Ready to sign. Drag again to change the box."
            : _places.Count == 1 ? "Signature place found. Ready to sign. Drag on the page to use a different place."
            : $"Found {_places.Count} signature places, on pages {string.Join(", ", _places.Select(p => p.Page + 1))}. Only the one shown here will be signed.");
    }

    void ShowStatus(string text) => (Status.Text, Status.Foreground) = (text, Brushes.Black);
    void ShowError(string text) => (Status.Text, Status.Foreground) = (text, Brushes.Firebrick);
}
