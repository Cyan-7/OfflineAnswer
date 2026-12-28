using OfflineAnswer;
using System.Diagnostics;
using System.Text;

internal static class AdaptiveTests
{
	private static void Check(bool condition, string message)
	{
		if (!condition) throw new Exception(message);
	}

	internal static async Task Run()
	{
		var temp = Directory.CreateTempSubdirectory("oa-scheduler-");
		try
		{
			var now = DateTimeOffset.UtcNow.AddMinutes(-10);
			var profiles = new RuntimeProfileStore(temp.FullName);
			var gpu = new GpuProbe("RTX 3050 Laptop", 0x10DE, 4096, 3550, true, Driver: 1, BudgetMiB: 3980, Device: "Vulkan1");
			var integrated = new GpuProbe("Intel GPU", 0x8086, 128, 64, false, 6144, Device: "Vulkan0");
			var matched = HardwareProfile.MatchDevices([gpu, integrated], HardwareProfile.ParseDevices(
				"  Vulkan0: Intel GPU (6144 MiB, 4096 MiB free)\n  Vulkan1: RTX 3050 Laptop (4096 MiB, 3900 MiB free)"));
			Check(matched.Count == 2 && matched[1].Device == "Vulkan1" && matched[1].FreeVramMiB == 3550, "Device/budget mismatch");
			var topology = new CpuTopology(16, 12, 4);
			CheckScheduling(integrated, gpu, topology, profiles, now);
			var p400 = new GpuProbe("NVIDIA Quadro P400", 0x10DE, 2048, 1850, true);
			var hybrid = HardwareProfile.MatchDevices([integrated, p400], HardwareProfile.ParseDevices(
				"  Vulkan0: Quadro P400 (2048 MiB, 1800 MiB free)\r\n  Vulkan1: Intel GPU (6144 MiB, 4096 MiB free)"));
			Check(hybrid.Count == 2 && hybrid[0].Name == p400.Name && hybrid[0].Device == "Vulkan0" &&
				hybrid[0].FreeVramMiB == 1800 && hybrid[1].Device == "Vulkan1", "Vendor alias or reversed Vulkan order lost");
			Check(HardwareProfile.MatchDevices([integrated, p400], HardwareProfile.ParseDevices(
				"Vulkan0: Quadro P4000 (8192 MiB, 7200 MiB free)")).Count == 0, "Matched a different GPU by substring");
			List<PlanCandidate> HybridPlans() => InferencePlanner.Candidates(hybrid, true, topology, 0, false, 12288,
				2614, 642, 8192, "auto", "hybrid", true, profiles, now);
			var igpu = HybridPlans().First(c => c.Gpu?.Device == "Vulkan1");
			var history = new PerformanceHistory { ValidSamples = 3, Completed = 3, GenTps = 4.2, LastValid = now.AddDays(-2), Updated = now };
			profiles.RecordSuccess(igpu.BackendKey, history, []);
			var discrete = HybridPlans()[0];
			Check(discrete.Gpu?.Device == "Vulkan0" && discrete.Plan.GpuLayers == "auto" && !discrete.Plan.OffloadMmproj,
				"Known iGPU starved the untried discrete card or overcommitted VRAM");
			profiles.RecordSuccess(discrete.BackendKey, history with { GenTps = 3 }, []);
			Check(HybridPlans()[0].Gpu?.Device == "Vulkan1", "Ignored measured rates for the same tier");
			hybrid[0] = hybrid[0] with { FreeVramMiB = 900 };
			Check(HybridPlans().All(c => c.Gpu?.Device != "Vulkan0"), "Tried a 2 GiB card under memory pressure");
			Check(topology.Threads(0, false) == (4, 12) && topology.Threads(0, true) == (2, 12)
				&& topology.Threads(5, false) == (5, 5) && new CpuTopology(1, 1, 1).Threads(0, true) == (1, 1), "CPU topology or thread override");
			List<PlanCandidate> Plans(int size = 1222, string mode = "auto", bool image = false, GpuProbe? card = null,
				long ram = 12288, int ctx = 8192) => InferencePlanner.Candidates([card ?? gpu], true, topology, 0, false,
					ram, size, 638, ctx, mode, "machine", image, profiles, now);
			var list = Plans();
			var other = gpu with { Name = "Secondary", Device = "Vulkan2", DeviceId = 42 };
			var both = InferencePlanner.Candidates([gpu, other], true, topology, 0, false, 12288,
				1222, 638, 8192, "auto", "machine", false, profiles, now);
			Check(both[1].Plan.DeviceArg == "Vulkan2" && both[1].Plan.Tier == AccelerationTier.HighVram,
				"Secondary GPU skipped before degrading the primary");
			var high = list[0];
			var reduced = list[1];
			var safe = list[2];
			var cpu = list[3];
			foreach (var (file, floor) in new[] { (AppSettings.SmallModel, 512), (AppSettings.DefaultModel, 384) })
			{
				var manual = InferencePlanner.Candidates([], false, topology, 4, false, 12288, 1222, 638,
					8192, "cpu", "machine", false, profiles, now, file).Single();
				Check(AdaptivePolicy.Budget(manual.Plan, false, new()) >= floor &&
					AdaptivePolicy.Budget(manual.Plan, false, new() { Budget = 160 }) == floor,
					"Stored low budget overrode the model quality floor");
			}
			Check(high.Plan.Tier == AccelerationTier.HighVram && Plans(2614)[0].Plan.Tier == AccelerationTier.ConstrainedVram,
				"Model footprint must change the initial tier");
			Check(Plans(mode: "cpu").Single().Plan == cpu.Plan && Plans(mode: "gpu").All(c => c.Plan.UseGpu), "Pinned device changed");
			Check(Plans(card: integrated)[0].Plan.UseGpu && !Plans(card: integrated, ram: 3500)[0].Plan.UseGpu, "UMA must respect RAM pressure");
			Check(Plans(ctx: 1024).All(c => c.Plan.EffectiveContextSize <= 1024), "Raised user context");
			Check(Plans(card: gpu with { Measured = false })[0].Plan.GpuLayers == "auto", "Pinned all layers using process-only estimate");
			Check(AdaptivePolicy.Budget(safe.Plan, true, new()) == 0 &&
				AdaptivePolicy.Budget(high.Plan, true, new() { Budget = 1024 }) == 0 &&
				AdaptivePolicy.Budget(safe.Plan, false, new()) == 256 &&
				AdaptivePolicy.Budget(cpu.Plan, false, new() { Budget = 5 }) == 256, "Quality floor or context limit");
			_ = AdaptivePolicy.Observe(new(), new() { GeneratedTokens = 64, GenTps = 9 }, safe.Plan, true, now);
			Check(Plans(card: gpu with { FreeVramMiB = 1000 }).Single().Plan.Tier == AccelerationTier.CpuOnly, "VRAM pressure ignored");
			var safeArgs = safe.Plan.BuildExtraArgs(true, true);
			Check(safe.Plan.FlashAttn == "off" && safe.Plan.CacheV == "f16" && safeArgs.Contains("--no-mmproj-offload")
				&& safeArgs.Contains("Vulkan1") && safe.Plan.EffectiveContextSize == 2048, "Incompatible safe plan");
			Check(high.Stats(false) != high.Stats(true) && high.Stats(false) != reduced.Stats(false)
				&& high.Stats(false) != Plans(card: gpu with { Driver = 2 })[0].Stats(false), "Sample isolation");
			Check(InferencePlanner.Classify("quantized V cache requires flash_attn to be enabled") == EngineFault.FlashAttention
				&& InferencePlanner.Classify("VK_ERROR_OUT_OF_DEVICE_MEMORY") == EngineFault.Memory
				&& InferencePlanner.Classify("invalid GGUF") == EngineFault.Model
				&& InferencePlanner.Classify("VK_ERROR_DEVICE_LOST") == EngineFault.Device, "Failure classification");
			Check(InferencePlanner.SkipAfter(high, reduced, EngineFault.FlashAttention)
				&& !InferencePlanner.SkipAfter(high, safe, EngineFault.FlashAttention)
				&& InferencePlanner.SkipAfter(high, safe, EngineFault.Device)
				&& !InferencePlanner.SkipAfter(high, cpu, EngineFault.Device)
				&& !InferencePlanner.SkipAfter(high, cpu, EngineFault.Timeout)
				&& InferencePlanner.SkipAfter(high, reduced, EngineFault.Timeout)
				&& InferencePlanner.SkipAfter(high, cpu, EngineFault.Model), "Failure routing");
			profiles.RecordFailure(high.Fault(EngineFault.Memory, false), EngineFault.Memory, 2500, now);
			Check(Plans(card: gpu with { FreeVramMiB = 3000 })[0].Plan.Tier == AccelerationTier.ConstrainedVram
				&& Plans()[0].Plan.Tier == AccelerationTier.HighVram && Plans(image: true)[0].Plan.UseGpu,
				"Transient pressure was forgotten or permanently locked");
			profiles.RecordFailure(high.Fault(EngineFault.FlashAttention, false), EngineFault.FlashAttention, 3550, now);
			Check(Plans()[0].Plan.Tier == AccelerationTier.SafeGpu, "Replayed FA failure");
			profiles = new(temp.FullName);
			Check(Plans()[0].Plan.Tier == AccelerationTier.SafeGpu && Plans(mode: "gpu")[0].Plan.Tier == AccelerationTier.HighVram,
				"Failure persistence/override");
			Check(!profiles.Blocked(high.Fault(EngineFault.FlashAttention, false), 3550, now.AddDays(8)), "Missing re-probe");
			var sample = new InferenceMetrics { GeneratedTokens = 160, GenTps = 5, FirstTokenMs = 200, FirstAnswerMs = 22000, TotalMs = 24000 };
			var h = new PerformanceHistory();
			PerformanceHistory Next(InferenceMetrics metrics) => AdaptivePolicy.Observe(h, metrics, high.Plan, false, now);
			h = Next(new() { GeneratedTokens = 3, GenTps = 500 });
			h = Next(new() { GeneratedTokens = 160, GenTps = 100, Retried = true });
			Check(h.ValidSamples == 0 && h.GenTps == 0 && h.Retries == 1, "Short or retry polluted throughput");
			h = Next(sample);
			h = Next(sample);
			Check(h.Budget == 1024, "Too early to downgrade");
			h = Next(sample);
			Check(h.Budget == 768, "Budget not rate limited");
			for (int i = 0; i < 10; i++) h = Next(sample);
			Check(h.Budget == 768, "No cooldown");
			now = now.AddSeconds(50);
			h = Next(sample);
			Check(h.Budget == 576 && InferencePlanner.PreferCpu(h, h with { GenTps = 8 }, now)
				&& !InferencePlanner.PreferCpu(h, h with { GenTps = 3 }, now), "No recovery or wrong CPU comparison");
			for (int i = 0; i < 24; i++)
			{
				now = now.AddSeconds(3);
				h = Next(new() { GeneratedTokens = 200, GenTps = 150 });
			}
			Check(h.Budget > 576, "Did not regain quality after sustained recovery");
			profiles.RecordSuccess(high.Stats(false), h, high.Risks(false));
			profiles.Flush();
			profiles = new(temp.FullName);
			Check(profiles.History(high.Stats(false), now).Budget == h.Budget && Plans()[0].Plan == high.Plan, "Successful recovery not saved");
			string path = Path.Combine(temp.FullName, RuntimeProfileStore.FileName);
			CheckProfiles(path, high, profiles);
			File.WriteAllText(path, "{broken");
			Check(new RuntimeProfileStore(temp.FullName).History("invalid", now).Completed == 0, "Corrupt cache was fatal");
			var unwritable = new RuntimeProfileStore(path);
			unwritable.RecordFailure("x", EngineFault.Device, 0, now);
			Check(unwritable.Blocked("x", 0, now), "Offline disk lost in-memory state");
			await CheckStream();
			CheckMonitor();
			await CheckInterruptsAsync();
			CheckDiagnostics(temp.FullName);
			Console.WriteLine("Adaptive tests passed: hardware, candidate selection, failure expiry, sampling, cooldown, promotion, privacy, persistence.");
		}
		finally { temp.Delete(true); }
	}

