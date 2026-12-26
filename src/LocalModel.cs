using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace OfflineAnswer;

internal sealed class LocalModel(string root, AppSettings settings, LibraryIndexService? sharedIndex = null) : IDisposable
{
	private sealed class EngineExitedException : Exception
	{
		internal int ExitCode { get; }

		public EngineExitedException(int exitCode, string diagnostics)
			: base($"模型引擎启动失败（退出代码 {exitCode}）。{diagnostics}")
		{
			ExitCode = exitCode;
		}
	}

	private readonly ModelEntry model = settings.ActiveModelProfile;
	private readonly string projector = AppSettings.ProjectorPath(root, settings.ActiveModel);
	private readonly string engineDirectory = ResolveEngineDirectory(root);

	private readonly CancellationTokenSource lifetime = new CancellationTokenSource();

	private readonly HttpClient client = new HttpClient(new HttpClientHandler
	{
		UseProxy = false,
		AllowAutoRedirect = false
	})
	{
		Timeout = Timeout.InfiniteTimeSpan
	};

	private readonly object startupLock = new object();

	private readonly Lazy<AlgorithmKnowledge> knowledge = new Lazy<AlgorithmKnowledge>(() => new AlgorithmKnowledge(root));

	private readonly Lazy<NetworkTextbook> network = new Lazy<NetworkTextbook>(() => new NetworkTextbook(root));
	private readonly Lazy<CourseAnswerBank> courseAnswers = new(() => new CourseAnswerBank(root));
	private readonly LibraryIndexService indexService = sharedIndex ?? new LibraryIndexService(Path.Combine(AppLog.LaunchDirectory, "library"), root);
	private readonly bool ownsIndexService = sharedIndex is null;
	private bool retrievalEnabled = settings.RetrievalEnabled;

	private Process? server;
	private nint serverJob;
	private Task<Uri>? startup;
	private bool loadedWithMmproj;
	private bool forceCpuFallback;
	private InferencePlan? activePlan;

	internal string ActiveModelName => model.Name;
	internal InferencePlan CurrentPlan => activePlan ?? ResolvePlan(forceCpuFallback);
	internal DocumentLibrary Library => indexService.Library;

	private static string ResolveEngineDirectory(string root)
	{
		string primary = Path.Combine(root, "engine-13045");
		if (File.Exists(Path.Combine(primary, "llama-server.exe")))
			return primary;
		string fallback = Path.Combine(AppLog.RuntimeDirectory, "engine-13045");
		return File.Exists(Path.Combine(fallback, "llama-server.exe")) ? fallback : primary;
	}

	private InferencePlan ResolvePlan(bool forceCpu)
	{
		string modelPath = AppSettings.ModelPath(root, model.File);
		string mode = forceCpu ? "cpu" : settings.GpuMode;
		return HardwareProfile.Resolve(engineDirectory, modelPath, model.ContextSize, mode);
	}

	internal void StartLibraryIndex() => SetRetrievalEnabled(retrievalEnabled);

	internal void SetRetrievalEnabled(bool enabled)
	{
		retrievalEnabled = enabled;
		indexService.SetEnabled(enabled);
	}

	internal Task<Uri> WaitUntilReadyAsync(CancellationToken cancellation) =>
		EnsureReadyAsync(requireMmproj: false, cancellation);

	private Task<Uri> EnsureReadyAsync(bool requireMmproj, CancellationToken cancellation)
	{
		lock (startupLock)
		{
			bool alive = startup is not null
				&& !startup.IsFaulted
				&& !startup.IsCanceled
				&& (!startup.IsCompletedSuccessfully || server is { HasExited: false });
			bool visionSatisfied = !requireMmproj || loadedWithMmproj || !File.Exists(projector);

			if (!alive || !visionSatisfied)
			{
				StopServer();
				bool includeMmproj = requireMmproj || !ResolvePlan(forceCpuFallback).LazyMmproj;
				startup = StartWithRetryAsync(includeMmproj && File.Exists(projector), lifetime.Token);
			}
			return startup!.WaitAsync(cancellation);
		}
	}

	private async Task<Uri> StartWithRetryAsync(bool includeMmproj, CancellationToken cancellation)
	{
		InferencePlan plan = ResolvePlan(forceCpuFallback);
		try
		{
			return await StartServerAsync(plan, includeMmproj, cancellation).ConfigureAwait(false);
		}
		catch (EngineExitedException error) when (!cancellation.IsCancellationRequested)
		{
			if (plan.UseGpu && !forceCpuFallback)
			{
				forceCpuFallback = true;
				AppLog.Write($"GPU 启动失败（代码 {error.ExitCode}），自动回退纯 CPU 模式重试。");
			}
			else
			{
				AppLog.Write($"模型进程提前退出（代码 {error.ExitCode}），正在重新加载。");
			}
		}
		Task<Uri> task;
		lock (startupLock)
		{
			cancellation.ThrowIfCancellationRequested();
			StopServer();
			InferencePlan retryPlan = ResolvePlan(forceCpuFallback);
			task = StartServerAsync(retryPlan, includeMmproj, cancellation);
		}
		return await task.ConfigureAwait(false);
	}

