using System.Diagnostics;

namespace OfflineAnswer;

internal enum VisionRequirement { TextOnly, PreferVision, RequireVision }

internal sealed class VisionPreference
{
	internal volatile bool LastWasImage;
	internal VisionRequirement Warmup => LastWasImage ? VisionRequirement.PreferVision : VisionRequirement.TextOnly;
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
	// Non-default values are used by the opt-in offline quality comparison only.
	internal double? Temperature { get; init; }
	internal int Seed { get; init; } = 42;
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
		using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation, lifetime.Token);
		await gate.WaitAsync(linked.Token).ConfigureAwait(false);
		try { return (await EnsureReadyAsync(Preference.Warmup, linked.Token).ConfigureAwait(false)).Address; }
		finally { gate.Release(); }
	}, cancellation);

	private void StopServer()
	{
		activePlan = null;
		session?.Dispose();
		session = null;
	}

	private async Task<EngineSession> EnsureReadyAsync(VisionRequirement requirement, CancellationToken cancellation,
		PlanCandidate? crashed = null, EngineFault crash = EngineFault.Unknown)
	{
		cancellation.ThrowIfCancellationRequested();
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
		StopServer();
		string enginePath = Path.Combine(engineDirectory, "llama-server.exe");
		string weights = AppSettings.ModelPath(root, model.File);
		if (!File.Exists(enginePath))
			throw new FileNotFoundException("缺少推理引擎 engine-13045/llama-server.exe。请重新解压便携包。", enginePath);
		if (!File.Exists(weights))
			throw new FileNotFoundException($"缺少模型 {model.File}。请重新解压便携包或在 config.json 中切换模型。", weights);

		using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
		deadline.CancelAfter(TimeSpan.FromMinutes(3));
		var token = deadline.Token;
		var elapsed = Stopwatch.StartNew();
		try
		{
			bool removable = HardwareProfile.IsRemovableDrive(weights);
			var cpu = CpuTopology.Read();
			var machine = RuntimeProfileStore.EnvironmentKey(engineDirectory, weights, projector, cpu, removable, model.ContextSize);
			string load = Guid.NewGuid().ToString("N")[..12];
			var decisions = new List<object>();
			var devices = settings.GpuMode == "cpu" ? [] : await HardwareProfile.DevicesAsync(engineDirectory, token, load).ConfigureAwait(false);
			static long MiB(string file) => (new FileInfo(file).Length + 1048575) / 1048576;
			long ram = HardwareProfile.GetAvailablePhysicalMemoryMiB();
			bool vulkan = HardwareProfile.HasVulkanBackend(engineDirectory);
			var plans = InferencePlanner.Candidates(devices, vulkan,
				cpu, settings.Threads, removable, ram, MiB(weights),
				vision ? MiB(projector) : 0, model.ContextSize, settings.GpuMode, machine, image, Profiles, DateTimeOffset.UtcNow, model.File,
				(c, reason) => decisions.Add(new { device = c.Gpu?.Device, c.Plan.Tier, reason }));
			if (crashed is { Plan.UseGpu: true })
				plans.RemoveAll(next => InferencePlanner.SkipAfter(crashed, next, crash));
			AppLog.Event("plan", new
			{
				load, requirement, decisions, model = InferenceTrace.Model(model.File), engine = "13045", weightsMib = MiB(weights),
				projectorMib = vision ? MiB(projector) : 0, image, removable, vulkan, requestedContext = model.ContextSize,
				settings.GpuMode, settings.Threads, cpuName = InferenceTrace.CpuName(), cpu,
				ramAvailableMib = ram, ramTotalMib = HardwareProfile.TotalMemoryMiB(),
				devices = devices.Select(g => new { g.Device, g.Name, g.VendorId, g.DeviceId, g.Driver, g.IsDiscrete,
					totalMib = g.TotalVramMiB, freeMib = g.FreeVramMiB, budgetMib = g.BudgetMiB, g.Measured, sharedMib = g.SharedMiB }),
				candidates = plans.Select(c => new { c.Plan.DeviceArg, c.Plan.Tier }), probeMs = elapsed.ElapsedMilliseconds
			});
			EngineStartException? last = null;
			int attempts = 0;
			while (plans.Count > 0)
			{
				var candidate = plans[0];
				plans.RemoveAt(0);
				var plan = candidate.Plan;
				if (plan.UseGpu && attempts >= 3) continue;
				token.ThrowIfCancellationRequested();
				bool mount = VisionPreference.Mount(requirement, vision, plan.LazyMmproj);
				var pending = new EngineSession(candidate, mount) { LoadId = load };
				attempts++;
				long before = elapsed.ElapsedMilliseconds;
				try
				{
					await pending.StartAsync(engineDirectory, weights, model.File, projector, token).ConfigureAwait(false);
					token.ThrowIfCancellationRequested();
					session = pending;
					activePlan = plan;
					AppLog.Event("engine_ready", new { load, attempts, mount, pending.OffloadedLayers, plan = InferenceTrace.Plan(candidate),
						startMs = elapsed.ElapsedMilliseconds - before, totalMs = elapsed.ElapsedMilliseconds,
						ramAvailableMib = HardwareProfile.GetAvailablePhysicalMemoryMiB() });
					return pending;
				}
				catch (EngineStartException ex) when (!token.IsCancellationRequested)
				{
					last = ex;
					AppLog.Event("engine_failed", new { load, attempts, mount, plan = InferenceTrace.Plan(candidate),
						ex.Fault, ex.ExitCode, elapsedMs = elapsed.ElapsedMilliseconds - before });
					// Optional vision must not prevent a text-only launch.
					if (mount && !required)
					{
						requirement = VisionRequirement.TextOnly;
						image = false;
						vision = false;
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
							AppLog.Event("engine_interrupted", new { load, attempts, cancelled = cancellation.IsCancellationRequested, elapsedMs = elapsed.ElapsedMilliseconds });
						pending.Dispose();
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
		using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation, lifetime.Token);
		var token = linked.Token;
		AppLog.Request.Value ??= Guid.NewGuid().ToString("N")[..12];
		var watch = Stopwatch.StartNew();
		bool entered = false;
		long? readyMs = null, firstTextMs = null;
		string outcome = "failed";
		int recoveries = 0;
		string? requestLoad = null;
		PlanCandidate? requestPlan = null;
		string stage = "waiting";
		GenerationEndReason? endReason = null;
		try
		{
			await gate.WaitAsync(token).ConfigureAwait(false);
			entered = true;
			stage = "loading";
			AnswerInstructions.Validate(question);
			bool image = !question.Image.IsEmpty;
			await emit(new(Stage: image && session?.Mounted != true ? "加载视觉模块" : "准备中")).ConfigureAwait(false);
			Preference.LastWasImage = image;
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
					await AnswerOnceAsync(engine, question, Forward, token, round > 0, engine != previous, watch).ConfigureAwait(false);
					endReason = GenerationEndReason.Completed;
					outcome = "ok";
					return;
				}
				catch (GenerationInterrupted ex) when (ex.Reason == GenerationEndReason.Stalled)
				{
					AppLog.Event("engine_recycle", new { load = engine.LoadId, reason = ex.Reason });
					StopServer();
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
					StopServer();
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
			AppLog.Event("request_end", new { outcome, stage, endReason, partial = firstTextMs.HasValue && outcome != "ok" && endReason != GenerationEndReason.UserCancelled, model = InferenceTrace.Model(model.File),
				image = !question.Image.IsEmpty, imageBytes = question.Image.Length, inputChars = question.Text?.Length,
				readyMs, firstTextMs, totalMs = watch.ElapsedMilliseconds, recoveries,
				load = requestLoad,
				plan = requestPlan != null ? InferenceTrace.Plan(requestPlan) : null });
			if (entered) gate.Release();
		}
	}

	private async Task ReleaseSlotAsync(EngineSession engine)
	{
		if (session != engine) return;
		bool idle = await engine.WaitForIdleSlotAsync().ConfigureAwait(false);
		AppLog.Event("slot_check", new { load = engine.LoadId, idle, recycled = !idle });
		if (!idle && session == engine) StopServer();
	}

	private async Task AnswerOnceAsync(EngineSession engine, Question question,
		Func<AnswerChunk, ValueTask> emit, CancellationToken token, bool recovering, bool coldStart, Stopwatch requestTime)
	{
		var candidate = engine.Candidate;
		var plan = candidate.Plan;
		bool image = !question.Image.IsEmpty;
		int context = plan.EffectiveContextSize;
		var timer = Stopwatch.StartNew();
		string reference = "";
		if (!recovering && retrievalEnabled && (!image || context >= 2048 && HasImageSources))
		{
			await emit(new(Stage: "检索资料")).ConfigureAwait(false);
			try
			{
				var found = image
					? await ScreenshotReferenceAsync(question.Image, context, token).ConfigureAwait(false)
					: FindReference(question.Text, context);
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
		var history = Profiles.History(candidate, image, DateTimeOffset.UtcNow);
		int budget = AdaptivePolicy.Budget(plan, image, history);
		double beforeSendMs = requestTime.Elapsed.TotalMilliseconds;
		engine.BeginRequest();
		InferenceMetrics sample;
		try
		{
			sample = await LocalInference.RunAsync(engine.Client, engine.Address, model.File, context,
				question, recovering ? "" : reference, emit, token, budget, engine.ExitToken, recovering, Temperature, Seed, load: engine.LoadId).ConfigureAwait(false);
		}
		catch (OperationCanceledException) when (!lifetime.IsCancellationRequested)
		{
			await ReleaseSlotAsync(engine).ConfigureAwait(false);
			throw;
		}
		token.ThrowIfCancellationRequested();
		sample.RequestFirstMs = sample.FirstAnswerMs + beforeSendMs;
		sample.TotalMs = requestTime.Elapsed.TotalMilliseconds;
		sample.Retried |= recovering;
		sample.ColdStart = coldStart;
		sample.OffloadedLayers = engine.OffloadedLayers;
		var updated = Profiles.Observe(candidate, image, sample, DateTimeOffset.UtcNow);
		AppLog.Event("tuning", new
		{
			load = engine.LoadId, image, coldStart, promptAccepted = updated.PromptSamples > history.PromptSamples, retrievalMs = retrieval, retrievalEnabled, referenceChars = reference.Length, sample.Retried,
			budget, nextBudget = updated.Budget,
			floor = AdaptivePolicy.Floor(plan, image), updated.Trend, updated.ValidSamples,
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

	internal Func<ReadOnlyMemory<byte>, CancellationToken, Task<string>> Recognize { get; init; } = WindowsOcr.RecognizeImageAsync;

	internal async Task<(string Text, string? Source)> ScreenshotReferenceAsync(ReadOnlyMemory<byte> bytes,
		int context, CancellationToken token)
	{
		if (!retrievalEnabled || context < 2048 || !HasImageSources) return ("", null);
		using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
		timeout.CancelAfter(TimeSpan.FromMilliseconds(1500));
		var timer = Stopwatch.StartNew();
		string recognized;
		string result = "unavailable";
		try
		{
			recognized = await Recognize(bytes, timeout.Token).WaitAsync(timeout.Token).ConfigureAwait(false);
			result = string.IsNullOrWhiteSpace(recognized) ? "empty" : "read";
		}
		catch (Exception ex) when (ex is not OutOfMemoryException)
		{
			token.ThrowIfCancellationRequested();
			result = timeout.IsCancellationRequested ? "timeout" : "unavailable";
			return ("", null);
		}
		finally { AppLog.Event("image_ocr", new { result, elapsedMs = timer.ElapsedMilliseconds }); }
		token.ThrowIfCancellationRequested();
		if (!retrievalEnabled || recognized.Length is < 8 or > 1800) return ("", null);
		// The bank checks the whole question including labels, numbers, and option order.
		// For passages require the full OCR text as a contiguous literal, never just a keyword hit.
		string query = recognized.ReplaceLineEndings("\n").Trim();
		int budget = Math.Min(256, context / 2 - EstimateTokens(query) - 384);
		if (budget < 80) return ("", null);
		if (courseAnswers.Value.Find(query) is { Length: > 0 and <= 32 } key)
			return FitReferenceToBudget([($"课程题库的候选答案为 {key}。", "课程题库")], budget);
		if (query.Length < 12) return ("", null);
		var passages = Library.FindTop(query, 3).Select(p => (p.Text, p.Source));
		if (NetworkTextbook.IsNetworkQuestion(query))
			passages = passages.Concat(network.Value.Find(query, 2).Select(p => (p.Text, $"教材 p.{p.Page}")));
		else
			passages = passages.Concat(knowledge.Value.Find(query).Select(p => (p.Notes, p.Title)));
		foreach (var (text, source) in passages)
		{
			string normalized = text.ReplaceLineEndings("\n");
			int index = normalized.IndexOf(query, StringComparison.Ordinal);
			if (index < 0 || EstimateTokens(query) >= budget) continue;
			return FitReferenceToBudget([(normalized[index..], source)], budget);
		}
		return ("", null);
	}

	private (string Text, string? Source) FindReference(string question, int context)
	{
		// Estimates limit optional sources only. They never reject or truncate a question.
		int budget = Math.Min(context / 4, context / 2 - EstimateTokens(question) - 256);
		if (budget < 80) return ("", null);
		var candidates = new List<(string Text, string Source)>();
		if (courseAnswers.Value.Find(question) is string answer)
			candidates.Add(($"课程题库的候选答案为 {answer}。", "课程题库"));
		if (NetworkTextbook.IsNetworkQuestion(question))
		{
			if (network.Value.Find(question, 1).FirstOrDefault() is { } entry)
				candidates.Add((entry.Title + "：" + entry.Text, $"教材 p.{entry.Page}"));
		}
		else if (knowledge.Value.Find(question).FirstOrDefault() is { } card)
			candidates.Add((card.Title + "：" + card.Notes, card.Title));

		if (candidates.Count == 0)
			foreach (var p in indexService.Library.FindTop(question, 2))
				candidates.Add((p.Source + "：" + p.Text, p.Source));
		return FitReferenceToBudget(candidates, budget);
	}

	public void Dispose()
	{
		if (Interlocked.Exchange(ref disposed, 1) != 0) return;
		lifetime.Cancel();
		gate.Wait();
		try
		{
			StopServer();
			Profiles.Flush();
			if (ownsIndexService) indexService.Dispose();
			lifetime.Dispose();
		}
		finally { gate.Release(); }
	}
}
