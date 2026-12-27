using System.Diagnostics;
using System.Text;

namespace OfflineAnswer;

internal sealed record StagedUpdate(UpdateManifest Manifest, string StageDirectory);

internal static class UpdateApplier
{
	private static readonly HashSet<string> AlwaysPreserved = new(StringComparer.OrdinalIgnoreCase)
	{
		"model",
		"library",
		"library-cache",
		"temp",
		UpdateStateStore.FileName,
		UpdateConfig.MirrorsCacheFileName
	};

	private static readonly HashSet<string> OptionalPreserved = new(StringComparer.OrdinalIgnoreCase)
	{
		"engine-13045",
		"knowledge",
		"licenses",
		"使用说明.md"
	};

	private static readonly UTF8Encoding Utf8NoBom = new(false);

	internal static void LaunchApplyHelper(StagedUpdate staged, string targetLaunchDir, string currentVersion)
	{
		string runtimeDir = Path.Combine(targetLaunchDir, ".offlineanswer");
		string helperExe = Path.Combine(staged.StageDirectory, ".offlineanswer", "OfflineAnswer.exe");
		if (!File.Exists(helperExe))
			throw new FileNotFoundException("暂存更新目录缺少 OfflineAnswer.exe。", helperExe);

		UpdateStateStore.MarkPhase(runtimeDir, "applying", staged.Manifest.VersionText, currentVersion);

		var start = new ProcessStartInfo(helperExe)
		{
			WorkingDirectory = Path.GetDirectoryName(helperExe)!,
			UseShellExecute = false,
			CreateNoWindow = true
		};
		start.ArgumentList.Add("--apply-update");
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
		string logPath = Path.Combine(resolvedTarget, "OfflineAnswer.log");

		WriteLog(logPath, $"开始应用更新：v{fromVersion} -> v{toVersion}");

		if (parentPid > 0)
			WaitForProcessExit(parentPid, TimeSpan.FromSeconds(15));

		string stagedEngine = Path.Combine(resolvedStage, ".offlineanswer", "engine-13045");
		if (Directory.Exists(stagedEngine))
			StopTargetEngineProcesses(Path.Combine(runtimeDir, "engine-13045"));

		if (!SwapFiles(resolvedTarget, resolvedStage, out string rollbackDir, out string? swapError))
		{
			WriteLog(logPath, $"更新文件替换失败：{swapError}");
			UpdateStateStore.RecordFailure(runtimeDir, toVersion, fromVersion);
			TryLaunchRuntime(runtimeDir, noUpdate: true);
			return 1;
		}

		UpdateStateStore.MarkPhase(runtimeDir, "verifying", toVersion, fromVersion);

		Process? launched = TryLaunchRuntime(runtimeDir, noUpdate: false);
		if (launched is null)
		{
			WriteLog(logPath, $"新版本 v{toVersion} 启动失败，正在回滚至 v{fromVersion}。");
			RestoreRollback(resolvedTarget, rollbackDir);
			UpdateStateStore.RecordFailure(runtimeDir, toVersion, fromVersion);
			TryLaunchRuntime(runtimeDir, noUpdate: true);
			return 1;
		}

		try
		{
			var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(12);
			while (DateTime.UtcNow < deadline)
			{
				UpdateState state = UpdateStateStore.Load(runtimeDir);
				if (string.Equals(state.Phase, "completed", StringComparison.OrdinalIgnoreCase)
					&& string.Equals(state.TargetVersion, toVersion, StringComparison.OrdinalIgnoreCase))
				{
					WriteLog(logPath, $"新版本 v{toVersion} 健康检查通过，更新完成。");
					DiscardRollback(resolvedTarget);
					return 0;
				}

				if (launched.HasExited)
				{
					WriteLog(logPath, $"新版本 v{toVersion} 启动后异常退出（退出码 {launched.ExitCode}），正在回滚至 v{fromVersion}。");
					RestoreRollback(resolvedTarget, rollbackDir);
					UpdateStateStore.RecordFailure(runtimeDir, toVersion, fromVersion);
					TryLaunchRuntime(runtimeDir, noUpdate: true);
					return 1;
				}

				Thread.Sleep(250);
			}

			WriteLog(logPath, $"新版本 v{toVersion} 尚未确认健康状态，暂时保留恢复文件。");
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
		out string? error)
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

				foreach (string entryPath in Directory.EnumerateFileSystemEntries(targetRuntime))
				{
					string name = Path.GetFileName(entryPath);
					if (!ShouldReplaceEntry(name, stageRuntime))
						continue;
					CopyEntry(entryPath, Path.Combine(rollbackRuntime, name));
				}

				// Perform swap inside rollback protection.
				try
				{
					foreach (string entryPath in Directory.EnumerateFileSystemEntries(targetRuntime).ToArray())
					{
						string name = Path.GetFileName(entryPath);
						if (!ShouldReplaceEntry(name, stageRuntime))
							continue;
						DeleteEntry(entryPath);
					}

					foreach (string stageEntry in Directory.EnumerateFileSystemEntries(stageRuntime))
					{
						string name = Path.GetFileName(stageEntry);
						if (AlwaysPreserved.Contains(name))
							continue;
						CopyEntry(stageEntry, Path.Combine(targetRuntime, name));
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
			AppLog.Write($"更新恢复失败，已保留备份：{error.Message}");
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
			AppLog.Write($"未能清理更新备份：{error.Message}");
		}
	}

	internal static void CleanupStaleTempDirs(string runtimeDir)
	{
		DateTime cutoffUtc = DateTime.UtcNow - TimeSpan.FromMinutes(2);

		try
		{
			string tempRoot = Path.Combine(runtimeDir, "temp");
			if (Directory.Exists(tempRoot))
			{
				foreach (string dir in Directory.EnumerateDirectories(tempRoot, "OfflineAnswer-Update-Stage-*"))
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

	private static void WaitForProcessExit(int pid, TimeSpan timeout)
	{
		try
		{
			using Process proc = Process.GetProcessById(pid);
			proc.WaitForExit((int)timeout.TotalMilliseconds);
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
			if (noUpdate)
				start.ArgumentList.Add("--no-update");
			return Process.Start(start);
		}
		catch
		{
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

	private static void WriteLog(string logPath, string message)
	{
		try
		{
			File.AppendAllText(logPath, $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz} {message}{Environment.NewLine}", Utf8NoBom);
		}
		catch { }
	}
}
