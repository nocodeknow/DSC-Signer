using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;
using PdfSharp.Drawing;
using PdfSharp.Fonts;
using PdfSharp.Pdf;
using PdfSharp.Pdf.Annotations;
using PdfSharp.Pdf.IO;
using PdfSharp.Pdf.Signatures;

namespace DscSigner;

/// <summary>A problem the user can understand and act on. The message is shown as is.</summary>
public sealed class SigningException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>Signature box as fractions (0 to 1) of the page as displayed, measured from its top left.</summary>
public readonly record struct SignatureBox(double X, double Y, double Width, double Height);

public static class PdfSigner
{
    // The library cannot pick a free field name; it always uses this one.
    const string FieldName = "Signature1";

    static PdfSigner() => GlobalFontSettings.FontResolver ??= new EmbeddedFont();

    /// <summary>Throws a SigningException if this version cannot safely sign the PDF.</summary>
    public static void CheckCanSign(byte[] pdf) => OpenForSigning(pdf).Dispose();

    /// <summary>Returns a signed copy of the PDF. The token driver may ask for the PIN during this call.</summary>
    /// <param name="key">The certificate's private key. Reuse one for a whole batch, so the PIN is not asked for each file.</param>
    public static async Task<byte[]> SignAsync(byte[] pdf, int pageIndex, SignatureBox box, X509Certificate2 certificate, RSA key)
    {
        using var document = OpenForSigning(pdf);
        var page = document.Pages[pageIndex];
        var rotation = ((page.Elements.GetInteger("/Rotate") % 360) + 360) % 360;
        var signedAt = DateTimeOffset.Now;

        DigitalSignatureHandler.ForDocument(document, new CertificateSigner(certificate, key, signedAt), new DigitalSignatureOptions
        {
            PageIndex = pageIndex,
            Rectangle = ToPageRectangle(page, rotation, box),
            AppearanceHandler = new Appearance(Certificates.NameOf(certificate), signedAt, rotation),
            AppName = "DSC Signer",
            Reason = "",
            Location = "",
            ContactInfo = "",
        });

        using var output = new MemoryStream();
        await document.SaveAsync(output, false).ConfigureAwait(false);
        var signed = output.ToArray();
        VerifySignature(signed);
        return signed;
    }

    /// <summary>A one-page PDF showing exactly how the signature will look. Sizes are in points.</summary>
    public static byte[] Preview(string name, double width, double height)
    {
        using var document = new PdfDocument();
        var page = document.AddPage();
        (page.Width, page.Height) = (XUnit.FromPoint(width), XUnit.FromPoint(height));
        using (var gfx = XGraphics.FromPdfPage(page))
            new Appearance(name, DateTimeOffset.Now, 0).DrawAppearance(gfx, new XRect(0, 0, width, height));
        using var output = new MemoryStream();
        document.Save(output, false);
        return output.ToArray();
    }

    /// <summary>Checks that the signature in a PDF we just produced really matches its content.</summary>
    public static void VerifySignature(byte[] pdf)
    {
        try
        {
            using var document = PdfReader.Open(new MemoryStream(pdf), PdfDocumentOpenMode.Import);
            var signature = SignatureDictionaries(document).Single();
            var range = signature.Elements.GetArray("/ByteRange")!;
            int At(int i) => range.Elements.GetInteger(i);
            if (range.Elements.Count != 4 || At(0) != 0 || At(2) + At(3) != pdf.Length)
                throw new CryptographicException("The signature does not cover the whole file.");

            byte[] content = [.. pdf.AsSpan(0, At(1)), .. pdf.AsSpan(At(2), At(3))];
            // Between the two ranges lies "<hex signature, zero padded>".
            var hex = System.Text.Encoding.ASCII.GetString(pdf, At(1), At(2) - At(1)).Trim().Trim('<', '>');
            var cms = new SignedCms(new ContentInfo(content), detached: true);
            cms.Decode(Convert.FromHexString(hex));
            cms.CheckSignature(verifySignatureOnly: true);
        }
        catch (Exception e)
        {
            throw new SigningException("The signed file did not pass its final check, so it was not saved.", e);
        }
    }

