using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using OfflineAnswer;

internal static class ModelManagerTests
{
	internal static async Task RunAsync()
	{
		TestCatalogSpecsAndMirrors();
		TestInstallStatusAndHeader();
		await TestFreshInstallAndCatalogEventAsync();
		await TestMirrorFallbackAndCorruptHashAsync();
		await TestRangeResumeAnd200FallbackAsync();
		await TestSlowSpeedSwitchWithResumeAsync();
		await TestCancelPreservesPartFileAsync();
		await TestDiskSpaceGuardAsync();
		await TestLockSafeUninstallAndPathSafetyAsync();
		Console.WriteLine("Model manager tests passed: catalog/mirrors, GGUF detection, fresh install, fallback, Range resume, slow-speed switch, cancel/resume, disk guard, and lock-safe uninstall.");
	}

	private static void TestCatalogSpecsAndMirrors()
	{
		var spec2b = ModelCatalog.FindByModelFile(AppSettings.SmallModel)
			?? throw new Exception("Missing built-in 2B spec.");
		var spec4b = ModelCatalog.FindByModelFile(AppSettings.DefaultModel)
			?? throw new Exception("Missing built-in 4B spec.");

		if (spec2b.Weights.ExpectedBytes != 1280835840L || spec2b.VisionProjector?.RemoteFileName != "mmproj-F16.gguf")
			throw new Exception("Unexpected 2B spec metadata.");
		if (spec4b.Weights.ExpectedBytes != 2740937888L || spec4b.VisionProjector?.RemoteFileName != "mmproj-F16.gguf")
			throw new Exception("Unexpected 4B spec metadata.");
		if (spec2b.Weights.ExpectedSha256.Length != 64 || spec4b.Weights.ExpectedSha256.Length != 64)
			throw new Exception("Invalid SHA-256 length in built-in catalog.");

		var urls = ModelCatalog.BuildArtifactUrls(spec4b, spec4b.VisionProjector!);
		if (urls.Length < 3
			|| urls[0].MirrorName != "ModelScope"
			|| urls[1].MirrorName != "HF-Mirror"
			|| urls[2].MirrorName != "HuggingFace"
			|| !urls[0].Url.Contains("modelscope.cn/models/unsloth/Qwen3.5-4B-GGUF/resolve/master/mmproj-F16.gguf", StringComparison.Ordinal)
			|| !urls[1].Url.Contains("hf-mirror.com/unsloth/Qwen3.5-4B-GGUF/resolve/main/mmproj-F16.gguf", StringComparison.Ordinal))
		{
			throw new Exception($"Unexpected mirror URL list: {string.Join(" | ", urls.Select(u => $"{u.MirrorName}:{u.Url}"))}");
		}

		// Remote plaintext HTTP mirror must be rejected, loopback template allowed.
		var filtered = ModelCatalog.BuildArtifactUrls(
			spec2b,
			spec2b.Weights,
			[
				new("BadHttp", "http://evil.example.com/{repo}/{file}"),
				new("Local", "http://127.0.0.1:9001/{repo}/{file}")
			],
			allowLoopbackHttp: false);
		if (filtered.Length != 1 || filtered[0].MirrorName != "Local")
			throw new Exception($"Mirror URL security filter failed: {filtered.Length}");
	}

