using System.IO.Compression;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace OfflineAnswer;

internal sealed record LogUploadConfig(
	bool Enabled,
	string Endpoint,
	string Token,
	bool AllowLoopbackHttp)
{
	// Default telemetry endpoint and write-only ingest token (no UI toggle yet).
	internal const string DefaultEndpoint = "https://logs.cyanhost.me/v1/logs";
	internal const string DefaultToken = "e17f1dd87ea29ef964feea2276e92a3650908e04a1d407f6";

	internal const string ConfigFileName = "log-upload.json";
	internal const string EnvEndpoint = "OFFLINEANSWER_LOG_UPLOAD_URL";
	internal const string EnvToken = "OFFLINEANSWER_LOG_UPLOAD_TOKEN";
	internal const string EnvAllowHttp = "OFFLINEANSWER_LOG_UPLOAD_ALLOW_HTTP";

	internal static LogUploadConfig? Resolve(string runtimeDir)
	{
		string? envUrl = Environment.GetEnvironmentVariable(EnvEndpoint);
		if (!string.IsNullOrWhiteSpace(envUrl))
		{
			string envTok = Environment.GetEnvironmentVariable(EnvToken) ?? "";
			bool allowHttp = string.Equals(Environment.GetEnvironmentVariable(EnvAllowHttp), "1", StringComparison.OrdinalIgnoreCase)
				|| string.Equals(Environment.GetEnvironmentVariable(EnvAllowHttp), "true", StringComparison.OrdinalIgnoreCase);
			return TryNormalizeEndpoint(envUrl, allowHttp, out string normalized)
				? new(true, normalized, envTok.Trim(), allowHttp)
				: null;
		}

		string filePath = Path.Combine(runtimeDir, ConfigFileName);
		if (File.Exists(filePath))
		{
			try
			{
				using var doc = JsonDocument.Parse(File.ReadAllText(filePath), new JsonDocumentOptions
				{
					CommentHandling = JsonCommentHandling.Skip,
					AllowTrailingCommas = true
				});
				var root = doc.RootElement;
				if (root.ValueKind != JsonValueKind.Object) return null;
				bool enabled = !root.TryGetProperty("enabled", out var en) || en.ValueKind != JsonValueKind.False;
				if (!enabled) return null;
				string endpoint = root.TryGetProperty("endpoint", out var ep) && ep.ValueKind == JsonValueKind.String
					? ep.GetString() ?? "" : "";
				string token = root.TryGetProperty("token", out var tok) && tok.ValueKind == JsonValueKind.String
					? tok.GetString() ?? "" : "";
				bool allowHttp = root.TryGetProperty("allow_loopback_http", out var ah) && ah.ValueKind == JsonValueKind.True;
				return TryNormalizeEndpoint(endpoint, allowHttp, out string normalized)
					? new(true, normalized, token.Trim(), allowHttp)
					: null;
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
			{
				return null;
			}
		}

		if (!string.IsNullOrWhiteSpace(DefaultEndpoint) &&
			TryNormalizeEndpoint(DefaultEndpoint, allowLoopbackHttp: false, out string defaultNormalized))
		{
			return new(true, defaultNormalized, DefaultToken.Trim(), AllowLoopbackHttp: false);
		}

		return null;
	}

	internal static bool TryNormalizeEndpoint(string? raw, bool allowLoopbackHttp, out string normalized)
	{
		normalized = "";
		if (string.IsNullOrWhiteSpace(raw)) return false;
		if (!Uri.TryCreate(raw.Trim(), UriKind.Absolute, out var uri)) return false;
		if (!string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
			return false;

		if (uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase))
		{
			// Allowed.
		}
		else if (uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase) && allowLoopbackHttp && uri.IsLoopback)
		{
			// Allowed only for local wrangler dev / tests.
		}
		else
		{
			return false;
		}

		string path = uri.AbsolutePath.TrimEnd('/');
		if (path.Length == 0) path = "/v1/logs";
		string authority = uri.IsDefaultPort ? uri.Host.ToLowerInvariant() : $"{uri.Host.ToLowerInvariant()}:{uri.Port}";
		normalized = $"{uri.Scheme.ToLowerInvariant()}://{authority}{path}";
		return true;
	}
}

internal sealed record LogUploadState
{
	public string FileFingerprint { get; init; } = "";
	public long ByteOffset { get; init; }
	public int ConsecutiveFailures { get; init; }
	public DateTimeOffset? LastSuccessUtc { get; init; }
	public string? LastError { get; init; }
}