    static PdfDocument OpenForSigning(byte[] pdf)
    {
        PdfDocument document;
        try
        {
            document = PdfReader.Open(new MemoryStream(pdf), PdfDocumentOpenMode.Modify);
        }
        catch (Exception e)
        {
            throw new SigningException(IsPasswordProblem(e)
                ? "This PDF is password protected. Remove the password first, then sign it."
                : "This PDF could not be opened. It may be damaged or use a feature this app does not support.", e);
        }

        // Saving rewrites the whole file, so anything below would be broken or changed by it.
        if (document.Internals.Catalog.Elements.ContainsKey("/Perms"))
            throw Refuse("This PDF is restricted by its author, so it cannot be signed here.");
        if (SignatureDictionaries(document).Any())
            throw Refuse("This PDF is already signed. Signing it again here would break the existing signature.");
        if (document.Internals.Catalog.Elements.GetDictionary("/AcroForm") is { } form)
        {
            if (form.Elements.ContainsKey("/XFA"))
                throw Refuse("This is an XFA form, which this app does not support. Print it to PDF first, then sign that copy.");
            var fields = form.Elements.GetArray("/Fields");
            for (var i = 0; i < (fields?.Elements.Count ?? 0); i++)
                if (fields!.Elements.GetDictionary(i)?.Elements.GetString("/T") == FieldName)
                    throw Refuse("This PDF already has an empty signature field, which this app cannot fill yet.");
        }
        return document;

        SigningException Refuse(string message)
        {
            document.Dispose();
            return new SigningException(message);
        }
    }

    static bool IsPasswordProblem(Exception e) =>
        e.Message.Contains("password", StringComparison.OrdinalIgnoreCase);

    static IEnumerable<PdfDictionary> SignatureDictionaries(PdfDocument document) =>
        document.Internals.GetAllObjects().OfType<PdfDictionary>().Where(d => d.Elements.ContainsKey("/ByteRange"));

    /// <summary>Converts the box from "as displayed" to PDF page coordinates (origin bottom left, before rotation).</summary>
    static XRect ToPageRectangle(PdfPage page, int rotation, SignatureBox box)
    {
        var media = page.Elements.GetRectangle("/MediaBox");
        var crop = page.Elements.ContainsKey("/CropBox") ? page.Elements.GetRectangle("/CropBox") : media;
        double left = Math.Max(crop.X1, media.X1), right = Math.Min(crop.X2, media.X2);
        double bottom = Math.Max(crop.Y1, media.Y1), top = Math.Min(crop.Y2, media.Y2);
        if (right <= left || top <= bottom)
            (left, right, bottom, top) = (media.X1, media.X2, media.Y1, media.Y2);

        (double X, double Y) Map(double x, double y) => rotation switch
        {
            90 => (y, x),
            180 => (1 - x, y),
            270 => (1 - y, 1 - x),
            _ => (x, 1 - y),
        };
        var a = Map(box.X, box.Y);
        var b = Map(box.X + box.Width, box.Y + box.Height);
        return new XRect(
            new XPoint(left + Math.Min(a.X, b.X) * (right - left), bottom + Math.Min(a.Y, b.Y) * (top - bottom)),
            new XPoint(left + Math.Max(a.X, b.X) * (right - left), bottom + Math.Max(a.Y, b.Y) * (top - bottom)));
    }

    sealed class CertificateSigner(X509Certificate2 certificate, RSA key, DateTimeOffset signedAt) : IDigitalSigner
    {
        public string CertificateName => Certificates.NameOf(certificate);

        // Fixed, generous space. Measuring by signing twice could make the token ask for the PIN twice.
        public Task<int> GetSignatureSizeAsync() => Task.FromResult(16 * 1024);

