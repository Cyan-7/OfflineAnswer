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
			var matched = HardwareProfile.MatchDevices([gpu, integrated],
				"  Vulkan0: Intel GPU (6144 MiB, 4096 MiB free)\n  Vulkan1: RTX 3050 Laptop (4096 MiB, 3900 MiB free)");
			Check(matched.Count == 2 && matched[1].Device == "Vulkan1" && matched[1].FreeVramMiB == 3550, "Device/budget mismatch");
			var topology = new CpuTopology(16, 12, 4);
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
			Check(AdaptivePolicy.Budget(safe.Plan, true, new()) == 256 &&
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
			File.WriteAllText(path, "{broken");
			Check(new RuntimeProfileStore(temp.FullName).History("invalid", now).Completed == 0, "Corrupt cache was fatal");
			var unwritable = new RuntimeProfileStore(path);
			unwritable.RecordFailure("x", EngineFault.Device, 0, now);
			Check(unwritable.Blocked("x", 0, now), "Offline disk lost in-memory state");
			await CheckStream();
			CheckDiagnostics(temp.FullName);
			Console.WriteLine("Adaptive tests passed: hardware, candidate selection, failure expiry, sampling, cooldown, promotion, privacy, persistence.");
		}
		finally { temp.Delete(true); }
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
		Check(result.Content == "OK" && result.SawDoneMarker && m.ThinkingChars == 7 && m.FirstTokenMs <= m.FirstAnswerMs
			&& m.CachedTokens == 12 && m.EvaluatedTokens == 65 && m.GeneratedTokens == 45 && m.GenTps == 22.75
			&& m.PromptTokens == 77 && m.PromptTps == 121.5, "Tail usage missing or hidden reasoning leaked");
	}
}
