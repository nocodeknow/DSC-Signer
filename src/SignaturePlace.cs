using System.Runtime.InteropServices;

namespace DscSigner;

/// <summary>Where a known type of PDF expects its signature.</summary>
public readonly record struct SignaturePlace(int Page, SignatureBox Box);

/// <summary>
/// Finds the empty signature cell in TDS certificates by its wording, because its page and height differ in every file:
///   Signature of person responsible for deduction of tax
///   (empty cell)
///   Name: ...
/// </summary>
public static class SignaturePlaces
{
    const string Label = "Signature of person responsible for deduction of tax";
    const string NextRow = "Name:";

    /// <summary>All signature places, in page order. Empty when this is some other type of PDF.</summary>
    /// <remarks>PDFium is not thread safe: do not call this while a page is being rendered.</remarks>
    public static IReadOnlyList<SignaturePlace> Find(byte[] pdf)
    {
        var places = new List<SignaturePlace>();
        FPDF_InitLibrary(); // does nothing if it is already running
        var memory = GCHandle.Alloc(pdf, GCHandleType.Pinned);
        var document = FPDF_LoadMemDocument(memory.AddrOfPinnedObject(), pdf.Length, null);
        try
        {
            if (document == 0) return places;
            for (var i = 0; i < FPDF_GetPageCount(document); i++)
            {
                var page = FPDF_LoadPage(document, i);
                if (page == 0) continue;
                var text = FPDFText_LoadPage(page);
                if (text != 0)
                {
                    var names = Matches(page, text, NextRow);
                    foreach (var label in Matches(page, text, Label))
                        if (CellBelow(label, names) is { } box) places.Add(new SignaturePlace(i, box));
                    FPDFText_ClosePage(text);
                }
                FPDF_ClosePage(page);
            }
            return places;
        }
        finally
        {
            if (document != 0) FPDF_CloseDocument(document);
            memory.Free();
        }
    }

    static SignatureBox? CellBelow(SignatureBox label, List<SignatureBox> names)
    {
        // "Name:" must start in the same column, two rows down. Otherwise the layout is not the one we know.
        var name = names.Where(n => Math.Abs(n.X - label.X) < 0.02 && n.Y > label.Y + 2 * label.Height && n.Y < label.Y + 10 * label.Height)
            .OrderBy(n => n.Y).Cast<SignatureBox?>().FirstOrDefault();
        if (name is not { } next) return null;

        var row = (Middle(next) - Middle(label)) / 2;
        const double margin = 0.06; // share of the row kept free, so the table lines stay visible
        return new SignatureBox(label.X, Middle(label) + row * (0.5 + margin), Math.Min(label.Width * 1.45, 0.98 - label.X), row * (1 - 2 * margin));

        static double Middle(SignatureBox b) => b.Y + b.Height / 2;
    }

    /// <summary>Areas of every match, as fractions of the page as displayed.</summary>
    static List<SignatureBox> Matches(nint page, nint text, string words)
    {
        const int scale = 100_000;
        var found = new List<SignatureBox>();
        var search = FPDFText_FindStart(text, words + "\0", 0, 0);
        while (search != 0 && FPDFText_FindNext(search) != 0)
        {
            double left = 1, top = 1, right = 0, bottom = 0;
            var start = FPDFText_GetSchResultIndex(search);
            for (var i = start; i < start + FPDFText_GetSchCount(search); i++)
            {
                if (FPDFText_GetCharBox(text, i, out var x1, out var x2, out var y1, out var y2) == 0 || x2 <= x1 || y2 <= y1) continue;
                foreach (var (x, y) in new[] { (x1, y1), (x2, y2) })
                {
                    // This also takes care of rotated and cropped pages.
                    FPDF_PageToDevice(page, 0, 0, scale, scale, 0, x, y, out var dx, out var dy);
                    (left, right) = (Math.Min(left, dx / (double)scale), Math.Max(right, dx / (double)scale));
                    (top, bottom) = (Math.Min(top, dy / (double)scale), Math.Max(bottom, dy / (double)scale));
                }
            }
            if (right > left && bottom > top) found.Add(new SignatureBox(left, top, right - left, bottom - top));
        }
        if (search != 0) FPDFText_FindClose(search);
        return found;
    }

    [DllImport("pdfium")] static extern void FPDF_InitLibrary();
    [DllImport("pdfium")] static extern nint FPDF_LoadMemDocument(nint data, int size, string? password);
    [DllImport("pdfium")] static extern void FPDF_CloseDocument(nint document);
    [DllImport("pdfium")] static extern int FPDF_GetPageCount(nint document);
    [DllImport("pdfium")] static extern nint FPDF_LoadPage(nint document, int index);
    [DllImport("pdfium")] static extern void FPDF_ClosePage(nint page);
    [DllImport("pdfium")] static extern int FPDF_PageToDevice(nint page, int startX, int startY, int sizeX, int sizeY, int rotate, double x, double y, out int deviceX, out int deviceY);
    [DllImport("pdfium")] static extern nint FPDFText_LoadPage(nint page);
    [DllImport("pdfium")] static extern void FPDFText_ClosePage(nint text);
    [DllImport("pdfium")] static extern nint FPDFText_FindStart(nint text, byte[] words, uint flags, int start);
    static nint FPDFText_FindStart(nint text, string words, uint flags, int start) => FPDFText_FindStart(text, System.Text.Encoding.Unicode.GetBytes(words), flags, start);
    [DllImport("pdfium")] static extern int FPDFText_FindNext(nint search);
    [DllImport("pdfium")] static extern int FPDFText_GetSchResultIndex(nint search);
    [DllImport("pdfium")] static extern int FPDFText_GetSchCount(nint search);
    [DllImport("pdfium")] static extern void FPDFText_FindClose(nint search);
    [DllImport("pdfium")] static extern int FPDFText_GetCharBox(nint text, int index, out double left, out double right, out double bottom, out double top);
}
