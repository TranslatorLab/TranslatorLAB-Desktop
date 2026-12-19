using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;

namespace TranslatorLab.App;

/// <summary>Optional community runtime. The desktop package supplies the bridge and GPU transport.</summary>
internal static class Dlss5Installer
{
    internal const string Source = "https://github.com/Merserk/dlss5-visual-enhancer/releases/download/v7.0/DLSS.5.Visual.Enhancer.v7.0.zip";
    internal const long ArchiveBytes = 543166673;
    private const string Digest = "995A3C8EC73CAC1DCE8B329279B2EC66F4B9F52048B7D119DCB46C6B7E0914CB";
    private const int FileCount = 476;
    private const long ExtractedBytes = 864356984;
    private const string Python = "bin/python-3.13.15-embed-amd64/";
    private const string Packages = Python + "Lib/site-packages/";
    private static readonly SemaphoreSlim Gate = new(1, 1);
    // Use the system proxy. Do not forward cookies, credentials or arbitrary redirect locations.
    private static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        { Timeout = TimeSpan.FromSeconds(60) };

    private static readonly HashSet<string> Required = new(StringComparer.Ordinal)
    {
        "LICENSE", "src/__init__.py", "src/core/__init__.py", "src/core/paths.py", "src/core/runtime.py",
        "src/core/jobs.py", "src/core/gpu_detection.py", "src/core/gpu_selection.py",
        "bin/runtime/host/nvngx.dll", "bin/runtime/host/dxgi.dll",
        "bin/runtime/host/LICENSE-NVIDIA-DLSS.txt", "bin/runtime/host/LICENSE-ReShade.txt",
        "bin/runtime/dlss/nvngx_dlss.dll", "bin/runtime/dlss/LICENSE-NVIDIA-DLSS.txt",
        "bin/runtime/dlssnr/renodx-dlss5.addon64", "bin/runtime/dlssnr/nvngx_dlssnr.dll",
        "bin/runtime/dlssnr/LICENSE-RenoDX.txt", "bin/ffmpeg/bin/ffmpeg.exe", "bin/ffmpeg/bin/ffprobe.exe",
        "bin/ffmpeg/LICENSE",
        Python + "python.exe", Python + "pythonw.exe", Python + "python3.dll", Python + "python313.dll",
        Python + "python313.zip", Python + "python313._pth", Python + "python.cat", Python + "LICENSE.txt",
        Python + "vcruntime140.dll", Python + "vcruntime140_1.dll", Python + "libcrypto-3.dll",
        Python + "libffi-8.dll", Python + "libssl-3.dll", Python + "sqlite3.dll", Python + "_asyncio.pyd",
        Python + "_bz2.pyd", Python + "_ctypes.pyd", Python + "_decimal.pyd", Python + "_elementtree.pyd",
        Python + "_hashlib.pyd", Python + "_lzma.pyd", Python + "_multiprocessing.pyd", Python + "_overlapped.pyd",
        Python + "_queue.pyd", Python + "_socket.pyd", Python + "_sqlite3.pyd", Python + "_ssl.pyd",
        Python + "_uuid.pyd", Python + "_wmi.pyd", Python + "_zoneinfo.pyd", Python + "pyexpat.pyd",
        Python + "select.pyd", Python + "unicodedata.pyd", Python + "winsound.pyd",
        Packages + "cv2/cv2.pyd", Packages + "numpy/_core/_multiarray_umath.cp313-win_amd64.pyd",
        Packages + "cv2/LICENSE.txt", Packages + "numpy-2.5.2.dist-info/licenses/LICENSE.txt"
    };

    internal static bool IsInstalled
    {
        get
        {
            try { return HasRuntime(RuntimeRoot()); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException) { return false; }
        }
    }

    private static string RuntimeRoot() => PackagePaths.ResolveResourceDirectory("dlss5");

    private static bool HasRuntime(string root)
    {
        string directory = UpdateProtocol.Safe(root, "runtime");
        return Directory.Exists(directory) && Required.All(name => File.Exists(UpdateProtocol.Safe(directory, name)));
    }

    internal static Task InstallAsync(IProgress<int>? progress, CancellationToken cancellationToken) =>
        InstallAsync(RuntimeRoot(), Client, progress, cancellationToken);

