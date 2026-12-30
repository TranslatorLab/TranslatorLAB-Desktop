using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace TranslatorLab.App;

internal sealed record Install(string Root, string Version, bool Pending, Dictionary<string,string> Hashes);

internal static partial class Migration
{
    // Old trust is confined to exact, already published installation indexes.
    // It is never used to approve the new payload, a feed or a recovery plan.
    private const string InstallLegacySpki = "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAETswn5Z9dA8cREAP5IDk2vRDqU0FMHU3Se7I5PuVInZ7cbTuUIBi/FY2N94210wCVv0k5bMlpLOH+xEPYsqNRAA==";
    private const string InstallMapPin = MapPin170;
    private const string InstallSigName = "diagnostics/release.sig";
    private static readonly Dictionary<string,string> InstallVersions = new(StringComparer.Ordinal)
    {
        // 1.4.131 used the old executable names. 1.4.133 was never a public baseline.
        ["4be297e6cffd9428741b5ddc2c2b6106e0061a184711ca3454cc88048c0b8943"] = "1.4.131",
        ["1345390558d58e858e95400faaf4c0da4ec26eb2b6ab1e9866e605988f7a254b"] = "1.4.132",
        ["d2274a0b58640f8853235c0857961a65d5a73599dac7334bbb1d5feb1cfa80db"] = "1.4.134",
        ["e0360fa418742fdca1aca3b34a2267d45f406e41242c15c570150f51f367c637"] = "1.4.135",
        ["556486abbf5fa2508d9e743067390456720ea6331d64a275cbf020188bcd8ae0"] = "1.4.136",
        ["2b9de23d9cfe0cc359c32f7b90fcc8e2e35dbe8c2fa02b78e5665dc60ef02ef2"] = "1.4.137",
        ["cc05c8210d290ca591427bcf7256768e9d7315524e2161a9a46d30b8bded7f90"] = "1.4.138",
        ["2a721d76120be39fda23a7ca328a54f1c7ff9b5bad4e9e5a297a8bd6e1a9ad3f"] = "1.4.139",
        ["3586b4ae2834f22c2d3e47257c6882782fd2487b78a3d1980710d852b6310e77"] = "1.4.140",
        ["c8718388220a28cccc1dd18238e877392406e3dc910941ae12343d9ca2951154"] = "1.4.141",
        ["7952c3bd142aa5f9ea31a1b263aa5e4c0d079d1c92518ec7fddd9db29f5fef8d"] = "1.4.142",
        ["11bf7f92a7216363d03eaf75b6189301aa4b4b521f65e9c6272e720f8c0937c2"] = "1.4.143",
        ["faec7f571ebd79824aa325d8aae60763257e4c43434ddb1d60a63de3b8689fb4"] = "1.4.144",
        ["c909aeee77a1bbef22ec89fec54778bef722a8ac2ad5ad4b55235b1c0131ac41"] = "1.4.145",
        ["59fde1453168f66234e1076aabc4e5ed87919be497bc6d17635d1977ab03e43b"] = "1.4.146",
        ["1099e232a79540ff614aefc527691bacdae7c9297099249a0cb2d84a91a8341d"] = "1.4.147",
        ["3c5381c9b6fe1df141cdefc43c0ec8bbdb35174190874fd6b18a7f4e00716082"] = "1.4.148",
        ["30e409487c483a1d07b421b28a9426aeccc7f02f630a9e9ec73a1dcac76c53ae"] = "1.4.149",
        ["84bb86d0ac8d89d39d1b2401a3bffbea4a2af74c41cbc0992f7daa3851b83e82"] = "1.4.150",
        ["29c90521d02f03d9e331bc68245f6efbc6c7190f5eec87e90f15d05d5baa18ab"] = "1.4.151",
        ["082452e56cf565712a20833588813aceed8e57e54f232720877486aa538c9284"] = "1.4.152",
        ["975d4adbb7be7a1fc0f96591bb5d5fe474165ea8b8a3427549cf0a7fa65e0ef7"] = "1.4.153",
        ["a35b6e944e0dc15df4aaf487f815e60aa8e80bfda2ee882de341643499b0c9f0"] = "1.4.154",
        ["a922a23e325244e40276b849af789bcbb0485c9b3e634f1db6ce352a23c3b4f4"] = "1.4.155",
        ["504613c34cd760ec3815fb4f6cddc1c1618543f2d34cbb6d0bd4e09ec2f13627"] = "1.4.156",
        ["dd272e2572cace17126745487ba9396d0420c004a4bb12cef7a62fd0e4ec104e"] = "1.4.157",
        ["e9ab3f59e1a1630155e89c5c22f8525f48c0cac0e7c9e29cea5a1d934255b89a"] = "1.4.158",
        ["50ede87cbde24222388f56056f05c67ec0049ee81052a0eacdf91611a48c0039"] = "1.4.159",
        ["d79c9c60a59f24f1e4784916627d80c684d610ab5fc76fb039c81249dfbffb67"] = "1.4.160",
        ["4a9c97dd7dd82f40980be7d624e068d1c65ffafa9c3c4277b79f44bc42b1ac7b"] = "1.4.161",
        ["8de8b718265834c9f1a085d368f1e371fd1dc7343ba00106228ac9a7cc3f056a"] = "1.4.162",
        ["c25a2c06370dccbfe3d2a6905289dc65727e9ee8309d0aba27051d02102ca298"] = "1.4.163",
        ["5f536e95265c93ce712c3e1fc994c41c3ab54c315b05e5454dffc76ea29585ea"] = "1.4.164",
        ["418b906dbb610ec5670baca98d97a51cca32e553c3eeca4576a8807ca933912a"] = "1.4.165",
        ["dfdeec35a856c4a3119e4e195ea5df9e9676361032a2c50e81da0527f939fb17"] = "1.4.166",
        ["8f4acbbba64e5cd73e0d1b281bb14da48395726552e6bd39710967d7ebd618bb"] = "1.4.167",
        ["73a10c16fd6a01e46b4370c6dd034b90de379b8f0987ff7144992aba83308a29"] = "1.4.168",
        ["e73cf22eb000d161d2fdc9d05edd02fc0672b3501e1a6dea6245f5ea071c986e"] = "1.4.169",
        ["2543521ce51a45a7b694a004981144d5f5888688a9f388d9d4a5687a70261eea"] = "1.4.170",
    };

