using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace OfflineAnswer;

internal enum EngineExitState { Confirmed, Pending, Unknown, TimedOut }

internal enum EngineLoadPhase { Spawning, VulkanInit, LoadingModel, OffloadingLayers, LoadingProjector, AllocatingKv, Listening }

internal sealed class EngineStartException(EngineFault fault, string message, int? exitCode = null) : AnswerUnavailableException(message)
{
	internal int? ExitCode { get; } = exitCode;
	internal EngineFault Fault { get; } = fault;
}

internal sealed class EngineBusyException(EngineExitState state, string message) : AnswerUnavailableException(message)
{
	internal EngineExitState State { get; } = state;
}

internal sealed class EngineExitHandle
{
	private readonly object sync = new();
	private readonly bool hasExitTask;
	private readonly bool hasProcessProbe;
	private SafeProcessHandle? processHandle;
	private EngineExitState state;
	private long confirmedTimestamp;

	internal Task ExitTask { get; }
	internal int? Pid { get; }
	internal long? StartTimeUtcTicks { get; }
	internal string? AdapterKey { get; }
	internal Func<bool?> ProbeAlive { get; }

	internal EngineExitState State { get { lock (sync) return state; } }
	internal long ConfirmedTimestamp { get { lock (sync) return confirmedTimestamp; } }

	private EngineExitHandle(
		EngineExitState initialState,
		Task exitTask,
		bool hasExitTask,
		bool hasProcessProbe,
		int? pid,
		long? startTimeUtcTicks,
		SafeProcessHandle? processHandle,
		string? adapterKey,
		long confirmedTimestamp,
		Func<bool?>? probeAlive)
	{
		state = initialState;
		ExitTask = exitTask;
		this.hasExitTask = hasExitTask;
		this.hasProcessProbe = hasProcessProbe;
		Pid = pid;
		StartTimeUtcTicks = startTimeUtcTicks;
		this.processHandle = processHandle;
		AdapterKey = adapterKey;
		this.confirmedTimestamp = confirmedTimestamp;
		ProbeAlive = probeAlive ?? DefaultProbeAlive;
	}

	internal static EngineExitHandle Confirmed(string? adapterKey = null, long? confirmedTicks = null) =>
		new(EngineExitState.Confirmed, Task.CompletedTask, hasExitTask: true, hasProcessProbe: false,
			null, null, null, adapterKey, confirmedTicks ?? Stopwatch.GetTimestamp(), static () => false);

	internal static EngineExitHandle Pending(
		Task exitTask,
		int? pid,
		long? startTimeUtcTicks,
		SafeProcessHandle? processHandle,
		string? adapterKey,
		Func<bool?>? probeAlive = null) =>
		new(EngineExitState.Pending, exitTask, hasExitTask: true,
			hasProcessProbe: probeAlive != null || pid.HasValue || processHandle != null,
			pid, startTimeUtcTicks, processHandle, adapterKey, 0, probeAlive);

