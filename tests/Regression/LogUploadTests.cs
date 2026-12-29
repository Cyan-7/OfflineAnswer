using System.IO.Compression;
using System.Net;
using System.Text;
using OfflineAnswer;

internal static class LogUploadTests
{
	private static void Check(bool condition, string message)
	{
		if (!condition) throw new Exception("LogUploadTests: " + message);
	}

	private static string Gunzip(byte[] data)
	{
		using var input = new MemoryStream(data);
		using var gz = new GZipStream(input, CompressionMode.Decompress);
		using var reader = new StreamReader(gz, Encoding.UTF8);
		return reader.ReadToEnd();
	}

	internal static async Task RunAsync()
	{
		// Endpoint validation: HTTPS allowed, root path auto-appends /v1/logs, remote HTTP rejected, loopback gated.
		Check(LogUploadConfig.TryNormalizeEndpoint("https://example.workers.dev", false, out string ep1) &&
			ep1 == "https://example.workers.dev/v1/logs", "HTTPS root endpoint normalization failed");
		Check(LogUploadConfig.TryNormalizeEndpoint("https://example.workers.dev/v1/logs/", false, out string ep2) &&
			ep2 == "https://example.workers.dev/v1/logs", "HTTPS path normalization failed");
		Check(!LogUploadConfig.TryNormalizeEndpoint("http://example.workers.dev/v1/logs", true, out _),
			"Remote HTTP must be rejected");
		Check(!LogUploadConfig.TryNormalizeEndpoint("http://127.0.0.1:8787/v1/logs", false, out _),
			"Loopback HTTP without opt-in must be rejected");
		Check(LogUploadConfig.TryNormalizeEndpoint("http://127.0.0.1:8787", true, out string ep3) &&
			ep3 == "http://127.0.0.1:8787/v1/logs", "Loopback HTTP with opt-in failed");

		var temp = Directory.CreateTempSubdirectory("oa-log-upload-");
		try
		{
			string runtimeDir = Path.Combine(temp.FullName, ".offlineanswer");
			Directory.CreateDirectory(runtimeDir);
			string logPath = AppLog.DiagnosticPath(temp.FullName);
			string original = Path.Combine(temp.FullName, "OfflineAnswer.log");
			File.WriteAllText(original, "");
			File.WriteAllText(original + ".1", "archive");
			File.WriteAllText(original + ".legacy-abc", "legacy");
			var previousDay = temp.CreateSubdirectory(FieldTestLog.Folder).CreateSubdirectory("2026-12-28");
			File.WriteAllText(Path.Combine(previousDay.FullName, "answers.jsonl"), "PRIVATE_CANARY");
			AppLog.MigrateLogs(temp.FullName);
			AppLog.MigrateLogs(temp.FullName);
			Check(!File.Exists(original) && File.Exists(logPath) && File.ReadAllText(logPath + ".1") == "archive" &&
				File.ReadAllText(logPath + ".legacy-abc") == "legacy" &&
				File.Exists(Path.Combine(FieldTestLog.PrivateDirectory(temp.FullName), "2026-12-28", "answers.jsonl")),
				"Log migration lost data");

			// Default config is enabled and points at https://logs.cyanhost.me/v1/logs; explicit disabled config returns null.
			var defaultCfg = LogUploadConfig.Resolve(runtimeDir);
			Check(defaultCfg is { Enabled: true, Endpoint: "https://logs.cyanhost.me/v1/logs" } && defaultCfg.Token.Length > 0,
				"Default telemetry config should be enabled");
			File.WriteAllText(Path.Combine(runtimeDir, LogUploadConfig.ConfigFileName),
				"""{"enabled": false, "endpoint": "https://example.workers.dev/v1/logs"}""");
			Check(LogUploadService.CreateIfEnabled(runtimeDir, temp.FullName) == null,
				"Disabled uploader should be null");
			File.Delete(Path.Combine(runtimeDir, LogUploadConfig.ConfigFileName));

			var received = new List<(string Body, string Auth, string Host, string Encoding)>();
			bool failNext = false;
			var handler = new FakeHandler(async (req, token) =>
			{
				if (failNext)
					return new HttpResponseMessage(HttpStatusCode.InternalServerError);
				byte[] raw = await req.Content!.ReadAsByteArrayAsync(token);
				string enc = string.Join(",", req.Content.Headers.ContentEncoding);
				string body = enc == "gzip" ? Gunzip(raw) : Encoding.UTF8.GetString(raw);
				received.Add((
					body,
					req.Headers.Authorization?.ToString() ?? "",
					req.Headers.TryGetValues("X-OA-Host", out var h) ? h.First() : "",
					enc));
				return new HttpResponseMessage(HttpStatusCode.Accepted);
			});

			var cfg = new LogUploadConfig(true, "https://telemetry.example.com/v1/logs", "test-secret", false);
			using var svc = new LogUploadService(runtimeDir, temp.FullName, cfg, handler);
			var privateDir = Directory.CreateDirectory(FieldTestLog.PrivateDirectory(temp.FullName)).CreateSubdirectory("2026-12-29");
			File.WriteAllText(Path.Combine(privateDir.FullName, "answers.jsonl"),
				"{\"schema\":1,\"kind\":\"private\",\"question\":\"PRIVATE_CANARY\"}\n");
			Check(!svc.HasPendingLogs() && await svc.FlushOnceAsync(default) == 0 && received.Count == 0,
				"Private test files must never trigger an upload");

			// Initial upload: skips non-JSON line, holds back incomplete trailing line.
			string line1 = "{\"schema\":1,\"seq\":1,\"kind\":\"session_start\"}\n";
			string legacy = "not a json line\n";
			string line2 = "{\"schema\":1,\"seq\":2,\"kind\":\"engine_ready\"}\n";
			string partial = "{\"schema\":1,\"seq\":3,\"kind\":\"half";
			File.WriteAllText(logPath, line1 + legacy + line2 + partial, new UTF8Encoding(false));

			int sent1 = await svc.FlushOnceAsync(default);
			Check(sent1 == 2 && received.Count == 1, $"Expected 2 lines in 1 batch, got {sent1}/{received.Count}");
			Check(received[0].Auth == "Bearer test-secret" && received[0].Encoding == "gzip" && received[0].Host.Length == 16,
				"Missing expected upload headers or gzip encoding");
			Check(received[0].Body.Contains("\"seq\":1") && received[0].Body.Contains("\"seq\":2") &&
				!received[0].Body.Contains("not a json") && !received[0].Body.Contains("half"),
				"Payload filtering or partial line guard failed");

			// Re-running without new complete lines sends nothing.
			Check(await svc.FlushOnceAsync(default) == 0 && received.Count == 1, "Duplicate upload occurred");

			// Completing the partial line uploads only seq:3.
			File.AppendAllText(logPath, "\"}\n", new UTF8Encoding(false));
			failNext = true;
			Check(await svc.FlushOnceAsync(default) == 0 && svc.LoadState().ConsecutiveFailures == 1,
				"Failed upload should not advance cursor");
			failNext = false;
			int sent2 = await svc.FlushOnceAsync(default);
			Check(sent2 == 1 && received.Count == 2 && received[1].Body.Contains("\"seq\":3") &&
				svc.LoadState().ConsecutiveFailures == 0, "Retry after 500 failed");

			// Simulate log rotation: append seq:4 to current file, move to .1, start new active file with seq:5.
			File.AppendAllText(logPath, "{\"schema\":1,\"seq\":4,\"kind\":\"plan\"}\n", new UTF8Encoding(false));
			File.Move(logPath, logPath + ".1", overwrite: true);
			File.WriteAllText(logPath, "{\"schema\":1,\"seq\":5,\"kind\":\"session_start\"}\n", new UTF8Encoding(false));

			int sent3 = await svc.FlushOnceAsync(default);
			Check(sent3 == 2 && received.Count == 4 &&
				received[2].Body.Contains("\"seq\":4") && received[3].Body.Contains("\"seq\":5"),
				$"Rotation handoff failed: sent={sent3}, batches={received.Count}");

			// FlushBeforeExit: zero HTTP calls when nothing new exists.
			int beforeExit = received.Count;
			Check(received.All(r => !r.Body.Contains("PRIVATE_CANARY")), "Private test content in uploaded data");
			Check(!svc.HasPendingLogs() && svc.FlushBeforeExit(TimeSpan.FromSeconds(2)) == 0 && received.Count == beforeExit,
				"FlushBeforeExit uploaded when no new log lines existed");

			// FlushBeforeExit: zero HTTP calls when only an incomplete trailing line exists.
			File.AppendAllText(logPath, "{\"schema\":1,\"seq\":6,\"kind\":\"partial", new UTF8Encoding(false));
			Check(!svc.HasPendingLogs() && svc.FlushBeforeExit(TimeSpan.FromSeconds(2)) == 0 && received.Count == beforeExit,
				"FlushBeforeExit uploaded an incomplete line");

			// FlushBeforeExit: immediately uploads once a complete session_end line is written.
			File.AppendAllText(logPath, "\"}\n", new UTF8Encoding(false));
			Check(svc.HasPendingLogs() && svc.FlushBeforeExit(TimeSpan.FromSeconds(2)) == 1 &&
				received.Count == beforeExit + 1 && received[^1].Body.Contains("\"seq\":6"),
				"FlushBeforeExit did not upload the new completed log line");

			Console.WriteLine("Log upload tests passed: config/HTTPS/loopback, gzip headers, filtering, partial line, retry backoff, rotation, and exit flush.");
		}
		finally { temp.Delete(true); }
	}

	private sealed class FakeHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
	{
		protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
			respond(request, cancellationToken);
	}
}
