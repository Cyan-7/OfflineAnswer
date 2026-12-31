using System.Text;
using System.Threading.Channels;
using System.Runtime.ExceptionServices;
using OfflineAnswer.Contracts;

namespace OfflineAnswer.Core;

internal sealed partial class AnswerOrchestrator(TimeSpan? silenceLimit = null, TimeProvider? time = null)
{
    // The single foreground effect has exactly one reliable completion. Never let
    // a slow projection consumer hold up either stream draining or settlement.
    private int peakBufferedFrames;
    internal int PeakBufferedFrames => Volatile.Read(ref peakBufferedFrames);

    private async IAsyncEnumerable<Frame> ReadFrames(IAsyncEnumerable<Frame> stream,
        CancellationTokenSource progress)
    {
        var data = Channel.CreateBounded<Frame>(16);
        var control = Channel.CreateBounded<ExceptionDispatchInfo?>(1);
        var wake = Channel.CreateBounded<byte>(new BoundedChannelOptions(1)
            { SingleReader = true, FullMode = BoundedChannelFullMode.DropWrite });
        var token = progress.Token;
        using var signal = token.Register(() => wake.Writer.TryWrite(1));
        async Task Produce()
        {
            ExceptionDispatchInfo? error = null;
            try
            {
                await foreach (var frame in stream.WithCancellation(token).ConfigureAwait(false))
                {
                    await data.Writer.WriteAsync(frame, token).ConfigureAwait(false);
                    // Only one producer can hold this orchestrator's execution lease.
                    int depth = data.Reader.Count;
                    if (depth > peakBufferedFrames) Volatile.Write(ref peakBufferedFrames, depth);
                    wake.Writer.TryWrite(1);
                }
            }
            catch (Exception ex) { error = ExceptionDispatchInfo.Capture(ex); }
            await control.Writer.WriteAsync(error).ConfigureAwait(false);
            wake.Writer.TryWrite(1);
        }

        var producer = Produce();
        bool complete = false;
        try
        {
            ExceptionDispatchInfo? failure = null;
            while (true)
            {
                wake.Reader.TryRead(out _);
                token.ThrowIfCancellationRequested();
                if (control.Reader.TryRead(out var end)) { complete = true; failure = end; }
                token.ThrowIfCancellationRequested();
                for (int i = 0; i < 16 && data.Reader.TryRead(out var frame); ++i)
                    yield return frame;
                if (data.Reader.TryPeek(out _) || control.Reader.TryPeek(out _)) continue;
                if (complete) { failure?.Throw(); yield break; }
                await wake.Reader.WaitToReadAsync(token).ConfigureAwait(false);
            }
        }
        finally
        {
            if (!complete && !producer.IsCompleted) await progress.CancelAsync().ConfigureAwait(false);
            await producer.ConfigureAwait(false);
        }
    }

    // The caller owns the session. The same deadline covers its acquisition and all later stages.
    private async Task<TextResult> GenerateAsync(string text, TimeSpan remaining, int outputLimit, long inputLimit,
        Func<CancellationToken, Task<TextFoundation>> acquire, CancellationToken cancellation, Action sending)
    {
        TokenCount? input = null;
        Fingerprints? identity = null;
        int reasoning = 0;
        int? actual = null;
        TextResult Finish(StopReason reason, string? body = null) => new(reason, body,
            new(body != null ? Check.Passed : Check.Failed, Check.Unknown, Check.NotApplicable,
                Check.NotApplicable, Check.Unknown, Check.Unknown, false),
            input, reasoning, identity, actual);

        if (cancellation.IsCancellationRequested) return Finish(StopReason.Cancelled);
        if (remaining <= TimeSpan.Zero) return Finish(StopReason.Deadline);
        if (string.IsNullOrWhiteSpace(text) || text.Length > 131072 || outputLimit is <= 0 or > 32768)
            return Finish(StopReason.Context);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(remaining.TotalMilliseconds > uint.MaxValue - 1 ? TimeSpan.FromMilliseconds(uint.MaxValue - 1) : remaining);
        var token = deadline.Token;
        using var progress = CancellationTokenSource.CreateLinkedTokenSource(token);
        try
        {
            var foundation = await acquire(token).ConfigureAwait(false);
            identity = foundation.Identity;
            token.ThrowIfCancellationRequested();
            var prompt = foundation.Dialect.Prepare(text, foundation.Thinking);
            if (prompt.Thinking.HasValue && foundation.Thinking != SupportState.Supported)
                return Finish(StopReason.Incompatible);
            input = await foundation.Counter.CountAsync(prompt, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (input.Tokens <= 0 || input.Tokens > inputLimit || (long)input.Tokens + outputLimit > foundation.Context)
                return Finish(StopReason.Context);

            var answer = new StringBuilder();
            var guard = new ProseGuard();
            progress.CancelAfter(silenceLimit ?? TimeSpan.FromSeconds(240));
            StopReason? end = null;
            int frames = 0;
            sending();
            await foreach (var frame in ReadFrames(foundation.Backend.GenerateAsync(prompt, outputLimit, progress.Token), progress).ConfigureAwait(false))
            {
                progress.Token.ThrowIfCancellationRequested();
                if (end != null || ++frames > 65536 || frame.ReasoningChars < 0 ||
                    frame.ReasoningChars > 524288 - reasoning || frame.Text.Length > 524288 - answer.Length)
                    return Finish(StopReason.InvalidStream);
                if (frame.Text.Length > 0 || frame.ReasoningChars > 0)
                    progress.CancelAfter(silenceLimit ?? TimeSpan.FromSeconds(60));
                if (guard.Append(frame.Text)) return Finish(StopReason.Repetition);
                reasoning += frame.ReasoningChars;
                if (frame.PromptTokens.HasValue) actual = frame.PromptTokens;
                answer.Append(frame.Text);
                end = frame.End;
            }
            progress.Token.ThrowIfCancellationRequested();
            if (end != StopReason.Complete) return Finish(end ?? StopReason.InvalidStream);
            string body = answer.ToString().Trim();
            if (body.Length == 0 || !foundation.Dialect.AcceptBody(text, body)) return Finish(StopReason.InvalidStream);
            token.ThrowIfCancellationRequested();
            return Finish(StopReason.Complete, body);
        }
        catch (Exception) when (token.IsCancellationRequested)
        {
            return Finish(cancellation.IsCancellationRequested ? StopReason.Cancelled : StopReason.Deadline);
        }
        catch (OperationCanceledException) when (progress.IsCancellationRequested) { return Finish(StopReason.Stalled); }
        catch (NotSupportedException) { return Finish(StopReason.Incompatible); }
        catch (Exception e) when (e is InvalidDataException or DecoderFallbackException or System.Text.Json.JsonException or EndOfStreamException)
        { return Finish(StopReason.InvalidStream); }
        catch (Exception e) when (e is IOException or HttpRequestException or OperationCanceledException or UnauthorizedAccessException)
        { return Finish(StopReason.Failed); }
    }
}
