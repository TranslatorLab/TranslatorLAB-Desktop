namespace TranslatorLab.App;

// One live writer per library. Keep the HUD out of the game's files, save
// data, and translation cache. A restart cannot resurrect an expired task.
internal static class ChapterProgress
{
    internal readonly record struct Frame(int Percent, byte Opacity);
    private readonly record struct State(int Percent, long Updated);
    private static readonly Dictionary<string, State> Active = new(StringComparer.OrdinalIgnoreCase);
    private const int HoldMs = 550, FadeMs = 300;

    internal static void Write(string dataDirectory, int completed, int total) =>
        Write(dataDirectory, completed, total, Environment.TickCount64);

    internal static void Write(string dataDirectory, int completed, int total, long now)
    {
        if (string.IsNullOrWhiteSpace(dataDirectory)) return;
        lock (Active)
        {
            if (total <= 0 || completed < 0)
            {
                Active.Remove(dataDirectory);
                return;
            }

            // A cache hit isn't fresh work. Don't flash a success indicator
            // every time the player advances through an already cached chapter.
            if (completed >= total &&
                (!Active.TryGetValue(dataDirectory, out var prior) || prior.Percent == 100))
                return;
            var percent = (int)Math.Min(100, (long)completed * 100 / total);
            Active[dataDirectory] = new State(percent, now);
        }
    }

    internal static void Clear(string dataDirectory)
    {
        if (string.IsNullOrWhiteSpace(dataDirectory)) return;
        lock (Active) Active.Remove(dataDirectory);
    }

    internal static Frame? Read(string dataDirectory, long now)
    {
        if (string.IsNullOrWhiteSpace(dataDirectory)) return null;
        lock (Active)
        {
            if (!Active.TryGetValue(dataDirectory, out var state)) return null;
            var age = now - state.Updated;
            if (state.Percent < 100 || age <= HoldMs) return new Frame(state.Percent, 255);
            if (age < HoldMs + FadeMs)
                return new Frame(100, (byte)((HoldMs + FadeMs - age) * 255 / FadeMs));
            Active.Remove(dataDirectory);
            return null;
        }
    }
}