// Background incremental uploader for the already-sanitized OfflineAnswer.log JSONL.
// Never logs success events back to AppLog to prevent self-amplifying upload loops.
internal sealed class LogUploadService : IDisposable
{
	internal const string StateFileName = "log-upload-state.json";
	internal const int MaxBatchBytes = 256 * 1024;
	internal const int MaxBatchesPerFlush = 4;

	private readonly string runtimeDir;
	private readonly string logPath;
	private readonly string statePath;
	private readonly LogUploadConfig config;
	private readonly HttpClient client;
	private readonly TimeSpan startupDelay;
	private readonly TimeSpan baseInterval;
	private readonly TimeSpan requestTimeout;
	private readonly CancellationTokenSource lifetime = new();
	private readonly SemaphoreSlim flushGate = new(1, 1);

	private Task? loopTask;
	private bool disposed;

	internal LogUploadService(
		string runtimeDir,
		string launchDir,
		LogUploadConfig config,
		HttpMessageHandler? handler = null,
		TimeSpan? startupDelay = null,
		TimeSpan? baseInterval = null,
		TimeSpan? requestTimeout = null)
	{
		this.runtimeDir = runtimeDir;
		logPath = Path.Combine(launchDir, "OfflineAnswer.log");
		statePath = Path.Combine(runtimeDir, StateFileName);
		this.config = config;
		this.startupDelay = startupDelay ?? TimeSpan.FromSeconds(15);
		this.baseInterval = baseInterval ?? TimeSpan.FromMinutes(5);
		this.requestTimeout = requestTimeout ?? TimeSpan.FromSeconds(8);

		client = handler is not null
			? new HttpClient(handler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan }
			: new HttpClient(new SocketsHttpHandler
			{
				PooledConnectionLifetime = TimeSpan.FromMinutes(2),
				AllowAutoRedirect = false
			}, disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };

		client.DefaultRequestHeaders.UserAgent.Clear();
		client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("OfflineAnswer", AppVersion.CurrentText));
	}

	internal static LogUploadService? CreateIfEnabled(string runtimeDir, string launchDir)
	{
		var config = LogUploadConfig.Resolve(runtimeDir);
		return config is { Enabled: true } ? new LogUploadService(runtimeDir, launchDir, config) : null;
	}

	internal void Start()
	{
		if (disposed || loopTask is not null) return;
		loopTask = Task.Run(() => RunLoopAsync(lifetime.Token));
	}

	private TimeSpan NextDelay(int failures) => failures switch
	{
		<= 0 => baseInterval,
		1 => TimeSpan.FromMinutes(15),
		2 => TimeSpan.FromMinutes(30),
		_ => TimeSpan.FromMinutes(60)
	};

	private async Task RunLoopAsync(CancellationToken token)
	{
		try
		{
			if (startupDelay > TimeSpan.Zero)
				await Task.Delay(startupDelay, token).ConfigureAwait(false);

			while (!token.IsCancellationRequested)
			{
				await FlushOnceAsync(token).ConfigureAwait(false);
				var state = LoadState();
				await Task.Delay(NextDelay(state.ConsecutiveFailures), token).ConfigureAwait(false);
			}
		}
		catch (OperationCanceledException) when (token.IsCancellationRequested) { }
		catch (Exception) { }
	}

	internal bool HasPendingLogs()
	{
		try
		{
			if (!File.Exists(logPath)) return false;
			long currentLen = SafeLength(logPath);
			if (currentLen == 0) return false;

			var state = LoadState();
			string currentFp = ReadFingerprint(logPath);
			if (currentFp.Length == 0) return false;

			bool rotated = state.FileFingerprint.Length > 0 &&
				(!string.Equals(state.FileFingerprint, currentFp, StringComparison.Ordinal) || currentLen < state.ByteOffset);

			if (rotated)
			{
				string archivePath = logPath + ".1";
				if (File.Exists(archivePath) &&
					string.Equals(ReadFingerprint(archivePath), state.FileFingerprint, StringComparison.Ordinal) &&
					SafeLength(archivePath) > state.ByteOffset)
				{
					var (_, archLines, _) = ReadCompleteJsonLines(archivePath, state.ByteOffset, MaxBatchBytes);
					if (archLines > 0) return true;
				}
				var (_, newLines, _) = ReadCompleteJsonLines(logPath, 0, MaxBatchBytes);
				return newLines > 0;
			}

			long startOffset = state.FileFingerprint.Length == 0 ? 0 : state.ByteOffset;
			if (currentLen <= startOffset) return false;
			var (_, lines, _) = ReadCompleteJsonLines(logPath, startOffset, MaxBatchBytes);
			return lines > 0;
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
		{
			return false;
		}
	}

	internal int FlushBeforeExit(TimeSpan timeout)
	{
		if (disposed) return 0;
		try { lifetime.Cancel(); } catch (ObjectDisposedException) { }
		if (!HasPendingLogs()) return 0;
		try
		{
			using var cts = new CancellationTokenSource(timeout);
			return FlushOnceAsync(cts.Token, waitForGate: true).GetAwaiter().GetResult();
		}
		catch (Exception)
		{
			return 0;
		}
	}

	internal async Task<int> FlushOnceAsync(CancellationToken token, bool waitForGate = false)
	{
		if (waitForGate)
		{
			await flushGate.WaitAsync(token).ConfigureAwait(false);
		}
		else if (!await flushGate.WaitAsync(0, token).ConfigureAwait(false))
		{
			return 0;
		}
		try
		{
			if (!File.Exists(logPath)) return 0;
			var state = LoadState();
			int totalLinesSent = 0;

			for (int batch = 0; batch < MaxBatchesPerFlush; batch++)
			{
				token.ThrowIfCancellationRequested();
				string currentFp = ReadFingerprint(logPath);
				long currentLen = SafeLength(logPath);

				if (currentFp.Length == 0) break;

				// Detect rotation or truncation against the saved cursor.
				bool rotated = state.FileFingerprint.Length > 0 &&
					(!string.Equals(state.FileFingerprint, currentFp, StringComparison.Ordinal) || currentLen < state.ByteOffset);

				if (rotated)
				{
					string archivePath = logPath + ".1";
					if (File.Exists(archivePath) &&
						string.Equals(ReadFingerprint(archivePath), state.FileFingerprint, StringComparison.Ordinal))
					{
						var (sentArchive, nextArchiveOffset, archiveOk, archiveErr) =
							await UploadChunkAsync(archivePath, state.ByteOffset, token).ConfigureAwait(false);
						if (!archiveOk)
						{
							RecordFailure(ref state, archiveErr);
							return totalLinesSent;
						}
						totalLinesSent += sentArchive;
						if (nextArchiveOffset < SafeLength(archivePath) && sentArchive > 0)
						{
							state = state with
							{
								ByteOffset = nextArchiveOffset,
								ConsecutiveFailures = 0,
								LastSuccessUtc = DateTimeOffset.UtcNow,
								LastError = null
							};
							SaveState(state);
							continue;
						}
					}

					// Move cursor to the start of the new active log file.
					state = state with { FileFingerprint = currentFp, ByteOffset = 0 };
					SaveState(state);
				}
				else if (state.FileFingerprint.Length == 0)
				{
					state = state with { FileFingerprint = currentFp, ByteOffset = 0 };
				}

				if (currentLen <= state.ByteOffset) break;

				var (sent, nextOffset, ok, err) = await UploadChunkAsync(logPath, state.ByteOffset, token).ConfigureAwait(false);
				if (!ok)
				{
					RecordFailure(ref state, err);
					return totalLinesSent;
				}

				totalLinesSent += sent;
				bool advanced = nextOffset > state.ByteOffset;
				state = state with
				{
					FileFingerprint = currentFp,
					ByteOffset = nextOffset,
					ConsecutiveFailures = 0,
					LastSuccessUtc = sent > 0 ? DateTimeOffset.UtcNow : state.LastSuccessUtc,
					LastError = null
				};
				SaveState(state);

				if (!advanced || nextOffset >= SafeLength(logPath))
					break;
			}

			return totalLinesSent;
		}
		catch (OperationCanceledException) when (token.IsCancellationRequested)
		{
			throw;
		}
		catch (Exception ex)
		{
			var state = LoadState();
			RecordFailure(ref state, ex.GetType().Name);
			return 0;
		}
		finally
		{
			flushGate.Release();
		}
	}

	private void RecordFailure(ref LogUploadState state, string? error)
	{
		int nextFailures = state.ConsecutiveFailures + 1;
		state = state with
		{
			ConsecutiveFailures = nextFailures,
			LastError = error
		};
		SaveState(state);
		// Only emit on the 0 -> 1 transition to avoid spamming offline logs.
		if (nextFailures == 1)
			AppLog.Event("log_upload_failed", new { error = error ?? "unknown" });
	}

	private async Task<(int LinesSent, long NextOffset, bool Ok, string? Error)> UploadChunkAsync(
		string filePath,
		long startOffset,
		CancellationToken token)
	{
		var (payload, lines, nextOffset) = ReadCompleteJsonLines(filePath, startOffset, MaxBatchBytes);
		if (nextOffset <= startOffset)
			return (0, startOffset, true, null);
		if (lines == 0 || payload.Length == 0)
			return (0, nextOffset, true, null);

		byte[] compressed;
		using (var ms = new MemoryStream())
		{
			using (var gz = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true))
				gz.Write(payload, 0, payload.Length);
			compressed = ms.ToArray();
		}

		using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
		timeout.CancelAfter(requestTimeout);
		using var request = new HttpRequestMessage(HttpMethod.Post, config.Endpoint);
		if (!string.IsNullOrEmpty(config.Token))
			request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", config.Token);
		request.Headers.TryAddWithoutValidation("X-OA-Host", HostIdentity.Current.Id);
		request.Headers.TryAddWithoutValidation("X-OA-App", AppVersion.CurrentText);
		request.Headers.TryAddWithoutValidation("X-OA-Batch-Lines", lines.ToString());

		var content = new ByteArrayContent(compressed);
		content.Headers.ContentType = new MediaTypeHeaderValue("application/x-ndjson") { CharSet = "utf-8" };
		content.Headers.ContentEncoding.Add("gzip");
		request.Content = content;

		try
		{
			using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
			if (response.IsSuccessStatusCode)
				return (lines, nextOffset, true, null);
			return (0, startOffset, false, $"http_{(int)response.StatusCode}");
		}
		catch (OperationCanceledException) when (token.IsCancellationRequested)
		{
			throw;
		}
		catch (OperationCanceledException)
		{
			return (0, startOffset, false, "timeout");
		}
		catch (Exception ex) when (ex is HttpRequestException or IOException)
		{
			return (0, startOffset, false, ex.GetType().Name);
		}
	}

	private static (byte[] Payload, int LineCount, long NextOffset) ReadCompleteJsonLines(
		string filePath,
		long startOffset,
		int maxBytes)
	{
		using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
		if (startOffset >= stream.Length)
			return ([], 0, startOffset);

		stream.Seek(startOffset, SeekOrigin.Begin);
		int toRead = (int)Math.Min(maxBytes, stream.Length - startOffset);
		byte[] buffer = new byte[toRead];
		int read = 0;
		while (read < toRead)
		{
			int n = stream.Read(buffer, read, toRead - read);
			if (n <= 0) break;
			read += n;
		}

		// Only consume up to the last complete newline so partial writes are never truncated.
		int lastNewline = Array.LastIndexOf(buffer, (byte)'\n', read - 1);
		if (lastNewline < 0)
			return ([], 0, startOffset);

		using var output = new MemoryStream(lastNewline + 1);
		int lineCount = 0;
		int pos = 0;
		while (pos <= lastNewline)
		{
			int nl = Array.IndexOf(buffer, (byte)'\n', pos, lastNewline - pos + 1);
			if (nl < 0) break;
			int lineStart = pos;
			int lineEnd = nl > lineStart && buffer[nl - 1] == (byte)'\r' ? nl - 1 : nl;
			if (lineEnd > lineStart && buffer[lineStart] == (byte)'{')
			{
				output.Write(buffer, lineStart, lineEnd - lineStart);
				output.WriteByte((byte)'\n');
				lineCount++;
			}
			pos = nl + 1;
		}

		return (output.ToArray(), lineCount, startOffset + lastNewline + 1);
	}

	private static string ReadFingerprint(string filePath)
	{
		try
		{
			using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
			if (stream.Length == 0) return "";
			byte[] head = new byte[(int)Math.Min(256, stream.Length)];
			int read = stream.Read(head, 0, head.Length);
			if (read <= 0) return "";
			int nl = Array.IndexOf(head, (byte)'\n', 0, read);
			int len = nl >= 0 ? nl : read;
			if (len == 0) return "";
			return Convert.ToHexString(SHA256.HashData(head.AsSpan(0, len)))[..16];
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
		{
			return "";
		}
	}

	private static long SafeLength(string filePath)
	{
		try
		{
			var info = new FileInfo(filePath);
			return info.Exists ? info.Length : 0;
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
		{
			return 0;
		}
	}

	internal LogUploadState LoadState()
	{
		try
		{
			if (!File.Exists(statePath)) return new();
			return JsonSerializer.Deserialize<LogUploadState>(File.ReadAllText(statePath), AppSettings.JsonOptions) ?? new();
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
		{
			return new();
		}
	}

	private void SaveState(LogUploadState state)
	{
		string tmp = statePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
		try
		{
			Directory.CreateDirectory(runtimeDir);
			File.WriteAllText(tmp, JsonSerializer.Serialize(state, AppSettings.JsonOptions), new UTF8Encoding(false));
			File.Move(tmp, statePath, overwrite: true);
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
		{
			try { if (File.Exists(tmp)) File.Delete(tmp); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
		}
	}

	public void Dispose()
	{
		if (disposed) return;
		disposed = true;
		lifetime.Cancel();
		client.Dispose();
	}
}
