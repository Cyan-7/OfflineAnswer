using System.Diagnostics;

namespace OfflineAnswer;

internal sealed class LocalModel(string root, AppSettings settings, LibraryIndexService? sharedIndex = null) : IDisposable
{
	private readonly ModelEntry model = settings.ActiveModelProfile;
	private readonly string projector = AppSettings.ProjectorPath(root, settings.ActiveModel);
	private readonly string engineDirectory = ResolveEngineDirectory(root);

	private readonly CancellationTokenSource lifetime = new CancellationTokenSource();

	private readonly SemaphoreSlim gate = new(1, 1);
	internal RuntimeProfileStore Profiles { get; init; } = new(root);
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
		try { return (await EnsureReadyAsync(false, linked.Token).ConfigureAwait(false)).Address; }
		finally { gate.Release(); }
	}, cancellation);

	private void StopServer()
	{
		activePlan = null;
		session?.Dispose();
		session = null;
	}

	private async Task<EngineSession> EnsureReadyAsync(bool image, CancellationToken cancellation,
		PlanCandidate? crashed = null, EngineFault crash = EngineFault.Unknown)
	{
		cancellation.ThrowIfCancellationRequested();
		if (session is { Exited: false } live && (!image || live.Mounted)) return live;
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
		bool vision = File.Exists(projector);
		if (image && !vision) throw new AnswerUnavailableException("当前模型缺少视觉投影文件，无法识别截图。");

		using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
		deadline.CancelAfter(TimeSpan.FromMinutes(3));
		var token = deadline.Token;
		var elapsed = Stopwatch.StartNew();
		try
		{
			bool removable = HardwareProfile.IsRemovableDrive(weights);
			var cpu = CpuTopology.Read();
			var machine = RuntimeProfileStore.EnvironmentKey(engineDirectory, weights, projector, cpu, removable, model.ContextSize);
			var devices = settings.GpuMode == "cpu" ? [] : await HardwareProfile.DevicesAsync(engineDirectory, token).ConfigureAwait(false);
			static long MiB(string file) => (new FileInfo(file).Length + 1048575) / 1048576;
			long ram = HardwareProfile.GetAvailablePhysicalMemoryMiB();
			bool vulkan = HardwareProfile.HasVulkanBackend(engineDirectory);
			var plans = InferencePlanner.Candidates(devices, vulkan,
				cpu, settings.Threads, removable, ram, MiB(weights),
				vision ? MiB(projector) : 0, model.ContextSize, settings.GpuMode, machine, image, Profiles, DateTimeOffset.UtcNow, model.File);
			if (crashed is { Plan.UseGpu: true })
				plans.RemoveAll(next => InferencePlanner.SkipAfter(crashed, next, crash));
			string load = Guid.NewGuid().ToString("N")[..12];
			AppLog.Event("plan", new
			{
				load, model = InferenceTrace.Model(model.File), engine = "13045", weightsMib = MiB(weights),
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
				bool mount = image || vision && !plan.LazyMmproj;
				var pending = new EngineSession(candidate, mount) { LoadId = load };
				attempts++;
				long before = elapsed.ElapsedMilliseconds;
				try
				{
					await pending.StartAsync(engineDirectory, weights, model.File, projector, token).ConfigureAwait(false);
					token.ThrowIfCancellationRequested();
					session = pending;
					activePlan = plan;
					AppLog.Event("engine_ready", new { load, attempts, mount, plan = InferenceTrace.Plan(candidate),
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
					if (mount && !image && ex.Fault is EngineFault.Model or EngineFault.Memory or EngineFault.Unknown)
					{
						plans.Insert(0, candidate with { Plan = plan with { LazyMmproj = true } });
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
		try
		{
			await gate.WaitAsync(token).ConfigureAwait(false);
			entered = true;
			AnswerInstructions.Validate(question);
			bool image = !question.Image.IsEmpty;
			await emit(new(Stage: image && session?.Mounted != true ? "加载视觉模块" : "准备中")).ConfigureAwait(false);
			var engine = await EnsureReadyAsync(image, token).ConfigureAwait(false);
			readyMs = watch.ElapsedMilliseconds;
			for (int round = 0; ; round++)
			{
				bool streamed = false;
				bool retried = false;
				ValueTask Forward(AnswerChunk chunk)
				{
					streamed |= !string.IsNullOrEmpty(chunk.Delta);
					if (!string.IsNullOrWhiteSpace(chunk.Delta)) firstTextMs ??= watch.ElapsedMilliseconds;
					retried |= chunk.ReplaceText != null;
					return emit(chunk);
				}
				try
				{
					await AnswerOnceAsync(engine, question, Forward, token, round > 0).ConfigureAwait(false);
					outcome = "ok";
					return;
				}
				catch (Exception ex) when (!token.IsCancellationRequested &&
					ex is HttpRequestException or IOException or AnswerUnavailableException or System.Text.Json.JsonException)
				{
					if (!engine.Exited && engine.Fault == EngineFault.Unknown && ex is HttpRequestException or IOException)
						await Task.Delay(150, token).ConfigureAwait(false);
					if (!engine.Exited && engine.Fault == EngineFault.Unknown) throw;
					token.ThrowIfCancellationRequested();
					var failed = engine.Candidate;
					var reason = engine.Fault;
					StopServer();
					RememberFailure(failed, reason, image);
					// Don't overwrite a visible answer or multiply the normal content retry.
					if (round != 0 || streamed || retried || reason == EngineFault.Model) throw;
					await emit(new(Stage: "重新作答", ReferenceSource: "")).ConfigureAwait(false);
					recoveries++;
					engine = await EnsureReadyAsync(image, token, failed, reason).ConfigureAwait(false);
				}
			}
		}
		catch (OperationCanceledException) { outcome = "cancelled"; throw; }
		catch (Exception error) { AppLog.Failure("request_failed", error); throw; }
		finally
		{
			AppLog.Event("request_end", new { outcome, model = InferenceTrace.Model(model.File),
				image = !question.Image.IsEmpty, imageBytes = question.Image.Length, inputChars = question.Text?.Length,
				readyMs, firstTextMs, totalMs = watch.ElapsedMilliseconds, recoveries,
				load = entered ? session?.LoadId : null,
				plan = entered && session != null ? InferenceTrace.Plan(session.Candidate) : null });
			if (entered) gate.Release();
		}
	}

	private async Task AnswerOnceAsync(EngineSession engine, Question question,
		Func<AnswerChunk, ValueTask> emit, CancellationToken token, bool recovering)
	{
		var candidate = engine.Candidate;
		var plan = candidate.Plan;
		bool image = !question.Image.IsEmpty;
		int context = plan.EffectiveContextSize;
		var timer = Stopwatch.StartNew();
		string reference = "";
		if (retrievalEnabled && !image)
		{
			await emit(new(Stage: "检索资料")).ConfigureAwait(false);
			try
			{
				var found = FindReference(question.Text, context);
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
		string key = candidate.Stats(image);
		var history = Profiles.History(key, DateTimeOffset.UtcNow);
		int budget = AdaptivePolicy.Budget(plan, image, history);
		engine.BeginRequest();
		var sample = await LocalInference.RunAsync(engine.Client, engine.Address, model.File, context,
			question, reference, emit, token, budget).ConfigureAwait(false);
		token.ThrowIfCancellationRequested();
		sample.Retried |= recovering;
		var updated = AdaptivePolicy.Observe(history, sample, plan, image, DateTimeOffset.UtcNow);
		Profiles.RecordSuccess(key, updated, candidate.Risks(image));
		AppLog.Event("tuning", new
		{
			image, retrievalMs = retrieval, retrievalEnabled, referenceChars = reference.Length, sample.Retried,
			budget, nextBudget = updated.Budget, floor = plan.QualityFloor, updated.Trend, updated.ValidSamples,
			accepted = updated.ValidSamples > history.ValidSamples, previousTps = history.GenTps, emaTps = updated.GenTps,
			sampleReason = sample.Retried ? "retry" : sample.GeneratedTokens < 32 ? "short" :
				updated.ValidSamples == history.ValidSamples ? "invalid_rate" : "accepted",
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
