using System.Security.Cryptography.X509Certificates;

namespace DscSigner;

public static class Certificates
{
    /// <summary>
    /// Signing certificates in the Windows personal store. The token driver puts the DSC there when it is plugged in.
    /// </summary>
    public static IReadOnlyList<X509Certificate2> FromWindowsStore()
    {
        using var store = new X509Store(StoreName.My, StoreLocation.CurrentUser);
        store.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly);
        return store.Certificates.Where(CanSign).OrderByDescending(IsInDate).ThenBy(NameOf).ToList();
    }

    public static string NameOf(X509Certificate2 certificate)
    {
        var name = certificate.GetNameInfo(X509NameType.SimpleName, forIssuer: false);
        return string.IsNullOrWhiteSpace(name) ? "Unnamed certificate" : name;
    }

    public static bool IsInDate(X509Certificate2 certificate) =>
        DateTime.Now >= certificate.NotBefore && DateTime.Now <= certificate.NotAfter;

    /// <summary>Leaves out the separate encryption certificate that many DSC tokens also hold.</summary>
    public static bool CanSign(X509Certificate2 certificate)
    {
        if (!certificate.HasPrivateKey || certificate.PublicKey.Oid.Value != "1.2.840.113549.1.1.1") return false; // RSA only
        var usage = certificate.Extensions.OfType<X509KeyUsageExtension>().FirstOrDefault();
        return usage is null || (usage.KeyUsages & (X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.NonRepudiation)) != 0;
    }
}
