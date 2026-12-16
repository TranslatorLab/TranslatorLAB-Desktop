using EnCn.LiveTranslator.App;

namespace EnCn.LiveTranslator.App.Tests;

public sealed class TranslationRuntimeLeaseTests
{
    [Fact]
    public void WriterLeaseRejectsASecondControllerUntilTheFirstReleasesIt()
    {
        using var temporary = new TemporaryDirectory();
        using var first = TranslationRuntime.AcquireWriterLease(temporary.Path);

        var exception = Assert.Throws<InvalidOperationException>(
            () => TranslationRuntime.AcquireWriterLease(temporary.Path));

        Assert.Contains("已有一个翻译器控制器", exception.Message, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(temporary.Path, "translator-writer.lock")));

        first.Dispose();
        using var second = TranslationRuntime.AcquireWriterLease(temporary.Path);
        Assert.True(second.CanWrite);
    }

    [Fact]
    public void WriterLeaseLeavesTheStableMarkerAfterRelease()
    {
        using var temporary = new TemporaryDirectory();
        var marker = Path.Combine(temporary.Path, "translator-writer.lock");

        using (TranslationRuntime.AcquireWriterLease(temporary.Path))
        {
            Assert.True(File.Exists(marker));
        }

        Assert.True(File.Exists(marker));
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        public TemporaryDirectory()
        {
            Path = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                "en-cn-live-translator-tests",
                Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Dispose()
        {
            if (Directory.Exists(Path))
            {
                Directory.Delete(Path, recursive: true);
            }
        }
    }
}
