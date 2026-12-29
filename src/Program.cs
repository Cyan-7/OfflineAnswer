using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;

namespace OfflineAnswer;

internal static class Program
{
	internal const string InstanceName = @"Local\OfflineAnswer-Primary-Instance";
	internal const string ActivateName = @"Local\OfflineAnswer-ShowTray";
	internal const string UpdatingName = @"Local\OfflineAnswer-Updating";

	private const string HanoiQuestion = """
		**题目：汉诺塔变体：三根柱子，圆盘编号 1~n，目标从 A 移动到 C，B 辅助，打印每一步，统计总移动次数**
		输入：n
		输出：每一行 `盘x : 源 -> 目标`，最后一行输出总次数
		样例 n=2 使用c语言完成代码编程
		""";

	[STAThread]
	private static int Main(string[] args)
	{
		NativeMethods.SetErrorMode(32771u);
		if (args.Length > 0 && args[0] == "--apply-update")
			return UpdateApplier.RunApplyCommand(args);

		bool disableAutoUpdate = args.Any(a => a.Equals("--no-update", StringComparison.OrdinalIgnoreCase));
		bool disableAutoModelDownload = args.Any(a => a.Equals("--no-model-download", StringComparison.OrdinalIgnoreCase));
		string baseDirectory = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
		string runtimeExecutable = Path.Combine(baseDirectory, "OfflineAnswer.exe");
		if (Path.GetFileName(baseDirectory).Equals(".offlineanswer", StringComparison.OrdinalIgnoreCase)
			&& Environment.ProcessPath is { } launcher
			&& Path.GetDirectoryName(launcher)?.Equals(AppLog.LaunchDirectory, StringComparison.OrdinalIgnoreCase) == true)
		{
			try
			{
				using Process process = StartInstance(runtimeExecutable, args);
				if (args.Length > 0)
				{
					process.WaitForExit();
					return process.ExitCode;
				}
				return 0;
			}
			catch (Exception error)
			{
				AppLog.Failure("portable_start_failed", error);
				return 1;
			}
		}
		if (args.Length == 1 && args[0] is "--self-test" or "--self-test-fast")
		{
			try
			{
				AppSettings testSettings = AppSettings.Load();
				TestHotkeys();
				if (AnswerPresentation.Create("**答案**\n* **结果**：- 5", "").Plain != "答案\n结果：- 5")
					throw new InvalidOperationException("答案排版自检失败。");
				TestExactCourseAnswers();
				TestKnowledgeRetrieval();
				TestNetworkRetrieval();
				if (args[0] == "--self-test")
				{
					using var model = new LocalModel(AppLog.RuntimeDirectory, testSettings);
					using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(20));
					TestAnsweringAsync(model, cts.Token).GetAwaiter().GetResult();
					AppLog.Event("self_test_passed");
				}
				else
				{
					AppLog.Event("fast_test_passed");
				}
				return 0;
			}
			catch (Exception ex)
			{
				AppLog.Failure("self_test_failed", ex);
				return 1;
			}
		}

		// Keep a click queued even while Avalonia is starting or the helper owns the handoff.
		using var activate = new EventWaitHandle(false, EventResetMode.AutoReset, ActivateName);
		if (args.Length == 0 && EventWaitHandle.TryOpenExisting(UpdatingName, out var updating))
		{
			updating.Dispose();
			activate.Set();
			return 0;
		}
		if (args is ["--update-start"]) args = [];
		using Mutex instanceMutex = new(false, InstanceName);
		bool ownsInstanceMutex;
		try
		{
			ownsInstanceMutex = instanceMutex.WaitOne(0);
		}
		catch (AbandonedMutexException)
		{
			ownsInstanceMutex = true;
		}
		if (!ownsInstanceMutex)
		{
			if (args.Length == 0) activate.Set();
			return args is ["--field-replay" or "--field-benchmark", ..] ? 4 : 0;
		}

