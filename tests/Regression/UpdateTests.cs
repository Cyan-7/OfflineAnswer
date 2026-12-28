using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OfflineAnswer;

internal static class UpdateTests
{
	private static readonly UTF8Encoding Utf8NoBom = new(false);

	internal static async Task RunAsync()
	{
		TestAppVersion();
		TestUpdateConfig();
		TestManifestAndSignature();
		TestPackageVerifier();
		TestStateStore();
		await TestAutoUpdateServiceAsync();
		TestSwapAndRollback();
		Console.WriteLine("Update tests passed: version, config/mirrors, manifest/signature, zip verifier, state store, fallback/slow-speed download, and atomic swap/rollback.");
	}

	private static void TestAppVersion()
	{
		if (!AppVersion.TryParse(AppVersion.CurrentText, out var current) || current < new Version(1, 0, 0))
			throw new Exception($"Invalid AppVersion.CurrentText: '{AppVersion.CurrentText}'");

		if (!AppVersion.TryParse("v1.2.3+abc123", out var v1) || AppVersion.Format(v1) != "1.2.3")
			throw new Exception("Failed to parse version with leading v and metadata.");
		if (!AppVersion.TryParse("1.2", out var v2) || AppVersion.Format(v2) != "1.2.0")
			throw new Exception("Failed to normalize 2-part version.");
		if (AppVersion.TryParse("1.2.3-beta.1", out _))
			throw new Exception("Pre-release version must be rejected.");
		if (AppVersion.TryParse("not-a-version", out _))
			throw new Exception("Invalid version text must be rejected.");
		if (!AppVersion.IsNewer(new Version(1, 0, 1), new Version(1, 0, 0)))
			throw new Exception("Expected 1.0.1 > 1.0.0");
		if (AppVersion.IsNewer(new Version(1, 0, 0), new Version(1, 0, 0)))
			throw new Exception("Expected 1.0.0 not newer than 1.0.0");
	}

	private static void TestUpdateConfig()
	{
		if (UpdateConfig.DefaultRepository != "Cyan-7/OfflineAnswer")
			throw new Exception($"Unexpected DefaultRepository: {UpdateConfig.DefaultRepository}");
		if (UpdateConfig.IsPlaceholderRepository(UpdateConfig.DefaultRepository))
			throw new Exception("Configured DefaultRepository should not be flagged as placeholder.");
		if (!UpdateConfig.IsPlaceholderRepository("OWNER/OfflineAnswer"))
			throw new Exception("Placeholder repository 'OWNER/OfflineAnswer' should be detected as placeholder.");
		if (UpdateConfig.IsPlaceholderRepository("alice/OfflineAnswer"))
			throw new Exception("Valid repository was falsely flagged as placeholder.");

		string canonical = UpdateConfig.GetCanonicalManifestUrl("alice/OfflineAnswer");
		if (canonical != "https://github.com/alice/OfflineAnswer/releases/latest/download/update-manifest.json")
			throw new Exception($"Unexpected canonical manifest URL: {canonical}");
		if (UpdateConfig.DefaultMirrorPrefixes.Length == 0 || UpdateConfig.DefaultMirrorPrefixes[0] != "https://dl.cyanhost.me/")
			throw new Exception("Expected primary custom mirror https://dl.cyanhost.me/ first in DefaultMirrorPrefixes.");

		if (UpdateConfig.TryValidateUrl("http://evil.example.com/update.zip", allowLoopbackHttp: false, out _))
			throw new Exception("Remote HTTP must be rejected.");
		if (!UpdateConfig.TryValidateUrl("http://127.0.0.1:8080/update-manifest.json", allowLoopbackHttp: true, out _))
			throw new Exception("Loopback HTTP should be allowed when flag is true.");
		if (UpdateConfig.TryValidateUrl("http://127.0.0.1:8080/update-manifest.json", allowLoopbackHttp: false, out _))
			throw new Exception("Loopback HTTP should be rejected when flag is false.");

		string[] candidates = UpdateConfig.BuildCandidateUrls(
			canonical,
			["https://mirror-a.example.com/", "https://mirror-b.example.com/?target={url}", "http://insecure.example.com/", ""],
			allowLoopbackHttp: false);
		if (candidates.Length != 3
			|| candidates[0] != $"https://mirror-a.example.com/{canonical}"
			|| candidates[1] != $"https://mirror-b.example.com/?target={canonical}"
			|| candidates[2] != canonical)
		{
			throw new Exception($"Unexpected mirror candidates: {string.Join(" | ", candidates)}");
		}

		string[] loopbackCandidates = UpdateConfig.BuildCandidateUrls(
			"http://127.0.0.1:9000/update-manifest.json",
			["https://mirror-a.example.com/", ""],
			allowLoopbackHttp: true);
		if (loopbackCandidates.Length != 1 || loopbackCandidates[0] != "http://127.0.0.1:9000/update-manifest.json")
			throw new Exception("Loopback URL should not be wrapped with remote mirrors.");

		string tempDir = CreateTempDir();
		try
		{
			UpdateConfig.SaveDynamicMirrors(tempDir, ["https://m1.example.com/", "http://bad.example.com/", "https://m2.example.com/"]);
			string[] loaded = UpdateConfig.LoadDynamicMirrors(tempDir);
			if (loaded.Length != 2 || loaded[0] != "https://m1.example.com/" || loaded[1] != "https://m2.example.com/")
				throw new Exception($"Dynamic mirror cache mismatch: {string.Join(", ", loaded)}");
		}
		finally
		{
			DeleteTempDir(tempDir);
		}
	}

