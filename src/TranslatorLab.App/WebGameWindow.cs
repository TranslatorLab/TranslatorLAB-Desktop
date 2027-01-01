// SPDX-License-Identifier: GPL-3.0-only
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;

namespace TranslatorLab.App;

// A single local game owns the window, origin, browser profile and message queue.
// Navigation never uses file URLs or a virtual mapping to a directory.
internal sealed class WebGameWindow : Window
{
    private const string Headers =
        "Cache-Control: no-store\r\nX-Content-Type-Options: nosniff\r\nReferrer-Policy: no-referrer\r\n" +
        "X-DNS-Prefetch-Control: off\r\nX-Frame-Options: DENY\r\n" +
        "Content-Security-Policy: default-src 'none'; script-src 'self' 'unsafe-inline'; " +
        "style-src 'self' 'unsafe-inline'; img-src 'self' data: blob:; media-src 'self' data: blob:; " +
        "font-src 'self' data:; connect-src 'self' data: blob:; base-uri 'none'; form-action 'none'; " +
        "frame-ancestors 'none'; worker-src 'none'; frame-src 'none'; object-src 'none'\r\n";

    // Do not open native file pickers or accept dropped files. A file input is
    // otherwise independent of URL request interception and permission prompts.
    private const string RestrictPage = """
        (() => {
          'use strict';
          for (const key of ['showOpenFilePicker','showDirectoryPicker','showSaveFilePicker',
              'RTCPeerConnection','webkitRTCPeerConnection','WebTransport','WebSocket']) {
            if (Object.getOwnPropertyDescriptor(window, key)?.configurable)
              Object.defineProperty(window,key,{value:undefined,configurable:false,writable:false});
          }
          for (const type of ['dragover','drop']) window.addEventListener(type, e => {
            if (e.dataTransfer?.types.includes('Files')) {
              e.preventDefault(); e.stopImmediatePropagation();
            }
          },true);
        })();
        """;