	private static void CheckScheduling(GpuProbe integrated, GpuProbe gpu, CpuTopology topology,
		RuntimeProfileStore store, DateTimeOffset now)
	{
		static List<GpuProbe> Match(string vk, params GpuProbe[] adapters) =>
			HardwareProfile.MatchDevices([.. adapters], [new("Vulkan1", vk, 8192, 7100)]);
		Check(Match("Radeon RX 580", gpu with { Name = "AMD Radeon(TM) RX 580 Series", VendorId = 0x1002 }).Count == 1 &&
			Match("Intel UHD Graphics 630 (CML GT2)", integrated with { Name = "Intel(R) UHD Graphics 630" }).Count == 1 &&
			Match("GeForce RTX 3060 Ti", gpu with { Name = "NVIDIA GeForce RTX 3060" }).Count == 0 &&
			Match("RTX 3050", gpu).Count == 0, "Unsafe GPU alias");
		Check(Match(gpu.Name, gpu, gpu with { FreeVramMiB = 1220 }).Single().FreeVramMiB == 1220 &&
			Match(gpu.Name, gpu, gpu with { DeviceId = 9 }).Count == 0, "Duplicate adapters");
		List<PlanCandidate> Auto(string key, string mode = "auto") => InferencePlanner.Candidates([integrated], true,
			topology, 0, false, 12288, 2600, 642, 8192, mode, key, false, store, now);
		var first = Auto("slow")[0];
		var sample = new InferenceMetrics { GeneratedTokens = 96, GenTps = 4 };
		List<PlanCandidate> Dual() => InferencePlanner.Candidates([gpu, integrated], true, topology, 0, false,
			12288, 1222, 638, 8192, "auto", "two_tiers", false, store, now);
		var discrete = Dual()[0];
		Check(discrete.Plan.Tier == AccelerationTier.HighVram, "Full GPU not considered first");
		store.Observe(discrete, false, sample, now);
		Check(Dual()[0].Gpu == integrated, "Slow high-tier card monopolized subsequent loads");
		store.Observe(Dual()[0], false, sample with { GenTps = 12 }, now);
		Check(Dual()[0].Gpu == integrated, "Faster lower-tier card ignored");
		store.Observe(first, true, sample, now);
		Check(!Auto("slow")[0].Plan.UseGpu && Auto("slow", "gpu")[0].Plan.UseGpu, "Natural CPU trial or manual override");
		store.Observe(Auto("slow")[0], false, sample with { GenTps = 4.2 }, now);
		Check(Auto("slow")[0].Plan.UseGpu, "Hysteresis");
		store.RecordStall(Auto("stall")[0], now);
		Check(!Auto("stall")[0].Plan.UseGpu, "Confirmed stall did not trigger trial");
		var p = Auto("prompt")[0];
		for (int i = 0; i < 2; i++) store.Observe(p, false, new() { GeneratedTokens = 1, PromptTps = 7, EvaluatedTokens = 140 }, now);
		Check(!Auto("prompt")[0].Plan.UseGpu, "Short questions never inform planning");
		var pref = new VisionPreference();
		Check(pref.Warmup == VisionRequirement.TextOnly && !VisionPreference.Mount(pref.Warmup, true, true), "Eager vision on lazy text");
		pref.LastWasImage = true;
		Check(VisionPreference.Mount(pref.Warmup, true, true) && !VisionPreference.Mount(pref.Warmup, false, false) &&
			VisionPreference.Mount(VisionRequirement.RequireVision, true, true), "Vision preference and requirement conflated");
	}

