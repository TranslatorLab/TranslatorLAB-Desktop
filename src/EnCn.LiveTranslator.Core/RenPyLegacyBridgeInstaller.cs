using System.IO.Compression;
using System.Text;

namespace EnCn.LiveTranslator.App;

/// <summary>Uses the pre-script .rpe entry point shipped by legacy Ren'Py engines.</summary>
internal static class RenPyLegacyBridgeInstaller
{
    internal const string FileName = "zz_en_cn_live_translator_bridge.rpe";
    internal const string EnvironmentKey = "EN_CN_LT_LEGACY_BRIDGE_DIRECTORY";
    private static readonly byte[] Payload = CreatePayload();

    internal static void Prepare(string gameDirectory, bool install)
    {
        var path = Path.Combine(gameDirectory, FileName);
        // This fixed, inert extension contains no paths, credentials or player state.
        // An unrecognised same-name file is never adopted or overwritten.
        if (Path.Exists(path))
        {
            var attributes = File.GetAttributes(path);
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0
                || new FileInfo(path).Length != Payload.Length
                || !File.ReadAllBytes(path).AsSpan().SequenceEqual(Payload))
                throw new IOException("旧版 Ren'Py 文字桥的文件名已被其他文件占用，未覆盖：" + path);
            return;
        }
        if (!install) return;

        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                stream.Write(Payload);
            File.Move(temporary, path, overwrite: false);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    private static byte[] CreatePayload()
    {
        using var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            var entry = archive.CreateEntry("autorun.py", CompressionLevel.NoCompression);
            entry.LastWriteTime = new DateTimeOffset(2026, 9, 21, 0, 0, 0, TimeSpan.Zero);
            using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
            writer.Write(Autorun.Replace("\r\n", "\n", StringComparison.Ordinal));
        }
        return stream.ToArray();
    }

    // Executed before Ren'Py indexes the script files, including on an engine reload.
    // Direct launches have no session environment and leave searchpath unchanged.
    private const string Autorun = """
        # EN-CN Live Translator legacy bridge loader v1. Python 2.7/3 compatible.
        import os
        import sys
        import renpy

        def _lt_legacy_bridge_path():
            value = os.environ.get("EN_CN_LT_LEGACY_BRIDGE_DIRECTORY", "")
            try:
                port = int(os.environ.get("EN_CN_LT_PORT", ""))
            except ValueError:
                return
            if not value or not 1 <= port <= 65535:
                return
            if sys.version_info[0] < 3 and isinstance(value, str):
                value = value.decode(sys.getfilesystemencoding() or "utf-8")
            if not os.path.isabs(value) or not os.path.isfile(os.path.join(value, "bridge.rpy")):
                raise RuntimeError("Live Translator: external legacy bridge is missing.")
            value = os.path.normpath(value)
            if value not in renpy.config.searchpath:
                # append: game/common retain ownership of their original assets.
                renpy.config.searchpath.append(value)

        _lt_legacy_bridge_path()
        """;
}
