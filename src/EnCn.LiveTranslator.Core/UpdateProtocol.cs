using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace EnCn.LiveTranslator.App;

internal sealed record ReleaseDelta(string From, string To, string Index, string Hash, long Size, string Notes);
internal sealed record UpdateEnvelope(string Payload, string Signature);
internal sealed record DeltaFile(string Path, string? Old, string? New, long Length);

internal static class UpdateProtocol
{
    internal const string Key = "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAETswn5Z9dA8cREAP5IDk2vRDqU0FMHU3Se7I5PuVInZ7cbTuUIBi/FY2N94210wCVv0k5bMlpLOH+xEPYsqNRAA==";
    internal const string Checksums = "diagnostics/SHA256SUMS.txt";
    internal const string Ownership = "diagnostics/current-owned-files.json";
    internal static string Hash(string path)
    {
        using var input = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(input)).ToLowerInvariant();
    }

    internal static ReleaseDelta Read(byte[] json, string current)
    {
        var envelope = JsonSerializer.Deserialize<UpdateEnvelope>(json)!;
        using var key = ECDsa.Create();
        key.ImportSubjectPublicKeyInfo(Convert.FromBase64String(Key), out _);
        var data = Convert.FromBase64String(envelope.Payload);
        if (!key.VerifyData(data, Convert.FromBase64String(envelope.Signature), HashAlgorithmName.SHA256,
                DSASignatureFormat.Rfc3279DerSequence)) throw new CryptographicException("Invalid TranslatorLAB signature.");
        var delta = JsonSerializer.Deserialize<ReleaseDelta>(data)!;
        if (delta.From != current || Version.Parse(delta.To) <= Version.Parse(current)
            || delta.Size is <= 0 or > 4294967296 || !Regex.IsMatch(delta.Hash, @"\A[a-f0-9]{64}\z"))
            throw new InvalidDataException("Invalid release or version.");
        return delta;
    }

    internal static string Safe(string root, string relative)
    {
        var parts = relative.Split('/');
        if (parts.Any(x => x.Length == 0 || x.TrimEnd(' ','.') != x || x.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            || parts[0].Equals("Library", StringComparison.OrdinalIgnoreCase) || parts[0].StartsWith('.'))
            throw new InvalidDataException("Invalid package path.");
        var path = Path.GetFullPath(root);
        foreach (var part in parts.Prepend(""))
        {
            path = Path.Combine(path, part);
            try
            {
                if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("Linked package path.");
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
        return path;
    }
}