	private static void CheckProfiles(string path, PlanCandidate c, RuntimeProfileStore store)
	{
		var now = DateTimeOffset.UtcNow;
		c = c with { Machine = "portable" };
		Check(EngineSession.ReadOffloadCount("load_tensors: offloaded 23/37 layers to GPU") == 23 &&
			EngineSession.ReadOffloadCount("offloaded 57/37 layers to GPU") == null, "Unreliable layer count");
		var other = c with { Machine = "layers" };
		var large = new InferenceMetrics { GeneratedTokens = 96, GenTps = 15, OffloadedLayers = 36 };
		store.Observe(other, false, large, now);
		var changed = store.Observe(other, true, large with { GenTps = 4, OffloadedLayers = 15 }, now);
		Check(changed.GenTps == 4 && changed.ValidSamples == 1, "Incompatible offload contaminated speed");
		var dynamicFit = c with { Plan = c.Plan with { FitTargetMiB = 3256 } };
		Check(dynamicFit.BackendKey == c.BackendKey && dynamicFit.Stats(true) == c.Stats(true), "Fit split history");
		var shortAnswer = new InferenceMetrics { GeneratedTokens = 1, GenTps = 200, FirstAnswerMs = 14, TotalMs = 42,
			EvaluatedTokens = 128, PromptTps = 18 };
		store.Observe(c, true, shortAnswer, now);
		var clean = store.Observe(c, true, shortAnswer with { GeneratedTokens = 32, GenTps = 5 }, now);
		var retry = store.Observe(c, true, shortAnswer with { Retried = true, FirstAnswerMs = 99999 }, now);
		Check(retry.ExperienceFirstMs > clean.ExperienceFirstMs && retry.FirstAnswerMs == clean.FirstAnswerMs &&
			retry.ValidSamples == 1 && retry.PromptSamples == 2, "Retry latency or short answer contaminated comparison");
		Parallel.For(0, 24, i => store.Observe(c, false, shortAnswer with { ColdStart = true }, now));
		var text = store.History(dynamicFit, false, now);
		Check(text.Completed == 24 && text.PromptSamples == 0 && text.GenTps == 5 && text.FirstAnswerMs == 0, "Concurrent or scene isolation");
		store.RecordSuccess(c.BackendKey, clean with { Updated = now.AddHours(3), LastValid = now.AddHours(3) }, []);
		store.Flush();
		Check(new RuntimeProfileStore(Path.GetDirectoryName(path)!).History(c, false, now).GenTps == 5, "Small clock skew");
		var fault = c.Fault(EngineFault.Device, false);
		foreach (var schema in new[] { 1, 3 })
		{
			var json = System.Text.Json.JsonSerializer.Serialize(new { schema, runs = new Dictionary<string, PerformanceHistory>
				{ [c.BackendKey] = clean }, faults = new Dictionary<string, FailureWindow>
				{ [fault] = new(EngineFault.Device, 1, 0, now.AddHours(1)) } }, AppSettings.JsonOptions);
			File.WriteAllText(path, json);
			var migrated = new RuntimeProfileStore(Path.GetDirectoryName(path)!);
			Check(migrated.History(c, false, now).ValidSamples == 0 && migrated.Blocked(fault, 0, now) == (schema == 1), "Profile migration");
			migrated.Observe(c, true, shortAnswer, now);
			migrated.Flush();
			Check((File.ReadAllText(path) == json) == (schema == 3), "Future profile overwritten or old profile not upgraded");
		}
	}

