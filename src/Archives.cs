using System.IO.Compression;
using SharpCompress.Readers;
using SharpCompress.Readers.Rar;

namespace DscSigner;

/// <summary>Reads the PDFs inside a ZIP or RAR file. They stay in memory; nothing is unpacked to disk.</summary>
static class Archives
{
    // Far above any real batch. A tiny archive can be made to unpack to an endless amount of data.
    const long LargestTotal = 1L << 30;

    public static bool IsArchive(string path) => Path.GetExtension(path).ToLowerInvariant() is ".zip" or ".rar";

    public static List<(string Name, byte[] Content)> ReadPdfs(string path)
    {
        var pdfs = new List<(string Name, byte[] Content)>();
        long total = 0;
        using var file = File.OpenRead(path);
        try
        {
            // Go by the content: files are sometimes given the wrong ending.
            if (file.ReadByte() == 'R')
            {
                file.Position = 0;
                using var reader = RarReader.Open(file, new ReaderOptions());
                while (reader.MoveToNextEntry())
                {
                    if (reader.Entry.IsDirectory || !IsPdf(reader.Entry.Key)) continue;
                    if (reader.Entry.IsEncrypted) throw Locked();
                    using var entry = reader.OpenEntryStream();
                    Add(reader.Entry.Key!, entry);
                }
            }
            else
            {
                file.Position = 0;
                using var zip = new ZipArchive(file, ZipArchiveMode.Read);
                foreach (var item in zip.Entries.Where(e => IsPdf(e.FullName)))
                {
                    if (item.IsEncrypted) throw Locked();
                    using var entry = item.Open();
                    Add(item.FullName, entry);
                }
            }
        }
        catch (Exception e) when (e is not SigningException)
        {
            if (e.Message.Contains("password", StringComparison.OrdinalIgnoreCase) || e.Message.Contains("encrypt", StringComparison.OrdinalIgnoreCase)) throw Locked();
            throw new SigningException("This ZIP or RAR file could not be read. It may be damaged, or only one part of a split archive.", e);
        }
        if (pdfs.Count == 0) throw new SigningException("There are no PDFs in this ZIP or RAR file.");
        return [.. pdfs.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase)];

        void Add(string name, Stream content)
        {
            using var copy = new MemoryStream();
            var buffer = new byte[81920];
            for (int read; (read = content.Read(buffer)) > 0;)
            {
                if ((total += read) > LargestTotal) throw new SigningException("This ZIP or RAR file is too large. Extract it and open the PDFs in smaller batches.");
                copy.Write(buffer, 0, read);
            }
            pdfs.Add((FileName(name), copy.ToArray()));
        }
    }

    static SigningException Locked() => new("This ZIP or RAR file has a password. Extract it first, then open the PDFs or their folder.");

    // Archives use either kind of slash. Only the name itself is used, so an entry can never point to another folder.
    static string FileName(string name) => name[(name.LastIndexOfAny(['/', '\\']) + 1)..];

    // macOS adds hidden "._" companions that are not real PDFs.
    static bool IsPdf(string? name) => name is not null && name.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase) && !FileName(name).StartsWith("._");
}