	internal static EngineExitHandle FromExternalProcess(
		int pid,
		long startTimeUtcTicks,
		Func<bool?>? probeAlive = null)
	{
		var handle = new EngineExitHandle(
			EngineExitState.Pending,
			new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously).Task,
			hasExitTask: false,
			hasProcessProbe: true,
			pid,
			startTimeUtcTicks,
			null,
			null,
			0,
			probeAlive);
		bool? alive = handle.ProbeAlive();
		if (alive == false)
		{
			handle.MarkConfirmed();
			return handle;
		}
		handle.state = alive == true ? EngineExitState.Pending : EngineExitState.Unknown;
		return handle;
	}

	private void MarkConfirmed()
	{
		SafeProcessHandle? toDispose;
		lock (sync)
		{
			state = EngineExitState.Confirmed;
			if (confirmedTimestamp == 0) confirmedTimestamp = Stopwatch.GetTimestamp();
			toDispose = processHandle;
			processHandle = null;
		}
		toDispose?.Dispose();
	}

	private void SetState(EngineExitState next)
	{
		lock (sync)
		{
			if (state != EngineExitState.Confirmed) state = next;
		}
	}

	private bool? DefaultProbeAlive()
	{
		SafeProcessHandle? handle;
		lock (sync) handle = processHandle;
		if (handle is { IsInvalid: false, IsClosed: false })
		{
			try
			{
				uint wait = WaitForSingleObject(handle, 0);
				if (wait == 0) return false; // WAIT_OBJECT_0: signaled (exited)
				if (wait == 258) return true; // WAIT_TIMEOUT: still alive
				return null;
			}
			catch (ObjectDisposedException) { }
		}

		if (Pid is not int pid || StartTimeUtcTicks is not long expectedStart)
			return null;

		try
		{
			using var proc = Process.GetProcessById(pid);
			if (proc.HasExited) return false;
			long actualStart = proc.StartTime.ToUniversalTime().Ticks;
			// PID reused by a different process -> original engine has exited.
			if (Math.Abs(actualStart - expectedStart) > TimeSpan.FromSeconds(2).Ticks)
				return false;
			return true;
		}
		catch (ArgumentException)
		{
			// Process no longer exists.
			return false;
		}
		catch (InvalidOperationException)
		{
			return false;
		}
		catch (System.ComponentModel.Win32Exception)
		{
			// Access denied or protected process: cannot prove exit.
			return null;
		}
	}

	internal EngineExitState VerifyStatus()
	{
		if (State == EngineExitState.Confirmed) return EngineExitState.Confirmed;
		if (hasExitTask && ExitTask.IsCompletedSuccessfully)
		{
			if (!hasProcessProbe || ProbeAlive() == false)
			{
				MarkConfirmed();
				return EngineExitState.Confirmed;
			}
			SetState(EngineExitState.Unknown);
			return EngineExitState.Unknown;
		}
		if (hasExitTask && (ExitTask.IsFaulted || ExitTask.IsCanceled))
		{
			if (ProbeAlive() == false)
			{
				MarkConfirmed();
				return EngineExitState.Confirmed;
			}
			SetState(EngineExitState.Unknown);
			return EngineExitState.Unknown;
		}
		bool? alive = ProbeAlive();
		if (alive == false)
		{
			MarkConfirmed();
			return EngineExitState.Confirmed;
		}
		if (alive == null)
		{
			SetState(EngineExitState.Unknown);
			return EngineExitState.Unknown;
		}
		if (State == EngineExitState.Unknown)
			SetState(EngineExitState.Pending);
		return State;
	}

	internal async Task<EngineExitState> WaitAsync(TimeSpan timeout, CancellationToken token)
	{
		if (State == EngineExitState.Confirmed) return EngineExitState.Confirmed;

		// Re-probe first in case an external/previously timed-out process has since exited.
		var check = VerifyStatus();
		if (check == EngineExitState.Confirmed) return EngineExitState.Confirmed;

		if (hasExitTask && !ExitTask.IsCompleted)
		{
			try
			{
				await ExitTask.WaitAsync(timeout, token).ConfigureAwait(false);
				return VerifyStatus();
			}
			catch (TimeoutException)
			{
				bool? alive = ProbeAlive();
				if (alive == false)
				{
					MarkConfirmed();
					return EngineExitState.Confirmed;
				}
				SetState(alive == null ? EngineExitState.Unknown : EngineExitState.TimedOut);
				return State;
			}
			catch (OperationCanceledException) when (token.IsCancellationRequested)
			{
				throw;
			}
			catch (Exception)
			{
				// Never treat a faulted/canceled wait task as Confirmed unless the process itself is confirmed dead.
				return VerifyStatus();
			}
		}

		// External PID-only handle: never treat null (unknown liveness) as exited.
		if (!hasExitTask)
		{
			bool? alive = ProbeAlive();
			if (alive == false)
			{
				MarkConfirmed();
				return EngineExitState.Confirmed;
			}
			if (alive == null)
			{
				SetState(EngineExitState.Unknown);
				return EngineExitState.Unknown;
			}
			var sw = Stopwatch.StartNew();
			while (sw.Elapsed < timeout)
			{
				token.ThrowIfCancellationRequested();
				alive = ProbeAlive();
				if (alive == false)
				{
					MarkConfirmed();
					return EngineExitState.Confirmed;
				}
				if (alive == null)
				{
					SetState(EngineExitState.Unknown);
					return EngineExitState.Unknown;
				}
				await Task.Delay(100, token).ConfigureAwait(false);
			}
			alive = ProbeAlive();
			if (alive == false)
			{
				MarkConfirmed();
				return EngineExitState.Confirmed;
			}
			SetState(alive == null ? EngineExitState.Unknown : EngineExitState.TimedOut);
			return State;
		}

		return VerifyStatus();
	}

	[DllImport("kernel32.dll", SetLastError = true)]
	private static extern uint WaitForSingleObject(SafeProcessHandle handle, uint milliseconds);
}