    internal static async Task InstallAsync(string root, HttpClient client, IProgress<int>? progress, CancellationToken token)
    {
        await Gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            token.ThrowIfCancellationRequested();
            progress?.Report(0);
            if (!HasRuntime(root))
            {
                var destination = UpdateProtocol.Safe(root, "runtime");
                if (File.Exists(destination) || (Directory.Exists(destination) && Directory.EnumerateFileSystemEntries(destination).Any()))
                    throw new InvalidOperationException("Existing runtime directory is incomplete. No files were changed.");
                var work = UpdateProtocol.Safe(root, "install-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(work);
                try
                {
                    var archive = UpdateProtocol.Safe(work, "release.zip");
                    var stage = UpdateProtocol.Safe(work, "runtime");
                    await DownloadAsync(client, archive, progress, token).ConfigureAwait(false);
                    await VerifyAndExtractAsync(archive, stage, progress, token).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    // A different process might have won the race. Never replace a populated directory.
                    if (!HasRuntime(root))
                    {
                        if (Directory.Exists(destination)) Directory.Delete(destination, false);
                        Directory.Move(stage, destination);
                    }
                }
                finally
                {
                    if (Directory.Exists(work) && !File.GetAttributes(work).HasFlag(FileAttributes.ReparsePoint))
                        Directory.Delete(work, true);
                }
            }
            await Dlss5RuntimeSupport.Shared.InvalidateAsync().ConfigureAwait(false);
            progress?.Report(100);
        }
        finally { Gate.Release(); }
    }

    private static async Task DownloadAsync(HttpClient client, string archive, IProgress<int>? progress, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromHours(1));
        int last = 0;
        try
        {
            await RangeDownload.Fetch(archive, 0, ArchiveBytes, false,
                (start, end, ct) => SendAsync(client, start, end, ct),
                bytes =>
                {
                    int percent = (int)(bytes * 79 / ArchiveBytes);
                    if (percent > last) progress?.Report(last = percent);
                }, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException error) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException("Runtime download timed out.", error);
        }
    }

    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, long start, long end, CancellationToken token)
    {
        var url = new Uri(Source);
        for (int hops = 0; hops < 4; hops++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.UserAgent.ParseAdd("TranslatorLAB");
            if (start != 0) request.Headers.Range = new RangeHeaderValue(start, end);
            var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            if ((int)response.StatusCode is not (301 or 302 or 303 or 307 or 308))
            {
                if (response.StatusCode != HttpStatusCode.PartialContent || response.Content.Headers.ContentRange?.Length == ArchiveBytes)
                    return response;
                response.Dispose();
                throw new InvalidDataException("Invalid download size.");
            }
            using (response)
            {
                if (response.Headers.Location is not { IsAbsoluteUri: true } next || next.Scheme != "https" ||
                    !next.IsDefaultPort || next.UserInfo != "" || next.Fragment != "" ||
                    next.Host is not ("release-assets.githubusercontent.com" or "objects.githubusercontent.com" or "github-releases.githubusercontent.com"))
                    throw new InvalidDataException("Unexpected release redirect.");
                url = next;
            }
        }
        throw new InvalidDataException("Too many redirects.");
    }

    internal static bool Include(string path)
    {
        if (Required.Contains(path)) return true;
        if (!path.StartsWith(Packages, StringComparison.Ordinal) || path.Contains('\\') || path.Contains(':')) return false;
        var parts = path[Packages.Length..].Split('/');
        if (parts.Length < 2 || parts[0] is not ("numpy" or "numpy.libs" or "cv2" or "numpy-2.5.2.dist-info" or "opencv_python_headless-5.0.0.93.dist-info"))
            return false;
        if (parts.Any(p => p.Length == 0 || p.TrimEnd(' ', '.') != p || p is "__pycache__" or "tests" or "logs" or "cache" or "jobs" or "direct_url.json"))
            return false;
        return Path.GetExtension(parts[^1]) is ".py" or ".pyd" or ".pyi" or ".dll" or ".txt" or ".md" or ".typed" or ".pc" or ".rst" or ".template" or "";
    }

    internal static async Task VerifyAndExtractAsync(string archive, string stage, IProgress<int>? progress, CancellationToken token)
    {
        progress?.Report(80);
        // Keep the same read-only handle from verification through extraction.
        await using var stream = new FileStream(archive, FileMode.Open, FileAccess.Read, FileShare.Read, 131072, true);
        if (stream.Length != ArchiveBytes ||
            Convert.ToHexString(await SHA256.HashDataAsync(stream, token).ConfigureAwait(false)) != Digest)
            throw new InvalidDataException("Runtime SHA-256 verification failed.");
        stream.Position = 0;
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
        var selected = zip.Entries.Where(entry => Include(entry.FullName)).ToArray();
        if (selected.Length != FileCount || selected.Sum(entry => entry.Length) != ExtractedBytes ||
            !Required.IsSubsetOf(selected.Select(entry => entry.FullName)))
            throw new InvalidDataException("Unexpected runtime contents.");
        int last = 85;
        progress?.Report(last);
        Directory.CreateDirectory(stage);
        long extracted = 0;
        foreach (var entry in selected)
        {
            token.ThrowIfCancellationRequested();
            string target = UpdateProtocol.Safe(stage, entry.FullName);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            await using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None, 131072, true);
            await using var input = entry.Open();
            await input.CopyToAsync(output, 131072, token).ConfigureAwait(false);
            if (output.Position != entry.Length) throw new InvalidDataException("Incomplete runtime entry.");
            extracted += output.Position;
            int percent = 85 + (int)(extracted * 14 / ExtractedBytes);
            if (percent > last) progress?.Report(last = percent);
        }
    }
}
