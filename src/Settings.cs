namespace DscSigner;

/// <summary>Remembers which certificate was used last (its public fingerprint, nothing secret).</summary>
public sealed class Settings(string file)
{
    public static Settings ForThisUser() => new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "DSC Signer", "certificate.txt"));

    public string? Certificate
    {
        get
        {
            try { return File.ReadAllText(file).Trim(); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
        }
        set
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                File.WriteAllText(file, value);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // only a convenience
        }
    }
}
