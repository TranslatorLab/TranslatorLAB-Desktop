using System.Security.Cryptography;
using System.Text;

namespace TranslatorLab.App;

internal static class ResourceSignatures
{
    // Legacy trust is confined to the three published data catalogs.
    private const string LegacyKey = "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAETswn5Z9dA8cREAP5IDk2vRDqU0FMHU3Se7I5PuVInZ7cbTuUIBi/FY2N94210wCVv0k5bMlpLOH+xEPYsqNRAA==";

    internal static void Verify(string catalog, byte[] payload, string signature)
    {
        if (catalog is not ("languages" or "glossary" or "models"))
            throw new ArgumentException("Unknown resource catalog.", nameof(catalog));
        var prefix = Encoding.ASCII.GetBytes($"TranslatorLAB {catalog} v1\n");
        var message = prefix.Concat(payload).ToArray();
        var der = Convert.FromBase64String(signature);
        using var key = ECDsa.Create();
        foreach (var encoded in new[] { UpdateProtocol.Key, LegacyKey })
        {
            key.ImportSubjectPublicKeyInfo(Convert.FromBase64String(encoded), out _);
            if (key.VerifyData(message, der, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence))
                return;
        }
        throw new CryptographicException("Invalid resource catalog signature.");
    }
}
