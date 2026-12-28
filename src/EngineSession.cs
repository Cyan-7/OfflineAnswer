using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace OfflineAnswer;

internal sealed class EngineStartException(EngineFault fault, string message, int? exitCode = null) : Exception(message)
{
	internal int? ExitCode { get; } = exitCode;
	internal EngineFault Fault { get; } = fault;
}

// One process, one token, one HTTP client. The caller only publishes this
// session after /health succeeds. Failed starts dispose their own job.
internal sealed class EngineSession(PlanCandidate candidate, bool mounted) : IDisposable
{
	private readonly Process server = new();
	private nint serverJob;
	private bool started;
	private int fault;
	private int offloaded = -1;
	private volatile bool ready;
	internal int? OffloadedLayers => Volatile.Read(ref offloaded) is >= 0 and int n ? n : null;
	private readonly CancellationTokenSource exit = new();
	internal CancellationToken ExitToken => exit.Token;

	internal Task<bool> WaitForIdleSlotAsync() => WaitForIdleSlotAsync(Client, Address, ExitToken, TimeSpan.FromSeconds(3));

	internal static async Task<bool> WaitForIdleSlotAsync(HttpClient client, Uri address, CancellationToken exited, TimeSpan limit)
	{
		using var grace = CancellationTokenSource.CreateLinkedTokenSource(exited);
		grace.CancelAfter(limit);
		try
		{
			while (!grace.IsCancellationRequested)
			{
				using var response = await client.GetAsync(new Uri(address, "slots"), grace.Token).ConfigureAwait(false);
				if (response.IsSuccessStatusCode)
				{
					using var doc = System.Text.Json.JsonDocument.Parse(await response.Content.ReadAsStringAsync(grace.Token).ConfigureAwait(false));
					if (doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Array && doc.RootElement.GetArrayLength() == 1 &&
						doc.RootElement[0].ValueKind == System.Text.Json.JsonValueKind.Object &&
						doc.RootElement[0].TryGetProperty("is_processing", out var active) &&
						active.ValueKind == System.Text.Json.JsonValueKind.False) return true;
				}
				await Task.Delay(100, grace.Token).ConfigureAwait(false);
			}
		}
		catch (Exception ex) when (ex is OperationCanceledException or HttpRequestException or IOException or System.Text.Json.JsonException) { }
		return false;
	}
	internal PlanCandidate Candidate => candidate;
	internal required string LoadId { get; init; }
	internal bool Mounted => mounted;
	internal bool Exited => server.HasExited;
	internal EngineFault Fault => (EngineFault)Volatile.Read(ref fault);
	internal Uri Address { get; private set; } = null!;
	internal HttpClient Client { get; } = new(new HttpClientHandler
	{
		UseProxy = false, AllowAutoRedirect = false
	}) { Timeout = Timeout.InfiniteTimeSpan };

	internal async Task StartAsync(string engine, string modelPath, string alias, string projector, CancellationToken token)
	{
		var plan = candidate.Plan;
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
		foreach (string item in args.Concat(plan.BuildExtraArgs(mounted, mounted))) info.ArgumentList.Add(item);
		if (mounted)
		{
			info.ArgumentList.Add("--mmproj");
			info.ArgumentList.Add(projector);
		}
		server.StartInfo = info;
		server.ErrorDataReceived += Inspect;
		server.OutputDataReceived += Inspect;
		token.ThrowIfCancellationRequested();
		server.EnableRaisingEvents = true;
		server.Exited += OnExit;
		started = server.Start();
		if (!started) throw new InvalidOperationException("无法启动本地模型进程。");
		AttachKillOnCloseJob(server);
		server.BeginErrorReadLine();
		server.BeginOutputReadLine();
		long lastBusy = Stopwatch.GetTimestamp();
		long lastCheck = lastBusy;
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
					if (read - lastRead > 262144 || Math.Abs(resident - lastResident) > 1048576 ||
						cpu - lastCpu > TimeSpan.FromMilliseconds(250)) lastBusy = lastCheck;
					(lastRead, lastResident, lastCpu) = (read, resident, cpu);
					if (Stopwatch.GetElapsedTime(lastBusy).TotalSeconds >= 60)
						throw new EngineStartException(EngineFault.Timeout, "模型加载长时间没有进展。");
				}
				catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
			}
			try
			{
				using var probe = CancellationTokenSource.CreateLinkedTokenSource(token);
				probe.CancelAfter(TimeSpan.FromSeconds(2));
				using var response = await Client.GetAsync(new Uri(Address, "health"), probe.Token).ConfigureAwait(false);
				if (response.IsSuccessStatusCode && !server.HasExited)
				{
					ready = true;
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

	internal static int? ReadOffloadCount(string line)
	{
		// Only a complete loader report is comparable. Ignore estimates and fit targets.
		int start = line.IndexOf("offloaded ", StringComparison.Ordinal);
		if (start < 0) return null;
		var value = line.AsSpan(start + 10);
		int slash = value.IndexOf('/');
		int end = value.IndexOf(" layers to GPU".AsSpan());
		return slash > 0 && end > slash && int.TryParse(value[..slash], out int count) &&
			int.TryParse(value[(slash + 1)..end], out int total) && total > 0 && count >= 0 && count <= total ? count : null;
	}

	private void Inspect(object sender, DataReceivedEventArgs line)
	{
		if (string.IsNullOrEmpty(line.Data)) return;
		if (!ready && ReadOffloadCount(line.Data) is int layers) Volatile.Write(ref offloaded, layers);
		// Keep only classified faults. Engine diagnostics may contain user input.
		var reason = InferencePlanner.Classify(line.Data);
		if (reason != EngineFault.Unknown) Interlocked.CompareExchange(ref fault, (int)reason, 0);
	}

	internal void BeginRequest() => Volatile.Write(ref fault, 0);

	public void Dispose()
	{
		Client.Dispose();
		if (serverJob != 0) { CloseHandle(serverJob); serverJob = 0; }
		try
		{
			if (started && !server.HasExited)
			{
				server.Kill();
				server.WaitForExit(3000);
			}
		}
		catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
		finally { server.Exited -= OnExit; server.Dispose(); exit.Dispose(); }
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

	[DllImport("kernel32.dll")]
	private static extern bool GetProcessIoCounters(nint process, out IoCounters counters);

	[DllImport("kernel32.dll", SetLastError = true)]
	private static extern bool SetInformationJobObject(nint job, int infoClass, ref JobObjectExtendedLimitInformation info, uint infoLength);

	[DllImport("kernel32.dll", SetLastError = true)]
	private static extern bool AssignProcessToJobObject(nint job, nint process);

	[DllImport("kernel32.dll", SetLastError = true)]
	private static extern bool CloseHandle(nint handle);

}
