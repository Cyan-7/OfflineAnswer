using System.Text.Json;
using System.Text.Json.Serialization;
using System;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace OfflineAnswer;

internal static partial class AppLog
{
	private const long MaxLogBytes = 4 * 1024 * 1024;
	private const int MaxLineLength = 1000;
	private const int MaxArchives = 3;

	internal static readonly string LaunchDirectory = ResolveDirectory();
	internal static readonly string RuntimeDirectory = ResolveRuntimeDirectory();
	internal static string LogRoot(string launch) => Path.Combine(launch, ".offlineanswer", "logs");
	internal static string DiagnosticPath(string launch) => Path.Combine(LogRoot(launch), "diagnostics", "OfflineAnswer.log");
	private static readonly string PathOnUsb = DiagnosticPath(LaunchDirectory);

	internal static void MigrateLogs(string launch)
	{
		try
		{
			string diagnostics = Path.GetDirectoryName(DiagnosticPath(launch))!;
			Directory.CreateDirectory(diagnostics);
			foreach (string source in Directory.EnumerateFiles(launch, "OfflineAnswer.log*"))
			{
				string name = Path.GetFileName(source);
				if (!Regex.IsMatch(name, @"^OfflineAnswer\.log(?:\.[1-3]|\.legacy-[a-f0-9]+)?$", RegexOptions.IgnoreCase))
					continue;
				string target = Path.Combine(diagnostics, name);
				if (File.Exists(target)) target += ".previous-" + Guid.NewGuid().ToString("N");
				File.Move(source, target);
			}

			// Keep test tooling and strategy files in place. Move each recording as a unit with its PNGs.
			string old = Path.Combine(launch, FieldTestLog.Folder);
			if (!Directory.Exists(old)) return;
			foreach (string source in Directory.EnumerateDirectories(old))
			{
				string name = Path.GetFileName(source);
				if (name != "results" && !(Regex.IsMatch(name, @"^\d{4}-\d{2}-\d{2}$") &&
					File.Exists(Path.Combine(source, "answers.jsonl")))) continue;
				string root = FieldTestLog.PrivateDirectory(launch);
				Directory.CreateDirectory(root);
				string target = Path.Combine(root, name);
				if (Directory.Exists(target)) target += "-previous-" + Guid.NewGuid().ToString("N");
				Directory.Move(source, target);
			}
		}
		catch (Exception error) when (error is IOException or UnauthorizedAccessException)
		{
			Failure("log_migration_failed", error);
		}
	}
	private static readonly object WriteLock = new();
	private static string? checkedPath;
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

	internal static readonly string Session = Guid.NewGuid().ToString("N")[..12];
	private static long sequence;
	internal static readonly AsyncLocal<string?> Request = new();
	// Headless local comparisons must not mix benchmark traffic into user telemetry.
	internal static bool OfflineEvaluation { get; set; }
	internal static readonly AsyncLocal<Action<string, object?>?> EvaluationSink = new();
	private static long lostEvents;
	internal static long LostEvents => Interlocked.Read(ref lostEvents);
	internal static readonly JsonSerializerOptions Json = new()
	{
		PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
		DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
		Converters = { new JsonStringEnumConverter() }
	};

	internal static void Failure(string name, Exception error) =>
		Event(name, new { error = error.GetType().Name, error.HResult,
			http = (int?)(error as HttpRequestException)?.StatusCode,
			engineFault = (error as EngineStartException)?.Fault,
			engineBusyState = (error as EngineBusyException)?.State });

	// Only pass explicitly selected diagnostic fields. Never serialize exception
	// messages, user content, settings, engine output or complete request objects.
	internal static void Event(string name, object? data = null)
	{
		if (EvaluationSink.Value is { } capture) { capture(name, data); return; }
		At(PathOnUsb, name, data, durable: false);
		// One-way copy of measurements into the local test record. No content flows back.
		if (name is "generation" or "image_ocr" or "request_end" or "tuning")
			FieldTestLog.Current?.Add(name, data);
	}

	internal static void DurableEvent(string name, object? data = null) => At(PathOnUsb, name, data, durable: true);

	internal static void At(string path, string name, object? data = null, bool durable = false)
	{
		if (OfflineEvaluation || EvaluationSink.Value != null) return;
		try
		{
			string? requestId = Request.Value;
			lock (WriteLock)
			{
				long seq = ++sequence;
				string line = JsonSerializer.Serialize(new
				{
					schema = 1, utc = DateTimeOffset.UtcNow, app = AppVersion.CurrentText,
					build = typeof(AppLog).Assembly.ManifestModule.ModuleVersionId.ToString("N")[..12],
					session = Session, seq, request = requestId, kind = name, data, lostEvents = LostEvents == 0 ? (long?)null : LostEvents
				}, Json);
				if (checkedPath != path)
				{
					Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
					// Legacy free-form logs can contain filenames and paths. Keep
					// them locally but never mix them into a new shareable file.
					if (File.Exists(path))
					{
						int first;
						using (var input = new StreamReader(path, Encoding.UTF8)) first = input.Peek();
						if (first >= 0 && first != '{')
							File.Move(path, path + ".legacy-" + Guid.NewGuid().ToString("N")[..12]);
					}
					checkedPath = path;
				}
				if (new FileInfo(path) is { Exists: true, Length: >= MaxLogBytes })
				{
					for (int i = MaxArchives; i >= 1; i--)
					{
						string src = i == 1 ? path : $"{path}.{i - 1}";
						if (File.Exists(src)) File.Move(src, $"{path}.{i}", overwrite: true);
					}
				}
				byte[] bytes = new UTF8Encoding(false).GetBytes(line + Environment.NewLine);
				if (durable)
				{
					using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read, 4096, FileOptions.WriteThrough);
					stream.Write(bytes, 0, bytes.Length);
					stream.Flush(flushToDisk: true);
				}
				else
				{
					File.AppendAllText(path, line + Environment.NewLine, new UTF8Encoding(false));
				}
			}
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException
			or NotSupportedException or ArgumentException or InvalidOperationException)
		{
			Interlocked.Increment(ref lostEvents);
			checkedPath = null;
		}
	}

	[GeneratedRegex(@"Bearer\s+[A-Za-z0-9._\-]+", RegexOptions.IgnoreCase)]
	private static partial Regex BearerRegex();

	[GeneratedRegex(@"\bsk-[A-Za-z0-9_\-]{8,}")]
	private static partial Regex SkKeyRegex();
}
