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
			await CheckEngineSlot();
			CheckHostAndPendingLoad(temp.FullName);
			await CheckStream();
			CheckMonitor();
			await CheckInterruptsAsync();
			CheckDiagnostics(temp.FullName);
			Console.WriteLine("Adaptive tests passed: hardware, candidate selection, failure expiry, sampling, cooldown, promotion, privacy, persistence.");
		}
		finally { temp.Delete(true); }
	}

	private static async Task CheckEngineSlot()
	{
		var slot = new EngineSlot();
		using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
		await slot.EnterAsync(timeout.Token);
		var exit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		slot.Track(exit.Task);
		var next = slot.EnterAsync(timeout.Token);
		Check(!next.IsCompleted, "Overlapping model starts");
		slot.Release();
		using var cancelled = new CancellationTokenSource();
		cancelled.Cancel();
		try { await slot.EnterAsync(cancelled.Token); throw new Exception("Cancelled slot acquired"); }
		catch (OperationCanceledException) { }
		Check(!next.IsCompleted, "New engine launched before previous exit");
		exit.SetResult();
		await next;
		slot.Release();

		// Faulted exit task must NOT be treated as Confirmed while process liveness is unknown.
		var faulted = Task.FromException(new InvalidOperationException("wait failed"));
		bool? alive = true;
		var unknownHandle = EngineExitHandle.Pending(faulted, null, null, null, "10DE:1CB3:P400", () => alive);
		slot.Track(unknownHandle);
		// A newer Confirmed handle must NOT overwrite an unconfirmed old handle.
		slot.Track(EngineExitHandle.Confirmed("8086:9BC5:UHD630"));
		try { await slot.EnterAsync(timeout.Token); throw new Exception("Faulted wait treated as safe exit"); }
		catch (EngineBusyException ex) when (ex.State == EngineExitState.Unknown) { }
		// Once the underlying process is actually confirmed dead, the slot recovers automatically.
		alive = false;
		await slot.EnterAsync(timeout.Token);
		slot.Release();

		// TimedOut handle blocks new start until process confirms dead.
		var stuck = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		bool? stuckAlive = true;
		var stuckHandle = EngineExitHandle.Pending(stuck.Task, null, null, null, null, () => stuckAlive);
		slot.Track(stuckHandle);
		try { await slot.WaitForExitAsync(TimeSpan.FromMilliseconds(150), timeout.Token); throw new Exception("TimedOut exit accepted"); }
		catch (EngineBusyException ex) when (ex.State == EngineExitState.TimedOut) { }
		stuckAlive = false;
		await slot.WaitForExitAsync(TimeSpan.FromMilliseconds(150), timeout.Token);
		stuck.SetResult();

		// External PID check with a real short-lived process.
		var self = System.Diagnostics.Process.GetCurrentProcess();
		var wrongStart = EngineExitHandle.FromExternalProcess(self.Id, self.StartTime.ToUniversalTime().Ticks - TimeSpan.FromHours(1).Ticks);
		Check(wrongStart.State == EngineExitState.Confirmed, "Reused PID was not recognized as exited");
		var sameProc = EngineExitHandle.FromExternalProcess(self.Id, self.StartTime.ToUniversalTime().Ticks);
		Check(sameProc.State == EngineExitState.Pending, "Live process was falsely marked exited");

		// F-01 regression: null (unknown liveness) must NEVER be treated as Confirmed,
		// whether on an external process handle or a completed task with a probe.
		bool? extProbe = null;
		var extUnknown = EngineExitHandle.FromExternalProcess(self.Id, self.StartTime.ToUniversalTime().Ticks, () => extProbe);
		Check(extUnknown.State == EngineExitState.Unknown, "External null probe must start Unknown");
		Check(extUnknown.VerifyStatus() == EngineExitState.Unknown, "VerifyStatus turned null probe into Confirmed");
		Check(await extUnknown.WaitAsync(TimeSpan.FromMilliseconds(150), timeout.Token) == EngineExitState.Unknown,
			"WaitAsync turned null probe into Confirmed");
		slot.Track(extUnknown);
		try { await slot.WaitForExitAsync(TimeSpan.FromMilliseconds(150), timeout.Token); throw new Exception("Unknown external handle allowed launch"); }
		catch (EngineBusyException ex) when (ex.State == EngineExitState.Unknown) { }
		extProbe = false;
		await slot.WaitForExitAsync(TimeSpan.FromMilliseconds(150), timeout.Token);

		var completedNullProbe = EngineExitHandle.Pending(Task.CompletedTask, self.Id, self.StartTime.ToUniversalTime().Ticks, null, null, () => null);
		Check(completedNullProbe.VerifyStatus() == EngineExitState.Unknown,
			"Completed task with null probe was falsely treated as Confirmed");

		// F-02 / H06: SwitchCoordinator rapid A -> B -> C prevents stale B rollback from overwriting C.
		var switcher = new AppController.SwitchCoordinator();
		int genA = switcher.Next();
		int genB = switcher.Next();
		int genC = switcher.Next();
		Check(!switcher.IsCurrent(genB, sameProvider: false, isDisposed: false, isShuttingDown: false) &&
			!switcher.IsCurrent(genB, sameProvider: true, isDisposed: false, isShuttingDown: false) &&
			switcher.IsCurrent(genC, sameProvider: true, isDisposed: false, isShuttingDown: false) &&
			!switcher.IsCurrent(genC, sameProvider: true, isDisposed: true, isShuttingDown: false),
			"SwitchCoordinator allowed stale rollback or ignored dispose");
		Check(genA < genB && genB < genC, "SwitchCoordinator generation must be monotonic");

		// F-02 / H10: SettleCrossAdapterAsync waits only when switching physical adapters within 300ms.
		var settleSlot = new EngineSlot();
		settleSlot.Track(EngineExitHandle.Confirmed("10DE:1CB3:P400", System.Diagnostics.Stopwatch.GetTimestamp()));
		Check(await LocalModel.SettleCrossAdapterAsync(settleSlot, "10DE:1CB3:P400", "settle-same", 1, timeout.Token) == 0,
			"Same adapter unnecessarily waited");
		var waitedSw = System.Diagnostics.Stopwatch.StartNew();
		int waitedMs = await LocalModel.SettleCrossAdapterAsync(settleSlot, "8086:9BC5:UHD630", "settle-diff", 1, timeout.Token);
		waitedSw.Stop();
		Check(waitedMs > 0 && waitedSw.ElapsedMilliseconds >= 200, $"Cross-adapter settle did not wait as expected: waited={waitedMs}ms elapsed={waitedSw.ElapsedMilliseconds}ms");
		// Once > 300ms has elapsed since confirmed exit, skip waiting.
		settleSlot.Track(EngineExitHandle.Confirmed("10DE:1CB3:P400",
			System.Diagnostics.Stopwatch.GetTimestamp() - System.Diagnostics.Stopwatch.Frequency));
		Check(await LocalModel.SettleCrossAdapterAsync(settleSlot, "8086:9BC5:UHD630", "settle-old", 1, timeout.Token) == 0,
			"Cross-adapter settle waited after >300ms had already elapsed");
		settleSlot.Track(EngineExitHandle.Confirmed("10DE:1CB3:P400", System.Diagnostics.Stopwatch.GetTimestamp()));
		try { await LocalModel.SettleCrossAdapterAsync(settleSlot, "8086:9BC5:UHD630", "settle-cancel", 1, cancelled.Token); throw new Exception("Cancelled settle did not throw"); }
		catch (OperationCanceledException) { }

		// EngineSession.Dispose() is idempotent.
		var dummyPlan = new PlanCandidate(HardwareProfile.PlanFor(null, false, false, 8192, 1000, 2048, "cpu"), "m", null, 8192);
		var session = new EngineSession(dummyPlan, false) { LoadId = "test-idem" };
		session.Dispose();
		session.Dispose();

		// LocalModel disposed concurrent WaitUntilReadyAsync throws OperationCanceledException, not ObjectDisposedException.
		var disposedTemp = Directory.CreateTempSubdirectory("oa-disposed-");
		try
		{
			var disposedModel = new LocalModel(disposedTemp.FullName, new AppSettings { RetrievalEnabled = false });
			disposedModel.Dispose();
			try { await disposedModel.WaitUntilReadyAsync(timeout.Token); throw new Exception("Disposed model resumed"); }
			catch (OperationCanceledException) { }
		}
		finally { disposedTemp.Delete(true); }

		// Program.ParsePendingProcess round-trip.
		var parsed = OfflineAnswer.Program.ParsePendingProcess(["--wait-pid", "1234", "--wait-start", "638000000000000000"]);
		Check(parsed == (1234, 638000000000000000L), "ParsePendingProcess failed");
	}

	private static void CheckHostAndPendingLoad(string root)
	{
		// HostIdentity: cloned MachineGuid with different hardware produces different IDs, no raw GUID leaked.
		string guid = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee";
		string idA = HostIdentity.Compute(guid, 0x12345678, "cpu|16384|10DE|1CB3", out string srcA);
		string idB = HostIdentity.Compute(guid, 0x12345678, "cpu|16384|8086|9BC5", out string srcB);
		string idFallback = HostIdentity.Compute(null, 0x12345678, "cpu|16384|8086|9BC5", out string srcFallback);
		Check(idA != idB && idA.Length == 16 && srcA == "machine_guid_hw" && srcB == "machine_guid_hw" &&
			srcFallback == "hardware_fallback" && !idA.Contains("aaaa", StringComparison.OrdinalIgnoreCase), "HostIdentity check failed");

		// EnvironmentKey isolates identical hardware with different host IDs.
		var cpu = new CpuTopology(16, 8, 8);
		string envA = RuntimeProfileStore.EnvironmentKey(root, "w", "p", cpu, true, 8192, idA);
		string envB = RuntimeProfileStore.EnvironmentKey(root, "w", "p", cpu, true, 8192, idB);
		Check(envA != envB, "EnvironmentKey collided across hosts");

		// Durable logging sequence monotonicity under parallel writes.
		string logDir = Path.Combine(root, "durable-log");
		Directory.CreateDirectory(logDir);
		string logPath = Path.Combine(logDir, "OfflineAnswer.log");
		Parallel.For(0, 8, i => AppLog.At(logPath, "durable_test", new { i }, durable: true));
		var seqs = File.ReadAllLines(logPath).Select(l => System.Text.Json.JsonDocument.Parse(l).RootElement.GetProperty("seq").GetInt64()).ToArray();
		Check(seqs.Length == 8 && seqs.SequenceEqual(seqs.Order()), "AppLog sequence was not monotonic");

		// PendingGpuLoadStore multi-signal classification and per-host isolation.
		var storeDir = Path.Combine(root, "pending-loads");
		Directory.CreateDirectory(storeDir);
		var pending = new PendingGpuLoadStore(storeDir);
		var t0 = new DateTimeOffset(2026, 12, 28, 10, 0, 0, TimeSpan.Zero);
		// Definite reboot: uptime decreased.
		pending.Record("hostA", "gpu_probe", null, "4B", false, utc: t0, uptimeMs: 600_000);
		// Multi-host: hostB entry must not overwrite hostA.
		pending.Record("hostB", "engine_starting", "10DE:1CB3:P400", "2B", true, utc: t0, uptimeMs: 300_000);
		var decA = pending.ConsumeStartupDecision("hostA", t0.AddMinutes(5), 120_000);
		Check(decA.Classification == UncleanLoadClassification.DefiniteReboot && decA.SafeCpuOverride, "DefiniteReboot missed");
		// hostB crashed at 5 min uptime, app reopened at 30 min uptime -> HighConfidenceReboot.
		var decB = pending.ConsumeStartupDecision("hostB", t0.AddHours(2), 1_800_000);
		Check(decB.Classification == UncleanLoadClassification.HighConfidenceReboot && decB.SafeCpuOverride, "HighConfidenceReboot missed");
		// SameBoot: 1st does not downgrade, 2nd triggers conservative fallback.
		pending.Record("hostC", "engine_loading", "8086:9BC5:UHD", "4B", true, utc: t0, uptimeMs: 600_000);
		var sb1 = pending.ConsumeStartupDecision("hostC", t0.AddMinutes(1), 660_000);
		var sb2 = pending.ConsumeStartupDecision("hostC", t0.AddMinutes(2), 720_000);
		Check(sb1.Classification == UncleanLoadClassification.SameBoot && !sb1.ConservativeSameBootFallback &&
			sb2.Classification == UncleanLoadClassification.SameBoot && sb2.ConservativeSameBootFallback, "SameBoot threshold failed");
		// Uncertain: wall clock rolled back far while uptime increased.
		pending.Record("hostD", "gpu_probe", null, "4B", false, utc: t0, uptimeMs: 600_000);
		var unc = pending.ConsumeStartupDecision("hostD", t0.AddDays(-2), 900_000);
		Check(unc.Classification == UncleanLoadClassification.Uncertain && !unc.SafeCpuOverride, "Uncertain misclassified");

		// GGUF header validator.
		string badGguf = Path.Combine(storeDir, "bad.gguf");
		string goodGguf = Path.Combine(storeDir, "good.gguf");
		File.WriteAllBytes(badGguf, System.Text.Encoding.ASCII.GetBytes("not a gguf file at all!!"));
		byte[] goodHeader = new byte[32];
		"GGUF"u8.CopyTo(goodHeader);
		BitConverter.GetBytes(3u).CopyTo(goodHeader.AsSpan(4));
		File.WriteAllBytes(goodGguf, goodHeader);
		Check(!HardwareProfile.HasValidGgufHeader(badGguf) && HardwareProfile.HasValidGgufHeader(goodGguf), "GGUF header check failed");

		// F-02 / H08: SafeCpuOverride skips Vulkan DevicesAsync (0 probe calls), clears pending marker,
		// and read-only/unwritable PendingGpuLoadStore path does not throw.
		var safeCpuRoot = Path.Combine(root, "safe-cpu-model");
		Directory.CreateDirectory(Path.Combine(safeCpuRoot, "engine-13045"));
		Directory.CreateDirectory(Path.Combine(safeCpuRoot, "model"));
		File.WriteAllBytes(Path.Combine(safeCpuRoot, "engine-13045", "llama-server.exe"), []);
		string stubWeights = Path.Combine(safeCpuRoot, "model", AppSettings.SmallModel);
		File.WriteAllBytes(stubWeights, goodHeader);
		int probeCalls = 0;
		using (var safeModel = new LocalModel(safeCpuRoot, new AppSettings { ActiveModel = AppSettings.SmallModel, GpuMode = "auto", RetrievalEnabled = false })
		{
			Profiles = new RuntimeProfileStore(safeCpuRoot),
			PendingLoads = new PendingGpuLoadStore(safeCpuRoot),
			HostId = "host-safe-cpu",
			SafeCpuOverride = true,
			DeviceProbeOverride = (_, _, _) => { probeCalls++; return Task.FromResult(new List<GpuProbe>()); }
		})
		{
			try { safeModel.WaitUntilReadyAsync(CancellationToken.None).GetAwaiter().GetResult(); }
			catch (Exception) { /* Expected: empty stub llama-server.exe cannot launch */ }
		}
		Check(probeCalls == 0, $"SafeCpuOverride unexpectedly invoked device probe {probeCalls} time(s)");
		Check(new PendingGpuLoadStore(safeCpuRoot).ConsumeStartupDecision("host-safe-cpu", DateTimeOffset.UtcNow, Environment.TickCount64).Classification == UncleanLoadClassification.None,
			"Pending marker remained after SafeCpuOverride run");

		// Unwritable/directory-occupied pending store path must degrade without throwing.
		var blockedDir = Path.Combine(root, "pending-blocked");
		Directory.CreateDirectory(Path.Combine(blockedDir, PendingGpuLoadStore.FileName));
		var blockedStore = new PendingGpuLoadStore(blockedDir);
		blockedStore.Record("hostX", "gpu_probe", null, "2B", false);
		blockedStore.Clear("hostX");

		// Clearing a normal entry leaves ConsumeStartupDecision == None.
		pending.Record("hostE", "engine_starting", "10DE:1CB3:P400", "2B", true, utc: t0, uptimeMs: 100_000);
		pending.Clear("hostE");
		Check(pending.ConsumeStartupDecision("hostE", t0.AddMinutes(5), 10_000).Classification == UncleanLoadClassification.None,
			"Cleared pending marker was still consumed");
	}

	private static void CheckScheduling(GpuProbe integrated, GpuProbe gpu, CpuTopology topology,
		RuntimeProfileStore store, DateTimeOffset now)
	{
		static List<GpuProbe> Match(string vk, params GpuProbe[] adapters) =>
			HardwareProfile.MatchDevices([.. adapters], [new("Vulkan1", vk, 8192, 7100)]);
		Check(Match("Radeon RX 580", gpu with { Name = "AMD Radeon(TM) RX 580 Series", VendorId = 0x1002 }).Count == 1 &&
			Match("Intel UHD Graphics 630 (CML GT2)", integrated with { Name = "Intel(R) UHD Graphics 630" }).Count == 1 &&
			Match("Intel UHD Graphics 770 (ADL-S GT1)", integrated with { Name = "Intel(R) UHD Graphics 770" }).Count == 1 &&
			Match("Intel UHD Graphics (RPL-P GT2)", integrated with { Name = "Intel(R) UHD Graphics" }).Count == 1 &&
			Match("Intel UHD Graphics 770 (ADL-S GT1)", integrated with { Name = "Intel(R) UHD Graphics 730" }).Count == 0 &&
			Match("GeForce RTX 3060 Ti", gpu with { Name = "NVIDIA GeForce RTX 3060" }).Count == 0 &&
			Match("RTX 3050", gpu).Count == 0, "Unsafe GPU alias");
		foreach (EngineFault fault in Enum.GetValues<EngineFault>())
			Check(VisionPreference.CanDropVision(fault) == (fault is EngineFault.Memory or EngineFault.Unknown or EngineFault.Projector),
				"GPU failover must preserve optional vision: " + fault);
		Check(InferencePlanner.Classify("mtmd_init_from_file: failed to load mmproj") == EngineFault.Projector,
			"Projector load failure misclassified");
		// Commit charge guard applies to both GPU UMA and CPU preload.
		var lowCommitCpu = HardwareProfile.PlanFor(null, true, true, 16384, 2614, 4096, "cpu", 642, availCommitMiB: 3000);
		var lowCommitUma = HardwareProfile.PlanFor(integrated, true, true, 16384, 2614, 4096, "auto", 642, availCommitMiB: 3000);
		Check(!lowCommitCpu.PreloadInMemory && !lowCommitUma.UseGpu, "Low commit charge was not guarded");
		// Tiered CPU exploration: high-VRAM discrete GPU must NOT fall back to CPU on a single stall or slow prompt.
		var highVramPlan = InferencePlanner.Candidates([gpu], true, topology, 0, false, 16384, 1222, 638, 8192, "auto", "high_vram_stall", false, store, now)[0];
		Check(highVramPlan.Plan.Tier == AccelerationTier.HighVram, "Expected HighVram plan");
		store.RecordStall(highVramPlan, now);
		Check(InferencePlanner.Candidates([gpu], true, topology, 0, false, 16384, 1222, 638, 8192, "auto", "high_vram_stall", false, store, now)[0].Plan.UseGpu,
			"HighVram discrete GPU switched to CPU on a single stall");
		// Constrained discrete GPU without better GPU alternative CAN explore CPU when slow.
		var p400 = new GpuProbe("NVIDIA Quadro P400", 0x10DE, 2048, 1600, true);
		var weakDgpu = InferencePlanner.Candidates([p400], true, topology, 0, false, 16384, 1222, 638, 8192, "auto", "weak_dgpu", false, store, now)[0];
		Check(weakDgpu.Plan.Tier == AccelerationTier.ConstrainedVram, "Expected constrained discrete GPU");
		store.Observe(weakDgpu, false, new() { GeneratedTokens = 96, GenTps = 3.5 }, now);
		Check(!InferencePlanner.Candidates([p400], true, topology, 0, false, 16384, 1222, 638, 8192, "auto", "weak_dgpu", false, store, now)[0].Plan.UseGpu,
			"Slow constrained discrete GPU did not explore CPU");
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
			EngineSession.ReadOffloadCount("offloaded 57/37 layers to GPU") == null &&
			EngineSession.ReadOffloadInfo("load_tensors: offloaded 23/37 layers to GPU") == (23, 37) &&
			EngineSession.ReadOffloadInfo("offloaded 57/37 layers to GPU") == null, "Unreliable layer count");
		Check(EngineSession.ReadLoadPhase("ggml_vulkan: Found 2 Vulkan devices") == EngineLoadPhase.VulkanInit &&
			EngineSession.ReadLoadPhase("llama_model_load: loading model tensors") == EngineLoadPhase.LoadingModel &&
			EngineSession.ReadLoadPhase("load_tensors: offloaded 23/37 layers to GPU") == EngineLoadPhase.OffloadingLayers &&
			EngineSession.ReadLoadPhase("mtmd_init_from_file: loading mmproj") == EngineLoadPhase.LoadingProjector &&
			EngineSession.ReadLoadPhase("llama_kv_cache_init: size = 256 MiB") == EngineLoadPhase.AllocatingKv &&
			EngineSession.ReadLoadPhase("main: server is listening on http://127.0.0.1") == EngineLoadPhase.Listening &&
			EngineSession.ReadLoadPhase("unrelated diagnostic text") == null, "EngineLoadPhase whitelist mismatch");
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
			var json = System.Text.Json.JsonSerializer.Serialize(new { schema, policy_version = 2, runs = new Dictionary<string, PerformanceHistory>
				{ [c.BackendKey] = clean }, faults = new Dictionary<string, FailureWindow>
				{ [fault] = new(EngineFault.Device, 1, 0, now.AddHours(1)) } }, AppSettings.JsonOptions);
			File.WriteAllText(path, json);
			var migrated = new RuntimeProfileStore(Path.GetDirectoryName(path)!);
			Check(migrated.History(c, false, now).ValidSamples == 0 && !migrated.Blocked(fault, 0, now), "Profile migration must clear unisolated runs and faults");
			migrated.Observe(c, true, shortAnswer, now);
			migrated.Flush();
			Check((File.ReadAllText(path) == json) == (schema == 3), "Future profile overwritten or old profile not upgraded");
		}
		// F-03 / H02: PolicyVersion 2 -> 3 clears cross-host runs & faults AND immediately persists
		// without waiting for a subsequent Observe(); PolicyVersion 4 remains byte-for-byte read-only.
		foreach (var pv in new[] { 2, 4 })
		{
			var json = System.Text.Json.JsonSerializer.Serialize(new { schema = 2, policy_version = pv, runs = new Dictionary<string, PerformanceHistory>
				{ [c.BackendKey] = clean }, faults = new Dictionary<string, FailureWindow>
				{ [fault] = new(EngineFault.Device, 1, 0, now.AddHours(1)) } }, AppSettings.JsonOptions);
			File.WriteAllText(path, json);
			var migrated = new RuntimeProfileStore(Path.GetDirectoryName(path)!);
			Check(migrated.History(c, false, now).ValidSamples == 0 && !migrated.Blocked(fault, 0, now), "PolicyVersion isolation check failed");
			string afterLoad = File.ReadAllText(path);
			if (pv == 2)
				Check(afterLoad.Contains("\"policy_version\": 3", StringComparison.Ordinal) &&
					!afterLoad.Contains(c.BackendKey, StringComparison.Ordinal),
					"PolicyVersion 2->3 migration did not persist immediately on load");
			else
				Check(afterLoad == json, "Future PolicyVersion was modified on load");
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
			using (var stream = File.OpenWrite(path)) stream.SetLength(4 * 1024 * 1024);
			AppLog.At(path, "next");
			Check(File.Exists(path + ".1") && File.ReadAllLines(path).Single().Contains("next"), "Diagnostic rotation");
			var busyErr = new EngineBusyException(EngineExitState.TimedOut, "sensitive text should not appear");
			AppLog.At(path, "busy_failure", new { error = busyErr.GetType().Name, engineBusyState = busyErr.State });
			string busyLine = File.ReadAllLines(path).Last();
			Check(busyLine.Contains("\"engine_busy_state\":\"TimedOut\"", StringComparison.Ordinal) &&
				!busyLine.Contains("sensitive", StringComparison.Ordinal), "EngineBusyException logging mismatch");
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
		foreach (string fragment in new[] { "M = 3\n", "  - red\n  - blue\n", "```yaml\nkey: value\n```\n",
			"if (x) {\n\treturn 1;\n}\n", "| 1 | 0 |\n", "for (;;) { next(); }\n" })
		{
			using var structured = new GenerationMonitor(default);
			var buffer = new StringBuilder(string.Concat(Enumerable.Repeat(fragment, 6)));
			Check(!structured.Repeats(buffer), "Short structured answer stopped");
			buffer.Append(string.Concat(Enumerable.Repeat(fragment, (fragment.Contains('|') || fragment.StartsWith("for") ? 2200 : 600) / fragment.Length)));
			Check(structured.Repeats(buffer), "Structured loop missed: " + fragment);
		}
		foreach (string fragment in new[] { "4 3 2 1 4 3 5 4\n", "| A | B | C | D |\n", "for (;;) { next(); }\n", "[1 0 0 0]\n" })
		{
			using var valid = new GenerationMonitor(default);
			Check(!valid.Repeats(new StringBuilder(string.Concat(Enumerable.Repeat(fragment, 64)))), "Structured data mistaken for loop");
		}
		// H13 regression: 1600 chars of normal prose + 546 chars of repeated single-line code
		// must NOT be stopped by a 2x multiple cycle (which has 2 newlines and drops minimum to 512).
		using (var singleLineAfterProse = new GenerationMonitor(default))
		{
			var text = new StringBuilder(string.Concat(Enumerable.Repeat("这是正常的分析说明段落，用于解释当前步骤的背景与含义。\n", 60)));
			text.Append(string.Concat(Enumerable.Repeat("for (;;) { next(); }\n", 26)));
			Check(!singleLineAfterProse.Repeats(text), "Single-line code loop falsely stopped via 2x multiple cycle");
			text.Append(string.Concat(Enumerable.Repeat("for (;;) { next(); }\n", 80)));
			Check(singleLineAfterProse.Repeats(text), "Genuine long single-line code loop missed");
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
			data: {"choices":[],"usage":{"prompt_tokens":77,"completion_tokens":45},"timings":{"cache_n":12,"prompt_n":65,"prompt_per_second":121.5,"prompt_ms":534.9,"predicted_n":45,"predicted_per_second":22.75,"predicted_ms":1978.0}}
			data: [DONE]
			""";
		using var stream = new MemoryStream(Encoding.UTF8.GetBytes(data));
		var result = await SseChatStream.ReadAsync(stream, null, default, Stopwatch.GetTimestamp());
		var m = result.Metrics;
		Check(result.Content == "OK" && result.SawDoneMarker && m.ThinkingChars == 7 && m.AnswerChars == 2 && m.FirstTokenMs <= m.FirstAnswerMs
			&& m.CachedTokens == 12 && m.EvaluatedTokens == 65 && m.GeneratedTokens == 45 && m.GenTps == 22.75
			&& m.PromptTokens == 77 && m.PromptTps == 121.5 && m.SseChunks == 4 && m.StopReasonRaw == "stop"
			&& m.PromptEvalMs == 534.9 && m.PredictedMs == 1978.0, "Tail usage missing or hidden reasoning leaked");
	}
}
