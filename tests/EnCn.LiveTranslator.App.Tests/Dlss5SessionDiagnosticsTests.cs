using System.Text.Json;
using EnCn.LiveTranslator.App;

namespace EnCn.LiveTranslator.App.Tests;

public sealed class Dlss5SessionDiagnosticsTests
{
    private static string Workspace()
    {
        var path = Path.Combine(Path.Combine(Path.GetTempPath(),"TranslatorLab-"+nameof(Guid)), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    [Fact]
    public async Task FailureCodeAndFrameIdentityPersistWithoutTokenOrPixelPayload()
    {
        var directory = Workspace();
        const string token = "test-private-session-token";
        var journal = new Dlss5SessionJournal(directory, token);
        using var value = JsonSerializer.SerializeToDocument(new {
            protocolVersion = 2, @event = "failed", reason = "nr_processing_failed", stage = "native_process",
            lastSequence = 427, generation = 5, message = "diagnostic " + token, token, rgba = "secret pixels",
            nested = new { bytes = "secret pixels" }
        });
        journal.Record(value.RootElement);
        await journal.DisposeAsync();
        var text = await File.ReadAllTextAsync(Path.Combine(directory, "logs", "host-events.jsonl"));
        Assert.DoesNotContain(token, text);
        Assert.DoesNotContain("secret pixels", text);
        using var record = JsonDocument.Parse(text);
        Assert.Equal("nr_processing_failed", record.RootElement.GetProperty("reason").GetString());
        Assert.Equal("native_process", record.RootElement.GetProperty("stage").GetString());
        Assert.Equal(427, record.RootElement.GetProperty("lastSequence").GetInt32());
    }

    [Fact]
    public async Task GpuPresentationRetainsIndependentFrameAndDisplayIdentityWithoutClaimingPixelHash()
    {
        var directory = Workspace();
        var journal = new Dlss5SessionJournal(directory, "");
        using var value = JsonSerializer.SerializeToDocument(new {
            protocolVersion = 2, @event = "presented", transport = "gpu", sourceToken = "gpu:3:7:11",
            sequence = 11, controlRevision = 0, displayRevision = 2, workerPid = 123,
            fenceValue = 9, verifiedFenceValue = 9, dllPath = "private runtime path", fenceHandle = 456
        });
        journal.Record(value.RootElement);
        await journal.DisposeAsync();
        using var record = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(directory, "logs", "host-events.jsonl")));
        Assert.Equal("gpu", record.RootElement.GetProperty("transport").GetString());
        Assert.Equal("gpu:3:7:11", record.RootElement.GetProperty("sourceToken").GetString());
        Assert.Equal(0, record.RootElement.GetProperty("controlRevision").GetInt32());
        Assert.Equal(2, record.RootElement.GetProperty("displayRevision").GetInt32());
        Assert.Equal(9, record.RootElement.GetProperty("verifiedFenceValue").GetInt32());
        Assert.False(record.RootElement.TryGetProperty("sourceHash", out _));
        Assert.False(record.RootElement.TryGetProperty("dllPath", out _));
        Assert.False(record.RootElement.TryGetProperty("fenceHandle", out _));
    }

    [Fact]
    public async Task BoundedQueueAndRotationRetainTheLastFailure()
    {
        var directory = Workspace();
        var journal = new Dlss5SessionJournal(directory, "", maximumBytes: 4096);
        for (var sequence = 0; sequence < 2000; sequence++)
        {
            using var value = JsonSerializer.SerializeToDocument(new { @event = "frame", sequence, message = string.Join(" ", Enumerable.Repeat("metadata", 30)) });
            journal.Record(value.RootElement);
        }
        journal.RecordLocal("failed", "runtime_io_failed", "final failure");
        await journal.DisposeAsync();
        var files = Directory.GetFiles(Path.Combine(directory, "logs"));
        Assert.InRange(files.Length, 1, 2);
        Assert.All(files, file => Assert.InRange(new FileInfo(file).Length, 1, 4096));
        var lines = await File.ReadAllLinesAsync(Path.Combine(directory, "logs", "host-events.jsonl"));
        using var last = JsonDocument.Parse(lines[^1]);
        Assert.Equal("runtime_io_failed", last.RootElement.GetProperty("reason").GetString());
    }

    [Fact]
    public async Task DiagnosticWriteFailureCannotEscapeIntoTheRuntime()
    {
        var directory = Workspace();
        await File.WriteAllTextAsync(Path.Combine(directory, "logs"), "blocks the log directory");
        var journal = new Dlss5SessionJournal(directory, "");
        journal.RecordLocal("failed", "nr_processing_failed");
        await journal.DisposeAsync();
        Assert.True(journal.WriteFailures > 0);
    }

    [Fact]
    public void NonSocketIoRetainsItsSpecificLocalizedFailureCode()
    {
        Assert.Equal("runtime_io_failed", Dlss5FailureReason.NormalizeCode("runtime_io_failed"));
        Assert.Equal("DLSS5 运行文件读写失败，请查看诊断日志。", Dlss5FailureReason.Describe("runtime_io_failed"));
        Assert.NotEqual(Dlss5FailureReason.Describe("bridge_disconnected"), Dlss5FailureReason.Describe("runtime_io_failed"));
    }
}
