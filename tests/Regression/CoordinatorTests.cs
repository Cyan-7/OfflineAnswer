using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using OfflineAnswer.Contracts;
using OfflineAnswer.Core;

internal static class CoordinatorTests
{
    private static TimeSpan Seconds(int n) => TimeSpan.FromSeconds(n);
    private static readonly Budget One = new(1, Input: 10, Output: 10);
    private static readonly Budget Two = new(2, Input: 20, Output: 20, Upgrades: 1);
    private static RequestLimits Limits(Budget budget) => new(Seconds(40), Seconds(20), Seconds(55), budget);
    private static PublishedSnapshot Snapshot(string name) => new(new("config", name, "caps"),
        ImmutableDictionary<AnswerScope,string>.Empty.Add(new("source", "input", "1"), name)
            .Add(new("source", "v1", "1"), name).Add(new("source", "v1", "new"), name)
            .Add(new("source", "v1", "first"), name));
    private static WorkItem Direct(string id) => new(id, new TrustedAnswer("source"), default, default,
        TimeSpan.FromMilliseconds(10), Seconds(1));
    private static WorkItem MathItem(string id, decimal divisor = 2) => new(id, new Calculate(6, '/', divisor),
        new(Tools: 1), new(Tools: 1), TimeSpan.FromMilliseconds(10), Seconds(1));
    private static WorkItem Model(string id, Backend backend) => new(id, backend.Step, One, Two,
        TimeSpan.FromMilliseconds(100), Seconds(3));
    private static Task<RequestResult> RunBatch(AnswerOrchestrator core, Budget budget, params WorkItem[] items) =>
        core.RunBatchAsync(Limits(budget), (_, _) => Task.FromResult(new CapturedBatch("v1", [..items])));
    private static void Check(bool ok, [CallerArgumentExpression(nameof(ok))] string? message = null)
    {
        if (!ok) throw new Exception("Coordinator: " + message);
    }