	private static void CheckDiagnostics(string root)
	{
		string path = Path.Combine(root, "OfflineAnswer.log");
		File.WriteAllText(path, "legacy private filename");
		string? old = AppLog.Request.Value;
		try
		{
			AppLog.Request.Value = "fixture";
			AppLog.At(path, "sample", new { model = InferenceTrace.Model(@"D:\private\secret.gguf"), elapsedMs = 42 });
			string line = File.ReadAllLines(path).Single();
			using var doc = System.Text.Json.JsonDocument.Parse(line);
			Check(doc.RootElement.GetProperty("request").GetString() == "fixture" &&
				doc.RootElement.GetProperty("data").GetProperty("elapsed_ms").GetInt32() == 42 &&
				!line.Contains("secret") && !line.Contains("private") &&
				Directory.GetFiles(root, "OfflineAnswer.log.legacy-*").Length == 1, "Diagnostic migration, correlation or privacy");
			using (var stream = File.OpenWrite(path)) stream.SetLength(2 * 1024 * 1024);
			AppLog.At(path, "next");
			Check(File.Exists(path + ".1") && File.ReadAllLines(path).Single().Contains("next"), "Diagnostic rotation");
			AppLog.At(Path.Combine(path, "unwritable"), "disk_error");
		}
		finally { AppLog.Request.Value = old; }
	}

