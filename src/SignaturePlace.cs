namespace DscSigner;

/// <summary>Where a known type of PDF expects its signature.</summary>
public readonly record struct SignaturePlace(int Page, SignatureBox Box);

/// <summary>
/// Finds the empty signature cell in TDS certificates by its wording, because its page and height differ in every file:
///   Place         | Signature of person responsible for deduction of tax
///   Date          | (empty cell)
///   Designation:  | Name: ...
/// </summary>
public static class SignaturePlaces
{
    const string Form131 = "FORM NO. 131";
    const string Label = "Signature of person responsible for deduction of tax";

    // The table in Form 131 as TRACES makes it, in points. Everything is compared relative to the label's
    // width, so a scaled page still fits. The limits are wide on purpose: small changes must not stop signing.
    const double LabelWidth = 177, LeftColumn = 260, RowHeight = 20;

    /// <summary>All signature places, in page order. Empty when this is some other type of PDF.</summary>
    /// <exception cref="SigningException">It is a Form 131, but its signature table is not the one we know.</exception>
    public static IReadOnlyList<SignaturePlace> Find(byte[] pdf)
    {
        using var text = new PdfText(pdf);
        var places = new List<SignaturePlace>();
        string? problem = null;
        // Only as a heading at the top of page 1: a letter may mention the form too.
        var isForm131 = text.PageCount > 0 && text.OnPage(0, p => p.Find(Form131, matchCase: true).Any(h => h.Y < 0.4));
        for (var i = 0; i < text.PageCount; i++)
            text.OnPage(i, page =>
            {
                foreach (var label in page.Find(Label))
                    if (Cell(page, label, out var box) is { } different) problem ??= $"On page {i + 1}, {different}.";
                    else places.Add(new SignaturePlace(i, box));
                return true;
            });

        if (isForm131 && (problem is not null || places.Count == 0))
            throw new SigningException("This is a Form 131, but it differs too much from the usual layout, so it was not signed. "
                + (problem ?? "Its signature row was not found."));
        return places;
    }

    /// <summary>Gives the empty cell, or says what is different from the known table.</summary>
    static string? Cell(PdfText.Page page, SignatureBox label, out SignatureBox box)
    {
        box = default;
        double pageWidth = page.Width, pageHeight = page.Height;
        double labelX = label.X * pageWidth, labelY = Middle(label), scale = label.Width * pageWidth / LabelWidth;
        double Middle(SignatureBox b) => (b.Y + b.Height / 2) * pageHeight;
        if (scale is < 0.6 or > 1.6 || label.Height > label.Width) return "the signature row has an unusual size or direction";

        // "Name:" starts in the same column, two rows down.
        var row = page.Find("Name:").Where(n => Math.Abs(n.X * pageWidth - labelX) < 12 * scale)
            .Select(n => (Middle(n) - labelY) / 2).Where(r => r > 0).DefaultIfEmpty(0).Min();
        if (row == 0) return "\"Name:\" was not found below the signature row";
        if (row < 0.6 * RowHeight * scale || row > 2.5 * RowHeight * scale) return "the space for the signature is much smaller or larger than usual";

        var column = new List<double>();
        foreach (var (word, rows) in new[] { ("Place", 0), ("Date", 1), ("Designation", 2) })
        {
            var match = page.Find(word).Where(m => Math.Abs(Middle(m) - labelY - rows * row) < 0.5 * row && m.X * pageWidth < labelX)
                .OrderBy(m => m.X).Cast<SignatureBox?>().FirstOrDefault();
            if (match is not { } found) return $"\"{word}\" is not beside the signature where it should be";
            column.Add(labelX - found.X * pageWidth);
        }
        if (column.Max() - column.Min() > 25 * scale || column.Any(c => c < 0.5 * LeftColumn * scale || c > 1.4 * LeftColumn * scale))
            return "the columns of the signature table are in different places";

        const double margin = 0.06; // share of the row kept free, so the table lines stay visible
        box = new SignatureBox(label.X, (labelY + row * (0.5 + margin)) / pageHeight,
            Math.Min(label.Width * 1.45, 0.98 - label.X), row * (1 - 2 * margin) / pageHeight);

        var cell = box;
        return page.Words().Any(w => Inside(w.Area, cell)) ? "there is already text where the signature goes" : null;
    }

    static bool Inside(SignatureBox word, SignatureBox area)
    {
        double x = word.X + word.Width / 2, y = word.Y + word.Height / 2;
        return x > area.X && x < area.X + area.Width && y > area.Y && y < area.Y + area.Height;
    }

    /// <summary>
    /// Whether a box drawn on one PDF fits another: same page size, and around the box mostly the same words at the
    /// same places. Names, dates and amounts may differ. PDFs without text, such as scans, cannot be compared.
    /// </summary>
    public static bool SameLayout(byte[] first, byte[] second, int page, SignatureBox box)
    {
        var a = Read(first);
        var b = Read(second);
        if (Math.Abs(a.Width - b.Width) > 0.03 * a.Width || Math.Abs(a.Height - b.Height) > 0.03 * a.Height) return false;

        // The surroundings matter most. With too little text there, look at the whole page.
        var near = a.Words.Where(w => Math.Abs(w.Area.Y - box.Y) < 0.2).ToList();
        if (near.Count < 5) near = a.Words;
        if (near.Count < 5) return false;
        var places = b.Words.ToLookup(w => w.Text);
        var same = near.Count(w => places[w.Text].Any(o => Math.Abs(o.Area.X - w.Area.X) < 0.02 && Math.Abs(o.Area.Y - w.Area.Y) < 0.015));
        return same >= 0.5 * near.Count;

        // Words with digits are left out: they are the data, not the form.
        (double Width, double Height, List<Word> Words) Read(byte[] pdf)
        {
            using var text = new PdfText(pdf);
            return text.OnPage(page, p => (p.Width, p.Height, p.Words().Where(w => w.Text.Length > 1 && !w.Text.Any(char.IsDigit)).ToList())) is { Item3: not null } read ? read : (0, 0, []);
        }
    }
}
