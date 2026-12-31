using System.Text.Json;

namespace OfflineAnswer;

internal enum SlotState { Idle, Draining, Unreachable, Exited, Stalled, Unknown }
internal readonly record struct SlotSample(SlotState State, long? Tokens = null, long? Prompt = null);
internal readonly record struct DrainResult(SlotState State, string Reason, int Probes, long ElapsedMs);

// Experimental. Only a continuous series of trustworthy busy replies can establish a stall.
internal sealed class SlotDrain(TimeSpan hardLimit, TimeSpan stallWindow)
{
    private SlotSample previous;
    private TimeSpan? cpu;
    private TimeSpan since;
    private int stable;
    private int probes;

    internal static SlotSample Parse(JsonElement root)
    {
        // The managed server is launched with --parallel 1. Never borrow a sibling's idle flag.
        if (root.ValueKind != JsonValueKind.Array || root.GetArrayLength() != 1 ||
            root[0].ValueKind != JsonValueKind.Object) return new(SlotState.Unknown);
        var slot = root[0];
        if (slot.TryGetProperty("id", out var id) &&
            (id.ValueKind != JsonValueKind.Number || !id.TryGetInt32(out int index) || index != 0))
            return new(SlotState.Unknown);
        if (!slot.TryGetProperty("is_processing", out var active)) return new(SlotState.Unknown);
        if (active.ValueKind == JsonValueKind.False) return new(SlotState.Idle);
        if (active.ValueKind != JsonValueKind.True) return new(SlotState.Unknown);
        static long? Counter(JsonElement obj, string name) =>
            obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var n) &&
            n.ValueKind == JsonValueKind.Number && n.TryGetInt64(out long value) && value >= 0 ? value : null;
        slot.TryGetProperty("next_token", out var next);
        if (next.ValueKind == JsonValueKind.Array && next.GetArrayLength() == 1) next = next[0];
        return new(SlotState.Draining, Counter(next, "n_decoded"),
            Counter(slot, "n_prompt_tokens_processed") ?? Counter(next, "n_prompt_tokens_processed"));
    }

    private static async Task<SlotSample> ReadSample(HttpContent body, CancellationToken token)
    {
        const int limit = 256 * 1024;
        if (body.Headers.ContentLength > limit) return new(SlotState.Unknown);
        using var stream = await body.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var bytes = new MemoryStream();
        byte[] block = new byte[8192];
        int n;
        while ((n = await stream.ReadAsync(block, token).ConfigureAwait(false)) != 0)
        {
            if (bytes.Length + n > limit) return new(SlotState.Unknown);
            bytes.Write(block, 0, n);
        }
        using var doc = JsonDocument.Parse(bytes.GetBuffer().AsMemory(0, (int)bytes.Length));
        return Parse(doc.RootElement);
    }

    internal DrainResult? Observe(SlotSample sample, TimeSpan elapsed, TimeSpan? processCpu)
    {
        probes++;
        DrainResult End(SlotState state, string reason) => new(state, reason, probes, (long)elapsed.TotalMilliseconds);
        if (sample.State == SlotState.Exited) return End(sample.State, "ProcessExited");
        if (elapsed >= hardLimit)
            return End(sample.State == SlotState.Idle ? SlotState.Unknown : sample.State,
                sample.State == SlotState.Draining ? "CancelDrainBudgetExceeded" : "ProbeBudgetExceeded");
        if (sample.State == SlotState.Idle) return End(sample.State, "ConfirmedIdle");
        if (sample.State != SlotState.Draining || (sample.Tokens == null && sample.Prompt == null) || processCpu == null ||
            previous != sample || cpu == null || processCpu < cpu || processCpu - cpu > TimeSpan.FromMilliseconds(100))
        {
            since = elapsed;
            stable = 0;
            cpu = processCpu;
            previous = sample;
        }
        else if (++stable >= 3 && elapsed - since >= stallWindow)
            return End(SlotState.Stalled, "NoTokenOrCpuProgress");
        return null;
    }

    internal async Task<DrainResult> WaitAsync(HttpClient client, Uri address, CancellationToken exited,
        Func<TimeSpan?> readCpu, TimeProvider? clock = null)
    {
        clock ??= TimeProvider.System;
        long start = clock.GetTimestamp();
        using var deadline = new CancellationTokenSource(hardLimit, clock);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(exited, deadline.Token);
        SlotSample sample = new(SlotState.Unknown);
        while (!stop.IsCancellationRequested)
        {
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
            attempt.CancelAfter(TimeSpan.FromSeconds(1));
            try
            {
                using var response = await client.GetAsync(new Uri(address, "slots"),
                    HttpCompletionOption.ResponseHeadersRead, attempt.Token).ConfigureAwait(false);
                sample = new(SlotState.Unknown);
                if (response.IsSuccessStatusCode)
                {
                    sample = await ReadSample(response.Content, attempt.Token).ConfigureAwait(false);
                }
            }
            catch (JsonException) { sample = new(SlotState.Unknown); }
            catch (Exception ex) when (ex is IOException or HttpRequestException or OperationCanceledException)
            {
                if (stop.IsCancellationRequested) break;
                sample = new(SlotState.Unreachable);
            }
            if (stop.IsCancellationRequested) break;
            if (Observe(sample, clock.GetElapsedTime(start), readCpu()) is { } result) return result;
            try { await Task.Delay(TimeSpan.FromMilliseconds(150), clock, stop.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { break; }
        }
        return Observe(exited.IsCancellationRequested ? new(SlotState.Exited) : sample, hardLimit, null)!.Value
            with { ElapsedMs = (long)clock.GetElapsedTime(start).TotalMilliseconds };
    }
}
