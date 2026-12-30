using System.Diagnostics;

namespace OfflineAnswer;

internal enum VisionRequirement { TextOnly, PreferVision, RequireVision }

internal sealed class VisionPreference
{
	internal volatile bool LastWasImage;
	internal VisionRequirement Warmup => LastWasImage ? VisionRequirement.PreferVision : VisionRequirement.TextOnly;
	internal static bool CanDropVision(EngineFault fault) =>
		fault is EngineFault.Projector or EngineFault.Memory or EngineFault.Unknown;
	internal static bool Mount(VisionRequirement need, bool available, bool lazy) => available &&
		(need != VisionRequirement.TextOnly || !lazy);
}

internal sealed class LocalModel(string root, AppSettings settings, LibraryIndexService? sharedIndex = null) : IDisposable
{
	private readonly ModelEntry model = settings.ActiveModelProfile;
	private readonly string projector = AppSettings.ProjectorPath(root, settings.ActiveModel);
	private readonly string engineDirectory = ResolveEngineDirectory(root);

	private readonly CancellationTokenSource lifetime = new CancellationTokenSource();

	private readonly SemaphoreSlim gate = new(1, 1);
	internal RuntimeProfileStore Profiles { get; init; } = new(root);
	internal PendingGpuLoadStore PendingLoads { get; init; } = new(root);
	internal string HostId { get; init; } = HostIdentity.Current.Id;
	internal bool SafeCpuOverride { get; set; }
	internal bool ConservativeSameBootFallback { get; set; }
	internal Func<string, CancellationToken, string?, Task<List<GpuProbe>>>? DeviceProbeOverride { get; init; }
	// Non-default values are used by the opt-in offline quality comparison only.
	internal double? Temperature { get; init; }
	internal int Seed { get; init; } = 42;
	internal AnswerStrategy Strategy { get; init; } = AnswerStrategy.Load(AppLog.LaunchDirectory);
	internal bool MeasurePartialOffload { get; init; }
	internal int? MeasureBatchThreads { get; init; }
	internal EngineSlot Slot { get; init; } = new();
	internal VisionPreference Preference { get; init; } = new();
	private EngineSession? session;
	private volatile InferencePlan? activePlan;
	private int disposed;

	private readonly Lazy<AlgorithmKnowledge> knowledge = new Lazy<AlgorithmKnowledge>(() => new AlgorithmKnowledge(root));

	private readonly Lazy<NetworkTextbook> network = new Lazy<NetworkTextbook>(() => new NetworkTextbook(root));
	private readonly Lazy<CourseAnswerBank> courseAnswers = new(() => new CourseAnswerBank(root));
	private readonly LibraryIndexService indexService = sharedIndex ?? new LibraryIndexService(Path.Combine(AppLog.LaunchDirectory, "library"), root);
	private readonly bool ownsIndexService = sharedIndex is null;
	private bool retrievalEnabled = settings.RetrievalEnabled;

	internal string ActiveModelName => model.Name;
	internal string HardwareSummary => activePlan?.Summary ?? "";
	internal DocumentLibrary Library => indexService.Library;

	private static string ResolveEngineDirectory(string root)
	{
		string primary = Path.Combine(root, "engine-13045");
		if (File.Exists(Path.Combine(primary, "llama-server.exe")))
			return primary;
		string fallback = Path.Combine(AppLog.RuntimeDirectory, "engine-13045");
		return File.Exists(Path.Combine(fallback, "llama-server.exe")) ? fallback : primary;
	}

	internal void StartLibraryIndex() => SetRetrievalEnabled(retrievalEnabled);

	internal void SetRetrievalEnabled(bool enabled)
	{
		retrievalEnabled = enabled;
		indexService.SetEnabled(enabled);
	}

