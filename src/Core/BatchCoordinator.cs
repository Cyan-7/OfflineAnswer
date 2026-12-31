using System.Collections.Immutable;
using System.Globalization;
using OfflineAnswer.Contracts;

namespace OfflineAnswer.Core;

internal sealed partial class AnswerOrchestrator
{
    private readonly TimeProvider clock = time ?? TimeProvider.System;
    private readonly ExecutionSlot slot = new(time ?? TimeProvider.System, TimeSpan.FromSeconds(1));
    internal RequestSession Session { get; } = new();

    internal async Task<TextResult> RunAsync(string text, TimeSpan remaining, int outputLimit,
        Func<CancellationToken, Task<TextFoundation>> acquire, CancellationToken cancellation)
    {
        static TextResult Failure(StopReason reason) => new(reason, null,
            new(Check.Failed, Check.Unknown, Check.NotApplicable, Check.NotApplicable, Check.Unknown, Check.Unknown, false),
            null, 0, null, null);
        if (cancellation.IsCancellationRequested) return Failure(StopReason.Cancelled);
        if (remaining <= TimeSpan.Zero) return Failure(StopReason.Deadline);
        if (outputLimit is <= 0 or > 32768 || string.IsNullOrWhiteSpace(text) || text.Length > 131072)
            return Failure(StopReason.Context);
        var budget = new Budget(1, Input: int.MaxValue, Output: outputLimit);
        var item = new WorkItem("text", new ModelStep(text, outputLimit, acquire), budget, budget,
            TimeSpan.Zero, remaining);
        var result = await RunBatchAsync(new(remaining, remaining, remaining, budget),
            (key, _) => Task.FromResult(new CapturedBatch(key.Id.ToString("N"), [item])), cancellation)
            .ConfigureAwait(false);
        return result.Items.FirstOrDefault()?.Model ?? Failure(result.Reason switch
        {
            EndReason.Cancelled or EndReason.Superseded or EndReason.Revoked => StopReason.Cancelled,
            EndReason.Deadline => StopReason.Deadline,
            _ => StopReason.Failed
        });
    }

    private static TimeSpan Min(TimeSpan x, TimeSpan y) => x < y ? x : y;
    private CancellationTokenSource Timer(TimeSpan duration) => new(
        Min(duration > TimeSpan.Zero ? duration : TimeSpan.Zero, TimeSpan.FromMilliseconds(uint.MaxValue - 1)), clock);

