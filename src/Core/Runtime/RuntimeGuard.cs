namespace OfflineAnswer;

// Shared by all items and attempts in one RequestAccounting scope, including nested requests.
internal sealed class RecoveryBudget(TimeProvider clock, int maxRestarts = 3)
{
    private readonly object sync = new();
    private long? first;
    private int starts;
    private bool retryPending;
    internal void RequireRecovery() { lock (sync) retryPending = true; }

    internal TimeSpan ForLaunch(bool gpu, int attempt)
    {
        lock (sync)
        {
            // Ordinary first loads (including later vision mounts) have their own startup timeout.
            if (attempt == 1 && !retryPending) return TimeSpan.FromMinutes(3);
            retryPending = false;
            return Reserve(gpu);
        }
    }
    internal TimeSpan Reserve(bool gpu)
    {
        lock (sync)
        {
            first ??= clock.GetTimestamp();
            var left = TimeSpan.FromMinutes(3) - clock.GetElapsedTime(first.Value);
            // Leave the last attempt for CPU. No refund for a failed or interrupted launch.
            if (left <= TimeSpan.Zero || starts >= maxRestarts + (gpu ? 0 : 1))
                throw new EngineStartException(EngineFault.RecoveryLimit, "本次本地引擎恢复次数或时间已达上限，请稍后重试。");
            starts++;
            return left;
        }
    }
}

internal sealed class LoadAdmission(TimeProvider clock)
{
    private readonly object sync = new();
    private readonly Dictionary<string, (long Time, long Ram, long Commit)> pressure = [];
    private long pendingRam, pendingCommit;
    // OS free counters already exclude resident allocations. Reserve only additional growth,
    // keeping commit separate from physical RAM. Never add shared GPU memory to available RAM.
    internal IDisposable Enter(string device, Func<MemorySnapshot> read, long ram, long commit)
    {
        lock (sync)
        {
            var memory = read();
            long freeRam = memory.AvailPhysMiB - pendingRam;
            long freeCommit = (memory.AvailCommitMiB ?? 0) - pendingCommit;
            if (freeRam < ram + 384 || freeCommit < commit + 384)
            {
                pressure[device] = (clock.GetTimestamp(), ram, commit);
                throw new EngineStartException(EngineFault.Memory, "本机可用内存或提交额度不足，无法安全加载模型。");
            }
            if (pressure.TryGetValue(device, out var low))
            {
                bool reduced = ram <= low.Ram && commit <= low.Commit && (ram < low.Ram || commit < low.Commit);
                bool cooling = clock.GetElapsedTime(low.Time) < TimeSpan.FromSeconds(3);
                if ((!reduced && cooling) || freeRam < ram + 640 || freeCommit < commit + 640)
                    throw new EngineStartException(EngineFault.Memory, "内存压力尚未解除，请稍后重试。");
            }
            pressure.Remove(device);
            pendingRam += ram;
            pendingCommit += commit;
            return new ReleaseOnce(() =>
            {
                lock (sync) { pendingRam -= ram; pendingCommit -= commit; }
            });
        }
    }
}

internal sealed class ReleaseOnce(Action release) : IDisposable
{
    private Action? action = release;
    public void Dispose() => Interlocked.Exchange(ref action, null)?.Invoke();
}

internal static class RuntimeGuard
{
    internal static readonly LoadAdmission Admission = new(TimeProvider.System);
    private static int foreground;
    internal static IDisposable EnterForeground()
    {
        Interlocked.Increment(ref foreground);
        return new ReleaseOnce(() => Interlocked.Decrement(ref foreground));
    }

    // One checkpoint per page. Foreground never waits for the PDF worker.
    internal static async Task YieldPageAsync(CancellationToken token)
    {
        for (int i = 0; i < 8 && Volatile.Read(ref foreground) > 0; i++)
            await Task.Delay(50, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
    }

}