	private async Task<Uri> StartServerAsync(InferencePlan plan, bool includeMmproj, CancellationToken cancellation)
	{
		string enginePath = Path.Combine(engineDirectory, "llama-server.exe");
		string modelPath = AppSettings.ModelPath(root, model.File);
		if (!File.Exists(enginePath))
			throw new FileNotFoundException("缺少推理引擎 engine-13045/llama-server.exe。请重新解压便携包。", enginePath);
		if (!File.Exists(modelPath))
			throw new FileNotFoundException($"缺少模型 {model.File}。请重新解压便携包或在 config.json 中切换模型。", modelPath);

		bool hasMmproj = File.Exists(projector);
		bool mountMmproj = hasMmproj && includeMmproj;
		activePlan = plan;
		loadedWithMmproj = mountMmproj;

		ConcurrentQueue<string> diagnostics;
		bool warmingUp;
		using (TcpListener listener = new TcpListener(IPAddress.Loopback, 0))
		{
			listener.Start();
			int port = ((IPEndPoint)listener.LocalEndpoint).Port;
			listener.Stop();
			Uri address = new Uri($"http://127.0.0.1:{port}/");
			string tokenValue = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
			client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", tokenValue);
			ProcessStartInfo startInfo = new ProcessStartInfo(enginePath)
			{
				WorkingDirectory = Path.GetDirectoryName(enginePath),
				UseShellExecute = false,
				CreateNoWindow = true,
				RedirectStandardOutput = true,
				RedirectStandardError = true
			};
			foreach (string key in startInfo.Environment.Keys.ToArray())
			{
				if (key.StartsWith("LLAMA_", StringComparison.OrdinalIgnoreCase) || key.StartsWith("GGML_", StringComparison.OrdinalIgnoreCase))
					startInfo.Environment.Remove(key);
			}
			string threadText = settings.ThreadCount.ToString(CultureInfo.InvariantCulture);
			string[] baseArgs =
			[
				"--model", modelPath,
				"--alias", model.File,
				"--host", "127.0.0.1",
				"--port", port.ToString(CultureInfo.InvariantCulture),
				"--api-key", tokenValue,
				"--threads", threadText,
				"--threads-batch", threadText,
				"--ctx-size", plan.EffectiveContextSize.ToString(CultureInfo.InvariantCulture),
				"--parallel", "1",
				"--no-webui",
				"--offline",
				"--reasoning-format", "deepseek",
				"--no-context-shift",
				"--reasoning-budget", LocalInference.ReasoningLimit(plan.EffectiveContextSize).ToString(CultureInfo.InvariantCulture)
			];
			foreach (string item in baseArgs)
				startInfo.ArgumentList.Add(item);
			foreach (string extra in plan.BuildExtraArgs(hasMmproj, mountMmproj))
				startInfo.ArgumentList.Add(extra);
			if (mountMmproj)
			{
				startInfo.ArgumentList.Add("--mmproj");
				startInfo.ArgumentList.Add(projector);
			}

			diagnostics = new ConcurrentQueue<string>();
			warmingUp = true;
			Process process = new Process { StartInfo = startInfo };
			process.ErrorDataReceived += CaptureStartupOutput;
			process.OutputDataReceived += CaptureStartupOutput;
			try
			{
				if (!process.Start())
					throw new InvalidOperationException("无法启动本地模型进程。");
			}
			catch
			{
				process.Dispose();
				throw;
			}
			server = process;
			AttachKillOnCloseJob(process);
			process.BeginErrorReadLine();
			process.BeginOutputReadLine();

			using CancellationTokenSource startupTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
			startupTimeout.CancelAfter(TimeSpan.FromMinutes(3.0));
			try
			{
				while (!process.HasExited)
				{
					try
					{
						using CancellationTokenSource probeTimeout = CancellationTokenSource.CreateLinkedTokenSource(startupTimeout.Token);
						probeTimeout.CancelAfter(TimeSpan.FromSeconds(2.0));
						using HttpResponseMessage response = await client.GetAsync(new Uri(address, "health"), probeTimeout.Token).ConfigureAwait(false);
						if (response.IsSuccessStatusCode && !process.HasExited)
						{
							AppLog.Write($"模型已就绪 {model.File}，{plan.Summary}，上下文 {plan.EffectiveContextSize}，线程 {threadText}，视觉 {(mountMmproj ? "已挂载" : "按需")}。");
							return address;
						}
					}
					catch (HttpRequestException) { }
					catch (OperationCanceledException) when (!startupTimeout.IsCancellationRequested) { }
					await Task.Delay(300, startupTimeout.Token).ConfigureAwait(false);
				}
				process.WaitForExit();
				throw new EngineExitedException(process.ExitCode, string.Join(" | ", diagnostics));
			}
			catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
			{
				throw new TimeoutException("模型加载超过 3 分钟。请检查 U 盘读取速度及可用内存。");
			}
			finally
			{
				Volatile.Write(ref warmingUp, false);
			}
		}

		void CaptureStartupOutput(object sender, DataReceivedEventArgs output)
		{
			if (Volatile.Read(in warmingUp) && !string.IsNullOrWhiteSpace(output.Data))
			{
				diagnostics.Enqueue(output.Data);
				if (diagnostics.Count > 12)
					diagnostics.TryDequeue(out _);
			}
		}
	}