	internal Task<Uri> WaitUntilReadyAsync(CancellationToken cancellation) => Task.Run(async () =>
	{
		if (Volatile.Read(ref disposed) != 0) throw new OperationCanceledException(cancellation);
		using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation, lifetime.Token);
		await gate.WaitAsync(linked.Token).ConfigureAwait(false);
		try { return (await EnsureReadyAsync(Preference.Warmup, linked.Token).ConfigureAwait(false)).Address; }
		finally { gate.Release(); }
	}, cancellation);

	private void StopServer(string reason = "dispose")
	{
		activePlan = null;
		if (session is not { } live) return;
		session = null;
		live.StopReason = reason;
		try { Retire(live); }
		finally { Slot.Release(); }
	}

	internal static async Task<int> SettleCrossAdapterAsync(EngineSlot slot, string? nextAdapterKey, string load, int attempt, CancellationToken token)
	{
		if (nextAdapterKey == null) return 0;
		var (lastAdapter, lastConfirmedTicks) = slot.LastConfirmedExit();
		if (lastAdapter == null || string.Equals(lastAdapter, nextAdapterKey, StringComparison.Ordinal) || lastConfirmedTicks == 0)
			return 0;
		double sinceExitMs = Stopwatch.GetElapsedTime(lastConfirmedTicks).TotalMilliseconds;
		int waitedMs = 0;
		if (sinceExitMs < 300)
		{
			waitedMs = (int)Math.Ceiling(300 - sinceExitMs);
			await Task.Delay(waitedMs, token).ConfigureAwait(false);
		}
		AppLog.Event("cross_adapter_settle", new { load, attempts = attempt, from = lastAdapter, to = nextAdapterKey,
			waitedMs, sinceExitMs = (long)sinceExitMs });
		return waitedMs;
	}

	private void Retire(EngineSession engine)
	{
		try { engine.Dispose(); }
		finally { Slot.Track(engine.ExitHandle); }
	}

	private async Task<EngineSession> EnsureReadyAsync(VisionRequirement requirement, CancellationToken cancellation,
		PlanCandidate? crashed = null, EngineFault crash = EngineFault.Unknown)
	{
		cancellation.ThrowIfCancellationRequested();
		if (Volatile.Read(ref disposed) != 0) throw new OperationCanceledException(cancellation);
		bool required = requirement == VisionRequirement.RequireVision;
		bool vision = File.Exists(projector);
		if (required && !vision) throw new AnswerUnavailableException("当前模型缺少视觉投影文件，无法识别截图。");
		bool image = required || requirement == VisionRequirement.PreferVision && vision;
		if (session is { Exited: false } live && (!required || live.Mounted)) return live;
		if (session is { Exited: true } lost)
		{
			crashed = lost.Candidate;
			crash = lost.Fault;
			RememberFailure(crashed, crash, image);
		}
		StopServer(session?.Exited == true ? "crashed" : "reload");
		string enginePath = Path.Combine(engineDirectory, "llama-server.exe");
		string weights = AppSettings.ModelPath(root, model.File);
		if (!File.Exists(enginePath))
			throw new FileNotFoundException("缺少推理引擎 engine-13045/llama-server.exe。请重新解压便携包。", enginePath);
		if (!File.Exists(weights))
			throw new FileNotFoundException($"缺少模型 {model.File}。请重新解压便携包或在 config.json 中切换模型。", weights);
		if (!HardwareProfile.HasValidGgufHeader(weights))
			throw new EngineStartException(EngineFault.Model, $"模型文件 {model.File} 已损坏或不是有效的 GGUF 文件。");
		if (vision && !HardwareProfile.HasValidGgufHeader(projector))
		{
			if (required)
				throw new AnswerUnavailableException("当前模型的视觉投影文件已损坏，请在「设置 → 本机模型」重新下载或修复。");
			AppLog.Event("vision_fallback", new { attempts = 0, fault = EngineFault.Projector, reason = "invalid_header" });
			requirement = VisionRequirement.TextOnly;
			image = false;
			vision = false;
		}

		using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
		deadline.CancelAfter(TimeSpan.FromMinutes(3));
		var token = deadline.Token;
		var elapsed = Stopwatch.StartNew();
		bool entered = false;
		bool gpuMarked = false;
		try
		{
			await Slot.EnterAsync(token).ConfigureAwait(false);
			entered = true;
			bool removable = HardwareProfile.IsRemovableDrive(weights);
			var cpu = CpuTopology.Read();
			var machine = RuntimeProfileStore.EnvironmentKey(engineDirectory, weights, projector, cpu, removable, model.ContextSize, HostId);
			string load = Guid.NewGuid().ToString("N")[..12];
			var decisions = new List<object>();
			bool safeCpu = SafeCpuOverride && settings.GpuMode == "auto";
			string effectiveMode = safeCpu ? "cpu" : settings.GpuMode;
			if (safeCpu) decisions.Add(new { tier = AccelerationTier.CpuOnly, reason = "unclean_reboot_safe_cpu" });
			List<GpuProbe> devices;
			if (effectiveMode == "cpu")
			{
				devices = [];
			}
			else
			{
				PendingLoads.Record(HostId, "gpu_probe", null, InferenceTrace.Model(model.File), image);
				gpuMarked = true;
				AppLog.DurableEvent("gpu_probe_starting", new { load, model = InferenceTrace.Model(model.File), uptimeMs = Environment.TickCount64 });
				devices = DeviceProbeOverride != null
					? await DeviceProbeOverride(engineDirectory, token, load).ConfigureAwait(false)
					: await HardwareProfile.DevicesAsync(engineDirectory, token, load).ConfigureAwait(false);
			}
			static long MiB(string file) => (new FileInfo(file).Length + 1048575) / 1048576;
			var mem = HardwareProfile.ReadMemory();
			long ram = mem.AvailPhysMiB;
			bool vulkan = HardwareProfile.HasVulkanBackend(engineDirectory);
			var plans = InferencePlanner.Candidates(devices, vulkan,
				cpu, settings.Threads, removable, ram, MiB(weights),
				vision ? MiB(projector) : 0, model.ContextSize, effectiveMode, machine, image, Profiles, DateTimeOffset.UtcNow, model.File,
				(c, reason) => decisions.Add(new { device = c.Gpu?.Device, c.Plan.Tier, reason }), mem.AvailCommitMiB);
			if (ConservativeSameBootFallback && effectiveMode == "auto")
			{
				plans.RemoveAll(c => c.Plan.Tier == AccelerationTier.HighVram);
				decisions.Add(new { tier = AccelerationTier.HighVram, reason = "same_boot_conservative" });
			}
			if (crashed is { Plan.UseGpu: true })
				plans.RemoveAll(next => InferencePlanner.SkipAfter(crashed, next, crash));
			string? cpuName = InferenceTrace.CpuName();
			var preference = Strategy.PreferDevice(plans, devices, HostId, model.File, effectiveMode, cpu,
				cpuName, mem.TotalPhysMiB, Profiles, image, DateTimeOffset.UtcNow);
			if (preference != null) decisions.Add(new { reason = preference });
			if (AppLog.OfflineEvaluation && MeasurePartialOffload)
			{
				// Explicit diagnostic only. Never try to fit the complete 4B model on a P400.
				plans.RemoveAll(c => c.Gpu is not { IsDiscrete: true, Measured: true, SafeVramMiB: >= 1024 }
					|| c.Plan.Tier == AccelerationTier.SafeGpu);
				if (plans.Count == 0) throw new AnswerUnavailableException("No suitable discrete adapter for partial offload.");
				var partial = plans[0];
				plans.Clear();
				plans.Add(partial with { Plan = partial.Plan with { GpuLayers = "4", OffloadMmproj = false, LazyMmproj = true } });
			}
			if (AppLog.OfflineEvaluation && MeasureBatchThreads is int count)
				for (int i = 0; i < plans.Count; i++)
					plans[i] = plans[i] with { Plan = plans[i].Plan with { BatchThreads = Math.Clamp(count, 1, cpu.Logical) } };
			AppLog.Event("plan", new
			{
				load, requirement, decisions, model = InferenceTrace.Model(model.File), engine = "13045", weightsMib = MiB(weights),
				projectorMib = vision ? MiB(projector) : 0, image, removable, vulkan, requestedContext = model.ContextSize,
				gpuMode = effectiveMode, configuredGpuMode = settings.GpuMode, settings.Threads, cpuName, cpu,
				ramAvailableMib = ram, ramTotalMib = mem.TotalPhysMiB,
				commitAvailMib = mem.AvailCommitMiB, commitTotalMib = mem.TotalCommitMiB,
				devices = devices.Select(g => new { g.Device, g.Name, g.VendorId, g.DeviceId, g.Driver, g.IsDiscrete,
					totalMib = g.TotalVramMiB, freeMib = g.FreeVramMiB, budgetMib = g.BudgetMiB, g.Measured, sharedMib = g.SharedMiB }),
				candidates = plans.Select(c => new { c.Plan.DeviceArg, c.Plan.Tier }), probeMs = elapsed.ElapsedMilliseconds
			});
			EngineStartException? last = null;
			int attempts = 0;
			bool visionFallbackPending = false;
			while (plans.Count > 0)
			{
				var candidate = plans[0];
				plans.RemoveAt(0);
				var plan = candidate.Plan;
				if (plan.UseGpu && attempts >= 3 && !visionFallbackPending) continue;
				visionFallbackPending = false;
				token.ThrowIfCancellationRequested();
				await Slot.WaitForExitAsync(token).ConfigureAwait(false);
				if (plan.UseGpu && candidate.Gpu != null)
					await SettleCrossAdapterAsync(Slot, candidate.Gpu.PhysicalKey, load, attempts + 1, token).ConfigureAwait(false);
				bool mount = VisionPreference.Mount(requirement, vision, plan.LazyMmproj);
				attempts++;
				var pending = new EngineSession(candidate, mount) { LoadId = load, Attempt = attempts };
				long before = elapsed.ElapsedMilliseconds;
				try
				{
					var startMem = HardwareProfile.ReadMemory();
					if (plan.UseGpu)
					{
						PendingLoads.Record(HostId, "engine_starting", candidate.Gpu?.PhysicalKey, InferenceTrace.Model(model.File), mount);
						gpuMarked = true;
					}
					else if (gpuMarked)
					{
						PendingLoads.Clear(HostId);
						gpuMarked = false;
					}
					AppLog.DurableEvent("engine_starting", new { load, attempts, mount,
						model = InferenceTrace.Model(model.File), weightsMib = MiB(weights), projectorMib = vision ? MiB(projector) : 0,
						plan = InferenceTrace.Plan(candidate), uptimeMs = Environment.TickCount64,
						ramAvailableMib = startMem.AvailPhysMiB, availableCommitMib = startMem.AvailCommitMiB, commitTotalMib = startMem.TotalCommitMiB });
					await pending.StartAsync(engineDirectory, weights, model.File, projector, token,
						plan.UseGpu ? (pid, startTicks) => PendingLoads.Record(HostId, "engine_loading", candidate.Gpu?.PhysicalKey, InferenceTrace.Model(model.File), mount, pid, startTicks) : null)
						.ConfigureAwait(false);
					token.ThrowIfCancellationRequested();
					session = pending;
					activePlan = plan;
					if (gpuMarked) { PendingLoads.Clear(HostId); gpuMarked = false; }
					var readyMem = HardwareProfile.ReadMemory();
					var readyProc = pending.ReadProcessMetrics();
					AppLog.Event("engine_ready", new { load, attempts, mount, pending.OffloadedLayers, pending.TotalLayers, lastPhase = pending.LastPhase,
						plan = InferenceTrace.Plan(candidate), startMs = elapsed.ElapsedMilliseconds - before, totalMs = elapsed.ElapsedMilliseconds,
						ramAvailableMib = readyMem.AvailPhysMiB, commitAvailMib = readyMem.AvailCommitMiB,
						workingSetMib = readyProc.WorkingSetMib, peakWorkingSetMib = readyProc.PeakWorkingSetMib, ioReadMib = readyProc.IoReadMib });
					return pending;
				}
				catch (EngineStartException ex) when (!token.IsCancellationRequested)
				{
					last = ex;
					pending.StopReason = "failed";
					var failMem = HardwareProfile.ReadMemory();
					var failProc = pending.ReadProcessMetrics();
					AppLog.Event("engine_failed", new { load, attempts, mount, lastPhase = pending.LastPhase,
						pending.OffloadedLayers, pending.TotalLayers, plan = InferenceTrace.Plan(candidate),
						ex.Fault, ex.ExitCode, elapsedMs = elapsed.ElapsedMilliseconds - before,
						ramAvailableMib = failMem.AvailPhysMiB, commitAvailMib = failMem.AvailCommitMiB,
						peakWorkingSetMib = failProc.PeakWorkingSetMib, ioReadMib = failProc.IoReadMib });
					// Projector corruption on a required screenshot must not penalize healthy GPUs.
					if (required && ex.Fault == EngineFault.Projector)
						throw new AnswerUnavailableException("当前模型的视觉投影文件无法加载，请在「设置 → 本机模型」检查或重新下载。");
					// Optional vision must not prevent a text-only launch.
					if (mount && !required && VisionPreference.CanDropVision(ex.Fault))
					{
						requirement = VisionRequirement.TextOnly;
						image = false;
						vision = false;
						visionFallbackPending = true;
						AppLog.Event("vision_fallback", new { load, attempts, ex.Fault });
						plans.Insert(0, candidate with { Plan = plan with { LazyMmproj = true } });
						continue;
					}
					if (!plan.UseGpu && plans.Count > 0 && ex.Fault != EngineFault.Model)
					{
						// A failed CPU trial must not strand a previously usable GPU configuration.
						Profiles.RecordFailure(candidate.Fault(EngineFault.Unknown, image), EngineFault.Unknown,
							candidate.AvailableMiB, DateTimeOffset.UtcNow);
						continue;
					}
					if (!plan.UseGpu || ex.Fault == EngineFault.Model) throw;
					RememberFailure(candidate, ex.Fault, image);
					plans.RemoveAll(next => InferencePlanner.SkipAfter(candidate, next, ex.Fault));
				}
				finally
				{
					if (session != pending)
					{
						if (token.IsCancellationRequested)
						{
							pending.StopReason = "interrupted";
							var intProc = pending.ReadProcessMetrics();
							AppLog.Event("engine_interrupted", new { load, attempts, lastPhase = pending.LastPhase,
								peakWorkingSetMib = intProc.PeakWorkingSetMib, ioReadMib = intProc.IoReadMib,
								cancelled = cancellation.IsCancellationRequested, elapsedMs = elapsed.ElapsedMilliseconds });
						}
						Retire(pending);
					}
				}
			}
			if (last != null) throw last;
			throw new AnswerUnavailableException("没有可用的 GPU 配置，请检查 Vulkan 驱动或切换为自动模式。");
		}
		catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
		{
			throw new TimeoutException("模型加载超过 3 分钟。请检查 U 盘读取速度及可用内存。");
		}
		finally
		{
			if (gpuMarked) PendingLoads.Clear(HostId);
			// A ready session keeps exclusive use until StopServer.
			if (entered && session == null) Slot.Release();
		}
	}

	private void RememberFailure(PlanCandidate candidate, EngineFault fault, bool image)
	{
		AppLog.Event("engine_fault", new { candidate.Plan.Tier, fault, image, availableMib = candidate.AvailableMiB });
		if (candidate.Plan.UseGpu && settings.GpuMode == "auto")
			Profiles.RecordFailure(candidate.Fault(fault, image), fault, candidate.AvailableMiB, DateTimeOffset.UtcNow);
	}

	internal IAsyncEnumerable<AnswerChunk> StreamAsync(Question question, CancellationToken cancellation) =>
		AnswerStream.Run((emit, token) => GenerateAsync(question, emit, token), cancellation);

	internal Task<string> AnswerAsync(string question, CancellationToken cancellation) =>
		AnswerStream.CollectAsync(StreamAsync(new Question(question), cancellation), cancellation);

	private async Task GenerateAsync(Question question, Func<AnswerChunk, ValueTask> emit, CancellationToken cancellation)
	{
		using var standalone = RequestAccounting.Current == null ? new RequestAccounting() : null;
		var accounting = RequestAccounting.Current!;
		using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation, lifetime.Token);
		var token = linked.Token;
		var watch = Stopwatch.StartNew();
		bool entered = false;
		long? readyMs = null, firstTextMs = null;
		string outcome = "failed";
		int recoveries = 0;
		string? requestLoad = null;
		PlanCandidate? requestPlan = null;
		string stage = "waiting";
		GenerationEndReason? endReason = null;
		RequestStats stats = new();
		try
		{
			if (Volatile.Read(ref disposed) != 0) throw new OperationCanceledException(cancellation);
			await gate.WaitAsync(token).ConfigureAwait(false);
			entered = true;
			stage = "loading";
			AnswerInstructions.Validate(question);
			bool image = !question.Image.IsEmpty;
			await emit(new(Stage: image && session?.Mounted != true ? "加载视觉模块" : "准备中")).ConfigureAwait(false);
			Preference.LastWasImage = image;
			long retrievalStart = watch.ElapsedMilliseconds;
			if (!image && retrievalEnabled && Library.TeacherAnswer(question.Text) is { } teacher)
			{
				token.ThrowIfCancellationRequested();
				stats.RetrievalMs = watch.ElapsedMilliseconds - retrievalStart;
				stats.ReferenceChars = stats.AnswerChars = teacher.Answer.Length;
				accounting.NoGeneration = true;
				stage = "teacher_answer";
				FieldTestLog.Current?.Add("teacher_answer", new { teacher.Source, teacher.Answer });
				await emit(new(Delta: teacher.Answer, ReferenceSource: teacher.Source)).ConfigureAwait(false);
				firstTextMs = watch.ElapsedMilliseconds;
				outcome = "ok";
				endReason = GenerationEndReason.Completed;
				return;
			}
			var need = image ? VisionRequirement.RequireVision : VisionRequirement.TextOnly;
			var previous = session;
			var engine = await EnsureReadyAsync(need, token).ConfigureAwait(false);
			requestLoad = engine.LoadId;
			requestPlan = engine.Candidate;
			readyMs = watch.ElapsedMilliseconds;
			for (int round = 0; ; round++)
			{
				bool streamed = false;
				bool retried = false;
				ValueTask Forward(AnswerChunk chunk)
				{
					if (chunk.Stage != null) stage = chunk.Stage switch
					{
						"检索资料" => "retrieval", "思考中" => "reasoning", "生成中" => "answer", _ => "prefill"
					};
					streamed |= !string.IsNullOrWhiteSpace(chunk.Delta);
					if (!string.IsNullOrWhiteSpace(chunk.Delta)) firstTextMs ??= watch.ElapsedMilliseconds;
					retried |= chunk.ReplaceText != null;
					return emit(chunk);
				}
				try
				{
					await AnswerOnceAsync(engine, question, Forward, token, round > 0, engine != previous, watch, stats).ConfigureAwait(false);
					endReason = GenerationEndReason.Completed;
					outcome = "ok";
					return;
				}
				catch (GenerationInterrupted ex) when (ex.Reason == GenerationEndReason.Stalled)
				{
					AppLog.Event("engine_recycle", new { load = engine.LoadId, reason = ex.Reason });
					StopServer("stall");
					Profiles.RecordStall(engine.Candidate, DateTimeOffset.UtcNow);
					throw;
				}
				catch (Exception ex) when (!token.IsCancellationRequested &&
					ex is HttpRequestException or IOException or AnswerUnavailableException or System.Text.Json.JsonException)
				{
					if (!engine.Exited && engine.Fault == EngineFault.Unknown && ex is HttpRequestException or IOException)
						await Task.Delay(150, token).ConfigureAwait(false);
					if (!engine.Exited && engine.Fault == EngineFault.Unknown)
					{
						if (ex is not GenerationInterrupted { Reason: GenerationEndReason.EmptyResponse
							or GenerationEndReason.ContextLimit or GenerationEndReason.OutputLimit or GenerationEndReason.LengthLimitUnknown })
							await ReleaseSlotAsync(engine).ConfigureAwait(false);
						throw;
					}
					token.ThrowIfCancellationRequested();
					var failed = engine.Candidate;
					var reason = engine.Fault;
					StopServer("recovery");
					RememberFailure(failed, reason, image);
					// Don't overwrite a visible answer or multiply the normal content retry.
					if (round != 0 || streamed || retried || reason == EngineFault.Model)
						throw new GenerationInterrupted(GenerationEndReason.EngineFailure);
					await emit(new(Stage: "重新作答", ReferenceSource: "")).ConfigureAwait(false);
					recoveries++;
					stage = "recovery";
					engine = await EnsureReadyAsync(need, token, failed, reason).ConfigureAwait(false);
					requestLoad = engine.LoadId;
					requestPlan = engine.Candidate;
				}
			}
		}
		catch (Exception error)
		{
			endReason = GenerationInterrupted.Classify(error);
			outcome = endReason.ToString()!;
			if (error is not (GenerationInterrupted or OperationCanceledException)) AppLog.Failure("request_failed", error);
			throw;
		}
		finally
		{
			var endMem = HardwareProfile.ReadMemory();
			long? engineWsMib = session?.ReadProcessMetrics().WorkingSetMib;
			accounting.EngineSummary = new { outcome, stage, endReason, partial = firstTextMs.HasValue && outcome != "ok" && endReason != GenerationEndReason.UserCancelled, model = InferenceTrace.Model(model.File),
				image = !question.Image.IsEmpty, imageBytes = question.Image.Length, inputChars = question.Text?.Length,
				answerChars = stats.AnswerChars, thinkingChars = stats.ThinkingChars,
				retrievalMs = stats.RetrievalMs, referenceChars = stats.ReferenceChars, referenceHit = stats.ReferenceChars > 0,
				coldStart = stats.ColdStart,
				ramAvailableMib = endMem.AvailPhysMiB, commitAvailMib = endMem.AvailCommitMiB, engineWorkingSetMib = engineWsMib,
				readyMs, firstTextMs, totalMs = watch.ElapsedMilliseconds, recoveries,
				load = requestLoad,
				plan = requestPlan != null ? InferenceTrace.Plan(requestPlan) : null };
			if (entered) gate.Release();
			standalone?.End(endReason ?? GenerationEndReason.TransportInterrupted,
				firstTextMs.HasValue && outcome != "ok" && endReason != GenerationEndReason.UserCancelled,
				0, watch.ElapsedMilliseconds);
		}
	}

	private sealed class RequestStats
	{
		internal int AnswerChars, ThinkingChars, ReferenceChars;
		internal long RetrievalMs;
		internal bool ColdStart;
	}

	private async Task ReleaseSlotAsync(EngineSession engine)
	{
		if (session != engine) return;
		bool idle = await engine.WaitForIdleSlotAsync().ConfigureAwait(false);
		AppLog.Event("slot_check", new { load = engine.LoadId, idle, recycled = !idle });
		if (!idle && session == engine) StopServer("slot_busy");
	}

	private async Task AnswerOnceAsync(EngineSession engine, Question question,
		Func<AnswerChunk, ValueTask> emit, CancellationToken token, bool recovering, bool coldStart, Stopwatch requestTime, RequestStats stats)
	{
		var candidate = engine.Candidate;
		var plan = candidate.Plan;
		bool image = !question.Image.IsEmpty;
		int context = plan.EffectiveContextSize;
		var timer = Stopwatch.StartNew();
		string reference = "";
		var exam = new ExamRequest(Strategy);
		if (!image) exam.Read(question.Text);
		if (!recovering && retrievalEnabled && (!image || context >= 2048 && HasImageSources))
		{
			await emit(new(Stage: "检索资料")).ConfigureAwait(false);
			try
			{
				var found = image
					? await ScreenshotReferenceAsync(question.Image, context, token, exam).ConfigureAwait(false)
					: FindReference(question.Text, context, exam);
				reference = found.Text;
				if (found.Source != null)
					await emit(new(ReferenceSource: found.Source)).ConfigureAwait(false);
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or ArgumentException)
			{
				AppLog.Failure("retrieval_failed", ex);
			}
		}
		await emit(new(Stage: image ? "识图中" : "作答中")).ConfigureAwait(false);
		long retrieval = timer.ElapsedMilliseconds;
		stats.RetrievalMs = retrieval;
		stats.ReferenceChars = reference.Length;
		stats.ColdStart = coldStart;
		var history = Profiles.History(candidate, image, DateTimeOffset.UtcNow);
		int baseline = AdaptivePolicy.Budget(plan, image, history);
		int budget = recovering ? 0 : exam.Budget(model.File, context, image, baseline, history.GenTps);
		FieldTestLog.Current?.Add("exam", new { exam.Paper, exam.Match, exam.Shadow, budget, baseline,
			Strategy.DynamicBudget, Strategy.SpecialtyPrompts, Strategy.QualityCheck, Strategy.ShadowLookup,
			retrievalEnabled, hasReference = reference.Length > 0, history.GenTps, device = plan.DeviceArg,
			cpu = InferenceTrace.CpuName(), gpu = candidate.Gpu?.Name, plan.GpuLayers,
			actualLayers = engine.OffloadedLayers, plan.DecodeThreads, plan.BatchThreads });
		double beforeSendMs = requestTime.Elapsed.TotalMilliseconds;
		engine.BeginRequest();
		InferenceMetrics sample;
		try
		{
			sample = await LocalInference.RunAsync(engine.Client, engine.Address, model.File, context,
				question, recovering ? "" : reference, emit, token, budget, engine.ExitToken, recovering, Temperature, Seed, load: engine.LoadId, exam: exam).ConfigureAwait(false);
		}
		catch (OperationCanceledException) when (!lifetime.IsCancellationRequested)
		{
			await ReleaseSlotAsync(engine).ConfigureAwait(false);
			throw;
		}
		token.ThrowIfCancellationRequested();
		stats.AnswerChars = sample.AnswerChars;
		stats.ThinkingChars = sample.ThinkingChars;
		sample.RequestFirstMs = sample.FirstAnswerMs + beforeSendMs;
		sample.TotalMs = requestTime.Elapsed.TotalMilliseconds;
		sample.Retried |= recovering;
		sample.ColdStart = coldStart;
		sample.OffloadedLayers = engine.OffloadedLayers;
		var updated = Profiles.Observe(candidate, image, sample, DateTimeOffset.UtcNow);
		AppLog.Event("tuning", new
		{
			load = engine.LoadId, image, coldStart, promptAccepted = updated.PromptSamples > history.PromptSamples, retrievalMs = retrieval, retrievalEnabled, referenceChars = reference.Length, sample.Retried,
			budget, baseline, nextBudget = exam.Budget(model.File, context, image, updated.Budget, updated.GenTps),
			floor = Math.Min(budget, AdaptivePolicy.Floor(plan, image)), updated.Trend, updated.ValidSamples,
			accepted = !sample.Retried && sample.GeneratedTokens >= 32 && sample.GenTps is > 0 and <= 10000, previousTps = history.GenTps, emaTps = updated.GenTps,
			sampleReason = sample.Retried ? "retry" : sample.GeneratedTokens < 32 ? "short" :
				sample.GenTps is not (> 0 and <= 10000) ? "invalid_rate" : "accepted",
			emaFirstAnswerMs = updated.FirstAnswerMs, updated.Completed, updated.Retries,
			ramAvailableMib = HardwareProfile.GetAvailablePhysicalMemoryMiB()
		});
	}

	internal static int EstimateTokens(string text)
	{
		if (string.IsNullOrEmpty(text)) return 0;
		double count = 0;
		foreach (char c in text)
			count += c > 0x7F ? 1.5 : 0.35;
		return (int)Math.Ceiling(count);
	}

	internal static (string Text, string? Source) FitReferenceToBudget(
		IReadOnlyList<(string Text, string Source)> candidates,
		int budgetTokens)
	{
		if (candidates.Count == 0 || budgetTokens < 80)
			return ("", null);

		var selected = new List<string>();
		string? firstSource = null;
		int usedTokens = 0;

		foreach (var (text, source) in candidates)
		{
			if (string.IsNullOrWhiteSpace(text)) continue;
			int est = EstimateTokens(text) + (selected.Count > 0 ? 1 : 0);
			if (usedTokens + est <= budgetTokens)
			{
				selected.Add(text);
				firstSource ??= source;
				usedTokens += est;
				continue;
			}
			if (selected.Count == 0)
			{
				int remaining = budgetTokens - usedTokens;
				string trimmed = TrimToTokenBudget(text, remaining);
				if (!string.IsNullOrWhiteSpace(trimmed))
				{
					selected.Add(trimmed);
					firstSource = source;
				}
			}
			break;
		}

		return selected.Count == 0 ? ("", null) : (string.Join("\n\n", selected), firstSource);
	}

	private static string TrimToTokenBudget(string text, int budgetTokens)
	{
		double used = 0;
		int cut = 0, boundary = 0;
		while (cut < text.Length)
		{
			char c = text[cut];
			used += c > 0x7F ? 1.5 : 0.35;
			if (used > budgetTokens) break;
			cut++;
			if (c is '\n' or '。' or '！' or '？' or '；' or ';') boundary = cut;
		}
		if (cut > 0 && char.IsHighSurrogate(text[cut - 1])) cut--;
		return text[..(boundary > cut / 2 ? boundary : cut)].Trim();
	}

	private bool HasImageSources => Library.Status.PassageCount > 0 || courseAnswers.Value.Available ||
		File.Exists(Path.Combine(root, "knowledge", "network-textbook.json")) ||
		File.Exists(Path.Combine(root, "knowledge", "algorithms.json"));

	internal Func<ReadOnlyMemory<byte>, CancellationToken, Task<string>> Recognize { get; init; } = PaddleOcr.WithFallbackAsync;

	internal async Task<(string Text, string? Source)> ScreenshotReferenceAsync(ReadOnlyMemory<byte> bytes,
		int context, CancellationToken token, ExamRequest? exam = null)
	{
		if (!retrievalEnabled || context < 2048 || !HasImageSources) return ("", null);
		using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
		timeout.CancelAfter(TimeSpan.FromMilliseconds(1500));
		var timer = Stopwatch.StartNew();
		string recognized = "";
		string result = "unavailable";
		string matchKind = "none";
		int? ocrBudget = null;
		try
		{
			recognized = await Recognize(bytes, timeout.Token).WaitAsync(timeout.Token).ConfigureAwait(false);
			FieldTestLog.Current?.Add("ocr_text", recognized);
			result = string.IsNullOrWhiteSpace(recognized) ? "empty" : "read";
			if (result != "read" || recognized.Contains('\uFFFD')) return ("", null);
			token.ThrowIfCancellationRequested();
			if (!retrievalEnabled || recognized.Length is < 8 or > 1800)
			{
				matchKind = "skipped_len";
				return ("", null);
			}
			string query = recognized.ReplaceLineEndings("\n").Trim();
			exam?.Read(query);
			int budget = Math.Min(256, context / 2 - EstimateTokens(query) - 384);
			ocrBudget = budget;
			if (budget < 80)
			{
				matchKind = "skipped_budget";
				return ("", null);
			}
			var reference = Retrieve(query, budget, image: true, exam);
			if (reference.Source != null)
				matchKind = reference.Source == "课程题库" ? "course_bank" : "library_passage";
			return reference;
		}
		catch (Exception ex) when (ex is not OutOfMemoryException)
		{
			token.ThrowIfCancellationRequested();
			result = timeout.IsCancellationRequested ? "timeout" : "unavailable";
			matchKind = "error";
			return ("", null);
		}
		finally
		{
			AppLog.Event("image_ocr", new { result, matchKind, imageBytes = bytes.Length, recognizedChars = recognized.Length,
				budget = ocrBudget, elapsedMs = timer.ElapsedMilliseconds });
		}
	}

	internal (string Text, string? Source) FindReference(string question, int context, ExamRequest? exam = null)
	{
		int budget = Math.Min(context / 4, context / 2 - EstimateTokens(question) - 256);
		if (!retrievalEnabled || budget < 80) return ("", null);
		return Retrieve(question.ReplaceLineEndings("\n").Trim(), budget, image: false, exam);
	}

	private (string Text, string? Source) Retrieve(string query, int budget, bool image, ExamRequest? exam)
	{
		var paper = exam?.Paper ?? (Strategy.ParsePaper ? ExamPaper.Read(query) : null);
		string[] parts = paper?.Parts ?? LibraryQuestions.SplitQuery(query);
		if (parts.Length == 0) return ("", null);
		var extracts = new List<string>();
		var evidence = new List<ExamRequest.ExactEvidence>();
		var excerpts = new List<string>();
		string? source = null;
		foreach (string part in parts)
		{
			var question = LibraryQuestions.Parse(part, document: false);
			if (question == null) return ("", null);
			var hit = Library.Resolve(question);
			FieldTestLog.Current?.Add("library_lookup", new { options = question.Options.Length, hit.Conflict,
				hit.Source, hit.Answer, hit.TeacherAnswer });
			if (hit.Conflict) { exam?.Conflict(); return ("", null); }
			string? answer = hit.Answer;
			string? origin = hit.Source;
			bool sameOrder = hit.SameOrder;
			bool verifiedIndependent = hit.VerifiedIndependent;
			if (!question.MissingContext && courseAnswers.Value.Find(part) is string key)
			{
				// The packaged bank verifies the complete question including option order.
				// Resolve its key against those options too, never expose its answer letters.
				string? bank = LibraryQuestions.Parse(part, document: false, bankKey: key)?.Answer;
				FieldTestLog.Current?.Add("course_lookup", new { key, answer = bank });
				if (bank == null || answer != null && !LibraryQuestions.SameAnswer(answer, bank))
				{ exam?.Conflict(); return ("", null); }
				answer = bank;
				origin = "课程题库";
				sameOrder = true;
				verifiedIndependent = false;
			}
			if (answer == null)
			{
				if (parts.Length > 1 || question.Options.Length > 0 || LibraryQuestions.LooksLikeQuiz(part) || question.MissingContext)
					return ("", null);
				var notes = FindNotes(part, budget, image);
				if (notes.Source != null) exam?.Notes();
				return notes;
			}
			evidence.Add(new(question, answer, sameOrder, verifiedIndependent));
			string excerpt = LibraryQuestions.Format(question, answer, budget);
			if (excerpt.Length == 0) return ("", null);
			excerpts.Add(excerpt);
			extracts.Add(parts.Length == 1 ? excerpt : $"第{extracts.Count + 1}道题（按原题顺序）{excerpt}");
			source ??= origin;
		}
		string result = string.Join("\n\n", extracts);
		if (EstimateTokens(result) > budget) return ("", null);
		string[] excerptArray = excerpts.ToArray();
		bool accepted = exam != null
			? exam.Exact(evidence, Library.Status is { Indexing: false, FailedFiles: 0 }, excerptArray, paper)
			: ExamRequest.ValidateExact(paper, evidence, excerptArray);
		if (!accepted) return ("", null);
		return (result, source);
	}

	private (string Text, string? Source) FindNotes(string query, int budget, bool image)
	{
		// BM25 is for prose only. Never inject a quiz chunk, a neighboring question
		// or a paragraph selected just because its keywords overlap the question.
		string? Excerpt(string text)
		{
			foreach (string line in text.Split('\n', StringSplitOptions.TrimEntries))
			{
				if (!line.StartsWith(query, StringComparison.Ordinal) || line.Length <= query.Length) continue;
				string rest = line[query.Length..].TrimStart();
				if (rest.Length == 0) continue;
				bool delimited = query[^1] is '？' or '?' or ':' or '：';
				if (!delimited && rest[0] is not ('：' or ':')) continue;
				int end = rest.IndexOfAny(['。', '！', '？', '；']);
				if (end is 0 || end < 0 && text.Length >= 180) continue;
				string fact = query + (end < 0 ? rest : rest[..(end + 1)]);
				if (!LibraryQuestions.LooksLikeQuiz(fact) && EstimateTokens(fact) <= budget) return fact;
			}
			return null;
		}

		foreach (var p in Library.FindTop(query, 5))
			if (query.Length >= 8 && !p.Quiz && Excerpt(p.Text) is string note) return (note, p.Source);
		if (image)
		{
			if (query.Length < 12) return ("", null);
			var passages = NetworkTextbook.IsNetworkQuestion(query)
				? network.Value.Find(query, 2).Select(p => (p.Text, $"教材 p.{p.Page}"))
				: knowledge.Value.Find(query).Select(p => (p.Notes, p.Title));
			foreach (var (text, title) in passages)
				if (Excerpt(text) is string note) return (note, title);
			return ("", null);
		}
		// Built-in explanatory cards and textbook pages are independent of user answer keys.
		if (NetworkTextbook.IsNetworkQuestion(query))
		{
			if (network.Value.Find(query, 1).FirstOrDefault() is { } entry)
				return FitReferenceToBudget([(entry.Title + "：" + entry.Text, $"教材 p.{entry.Page}")], budget);
		}
		else if (knowledge.Value.Find(query).FirstOrDefault() is { } card)
			return FitReferenceToBudget([(card.Title + "：" + card.Notes, card.Title)], budget);
		return ("", null);
	}

	public void Dispose()
	{
		if (Interlocked.Exchange(ref disposed, 1) != 0) return;
		lifetime.Cancel();
		gate.Wait();
		try
		{
			StopServer("dispose");
			Profiles.Flush();
			if (ownsIndexService) indexService.Dispose();
			// Intentionally do not dispose lifetime: in-flight callers read lifetime.Token
			// before acquiring gate, and a CancellationTokenSource without a timer holds no OS handles.
		}
		finally { gate.Release(); }
	}
}