    private static InvalidDataException InstallPathError() => new(Text(
        "请选择本地磁盘上的 TranslatorLAB 安装文件夹或主程序。不能使用磁盘根目录、网络路径或链接。",
        "請選擇本機磁碟上的 TranslatorLAB 安裝資料夾或主程式。不能使用磁碟根目錄、網路路徑或連結。",
        "Select the local TranslatorLAB folder or application. Drive roots, network paths and links are not supported."));

    private static InvalidDataException InstallVersionError() => new(Text(
        "无法确认此版本。请选择官方标准版 1.4.131、1.4.132、1.4.134 至 1.4.169，或已升级的 1.4.170。不会降级或覆盖其他版本。",
        "無法確認此版本。請選擇官方標準版 1.4.131、1.4.132、1.4.134 至 1.4.169，或已升級的 1.4.170。不會降級或覆寫其他版本。",
        "Choose an official standard release (1.4.131, 1.4.132 or 1.4.134–1.4.170). Other installations will not be overwritten or downgraded."));

    private static InvalidDataException InstallDamaged() => new(Text(
        "软件清单、签名或主程序与官方版本不符。请确认所选目录包含完整的原版软件。",
        "軟體清單、簽章或主程式與官方版本不符。請確認所選目錄包含完整的原版軟體。",
        "The file list, signature or application does not match the official release. Select an intact installation."));

