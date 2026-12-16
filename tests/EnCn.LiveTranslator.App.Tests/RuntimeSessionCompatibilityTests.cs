using System.Diagnostics;
using System.Text.Json;
using EnCn.LiveTranslator.App;

namespace EnCn.LiveTranslator.App.Tests;

public sealed class RuntimeSessionCompatibilityTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "en-cn-session-tests-" + Guid.NewGuid().ToString("N"));
    private readonly Process _current = Process.GetCurrentProcess();
    private string Executable => _current.MainModule!.FileName;
    private const string Language = "live_translator_schinese";

    private RuntimeSession Session(string? source = "en", string? target = "zh-CN", string? native = Language) =>
        RuntimeSessionStore.Create(Executable, _current.Id, 34567, source, target, native);

    [Fact]
    public void MatchingProcessProtocolAndLanguagePairCanBeReattached()
    {
        var saved = Session();
        Assert.Equal(34, saved.Version);
        RuntimeSessionStore.Save(_root, saved);
        Assert.True(RuntimeSessionStore.TryOpenCompatibleLiveGame(_root, Executable, "en", "zh-CN", Language,
            out var session, out var process));
        using (process)
        {
            Assert.Equal(saved, session);
            Assert.Equal(_current.Id, process!.Id);
        }
        Assert.False(_current.HasExited);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(8)]
    [InlineData(9)]
    [InlineData(10)]
    [InlineData(11)]
    [InlineData(12)]
    [InlineData(13)]
    [InlineData(14)]
    [InlineData(15)]
    [InlineData(16)]
    [InlineData(17)]
    [InlineData(18)]
    [InlineData(19)]
    [InlineData(20)]
    [InlineData(21)]
    [InlineData(22)]
    [InlineData(23)]
    [InlineData(24)]
    [InlineData(25)]
    [InlineData(26)]
    [InlineData(27)]
    [InlineData(28)]
    [InlineData(29)]
    [InlineData(30)]
    [InlineData(31)]
    [InlineData(32)]
    [InlineData(33)]
    [InlineData(35)]
    public void VerifiedLiveGameWithIncompatibleProtocolMustNotLookLikeNoGame(int version)
    {
        RuntimeSessionStore.Save(_root, Session() with { Version = version });
        RuntimeSession? observed = null;
        Process? process = null;
        var error = Assert.Throws<InvalidOperationException>(() =>
            RuntimeSessionStore.TryOpenCompatibleLiveGame(_root, Executable, "en", "zh-CN", Language, out observed, out process));
        Assert.Contains("手动重启游戏", error.Message);
        Assert.Null(observed);
        Assert.Null(process);
        Assert.False(_current.HasExited);
    }

    [Theory]
    [InlineData("ja", "zh-CN", Language)]
    [InlineData("en", "ja", "live_translator_japanese")]
    [InlineData("en", "zh-CN", "other_language")]
    [InlineData("en", "zh-CN", null)]
    [InlineData(null, null, null)]
    public void VerifiedLiveGameWithDifferentOrUnknownLanguagesRequiresRestart(string? source, string? target, string? native)
    {
        RuntimeSessionStore.Save(_root, Session(source, target, native));
        Assert.Throws<InvalidOperationException>(() => RuntimeSessionStore.TryOpenCompatibleLiveGame(
            _root, Executable, "en", "zh-CN", Language, out _, out _));
        Assert.False(_current.HasExited);
    }

    [Fact]
    public void LegacySignatureAndConstructorRemainUsable()
    {
        var saved = RuntimeSessionStore.Create(Executable, _current.Id, 34567);
        RuntimeSessionStore.Save(_root, saved);
        Assert.True(RuntimeSessionStore.TryOpenLiveGame(_root, Executable, out var session, out var process));
        using (process) Assert.Equal(saved, session);
        RuntimeSessionStore.Save(_root, new RuntimeSession(6, Executable, _current.Id, 34567));
        Assert.False(RuntimeSessionStore.TryOpenLiveGame(_root, Executable, out _, out _));
    }

    [Fact]
    public void NonRenPyStillRequiresMatchingSourceAndTargetLanguage()
    {
        RuntimeSessionStore.Save(_root, Session(native: null));
        Assert.True(RuntimeSessionStore.TryOpenCompatibleLiveGame(_root, Executable, "en", "zh-CN", null, out _, out var process));
        process!.Dispose();
        Assert.Throws<InvalidOperationException>(() => RuntimeSessionStore.TryOpenCompatibleLiveGame(
            _root, Executable, "en", "fr", null, out _, out _));
    }

    [Fact]
    public void StaleOrUnrelatedProcessRecordDoesNotBlockAnotherGame()
    {
        RuntimeSessionStore.Save(_root, Session() with { Version = 6, GameProcessId = int.MaxValue });
        Assert.False(RuntimeSessionStore.TryOpenCompatibleLiveGame(_root, Executable, "en", "zh-CN", Language, out _, out _));
        RuntimeSessionStore.Save(_root, Session() with { Version = 6 });
        Assert.False(RuntimeSessionStore.TryOpenCompatibleLiveGame(_root, Path.Combine(_root, "another-game.exe"),
            "en", "zh-CN", Language, out _, out _));
        RuntimeSessionStore.Save(_root, Session() with { Version = 6, GameExecutable = Path.Combine(_root, "another-game.exe") });
        Assert.False(RuntimeSessionStore.TryOpenCompatibleLiveGame(_root, Path.Combine(_root, "another-game.exe"),
            "en", "zh-CN", Language, out _, out _));
    }

    [Fact]
    public void OldJsonWithoutLanguagePropertiesIsDetectedOnlyAfterValidatingLiveProcess()
    {
        Directory.CreateDirectory(_root);
        File.WriteAllText(RuntimeSessionStore.PathFor(_root), JsonSerializer.Serialize(new
        { version = 6, gameExecutable = Executable, gameProcessId = _current.Id, bridgePort = 34567 }));
        Assert.Throws<InvalidOperationException>(() => RuntimeSessionStore.TryOpenCompatibleLiveGame(
            _root, Executable, "en", "zh-CN", Language, out _, out _));
    }

    [Fact]
    public void InvalidRecordFailsAsUnverifiedWithoutReturningAnyProcessHandle()
    {
        Directory.CreateDirectory(_root);
        File.WriteAllText(RuntimeSessionStore.PathFor(_root), "{ broken");
        Assert.False(RuntimeSessionStore.TryOpenCompatibleLiveGame(_root, Executable, "en", "zh-CN", Language,
            out var session, out var process));
        Assert.Null(session);
        Assert.Null(process);
    }

    public void Dispose()
    {
        _current.Dispose();
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