        public Task<byte[]> GetSignatureAsync(Stream stream)
        {
            var content = new byte[stream.Length];
            stream.Position = 0;
            stream.ReadExactly(content);

            var cms = new SignedCms(new ContentInfo(content), detached: true);
            var signer = new CmsSigner(SubjectIdentifierType.IssuerAndSerialNumber, certificate, key)
            {
                DigestAlgorithm = new Oid("2.16.840.1.101.3.4.2.1"), // SHA-256
                IncludeOption = X509IncludeOption.ExcludeRoot,
            };
            signer.SignedAttributes.Add(new Pkcs9SigningTime(signedAt.UtcDateTime));
            cms.ComputeSignature(signer, silent: false); // not silent: the driver must be able to ask for the PIN
            return Task.FromResult(cms.Encode());
        }
    }

    sealed class Appearance(string name, DateTimeOffset signedAt, int rotation) : IAnnotationAppearanceHandler
    {
        public void DrawAppearance(XGraphics gfx, XRect rect)
        {
            double width = rect.Width, height = rect.Height;
            // Turn the drawing so it reads upright on a page that is displayed rotated.
            switch (rotation)
            {
                case 90: gfx.TranslateTransform(0, height); gfx.RotateTransform(-90); break;
                case 180: gfx.TranslateTransform(width, height); gfx.RotateTransform(180); break;
                case 270: gfx.TranslateTransform(width, 0); gfx.RotateTransform(90); break;
            }
            if (rotation is 90 or 270) (width, height) = (height, width);

            // Same arrangement as Adobe: large name on the left, details on the right. One above the other in narrow boxes.
            var offset = signedAt.ToString("zzz").Replace(':', '\''); // Adobe writes +05'30'
            var date = $"{signedAt:yyyy.MM.dd HH:mm:ss} {offset}'";
            string[] details = [$"Digitally signed by {name}", $"Date: {date}"];
            if (width >= 1.5 * height)
            {
                var half = width / 2;
                Draw(gfx, [name], 0, 0, half, height, 28);
                Draw(gfx, details, half, 0, half, height, 12);
            }
            else
            {
                Draw(gfx, [name], 0, 0, width, height / 2, 28);
                Draw(gfx, details, 0, height / 2, width, height / 2, 12);
            }
        }

        /// <summary>Writes the text as large as the area allows, centred vertically.</summary>
        static void Draw(XGraphics gfx, string[] text, double x, double y, double width, double height, double largest)
        {
            var pad = Math.Min(3, Math.Min(width, height) * 0.04);
            var (font, lines) = Fit(gfx, text, width - 2 * pad, height - 2 * pad, largest);
            var lineHeight = font.Size * LineSpacing;
            y += (height - lines.Count * lineHeight) / 2;
            foreach (var line in lines)
            {
                gfx.DrawString(line, font, XBrushes.Black, new XRect(x + pad, y, width - 2 * pad, lineHeight), XStringFormats.CenterLeft);
                y += lineHeight;
            }
        }

        const double LineSpacing = 1.15;

        static (XFont Font, List<string> Lines) Fit(XGraphics gfx, string[] text, double width, double height, double largest)
        {
            for (var size = largest; ; size -= 0.25)
            {
                var font = new XFont(EmbeddedFont.Family, size);
                var lines = text.SelectMany(t => Wrap(gfx, font, t, width)).ToList();
                var fits = lines.Count * size * LineSpacing <= height
                           && lines.All(l => gfx.MeasureString(l, font).Width <= width);
                if (fits || size <= 2) return (font, lines);
            }
        }

        static IEnumerable<string> Wrap(XGraphics gfx, XFont font, string text, double width)
        {
            var line = "";
            foreach (var word in text.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                var next = line.Length == 0 ? word : line + " " + word;
                if (line.Length > 0 && gfx.MeasureString(next, font).Width > width)
                {
                    yield return line;
                    next = word;
                }
                line = next;
            }
            yield return line;
        }
    }

    /// <summary>One bundled font, so signatures look the same on every PC.</summary>
    sealed class EmbeddedFont : IFontResolver
    {
        public const string Family = "Signature";
        public FontResolverInfo ResolveTypeface(string family, bool bold, bool italic) => new(Family);
        public byte[] GetFont(string face)
        {
            using var stream = typeof(EmbeddedFont).Assembly.GetManifestResourceStream("SignatureFont.ttf")!;
            using var copy = new MemoryStream();
            stream.CopyTo(copy);
            return copy.ToArray();
        }
    }
}