    // Refuse network and device paths before asking the filesystem about any file.
    // Walk from the drive down so an ancestor junction is never followed.
    private static string InstallLocalPath(string path)
    {
        path = path.Replace('/', '\\');
        if (path.Length <= 3 || !char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] != '\\'
            || path.Contains(@"\\") || new DriveInfo(path[..3]).DriveType is not
                (DriveType.Fixed or DriveType.Removable or DriveType.Ram))
            throw InstallPathError();
        path = Path.TrimEndingDirectorySeparator(path);
        string cursor = path[..3];
        foreach (var part in path[3..].Split('\\'))
        {
            if (part.Length == 0 || part[^1] is '.' or ' ' || part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                throw InstallPathError();
            cursor = Path.Combine(cursor, part);
            if ((File.GetAttributes(cursor) & FileAttributes.ReparsePoint) != 0)
                throw InstallPathError();
        }
        return Path.GetFullPath(cursor);
    }

    private static string InstallRootFor(string path)
    {
        string full = InstallLocalPath(path);
        bool directory = Directory.Exists(full);
        if (!directory)
        {
            string file = Path.GetFileName(full);
            if (file.Equals("EnCn.LiveTranslator.exe", StringComparison.OrdinalIgnoreCase)) file = "TranslatorLAB.exe";
            if (file.Equals("EnCn.LiveTranslator.App.exe", StringComparison.OrdinalIgnoreCase)) file = "TranslatorLab.App.exe";
            if (!file.Equals("TranslatorLAB.exe", StringComparison.OrdinalIgnoreCase) &&
                !file.Equals("TranslatorLab.App.exe", StringComparison.OrdinalIgnoreCase))
                throw InstallPathError();
            full = Path.GetDirectoryName(full) ?? throw InstallPathError();
            if (file.Equals("TranslatorLab.App.exe", StringComparison.OrdinalIgnoreCase))
            {
                if (!Path.GetFileName(full).Equals("app", StringComparison.OrdinalIgnoreCase))
                    throw InstallPathError();
                full = Path.GetDirectoryName(full) ?? throw InstallPathError();
            }
        }
        else if (Path.GetFileName(full).Equals("app", StringComparison.OrdinalIgnoreCase)
            && !File.Exists(Path.Combine(full, "package-layout.json")))
            full = Path.GetDirectoryName(full) ?? throw InstallPathError();
        if (full.Length <= 3) throw InstallPathError();
        return full;
    }

    private static byte[] InstallRead(string root, string name, int maximum)
    {
        using var stream = File.OpenRead(UpdateProtocol.Safe(root, name));
        if (stream.Length < 1 || stream.Length > maximum) throw InstallDamaged();
        byte[] data = new byte[(int)stream.Length];
        stream.ReadExactly(data);
        return data;
    }

