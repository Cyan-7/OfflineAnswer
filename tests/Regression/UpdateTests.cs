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
		TestRuntimeHash();
		TestPackageVerifier();
		TestStateStore();
		if (Win32MessageHost.RetryDelay(1).TotalMilliseconds != 500
			|| Win32MessageHost.RetryDelay(6).TotalSeconds != 2
			|| Win32MessageHost.RetryDelay(1000).TotalSeconds != 10)
			throw new Exception("Tray recovery must keep retrying with a capped delay.");
		await TestAutoUpdateServiceAsync();
		await TestAppOnlyUpdateSelectionAsync();
		TestSwapAndRollback();
		TestAppOnlySwapAndRollback();
		Console.WriteLine("Update tests passed: version, config/mirrors, manifest/signature, runtime hash, zip verifier, state store, fallback/slow-speed download, app-only selection/fallback, and atomic swap/rollback.");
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

		// app_package valid signature accepted; tampered/wrong-key app_package discarded while full manifest still passes.
		string appSha = new('c', 64);
		string rtHash = new('d', 64);
		long appSize = 1536;
		string appPayload = UpdateManifest.BuildAppSigningPayload("1.0.1", "OfflineAnswer-App-v1.0.1.zip", appSha, appSize, rtHash);
		string appSig = Convert.ToBase64String(ecdsa.SignData(Encoding.UTF8.GetBytes(appPayload), HashAlgorithmName.SHA256));

		string manifestWithAppJson = JsonSerializer.Serialize(new
		{
			version = "v1.0.1",
			asset = "OfflineAnswer-Update-v1.0.1.zip",
			url = "https://github.com/alice/OfflineAnswer/releases/download/v1.0.1/OfflineAnswer-Update-v1.0.1.zip",
			sha256 = sha,
			size,
			includes_engine = false,
			signature = sig,
			app_package = new
			{
				asset = "OfflineAnswer-App-v1.0.1.zip",
				url = "https://github.com/alice/OfflineAnswer/releases/download/v1.0.1/OfflineAnswer-App-v1.0.1.zip",
				sha256 = appSha.ToUpperInvariant(),
				size = appSize,
				runtime_hash = rtHash.ToUpperInvariant(),
				signature = appSig
			}
		});
		if (!UpdateManifest.TryParse(manifestWithAppJson, false, pubPem, out var parsedWithApp, out string? appErr)
			|| parsedWithApp?.AppPackage is null
			|| parsedWithApp.AppPackage.Sha256 != appSha
			|| parsedWithApp.AppPackage.RuntimeHash != rtHash)
		{
			throw new Exception($"Valid app_package signature rejected: {appErr}");
		}

		string tamperedAppJson = manifestWithAppJson.Replace(appSha.ToUpperInvariant(), new string('e', 64), StringComparison.Ordinal);
		if (!UpdateManifest.TryParse(tamperedAppJson, false, pubPem, out var parsedTamperedApp, out _)
			|| parsedTamperedApp is null
			|| parsedTamperedApp.AppPackage is not null)
		{
			throw new Exception("Tampered app_package should be discarded while keeping valid full manifest.");
		}
	}

	private static void TestRuntimeHash()
	{
		string tempDir = CreateTempDir();
		try
		{
			string runtimeDir = Path.Combine(tempDir, ".offlineanswer");
			Directory.CreateDirectory(Path.Combine(runtimeDir, "sub"));
			Directory.CreateDirectory(Path.Combine(runtimeDir, "model"));
			Directory.CreateDirectory(Path.Combine(runtimeDir, "knowledge"));
			Directory.CreateDirectory(Path.Combine(runtimeDir, "engine-13045"));

			if (UpdatePackageVerifier.ComputeRuntimeHash(runtimeDir) is not null)
				throw new Exception("Empty runtime dir should return null hash.");

			File.WriteAllText(Path.Combine(runtimeDir, "coreclr.dll"), "coreclr-v1", Utf8NoBom);
			File.WriteAllText(Path.Combine(runtimeDir, "sub", "Avalonia.Base.dll"), "avalonia-v1", Utf8NoBom);
			string? baseline = UpdatePackageVerifier.ComputeRuntimeHash(runtimeDir);
			if (string.IsNullOrEmpty(baseline) || baseline.Length != 64)
				throw new Exception($"Invalid baseline runtime hash: '{baseline}'");

			// Mutating app-layer or excluded files/dirs must NOT change runtime_hash.
			File.WriteAllText(Path.Combine(runtimeDir, "OfflineAnswer.dll"), "app-v1", Utf8NoBom);
			File.WriteAllText(Path.Combine(runtimeDir, "OfflineAnswer.exe"), "app-exe-v1", Utf8NoBom);
			File.WriteAllText(Path.Combine(runtimeDir, "build-manifest.json"), "{}", Utf8NoBom);
			File.WriteAllText(Path.Combine(runtimeDir, "使用说明.md"), "readme", Utf8NoBom);
			File.WriteAllText(Path.Combine(runtimeDir, "model", "m.gguf"), "model", Utf8NoBom);
			File.WriteAllText(Path.Combine(runtimeDir, "knowledge", "k.json"), "knowledge", Utf8NoBom);
			File.WriteAllText(Path.Combine(runtimeDir, "engine-13045", "llama-server.exe"), "engine", Utf8NoBom);
			File.WriteAllText(Path.Combine(runtimeDir, UpdateStateStore.FileName), "{}", Utf8NoBom);
			File.WriteAllText(Path.Combine(runtimeDir, LogUploadService.StateFileName), "cursor", Utf8NoBom);
			File.WriteAllText(Path.Combine(runtimeDir, LogUploadConfig.ConfigFileName), "local", Utf8NoBom);
			File.WriteAllText(Path.Combine(runtimeDir, PendingGpuLoadStore.FileName), "pending", Utf8NoBom);

			if (UpdatePackageVerifier.ComputeRuntimeHash(runtimeDir) != baseline)
				throw new Exception("Excluded/app-layer files unexpectedly affected runtime_hash.");

			// Mutating a runtime DLL must change runtime_hash.
			File.WriteAllText(Path.Combine(runtimeDir, "coreclr.dll"), "coreclr-v2", Utf8NoBom);
			if (UpdatePackageVerifier.ComputeRuntimeHash(runtimeDir) == baseline)
				throw new Exception("Changing runtime DLL did not change runtime_hash.");
		}
		finally
		{
			DeleteTempDir(tempDir);
		}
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

	private static async Task TestAppOnlyUpdateSelectionAsync()
	{
		string tempDir = CreateTempDir();
		try
		{
			string runtimeDir = Path.Combine(tempDir, ".offlineanswer");
			Directory.CreateDirectory(runtimeDir);
			File.WriteAllText(Path.Combine(runtimeDir, "coreclr.dll"), "coreclr-stable", Utf8NoBom);
			File.WriteAllText(Path.Combine(runtimeDir, "Avalonia.Base.dll"), "avalonia-stable", Utf8NoBom);
			string localRtHash = UpdatePackageVerifier.ComputeRuntimeHash(runtimeDir)
				?? throw new Exception("Expected non-null local runtime hash.");

			string appZip = Path.Combine(tempDir, "app-v101.zip");
			CreateTestZip(appZip, new()
			{
				["OfflineAnswer.exe"] = PadBytes("launcher-app-101", 1200),
				[".offlineanswer/OfflineAnswer.exe"] = PadBytes("rt-exe-app-101", 1200),
				[".offlineanswer/OfflineAnswer.dll"] = PadBytes("rt-dll-app-101", 1200)
			});
			string fullZip = Path.Combine(tempDir, "full-v101.zip");
			CreateTestZip(fullZip, new()
			{
				["OfflineAnswer.exe"] = PadBytes("launcher-full-101", 1200),
				[".offlineanswer/OfflineAnswer.exe"] = PadBytes("rt-exe-full-101", 1200),
				[".offlineanswer/OfflineAnswer.dll"] = PadBytes("rt-dll-full-101", 1200),
				[".offlineanswer/coreclr.dll"] = PadBytes("coreclr-full-101", 1200)
			});

			byte[] appBytes = await File.ReadAllBytesAsync(appZip);
			byte[] fullBytes = await File.ReadAllBytesAsync(fullZip);
			string appHash = UpdatePackageVerifier.ComputeSha256Hex(appZip);
			string fullHash = UpdatePackageVerifier.ComputeSha256Hex(fullZip);

			string BuildManifestJson(string rtHash, bool includesEngine) => JsonSerializer.Serialize(new
			{
				version = "1.0.1",
				asset = "OfflineAnswer-Update-v1.0.1.zip",
				url = "https://github.com/alice/OfflineAnswer/releases/download/v1.0.1/OfflineAnswer-Update-v1.0.1.zip",
				sha256 = fullHash,
				size = fullBytes.LongLength,
				includes_engine = includesEngine,
				app_package = new
				{
					asset = "OfflineAnswer-App-v1.0.1.zip",
					url = "https://github.com/alice/OfflineAnswer/releases/download/v1.0.1/OfflineAnswer-App-v1.0.1.zip",
					sha256 = appHash,
					size = appBytes.LongLength,
					runtime_hash = rtHash
				}
			});

			// 1) Matching runtime_hash selects app-only package and never downloads full zip.
			var requested = new List<string>();
			string activeManifest = BuildManifestJson(localRtHash, includesEngine: false);
			bool failAppDownload = false;
			var handler = new MockUpdateHandler((req, _) =>
			{
				string url = req.RequestUri!.AbsoluteUri;
				requested.Add(url);
				if (url.EndsWith("update-manifest.json", StringComparison.OrdinalIgnoreCase))
					return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
					{
						Content = new StringContent(activeManifest, Encoding.UTF8, "application/json")
					});
				if (url.Contains("OfflineAnswer-App-", StringComparison.OrdinalIgnoreCase))
				{
					if (failAppDownload)
						return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
					var resp = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(appBytes) };
					resp.Content.Headers.ContentType = new MediaTypeHeaderValue("application/zip");
					return Task.FromResult(resp);
				}
				var fullResp = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(fullBytes) };
				fullResp.Content.Headers.ContentType = new MediaTypeHeaderValue("application/zip");
				return Task.FromResult(fullResp);
			});

			using (var svc = new AutoUpdateService(runtimeDir, tempDir, _ => { }, handler: handler, repository: "alice/OfflineAnswer", mirrorPrefixes: [""], currentVersion: new Version(1, 0, 0), allowLoopbackHttp: false))
			{
				StagedUpdate? staged = await svc.CheckAndStageOnceAsync(default);
				if (staged is null || !staged.IsAppOnly)
					throw new Exception("Expected app-only update when runtime_hash matches.");
				if (requested.Any(u => u.Contains("OfflineAnswer-Update-", StringComparison.OrdinalIgnoreCase)))
					throw new Exception("Full package should not have been requested when app-only succeeded.");
			}

			// 2) Mismatched runtime_hash skips app-only and downloads full package.
			requested.Clear();
			activeManifest = BuildManifestJson(new string('f', 64), includesEngine: false);
			using (var svc = new AutoUpdateService(runtimeDir, tempDir, _ => { }, handler: handler, repository: "alice/OfflineAnswer", mirrorPrefixes: [""], currentVersion: new Version(1, 0, 0), allowLoopbackHttp: false))
			{
				StagedUpdate? staged = await svc.CheckAndStageOnceAsync(default);
				if (staged is null || staged.IsAppOnly)
					throw new Exception("Expected full update when runtime_hash mismatches.");
				if (requested.Any(u => u.Contains("OfflineAnswer-App-", StringComparison.OrdinalIgnoreCase)))
					throw new Exception("App-only package should not have been requested when runtime_hash mismatches.");
			}

			// 3) Failing app-only download falls back to full package.
			requested.Clear();
			failAppDownload = true;
			activeManifest = BuildManifestJson(localRtHash, includesEngine: false);
			using (var svc = new AutoUpdateService(runtimeDir, tempDir, _ => { }, handler: handler, repository: "alice/OfflineAnswer", mirrorPrefixes: [""], currentVersion: new Version(1, 0, 0), allowLoopbackHttp: false))
			{
				StagedUpdate? staged = await svc.CheckAndStageOnceAsync(default);
				if (staged is null || staged.IsAppOnly)
					throw new Exception("Expected fallback to full package when app-only returns 404.");
			}

			// 4) includes_engine == true skips app-only even when runtime_hash matches.
			requested.Clear();
			failAppDownload = false;
			activeManifest = BuildManifestJson(localRtHash, includesEngine: true);
			using (var svc = new AutoUpdateService(runtimeDir, tempDir, _ => { }, handler: handler, repository: "alice/OfflineAnswer", mirrorPrefixes: [""], currentVersion: new Version(1, 0, 0), allowLoopbackHttp: false))
			{
				StagedUpdate? staged = await svc.CheckAndStageOnceAsync(default);
				if (staged is null || staged.IsAppOnly)
					throw new Exception("Expected full update when includes_engine is true.");
				if (requested.Any(u => u.Contains("OfflineAnswer-App-", StringComparison.OrdinalIgnoreCase)))
					throw new Exception("App-only package should be skipped when includes_engine is true.");
			}
		}
		finally
		{
			DeleteTempDir(tempDir);
		}
	}

	private static void TestAppOnlySwapAndRollback()
	{
		string tempDir = CreateTempDir();
		try
		{
			string target = Path.Combine(tempDir, "target");
			string targetRuntime = Path.Combine(target, ".offlineanswer");
			Directory.CreateDirectory(Path.Combine(targetRuntime, "model"));
			Directory.CreateDirectory(Path.Combine(targetRuntime, "temp"));
			Directory.CreateDirectory(Path.Combine(targetRuntime, "knowledge"));

			File.WriteAllText(Path.Combine(target, "OfflineAnswer.exe"), "launcher-v1", Utf8NoBom);
			File.WriteAllText(Path.Combine(target, "config.json"), "{\"k\":1}", Utf8NoBom);
			File.WriteAllText(Path.Combine(targetRuntime, "OfflineAnswer.exe"), "rt-exe-v1", Utf8NoBom);
			File.WriteAllText(Path.Combine(targetRuntime, "OfflineAnswer.dll"), "rt-dll-v1", Utf8NoBom);
			File.WriteAllText(Path.Combine(targetRuntime, "coreclr.dll"), "coreclr-untouched", Utf8NoBom);
			File.WriteAllText(Path.Combine(targetRuntime, "Avalonia.Base.dll"), "avalonia-untouched", Utf8NoBom);
			File.WriteAllText(Path.Combine(targetRuntime, "knowledge", "k.json"), "k-v1", Utf8NoBom);
			File.WriteAllText(Path.Combine(targetRuntime, "model", "Qwen.gguf"), "model-bytes", Utf8NoBom);

			string stage = Path.Combine(targetRuntime, "temp", "OfflineAnswer-Update-Stage-app");
			string stageRuntime = Path.Combine(stage, ".offlineanswer");
			Directory.CreateDirectory(Path.Combine(stageRuntime, "knowledge"));
			File.WriteAllText(Path.Combine(stage, "OfflineAnswer.exe"), "launcher-v2", Utf8NoBom);
			File.WriteAllText(Path.Combine(stageRuntime, "OfflineAnswer.exe"), "rt-exe-v2", Utf8NoBom);
			File.WriteAllText(Path.Combine(stageRuntime, "OfflineAnswer.dll"), "rt-dll-v2", Utf8NoBom);
			File.WriteAllText(Path.Combine(stageRuntime, "app-extra.txt"), "new-app-file", Utf8NoBom);
			File.WriteAllText(Path.Combine(stageRuntime, "knowledge", "k.json"), "k-v2", Utf8NoBom);

			if (!UpdateApplier.SwapFiles(target, stage, out string rollbackDir, out string? error, appOnly: true))
				throw new Exception($"App-only SwapFiles failed: {error}");

			if (File.ReadAllText(Path.Combine(target, "OfflineAnswer.exe")) != "launcher-v2"
				|| File.ReadAllText(Path.Combine(targetRuntime, "OfflineAnswer.dll")) != "rt-dll-v2"
				|| File.ReadAllText(Path.Combine(targetRuntime, "knowledge", "k.json")) != "k-v2"
				|| !File.Exists(Path.Combine(targetRuntime, "app-extra.txt"))
				|| File.ReadAllText(Path.Combine(targetRuntime, "coreclr.dll")) != "coreclr-untouched"
				|| File.ReadAllText(Path.Combine(targetRuntime, "Avalonia.Base.dll")) != "avalonia-untouched"
				|| File.ReadAllText(Path.Combine(targetRuntime, "model", "Qwen.gguf")) != "model-bytes")
			{
				throw new Exception("App-only SwapFiles did not preserve untouched runtime/user files.");
			}

			if (!UpdateApplier.RestoreRollback(target, rollbackDir))
				throw new Exception("App-only RestoreRollback failed.");

			if (File.ReadAllText(Path.Combine(target, "OfflineAnswer.exe")) != "launcher-v1"
				|| File.ReadAllText(Path.Combine(targetRuntime, "OfflineAnswer.dll")) != "rt-dll-v1"
				|| File.ReadAllText(Path.Combine(targetRuntime, "knowledge", "k.json")) != "k-v1"
				|| File.Exists(Path.Combine(targetRuntime, "app-extra.txt"))
				|| File.ReadAllText(Path.Combine(targetRuntime, "coreclr.dll")) != "coreclr-untouched"
				|| File.ReadAllText(Path.Combine(targetRuntime, "Avalonia.Base.dll")) != "avalonia-untouched"
				|| File.ReadAllText(Path.Combine(targetRuntime, "model", "Qwen.gguf")) != "model-bytes")
			{
				throw new Exception("App-only RestoreRollback failed to restore v1 cleanly while preserving runtime DLLs.");
			}

			// Verify CleanupStaleTempDirs cleans stale OfflineAnswer-Update-Helper-* directories.
			string staleHelper = Directory.CreateDirectory(Path.Combine(targetRuntime, "temp", "OfflineAnswer-Update-Helper-1.0.1-test")).FullName;
			Directory.SetLastWriteTimeUtc(staleHelper, DateTime.UtcNow.AddHours(-1));
			UpdateApplier.CleanupStaleTempDirs(targetRuntime);
			if (Directory.Exists(staleHelper))
				throw new Exception("Stale helper directory was not cleaned up.");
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

			string cursor = Path.Combine(targetRuntime, LogUploadService.StateFileName);
			File.WriteAllText(cursor, "cursor");
			string unchanged = Path.Combine(targetRuntime, "same.dll");
			File.WriteAllText(unchanged, "identical");
			File.Copy(unchanged, Path.Combine(stageRuntime, "same.dll"));
			using var locked = File.Open(unchanged, FileMode.Open, FileAccess.Read, FileShare.Read);
			if (!UpdateApplier.SwapFiles(target, stage, out string rollbackDir, out string? error))
				throw new Exception($"SwapFiles failed: {error}");

			if (File.ReadAllText(cursor) != "cursor" || File.Exists(Path.Combine(rollbackDir, ".offlineanswer", "same.dll")))
				throw new Exception("Full update replaced local upload state or backed up identical dependencies.");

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