	internal IAsyncEnumerable<AnswerChunk> StreamAsync(Question question, CancellationToken cancellation) =>
		AnswerStream.Run((emit, token) => GenerateAsync(question, emit, token), cancellation);

	internal Task<string> AnswerAsync(string question, CancellationToken cancellation) =>
		AnswerStream.CollectAsync(StreamAsync(new Question(question), cancellation), cancellation);

	private async Task GenerateAsync(Question question, Func<AnswerChunk, ValueTask> emit, CancellationToken token)
	{
		token.ThrowIfCancellationRequested();
		AnswerInstructions.Validate(question);
		bool image = !question.Image.IsEmpty;
		if (image && !File.Exists(projector))
			throw new AnswerUnavailableException("当前模型缺少视觉投影文件，无法识别截图。");
		await emit(new(Stage: image && !loadedWithMmproj ? "加载视觉模块" : "准备中")).ConfigureAwait(false);
		var address = await EnsureReadyAsync(image, token).ConfigureAwait(false);
		int context = activePlan?.EffectiveContextSize ?? model.ContextSize;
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
				AppLog.Write("可选资料检索失败，继续使用原题。");
			}
		}
		await emit(new(Stage: image ? "识图中" : "作答中")).ConfigureAwait(false);
		await LocalInference.RunAsync(client, address, model.File, context, question, reference, emit, token, AppLog.Write).ConfigureAwait(false);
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

	private void AttachKillOnCloseJob(Process process)
	{
		try
		{
			nint job = CreateJobObjectW(IntPtr.Zero, null);
			if (job == IntPtr.Zero) return;
			var info = new JobObjectExtendedLimitInformation
			{
				BasicLimitInformation = new JobObjectBasicLimitInformation
				{
					LimitFlags = JobObjectLimitKillOnJobClose
				}
			};
			int size = Marshal.SizeOf<JobObjectExtendedLimitInformation>();
			if (!SetInformationJobObject(job, JobObjectExtendedLimitInfoClass, ref info, (uint)size)
				|| !AssignProcessToJobObject(job, process.Handle))
			{
				CloseHandle(job);
				return;
			}
			serverJob = job;
		}
		catch (Exception) { }
	}

	private void StopServer()
	{
		if (serverJob != IntPtr.Zero)
		{
			CloseHandle(serverJob);
			serverJob = IntPtr.Zero;
		}
		if (server == null) return;
		try
		{
			if (!server.HasExited)
			{
				server.Kill();
				server.WaitForExit(3000);
			}
		}
		catch (InvalidOperationException) { }
		finally
		{
			server.Dispose();
			server = null;
			loadedWithMmproj = false;
		}
	}

	private const int JobObjectExtendedLimitInfoClass = 9;
	private const uint JobObjectLimitKillOnJobClose = 0x00002000;

	[StructLayout(LayoutKind.Sequential)]
	private struct JobObjectBasicLimitInformation
	{
		public long PerProcessUserTimeLimit;
		public long PerJobUserTimeLimit;
		public uint LimitFlags;
		public nuint MinimumWorkingSetSize;
		public nuint MaximumWorkingSetSize;
		public uint ActiveProcessLimit;
		public nuint Affinity;
		public uint PriorityClass;
		public uint SchedulingClass;
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct IoCounters
	{
		public ulong ReadOperationCount;
		public ulong WriteOperationCount;
		public ulong OtherOperationCount;
		public ulong ReadTransferCount;
		public ulong WriteTransferCount;
		public ulong OtherTransferCount;
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct JobObjectExtendedLimitInformation
	{
		public JobObjectBasicLimitInformation BasicLimitInformation;
		public IoCounters IoInfo;
		public nuint ProcessMemoryLimit;
		public nuint JobMemoryLimit;
		public nuint PeakProcessMemoryUsed;
		public nuint PeakJobMemoryUsed;
	}

	[DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
	private static extern nint CreateJobObjectW(nint jobAttributes, string? name);

	[DllImport("kernel32.dll", SetLastError = true)]
	private static extern bool SetInformationJobObject(nint job, int infoClass, ref JobObjectExtendedLimitInformation info, uint infoLength);

	[DllImport("kernel32.dll", SetLastError = true)]
	private static extern bool AssignProcessToJobObject(nint job, nint process);

	[DllImport("kernel32.dll", SetLastError = true)]
	private static extern bool CloseHandle(nint handle);

	public void Dispose()
	{
		lifetime.Cancel();
		if (ownsIndexService)
			indexService.Dispose();
		lock (startupLock)
		{
			StopServer();
		}
		client.Dispose();
		lifetime.Dispose();
	}
}