    private static readonly Regex PrivateText = new(
        @"(?:https?|file|data|blob):|[a-z]:[\\/]|[\w.+-]+@[\w.-]+\.\w+|\b(?:bearer\s|sk-|AIza|api[_ -]?key\s*[:=]|password\s*[:=])|[A-Za-z0-9_+/=-]{40}",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private readonly WebView2 _view = new() { AllowDrop = false };
    private readonly TaskCompletionSource _finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Dictionary<string,string> _catalog = new(StringComparer.Ordinal);
    private readonly Queue<string[]> _outgoing = new();
    private readonly Queue<string[]> _requests = new();
    private readonly HashSet<string> _pending = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _readSlots = new(8);
    private readonly List<WeakReference<Stream>> _responses = [];
    private WebGameFiles _files = null!;
    private CoreWebView2? _core;
    private Func<string[],CancellationToken,Task<IReadOnlyDictionary<string,string>>> _translate = null!;
    private CancellationTokenSource _lifetime = null!;
    private Task _worker = Task.CompletedTask;
    private Task _cancelled = Task.CompletedTask;
    private bool _started, _closed, _ready, _loading, _posted, _enabled = true;
    private int _generation;
    private ulong _navigation;
    private long _lastCredit = Environment.TickCount64;
    private const int MaxPending = 1024; // Same upper bound as the document bridge.
    private int _credits = MaxPending;
    private Exception? _failure;

    internal WebGameWindow(string title)
    {
        Title = title;
        Content = _view;
    }

    internal async Task RunAsync(string file, bool tavern, string profile, IReadOnlyDictionary<string,string> initial,
        Func<string[], CancellationToken, Task<IReadOnlyDictionary<string,string>>> translate, CancellationToken stop)
    {
        if (_started) throw new InvalidOperationException("This game window is already in use.");
        _started = true;
        _translate = translate;
        using var lifetime = _lifetime = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var dispatcher = DispatcherQueue;
        Closed += (_, _) => ShutDown();
        using var registration = stop.Register(() => dispatcher.TryEnqueue(RequestClose));
        try
        {
            if (stop.IsCancellationRequested) return;
            Activate();
            var setup = await Task.Run(() =>
            {
                var files = new WebGameFiles(file, tavern);
                using var resource = typeof(WebGameWindow).Assembly.GetManifestResourceStream("TranslatorLab.WebBridge.js")
                    ?? throw new InvalidDataException("Missing web game translation bridge.");
                using var reader = new StreamReader(resource, Encoding.UTF8);
                string script = reader.ReadToEnd().Replace("__TL_ORIGIN__", JsonSerializer.Serialize(files.Origin));
                return (files, profile: PrepareProfile(profile), script);
            }, lifetime.Token);
            if (Stopping) return;
            _files = setup.files;
            AddTranslations(initial);
            var options = new CoreWebView2EnvironmentOptions
            {
                ExclusiveUserDataFolderAccess = true,
                AreBrowserExtensionsEnabled = false,
                AdditionalBrowserArguments = "--disable-background-networking --dns-prefetch-disable --disable-sync " +
                    "--disable-component-update --no-pings --host-resolver-rules=\"MAP * ~NOTFOUND\""
            };
            var environment = await CoreWebView2Environment.CreateWithOptionsAsync(null, setup.profile, options);
            if (Stopping) return;
            if (!Path.TrimEndingDirectorySeparator(Path.GetFullPath(environment.UserDataFolder))
                .Equals(setup.profile, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("WebView2 could not isolate the game profile.");
            await _view.EnsureCoreWebView2Async(environment);
            if (Stopping) return;
            var core = _core = _view.CoreWebView2;
            Configure(core);
            await core.CallDevToolsProtocolMethodAsync("Page.setInterceptFileChooserDialog", """{"enabled":true}""");
            if (Stopping) return;
            await core.AddScriptToExecuteOnDocumentCreatedAsync(RestrictPage + "\n" + setup.script);
            if (Stopping) return;
            core.Navigate(_files.Entry.AbsoluteUri);
            await _finished.Task;
        }
        catch (Exception) when (Stopping) { }
        finally
        {
            RequestClose();
            await _cancelled.ConfigureAwait(ConfigureAwaitOptions.ContinueOnCapturedContext | ConfigureAwaitOptions.SuppressThrowing);
            await _worker;
            _catalog.Clear();
        }
        if (_failure != null && !stop.IsCancellationRequested) throw _failure;
    }

    private bool Stopping => _closed || _lifetime.IsCancellationRequested;

    private static string PrepareProfile(string profile)
    {
        if (!Path.IsPathFullyQualified(profile))
            throw new InvalidDataException("A local WebView2 profile is required.");
        string path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(profile));
        if (path.Length < 4 || !char.IsAsciiLetter(path[0]) || path[1] != ':' || path.IndexOf(':', 2) >= 0)
            throw new InvalidDataException("Invalid WebView2 profile.");
        var ancestors = new Stack<DirectoryInfo>();
        for (var item = new DirectoryInfo(path); item != null; item = item.Parent) ancestors.Push(item);
        foreach (var folder in ancestors)
        {
            if (!folder.Exists) folder.Create();
            if ((File.GetAttributes(folder.FullName) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("A linked WebView2 profile is not allowed.");
        }
        return path;
    }

    private void Configure(CoreWebView2 core)
    {
        var settings = core.Settings;
        settings.AreDevToolsEnabled = false;
        settings.AreHostObjectsAllowed = false;
        settings.IsWebMessageEnabled = true;
        settings.AreDefaultScriptDialogsEnabled = false;
        settings.AreDefaultContextMenusEnabled = false;
        settings.AreBrowserAcceleratorKeysEnabled = false;
        settings.IsGeneralAutofillEnabled = false;
        settings.IsPasswordAutosaveEnabled = false;
        settings.IsStatusBarEnabled = false;
        settings.IsBuiltInErrorPageEnabled = false;
        core.NewWindowRequested += (_, e) => e.Handled = true;
        core.DownloadStarting += (_, e) => { e.Cancel = true; e.Handled = true; };
        core.LaunchingExternalUriScheme += (_, e) => e.Cancel = true;
        core.PermissionRequested += (_, e) =>
        {
            e.State = CoreWebView2PermissionState.Deny;
            e.SavesInProfile = false;
        };
        core.FrameNavigationStarting += (_, e) => e.Cancel = true;
        core.NavigationStarting += NavigationStarting;
        core.NavigationCompleted += NavigationCompleted;
        core.ProcessFailed += ProcessFailed;
        core.WebResourceRequested += ResourceRequested;
        core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All,
            CoreWebView2WebResourceRequestSourceKinds.All);
        core.WebMessageReceived += MessageReceived;
    }

    private void NavigationStarting(CoreWebView2 sender, CoreWebView2NavigationStartingEventArgs e)
    {
        if (Stopping || !IsEntry(e.Uri)) { e.Cancel = true; return; }
        _navigation = e.NavigationId;
        _generation++;
        _ready = false;
        _enabled = true;
        _requests.Clear();
        _outgoing.Clear();
        _pending.Clear();
    }

    private void NavigationCompleted(CoreWebView2 sender, CoreWebView2NavigationCompletedEventArgs e)
    {
        if (!Stopping && e.NavigationId == _navigation && (!e.IsSuccess || e.HttpStatusCode >= 400))
            Fail("Unable to open the local game document.");
    }

    private void ProcessFailed(CoreWebView2 sender, CoreWebView2ProcessFailedEventArgs e)
    {
        if (!Stopping && e.ProcessFailedKind is CoreWebView2ProcessFailedKind.BrowserProcessExited or
            CoreWebView2ProcessFailedKind.RenderProcessExited) Fail("The game browser stopped unexpectedly.");
    }

    private bool IsEntry(string source) => Uri.TryCreate(source, UriKind.Absolute, out var uri) &&
        uri.AbsoluteUri.Equals(_files.Entry.AbsoluteUri, StringComparison.Ordinal);

    private async void ResourceRequested(CoreWebView2 sender, CoreWebView2WebResourceRequestedEventArgs args)
    {
        // Assign the denial first, so a rejected request never falls through
        // to the browser network stack, even when the disk read fails.
        Windows.Foundation.Deferral? deferral = null;
        Stream? input = null;
        try
        {
            var environment = sender.Environment;
            args.Response = environment.CreateWebResourceResponse(null, 403, "Forbidden", Headers);
            if (Stopping) return;
            var request = args.Request;
            var method = request.Method;
            if (method is not ("GET" or "HEAD") || request.Uri.Length > 4096 ||
                !Uri.TryCreate(request.Uri, UriKind.Absolute, out var uri) || uri.UserInfo.Length != 0 ||
                !uri.GetLeftPart(UriPartial.Authority).Equals(_files.Origin, StringComparison.Ordinal) ||
                args.ResourceContext == CoreWebView2WebResourceContext.Document && !IsEntry(request.Uri)) return;

            deferral = args.GetDeferral();
            var stop = _lifetime.Token;
            await _readSlots.WaitAsync(stop);
            (Stream Data, string ContentType, int Status) item;
            try { item = await Task.Run(() => _files.Open(uri, method), stop); }
            finally { _readSlots.Release(); }
            input = item.Data;
            if (Stopping || item.Status is not (200 or 204 or 400 or 403 or 404 or 405) ||
                item.ContentType.IndexOfAny(['\r','\n']) >= 0) return;
            string reason = item.Status switch
            {
                200 => "OK", 204 => "No Content", 403 => "Forbidden", 404 => "Not Found",
                405 => "Method Not Allowed", _ => "Bad Request"
            };
            args.Response = environment.CreateWebResourceResponse(input.AsRandomAccessStream(), item.Status,
                reason, Headers + "Content-Type: " + item.ContentType + "\r\n");
            // WebView2 reads asynchronously after Complete. Do not retain
            // assets that the browser has finished reading.
            if (_responses.Count >= 512) _responses.RemoveAll(r => !r.TryGetTarget(out _));
            _responses.Add(new(input));
            input = null;
        }
        catch (Exception) { if (deferral == null && !Stopping) Fail("Cannot secure local game resources."); }
        finally
        {
            input?.Dispose();
            try { deferral?.Complete(); }
            catch (Exception) { if (!Stopping) Fail("Cannot load local game resources."); }
        }
    }

    private void MessageReceived(CoreWebView2 sender, CoreWebView2WebMessageReceivedEventArgs args)
    {
        try
        {
            if (Stopping || !IsEntry(args.Source) || !IsEntry(sender.Source)) return;
            string json = args.WebMessageAsJson;
            if (json.Length is < 2 or > 400000) return;
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 4 });
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("type", out var type) ||
                type.ValueKind != JsonValueKind.String) return;
            switch (type.GetString())
            {
                case "tl-ready" when !_ready && root.TryGetProperty("v", out var version) &&
                    version.ValueKind == JsonValueKind.Number && version.TryGetInt32(out int v) && v == 1:
                    _ready = _loading = true;
                    foreach (var pair in _catalog) _outgoing.Enqueue([pair.Key, pair.Value]);
                    SchedulePost();
                    break;
                case "tl-state" when _ready && root.TryGetProperty("enabled", out var state) &&
                    state.ValueKind is JsonValueKind.True or JsonValueKind.False:
                    _enabled = state.GetBoolean();
                    break;
                case "tl-request" when _ready && !_loading && _enabled && root.TryGetProperty("texts", out var list) &&
                    list.ValueKind == JsonValueKind.Array && list.GetArrayLength() is >= 1 and <= 32:
                    Request(list);
                    break;
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException) { }
    }

    private void Request(JsonElement list)
    {
        var missing = new List<string>();
        foreach (var value in list.EnumerateArray())
        {
            if (value.ValueKind != JsonValueKind.String || value.GetString() is not { Length: > 0 and <= 2048 } s ||
                !s.Any(char.IsAsciiLetter) || s.Any(char.IsControl) || PrivateText.IsMatch(s)) continue;
            if (_catalog.TryGetValue(s, out var prior))
            {
                if (_outgoing.Count < MaxPending) _outgoing.Enqueue([s, prior]);
            }
            else if (_pending.Count < MaxPending && _pending.Add(s)) missing.Add(s);
        }
        if (missing.Count > 0) _requests.Enqueue(missing.ToArray());
        if (_requests.Count > 0 && _worker.IsCompleted) _worker = TranslateAsync();
        if (_outgoing.Count > 0) SchedulePost();
    }

    // A document marks requests pending until a result arrives. Delay work
    // when the burst budget runs out instead of silently losing those keys.
    private async Task WaitForCreditAsync(int count, CancellationToken token)
    {
        while (true)
        {
            long now = Environment.TickCount64;
            var gained = (int)Math.Min(MaxPending, (now - _lastCredit) / 100);
            if (gained > 0)
            {
                _credits = Math.Min(MaxPending, _credits + gained);
                _lastCredit = now;
            }
            if (_credits >= count) { _credits -= count; return; }
            await Task.Delay((count - _credits) * 100, token);
        }
    }

    private async Task TranslateAsync()
    {
        var token = _lifetime.Token;
        while (!Stopping && _requests.TryDequeue(out var texts))
        {
            int generation = _generation;
            IReadOnlyDictionary<string,string>? results = null;
            if (_enabled)
            {
                try
                {
                    await WaitForCreditAsync(texts.Length, token);
                    if (_enabled && generation == _generation)
                        results = await Task.Run(() => _translate(texts, token), token);
                }
                catch (Exception) { if (Stopping) return; }
            }
            if (Stopping || _generation != generation) continue;
            foreach (var source in texts)
            {
                _pending.Remove(source);
                if (!_catalog.TryGetValue(source, out var translation) && results != null &&
                    results.TryGetValue(source, out var answer) && ValidTarget(answer))
                    _catalog[source] = translation = answer;
                _outgoing.Enqueue([source, translation ?? ""]);
            }
            SchedulePost();
        }
    }

    private static bool ValidTarget(string value) =>
        value is { Length: > 0 and <= 16384 } && !string.IsNullOrWhiteSpace(value) && !value.Contains('\0');

    internal void AddTranslations(IReadOnlyDictionary<string,string> entries)
    {
        if (_closed) return;
        foreach (var (source, target) in entries)
        {
            if (source is not { Length: > 0 and <= 8192 } || source.Contains('\0') || !ValidTarget(target) ||
                _catalog.TryGetValue(source, out var prior) && prior == target) continue;
            _catalog[source] = target;
            if (_ready) _outgoing.Enqueue([source, target]);
        }
        if (_ready && _outgoing.Count > 0) SchedulePost();
    }

    private void SchedulePost()
    {
        if (!_posted && !_closed) _posted = DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, PostChunk);
    }