    private static string InstallDigest(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static Install? InstallPending(string root)
    {
        const string marker = "diagnostics/update.pending";
        try { _ = File.GetAttributes(UpdateProtocol.Safe(root, marker)); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }

        try
        {
            string folder = Encoding.ASCII.GetString(InstallRead(root, marker, 64));
            if (folder.Length == 40 && folder.StartsWith(".update-", StringComparison.Ordinal)
                && Guid.TryParseExact(folder[8..], "N", out _))
            {
                string work = Path.Combine(root, folder);
                var journal = new FileInfo(UpdateProtocol.Safe(work, "journal.json"));
                if (journal.Length is > 0 and <= 8 * 1024 * 1024 &&
                    InstallDigest(InstallRead(work, "repair.json", 4 * 1024 * 1024)) == InstallMapPin)
                    return new Install(root, "", true, new(StringComparer.OrdinalIgnoreCase));
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException) { }
        throw new InvalidDataException(Text(
            "检测到未完成的其他更新。请先使用对应版本的恢复工具完成恢复。",
            "偵測到未完成的其他更新。請先使用對應版本的復原工具完成復原。",
            "A different or incomplete update is pending. Recover it with the matching updater first."));
    }

    internal static Install Inspect(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) throw InstallPathError();
        string root;
        try { root = InstallRootFor(path); }
        catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException or NotSupportedException)
        { throw InstallPathError(); }
        try
        {
            var pending = InstallPending(root);
            if (pending != null) return pending;
            var raw = InstallRead(root, UpdateProtocol.Checksums, 8 * 1024 * 1024);
            string digest = InstallDigest(raw);
            if (!InstallVersions.TryGetValue(digest, out string? version)) throw InstallVersionError();

            var sig = InstallRead(root, InstallSigName, 128);
            byte[] suffix = Encoding.ASCII.GetBytes(InstallDigest(sig) + "  " + InstallSigName + "\n");
            if (!raw.AsSpan().EndsWith(suffix)) throw InstallDamaged();
            using var publicKey = ECDsa.Create();
            publicKey.ImportSubjectPublicKeyInfo(Convert.FromBase64String(
                version == "1.4.170" ? UpdateProtocol.Key : InstallLegacySpki), out _);
            byte[] domain = "TranslatorLAB release v1\n"u8.ToArray();
            var signed = new byte[domain.Length + raw.Length - suffix.Length];
            domain.CopyTo(signed, 0);
            raw.AsSpan(0, raw.Length - suffix.Length).CopyTo(signed.AsSpan(domain.Length));
            if (!publicKey.VerifyData(signed, sig, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence))
                throw InstallDamaged();

            // At this point the exact index (including each relative path) is pinned and authenticated.
            var hashes = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase)
            {
                [UpdateProtocol.Checksums] = digest
            };
            foreach (string line in new UTF8Encoding(false, true).GetString(raw).Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                if (line.Length < 67 || line[64] != ' ' || line[65] != ' ' || !hashes.TryAdd(line[66..], line[..64]))
                    throw InstallDamaged();
            }
            byte[] layout = InstallRead(root, "package-layout.json", 64 * 1024);
            if (InstallDigest(layout) != hashes["package-layout.json"]) throw InstallDamaged();
            using var doc = JsonDocument.Parse(layout);
            var meta = doc.RootElement;
            bool legacy = version == "1.4.131";
            string prefix = legacy ? "EnCn.LiveTranslator" : "TranslatorLab";
            if (meta.GetProperty("schemaVersion").GetInt32() != 1 ||
                meta.GetProperty("product").GetString() != (legacy ? "EN-CN Live Translator" : "TranslatorLAB") ||
                meta.GetProperty("version").GetString() != version ||
                meta.GetProperty("layout").GetString() != "app-resources" ||
                meta.GetProperty("distribution").GetString() != "standard" ||
                meta.GetProperty("entryPoint").GetString() != (legacy ? "EnCn.LiveTranslator.exe" : "TranslatorLAB.exe") ||
                meta.GetProperty("application").GetString() != "app/" + prefix + ".App.exe" ||
                meta.GetProperty("containsPrivateDlss5Runtime").GetBoolean() ||
                meta.GetProperty("containsPrivateAzureCliBundle").GetBoolean())
                throw InstallVersionError();

            foreach (var name in new[] { legacy ? "EnCn.LiveTranslator.exe" : "TranslatorLAB.exe", "app/" + prefix + ".App.exe",
                                         "app/" + prefix + ".App.dll", "app/" + prefix + ".Core.dll", "update-url.txt" })
                if (UpdateProtocol.Hash(UpdateProtocol.Safe(root, name)) != hashes[name]) throw InstallDamaged();
            return new Install(root, version, false, hashes);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or CryptographicException
            or JsonException or KeyNotFoundException or InvalidOperationException or ArgumentException)
        { throw InstallDamaged(); }
    }

    // Read the static local target in a Shell Link's LinkInfo. Never bind to
    // the shell object, resolve network shares, expand arguments or run a link.
    private static string? InstallLinkTarget(string link)
    {
        using var input = File.OpenRead(InstallLocalPath(link));
        if (input.Length < 80 || input.Length > 1024 * 1024) return null;
        using var reader = new BinaryReader(input);
        if (reader.ReadUInt32() != 76 || new Guid(reader.ReadBytes(16)) !=
            new Guid("00021401-0000-0000-c000-000000000046")) return null;
        uint flags = reader.ReadUInt32();
        if ((flags & 2) == 0) return null;
        input.Position = 76;
        if ((flags & 1) != 0) input.Seek(reader.ReadUInt16(), SeekOrigin.Current);
        long start = input.Position;
        uint size = reader.ReadUInt32();
        uint header = reader.ReadUInt32();
        uint type = reader.ReadUInt32();
        if (start + size > input.Length || header < 28 || header > size || (type & 3) != 1) return null;
        input.Position = start + 16;
        uint offset = reader.ReadUInt32();
        bool unicode = false;
        if (header >= 36)
        {
            input.Position = start + 28;
            uint wide = reader.ReadUInt32();
            if (wide > 0) { offset = wide; unicode = true; }
        }
        if (offset < header || offset >= size) return null;
        input.Position = start + offset;
        byte[] path = reader.ReadBytes((int)Math.Min(size - offset, 65536u));
        for (int i = 0; i < path.Length; i += unicode ? 2 : 1)
        {
            if (path[i] != 0 || (unicode && (i+1 == path.Length || path[i+1] != 0))) continue;
            Encoding encoding = unicode ? Encoding.Unicode : CodePagesEncodingProvider.Instance.GetEncoding(0) ?? Encoding.ASCII;
            string target = encoding.GetString(path, 0, i);
            if (target.Length < 4 || !char.IsAsciiLetter(target[0]) || target[1] != ':' || target[2] != '\\')
                return null;
            return Path.GetFileName(target).ToLowerInvariant() is "translatorlab.exe" or "translatorlab.app.exe" or "encn.livetranslator.exe" or "encn.livetranslator.app.exe"
                ? target : null;
        }
        return null;
    }

    private static bool InstallDiscoveryFailure(Exception e) => e is IOException or UnauthorizedAccessException
        or ArgumentException or NotSupportedException or InvalidDataException or System.Security.SecurityException;

    internal static string? Suggest(string? initial)
    {
        if (!string.IsNullOrWhiteSpace(initial))
        {
            try { return Inspect(initial).Root; }
            catch (Exception e) when (InstallDiscoveryFailure(e)) { return null; }
        }

        var choices = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var inspected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(string? candidate)
        {
            if (string.IsNullOrWhiteSpace(candidate) || !inspected.Add(candidate)) return;
            try { choices.Add(Inspect(candidate).Root); }
            catch (Exception e) when (InstallDiscoveryFailure(e)) { }
        }
        Add(AppContext.BaseDirectory);
        var options = new EnumerationOptions
        {
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System,
            RecurseSubdirectories = false
        };
        void CheckLinks(string folder, bool menu)
        {
            if (string.IsNullOrEmpty(folder) || choices.Count > 1) return;
            try
            {
                string local = InstallLocalPath(folder);
                foreach (var file in Directory.EnumerateFiles(local, "*.lnk", options))
                {
                    if (choices.Count > 1) return;
                    if (!InstallRelatedName(Path.GetFileName(file))) continue;
                    try { Add(InstallLinkTarget(file)); }
                    catch (Exception e) when (InstallDiscoveryFailure(e)) { }
                }
                if (menu)
                    foreach (var child in Directory.EnumerateDirectories(local, "*", options))
                        if (InstallRelatedName(Path.GetFileName(child))) CheckLinks(child, false);
            }
            catch (Exception e) when (InstallDiscoveryFailure(e)) { }
        }

        foreach (var folder in new[] { Environment.SpecialFolder.DesktopDirectory, Environment.SpecialFolder.CommonDesktopDirectory,
                                       Environment.SpecialFolder.Programs, Environment.SpecialFolder.CommonPrograms })
            CheckLinks(Environment.GetFolderPath(folder, Environment.SpecialFolderOption.DoNotVerify),
                       folder is Environment.SpecialFolder.Programs or Environment.SpecialFolder.CommonPrograms);
        string roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData, Environment.SpecialFolderOption.DoNotVerify);
        if (!string.IsNullOrEmpty(roaming))
            CheckLinks(Path.Combine(roaming, @"Microsoft\Internet Explorer\Quick Launch\User Pinned\TaskBar"), false);
        return choices.Count == 1 ? choices.First() : null;
    }

    private static bool InstallRelatedName(string name) =>
        name.Contains("TranslatorLab", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("Live Translator", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("边玩边译", StringComparison.Ordinal) || name.Contains("邊玩邊譯", StringComparison.Ordinal) ||
        name.Contains("翻译器", StringComparison.Ordinal) || name.Contains("翻譯器", StringComparison.Ordinal);
}
