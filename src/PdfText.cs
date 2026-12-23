using System.Runtime.InteropServices;
using System.Text;

namespace DscSigner;

/// <summary>A word on a page. Its area is given as fractions of the page as displayed.</summary>
readonly record struct Word(string Text, SignatureBox Area);

/// <summary>Reads text positions through PDFium. PDFium is not thread safe: do not use this while a page is being rendered.</summary>
sealed class PdfText : IDisposable
{
    readonly GCHandle _memory;
    readonly nint _document;

    public PdfText(byte[] pdf)
    {
        FPDF_InitLibrary(); // does nothing if it is already running
        _memory = GCHandle.Alloc(pdf, GCHandleType.Pinned);
        _document = FPDF_LoadMemDocument(_memory.AddrOfPinnedObject(), pdf.Length, null);
    }

    public int PageCount => _document == 0 ? 0 : FPDF_GetPageCount(_document);

    public void Dispose()
    {
        if (_document != 0) FPDF_CloseDocument(_document);
        _memory.Free();
    }

    /// <summary>Runs the action on a page that has text.</summary>
    public T? OnPage<T>(int index, Func<Page, T> action)
    {
        var page = FPDF_LoadPage(_document, index);
        if (page == 0) return default;
        var text = FPDFText_LoadPage(page);
        try { return text == 0 ? default : action(new Page(page, text)); }
        finally
        {
            if (text != 0) FPDFText_ClosePage(text);
            FPDF_ClosePage(page);
        }
    }

    public readonly struct Page(nint page, nint text)
    {
        /// <summary>Size in points, as displayed.</summary>
        public double Width => FPDF_GetPageWidthF(page);
        public double Height => FPDF_GetPageHeightF(page);

        /// <summary>Areas of every match.</summary>
        public List<SignatureBox> Find(string words, bool matchCase = false)
        {
            var found = new List<SignatureBox>();
            var search = FPDFText_FindStart(text, Encoding.Unicode.GetBytes(words + "\0"), matchCase ? 1u : 0, 0);
            while (search != 0 && FPDFText_FindNext(search) != 0)
            {
                SignatureBox? area = null;
                var start = FPDFText_GetSchResultIndex(search);
                for (var i = start; i < start + FPDFText_GetSchCount(search); i++) area = Join(area, CharArea(i));
                if (area is { } a) found.Add(a);
            }
            if (search != 0) FPDFText_FindClose(search);
            return found;
        }

        public List<Word> Words()
        {
            var words = new List<Word>();
            var letters = new StringBuilder();
            SignatureBox? area = null;
            var count = FPDFText_CountChars(text);
            for (var i = 0; i <= count; i++)
            {
                var c = i < count ? (char)FPDFText_GetUnicode(text, i) : ' ';
                if (!char.IsWhiteSpace(c) && c != 0)
                {
                    letters.Append(c);
                    area = Join(area, CharArea(i));
                    continue;
                }
                if (area is { } a) words.Add(new Word(letters.ToString(), a));
                letters.Clear();
                area = null;
            }
            return words;
        }

        SignatureBox? CharArea(int index)
        {
            const int scale = 100_000;
            if (FPDFText_GetCharBox(text, index, out var x1, out var x2, out var y1, out var y2) == 0 || x2 <= x1 || y2 <= y1) return null;
            // This also takes care of rotated and cropped pages.
            FPDF_PageToDevice(page, 0, 0, scale, scale, 0, x1, y1, out var ax, out var ay);
            FPDF_PageToDevice(page, 0, 0, scale, scale, 0, x2, y2, out var bx, out var by);
            return new SignatureBox(Math.Min(ax, bx) / (double)scale, Math.Min(ay, by) / (double)scale, Math.Abs(ax - bx) / (double)scale, Math.Abs(ay - by) / (double)scale);
        }

        static SignatureBox? Join(SignatureBox? a, SignatureBox? b)
        {
            if (a is not { } p || b is not { } q) return a ?? b;
            double x = Math.Min(p.X, q.X), y = Math.Min(p.Y, q.Y);
            return new SignatureBox(x, y, Math.Max(p.X + p.Width, q.X + q.Width) - x, Math.Max(p.Y + p.Height, q.Y + q.Height) - y);
        }
    }

    [DllImport("pdfium")] static extern void FPDF_InitLibrary();
    [DllImport("pdfium")] static extern nint FPDF_LoadMemDocument(nint data, int size, string? password);
    [DllImport("pdfium")] static extern void FPDF_CloseDocument(nint document);
    [DllImport("pdfium")] static extern int FPDF_GetPageCount(nint document);
    [DllImport("pdfium")] static extern nint FPDF_LoadPage(nint document, int index);
    [DllImport("pdfium")] static extern void FPDF_ClosePage(nint page);
    [DllImport("pdfium")] static extern float FPDF_GetPageWidthF(nint page);
    [DllImport("pdfium")] static extern float FPDF_GetPageHeightF(nint page);
    [DllImport("pdfium")] static extern int FPDF_PageToDevice(nint page, int startX, int startY, int sizeX, int sizeY, int rotate, double x, double y, out int deviceX, out int deviceY);
    [DllImport("pdfium")] static extern nint FPDFText_LoadPage(nint page);
    [DllImport("pdfium")] static extern void FPDFText_ClosePage(nint text);
    [DllImport("pdfium")] static extern int FPDFText_CountChars(nint text);
    [DllImport("pdfium")] static extern uint FPDFText_GetUnicode(nint text, int index);
    [DllImport("pdfium")] static extern nint FPDFText_FindStart(nint text, byte[] words, uint flags, int start);
    [DllImport("pdfium")] static extern int FPDFText_FindNext(nint search);
    [DllImport("pdfium")] static extern int FPDFText_GetSchResultIndex(nint search);
    [DllImport("pdfium")] static extern int FPDFText_GetSchCount(nint search);
    [DllImport("pdfium")] static extern void FPDFText_FindClose(nint search);
    [DllImport("pdfium")] static extern int FPDFText_GetCharBox(nint text, int index, out double left, out double right, out double bottom, out double top);
}