    private void PostChunk()
    {
        _posted = false;
        if (Stopping || !_ready || _core == null) return;
        try
        {
            if (!IsEntry(_core.Source)) return;
            var entries = new List<string[]>();
            int chars = 0;
            while (entries.Count < 256 && chars < 32768 && _outgoing.TryDequeue(out var pair))
            {
                entries.Add(pair);
                chars += pair[0].Length + pair[1].Length;
            }
            bool done = _outgoing.Count == 0;
            _core.PostWebMessageAsJson(JsonSerializer.Serialize(new
            {
                type = _loading ? "tl-load" : "tl-result", entries, done
            }));
            if (done) _loading = false;
            else SchedulePost();
        }
        catch (Exception) { if (!Stopping) Fail("Cannot send translations to the game."); }
    }

    private void Fail(string message)
    {
        _failure ??= new InvalidOperationException(message);
        DispatcherQueue.TryEnqueue(RequestClose);
    }

    private void RequestClose()
    {
        if (_closed) return;
        try { Close(); }
        catch (Exception) { /* The window may already have been destroyed. */ }
        finally { ShutDown(); }
    }

    private void ShutDown()
    {
        if (_closed) return;
        _closed = true;
        _cancelled = _lifetime.CancelAsync();
        _requests.Clear();
        _pending.Clear();
        _outgoing.Clear();
        try
        {
            if (_core != null)
            {
                _core.WebMessageReceived -= MessageReceived;
                _core.NavigationStarting -= NavigationStarting;
                _core.NavigationCompleted -= NavigationCompleted;
                _core.ProcessFailed -= ProcessFailed;
                _core.WebResourceRequested -= ResourceRequested;
            }
        }
        catch (Exception) { /* The renderer may have already exited. */ }
        _core = null;
        try { _view.Close(); }
        catch (Exception) { /* Already closed by WinUI. */ }
        finally
        {
            foreach (var entry in _responses)
                if (entry.TryGetTarget(out var stream))
                    try { stream.Dispose(); } catch (IOException) { }
            _responses.Clear();
            _finished.TrySetResult();
        }
    }
}