    internal async Task<RequestResult> RunBatchAsync(RequestLimits limits,
        Func<RequestKey, CancellationToken, Task<CapturedBatch>> capture, CancellationToken cancellation = default,
        Func<CapturedBatch, PublishedSnapshot, CancellationToken, Task>? prepare = null)
    {
        long start = clock.GetTimestamp();
        var (run, snapshot) = Session.Begin(cancellation);
        using var owner = run;
        var token = run.Stop.Token;
        long? processing = null;
        CapturedBatch? batch = null;
        BudgetLedger? ledger = null;
        Dictionary<string, ItemResult> done = [];
        TimeSpan Left() => Min(limits.Lifetime - clock.GetElapsedTime(start), processing is long p
            ? limits.Processing - clock.GetElapsedTime(p) : limits.Interaction - clock.GetElapsedTime(start));

        RequestResult Finish(EndReason reason)
        {
            long now = clock.GetTimestamp();
            var items = batch == null ? [] : batch.Items.Select(i => done.TryGetValue(i.Id, out var r)
                ? r : new ItemResult(i.Id, reason)).ToImmutableArray();
            int count = items.Count(i => i.Reason == EndReason.Completed);
            return Session.Commit(run, new(run.Key, snapshot.Version, batch?.InputVersion,
                count == 0 ? Completion.None : count == items.Length ? Completion.Full : Completion.Partial,
                reason, items, ledger?.Charged ?? default, clock.GetElapsedTime(start, processing ?? now),
                processing is long p ? clock.GetElapsedTime(p, now) : TimeSpan.Zero, clock.GetElapsedTime(start, now)));
        }

        try
        {
            token.ThrowIfCancellationRequested();
            if (Left() <= TimeSpan.Zero || limits.Processing <= TimeSpan.Zero) return Finish(EndReason.Deadline);
            CapturedBatch input;
            using (var timer = Timer(Left()))
            using (var linked = CancellationTokenSource.CreateLinkedTokenSource(token, timer.Token))
            {
                var captureToken = linked.Token;
                input = await Task.Run(() => capture(run.Key, captureToken), captureToken)
                    .WaitAsync(captureToken).ConfigureAwait(false);
                if (timer.IsCancellationRequested || Left() <= TimeSpan.Zero) return Finish(EndReason.Deadline);
            }
            processing = clock.GetTimestamp();
            if (input.Items.IsDefaultOrEmpty || input.Items.Length > 1024 || string.IsNullOrWhiteSpace(input.InputVersion))
                return Finish(EndReason.InvalidPlan);
            HashSet<string> ids = [];
            TimeSpan floors = TimeSpan.Zero;
            foreach (var item in input.Items)
            {
                if (string.IsNullOrWhiteSpace(item.Id) || item.Requires != null && !ids.Contains(item.Requires) ||
                    !ids.Add(item.Id) || item.MinimumTime < TimeSpan.Zero || item.Slice <= TimeSpan.Zero ||
                    item.Slice < item.MinimumTime || input.Items.Length > 1 && item.MinimumTime == TimeSpan.Zero ||
                    !Valid(item)) return Finish(EndReason.InvalidPlan);
                floors += item.MinimumTime;
            }
            batch = input;
            ledger = new(run.Key, limits.Total, input.Items);
            if (Left() <= TimeSpan.Zero) return Finish(EndReason.Deadline);
            if (Left() < floors) return Finish(EndReason.Budget);
            using var deadline = Timer(Left());
            using var system = CancellationTokenSource.CreateLinkedTokenSource(token, deadline.Token);
            system.Token.ThrowIfCancellationRequested();
            if (prepare != null)
            {
                var processingToken = system.Token;
                await Task.Run(() => prepare(input, snapshot, processingToken), processingToken)
                    .WaitAsync(processingToken).ConfigureAwait(false);
            }

            // Preparation belongs to system time. Recheck feasibility before any item starts.
            var available = Left();
            if (available <= TimeSpan.Zero) return Finish(EndReason.Deadline);
            if (available < floors) return Finish(EndReason.Budget);

            var children = input.Items.Length == 1 ? null :
                input.Items.Where(i => i.Requires != null).ToLookup(i => i.Requires!);
            void Close(ItemResult result)
            {
                ledger.Close(result.Id);
                done.Add(result.Id, result);
                Session.Project(run, result);
            }

            foreach (var item in input.Items)
            {
                if (done.ContainsKey(item.Id)) continue;
                system.Token.ThrowIfCancellationRequested();
                long begin = clock.GetTimestamp();
                available = Left();
                if (available <= TimeSpan.Zero) return Finish(EndReason.Deadline);

                // Share overruns proportionally across remaining minima. Both attempts
                // use the same absolute slice and the original request deadlines.
                var totalMinimum = floors;
                floors -= item.MinimumTime;
                var allowance = available >= totalMinimum ? available - floors :
                    TimeSpan.FromTicks((long)(available.Ticks * ((decimal)item.MinimumTime.Ticks / totalMinimum.Ticks)));
                var slice = Min(item.Slice, allowance);
                TimeSpan Slice() => Min(slice - clock.GetElapsedTime(begin), Left());

                var result = await Execute(item, item.Step, 1, run, input.InputVersion, snapshot, ledger, Slice, system.Token)
                    .ConfigureAwait(false);
                if (result.Model?.Reason == StopReason.Length && item.Upgrade != null && Slice() > TimeSpan.Zero)
                {
                    var alternate = await Execute(item, item.Upgrade, 2, run, input.InputVersion, snapshot, ledger, Slice, system.Token)
                        .ConfigureAwait(false);
                    if (alternate.Reason is EndReason.Completed or EndReason.Cancelled or EndReason.Superseded or EndReason.Revoked)
                        result = alternate;
                }
                Close(result);
                if (result.Reason == EndReason.Completed || children == null) continue;

                // Release all unreachable reservations before the next independent item.
                var failed = new Queue<string>();
                failed.Enqueue(item.Id);
                while (failed.TryDequeue(out var parent))
                    foreach (var child in children[parent])
                    {
                        floors -= child.MinimumTime;
                        Close(new(child.Id, EndReason.BlockedByUpstream));
                        failed.Enqueue(child.Id);
                    }
            }
            return Finish(BatchReason(done.Values, Left()));
        }
        catch (InsufficientBudgetException) { return Finish(EndReason.Budget); }
        catch (OperationCanceledException) { return Finish(Session.Status(run) ?? (Left() <= TimeSpan.Zero ? EndReason.Deadline : EndReason.Failed)); }
        catch (Exception e) when (e is ArgumentException or OverflowException) { return Finish(EndReason.InvalidPlan); }
        catch (Exception) { return Finish(EndReason.Failed); }
    }