	private static void CheckMonitor()
	{
		var clock = new ManualClock();
		using var monitor = new GenerationMonitor(default, clock: clock);
		Check(clock.Timer.Due == TimeSpan.FromSeconds(240), "First token timeout");
		monitor.Progress(" ");
		Check(clock.Timer.Due == TimeSpan.FromSeconds(240), "Heartbeat changed deadline");
		monitor.Progress("answer");
		Check(clock.Timer.Due == TimeSpan.FromSeconds(60), "No inter-token timeout");
		clock.Timer.Fire();
		Check(monitor.Token.IsCancellationRequested, "Blocked read not cancelled");
		foreach (string fragment in new[] { "这句话一直重复。", "同一个段落反复出现。\n第二行同样如此。\n" })
		{
			using var repeated = new GenerationMonitor(default);
			Check(repeated.Repeats(new StringBuilder(string.Concat(Enumerable.Repeat(fragment, 32)))), "Prose loop missed");
		}
		foreach (string fragment in new[] { "4 3 2 1 4 3 5 4\n", "| A | B | C | D |\n", "for (;;) { next(); }\n", "[1 0 0 0]\n" })
		{
			using var valid = new GenerationMonitor(default);
			Check(!valid.Repeats(new StringBuilder(string.Concat(Enumerable.Repeat(fragment, 64)))), "Structured data mistaken for loop");
		}
		Check(LocalInference.LengthReason(new() { GeneratedTokens = 96, PromptTokens = 4000 }, 4096, 4096) == GenerationEndReason.ContextLimit &&
			LocalInference.LengthReason(new() { GeneratedTokens = 96 }, 4096, 96) == GenerationEndReason.OutputLimit &&
			LocalInference.LengthReason(new(), 4096, 4096) == GenerationEndReason.LengthLimitUnknown, "Length classification");
	}

