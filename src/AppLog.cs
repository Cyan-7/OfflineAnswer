using System;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace OfflineAnswer;

internal static partial class AppLog
{
	private const long MaxLogBytes = 2 * 1024 * 1024;
	private const int MaxLineLength = 1000;
	private const int MaxArchives = 2;

	internal static readonly string LaunchDirectory = ResolveDirectory();
	internal static readonly string RuntimeDirectory = ResolveRuntimeDirectory();
	private static readonly string PathOnUsb = Path.Combine(LaunchDirectory, "OfflineAnswer.log");
	private static readonly object WriteLock = new();
	private static readonly string UserProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

	private static string ResolveDirectory()
	{
		string baseDir = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
		DirectoryInfo directoryInfo = new(baseDir);
		if (directoryInfo.Name.Equals(".offlineanswer", StringComparison.OrdinalIgnoreCase) && directoryInfo.Parent != null)
		{
			return directoryInfo.Parent.FullName;
		}
		DirectoryInfo? cursor = directoryInfo;
		for (int i = 0; i < 6 && cursor != null; i++)
		{
			if (File.Exists(Path.Combine(cursor.FullName, "config.json"))
				|| Directory.Exists(Path.Combine(cursor.FullName, ".offlineanswer")))
			{
				return cursor.FullName;
			}
			cursor = cursor.Parent;
		}
		return directoryInfo.FullName;
	}

	private static string ResolveRuntimeDirectory()
	{
		string baseDir = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
		if (Directory.Exists(Path.Combine(baseDir, "model"))
			|| Directory.Exists(Path.Combine(baseDir, "engine-13045")))
		{
			return baseDir;
		}

		string sibling = Path.Combine(LaunchDirectory, ".offlineanswer");
		if (Directory.Exists(sibling))
		{
			return sibling;
		}

		DirectoryInfo? cursor = new(baseDir);
		for (int i = 0; i < 6 && cursor != null; i++)
		{
			string candidate = Path.Combine(cursor.FullName, ".offlineanswer");
			if (Directory.Exists(candidate))
			{
				return candidate;
			}
			cursor = cursor.Parent;
		}
		return baseDir;
	}

	internal static string AssetPath(string fileName)
	{
		string local = Path.Combine(AppContext.BaseDirectory, fileName);
		if (File.Exists(local))
		{
			return local;
		}
		string runtime = Path.Combine(RuntimeDirectory, fileName);
		return File.Exists(runtime) ? runtime : local;
	}

	internal static string Sanitize(string message)
	{
		if (string.IsNullOrEmpty(message)) return "";
		string text = BearerRegex().Replace(message, "Bearer [REDACTED]");
		text = SkKeyRegex().Replace(text, "sk-[REDACTED]");
		if (!string.IsNullOrEmpty(UserProfile))
			text = text.Replace(UserProfile, "<USER>", StringComparison.OrdinalIgnoreCase);
		if (text.Length > MaxLineLength)
			text = text[..MaxLineLength] + "…";
		return text;
	}

	private static void RotateIfNeeded()
	{
		var info = new FileInfo(PathOnUsb);
		if (!info.Exists || info.Length < MaxLogBytes) return;

		for (int i = MaxArchives; i >= 1; i--)
		{
			string target = $"{PathOnUsb}.{i}";
			if (i == MaxArchives && File.Exists(target))
			{
				File.Delete(target);
				continue;
			}
			string src = i == 1 ? PathOnUsb : $"{PathOnUsb}.{i - 1}";
			if (File.Exists(src))
				File.Move(src, target, overwrite: true);
		}
	}

	internal static void Write(string message)
	{
		try
		{
			string clean = Sanitize(message);
			lock (WriteLock)
			{
				RotateIfNeeded();
				File.AppendAllText(PathOnUsb, $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz} {clean}{Environment.NewLine}", Encoding.UTF8);
			}
		}
		catch (IOException)
		{
		}
		catch (UnauthorizedAccessException)
		{
		}
	}

	[GeneratedRegex(@"Bearer\s+[A-Za-z0-9._\-]+", RegexOptions.IgnoreCase)]
	private static partial Regex BearerRegex();

	[GeneratedRegex(@"\bsk-[A-Za-z0-9_\-]{8,}")]
	private static partial Regex SkKeyRegex();
}