		try
		{
			if (Path.GetFileName(baseDirectory).Equals(".offlineanswer", StringComparison.OrdinalIgnoreCase))
			{
				string fullName = Directory.CreateDirectory(Path.Combine(baseDirectory, "temp")).FullName;
				Environment.SetEnvironmentVariable("TEMP", fullName);
				Environment.SetEnvironmentVariable("TMP", fullName);
			}
			if (args is ["--field-replay" or "--field-benchmark", ..])
				return FieldReplay.RunAsync(args, AppLog.LaunchDirectory, AppLog.RuntimeDirectory).GetAwaiter().GetResult();
			AppLog.MigrateLogs(AppLog.LaunchDirectory);
			AppSettings settings = AppSettings.Load();
			var pendingProcess = ParsePendingProcess(args);
			var (restartRequested, restartPending) = RunTray(settings, disableAutoUpdate, disableAutoModelDownload, pendingProcess, activate);
			if (restartRequested)
			{
				string[] restartArgs = StripPendingProcessArgs(args);
				if (restartPending is { State: not EngineExitState.Confirmed } unconfirmed)
				{
					if (unconfirmed.Pid is int pid && unconfirmed.StartTicks is long startTicks)
					{
						AppLog.DurableEvent("restart_pending_engine_handoff", new { pid, state = unconfirmed.State });
						restartArgs = [.. restartArgs, "--wait-pid", pid.ToString(), "--wait-start", startTicks.ToString()];
					}
					else
					{
						AppLog.DurableEvent("restart_blocked_unconfirmed_exit", new { state = unconfirmed.State });
						return 1;
					}
				}
				instanceMutex.ReleaseMutex();
				ownsInstanceMutex = false;
				Restart(restartArgs);
			}
			return 0;
		}
		catch (Exception ex)
		{
			AppLog.Failure("startup_failed", ex);
			return 1;
		}
		finally
		{
			if (ownsInstanceMutex)
				instanceMutex.ReleaseMutex();
		}
	}

	internal static (int Pid, long StartTimeUtcTicks)? ParsePendingProcess(string[] args)
	{
		int? pid = null;
		long? startTicks = null;
		for (int i = 0; i + 1 < args.Length; i++)
		{
			if (args[i].Equals("--wait-pid", StringComparison.OrdinalIgnoreCase) && int.TryParse(args[i + 1], out int parsedPid) && parsedPid > 0)
				pid = parsedPid;
			else if (args[i].Equals("--wait-start", StringComparison.OrdinalIgnoreCase) && long.TryParse(args[i + 1], out long parsedStart) && parsedStart > 0)
				startTicks = parsedStart;
		}
		return pid.HasValue && startTicks.HasValue ? (pid.Value, startTicks.Value) : null;
	}

	private static string[] StripPendingProcessArgs(string[] args)
	{
		var cleaned = new List<string>(args.Length);
		for (int i = 0; i < args.Length; i++)
		{
			if ((args[i].Equals("--wait-pid", StringComparison.OrdinalIgnoreCase) || args[i].Equals("--wait-start", StringComparison.OrdinalIgnoreCase))
				&& i + 1 < args.Length)
			{
				i++;
				continue;
			}
			cleaned.Add(args[i]);
		}
		return cleaned.ToArray();
	}

	private static (bool RestartRequested, (int? Pid, long? StartTicks, EngineExitState State)? Pending) RunTray(
		AppSettings settings,
		bool disableAutoUpdate,
		bool disableAutoModelDownload,
		(int Pid, long StartTimeUtcTicks)? pendingProcess, EventWaitHandle activate)
	{
		var lifetime = new ClassicDesktopStyleApplicationLifetime
		{
			ShutdownMode = ShutdownMode.OnExplicitShutdown
		};
		AppController? controller = null;
		try
		{
			AppBuilder.Configure<App>()
				.UsePlatformDetect()
				.With(new Win32PlatformOptions
				{
					WinUICompositionBackdropCornerRadius = Win32Platform.BackdropRadiusPx,
					RenderingMode = [Win32RenderingMode.AngleEgl, Win32RenderingMode.Software],
					CompositionMode = [Win32CompositionMode.WinUIComposition, Win32CompositionMode.LowLatencyDxgiSwapChain, Win32CompositionMode.RedirectionSurface]
				})
				.SetupWithLifetime(lifetime);

			controller = new AppController(settings, lifetime, disableAutoUpdate, disableAutoModelDownload, pendingProcess);
			var activation = ThreadPool.RegisterWaitForSingleObject(activate,
				(_, _) => Avalonia.Threading.Dispatcher.UIThread.Post(controller.ActivateTray),
				null, Timeout.Infinite, executeOnlyOnce: false);
			try { lifetime.Start(Array.Empty<string>()); }
			finally { activation.Unregister(null); }
			bool restart = controller.RestartRequested;
			(int? Pid, long? StartTicks, EngineExitState State)? pending = null;
			if (restart)
			{
				try { controller.SharedEngineSlot.WaitForExitAsync(TimeSpan.FromSeconds(5), CancellationToken.None).GetAwaiter().GetResult(); }
				catch (EngineBusyException) { }
				pending = controller.SharedEngineSlot.CurrentPendingProcess();
			}
			return (restart, pending);
		}
		catch (Exception error)
		{
			AppLog.Failure("tray_failed", error);
			throw;
		}
		finally
		{
			controller?.Dispose();
			lifetime.Dispose();
		}
	}

	private static void Restart(string[] args)
	{
		string executable = Environment.ProcessPath
			?? throw new InvalidOperationException("无法找到当前程序的启动路径。");
		using Process process = StartInstance(executable, args);
	}

	private static Process StartInstance(string executable, string[] args)
	{
		var start = new ProcessStartInfo(executable)
		{
			WorkingDirectory = Path.GetDirectoryName(executable)!,
			UseShellExecute = false,
			CreateNoWindow = true
		};
		if (Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
			start.ArgumentList.Add(typeof(Program).Assembly.Location);
		foreach (string argument in args)
			start.ArgumentList.Add(argument);
		return Process.Start(start)
			?? throw new InvalidOperationException("无法启动新的程序实例。");
	}

	private static void TestHotkeys()
	{
		if (HotkeyBinding.Parse("Alt+Shift+F8") is not { Modifiers: 5, Key: 0x77 }
			|| HotkeyBinding.Parse("ctrl + Alt + b") is not { Modifiers: 3, Key: 'B' }
			|| HotkeyBinding.Parse("Ctrl + Alt + Shift + R") is not { Modifiers: 7, Key: 'R' }
			|| HotkeyBinding.Parse("Ctrl+Ctrl+B") is not null || HotkeyBinding.Parse("B") is not null)
			throw new InvalidOperationException("快捷键配置自检失败。");
	}

	private static void TestExactCourseAnswers()
	{
		var bank = new CourseAnswerBank(AppLog.RuntimeDirectory);
		var original = """
			单选题：分析下列顺序搜索算法在最坏情况下的时间复杂度。
			int seqSearch(int a[], int n, int k) {
			    for (int i = 0; i < n; i++)
			        if (a[i] == k) return i;
			    return -1;
			}
			A. O(1)
			B. O(log n)
			C. O(n)
			D. O(n²)
			""";
		if (bank.Find(original) != "C"
			|| bank.Find(original.Replace("i++", "i *= 2", StringComparison.Ordinal)) is not null
			|| bank.Find(original.Replace("A. O(1)", "A. O(n)", StringComparison.Ordinal)
				.Replace("C. O(n)", "C. O(1)", StringComparison.Ordinal)) is not null)
			throw new InvalidOperationException("课程题库原题和变形题匹配自检失败。");
	}

	private static void TestNetworkRetrieval()
	{
		NetworkTextbook networkTextbook = new NetworkTextbook(AppLog.RuntimeDirectory);
		(string, int, int)[] array = new(string, int, int)[5]
		{
			("TCP 确认号和字节序号有什么关系？", 232, 242),
			("子网掩码和 CIDR 前缀怎么确定网络地址？", 129, 151),
			("DNS 递归查询和迭代查询有什么区别？", 268, 275),
			("无线局域网有哪些隐藏站问题？", 411, 427),
			("ADSL 如何使用分离器和电话线？", 70, 75)
		};
		for (int i = 0; i < array.Length; i++)
		{
			var (text, first, last) = array[i];
			if (!NetworkTextbook.IsNetworkQuestion(text) || !networkTextbook.Find(text, 2).Any((NetworkTextbook.Entry entry) => entry.Page >= first && entry.Page <= last))
			{
				throw new InvalidOperationException("计算机网络教材检索自检失败。" + text);
			}
		}
		if (NetworkTextbook.IsNetworkQuestion("用动态规划解 0-1 背包，容量从大到小遍历。") || NetworkTextbook.IsNetworkQuestion("用分治求数组最大值。"))
		{
			throw new InvalidOperationException("学科路由误将算法题归入计算机网络。");
		}
	}

	private static void TestKnowledgeRetrieval()
	{
		AlgorithmKnowledge algorithmKnowledge = new AlgorithmKnowledge(AppLog.RuntimeDirectory);
		(string, string)[] array = new(string, string)[5]
		{
			("志愿者最多一人领一件装备，装备尺寸至少达到门槛，最多满足多少人？", "greedy-matching"),
			("在环形赛道上合并石子，每次选择相邻两堆，求合并得分。", "stone-merge"),
			("采用分支限界求最小成本时，比较下界与当前最优值。", "branch-bound"),
			("求 fib(n-1)+fib(n-2) 式朴素递归的时间紧界。", "fib-recursion"),
			("五个点独立均匀落在圆周上，能落入某个半圆的概率是多少？", "semicircle")
		};
		for (int i = 0; i < array.Length; i++)
		{
			(string, string) tuple = array[i];
			if (algorithmKnowledge.Find(tuple.Item1).FirstOrDefault()?.Id != tuple.Item2)
			{
				throw new InvalidOperationException("离线知识库检索自检失败。" + tuple.Item2);
			}
		}
		if (algorithmKnowledge.Find("1.c语言是汇编语言").Length != 0)
		{
			throw new InvalidOperationException("离线知识库误匹配无关题目。");
		}
	}

	private static async Task TestAnsweringAsync(LocalModel model, CancellationToken cancellation)
	{
		// Smoke tests exercise real inference. Keep exact formatting assertions in protocol tests.
		(string Name, string Input, Func<string, bool> Check)[] cases =
		[
			("隐含计算", "已知甲是乙的两倍，乙为 6，求甲。", a => a.Contains("12")),
			("负数", "只返回 2 减去 7 的结果。", a => a.Replace(" ", "").Contains("-5")),
			("条件不足", "print(int(input()) + 1) 的输出是多少？", a => a.Contains("输入") && a.Contains('1')),
			("多项任务", "将 45 转为二进制，再求其中 1 的个数。", a => a.Contains("101101") && (a.Contains('4') || a.Contains('四'))),
			("程序实现", HanoiQuestion, a => a.Contains("printf") && a.Contains("main"))
		];
		foreach (var test in cases)
		{
			string answer = await model.AnswerAsync(test.Input, cancellation).ConfigureAwait(false);
			if (!test.Check(answer)) throw new InvalidOperationException($"{test.Name}自检未通过，请检查模型输出。");
		}
	}
}