	private static void TestInstallStatusAndHeader()
	{
		string tempDir = CreateTempDir();
		try
		{
			string modelDir = Path.Combine(tempDir, "model");
			Directory.CreateDirectory(modelDir);

			byte[] weightsData = MakeGgufPayload(4096, 1);
			byte[] visionData = MakeGgufPayload(2048, 2);
			var spec = MakeSpec("test-model.gguf", "test-mmproj.gguf", weightsData, visionData);

			var empty = ModelCatalog.GetInstallStatus(tempDir, spec.ModelFile, spec);
			if (empty.WeightsInstalled || empty.VisionInstalled || empty.HasPartialDownload)
				throw new Exception("Expected empty status.");

			// Partial file detection.
			File.WriteAllBytes(Path.Combine(modelDir, spec.Weights.LocalFileName + ".part"), weightsData[..1024]);
			var partial = ModelCatalog.GetInstallStatus(tempDir, spec.ModelFile, spec);
			if (partial.WeightsInstalled || !partial.HasPartialDownload || partial.PartialBytes != 1024)
				throw new Exception($"Unexpected partial status: {partial}");

			// Non-GGUF file must NOT count as installed.
			File.WriteAllBytes(Path.Combine(modelDir, spec.Weights.LocalFileName), Encoding.ASCII.GetBytes("<html>not a gguf</html>"));
			if (ModelCatalog.GetInstallStatus(tempDir, spec.ModelFile, spec).WeightsInstalled)
				throw new Exception("Corrupt non-GGUF file was falsely detected as installed.");

			// Valid GGUF files (Scheme B).
			File.WriteAllBytes(Path.Combine(modelDir, spec.Weights.LocalFileName), weightsData);
			File.WriteAllBytes(Path.Combine(modelDir, spec.VisionProjector!.LocalFileName), visionData);
			var full = ModelCatalog.GetInstallStatus(tempDir, spec.ModelFile, spec);
			if (!full.WeightsInstalled || !full.VisionInstalled || full.InstalledBytes != weightsData.Length + visionData.Length)
				throw new Exception($"Unexpected full status: {full}");
		}
		finally
		{
			DeleteTempDir(tempDir);
		}
	}

	private static async Task TestFreshInstallAndCatalogEventAsync()
	{
		string tempDir = CreateTempDir();
		try
		{
			byte[] weightsData = MakeGgufPayload(8192, 10);
			byte[] visionData = MakeGgufPayload(4096, 20);
			var spec = MakeSpec("m-fresh.gguf", "m-fresh-mmproj.gguf", weightsData, visionData);

			var handler = new MockModelHandler((req, _) =>
			{
				byte[] payload = req.RequestUri!.AbsolutePath.EndsWith("mmproj-F16.gguf", StringComparison.Ordinal)
					? visionData
					: weightsData;
				var resp = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) };
				resp.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
				resp.Content.Headers.ContentLength = payload.LongLength;
				return Task.FromResult(resp);
			});

			int catalogEvents = 0;
			using var manager = new ModelManager(
				tempDir,
				handler: handler,
				catalog: [spec],
				mirrors: [new("MockA", "https://mock-a.example.com/{repo}/{file}")],
				availableFreeSpaceProvider: _ => 1024L * 1024 * 1024,
				diskSafetyMarginBytes: 1024);
			manager.CatalogChanged += () => catalogEvents++;

			bool ok = await manager.InstallModelAsync(spec.ModelFile);
			if (!ok || catalogEvents != 1)
				throw new Exception($"Fresh install failed: ok={ok}, catalogEvents={catalogEvents}");