// All local providers belonging to a controller share this gate, including
// replacements which can receive a request before their warmup has finished.
internal sealed class EngineSlot
{
	private readonly SemaphoreSlim gate = new(1, 1);
	private readonly object sync = new();
	private readonly Queue<EngineExitHandle> exits = new();
	private string? lastAdapterKey;
	private long lastExitConfirmedTicks;

	internal async Task EnterAsync(CancellationToken token)
	{
		await gate.WaitAsync(token).ConfigureAwait(false);
		try { await WaitForExitAsync(token).ConfigureAwait(false); }
		catch { gate.Release(); throw; }
	}

	internal void Track(Task exit)
	{
		if (exit.IsCompletedSuccessfully)
		{
			Track(EngineExitHandle.Confirmed());
			return;
		}
		Track(EngineExitHandle.Pending(exit, null, null, null, null));
	}

	internal void Track(EngineExitHandle handle)
	{
		lock (sync)
		{
			PruneConfirmed();
			if (handle.State != EngineExitState.Confirmed || exits.Count == 0) exits.Enqueue(handle);
			PruneConfirmed();
		}
	}

	private void PruneConfirmed()
	{
		while (exits.TryPeek(out var handle) && handle.VerifyStatus() == EngineExitState.Confirmed)
		{
			exits.Dequeue();
			if (handle.AdapterKey != null) lastAdapterKey = handle.AdapterKey;
			lastExitConfirmedTicks = handle.ConfirmedTimestamp != 0 ? handle.ConfirmedTimestamp : Stopwatch.GetTimestamp();
		}
	}

	internal void SeedExternalPending(int pid, long startTimeUtcTicks)
	{
		var handle = EngineExitHandle.FromExternalProcess(pid, startTimeUtcTicks);
		if (handle.State != EngineExitState.Confirmed)
			Track(handle);
	}

	internal (int? Pid, long? StartTimeUtcTicks, EngineExitState State) CurrentPendingProcess()
	{
		lock (sync)
		{
			PruneConfirmed();
			return exits.TryPeek(out var handle) ? (handle.Pid, handle.StartTimeUtcTicks, handle.State)
				: (null, null, EngineExitState.Confirmed);
		}
	}

	internal (string? AdapterKey, long ConfirmedTicks) LastConfirmedExit()
	{
		lock (sync) return (lastAdapterKey, lastExitConfirmedTicks);
	}

	internal async Task WaitForExitAsync(CancellationToken token) =>
		await WaitForExitAsync(TimeSpan.FromSeconds(10), token).ConfigureAwait(false);

	internal async Task WaitForExitAsync(TimeSpan timeout, CancellationToken token)
	{
		long begin = Stopwatch.GetTimestamp();
		while (true)
		{
			token.ThrowIfCancellationRequested();
			EngineExitHandle handle;
			lock (sync)
			{
				PruneConfirmed();
				if (exits.Count == 0) return;
				handle = exits.Peek();
			}
			var left = timeout - Stopwatch.GetElapsedTime(begin);
			var state = left <= TimeSpan.Zero ? EngineExitState.TimedOut :
				await handle.WaitAsync(left, token).ConfigureAwait(false);
			if (state == EngineExitState.Confirmed) continue;
			AppLog.Event("engine_exit_unconfirmed", new { state, pid = handle.Pid });
			throw new EngineBusyException(state, state == EngineExitState.TimedOut
				? "上一个推理引擎尚未完全退出，已阻止重叠启动。请稍后重试或重启程序。"
				: "无法确认上一个推理引擎是否已退出，已阻止重叠启动。请稍后重试或重启程序。");
		}
	}

	internal void Release() => gate.Release();
}