	private static void TestManifestAndSignature()
	{
		if (UpdateManifest.TryParse("<html><body>login</body></html>", false, null, out _, out _))
			throw new Exception("HTML response must be rejected as manifest.");

		using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
		string pubPem = ecdsa.ExportSubjectPublicKeyInfoPem();
		using var wrongKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
		string wrongPubPem = wrongKey.ExportSubjectPublicKeyInfoPem();

		string sha = new('a', 64);
		long size = 2048;
		string payload = UpdateManifest.BuildSigningPayload("1.0.1", "OfflineAnswer-Update-v1.0.1.zip", sha, size);
		string sig = Convert.ToBase64String(ecdsa.SignData(Encoding.UTF8.GetBytes(payload), HashAlgorithmName.SHA256));

		string manifestJson = JsonSerializer.Serialize(new
		{
			version = "v1.0.1",
			asset = "OfflineAnswer-Update-v1.0.1.zip",
			url = "https://github.com/alice/OfflineAnswer/releases/download/v1.0.1/OfflineAnswer-Update-v1.0.1.zip",
			sha256 = sha.ToUpperInvariant(),
			size,
			includes_engine = false,
			mirrors = new[] { "https://dyn-mirror.example.com/", "http://bad.example.com/" },
			notes = "bugfix",
			signature = sig
		});

		if (!UpdateManifest.TryParse(manifestJson, false, pubPem, out var parsed, out string? err) || parsed is null)
			throw new Exception($"Valid signed manifest rejected: {err}");
		if (parsed.VersionText != "1.0.1" || parsed.Sha256 != sha || parsed.Mirrors.Length != 1)
			throw new Exception($"Unexpected parsed manifest: {parsed}");

		if (UpdateManifest.TryParse(manifestJson, false, wrongPubPem, out _, out _))
			throw new Exception("Manifest signed by wrong key must be rejected.");

		string badHashJson = manifestJson.Replace(sha.ToUpperInvariant(), new string('b', 64), StringComparison.Ordinal);
		if (UpdateManifest.TryParse(badHashJson, false, pubPem, out _, out _))
			throw new Exception("Tampered manifest must fail signature check.");

		string badAssetJson = manifestJson.Replace("OfflineAnswer-Update-v1.0.1.zip", "../evil.zip", StringComparison.Ordinal);
		if (UpdateManifest.TryParse(badAssetJson, false, null, out _, out _))
			throw new Exception("Unsafe asset name must be rejected.");
	}

