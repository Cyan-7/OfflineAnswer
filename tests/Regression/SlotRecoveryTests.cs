using System.Net.Http.Json;
using System.Net;
using System.Text.Json;
using OfflineAnswer;
using OfflineAnswer.Foundations;

internal static class SlotRecoveryTests
{
    private sealed class NetworkAudit : System.Diagnostics.Tracing.EventListener
    {
        internal int Requests;
        protected override void OnEventSourceCreated(System.Diagnostics.Tracing.EventSource source)
        {
            if (source.Name == "System.Net.Http")
                EnableEvents(source, System.Diagnostics.Tracing.EventLevel.Informational);
        }
        protected override void OnEventWritten(System.Diagnostics.Tracing.EventWrittenEventArgs args)
        {
            if (args.EventName == "RequestStart") Interlocked.Increment(ref Requests);
        }
    }

    private sealed class Clock : TimeProvider
    {
        public long Seconds;
        public override long TimestampFrequency => 1;
        public override long GetTimestamp() => Seconds;
    }

    private sealed class Handler(Func<int, HttpResponseMessage> reply) : HttpMessageHandler
    {
        private int calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Check(request.RequestUri!.AbsolutePath == "/slots", "wrong endpoint");
            return Task.FromResult(reply(++calls));
        }
    }

    private static void Check(bool value, string reason)
    {
        if (!value) throw new Exception(reason);
    }

    private static void Reject<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new Exception("Expected " + typeof(T).Name);
    }

    internal static async Task Run(string? assets = null)
    {
        string? file = assets == null ? null : Environment.GetEnvironmentVariable("KIT_RESULTS");
        async Task Case(string id, Func<Task> action)
        {
            string status = "fail";
            try { await action(); status = "pass"; }
            finally
            {
                Console.WriteLine($"slot.{id} {status}");
                if (file != null) File.AppendAllText(file, $"slot.{id} {status}\n");
            }
        }
        static TimeSpan S(int n) => TimeSpan.FromSeconds(n);
        static SlotDrain Drain() => new(S(15), S(8));
        static SlotSample Parse(string body)
        {
            using var doc = JsonDocument.Parse(body);
            return SlotDrain.Parse(doc.RootElement);
        }
        const string idle = """[{"id":0,"is_processing":false}]""";
        await Case("states", async () =>
        {
            Check(Parse(idle).State == SlotState.Idle, "target idle");
            foreach (string body in new[] { "[]", "[{}]", """[{"id":1,"is_processing":false}]""",
                """[{"is_processing":true},{"is_processing":false}]""", """{"status":"ok"}""" })
                Check(Parse(body).State == SlotState.Unknown, "untrusted idle");
            var busy = Parse("""[{"id":0,"is_processing":true,"next_token":[{"has_next_token":true,"n_decoded":12}]}]""");
            Check(busy == new SlotSample(SlotState.Draining, 12), "busy");
            var drain = Drain();
            var prefill = Drain();
            for (int i = 0; i < 12; i++)
            {
                var sample = Parse($"[{{\"is_processing\":true,\"n_prompt_tokens_processed\":{i},\"next_token\":[{{\"n_decoded\":0}}]}}]");
                Check(sample.Prompt == i && prefill.Observe(sample, S(i), S(0)) == null, "prefill stalled");
            }
            foreach (int t in new[] { 0, 3, 6 }) Check(drain.Observe(busy, S(t), S(0)) == null, "early stall");
            Check(drain.Observe(busy, S(9), S(0))?.State == SlotState.Stalled, "stall evidence");
            var uri = new Uri("http://127.0.0.1/");
            using var http = new HttpClient(new Handler(n => n switch
            {
                1 => throw new HttpRequestException(),
                2 => new(HttpStatusCode.InternalServerError),
                3 => new() { Content = new StringContent("bad json") },
                _ => new() { Content = new StringContent(idle) }
            }));
            using var huge = new HttpClient(new Handler(_ => new() { Content = new StringContent(new string('x', 262145)) }));
            var oversized = await new SlotDrain(TimeSpan.FromMilliseconds(250), S(8)).WaitAsync(huge, uri, default, () => null);
            Check(oversized.State == SlotState.Unknown, "oversize is not a connection failure");
            var recovered = await Drain().WaitAsync(http, uri, default, () => null);
            Check(recovered is { State: SlotState.Idle, Probes: 4 }, "transient recovery");
            using var dead = new HttpClient(new Handler(_ => throw new HttpRequestException()));
            var unreachable = await new SlotDrain(TimeSpan.FromMilliseconds(300), S(8)).WaitAsync(dead, uri, default, () => null);
            Check(unreachable.State == SlotState.Unreachable, "unreachable");
            Check((await Drain().WaitAsync(http, uri, new CancellationToken(true), () => null)).State == SlotState.Exited, "exit");
        });
        await Case("drain", () =>
        {
            var drain = Drain();
            for (int i = 0; i < 15; i++)
                Check(drain.Observe(new(SlotState.Draining, i), S(i), S(0)) == null, "slow drain killed");
            Check(drain.Observe(new(SlotState.Draining, 15), S(15), S(0))?.Reason == "CancelDrainBudgetExceeded", "hard limit");
            drain = Drain();
            for (int i = 0; i <= 10; i++)
                Check(drain.Observe(new(SlotState.Draining, 1), S(i), S(i)) == null, "CPU progress ignored");
            Check(drain.Observe(new(SlotState.Idle), S(11), null)?.State == SlotState.Idle, "late idle");
            return Task.CompletedTask;
        });
        await Case("budget", async () =>
        {
            var clock = new Clock();
            var batch = new RecoveryBudget(clock);
            batch.ForLaunch(true, 1);
            clock.Seconds = 600;
            Check(batch.ForLaunch(true, 1) == S(180), "normal vision mount expired");
            batch.RequireRecovery();
            Check(batch.ForLaunch(true, 1) == S(180), "late first recovery");
            clock.Seconds = 800;
            Reject<EngineStartException>(() => batch.ForLaunch(false, 2));
            Check(batch.ForLaunch(false, 1) == S(180), "normal load charged to recovery");
            string load = Guid.NewGuid().ToString();
            Check(ReferenceEquals(EngineSession.LaunchBudget(load), EngineSession.LaunchBudget(load)), "warmup quota split");
            clock.Seconds = 0;
            var budget = new RecoveryBudget(clock);
            int count = 0;
            Parallel.For(0, 40, i =>
            {
                try { budget.Reserve(true); Interlocked.Increment(ref count); }
                catch (EngineStartException e) when (e.Fault == EngineFault.RecoveryLimit) { }
            });
            Check(count == 3, "GPU attempts multiplied");
            clock.Seconds = 100;
            Check(budget.Reserve(false) == S(80), "deadline reset");
            Reject<EngineStartException>(() => budget.Reserve(false));
            using var parent = new RequestAccounting();
            using var child = new RequestAccounting();
            Check(ReferenceEquals(parent.Recovery, child.Recovery), "nested budget");
            var slot = new EngineSlot();
            var first = new TaskCompletionSource();
            var second = new TaskCompletionSource();
            slot.Track(first.Task);
            slot.Track(second.Task);
            second.SetResult();
            try { await slot.WaitForExitAsync(TimeSpan.FromMilliseconds(100), default); throw new Exception("old exit lost"); }
            catch (EngineBusyException) { }
            first.SetResult();
            await slot.WaitForExitAsync(S(1), default);
        });
        await Case("yield", async () =>
        {
            using var lease = RuntimeGuard.EnterForeground();
            var page = RuntimeGuard.YieldPageAsync(default);
            Check(!page.IsCompleted, "no foreground preference");
            await page.WaitAsync(S(3));
            using var cancel = new CancellationTokenSource();
            cancel.Cancel();
            try { await RuntimeGuard.YieldPageAsync(cancel.Token); throw new Exception("cancel ignored"); }
            catch (OperationCanceledException) { }
        });
        await Case("capabilities", async () =>
        {
            var profile = new RuntimeProfileStore(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")));
            var now = DateTimeOffset.UtcNow;
            string key = Guid.NewGuid().ToString();
            profile.RecordFailure(key, EngineFault.EnvironmentChanged, 1, now);
            Check(!profile.Blocked(key, 1, now), "environment change polluted GPU cooldown");
            Check(EngineProbe.Woke(5000, 12000) && !EngineProbe.Woke(100, 120), "sleep detection");
            Check(EngineProbe.ReadContext("srv load_model: initializing, n_slots = 1, n_ctx_slot = 2048, kv_unified = 'false'") == 2048, "slot ctx");
            Check(EngineProbe.ReadContext("llama_context: n_ctx = 4096") == 4096, "legacy ctx");
            foreach (var flag in new[] { "--fit", "--fit-target", "--lazy-mode", "--reasoning-budget" })
                Reject<EngineStartException>(() => EngineProbe.SupportedArgs("--offline", [flag, "1"]));
            var gpu = new GpuProbe("test", 1, 1000, 900, true, Driver: 1);
            Check(!EngineProbe.DeviceValid(gpu, [gpu with { Driver = 2 }]), "stale driver");
            Check(EngineProbe.SupportedArgs("--offline", ["--load-mode","auto","--offline"]).SequenceEqual(["--offline"]), "optional flag");
            Reject<EngineStartException>(() => EngineProbe.SupportedArgs("--load-mode", ["--load-mode"]));
            Reject<EngineStartException>(() => EngineProbe.SupportedArgs("--offline-extra", ["--offline"]));
            if (assets == null) return;
            string engine = Path.Combine(assets, "engine");
            using var timeout = new CancellationTokenSource(S(90));
            var plan = FoundationRegistry.CpuPlan;
            using var session = new EngineSession(new(plan, "cpu", null, 0), false) { LoadId = "slot-test" };
            await session.StartAsync(engine, Path.Combine(assets, "model.gguf"), "slot-test", "", timeout.Token);
            Check(session.ActualContext == plan.EffectiveContextSize, "live context not observed");
            session.BeginRequest();
            Check(await session.WaitForIdleSlotAsync(), "real engine slot");
            using (var message = new HttpRequestMessage(HttpMethod.Post, new Uri(session.Address, "completion"))
            {
                Content = JsonContent.Create(new { prompt = "Count from one to a hundred", stream = true, n_predict = 128 })
            })
            using (var response = await session.Client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, timeout.Token))
            {
                response.EnsureSuccessStatusCode();
                using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
                Check(await stream.ReadAsync(new byte[128], timeout.Token) > 0, "no actual stream");
                bool observed = false;
                for (int i = 0; i < 20 && !observed; i++)
                {
                    var body = await session.Client.GetStringAsync(new Uri(session.Address, "slots"), timeout.Token);
                    observed = Parse(body) is { State: SlotState.Draining, Tokens: > 0 };
                    if (!observed) await Task.Delay(50, timeout.Token);
                }
                Check(observed, "no live token observation");
            }
            Check(await session.WaitForIdleSlotAsync(), "real cancel drain");
        });
        await Case("fallback", async () =>
        {
            var clock = new Clock();
            var gate = new LoadAdmission(clock);
            MemorySnapshot Read() => new(2048, 4096, 2048, 4096);
            MemorySnapshot Tight() => new(3850, 4096, 3850, 4096);
            Reject<EngineStartException>(() => gate.Enter("same", Tight, 3600, 400));
            using (gate.Enter("same", Tight, 2950, 400)) { }
            var lease = gate.Enter("gpu", Read, 1024, 64);
            Reject<EngineStartException>(() => gate.Enter("cpu", Read, 800, 128));
            lease.Dispose();
            lease.Dispose();
            Reject<EngineStartException>(() => gate.Enter("cpu", Read, 800, 128));
            clock.Seconds = 4;
            using (gate.Enter("cpu", Read, 800, 128)) { }
            Reject<EngineStartException>(() => gate.Enter("cpu", () => new(4096, 8192, 128, 4096), 100, 100));
            var plan = FoundationRegistry.CpuPlan;
            var cpu = new PlanCandidate(plan, "test", null, 0);
            var failed = new PlanCandidate(plan with { Tier = AccelerationTier.HighVram }, "test",
                new GpuProbe("missing", 0, 4096, 3000, true), 3000);
            Check(!InferencePlanner.SkipAfter(failed, failed, EngineFault.EnvironmentChanged), "wake excluded GPU");
            foreach (var fault in new[] { EngineFault.Incompatible, EngineFault.RecoveryLimit })
                Check(InferencePlanner.SkipAfter(failed, failed, fault) && !InferencePlanner.SkipAfter(failed, cpu, fault), "lost CPU fallback");
            Check(InferencePlanner.SkipAfter(failed, failed, EngineFault.Device) &&
                !InferencePlanner.SkipAfter(failed, cpu, EngineFault.Device), "device failure should allow CPU");
            if (assets == null) return;
            string engine = Path.Combine(assets, "engine");
            using var timeout = new CancellationTokenSource(S(30));
            using var request = new RequestAccounting();
            using var audit = new NetworkAudit();
            using var badGpu = new EngineSession(failed, false) { LoadId = "missing-device" };
            try { await badGpu.StartAsync(engine, Path.Combine(assets, "model.gguf"), "test", "", timeout.Token);
                throw new Exception("missing device accepted"); }
            catch (EngineStartException e) when (e.Fault == EngineFault.Device) { }
            using var lowCpu = new EngineSession(cpu, false)
            {
                LoadId = badGpu.LoadId, Attempt = 2, Admission = new LoadAdmission(clock),
                ReadMemory = () => new(128, 4096, 64, 4096)
            };
            try
            {
                await lowCpu.StartAsync(engine, Path.Combine(assets, "model.gguf"), "test", "", timeout.Token);
                throw new Exception("unsafe CPU startup");
            }
            catch (EngineStartException e) when (e.Fault == EngineFault.Memory)
            {
                Check(lowCpu.ProcessId == null && e.Message.Contains("内存") && audit.Requests == 0, "offline fallback leaked");
            }
            string fileName = Path.GetTempFileName();
            try
            {
                using var broken = new EngineSession(cpu, false) { LoadId = "broken-model" };
                try { await broken.StartAsync(engine, fileName, "test", "", timeout.Token);
                    throw new Exception("bad model accepted"); }
                catch (EngineStartException) { Check(broken.Exited, "failed model still running"); }
            }
            finally { File.Delete(fileName); }
            // Positive control for the audit, independent of whether the broken model exited before /health.
            using (var http = new HttpClient(new Handler(_ => new())))
                using (await http.GetAsync("http://127.0.0.1/slots")) { }
            Check(audit.Requests > 0, "HTTP audit not active");
            for (int i = 0; i < 3; i++) request.Recovery.Reserve(false);
            request.Recovery.RequireRecovery();
            var stopped = await FoundationRegistry.RunLocalAsync(engine, Path.Combine(assets, "model.gguf"),
                "test", S(30), timeout.Token);
            Check(stopped.Reason == OfflineAnswer.Contracts.StopReason.Failed && stopped.Delivered == null,
                "recovery exception escaped structured result");
        });
    }
}