// One process, one token, one HTTP client. The caller only publishes this
// session after /health succeeds. Failed starts dispose their own job.
internal sealed class EngineSession(PlanCandidate candidate, bool mounted) : IDisposable
{
	private readonly Process server = new();
	private nint serverJob;
	private bool started;
	private int disposed;
	private int fault;
	private int offloaded = -1;
	private int totalLayers = -1;
	private int loadPhase;
	private long peakWorkingSetMib;
	private long ioReadMib;
	private int? processId;
	private long? processStartTicks;
	private SafeProcessHandle? exitProbeHandle;
	private volatile bool ready;
	internal int? OffloadedLayers => Volatile.Read(ref offloaded) is >= 0 and int n ? n : null;
	internal int? TotalLayers => Volatile.Read(ref totalLayers) is > 0 and int n ? n : null;
	internal EngineLoadPhase LastPhase => (EngineLoadPhase)Volatile.Read(ref loadPhase);
	private readonly CancellationTokenSource exit = new();
	internal CancellationToken ExitToken => exit.Token;

	// Warmup has no request scope. All candidates from one EnsureReadyAsync share its unique load ID.
	private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<string, RecoveryBudget> warmups = new();
	internal static RecoveryBudget LaunchBudget(string load) => RequestAccounting.Current?.Recovery ??
		warmups.GetValue(load, static _ => new(TimeProvider.System));
	private long sleepOffset;
	private int actualContext;
	internal Func<MemorySnapshot> ReadMemory { get; init; } = HardwareProfile.ReadMemory;
	internal LoadAdmission Admission { get; init; } = RuntimeGuard.Admission;
	internal int ActualContext => Volatile.Read(ref actualContext);
	private string? engineFile;
	private (long Size, long Write, long LibrarySize, long LibraryWrite) engineStamp;

	internal async Task<bool> WaitForIdleSlotAsync()
	{
		TimeSpan? Cpu()
		{
			try { server.Refresh(); return server.TotalProcessorTime; }
			catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { return null; }
		}
		var drain = new SlotDrain(TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(8));
		var result = await drain.WaitAsync(Client, Address, ExitToken, Cpu).ConfigureAwait(false);
		AppLog.Event("slot_observation", new { load = LoadId, state = result.State.ToString(),
			result.Reason, result.Probes, result.ElapsedMs });
		return result.State == SlotState.Idle && !Exited;
	}

	internal static async Task<bool> WaitForIdleSlotAsync(HttpClient client, Uri address, CancellationToken exited, TimeSpan limit)
		=> (await new SlotDrain(limit, limit).WaitAsync(client, address, exited, () => null).ConfigureAwait(false)).State == SlotState.Idle;

	internal PlanCandidate Candidate => candidate;
	internal required string LoadId { get; init; }
	internal int Attempt { get; init; } = 1;
	internal string StopReason { get; set; } = "dispose";
	internal int? ProcessId => processId;
	internal long? ProcessStartTicks => processStartTicks;
	internal bool Mounted => mounted;
	internal EngineExitHandle ExitHandle { get; private set; } = EngineExitHandle.Confirmed();
	internal Task ExitCompletion => ExitHandle.ExitTask;
	internal bool Exited => server.HasExited;
	internal EngineFault Fault => (EngineFault)Volatile.Read(ref fault);
	internal Uri Address { get; private set; } = null!;
	internal HttpClient Client { get; } = new(new HttpClientHandler
	{
		UseProxy = false, AllowAutoRedirect = false
	}) { Timeout = Timeout.InfiniteTimeSpan };