	private static void TestPackageVerifier()
	{
		string tempDir = CreateTempDir();
		try
		{
			if (!UpdatePackageVerifier.HasZipHeader([0x50, 0x4B, 0x03, 0x04, 0x00])
				|| UpdatePackageVerifier.HasZipHeader([0x3C, 0x68, 0x74, 0x6D]))
				throw new Exception("ZIP header magic check failed.");

			string validZip = Path.Combine(tempDir, "valid.zip");
			CreateTestZip(validZip, new()
			{
				["OfflineAnswer.exe"] = PadBytes("launcher-v2", 1200),
				[".offlineanswer/OfflineAnswer.exe"] = PadBytes("runtime-exe-v2", 1200),
				[".offlineanswer/OfflineAnswer.dll"] = PadBytes("runtime-dll-v2", 1200),
				[".offlineanswer/使用说明.md"] = Encoding.UTF8.GetBytes("v2 readme")
			});
			var validManifest = BuildManifestForZip("1.0.1", "valid.zip", validZip);

			string stageDir = Path.Combine(tempDir, "stage-valid");
			if (!UpdatePackageVerifier.VerifyZipAndExtract(validZip, validManifest, stageDir, out string? err))
				throw new Exception($"Valid ZIP failed verification: {err}");
			if (!File.Exists(Path.Combine(stageDir, ".offlineanswer", "OfflineAnswer.dll")))
				throw new Exception("Valid ZIP did not extract runtime dll.");

			var wrongHashManifest = validManifest with { Sha256 = new string('0', 64) };
			if (UpdatePackageVerifier.VerifyZipAndExtract(validZip, wrongHashManifest, Path.Combine(tempDir, "stage-bad-hash"), out _))
				throw new Exception("Mismatched SHA-256 must fail.");

			string slipZip = Path.Combine(tempDir, "slip.zip");
			CreateTestZip(slipZip, new()
			{
				["OfflineAnswer.exe"] = PadBytes("launcher", 1200),
				[".offlineanswer/OfflineAnswer.exe"] = PadBytes("runtime-exe", 1200),
				[".offlineanswer/OfflineAnswer.dll"] = PadBytes("runtime-dll", 1200),
				["../evil.exe"] = Encoding.UTF8.GetBytes("boom")
			});
			if (UpdatePackageVerifier.VerifyZipAndExtract(slipZip, BuildManifestForZip("1.0.1", "slip.zip", slipZip), Path.Combine(tempDir, "stage-slip"), out _))
				throw new Exception("Zip-slip archive must be rejected.");

			string forbidConfigZip = Path.Combine(tempDir, "forbid-config.zip");
			CreateTestZip(forbidConfigZip, new()
			{
				["OfflineAnswer.exe"] = PadBytes("launcher", 1200),
				[".offlineanswer/OfflineAnswer.exe"] = PadBytes("runtime-exe", 1200),
				[".offlineanswer/OfflineAnswer.dll"] = PadBytes("runtime-dll", 1200),
				["config.json"] = Encoding.UTF8.GetBytes("{}")
			});
			if (UpdatePackageVerifier.VerifyZipAndExtract(forbidConfigZip, BuildManifestForZip("1.0.1", "forbid-config.zip", forbidConfigZip), Path.Combine(tempDir, "stage-cfg"), out _))
				throw new Exception("Archive containing config.json must be rejected.");

			string profileZip = Path.Combine(tempDir, "profile.zip");
			CreateTestZip(profileZip, new()
			{
				["OfflineAnswer.exe"] = PadBytes("launcher", 1200),
				[".offlineanswer/OfflineAnswer.exe"] = PadBytes("runtime-exe", 1200),
				[".offlineanswer/OfflineAnswer.dll"] = PadBytes("runtime-dll", 1200),
				[".offlineanswer/runtime-profile.json"] = Encoding.UTF8.GetBytes("{}")
			});
			if (UpdatePackageVerifier.VerifyZipAndExtract(profileZip, BuildManifestForZip("1.0.1", "profile.zip", profileZip), Path.Combine(tempDir, "stage-profile"), out _))
				throw new Exception("Archive containing local performance data must be rejected.");

			string forbidModelZip = Path.Combine(tempDir, "forbid-model.zip");
			CreateTestZip(forbidModelZip, new()
			{
				["OfflineAnswer.exe"] = PadBytes("launcher", 1200),
				[".offlineanswer/OfflineAnswer.exe"] = PadBytes("runtime-exe", 1200),
				[".offlineanswer/OfflineAnswer.dll"] = PadBytes("runtime-dll", 1200),
				[".offlineanswer/model/Qwen3.5-4B-Q4_K_M.gguf"] = Encoding.UTF8.GetBytes("bad")
			});
			if (UpdatePackageVerifier.VerifyZipAndExtract(forbidModelZip, BuildManifestForZip("1.0.1", "forbid-model.zip", forbidModelZip), Path.Combine(tempDir, "stage-model"), out _))
				throw new Exception("Archive containing .offlineanswer/model must be rejected.");

			string incompleteZip = Path.Combine(tempDir, "incomplete.zip");
			CreateTestZip(incompleteZip, new()
			{
				["OfflineAnswer.exe"] = PadBytes("launcher", 1200)
			});
			if (UpdatePackageVerifier.VerifyZipAndExtract(incompleteZip, BuildManifestForZip("1.0.1", "incomplete.zip", incompleteZip), Path.Combine(tempDir, "stage-inc"), out _))
				throw new Exception("Incomplete archive must be rejected.");
		}
		finally
		{
			DeleteTempDir(tempDir);
		}
	}

