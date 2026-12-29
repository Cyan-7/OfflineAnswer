using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace OfflineAnswer;

internal sealed record StagedUpdate(UpdateManifest Manifest, string StageDirectory, bool IsAppOnly = false);

internal static partial class UpdateApplier
{
	private const string TouchedEntriesFileName = "app-only-entries.json";

	[LibraryImport("kernel32.dll", EntryPoint = "CreateHardLinkW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
	[return: MarshalAs(UnmanagedType.Bool)]
	private static partial bool CreateHardLinkW(string lpFileName, string lpExistingFileName, nint lpSecurityAttributes);
	private static readonly HashSet<string> AlwaysPreserved = new(StringComparer.OrdinalIgnoreCase)
	{
		"model",
		"library",
		"library-cache",
		"logs",
		"temp",
		UpdateStateStore.FileName,
		RuntimeProfileStore.FileName,
		LogUploadConfig.ConfigFileName,
		LogUploadService.StateFileName,
		PendingGpuLoadStore.FileName,
		UpdateConfig.MirrorsCacheFileName
	};

	private static readonly HashSet<string> OptionalPreserved = new(StringComparer.OrdinalIgnoreCase)
	{
		"engine-13045",
		"knowledge",
		"licenses",
		"使用说明.md"
	};


	internal static void LaunchApplyHelper(StagedUpdate staged, string targetLaunchDir, string currentVersion)
	{
		string runtimeDir = Path.Combine(targetLaunchDir, ".offlineanswer");
		string helperDir;
		if (staged.IsAppOnly)
		{
			helperDir = PrepareAppOnlyHelperDir(runtimeDir, staged.StageDirectory, staged.Manifest.VersionText);
		}
		else
		{
			helperDir = Path.Combine(staged.StageDirectory, ".offlineanswer");
		}

		string helperExe = Path.Combine(helperDir, "OfflineAnswer.exe");
		if (!File.Exists(helperExe))
			throw new FileNotFoundException("暂存更新目录缺少 OfflineAnswer.exe。", helperExe);

		UpdateStateStore.MarkPhase(runtimeDir, "applying", staged.Manifest.VersionText, currentVersion);

		var start = new ProcessStartInfo(helperExe)
		{
			WorkingDirectory = helperDir,
			UseShellExecute = false,
			CreateNoWindow = true
		};
		start.ArgumentList.Add("--apply-update");
		start.ArgumentList.Add("--mode");
		start.ArgumentList.Add(staged.IsAppOnly ? "app-only" : "full");
		start.ArgumentList.Add("--pid");
		start.ArgumentList.Add(Environment.ProcessId.ToString());
		start.ArgumentList.Add("--target");
		start.ArgumentList.Add(targetLaunchDir);
		start.ArgumentList.Add("--stage");
		start.ArgumentList.Add(staged.StageDirectory);
		start.ArgumentList.Add("--from-version");
		start.ArgumentList.Add(currentVersion);
		start.ArgumentList.Add("--to-version");
		start.ArgumentList.Add(staged.Manifest.VersionText);

		if (Process.Start(start) is null)
			throw new InvalidOperationException("无法启动自动更新安装进程。");
	}

	private static string PrepareAppOnlyHelperDir(string runtimeDir, string stageDirectory, string versionText)
	{
		string helperDir = Path.Combine(runtimeDir, "temp", $"OfflineAnswer-Update-Helper-{versionText}-{Guid.NewGuid():N}");
		Directory.CreateDirectory(helperDir);

		foreach (string relPath in UpdatePackageVerifier.EnumerateRuntimeDepsFiles(runtimeDir))
		{
			string src = Path.Combine(runtimeDir, relPath);
			string dst = Path.Combine(helperDir, relPath);
			string? parent = Path.GetDirectoryName(dst);
			if (!string.IsNullOrEmpty(parent))
				Directory.CreateDirectory(parent);
			if (!CreateHardLinkW(dst, src, nint.Zero))
				File.Copy(src, dst, overwrite: true);
		}

		string stageRuntime = Path.Combine(stageDirectory, ".offlineanswer");
		foreach (string entryPath in Directory.EnumerateFileSystemEntries(stageRuntime))
		{
			string name = Path.GetFileName(entryPath);
			if (AlwaysPreserved.Contains(name))
				continue;
			CopyEntry(entryPath, Path.Combine(helperDir, name));
		}

		return helperDir;
	}

	internal static int RunApplyCommand(string[] args)
	{
		var options = ParseArgs(args);
		if (!options.TryGetValue("--target", out string? targetDir) || string.IsNullOrWhiteSpace(targetDir)
			|| !options.TryGetValue("--stage", out string? stageDir) || string.IsNullOrWhiteSpace(stageDir)
			|| !options.TryGetValue("--to-version", out string? toVersion) || string.IsNullOrWhiteSpace(toVersion))
		{
			return 1;
		}

		string fromVersion = options.TryGetValue("--from-version", out string? from) && !string.IsNullOrWhiteSpace(from)
			? from
			: "0.0.0";
		int parentPid = options.TryGetValue("--pid", out string? pidText) && int.TryParse(pidText, out int parsedPid)
			? parsedPid
			: -1;

		string resolvedTarget = Path.GetFullPath(targetDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
		string resolvedStage = Path.GetFullPath(stageDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
		string runtimeDir = Path.Combine(resolvedTarget, ".offlineanswer");
		string logPath = AppLog.DiagnosticPath(resolvedTarget);

		using var activate = new EventWaitHandle(false, EventResetMode.AutoReset, Program.ActivateName);
		using var updating = new EventWaitHandle(true, EventResetMode.ManualReset, Program.UpdatingName, out bool first);
		if (!first) return 1;
		var elapsed = Stopwatch.StartNew();
		AppLog.At(logPath, "update_apply");

		if (parentPid > 0)
			WaitForProcessExit(parentPid, logPath);

		// Older launchers do not know about the update gate. Reserve the existing
		// single-instance mutex as well while the runtime is being replaced.
		using var primary = new Mutex(false, Program.InstanceName);
		try
		{
			if (!primary.WaitOne(TimeSpan.FromSeconds(5)))
			{
				AppLog.At(logPath, "update_instance_busy");
				UpdateStateStore.MarkPhase(runtimeDir, "deferred", toVersion, fromVersion);
				return 1;
			}
		}
		catch (AbandonedMutexException) { }

		bool swapped;
		string rollbackDir;
		try
		{
			string stagedEngine = Path.Combine(resolvedStage, ".offlineanswer", "engine-13045");
			if (Directory.Exists(stagedEngine))
				StopTargetEngineProcesses(Path.Combine(runtimeDir, "engine-13045"));

			bool appOnly = options.TryGetValue("--mode", out string? mode)
				&& string.Equals(mode, "app-only", StringComparison.OrdinalIgnoreCase);
			AppLog.At(logPath, "update_swap_start", new { appOnly, elapsedMs = elapsed.ElapsedMilliseconds });
			swapped = SwapFiles(resolvedTarget, resolvedStage, out rollbackDir, out _, appOnly: appOnly);
		}
		finally { primary.ReleaseMutex(); }

		if (!swapped)
		{
			AppLog.At(logPath, "update_swap_failed");
			UpdateStateStore.RecordFailure(runtimeDir, toVersion, fromVersion);
			TryLaunchRuntime(runtimeDir, noUpdate: true);
			return 1;
		}

		UpdateStateStore.MarkPhase(runtimeDir, "verifying", toVersion, fromVersion);

		AppLog.At(logPath, "update_launch", new { elapsedMs = elapsed.ElapsedMilliseconds });
		Process? launched = TryLaunchRuntime(runtimeDir, noUpdate: false);
		if (launched is null)
		{
			AppLog.At(logPath, "update_launch_rollback");
			RestoreRollback(resolvedTarget, rollbackDir);
			UpdateStateStore.RecordFailure(runtimeDir, toVersion, fromVersion);
			TryLaunchRuntime(runtimeDir, noUpdate: true);
			return 1;
		}

		try
		{
			var startup = Stopwatch.StartNew();
			while (startup.Elapsed < TimeSpan.FromSeconds(90))
			{
				UpdateState state = UpdateStateStore.Load(runtimeDir);
				if (string.Equals(state.Phase, "completed", StringComparison.OrdinalIgnoreCase)
					&& string.Equals(state.TargetVersion, toVersion, StringComparison.OrdinalIgnoreCase))
				{
					AppLog.At(logPath, "update_healthy", new { elapsedMs = elapsed.ElapsedMilliseconds, startupMs = startup.ElapsedMilliseconds });
					DiscardRollback(resolvedTarget);
					return 0;
				}

				if (launched.HasExited)
				{
					AppLog.At(logPath, "update_exit_rollback", new { launched.ExitCode });
					RestoreRollback(resolvedTarget, rollbackDir);
					UpdateStateStore.RecordFailure(runtimeDir, toVersion, fromVersion);
					TryLaunchRuntime(runtimeDir, noUpdate: true);
					return 1;
				}

				Thread.Sleep(startup.ElapsedMilliseconds < 5000 ? 250 : 1000);
			}

			AppLog.At(logPath, "update_health_timeout");
			return 0;
		}
		finally
		{
			launched.Dispose();
		}
	}

	internal static bool SwapFiles(
		string targetLaunchDir,
		string stageDirectory,
		out string rollbackRoot,
		out string? error,
		bool appOnly = false)
	{
		error = null;
		string resolvedTarget = Path.GetFullPath(targetLaunchDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
		string resolvedStage = Path.GetFullPath(stageDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
		string targetRuntime = Path.Combine(resolvedTarget, ".offlineanswer");
		string stageRuntime = Path.Combine(resolvedStage, ".offlineanswer");
		string targetLauncher = Path.Combine(resolvedTarget, "OfflineAnswer.exe");
		string stageLauncher = Path.Combine(resolvedStage, "OfflineAnswer.exe");
		rollbackRoot = Path.Combine(resolvedTarget, ".offlineanswer.rollback");
		string rollbackRuntime = Path.Combine(rollbackRoot, ".offlineanswer");

		if (!File.Exists(stageLauncher) || !File.Exists(Path.Combine(stageRuntime, "OfflineAnswer.exe"))
			|| !File.Exists(Path.Combine(stageRuntime, "OfflineAnswer.dll")))
		{
			error = "暂存更新目录缺少必要文件。";
			return false;
		}

		for (int attempt = 1; attempt <= 5; attempt++)
		{
			try
			{
				Directory.CreateDirectory(resolvedTarget);
				Directory.CreateDirectory(targetRuntime);

				// Build a clean rollback snapshot of every entry that will be replaced or removed.
				if (Directory.Exists(rollbackRoot))
					Directory.Delete(rollbackRoot, recursive: true);
				Directory.CreateDirectory(rollbackRuntime);

				if (File.Exists(targetLauncher))
					File.Copy(targetLauncher, Path.Combine(rollbackRoot, "OfflineAnswer.exe"), overwrite: true);

				// Full packages can contain hundreds of unchanged runtime files. Keep those
				// in place and journal only touched entries, including obsolete dependencies.
				var names = Directory.EnumerateFileSystemEntries(stageRuntime)
					.Select(Path.GetFileName).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
				if (!appOnly)
				{
					foreach (string path in Directory.EnumerateFileSystemEntries(targetRuntime))
					{
						string name = Path.GetFileName(path);
						if (ShouldReplaceEntry(name, stageRuntime)) names.Add(name);
					}
				}
				string[] touched = names.Where(name => !AlwaysPreserved.Contains(name)
					&& !SameEntry(Path.Combine(targetRuntime, name), Path.Combine(stageRuntime, name))).ToArray();
				foreach (string name in touched)
					CopyEntry(Path.Combine(targetRuntime, name), Path.Combine(rollbackRuntime, name));
				File.WriteAllText(Path.Combine(rollbackRoot, TouchedEntriesFileName),
					JsonSerializer.Serialize(touched), new UTF8Encoding(false));

				try
				{
					foreach (string name in touched)
					{
						string existing = Path.Combine(targetRuntime, name);
						DeleteEntry(existing);
						CopyEntry(Path.Combine(stageRuntime, name), existing);
					}
					File.Copy(stageLauncher, targetLauncher, overwrite: true);
					return true;
				}
				catch (Exception swapEx)
				{
					error = swapEx.Message;
					if (!RestoreRollback(resolvedTarget, rollbackRoot))
						return false; // Retrying would overwrite the only intact snapshot.
					if (swapEx is IOException or UnauthorizedAccessException && attempt < 5)
					{
						Thread.Sleep(300);
						continue;
					}
					return false;
				}
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
			{
				error = ex.Message;
				if (attempt < 5)
				{
					Thread.Sleep(300);
					continue;
				}
				return false;
			}
			catch (Exception ex)
			{
				error = ex.Message;
				return false;
			}
		}

		return false;
	}

	internal static bool RestoreRollback(string targetLaunchDir, string rollbackRoot)
	{
		if (!Directory.Exists(rollbackRoot))
			return false;

		string resolvedTarget = Path.GetFullPath(targetLaunchDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
		string targetRuntime = Path.Combine(resolvedTarget, ".offlineanswer");
		string targetLauncher = Path.Combine(resolvedTarget, "OfflineAnswer.exe");
		string rollbackRuntime = Path.Combine(rollbackRoot, ".offlineanswer");
		string rollbackLauncher = Path.Combine(rollbackRoot, "OfflineAnswer.exe");

		try
		{
			Directory.CreateDirectory(targetRuntime);

			string touchedMarker = Path.Combine(rollbackRoot, TouchedEntriesFileName);
			if (File.Exists(touchedMarker))
			{
				string[] touchedNames = JsonSerializer.Deserialize<string[]>(File.ReadAllText(touchedMarker, Encoding.UTF8)) ?? [];
				foreach (string name in touchedNames)
				{
					if (string.IsNullOrEmpty(name) || AlwaysPreserved.Contains(name))
						continue;
					string targetPath = Path.Combine(targetRuntime, name);
					if (File.Exists(targetPath) || Directory.Exists(targetPath))
						DeleteEntry(targetPath);
				}

				if (Directory.Exists(rollbackRuntime))
				{
					foreach (string entryPath in Directory.EnumerateFileSystemEntries(rollbackRuntime))
					{
						string name = Path.GetFileName(entryPath);
						if (AlwaysPreserved.Contains(name))
							continue;
						CopyEntry(entryPath, Path.Combine(targetRuntime, name));
					}
				}

				if (File.Exists(rollbackLauncher))
					File.Copy(rollbackLauncher, targetLauncher, overwrite: true);
				DiscardRollback(resolvedTarget);
				return true;
			}

			if (Directory.Exists(rollbackRuntime))
			{
				var rollbackNames = Directory.EnumerateFileSystemEntries(rollbackRuntime)
					.Select(Path.GetFileName)
					.Where(n => !string.IsNullOrEmpty(n))
					.ToHashSet(StringComparer.OrdinalIgnoreCase);

				// Remove newly introduced non-preserved entries that did not exist in the rollback snapshot.
				foreach (string entryPath in Directory.EnumerateFileSystemEntries(targetRuntime).ToArray())
				{
					string name = Path.GetFileName(entryPath);
					if (AlwaysPreserved.Contains(name))
						continue;
					if (OptionalPreserved.Contains(name) && !rollbackNames.Contains(name))
						continue;
					DeleteEntry(entryPath);
				}

				foreach (string entryPath in Directory.EnumerateFileSystemEntries(rollbackRuntime))
				{
					string name = Path.GetFileName(entryPath);
					if (AlwaysPreserved.Contains(name))
						continue;
					CopyEntry(entryPath, Path.Combine(targetRuntime, name));
				}
			}

			if (File.Exists(rollbackLauncher))
				File.Copy(rollbackLauncher, targetLauncher, overwrite: true);
			DiscardRollback(resolvedTarget);
			return true;
		}
		catch (Exception error)
		{
			AppLog.Failure("update_recovery_failed", error);
			return false;
		}
	}

	internal static void DiscardRollback(string targetLaunchDir)
	{
		string snapshot = Path.Combine(targetLaunchDir, ".offlineanswer.rollback");
		try
		{
			if (Directory.Exists(snapshot))
				Directory.Delete(snapshot, recursive: true);
		}
		catch (Exception error) when (error is IOException or UnauthorizedAccessException)
		{
			AppLog.Failure("update_cleanup_failed", error);
		}
	}

	internal static void CleanupStaleTempDirs(string runtimeDir)
	{
		// A slow USB update can outlive the age threshold. Do not delete its running helper.
		if (EventWaitHandle.TryOpenExisting(Program.UpdatingName, out var updating))
		{
			updating.Dispose();
			return;
		}
		DateTime cutoffUtc = DateTime.UtcNow - TimeSpan.FromMinutes(2);

		try
		{
			string tempRoot = Path.Combine(runtimeDir, "temp");
			if (Directory.Exists(tempRoot))
			{
				foreach (string pattern in new[] { "OfflineAnswer-Update-Stage-*", "OfflineAnswer-Update-Helper-*" })
				{
					foreach (string dir in Directory.EnumerateDirectories(tempRoot, pattern))
					{
						try
						{
							if (Directory.GetLastWriteTimeUtc(dir) < cutoffUtc)
								Directory.Delete(dir, recursive: true);
						}
						catch { }
					}
				}
			}
		}
		catch { }

		try
		{
			string runtimeTemp = Path.Combine(runtimeDir, "temp");
			if (Directory.Exists(runtimeTemp))
			{
				foreach (string file in Directory.EnumerateFiles(runtimeTemp, "update-*.zip*"))
				{
					try
					{
						if (File.GetLastWriteTimeUtc(file) < cutoffUtc)
							File.Delete(file);
					}
					catch { }
				}
			}
		}
		catch { }
	}

	private static bool ShouldReplaceEntry(string name, string stageRuntime)
	{
		if (AlwaysPreserved.Contains(name))
			return false;

		if (!OptionalPreserved.Contains(name))
			return true;

		string stagedPath = Path.Combine(stageRuntime, name);
		return File.Exists(stagedPath) || Directory.Exists(stagedPath);
	}

	private static bool SameEntry(string current, string staged)
	{
		if (!Path.Exists(current) || !Path.Exists(staged)) return false;
		if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) return false;
		if (Directory.Exists(staged))
		{
			if (!Directory.Exists(current)) return false;
			string[] children = Directory.GetFileSystemEntries(staged);
			return children.Length == Directory.GetFileSystemEntries(current).Length
				&& children.All(child => SameEntry(Path.Combine(current, Path.GetFileName(child)), child));
		}
		if (!File.Exists(current)) return false;
		return SameFile(current, staged);
	}

	private static bool SameFile(string current, string staged)
	{
		using var left = File.OpenRead(current);
		using var right = File.OpenRead(staged);
		if (left.Length != right.Length) return false;
		Span<byte> a = stackalloc byte[16384];
		Span<byte> b = stackalloc byte[16384];
		while (true)
		{
			int count = left.Read(a);
			if (count == 0) return true;
			right.ReadExactly(b[..count]);
			if (!a[..count].SequenceEqual(b[..count])) return false;
		}
	}

	private static void CopyEntry(string sourcePath, string destPath)
	{
		if (Directory.Exists(sourcePath))
		{
			CopyDirectory(sourcePath, destPath);
		}
		else if (File.Exists(sourcePath))
		{
			string? parent = Path.GetDirectoryName(destPath);
			if (!string.IsNullOrEmpty(parent))
				Directory.CreateDirectory(parent);
			File.Copy(sourcePath, destPath, overwrite: true);
		}
	}

	private static void CopyDirectory(string sourceDir, string destDir)
	{
		Directory.CreateDirectory(destDir);
		foreach (string file in Directory.EnumerateFiles(sourceDir))
		{
			string target = Path.Combine(destDir, Path.GetFileName(file));
			File.Copy(file, target, overwrite: true);
		}
		foreach (string subDir in Directory.EnumerateDirectories(sourceDir))
		{
			string target = Path.Combine(destDir, Path.GetFileName(subDir));
			CopyDirectory(subDir, target);
		}
	}

	private static void DeleteEntry(string path)
	{
		if (Directory.Exists(path))
			Directory.Delete(path, recursive: true);
		else if (File.Exists(path))
			File.Delete(path);
	}

	private static void WaitForProcessExit(int pid, string logPath)
	{
		try
		{
			using Process proc = Process.GetProcessById(pid);
			if (!proc.WaitForExit(15000))
			{
				AppLog.At(logPath, "update_waiting_for_exit");
				proc.WaitForExit();
			}
		}
		catch (ArgumentException)
		{
			// Already exited.
		}
		catch (InvalidOperationException)
		{
			// Already exited.
		}
	}

	private static void StopTargetEngineProcesses(string engineDir)
	{
		try
		{
			string prefix = Path.GetFullPath(engineDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
			foreach (Process proc in Process.GetProcessesByName("llama-server"))
			{
				using (proc)
				{
					try
					{
						string? exe = proc.MainModule?.FileName;
						if (exe is not null && exe.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
						{
							proc.Kill(entireProcessTree: true);
							proc.WaitForExit(3000);
						}
					}
					catch { }
				}
			}
		}
		catch { }
	}

	private static Process? TryLaunchRuntime(string runtimeDir, bool noUpdate)
	{
		try
		{
			string exe = Path.Combine(runtimeDir, "OfflineAnswer.exe");
			if (!File.Exists(exe))
				return null;

			var start = new ProcessStartInfo(exe)
			{
				WorkingDirectory = runtimeDir,
				UseShellExecute = false,
				CreateNoWindow = true
			};
			start.ArgumentList.Add(noUpdate ? "--no-update" : "--update-start");
			for (int attempt = 1; ; attempt++)
			{
				try { return Process.Start(start); }
				catch (System.ComponentModel.Win32Exception e) when (attempt < 5 && e.NativeErrorCode is 5 or 32 or 33)
				{
					// A freshly written executable can briefly be locked by a scanner.
					Thread.Sleep(250 * attempt);
				}
			}
		}
		catch (Exception error)
		{
			AppLog.At(AppLog.DiagnosticPath(Path.GetDirectoryName(runtimeDir)!), "update_start_failed",
				new { noUpdate, error.HResult, win32 = (error as System.ComponentModel.Win32Exception)?.NativeErrorCode });
			return null;
		}
	}

	private static Dictionary<string, string> ParseArgs(string[] args)
	{
		var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
		for (int i = 0; i < args.Length - 1; i++)
		{
			if (args[i].StartsWith("--", StringComparison.Ordinal))
				dict[args[i]] = args[i + 1];
		}
		return dict;
	}

}