	private sealed class ManualClock : TimeProvider
	{
		internal FakeTimer Timer = null!;
		public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
			=> Timer = new(callback, state, dueTime);
		internal sealed class FakeTimer(TimerCallback callback, object? state, TimeSpan due) : ITimer
		{
			internal TimeSpan Due = due;
			public bool Change(TimeSpan dueTime, TimeSpan period) { Due = dueTime; return true; }
			internal void Fire() => callback(state);
			public void Dispose() { }
			public ValueTask DisposeAsync() => ValueTask.CompletedTask;
		}
	}

	private sealed class FakeHttp(Func<CancellationToken, Task<HttpResponseMessage>> reply) : HttpMessageHandler
	{
		protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => reply(token);
	}

	private static async Task CheckInterruptsAsync()
	{
		var uri = new Uri("http://127.0.0.1/");
		foreach (bool processExit in new[] { false, true })
		{
			var clock = new ManualClock();
			using var exit = new CancellationTokenSource();
			using var client = new HttpClient(new FakeHttp(async token =>
			{
				if (processExit) exit.Cancel(); else clock.Timer.Fire();
				await Task.Delay(Timeout.InfiniteTimeSpan, token);
				throw new Exception("Unexpected HTTP completion");
			}));
			try
			{
				await LocalInference.RunAsync(client, uri, "fixture", 4096, new("test"), "",
					_ => ValueTask.CompletedTask, default, exited: exit.Token, clock: clock);
				throw new Exception("Blocked request survived");
			}
			catch (GenerationInterrupted ex)
			{
				Check(ex.Reason == (processExit ? GenerationEndReason.EngineFailure : GenerationEndReason.Stalled), "Wrong cancel source");
			}
		}
		foreach (string payload in new[] { "[{\"is_processing\":false}]", "[{\"is_processing\":true}]", "[]", "[{}]", "invalid" })
		{
			using var client = new HttpClient(new FakeHttp(_ => Task.FromResult(new HttpResponseMessage
				{ Content = new StringContent(payload) })));
			bool idle = await EngineSession.WaitForIdleSlotAsync(client, uri, default, TimeSpan.FromMilliseconds(150));
			Check(idle == payload.Contains("false"), "Health or unknown slot accepted as idle");
		}
		using var cts = new CancellationTokenSource();
		var saved = new StringBuilder();
		try
		{
			await foreach (var chunk in AnswerStream.Run(async (emit, token) =>
			{
				for (int i = 0; i < 40; i++) await emit(new(Delta: "x"));
				cts.Cancel();
				token.ThrowIfCancellationRequested();
			}, cts.Token)) saved.Append(chunk.Delta);
		}
		catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
		Check(saved.Length == 40, "Accepted chunks were dropped at cancellation");
	}

	private static async Task CheckStream()
	{
		const string data = """
			data: {"choices":[{"delta":{"reasoning_content":"private"}}]}
			data: {"choices":[{"delta":{"content":"OK"}}]}
			data: {"choices":[{"finish_reason":"stop","delta":{}}]}
			data: {"choices":[],"usage":{"prompt_tokens":77,"completion_tokens":45},"timings":{"cache_n":12,"prompt_n":65,"prompt_per_second":121.5,"predicted_n":45,"predicted_per_second":22.75}}
			data: [DONE]
			""";
		using var stream = new MemoryStream(Encoding.UTF8.GetBytes(data));
		var result = await SseChatStream.ReadAsync(stream, null, default, Stopwatch.GetTimestamp());
		var m = result.Metrics;
		Check(result.Content == "OK" && result.SawDoneMarker && m.ThinkingChars == 7 && m.AnswerChars == 2 && m.FirstTokenMs <= m.FirstAnswerMs
			&& m.CachedTokens == 12 && m.EvaluatedTokens == 65 && m.GeneratedTokens == 45 && m.GenTps == 22.75
			&& m.PromptTokens == 77 && m.PromptTps == 121.5, "Tail usage missing or hidden reasoning leaked");
	}
}
