namespace TranslatorLab.App;

internal readonly record struct ChapterEstimate(int Number, long Work, int Missing)
{
    // Work is measured in groups of 64 estimated decode-equivalent tokens.
    // Also count pending rows so long runs of terse dialogue are not cheap.
    internal int Band => Work >= 100 || Missing >= 200 ? 3
        : Work >= 50 || Missing >= 100 ? 2
        : Work >= 12 || Missing >= 20 ? 1 : 0;
}

// Detached rolling scans only. Counts include reservations in the first
// wire envelope and any unsent remainder retained over a live interruption.
internal sealed class OfflineChapterWindow
{
    private const int LookAhead = 128;
    private static readonly int[] Shares = [11, 14, 5, 2];
    private readonly int[] _active = new int[Shares.Length];
    private readonly Dictionary<int, ChapterEstimate> _reserved = new();

    internal bool NeedsUpdate(int number, int missing) =>
        _reserved.TryGetValue(number, out var job) && job.Missing != missing;

    internal void Update(ChapterEstimate job)
    {
        Finish(job.Number);
        _reserved.Add(job.Number, job);
        _active[job.Band]++;
    }

    internal void Finish(int number)
    {
        if (_reserved.Remove(number, out var job)) _active[job.Band]--;
    }

    internal IEnumerable<ChapterEstimate> Schedule(IEnumerable<ChapterEstimate> source, CancellationToken token)
    {
        var lanes = Shares.Select(_ => new Queue<(ChapterEstimate Job, int Order)>()).ToArray();
        using var it = source.GetEnumerator();
        int read = 0, sent = 0;
        bool more = true;
        while (more || sent < read)
        {
            token.ThrowIfCancellationRequested();
            // Top up in chunks. Never scan the entire remaining game on refill.
            if (read - sent <= OfflineWorkerClient.InitialSlots)
            {
                while (more && read - sent < LookAhead)
                {
                    token.ThrowIfCancellationRequested();
                    if (!(more = it.MoveNext())) break;
                    var job = it.Current;
                    lanes[job.Band].Enqueue((job, read++));
                }
            }
            if (read == sent) yield break;

            // Give the next slot to the least represented available lane.
            // Comparing (active + 0.5) / share keeps fractions out of the loop.
            int oldest = -1, best = -1;
            for (int i = 0; i < lanes.Length; i++)
            {
                if (!lanes[i].TryPeek(out var head)) continue;
                if (oldest < 0 || head.Order < lanes[oldest].Peek().Order) oldest = i;
                if (best < 0 || (2 * _active[i] + 1) * Shares[best] < (2 * _active[best] + 1) * Shares[i])
                    best = i;
            }
            // A short scan fits without any reordering. On a longer scan,
            // periodically admit the oldest bypassed item even if its lane
            // is still full. A run of fast completions cannot starve it.
            if (read <= OfflineWorkerClient.InitialSlots ||
                sent % 8 == 0 && sent - lanes[oldest].Peek().Order >= LookAhead / 2)
                best = oldest;
            var next = lanes[best].Dequeue().Job;
            sent++;
            Update(next);
            yield return next;
        }
    }
}