	private static void TestStateStore()
	{
		string tempDir = CreateTempDir();
		try
		{
			UpdateStateStore.MarkPhase(tempDir, "applying", "1.0.1", "1.0.0");
			UpdateStateStore.MarkPhase(tempDir, "verifying", "1.0.1", "1.0.0");
			UpdateStateStore.MarkHealthy(tempDir, "1.0.1");
			var completed = UpdateStateStore.Load(tempDir);
			if (completed.Phase != "completed" || completed.TargetVersion != "1.0.1")
				throw new Exception($"Expected completed state, got {completed}");

			UpdateStateStore.RecordFailure(tempDir, "1.0.2", "1.0.1");
			if (!UpdateStateStore.IsVersionFailed(tempDir, "1.0.2") || UpdateStateStore.IsVersionFailed(tempDir, "1.0.3"))
				throw new Exception("FailedVersions tracking mismatch.");
		}
		finally
		{
			DeleteTempDir(tempDir);
		}
	}

	private static async Task TestAutoUpdateServiceAsync()
	{
		string tempDir = CreateTempDir();
		try
		{
			string runtimeDir = Path.Combine(tempDir, ".offlineanswer");
			Directory.CreateDirectory(runtimeDir);

			string goodZip = Path.Combine(tempDir, "good-v101.zip");
			CreateTestZip(goodZip, new()
			{
				["OfflineAnswer.exe"] = PadBytes("launcher-101", 1200),
				[".offlineanswer/OfflineAnswer.exe"] = PadBytes("runtime-exe-101", 1200),
				[".offlineanswer/OfflineAnswer.dll"] = PadBytes("runtime-dll-101", 1200)
			});
			byte[] goodBytes = await File.ReadAllBytesAsync(goodZip);
			string goodHash = UpdatePackageVerifier.ComputeSha256Hex(goodZip);
			string canonicalZipUrl = "https://github.com/alice/OfflineAnswer/releases/download/v1.0.1/OfflineAnswer-Update-v1.0.1.zip";
			string manifestJson = JsonSerializer.Serialize(new
			{
				version = "1.0.1",
				asset = "OfflineAnswer-Update-v1.0.1.zip",
				url = canonicalZipUrl,
				sha256 = goodHash,
				size = goodBytes.LongLength,
				includes_engine = false,
				mirrors = new[] { "https://dyn.example.com/" }
			});

			// Scenario A: mirror 1 returns 502, mirror 2 returns HTML, mirror 3 returns valid manifest & zip.
			var seenUrls = new List<string>();
			var fallbackHandler = new MockUpdateHandler((req, _) =>
			{
				string url = req.RequestUri!.AbsoluteUri;
				seenUrls.Add(url);
				if (url.StartsWith("https://m1.example.com/", StringComparison.OrdinalIgnoreCase))
					return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway));
				if (url.StartsWith("https://m2.example.com/", StringComparison.OrdinalIgnoreCase))
				{
					var html = new HttpResponseMessage(HttpStatusCode.OK)
					{
						Content = new StringContent("<html>blocked</html>", Encoding.UTF8, "text/html")
					};
					return Task.FromResult(html);
				}
				if (url.EndsWith("update-manifest.json", StringComparison.OrdinalIgnoreCase))
				{
					return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
					{
						Content = new StringContent(manifestJson, Encoding.UTF8, "application/json")
					});
				}
				var zipResp = new HttpResponseMessage(HttpStatusCode.OK)
				{
					Content = new ByteArrayContent(goodBytes)
				};
				zipResp.Content.Headers.ContentType = new MediaTypeHeaderValue("application/zip");
				return Task.FromResult(zipResp);
			});

			var messages = new List<string>();
			using (var svc = new AutoUpdateService(
				runtimeDir,
				tempDir,
				_ => { },
				onStatusChanged: messages.Add,
				handler: fallbackHandler,
				repository: "alice/OfflineAnswer",
				mirrorPrefixes: ["https://m1.example.com/", "https://m2.example.com/", ""],
				currentVersion: new Version(1, 0, 0),
				allowLoopbackHttp: false))
			{
				StagedUpdate? staged = await svc.CheckAndStageOnceAsync(default);
				if (staged is null || staged.Manifest.VersionText != "1.0.1")
					throw new Exception("Fallback mirror update failed.");
				if (messages.Count < 3 || !messages[^3].Contains("100%") || !messages[^2].Contains("校验")
					|| !messages[^1].Contains("重启程序"))
					throw new Exception("Expected download, verification and restart status in order.");
				if (!File.Exists(Path.Combine(staged.StageDirectory, ".offlineanswer", "OfflineAnswer.dll")))
					throw new Exception("Staged update missing extracted dll.");
				if (Directory.EnumerateFiles(Path.Combine(runtimeDir, "temp"), "update-*.zip*").Any())
					throw new Exception("Download archive retained after extraction.");
				string unrelated = Directory.CreateDirectory(Path.Combine(runtimeDir, "temp", "unrelated")).FullName;
				Directory.SetLastWriteTimeUtc(unrelated, DateTime.UtcNow.AddHours(-1));
				Directory.SetLastWriteTimeUtc(staged.StageDirectory, DateTime.UtcNow.AddHours(-1));
				UpdateApplier.CleanupStaleTempDirs(runtimeDir);
				if (Directory.Exists(staged.StageDirectory) || !Directory.Exists(unrelated))
					throw new Exception("Staging cleanup did not isolate old update directories.");
				string[] cachedMirrors = UpdateConfig.LoadDynamicMirrors(runtimeDir);
				if (!cachedMirrors.Contains("https://dyn.example.com/"))
					throw new Exception("Dynamic mirrors were not saved after fetching valid manifest.");
			}

			// Scenario B: slow mirror aborts and switches to fast mirror.
			var slowHandler = new MockUpdateHandler((req, _) =>
			{
				string url = req.RequestUri!.AbsoluteUri;
				if (url.EndsWith("update-manifest.json", StringComparison.OrdinalIgnoreCase))
				{
					return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
					{
						Content = new StringContent(manifestJson, Encoding.UTF8, "application/json")
					});
				}
				if (url.StartsWith("https://slow.example.com/", StringComparison.OrdinalIgnoreCase))
				{
					var slowResp = new HttpResponseMessage(HttpStatusCode.OK)
					{
						Content = new StreamContent(new SlowZipStream(goodBytes, delayPerChunkMs: 60, chunkSize: 128))
					};
					slowResp.Content.Headers.ContentType = new MediaTypeHeaderValue("application/zip");
					slowResp.Content.Headers.ContentLength = goodBytes.LongLength;
					return Task.FromResult(slowResp);
				}
				var fastResp = new HttpResponseMessage(HttpStatusCode.OK)
				{
					Content = new ByteArrayContent(goodBytes)
				};
				fastResp.Content.Headers.ContentType = new MediaTypeHeaderValue("application/zip");
				return Task.FromResult(fastResp);
			});

			using (var slowSvc = new AutoUpdateService(
				runtimeDir,
				tempDir,
				_ => { },
				handler: slowHandler,
				repository: "alice/OfflineAnswer",
				mirrorPrefixes: ["https://slow.example.com/", ""],
				currentVersion: new Version(1, 0, 0),
				speedGracePeriod: TimeSpan.FromMilliseconds(150),
				minBytesPerSecond: 1024 * 1024,
				allowLoopbackHttp: false))
			{
				StagedUpdate? staged = await slowSvc.CheckAndStageOnceAsync(default);
				if (staged is null || staged.Manifest.VersionText != "1.0.1")
					throw new Exception("Slow-speed fallback did not complete.");
			}

			// Scenario C: corrupted ZIP on mirror 1 falls back to mirror 2.
			byte[] badBytes = [.. goodBytes];
			badBytes[^1] ^= 0xFF;
			var corruptHandler = new MockUpdateHandler((req, _) =>
			{
				string url = req.RequestUri!.AbsoluteUri;
				if (url.EndsWith("update-manifest.json", StringComparison.OrdinalIgnoreCase))
				{
					return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
					{
						Content = new StringContent(manifestJson, Encoding.UTF8, "application/json")
					});
				}
				byte[] payload = url.StartsWith("https://bad.example.com/", StringComparison.OrdinalIgnoreCase) ? badBytes : goodBytes;
				var resp = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) };
				resp.Content.Headers.ContentType = new MediaTypeHeaderValue("application/zip");
				return Task.FromResult(resp);
			});

			using (var corruptSvc = new AutoUpdateService(
				runtimeDir,
				tempDir,
				_ => { },
				handler: corruptHandler,
				repository: "alice/OfflineAnswer",
				mirrorPrefixes: ["https://bad.example.com/", ""],
				currentVersion: new Version(1, 0, 0),
				allowLoopbackHttp: false))
			{
				StagedUpdate? staged = await corruptSvc.CheckAndStageOnceAsync(default);
				if (staged is null)
					throw new Exception("Corrupt mirror did not fall back to valid mirror.");
			}

			// Scenario D: all mirrors offline -> returns null without throwing.
			var offlineHandler = new MockUpdateHandler((_, _) => throw new HttpRequestException("offline"));
			using (var offlineSvc = new AutoUpdateService(
				runtimeDir,
				tempDir,
				_ => { },
				handler: offlineHandler,
				repository: "alice/OfflineAnswer",
				mirrorPrefixes: ["https://m1.example.com/", ""],
				currentVersion: new Version(1, 0, 0),
				allowLoopbackHttp: false))
			{
				if (await offlineSvc.CheckAndStageOnceAsync(default) is not null)
					throw new Exception("Offline update check must return null.");
			}

			// Scenario E: previously failed version is skipped, newer version accepted.
			UpdateStateStore.RecordFailure(runtimeDir, "1.0.1", "1.0.0");
			using (var skipSvc = new AutoUpdateService(
				runtimeDir,
				tempDir,
				_ => { },
				handler: fallbackHandler,
				repository: "alice/OfflineAnswer",
				mirrorPrefixes: [""],
				currentVersion: new Version(1, 0, 0),
				allowLoopbackHttp: false))
			{
				if (await skipSvc.CheckAndStageOnceAsync(default) is not null)
					throw new Exception("Previously failed version 1.0.1 should have been skipped.");
			}
		}
		finally
		{
			DeleteTempDir(tempDir);
		}
	}

	private static void TestSwapAndRollback()
	{
		string tempDir = CreateTempDir();
		try
		{
			string target = Path.Combine(tempDir, "target");
			string targetRuntime = Path.Combine(target, ".offlineanswer");
			Directory.CreateDirectory(Path.Combine(targetRuntime, "model"));
			Directory.CreateDirectory(Path.Combine(targetRuntime, "engine-13045"));
			Directory.CreateDirectory(Path.Combine(targetRuntime, "library-cache"));
			Directory.CreateDirectory(Path.Combine(targetRuntime, "knowledge"));
			Directory.CreateDirectory(Path.Combine(target, "library"));

			File.WriteAllText(Path.Combine(target, "OfflineAnswer.exe"), "launcher-v1", Utf8NoBom);
			File.WriteAllText(Path.Combine(target, "config.json"), "{\"answer_hotkey\":\"Ctrl+L\"}", Utf8NoBom);
			File.WriteAllText(Path.Combine(target, "library", "notes.md"), "user-notes", Utf8NoBom);
			File.WriteAllText(Path.Combine(targetRuntime, "OfflineAnswer.exe"), "rt-exe-v1", Utf8NoBom);
			File.WriteAllText(Path.Combine(targetRuntime, "OfflineAnswer.dll"), "rt-dll-v1", Utf8NoBom);
			File.WriteAllText(Path.Combine(targetRuntime, "obsolete.dll"), "old-only", Utf8NoBom);
			File.WriteAllText(Path.Combine(targetRuntime, RuntimeProfileStore.FileName), "profile-v1", Utf8NoBom);
			File.WriteAllText(Path.Combine(targetRuntime, "model", "Qwen.gguf"), "model-bytes", Utf8NoBom);
			File.WriteAllText(Path.Combine(targetRuntime, "engine-13045", "llama-server.exe"), "engine-bytes", Utf8NoBom);
			File.WriteAllText(Path.Combine(targetRuntime, "library-cache", "idx.bin"), "cache-bytes", Utf8NoBom);
			File.WriteAllText(Path.Combine(targetRuntime, "knowledge", "k.json"), "k-v1", Utf8NoBom);
			File.WriteAllText(Path.Combine(targetRuntime, "使用说明.md"), "readme-v1", Utf8NoBom);
			File.WriteAllText(Path.Combine(targetRuntime, UpdateStateStore.FileName), "{\"phase\":\"applying\"}", Utf8NoBom);

			string stage = Path.Combine(targetRuntime, "temp", "OfflineAnswer-Update-Stage-test");
			string stageRuntime = Path.Combine(stage, ".offlineanswer");
			Directory.CreateDirectory(Path.Combine(stageRuntime, "knowledge"));
			File.WriteAllText(Path.Combine(stage, "OfflineAnswer.exe"), "launcher-v2", Utf8NoBom);
			File.WriteAllText(Path.Combine(stageRuntime, "OfflineAnswer.exe"), "rt-exe-v2", Utf8NoBom);
			File.WriteAllText(Path.Combine(stageRuntime, "OfflineAnswer.dll"), "rt-dll-v2", Utf8NoBom);
			File.WriteAllText(Path.Combine(stageRuntime, "new-feature.dll"), "new-only", Utf8NoBom);
			File.WriteAllText(Path.Combine(stageRuntime, "knowledge", "k.json"), "k-v2", Utf8NoBom);
			File.WriteAllText(Path.Combine(stageRuntime, "使用说明.md"), "readme-v2", Utf8NoBom);

			if (!UpdateApplier.SwapFiles(target, stage, out string rollbackDir, out string? error))
				throw new Exception($"SwapFiles failed: {error}");

			// Updated files must reflect v2 and obsolete.dll must be removed.
			if (File.ReadAllText(Path.Combine(target, "OfflineAnswer.exe")) != "launcher-v2"
				|| File.ReadAllText(Path.Combine(targetRuntime, "OfflineAnswer.dll")) != "rt-dll-v2"
				|| File.ReadAllText(Path.Combine(targetRuntime, "knowledge", "k.json")) != "k-v2"
				|| File.ReadAllText(Path.Combine(targetRuntime, "使用说明.md")) != "readme-v2"
				|| !File.Exists(Path.Combine(targetRuntime, "new-feature.dll"))
				|| File.Exists(Path.Combine(targetRuntime, "obsolete.dll")))
			{
				throw new Exception("SwapFiles did not update target files cleanly.");
			}

			// Preserved user/runtime data must stay byte-for-byte untouched.
			if (File.ReadAllText(Path.Combine(targetRuntime, RuntimeProfileStore.FileName)) != "profile-v1")
				throw new Exception("Update removed the local performance profile.");
			if (File.ReadAllText(Path.Combine(target, "config.json")) != "{\"answer_hotkey\":\"Ctrl+L\"}"
				|| File.ReadAllText(Path.Combine(target, "library", "notes.md")) != "user-notes"
				|| File.ReadAllText(Path.Combine(targetRuntime, "model", "Qwen.gguf")) != "model-bytes"
				|| File.ReadAllText(Path.Combine(targetRuntime, "engine-13045", "llama-server.exe")) != "engine-bytes"
				|| File.ReadAllText(Path.Combine(targetRuntime, "library-cache", "idx.bin")) != "cache-bytes"
				|| File.ReadAllText(Path.Combine(targetRuntime, UpdateStateStore.FileName)) != "{\"phase\":\"applying\"}")
			{
				throw new Exception("SwapFiles modified protected user or model data!");
			}

			// Rollback must restore v1 files & obsolete.dll, remove new-feature.dll, and keep user data intact.
			using (File.Open(Path.Combine(targetRuntime, "OfflineAnswer.dll"), FileMode.Open, FileAccess.Read, FileShare.None))
			{
				if (UpdateApplier.RestoreRollback(target, rollbackDir) ||
					!File.Exists(Path.Combine(rollbackDir, ".offlineanswer", "OfflineAnswer.dll")))
					throw new Exception("Failed restore did not retain the snapshot.");
			}
			if (!UpdateApplier.RestoreRollback(target, rollbackDir))
				throw new Exception("Could not restore after releasing the locked file.");
			if (File.ReadAllText(Path.Combine(target, "OfflineAnswer.exe")) != "launcher-v1"
				|| File.ReadAllText(Path.Combine(targetRuntime, "OfflineAnswer.dll")) != "rt-dll-v1"
				|| File.ReadAllText(Path.Combine(targetRuntime, "knowledge", "k.json")) != "k-v1"
				|| File.ReadAllText(Path.Combine(targetRuntime, "使用说明.md")) != "readme-v1"
				|| !File.Exists(Path.Combine(targetRuntime, "obsolete.dll"))
				|| File.Exists(Path.Combine(targetRuntime, "new-feature.dll"))
				|| File.ReadAllText(Path.Combine(targetRuntime, "model", "Qwen.gguf")) != "model-bytes"
				|| File.ReadAllText(Path.Combine(target, "config.json")) != "{\"answer_hotkey\":\"Ctrl+L\"}")
			{
				throw new Exception("RestoreRollback did not restore v1 cleanly.");
			}
			if (Directory.Exists(rollbackDir))
				throw new Exception("Restored snapshot retained after rollback.");

			if (!UpdateApplier.SwapFiles(target, stage, out rollbackDir, out error))
				throw new Exception($"Second swap failed: {error}");
			UpdateApplier.DiscardRollback(target);
			if (Directory.Exists(rollbackDir) ||
				File.ReadAllText(Path.Combine(targetRuntime, "OfflineAnswer.dll")) != "rt-dll-v2" ||
				File.ReadAllText(Path.Combine(targetRuntime, "model", "Qwen.gguf")) != "model-bytes")
				throw new Exception("Snapshot cleanup failed or modified the installed runtime.");
		}
		finally
		{
			DeleteTempDir(tempDir);
		}
	}

	private static UpdateManifest BuildManifestForZip(string version, string asset, string zipPath)
	{
		var info = new FileInfo(zipPath);
		string sha = UpdatePackageVerifier.ComputeSha256Hex(zipPath);
		return new UpdateManifest(
			version,
			new Version(1, 0, 1),
			asset,
			$"https://github.com/alice/OfflineAnswer/releases/download/v{version}/{asset}",
			sha,
			info.Length,
			IncludesEngine: false,
			MinVersion: null,
			Mirrors: [],
			Notes: null,
			Signature: null);
	}

	private static byte[] PadBytes(string label, int length)
	{
		byte[] bytes = Encoding.UTF8.GetBytes(label);
		if (bytes.Length >= length)
			return bytes;
		byte[] padded = new byte[length];
		bytes.CopyTo(padded, 0);
		return padded;
	}

	private static void CreateTestZip(string zipPath, Dictionary<string, byte[]> entries)
	{
		if (File.Exists(zipPath))
			File.Delete(zipPath);
		using ZipArchive archive = ZipFile.Open(zipPath, ZipArchiveMode.Create);
		foreach (var (name, content) in entries)
		{
			ZipArchiveEntry entry = archive.CreateEntry(name, CompressionLevel.NoCompression);
			using Stream stream = entry.Open();
			stream.Write(content, 0, content.Length);
		}
	}

	private static string CreateTempDir()
	{
		string dir = Path.Combine(Path.GetTempPath(), $"OfflineAnswer-UpdateTest-{Guid.NewGuid():N}");
		Directory.CreateDirectory(dir);
		return dir;
	}

	private static void DeleteTempDir(string dir)
	{
		try
		{
			if (Directory.Exists(dir))
				Directory.Delete(dir, recursive: true);
		}
		catch { }
	}

	private sealed class MockUpdateHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder)
		: HttpMessageHandler
	{
		protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
			responder(request, cancellationToken);
	}

	private sealed class SlowZipStream(byte[] data, int delayPerChunkMs, int chunkSize) : Stream
	{
		private int position;

		public override bool CanRead => true;
		public override bool CanSeek => false;
		public override bool CanWrite => false;
		public override long Length => data.Length;
		public override long Position { get => position; set => throw new NotSupportedException(); }

		public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
		{
			if (position >= data.Length)
				return 0;
			await Task.Delay(delayPerChunkMs, cancellationToken).ConfigureAwait(false);
			int count = Math.Min(chunkSize, Math.Min(buffer.Length, data.Length - position));
			data.AsMemory(position, count).CopyTo(buffer);
			position += count;
			return count;
		}

		public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
		public override void Flush() { }
		public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
		public override void SetLength(long value) => throw new NotSupportedException();
		public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
	}
}