    internal static EndReason BatchReason(IEnumerable<ItemResult> results, TimeSpan remaining)
    {
        var failure = results.FirstOrDefault(i => i.Reason != EndReason.Completed);
        if (failure == null) return EndReason.Completed;
        return remaining <= TimeSpan.Zero ? EndReason.Deadline : failure.Reason;
    }

    private static bool Valid(WorkItem item) => item.Minimum.Covers(default) && item.Cap.Covers(item.Minimum) &&
        item.Minimum.Upgrades == 0 && item.Step switch
        {
            TrustedAnswer => item.Upgrade == null,
            Calculate c => item.Upgrade == null && item.Minimum.Tools >= 1 && c.Operator is '+' or '-' or '*' or '/',
            ModelStep m => item.Minimum.Models >= 1 && item.Minimum.Input > 0 &&
                m.OutputLimit is > 0 and <= 32768 && item.Minimum.Output >= m.OutputLimit &&
                (item.Upgrade == null || item.Upgrade.OutputLimit is > 0 and <= 32768),
            _ => false
        };

    private async Task<ItemResult> Execute(WorkItem item, Step step, int attempt, RequestSession.Run run,
        string inputVersion, PublishedSnapshot snapshot, BudgetLedger ledger, Func<TimeSpan> left, CancellationToken token)
    {
        string id = item.Id;
        if (Session.Status(run) is { } stop) return new(id, stop);
        if (left() <= TimeSpan.Zero || token.IsCancellationRequested) return new(id, EndReason.Deadline);
        var request = item.Input;
        if (request == null && step is ModelStep plain) request = new(plain.Text);
        if (request != null)
        {
            var plan = InputPipeline.Plan(request);
            if (plan.Status != EndReason.Completed) return new(id, plan.Status);
            if (step is ModelStep generation)
                step = generation with { Text = plan.Prompt };
            else if (step is TrustedAnswer candidate)
            {
                if (plan.Envelope is not { } envelope) return new(id, EndReason.InvalidPlan);
                var eligibility = candidate.Gate?.Invoke(envelope, request);
                if (eligibility == DirectEligibility.Incomplete) return new(id, EndReason.IncompleteInput);
                if (eligibility != DirectEligibility.Eligible) return new(id, EndReason.UnverifiedInput);
                if (inputVersion != envelope.InputRevision || !plan.Retained.IsEmpty ||
                    request.Intent != null && request.Intent != InputIntent.Answer ||
                    !string.IsNullOrWhiteSpace(request.OutputRequirement))
                    return new(id, EndReason.InvalidPlan);
            }
        }
        if (step is TrustedAnswer direct)
        {
            if (!snapshot.AuthorizedAnswers.TryGetValue(new(direct.Source, inputVersion, id), out var body) || string.IsNullOrWhiteSpace(body))
                return new(id, EndReason.Failed);
            return new(id, EndReason.Completed, body, Verification: new(Check.Passed, Check.Unknown, Check.Passed,
                Check.Passed, Check.NotApplicable, Check.Unknown, false));
        }

        var effect = new EffectId(run.Key, id, attempt);
        var amount = step is ModelStep model
            ? new Budget(1, Input: item.Minimum.Input, Output: model.OutputLimit, Cost: item.Minimum.Cost,
                Upgrades: attempt == 1 ? 0 : 1) : new Budget(Tools: 1);
        if (!ledger.Reserve(effect, amount, preview: true)) return new(id, EndReason.Budget);
        var ticket = await slot.AcquireAsync(left(), token).ConfigureAwait(false);
        if (ticket == null) return new(id, left() <= TimeSpan.Zero ? EndReason.Deadline : EndReason.Busy);
        bool reserved = false;
        var state = EffectState.ConfirmedNotApplied;
        int sendGate = 0; // 0 pending, 1 dispatched, 2 closed without dispatch
        int? actual = null;
        Task<TextResult>? pending = null;
        try
        {
            if (!(reserved = ledger.Reserve(effect, amount))) return new(id, EndReason.Budget);
            if (!ticket.Commit()) return new(id, EndReason.Busy);
            if (Session.Status(run) is { } cancelled) return new(id, cancelled);
            if (left() <= TimeSpan.Zero || token.IsCancellationRequested) return new(id, EndReason.Deadline);
            if (step is Calculate c)
            {
                state = EffectState.Applied;
                decimal value = c.Operator switch
                {
                    '+' => c.Left + c.Right, '-' => c.Left - c.Right, '*' => c.Left * c.Right,
                    '/' => c.Left / c.Right, _ => throw new NotSupportedException()
                };
                return new(id, EndReason.Completed, value.ToString(CultureInfo.InvariantCulture), Verification:
                    new(Check.Passed, Check.Passed, Check.NotApplicable, Check.NotApplicable, Check.Unknown, Check.Unknown, false));
            }
            var m = (ModelStep)step;
            using var timer = Timer(left());
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, timer.Token);
            async Task<TextFoundation> Acquire(CancellationToken ct)
            {
                var f = await m.Acquire(ct).ConfigureAwait(false);
                if (snapshot.Version.Foundation is { } expected && f.Identity != expected) throw new NotSupportedException();
                return f;
            }
            var attemptToken = linked.Token;
            pending = Task.Run(() => GenerateAsync(m.Text, left(), m.OutputLimit, amount.Input, Acquire, attemptToken,
                () =>
                {
                    attemptToken.ThrowIfCancellationRequested();
                    if (left() <= TimeSpan.Zero || Session.Status(run) != null ||
                        Interlocked.CompareExchange(ref sendGate, 1, 0) != 0)
                        throw new OperationCanceledException();
                }));
            var response = await pending.WaitAsync(linked.Token).ConfigureAwait(false);
            if (response.Reason is StopReason.Complete or StopReason.Length)
            {
                state = EffectState.Applied;
                actual = response.ActualPromptTokens;
            }
            if (left() <= TimeSpan.Zero || timer.IsCancellationRequested) return new(id, EndReason.Deadline);
            return new(id, response.Reason switch
            {
                StopReason.Complete => EndReason.Completed, StopReason.Deadline => EndReason.Deadline,
                _ => EndReason.Failed
            }, response.Delivered, response, response.Verification);
        }
        catch (OperationCanceledException) { return new(id, Session.Status(run) ?? EndReason.Deadline); }
        catch (Exception) { return new(id, EndReason.Failed); }
        finally
        {
            if (Interlocked.CompareExchange(ref sendGate, 2, 0) == 1 && state != EffectState.Applied)
                state = EffectState.Unknown;
            if (reserved) ledger.Settle(effect, state, actual);
            if (pending is { IsCompleted: false })
                _ = pending.ContinueWith(t => { _ = t.Exception; ticket.Dispose(); }, TaskScheduler.Default);
            else
            {
                _ = pending?.Exception;
                ticket.Dispose();
            }
        }
    }
}