	internal async Task StartAsync(string engine, string modelPath, string alias, string projector, CancellationToken token, Action<int?, long?>? onSpawned = null)
	{
		var plan = candidate.Plan;
		token.ThrowIfCancellationRequested();
		var allowance = LaunchBudget(LoadId).ForLaunch(plan.UseGpu, Attempt);
		using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
		budget.CancelAfter(allowance);
		token = budget.Token;
		engineFile = Path.Combine(engine, "llama-server.exe");
		engineStamp = EngineProbe.Stamp(engineFile);
		sleepOffset = EngineProbe.SleepOffset();
		var help = await EngineProbe.ProbeAsync(engine, token).ConfigureAwait(false);
		if (candidate.Gpu != null && !EngineProbe.DeviceValid(candidate.Gpu, HardwareProfile.EnumerateAdapters()))
			throw new EngineStartException(EngineFault.Device, "显卡或驱动已变化，需要重新探测。");
		long size = (new FileInfo(modelPath).Length + 1048575) / 1048576;
		if (mounted) size += (new FileInfo(projector).Length + 1048575) / 1048576;
		long work = 320 + plan.EffectiveContextSize * (size > 2000 ? 72L : 48L) / 1024;
		long estimatedRam = plan.UseGpu && candidate.Gpu is { IsDiscrete: true } gpu
			? Math.Max(0, size - gpu.SafeVramMiB) : size;
		using var admission = Admission.Enter(candidate.Gpu?.PhysicalKey ?? "cpu",
			ReadMemory, work + estimatedRam, work + (plan.PreloadInMemory ? size : 0));
		int port;
		using (var listener = new TcpListener(IPAddress.Loopback, 0))
		{
			listener.Start();
			port = ((IPEndPoint)listener.LocalEndpoint).Port;
		}
		Address = new Uri($"http://127.0.0.1:{port}/");
		string key = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
		Client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);
		var info = HardwareProfile.EngineInfo(engine);
		static string Num(int value) => value.ToString(CultureInfo.InvariantCulture);
		string[] args =
		[
			"--model", modelPath, "--alias", alias, "--host", "127.0.0.1", "--port", Num(port), "--api-key", key,
			"--threads", Num(plan.DecodeThreads), "--threads-batch", Num(plan.BatchThreads),
			"--ctx-size", Num(plan.EffectiveContextSize), "--parallel", "1", "--no-webui", "--offline",
			"--reasoning-format", "deepseek", "--no-context-shift",
			"--reasoning-budget", Num(LocalInference.ReasoningLimit(plan.EffectiveContextSize))
		];
		var launch = args.Concat(plan.BuildExtraArgs(mounted, mounted)).ToList();
		if (mounted)
		{
			launch.Add("--mmproj");
			launch.Add(projector);
		}
		foreach (string item in EngineProbe.SupportedArgs(help, launch)) info.ArgumentList.Add(item);
		server.StartInfo = info;
		server.ErrorDataReceived += Inspect;
		server.OutputDataReceived += Inspect;
		token.ThrowIfCancellationRequested();
		server.EnableRaisingEvents = true;
		server.Exited += OnExit;
		try { started = server.Start(); }
		catch (System.ComponentModel.Win32Exception)
		{
			throw new EngineStartException(EngineFault.Incompatible, "无法启动本地模型进程。");
		}
		if (!started) throw new EngineStartException(EngineFault.Incompatible, "无法启动本地模型进程。");
		try
		{
			processId = server.Id;
			processStartTicks = server.StartTime.ToUniversalTime().Ticks;
			exitProbeHandle = OpenProcess(ProcessSynchronize | ProcessQueryLimitedInfo, false, server.Id);
			if (exitProbeHandle.IsInvalid) { exitProbeHandle.Dispose(); exitProbeHandle = null; }
		}
		catch (Exception) { }
		serverJob = AttachKillOnCloseJob(server);
		onSpawned?.Invoke(processId, processStartTicks);
		AppLog.DurableEvent("engine_spawned", new { load = LoadId, attempt = Attempt, mounted, hasJob = serverJob != 0, uptimeMs = Environment.TickCount64 });
		server.BeginErrorReadLine();
		server.BeginOutputReadLine();
		long lastBusy = Stopwatch.GetTimestamp();
		long lastCheck = lastBusy;
		long? healthySince = null;
		long lastRead = 0, lastResident = 0;
		TimeSpan lastCpu = TimeSpan.Zero;
		while (!server.HasExited)
		{
			token.ThrowIfCancellationRequested();
			// Keep slow readers on the same attempt while model I/O, paging or
			// compilation advances. A stalled GPU must leave time for CPU fallback.
			if (plan.UseGpu && Stopwatch.GetElapsedTime(lastCheck).TotalSeconds >= 5)
			{
				lastCheck = Stopwatch.GetTimestamp();
				try
				{
					server.Refresh();
					if (server.HasExited) break;
					long read = GetProcessIoCounters(server.Handle, out var io) ? (long)io.ReadTransferCount : 0;
					var cpu = server.TotalProcessorTime;
					long resident = server.WorkingSet64;
					UpdateProcessMetrics(resident, read);
					if (read - lastRead > 262144 || Math.Abs(resident - lastResident) > 1048576 ||
						cpu - lastCpu > TimeSpan.FromMilliseconds(250)) lastBusy = lastCheck;
					(lastRead, lastResident, lastCpu) = (read, resident, cpu);
					if (Stopwatch.GetElapsedTime(lastBusy).TotalSeconds >= 60)
						throw new EngineStartException(EngineFault.Timeout, "模型加载长时间没有进展。");
				}
				catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException) { }
			}
			try
			{
				using var probe = CancellationTokenSource.CreateLinkedTokenSource(token);
				probe.CancelAfter(TimeSpan.FromSeconds(2));
				using var response = await Client.GetAsync(new Uri(Address, "health"), probe.Token).ConfigureAwait(false);
				if (response.IsSuccessStatusCode && !server.HasExited)
				{
					int actual = Volatile.Read(ref actualContext);
					healthySince ??= Stopwatch.GetTimestamp();
					if (actual == 0 && Stopwatch.GetElapsedTime(healthySince.Value) < TimeSpan.FromSeconds(2))
					{
						await Task.Delay(50, token).ConfigureAwait(false);
						continue;
					}
					if (actual != plan.EffectiveContextSize)
						throw new EngineStartException(EngineFault.Incompatible, "引擎实际上下文与请求不一致，已停止加载。");
					ready = true;
					AdvancePhase(EngineLoadPhase.Listening);
					_ = ReadProcessMetrics();
					Volatile.Write(ref fault, 0);
					return;
				}
			}
			catch (HttpRequestException) { }
			catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
			await Task.Delay(220, token).ConfigureAwait(false);
		}
		await server.WaitForExitAsync(token).ConfigureAwait(false);
		throw new EngineStartException(Fault, $"模型引擎启动失败（退出代码 {server.ExitCode}，{Fault}）。", server.ExitCode);
	}

	private void OnExit(object? sender, EventArgs args)
	{
		try { exit.Cancel(); } catch (ObjectDisposedException) { }
	}

	internal static (int Offloaded, int Total)? ReadOffloadInfo(string line)
	{
		// Only a complete loader report is comparable. Ignore estimates and fit targets.
		int start = line.IndexOf("offloaded ", StringComparison.Ordinal);
		if (start < 0) return null;
		var value = line.AsSpan(start + 10);
		int slash = value.IndexOf('/');
		int end = value.IndexOf(" layers to GPU".AsSpan());
		return slash > 0 && end > slash && int.TryParse(value[..slash], out int count) &&
			int.TryParse(value[(slash + 1)..end], out int total) && total > 0 && count >= 0 && count <= total
			? (count, total) : null;
	}

	internal static int? ReadOffloadCount(string line) => ReadOffloadInfo(line)?.Offloaded;

	// Whitelist milestone detection only; never log raw stderr lines.
	internal static EngineLoadPhase? ReadLoadPhase(string line)
	{
		if (line.Contains("server is listening", StringComparison.OrdinalIgnoreCase) ||
			line.Contains("starting the main loop", StringComparison.OrdinalIgnoreCase))
			return EngineLoadPhase.Listening;
		if (line.Contains("kv_cache", StringComparison.OrdinalIgnoreCase) ||
			line.Contains("llama_kv", StringComparison.OrdinalIgnoreCase) ||
			line.Contains("slot ", StringComparison.OrdinalIgnoreCase))
			return EngineLoadPhase.AllocatingKv;
		if (line.Contains("mtmd", StringComparison.OrdinalIgnoreCase) ||
			line.Contains("clip_model_load", StringComparison.OrdinalIgnoreCase) ||
			line.Contains("mmproj", StringComparison.OrdinalIgnoreCase))
			return EngineLoadPhase.LoadingProjector;
		if (line.Contains("offloaded ", StringComparison.Ordinal))
			return EngineLoadPhase.OffloadingLayers;
		if (line.Contains("llama_model_load", StringComparison.OrdinalIgnoreCase) ||
			line.Contains("load_tensors", StringComparison.OrdinalIgnoreCase))
			return EngineLoadPhase.LoadingModel;
		if (line.Contains("ggml_vulkan", StringComparison.OrdinalIgnoreCase) ||
			line.Contains("vulkan", StringComparison.OrdinalIgnoreCase))
			return EngineLoadPhase.VulkanInit;
		return null;
	}

	private void AdvancePhase(EngineLoadPhase phase)
	{
		int next = (int)phase;
		while (true)
		{
			int current = Volatile.Read(ref loadPhase);
			if (next <= current) return;
			if (Interlocked.CompareExchange(ref loadPhase, next, current) == current) return;
		}
	}

	private void UpdateProcessMetrics(long workingSetBytes, long readBytes)
	{
		long wsMib = workingSetBytes / (1024L * 1024L);
		while (true)
		{
			long peak = Volatile.Read(ref peakWorkingSetMib);
			if (wsMib <= peak) break;
			if (Interlocked.CompareExchange(ref peakWorkingSetMib, wsMib, peak) == peak) break;
		}
		long rMib = readBytes / (1024L * 1024L);
		while (true)
		{
			long prev = Volatile.Read(ref ioReadMib);
			if (rMib <= prev) break;
			if (Interlocked.CompareExchange(ref ioReadMib, rMib, prev) == prev) break;
		}
	}

	internal (long? WorkingSetMib, long? PeakWorkingSetMib, long? IoReadMib) ReadProcessMetrics()
	{
		long? wsMib = null;
		if (started && Volatile.Read(ref disposed) == 0)
		{
			try
			{
				if (!server.HasExited)
				{
					server.Refresh();
					long ws = server.WorkingSet64;
					long read = GetProcessIoCounters(server.Handle, out var io) ? (long)io.ReadTransferCount : 0;
					UpdateProcessMetrics(ws, read);
					wsMib = ws / (1024L * 1024L);
				}
			}
			catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException) { }
		}
		long peak = Volatile.Read(ref peakWorkingSetMib);
		long ioRead = Volatile.Read(ref ioReadMib);
		return (wsMib, peak > 0 ? peak : null, ioRead > 0 ? ioRead : null);
	}

	private void Inspect(object sender, DataReceivedEventArgs line)
	{
		if (string.IsNullOrEmpty(line.Data)) return;
		if (!ready)
		{
			if (EngineProbe.ReadContext(line.Data) is int context)
				Volatile.Write(ref actualContext, context);
			if (ReadOffloadInfo(line.Data) is { } info)
			{
				Volatile.Write(ref offloaded, info.Offloaded);
				Volatile.Write(ref totalLayers, info.Total);
				AdvancePhase(EngineLoadPhase.OffloadingLayers);
			}
			else if (ReadLoadPhase(line.Data) is { } phase)
			{
				AdvancePhase(phase);
			}
		}
		// Keep only classified faults. Engine diagnostics may contain user input.
		var reason = InferencePlanner.Classify(line.Data);
		if (reason != EngineFault.Unknown) Interlocked.CompareExchange(ref fault, (int)reason, 0);
	}

	internal void BeginRequest()
	{
		bool woke = EngineProbe.Woke(sleepOffset, EngineProbe.SleepOffset());
		bool changed = engineFile != null && EngineProbe.Stamp(engineFile) != engineStamp;
		bool reset = candidate.Gpu != null && !EngineProbe.DeviceValid(candidate.Gpu, HardwareProfile.EnumerateAdapters());
		if (woke || changed || reset)
		{
			AppLog.Event("engine_invalidated", new { load = LoadId, woke, changed, reset });
			Volatile.Write(ref fault, (int)(reset ? EngineFault.Device : EngineFault.EnvironmentChanged));
			throw new IOException("运行环境已变化，需要重新加载本地引擎。");
		}
		Volatile.Write(ref fault, 0);
	}

	public void Dispose()
	{
		if (started) _ = ReadProcessMetrics();
		if (Interlocked.Exchange(ref disposed, 1) != 0) return;
		if (StopReason is "recovery" or "crashed" or "stall" or "slot_busy")
			RequestAccounting.Current?.Recovery.RequireRecovery();
		long begin = Stopwatch.GetTimestamp();
		Client.Dispose();
		bool confirmed = !started;
		int? exitCode = null;
		string? adapterKey = candidate.Gpu?.PhysicalKey;
		try
		{
			if (started)
			{
				bool killFailed = false;
				try
				{
					if (!server.HasExited) server.Kill(entireProcessTree: true);
				}
				catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
				{
					killFailed = true;
					AppLog.Failure("engine_stop_failed", ex);
				}

				try
				{
					confirmed = server.WaitForExit(3000) && server.HasExited;
				}
				catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
				{
					AppLog.Failure("engine_wait_failed", ex);
				}

				// Close the KillOnClose job handle after Kill/WaitForExit so the kernel
				// does not race with Kill() and trigger spurious Access Denied errors.
				if (serverJob != 0)
				{
					CloseHandle(serverJob);
					serverJob = 0;
				}

				if (!confirmed && killFailed)
				{
					try { confirmed = server.WaitForExit(500) && server.HasExited; }
					catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
				}

				if (confirmed)
				{
					try { exitCode = server.ExitCode; }
					catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
				}
			}
			else if (serverJob != 0)
			{
				CloseHandle(serverJob);
				serverJob = 0;
			}
		}
		finally
		{
			server.Exited -= OnExit;
			try { exit.Cancel(); } catch (ObjectDisposedException) { }
			if (confirmed)
			{
				exitProbeHandle?.Dispose();
				exitProbeHandle = null;
				server.Dispose();
				ExitHandle = EngineExitHandle.Confirmed(adapterKey, Stopwatch.GetTimestamp());
			}
			else
			{
				var waitTask = FinishExitAsync(begin);
				// Observe exceptions to prevent UnobservedTaskException while EngineExitHandle
				// still keeps the task faulted so EngineSlot verifies process liveness.
				_ = waitTask.ContinueWith(static t => { _ = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
				ExitHandle = EngineExitHandle.Pending(waitTask, processId, processStartTicks, exitProbeHandle, adapterKey);
				exitProbeHandle = null;
			}
			var metrics = ReadProcessMetrics();
			AppLog.DurableEvent("engine_stopped", new { load = LoadId, attempt = Attempt, reason = StopReason, confirmed, started, ready, exitCode,
				lastPhase = LastPhase, offloadedLayers = OffloadedLayers, totalLayers = TotalLayers,
				peakWorkingSetMib = metrics.PeakWorkingSetMib, ioReadMib = metrics.IoReadMib,
				elapsedMs = Stopwatch.GetElapsedTime(begin).TotalMilliseconds, uptimeMs = Environment.TickCount64 });
		}
	}

	private async Task FinishExitAsync(long stopBegin)
	{
		try
		{
			await server.WaitForExitAsync().ConfigureAwait(false);
			AppLog.Event("engine_exit_confirmed", new { load = LoadId, attempt = Attempt,
				elapsedMs = Stopwatch.GetElapsedTime(stopBegin).TotalMilliseconds, uptimeMs = Environment.TickCount64 });
		}
		catch (Exception ex)
		{
			AppLog.Failure("engine_exit_wait_failed", ex);
			throw;
		}
		finally { server.Dispose(); }
	}

	internal static nint AttachKillOnCloseJob(Process process)
	{
		nint job = 0;
		try
		{
			job = CreateJobObjectW(IntPtr.Zero, null);
			if (job == IntPtr.Zero) return 0;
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
				return 0;
			}
			return job;
		}
		catch (Exception)
		{
			if (job != 0) CloseHandle(job);
			return 0;
		}
	}

	private const int JobObjectExtendedLimitInfoClass = 9;
	private const uint JobObjectLimitKillOnJobClose = 0x00002000;
	private const uint ProcessSynchronize = 0x00100000;
	private const uint ProcessQueryLimitedInfo = 0x00001000;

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
	private static extern SafeProcessHandle OpenProcess(uint desiredAccess, bool inheritHandle, int processId);

	[DllImport("kernel32.dll")]
	private static extern bool GetProcessIoCounters(nint process, out IoCounters counters);

	[DllImport("kernel32.dll", SetLastError = true)]
	private static extern bool SetInformationJobObject(nint job, int infoClass, ref JobObjectExtendedLimitInformation info, uint infoLength);

	[DllImport("kernel32.dll", SetLastError = true)]
	private static extern bool AssignProcessToJobObject(nint job, nint process);

	[DllImport("kernel32.dll", SetLastError = true)]
	internal static extern bool CloseHandle(nint handle);
}