    private sealed class Clock : TimeProvider
    {
        private long ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref ticks);
        internal void AdvanceMs(int ms) => Interlocked.Add(ref ticks, TimeSpan.FromMilliseconds(ms).Ticks);
        internal void Advance(int seconds) => Interlocked.Add(ref ticks, Seconds(seconds).Ticks);
    }

    private sealed class Backend(StopReason reason = StopReason.Complete, Func<Task>? action = null, int frames = 0)
        : IInferenceBackend, IModelDialectAdapter, ITokenCounter
    {
        internal int Calls;
        internal ModelStep Step => new("input", 10, _ => Task.FromResult(
            new TextFoundation(this, this, this, SupportState.Unknown, 512, new("asset","launch",null,"policy"))));
        public Prompt Prepare(string text, SupportState thinking) => new(text, null);
        public Task<TokenCount> CountAsync(Prompt prompt, CancellationToken token) =>
            Task.FromResult(new TokenCount(5, CountSource.EngineTemplate));
        public async IAsyncEnumerable<Frame> GenerateAsync(Prompt prompt, int limit,
            [EnumeratorCancellation] CancellationToken token)
        {
            Interlocked.Increment(ref Calls);
            if (action != null) await action();
            for (int i = 0; i < frames; ++i) yield return new("", 1);
            yield return new("answer", 0, reason, 5);
        }
    }

    internal static async Task Run(bool receipts)
    {
        string? path = receipts ? Environment.GetEnvironmentVariable("KIT_RESULTS") : null;
        async Task Case(string name, Func<Task> test)
        {
            string status = "fail";
            try { await test().WaitAsync(Seconds(10)); status = "pass"; }
            finally
            {
                if (path != null) File.AppendAllText(path, $"{name} {status}\n");
                Console.WriteLine($"{name} {status}");
            }
        }

        await Case("budget.restore", () =>
        {
            var key = new RequestKey(Guid.NewGuid(), 1);
            var ledger = new BudgetLedger(key, Two, [Model("A", new()), Model("B", new())]);
            var b = new EffectId(key, "B", 1);
            Check(ledger.Reserve(b, One) && ledger.Settle(b, EffectState.ConfirmedNotApplied));
            Check(ledger.Reserve(new(key, "A", 1), One));
            Check(!ledger.Reserve(new(key, "A", 2), One) && ledger.Reserve(new(key, "B", 2), One));
            var closed = new BudgetLedger(key, Two, [Model("A", new()), Model("B", new())]);
            Check(closed.Reserve(b, One));
            closed.Close("B");
            Check(closed.Settle(b, EffectState.ConfirmedNotApplied) && closed.Reserve(new(key, "A", 1), Two));
            return Task.CompletedTask;
        });

        await Case("budget.jitter", async () =>
        {
            var clock = new Clock();
            var core = new AnswerOrchestrator(time: clock);
            WorkItem Timed(string id) => MathItem(id) with { MinimumTime = Seconds(1) };
            var denied = await core.RunBatchAsync(Limits(new(Tools: 4)) with { Processing = Seconds(6) },
                (_, _) => Task.FromResult(new CapturedBatch("v", [Timed("1"), Timed("2"), Timed("3"), Timed("4")])),
                prepare: (_, _, _) => { clock.Advance(3); return Task.CompletedTask; });
            Check(denied.Reason == EndReason.Budget && denied.Charged == default &&
                denied.Items.All(i => i.Reason == EndReason.Budget));
            var first = new Backend(action: () => { clock.AdvanceMs(1010); return Task.CompletedTask; });
            Check(AnswerOrchestrator.BatchReason([new("done", EndReason.Completed)], TimeSpan.Zero) == EndReason.Completed);
            Check(AnswerOrchestrator.BatchReason([new("late", EndReason.Deadline)], TimeSpan.Zero) == EndReason.Deadline);
            var jitter = await core.RunBatchAsync(Limits(One with { Tools = 2 }) with { Processing = Seconds(3) },
                (_, _) => Task.FromResult(new CapturedBatch("v", [
                    Model("1", first) with { MinimumTime = Seconds(1), Slice = Seconds(1) }, Timed("2"), Timed("3")])));
            Check(jitter.Items[0].Reason == EndReason.Deadline && jitter.Items[1].Body == "3" && jitter.Items[2].Body == "3");
        });

        await Case("budget.upgrade", async () =>
        {
            var core = new AnswerOrchestrator();
            var first = new Backend(StopReason.Length);
            var ok = new Backend();
            var pair = await RunBatch(core, new(4, Input: 40, Output: 40, Upgrades: 1),
                Model("a", first) with { Upgrade = ok.Step }, Model("b", first) with { Upgrade = ok.Step });
            Check(pair.Items[0].Body == "answer" && pair.Items[1].Model?.Reason == StopReason.Length && ok.Calls == 1);
            var broken = new Backend(action: () => throw new IOException());
            var failed = await RunBatch(core, Two, Model("x", first) with { Upgrade = broken.Step });
            Check(failed.Items[0].Model?.Reason == StopReason.Length && failed.Charged.Models == 2 && broken.Calls == 1);
        });

        await Case("budget.cascade", async () =>
        {
            var clock = new Clock();
            var core = new AnswerOrchestrator(time: clock);
            var shortAnswer = new Backend(StopReason.Length, () => { clock.Advance(2); return Task.CompletedTask; });
            var upgrade = new Backend();
            var blocked = new Backend();
            var result = await core.RunBatchAsync(Limits(Two with { Tools = 2 }) with { Processing = Seconds(7) },
                (_, _) => Task.FromResult(new CapturedBatch("v", [
                    MathItem("A", 0), Model("C", shortAnswer) with { Upgrade = upgrade.Step },
                    MathItem("B") with { Requires = "A" },
                    Model("D", blocked) with { Requires = "B", MinimumTime = Seconds(5), Slice = Seconds(5) }])));
            Check(result.Items[1].Body == "answer" && upgrade.Calls == 1 && blocked.Calls == 0 &&
                result.Items.Skip(2).All(i => i.Reason == EndReason.BlockedByUpstream) &&
                result.Charged is { Models: 2, Tools: 1 });
        });

        await Case("slot.wait", async () =>
        {
            var slot = new ExecutionSlot(TimeProvider.System, TimeSpan.FromMilliseconds(100));
            using var abandoned = slot.TryAcquire()!;
            using var next = await slot.AcquireAsync(Seconds(1), default);
            Check(next != null && abandoned.Status == ExecutionSlot.State.Expired && next.Commit());
            using var cancelled = new CancellationTokenSource();
            var wait = slot.AcquireAsync(Seconds(3), cancelled.Token);
            cancelled.Cancel();
            try { await wait; throw new Exception("cancel ignored"); }
            catch (OperationCanceledException) when (cancelled.IsCancellationRequested) { }
            Check(slot.TryAcquire() == null);
        });

        await Case("request.handover", async () =>
        {
            var core = new AnswerOrchestrator();
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var previous = RunBatch(core, One, Model("A", new(action: () => { started.SetResult(); return release.Task; })));
            await started.Task;
            var current = RunBatch(core, One, Model("B", new()) with { Slice = Seconds(5) });
            Check((await previous).Reason == EndReason.Superseded);
            await Task.Delay(350);
            release.SetResult();
            Check((await current).Completion == Completion.Full);
        });

        await Case("budget.atomic", async () =>
        {
            var key = new RequestKey(Guid.NewGuid(), 1);
            var items = Enumerable.Range(1, 32).Select(n => Direct(n.ToString()) with { Cap = Two }).ToArray();
            var ledger = new BudgetLedger(key, One, items);
            var ids = items.Select(i => new EffectId(key, i.Id, 1)).ToArray();
            var clock = new Clock();
            var slot = new ExecutionSlot(clock, Seconds(1));
            Check(!ledger.Reserve(ids[0], Two, true));
            Check(ledger.Reserve(ids[0], One, true));
            using var first = slot.TryAcquire()!;
            var attempts = await Task.WhenAll(ids.Skip(1).Select(id => Task.Run(() => ledger.Reserve(id, One))));
            Check(attempts.Count(x => x) == 1 && !ledger.Reserve(ids[0], One));
            first.Dispose();
            var winner = ids[Array.IndexOf(attempts, true) + 1];
            Check(ledger.Settle(winner, EffectState.Unknown) && !ledger.Settle(winner, EffectState.ConfirmedNotApplied));
            Check(ledger.Charged == One && !ledger.Reserve(winner, default));
            var paid = One with { Cost = 2 };
            var billing = new BudgetLedger(key, paid, [items[0] with { Cap = paid }]);
            Check(billing.Reserve(ids[0], paid) && billing.Settle(ids[0], EffectState.Unknown, 0, 0, 0) &&
                billing.Charged == paid);
            var other = new BudgetLedger(key, One, items);
            using var expired = slot.TryAcquire()!;
            Check(other.Reserve(ids[0], One));
            clock.Advance(1);
            Check(!expired.Commit() && expired.Status == ExecutionSlot.State.Expired);
            Check(other.Settle(ids[0], EffectState.ConfirmedNotApplied) && other.Charged == default);
            using var lease = slot.TryAcquire()!;
            Check(lease.Commit() && !lease.Commit());
            clock.Advance(5);
            Check(slot.TryAcquire() == null);
            lease.Dispose();
            using var next = slot.TryAcquire()!;
            Check(next.Commit() && other.Reserve(ids[1], One));
            var settled = await Task.WhenAll(Enumerable.Range(0, 32).Select(_ => Task.Run(() =>
                other.Settle(ids[1], EffectState.ConfirmedNotApplied))));
            Check(settled.Count(x => x) == 1 && other.Charged == default);
        });

        await Case("budget.fair", async () =>
        {
            var clock = new Clock();
            var core = new AnswerOrchestrator(time: clock);
            var hard = new Backend(StopReason.Length, () => { clock.Advance(3); return Task.CompletedTask; });
            var easy = new Backend();
            var hog = new Backend(StopReason.Length, () => { clock.Advance(12); return Task.CompletedTask; });
            var tight = await core.RunBatchAsync(Limits(Two) with { Processing = Seconds(13) }, (_, _) =>
                Task.FromResult(new CapturedBatch("v", [
                    Model("hog", hog) with { Slice = Seconds(20), MinimumTime = Seconds(1), Upgrade = easy.Step },
                    Model("last", easy) with { MinimumTime = Seconds(1) }])));
            Check(tight.Items[0].Reason == EndReason.Deadline && tight.Items[1].Body == "answer" && easy.Calls == 1);
            easy = new Backend();
            var items = Enumerable.Range(1, 10).Select(i => Model(i.ToString(), i <= 3 ? hard : easy)
                with { MinimumTime = Seconds(1), Upgrade = easy.Step }).ToArray();
            var budget = new Budget(10, Input: 100, Output: 100, Upgrades: 1);
            var denied = await RunBatch(core, budget with { Models = 9 }, items);
            Check(denied.Reason == EndReason.Budget && hard.Calls == 0);
            var result = await RunBatch(core, budget, items);
            Check(result.Completion == Completion.Partial && result.Charged.Models == 10 && easy.Calls == 7 &&
                result.Items.Take(3).All(i => i.Reason == EndReason.Deadline) &&
                result.Items.Skip(3).All(i => i.Body == "answer"));
        });

        await Case("budget.blocked", async () =>
        {
            var result = await RunBatch(new(), new(Tools: 3), MathItem("A", 0),
                MathItem("B") with { Requires = "A" }, MathItem("C"));
            Check(result.Items[1].Reason == EndReason.BlockedByUpstream && result.Charged.Tools == 2 &&
                result.Items[2].Body == "3");
        });

        await Case("request.mixed", async () =>
        {
            var core = new AnswerOrchestrator();
            core.Session.Publish(Snapshot("old"));
            var wrong = await RunBatch(core, default, Direct("unrelated"));
            Check(wrong.Items[0].Body == null && wrong.Reason == EndReason.Failed);
            var model = new Backend();
            var result = await core.RunBatchAsync(Limits(One with { Tools = 3 }), (_, _) =>
            {
                core.Session.Publish(Snapshot("new"));
                return Task.FromResult(new CapturedBatch("input", [Direct("1"), MathItem("2",0),
                    Model("3", model), MathItem("4",0), MathItem("5")]));
            });
            Check(result.Version.Knowledge == "old" && result.InputVersion == "input" &&
                result.Items.Select(i => i.Body).SequenceEqual(["old", null, "answer", null, "3"]) &&
                result.Items.Where(i => i.Body == null).Select(i => i.Id).SequenceEqual(["2","4"]) &&
                result.Completion == Completion.Partial && result.Delivery == DeliveryState.NotAttempted &&
                result.Charged is { Models: 1, Tools: 3, Input: 5 });
        });

        await Case("request.clocks", async () =>
        {
            var clock = new Clock();
            var core = new AnswerOrchestrator(time: clock);
            var model = new Backend();
            var result = await core.RunBatchAsync(Limits(One), (key, _) =>
            {
                Check(core.Session.Latest?.Key == key);
                clock.Advance(30);
                return Task.FromResult(new CapturedBatch("v", [Model("x", model)]));
            }, prepare: (_, _, _) => { clock.Advance(4); return Task.CompletedTask; });
            Check(result.Interaction == Seconds(30) && result.Processing == Seconds(4) &&
                result.Lifetime == Seconds(34) && result.Completion == Completion.Full);
            var late = await core.RunBatchAsync(Limits(One) with { Lifetime = Seconds(32) }, (_, _) =>
            {
                clock.Advance(30);
                return Task.FromResult(new CapturedBatch("v", [Model("x", model)]));
            }, prepare: (_, _, _) => { clock.Advance(3); return Task.CompletedTask; });
            Check(late.Reason == EndReason.Deadline && model.Calls == 1);
        });

        await Case("request.revoke", async () =>
        {
            var core = new AnswerOrchestrator();
            core.Session.Publish(Snapshot("old"));
            var model = new Backend(action: () => { core.Session.Revoke(Snapshot("replacement")); return Task.CompletedTask; });
            var result = await RunBatch(core, One, Direct("first"), Model("m", model));
            Check(result.Reason == EndReason.Revoked && result.Items.All(i => i.Body == null) &&
                core.Session.Latest == null && result.Charged.Models == 1);
        });

        await Case("snapshot.release", async () =>
        {
            var core = new AnswerOrchestrator();
            var old = PublishOld(core);
            var building = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            async Task Build() { await building.Task; core.Session.Publish(Snapshot("new")); }
            var publisher = Build();
            var history = await RunBatch(core, default, Direct("1"));
            Check(history.Items[0].Body == "old" && !publisher.IsCompleted);
            building.SetResult();
            await publisher;
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            Check(!old.IsAlive && history.Version.Knowledge == "old");
            GC.KeepAlive(core);
        });

        await Case("request.late", async () =>
        {
            var core = new AnswerOrchestrator();
            core.Session.Publish(Snapshot("current"));
            var unsent = new Backend();
            var step = unsent.Step;
            var cancelled = await RunBatch(core, One, Model("cancel", unsent) with
            {
                Step = step with { Acquire = ct =>
                {
                    core.Session.Cancel(core.Session.Latest!.Key);
                    return step.Acquire(ct);
                }}
            });
            Check(cancelled.Reason == EndReason.Cancelled && unsent.Calls == 0 && cancelled.Charged == default);
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var model = new Backend(action: () => { started.SetResult(); return release.Task; });
            var previous = RunBatch(core, Two, Model("old", model) with { Upgrade = model.Step });
            await started.Task;
            var now = await RunBatch(core, default, Direct("new"));
            var old = await previous;
            core.Session.Cancel(old.Key);
            var after = RunBatch(core, One, Model("after", new()));
            release.SetResult();
            var resumed = await after;
            Check(resumed.Completion == Completion.Full && resumed.Charged.Models == 1);
            Check(old.Reason == EndReason.Superseded && old.Charged.Models == 1 && old.Items[0].Body == null &&
                now.Key.Generation > old.Key.Generation && now.Items[0].Body == "current" &&
                core.Session.Latest?.Terminal == resumed && model.Calls == 1);
        });

        await Case("request.slow", async () =>
        {
            var core = new AnswerOrchestrator();
            var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var consumer = Task.Run(async () =>
            {
                await entered.Task;
                var first = core.Session.Latest!;
                paused.SetResult();
                await resume.Task;
                var last = core.Session.Latest!;
                return (first, last);
            });
            var backend = new Backend(action: () => { entered.SetResult(); return paused.Task; }, frames: 20000);
            var batch = RunBatch(core, One with { Tools = 3 }, MathItem("first"), Model("flood", backend),
                MathItem("third"), MathItem("last"));
            RequestResult result;
            try
            {
                await paused.Task.WaitAsync(Seconds(2));
                result = await batch.WaitAsync(Seconds(4));
                Check(!consumer.IsCompleted && result.Completion == Completion.Full &&
                    result.Charged is { Models: 1, Tools: 3, Input: 5 } &&
                    result.Items[1].Model?.ReasoningChars == 20000 && core.PeakBufferedFrames is > 0 and <= 16);
            }
            finally { resume.TrySetResult(); }
            var (before, after) = await consumer;
            Check(before is { Revision: 1, Items.Count: 1, Terminal: null } &&
                after is { Revision: 5, Items.Count: 4 } && after.Key == before.Key &&
                ReferenceEquals(after.Terminal, result) && ReferenceEquals(after, core.Session.Latest));
            var (run, _) = core.Session.Begin(default);
            using (run)
            {
                var first = result with { Key = run.Key };
                var commits = await Task.WhenAll(Enumerable.Range(0, 64).Select(i => Task.Run(() =>
                    core.Session.Commit(run, first with { InputVersion = i.ToString() }))));
                Check(commits.All(c => ReferenceEquals(c, commits[0])) && core.Session.Latest?.Revision == 1);
            }
        });

        await Case("budget.retry", async () =>
        {
            var core = new AnswerOrchestrator();
            var shortAnswer = new Backend(StopReason.Length);
            var retry = new Backend();
            var result = await RunBatch(core, new(4, Input: 40, Output: 40, Upgrades: 4),
                Model("x", shortAnswer) with { Upgrade = retry.Step }, Model("y", shortAnswer) with { Upgrade = retry.Step });
            Check(retry.Calls == 1 && shortAnswer.Calls == 2 && result.Charged is { Models: 3, Upgrades: 1 });
            var key = new RequestKey(Guid.NewGuid(), 1);
            var retryItems = Enumerable.Range(0, 32).Select(n => Direct(n.ToString()) with { Cap = Two }).ToArray();
            var ledger = new BudgetLedger(key, new(32, Input: 320, Output: 320, Upgrades: 32), retryItems);
            var accepted = await Task.WhenAll(retryItems.Select(i => Task.Run(() =>
                ledger.Reserve(new(key, i.Id, 2), One with { Upgrades = 1 }))));
            Check(accepted.Count(x => x) == 1 && ledger.Charged.Upgrades == 1);
            var broken = new Backend(action: () => throw new IOException());
            var unknown = await RunBatch(core, Two, Model("z", broken) with { Upgrade = retry.Step });
            Check(unknown.Charged == One && broken.Calls == 1 && retry.Calls == 1);
        });
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference PublishOld(AnswerOrchestrator core)
    {
        var snapshot = Snapshot("old");
        core.Session.Publish(snapshot);
        return new(snapshot.AuthorizedAnswers);
    }
}