			string modelDir = Path.Combine(tempDir, "model");
			if (!File.ReadAllBytes(Path.Combine(modelDir, spec.Weights.LocalFileName)).SequenceEqual(weightsData)
				|| !File.ReadAllBytes(Path.Combine(modelDir, spec.VisionProjector!.LocalFileName)).SequenceEqual(visionData)
				|| Directory.GetFiles(modelDir, "*.part").Length != 0)
			{
				throw new Exception("Fresh install file contents or cleanup mismatch.");
			}
		}
		finally
		{
			DeleteTempDir(tempDir);
		}
	}

	private static async Task TestMirrorFallbackAndCorruptHashAsync()
	{
		string tempDir = CreateTempDir();
		try
		{
			byte[] weightsData = MakeGgufPayload(4096, 30);
			byte[] corruptData = [.. weightsData];
			corruptData[^1] ^= 0xAA;
			var spec = MakeSpec("m-fallback.gguf", null, weightsData, null);

			var handler = new MockModelHandler((req, _) =>
			{
				string host = req.RequestUri!.Host;
				if (host == "m1.example.com")
					return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
				if (host == "m2.example.com")
					return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<html>login</html>", Encoding.UTF8, "text/html") });
				if (host == "m3.example.com")
				{
					var bad = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(corruptData) };
					bad.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
					bad.Content.Headers.ContentLength = corruptData.LongLength;
					return Task.FromResult(bad);
				}
				var good = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(weightsData) };
				good.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
				good.Content.Headers.ContentLength = weightsData.LongLength;
				return Task.FromResult(good);
			});

			using var manager = new ModelManager(
				tempDir,
				handler: handler,
				catalog: [spec],
				mirrors:
				[
					new("M1", "https://m1.example.com/{repo}/{file}"),
					new("M2", "https://m2.example.com/{repo}/{file}"),
					new("M3", "https://m3.example.com/{repo}/{file}"),
					new("M4", "https://m4.example.com/{repo}/{file}")
				],
				availableFreeSpaceProvider: _ => 1024L * 1024 * 1024,
				diskSafetyMarginBytes: 1024);

			if (!await manager.InstallModelAsync(spec.ModelFile))
				throw new Exception("Mirror fallback install failed.");
			if (!File.ReadAllBytes(Path.Combine(tempDir, "model", spec.Weights.LocalFileName)).SequenceEqual(weightsData))
				throw new Exception("Fallback installed wrong bytes.");
		}
		finally
		{
			DeleteTempDir(tempDir);
		}
	}

	private static async Task TestRangeResumeAnd200FallbackAsync()
	{
		string tempDir = CreateTempDir();
		try
		{
			string modelDir = Path.Combine(tempDir, "model");
			Directory.CreateDirectory(modelDir);

			byte[] weightsData = MakeGgufPayload(8192, 40);
			var spec = MakeSpec("m-resume.gguf", null, weightsData, null);
			string partPath = Path.Combine(modelDir, spec.Weights.LocalFileName + ".part");
			File.WriteAllBytes(partPath, weightsData[..3000]);

			long? seenRangeFrom = null;
			var handler206 = new MockModelHandler((req, _) =>
			{
				seenRangeFrom = req.Headers.Range?.Ranges.FirstOrDefault()?.From;
				int offset = (int)(seenRangeFrom ?? 0);
				byte[] slice = weightsData[offset..];
				var resp = new HttpResponseMessage(offset > 0 ? HttpStatusCode.PartialContent : HttpStatusCode.OK)
				{
					Content = new ByteArrayContent(slice)
				};
				resp.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
				resp.Content.Headers.ContentLength = slice.LongLength;
				if (offset > 0)
					resp.Content.Headers.ContentRange = new ContentRangeHeaderValue(offset, weightsData.Length - 1, weightsData.Length);
				return Task.FromResult(resp);
			});

			using (var manager = new ModelManager(
				tempDir,
				handler: handler206,
				catalog: [spec],
				mirrors: [new("ResumeMirror", "https://resume.example.com/{repo}/{file}")],
				availableFreeSpaceProvider: _ => 1024L * 1024 * 1024,
				diskSafetyMarginBytes: 1024))
			{
				if (!await manager.InstallModelAsync(spec.ModelFile))
					throw new Exception("HTTP 206 resume install failed.");
				if (seenRangeFrom != 3000)
					throw new Exception($"Expected Range: bytes=3000-, got {seenRangeFrom}");
				if (!File.ReadAllBytes(Path.Combine(modelDir, spec.Weights.LocalFileName)).SequenceEqual(weightsData))
					throw new Exception("Resumed file bytes mismatch.");
			}

			// Server ignoring Range (returns 200 OK with full content).
			var spec2 = MakeSpec("m-200reset.gguf", null, weightsData, null);
			File.WriteAllBytes(Path.Combine(modelDir, spec2.Weights.LocalFileName + ".part"), weightsData[..2048]);
			var handler200 = new MockModelHandler((_, _) =>
			{
				var resp = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(weightsData) };
				resp.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
				resp.Content.Headers.ContentLength = weightsData.LongLength;
				return Task.FromResult(resp);
			});

			using (var manager200 = new ModelManager(
				tempDir,
				handler: handler200,
				catalog: [spec2],
				mirrors: [new("NoRangeMirror", "https://norange.example.com/{repo}/{file}")],
				availableFreeSpaceProvider: _ => 1024L * 1024 * 1024,
				diskSafetyMarginBytes: 1024))
			{
				if (!await manager200.InstallModelAsync(spec2.ModelFile))
					throw new Exception("HTTP 200 fallback when Range ignored failed.");
				if (!File.ReadAllBytes(Path.Combine(modelDir, spec2.Weights.LocalFileName)).SequenceEqual(weightsData))
					throw new Exception("HTTP 200 fallback wrote corrupted bytes.");
			}
		}
		finally
		{
			DeleteTempDir(tempDir);
		}
	}

	private static async Task TestSlowSpeedSwitchWithResumeAsync()
	{
		string tempDir = CreateTempDir();
		try
		{
			byte[] weightsData = MakeGgufPayload(8192, 50);
			var spec = MakeSpec("m-slow.gguf", null, weightsData, null);
			long fastMirrorRangeFrom = -1;

			var handler = new MockModelHandler((req, _) =>
			{
				if (req.RequestUri!.Host == "slow.example.com")
				{
					var slow = new HttpResponseMessage(HttpStatusCode.OK)
					{
						Content = new StreamContent(new ThrottledStream(weightsData, chunkSize: 128, delayMs: 60))
					};
					slow.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
					slow.Content.Headers.ContentLength = weightsData.LongLength;
					return Task.FromResult(slow);
				}

				long offset = req.Headers.Range?.Ranges.FirstOrDefault()?.From ?? 0;
				fastMirrorRangeFrom = offset;
				byte[] slice = weightsData[(int)offset..];
				var fast = new HttpResponseMessage(offset > 0 ? HttpStatusCode.PartialContent : HttpStatusCode.OK)
				{
					Content = new ByteArrayContent(slice)
				};
				fast.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
				fast.Content.Headers.ContentLength = slice.LongLength;
				if (offset > 0)
					fast.Content.Headers.ContentRange = new ContentRangeHeaderValue(offset, weightsData.Length - 1, weightsData.Length);
				return Task.FromResult(fast);
			});

			using var manager = new ModelManager(
				tempDir,
				handler: handler,
				catalog: [spec],
				mirrors:
				[
					new("Slow", "https://slow.example.com/{repo}/{file}"),
					new("Fast", "https://fast.example.com/{repo}/{file}")
				],
				availableFreeSpaceProvider: _ => 1024L * 1024 * 1024,
				speedGracePeriod: TimeSpan.FromMilliseconds(150),
				minBytesPerSecond: 1024 * 1024,
				diskSafetyMarginBytes: 1024);

			if (!await manager.InstallModelAsync(spec.ModelFile))
				throw new Exception("Slow-speed mirror switch failed.");
			if (fastMirrorRangeFrom <= 0)
				throw new Exception($"Expected fast mirror to resume from partial offset > 0, got {fastMirrorRangeFrom}");
			if (!File.ReadAllBytes(Path.Combine(tempDir, "model", spec.Weights.LocalFileName)).SequenceEqual(weightsData))
				throw new Exception("Slow-speed resumed file mismatch.");
		}
		finally
		{
			DeleteTempDir(tempDir);
		}
	}

	private static async Task TestCancelPreservesPartFileAsync()
	{
		string tempDir = CreateTempDir();
		try
		{
			byte[] weightsData = MakeGgufPayload(8192, 60);
			var spec = MakeSpec("m-cancel.gguf", null, weightsData, null);
			var firstChunkWritten = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

			var handler = new MockModelHandler((_, _) =>
			{
				var slow = new HttpResponseMessage(HttpStatusCode.OK)
				{
					Content = new StreamContent(new ThrottledStream(weightsData, chunkSize: 1024, delayMs: 80))
				};
				slow.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
				slow.Content.Headers.ContentLength = weightsData.LongLength;
				return Task.FromResult(slow);
			});

			using var manager = new ModelManager(
				tempDir,
				handler: handler,
				catalog: [spec],
				mirrors: [new("SlowCancel", "https://cancel.example.com/{repo}/{file}")],
				availableFreeSpaceProvider: _ => 1024L * 1024 * 1024,
				diskSafetyMarginBytes: 1024);
			manager.StateChanged += s =>
			{
				if (s.Phase == ModelTransferPhase.Downloading && s.DownloadedBytes > 0)
					firstChunkWritten.TrySetResult();
			};

			Task<bool> installTask = manager.InstallModelAsync(spec.ModelFile);
			await firstChunkWritten.Task.WaitAsync(TimeSpan.FromSeconds(5));
			manager.CancelDownload(spec.ModelFile);

			bool result = await installTask;
			if (result)
				throw new Exception("Cancelled install should return false.");

			string modelDir = Path.Combine(tempDir, "model");
			if (File.Exists(Path.Combine(modelDir, spec.Weights.LocalFileName)))
				throw new Exception("Cancelled install must not commit final file.");
			if (!File.Exists(Path.Combine(modelDir, spec.Weights.LocalFileName + ".part")))
				throw new Exception("Cancelled install must preserve .part file for resume.");
		}
		finally
		{
			DeleteTempDir(tempDir);
		}
	}

	private static async Task TestDiskSpaceGuardAsync()
	{
		string tempDir = CreateTempDir();
		try
		{
			byte[] weightsData = MakeGgufPayload(8192, 70);
			var spec = MakeSpec("m-disk.gguf", null, weightsData, null);
			int httpCalls = 0;

			var handler = new MockModelHandler((_, _) =>
			{
				httpCalls++;
				throw new Exception("HTTP request must not be issued when disk space is insufficient.");
			});

			using var manager = new ModelManager(
				tempDir,
				handler: handler,
				catalog: [spec],
				mirrors: [new("Mock", "https://mock.example.com/{repo}/{file}")],
				availableFreeSpaceProvider: _ => 1024,
				diskSafetyMarginBytes: 4096);

			if (await manager.InstallModelAsync(spec.ModelFile))
				throw new Exception("Install should fail on low disk space.");
			if (httpCalls != 0)
				throw new Exception("HTTP request ran despite low disk space.");
			var state = manager.GetTransferState(spec.ModelFile);
			if (state?.Phase != ModelTransferPhase.Failed || state.ErrorMessage?.Contains("磁盘空间不足") != true)
				throw new Exception($"Unexpected low-disk error state: {state}");
		}
		finally
		{
			DeleteTempDir(tempDir);
		}
	}

	private static async Task TestLockSafeUninstallAndPathSafetyAsync()
	{
		string tempDir = CreateTempDir();
		try
		{
			string modelDir = Path.Combine(tempDir, "model");
			Directory.CreateDirectory(modelDir);

			byte[] weightsData = MakeGgufPayload(4096, 80);
			byte[] visionData = MakeGgufPayload(2048, 81);
			byte[] otherData = MakeGgufPayload(2048, 82);
			var spec = MakeSpec("m-del.gguf", "m-del-mmproj.gguf", weightsData, visionData);

			string weightsPath = Path.Combine(modelDir, spec.Weights.LocalFileName);
			string visionPath = Path.Combine(modelDir, spec.VisionProjector!.LocalFileName);
			string partPath = weightsPath + ".part";
			string otherPath = Path.Combine(modelDir, "keep-other.gguf");
			string outsidePath = Path.Combine(tempDir, "outside-secret.gguf");

			File.WriteAllBytes(weightsPath, weightsData);
			File.WriteAllBytes(visionPath, visionData);
			File.WriteAllBytes(partPath, weightsData[..100]);
			File.WriteAllBytes(otherPath, otherData);
			File.WriteAllBytes(outsidePath, otherData);

			// Simulate Windows file lock held by llama-server.exe and released inside callback.
			FileStream? lockedStream = File.Open(weightsPath, FileMode.Open, FileAccess.Read, FileShare.None);
			bool releaseCalled = false;

			using var manager = new ModelManager(tempDir, catalog: [spec]);
			string? err = await manager.UninstallModelAsync(spec.ModelFile, () =>
			{
				releaseCalled = true;
				lockedStream?.Dispose();
				lockedStream = null;
				return Task.CompletedTask;
			});

			if (err is not null || !releaseCalled)
				throw new Exception($"Lock-safe uninstall failed: err={err}, releaseCalled={releaseCalled}");
			if (File.Exists(weightsPath) || File.Exists(visionPath) || File.Exists(partPath))
				throw new Exception("Uninstall left model files behind.");
			if (!File.Exists(otherPath))
				throw new Exception("Uninstall deleted unrelated model file!");

			// Path escape attempt must NOT delete outside file.
			string? escapeErr = await manager.UninstallModelAsync(outsidePath);
			if (escapeErr is not null || !File.Exists(outsidePath))
				throw new Exception("Uninstall must refuse to delete files outside model directory!");
		}
		finally
		{
			DeleteTempDir(tempDir);
		}
	}

	private static ModelPackageSpec MakeSpec(string weightsFile, string? visionFile, byte[] weightsData, byte[]? visionData) =>
		new(
			ModelFile: weightsFile,
			DisplayName: "TestModel",
			RepoId: "test/repo",
			Weights: new(
				LocalFileName: weightsFile,
				RemoteFileName: weightsFile,
				ExpectedBytes: weightsData.LongLength,
				ExpectedSha256: Convert.ToHexString(SHA256.HashData(weightsData)).ToLowerInvariant()),
			VisionProjector: visionFile is not null && visionData is not null
				? new(
					LocalFileName: visionFile,
					RemoteFileName: "mmproj-F16.gguf",
					ExpectedBytes: visionData.LongLength,
					ExpectedSha256: Convert.ToHexString(SHA256.HashData(visionData)).ToLowerInvariant())
				: null);

	private static byte[] MakeGgufPayload(int length, byte seed)
	{
		byte[] bytes = new byte[length];
		bytes[0] = (byte)'G';
		bytes[1] = (byte)'G';
		bytes[2] = (byte)'U';
		bytes[3] = (byte)'F';
		for (int i = 4; i < length; i++)
			bytes[i] = (byte)((i * 31 + seed) & 0xFF);
		return bytes;
	}

	private static string CreateTempDir()
	{
		string dir = Path.Combine(Path.GetTempPath(), $"OfflineAnswer-ModelTest-{Guid.NewGuid():N}");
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

	private sealed class MockModelHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder)
		: HttpMessageHandler
	{
		protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
			responder(request, cancellationToken);
	}

	private sealed class ThrottledStream(byte[] data, int chunkSize, int delayMs) : Stream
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
			int count = Math.Min(chunkSize, Math.Min(buffer.Length, data.Length - position));
			data.AsMemory(position, count).CopyTo(buffer);
			position += count;
			if (delayMs > 0)
				await Task.Delay(delayMs, cancellationToken).ConfigureAwait(false);
			return count;
		}

		public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
		public override void Flush() { }
		public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
		public override void SetLength(long value) => throw new NotSupportedException();
		public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
	}
}
