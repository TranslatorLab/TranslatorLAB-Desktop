using TranslatorLab.App;

namespace TranslatorLab.App.Tests;

public sealed class ChapterProgressTests
{
    [Theory]
    [InlineData(0, 7, 0)]
    [InlineData(1, 3, 33)]
    [InlineData(2, 3, 66)]
    [InlineData(2147483646, 2147483647, 99)]
    public void TracksRealCompletionWithoutRoundingUpOrOverflow(int done, int total, int expected)
    {
        var key = Guid.NewGuid().ToString();
        try
        {
            ChapterProgress.Write(key, done, total, 0);
            Assert.Equal(new ChapterProgress.Frame(expected, 255), ChapterProgress.Read(key, 60_000));
        }
        finally { ChapterProgress.Clear(key); }
    }

    [Fact]
    public void OnlyAnActiveTaskCanShowSuccessAndRepeatedSignalsCannotExtendIt()
    {
        var key = Guid.NewGuid().ToString();
        ChapterProgress.Write(key, 8, 8, 10);
        Assert.Null(ChapterProgress.Read(key, 10));
        ChapterProgress.Write(key, 7, 8, 20);
        ChapterProgress.Write(key, 8, 8, 50);
        Assert.Equal(new ChapterProgress.Frame(100, 255), ChapterProgress.Read(key, 600));
        ChapterProgress.Write(key, 8, 8, 650);
        Assert.Equal(new ChapterProgress.Frame(100, 127), ChapterProgress.Read(key, 750));
        Assert.Null(ChapterProgress.Read(key, 900));
        ChapterProgress.Write(key, 8, 8, 901);
        Assert.Null(ChapterProgress.Read(key, 901));
    }

    [Fact]
    public void SwitchingTasksSupersedesFadeAndCancellationStopsOnlyThatGame()
    {
        var first = Guid.NewGuid().ToString();
        var second = Guid.NewGuid().ToString();
        ChapterProgress.Write(first, 0, 9, 10);
        ChapterProgress.Write(first, 9, 9, 40);
        ChapterProgress.Write(first, 1, 4, 100);
        ChapterProgress.Write(second, 3, 4, 110);
        Assert.Equal(new ChapterProgress.Frame(25, 255), ChapterProgress.Read(first, 150));
        ChapterProgress.Clear(first.ToUpperInvariant());
        Assert.Null(ChapterProgress.Read(first, 160));
        Assert.Equal(new ChapterProgress.Frame(75, 255), ChapterProgress.Read(second, 160));
        ChapterProgress.Write(second, 0, 0, 165);
        Assert.Null(ChapterProgress.Read(second, 165));
    }
}
