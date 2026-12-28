using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;

namespace OfflineAnswer;

internal sealed class AutoUpdateService : IDisposable
{
	private readonly string runtimeDir;
	private readonly string launchDir;
	private readonly Action<StagedUpdate> onUpdateReady;
	private readonly Action<string>? onStatusChanged;
	private readonly HttpClient client;
	private readonly bool ownsClient;
	private readonly string repository;
	private readonly string? overrideManifestUrl;
	private readonly string[]? configuredMirrorPrefixes;
	private readonly string publicKeyPem;
	private readonly Version currentVersion;
	private readonly TimeSpan startupDelay;
	private readonly TimeSpan checkInterval;
	private readonly TimeSpan manifestTimeout;
	private readonly TimeSpan connectTimeout;
	private readonly TimeSpan speedGracePeriod;
	private readonly long minBytesPerSecond;
	private readonly bool allowLoopbackHttp;
	private readonly CancellationTokenSource lifetime = new();

	private Task? loopTask;
	private bool disposed;

	internal AutoUpdateService(
		string runtimeDir,
		string launchDir,
		Action<StagedUpdate> onUpdateReady,
		Action<string>? onStatusChanged = null,
		HttpMessageHandler? handler = null,
		string? repository = null,
		string? overrideManifestUrl = null,
		string[]? mirrorPrefixes = null,
		string? publicKeyPem = null,
		Version? currentVersion = null,
		TimeSpan? startupDelay = null,
		TimeSpan? checkInterval = null,
		TimeSpan? manifestTimeout = null,
		TimeSpan? connectTimeout = null,
		TimeSpan? speedGracePeriod = null,
		long? minBytesPerSecond = null,
		bool? allowLoopbackHttp = null)
	{
		this.runtimeDir = runtimeDir;
		this.launchDir = launchDir;
		this.onUpdateReady = onUpdateReady;
		this.onStatusChanged = onStatusChanged;
		this.repository = repository ?? UpdateConfig.DefaultRepository;
		this.overrideManifestUrl = overrideManifestUrl ?? UpdateConfig.GetOverrideManifestUrl();
		this.configuredMirrorPrefixes = mirrorPrefixes;
		this.publicKeyPem = publicKeyPem ?? UpdateConfig.ManifestPublicKeyPem;
		this.currentVersion = AppVersion.Normalize(currentVersion ?? AppVersion.Current);
		this.startupDelay = startupDelay ?? TimeSpan.FromSeconds(3);
		this.checkInterval = checkInterval ?? TimeSpan.FromHours(6);
		this.manifestTimeout = manifestTimeout ?? TimeSpan.FromSeconds(6);
		this.connectTimeout = connectTimeout ?? TimeSpan.FromSeconds(10);
		this.speedGracePeriod = speedGracePeriod ?? TimeSpan.FromSeconds(5);
		this.minBytesPerSecond = minBytesPerSecond ?? 64 * 1024;
		this.allowLoopbackHttp = allowLoopbackHttp ?? (this.overrideManifestUrl is not null);

		if (handler is not null)
		{
			client = new HttpClient(handler, disposeHandler: false)
			{
				Timeout = Timeout.InfiniteTimeSpan
			};
			ownsClient = true;
		}
		else
		{
			var httpHandler = new SocketsHttpHandler
			{
				PooledConnectionLifetime = TimeSpan.FromMinutes(2),
				AllowAutoRedirect = true,
				MaxAutomaticRedirections = 8,
				AutomaticDecompression = System.Net.DecompressionMethods.GZip | System.Net.DecompressionMethods.Deflate
			};
			client = new HttpClient(httpHandler, disposeHandler: true)
			{
				Timeout = Timeout.InfiniteTimeSpan
			};
			ownsClient = true;
		}

		client.DefaultRequestHeaders.UserAgent.Clear();
		client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("OfflineAnswer", AppVersion.Format(this.currentVersion)));
	}

	internal void Start()
	{
		if (disposed || loopTask is not null)
			return;

		loopTask = Task.Run(() => RunLoopAsync(lifetime.Token));
	}

	private async Task RunLoopAsync(CancellationToken token)
	{
		try
		{
			if (startupDelay > TimeSpan.Zero)
				await Task.Delay(startupDelay, token).ConfigureAwait(false);

			while (!token.IsCancellationRequested)
			{
				StagedUpdate? staged = await CheckAndStageOnceAsync(token).ConfigureAwait(false);
				if (staged is not null && !token.IsCancellationRequested)
				{
					onUpdateReady(staged);
					return;
				}

				await Task.Delay(checkInterval, token).ConfigureAwait(false);
			}
		}
		catch (OperationCanceledException) when (token.IsCancellationRequested)
		{
			// Normal shutdown.
		}
		catch (Exception error)
		{
			AppLog.Failure("background_update_failed", error);
		}
	}

	private string[] GetCombinedMirrorPrefixes()
	{
		if (configuredMirrorPrefixes is not null)
			return configuredMirrorPrefixes;

		string[] dynamicMirrors = UpdateConfig.LoadDynamicMirrors(runtimeDir);
		if (dynamicMirrors.Length == 0)
			return UpdateConfig.DefaultMirrorPrefixes;

		return [.. dynamicMirrors, .. UpdateConfig.DefaultMirrorPrefixes];
	}

	internal async Task<UpdateManifest?> FetchManifestAsync(CancellationToken token)
	{
		string canonicalUrl = overrideManifestUrl ?? UpdateConfig.GetCanonicalManifestUrl(repository);
		string[] candidates = UpdateConfig.BuildCandidateUrls(canonicalUrl, GetCombinedMirrorPrefixes(), allowLoopbackHttp);
		if (candidates.Length == 0)
			return null;

		foreach (string candidateUrl in candidates)
		{
			token.ThrowIfCancellationRequested();
			using var perRequestCts = CancellationTokenSource.CreateLinkedTokenSource(token);
			perRequestCts.CancelAfter(manifestTimeout);

			try
			{
				using var request = new HttpRequestMessage(HttpMethod.Get, candidateUrl);
				request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

				using HttpResponseMessage response = await client
					.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, perRequestCts.Token)
					.ConfigureAwait(false);

				if (!response.IsSuccessStatusCode)
					continue;

				string? mediaType = response.Content.Headers.ContentType?.MediaType;
				if (IsHtmlContentType(mediaType))
					continue;

				string body = await response.Content.ReadAsStringAsync(perRequestCts.Token).ConfigureAwait(false);
				if (UpdateManifest.TryParse(body, allowLoopbackHttp, publicKeyPem, out UpdateManifest? manifest, out string? error)
					&& manifest is not null)
				{
					return manifest;
				}

				AppLog.Event("manifest_invalid");
			}
			catch (OperationCanceledException) when (token.IsCancellationRequested)
			{
				throw;
			}
			catch (Exception)
			{
				// Silently try next mirror or direct GitHub fallback.
			}
		}

		return null;
	}

	internal async Task<StagedUpdate?> CheckAndStageOnceAsync(CancellationToken token)
	{
		UpdateManifest? manifest = await FetchManifestAsync(token).ConfigureAwait(false);
		if (manifest is null)
			return null;

		if (manifest.Mirrors.Length > 0)
			UpdateConfig.SaveDynamicMirrors(runtimeDir, manifest.Mirrors);

		if (!AppVersion.IsNewer(manifest.Version, currentVersion))
			return null;

		if (UpdateStateStore.IsVersionFailed(runtimeDir, manifest.VersionText))
		{
			return null;
		}

		if (manifest.MinVersion is not null && currentVersion < manifest.MinVersion)
		{
			return null;
		}

		string[] mirrors = manifest.Mirrors.Length > 0
			? [.. manifest.Mirrors, .. GetCombinedMirrorPrefixes()]
			: GetCombinedMirrorPrefixes();
		string tempDir = Path.Combine(runtimeDir, "temp");
		Directory.CreateDirectory(tempDir);

		// Prefer lightweight app-only package when runtime/deps fingerprint matches.
		if (manifest.AppPackage is { } appPkg && !manifest.IncludesEngine)
		{
			string? localRuntimeHash = UpdatePackageVerifier.ComputeRuntimeHash(runtimeDir);
			if (string.Equals(localRuntimeHash, appPkg.RuntimeHash, StringComparison.OrdinalIgnoreCase))
			{
				string? appStageDir = await TryDownloadAndStagePackageAsync(
					manifest.VersionText,
					appPkg.Url,
					appPkg.Size,
					appPkg.Sha256,
					mirrors,
					tempDir,
					$"update-app-{manifest.VersionText}",
					token).ConfigureAwait(false);
				if (appStageDir is not null)
					return new StagedUpdate(manifest, appStageDir, IsAppOnly: true);
			}
		}

		string? fullStageDir = await TryDownloadAndStagePackageAsync(
			manifest.VersionText,
			manifest.Url,
			manifest.Size,
			manifest.Sha256,
			mirrors,
			tempDir,
			$"update-{manifest.VersionText}",
			token).ConfigureAwait(false);
		if (fullStageDir is not null)
			return new StagedUpdate(manifest, fullStageDir, IsAppOnly: false);

		onStatusChanged?.Invoke("");
		return null;
	}

	private async Task<string?> TryDownloadAndStagePackageAsync(
		string versionText,
		string canonicalUrl,
		long expectedSize,
		string expectedSha256,
		string[] mirrors,
		string tempDir,
		string partPrefix,
		CancellationToken token)
	{
		string[] downloadCandidates = UpdateConfig.BuildCandidateUrls(canonicalUrl, mirrors, allowLoopbackHttp);
		if (downloadCandidates.Length == 0)
			return null;

		string partPath = Path.Combine(tempDir, $"{partPrefix}.zip.part");
		string stageDir = Path.Combine(tempDir, $"OfflineAnswer-Update-Stage-{versionText}-{Guid.NewGuid():N}");

		foreach (string candidateUrl in downloadCandidates)
		{
			token.ThrowIfCancellationRequested();
			try
			{
				onStatusChanged?.Invoke($"正在下载 v{versionText}");
				if (!await TryDownloadCandidateAsync(candidateUrl, versionText, expectedSize, partPath, token).ConfigureAwait(false))
					continue;

				onStatusChanged?.Invoke($"正在校验 v{versionText}");
				if (UpdatePackageVerifier.VerifyZipAndExtract(partPath, expectedSize, expectedSha256, stageDir, out _))
				{
					onStatusChanged?.Invoke($"新版 v{versionText} 已就绪，关闭设置后将在空闲时自动重启程序");
					return stageDir;
				}

				AppLog.Event("update_verify_failed");
				TryDeleteDirectory(stageDir);
			}
			finally
			{
				TryDeleteFile(partPath);
			}
		}

		return null;
	}

	private async Task<bool> TryDownloadCandidateAsync(
		string candidateUrl,
		string versionText,
		long expectedSize,
		string partPath,
		CancellationToken token)
	{
		using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(token);
		connectCts.CancelAfter(connectTimeout);

		try
		{
			using var request = new HttpRequestMessage(HttpMethod.Get, candidateUrl);
			using HttpResponseMessage response = await client
				.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, connectCts.Token)
				.ConfigureAwait(false);

			if (!response.IsSuccessStatusCode)
				return false;

			if (IsHtmlContentType(response.Content.Headers.ContentType?.MediaType))
				return false;

			if (response.Content.Headers.ContentLength is long contentLength && contentLength != expectedSize)
				return false;

			await using Stream network = await response.Content.ReadAsStreamAsync(connectCts.Token).ConfigureAwait(false);
			await using var file = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);

			byte[] buffer = new byte[81920];
			byte[] header = new byte[4];
			int headerRead = 0;
			long totalRead = 0;
			int lastPercent = -1;
			var stopwatch = Stopwatch.StartNew();
			bool checkedHeader = false;
			TimeSpan readTimeout = connectTimeout;

			while (true)
			{
				using var readCts = CancellationTokenSource.CreateLinkedTokenSource(token);
				readCts.CancelAfter(readTimeout);

				int read = await network.ReadAsync(buffer, readCts.Token).ConfigureAwait(false);
				if (read == 0)
					break;

				if (!checkedHeader)
				{
					int need = header.Length - headerRead;
					int copy = Math.Min(need, read);
					buffer.AsSpan(0, copy).CopyTo(header.AsSpan(headerRead));
					headerRead += copy;
					if (headerRead >= header.Length)
					{
						if (!UpdatePackageVerifier.HasZipHeader(header))
							return false;
						checkedHeader = true;
					}
				}

				await file.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
				totalRead += read;

				if (totalRead > expectedSize)
					return false;

				int percent = (int)Math.Clamp((totalRead * 100) / expectedSize, 0, 100);
				if (percent != lastPercent)
				{
					lastPercent = percent;
					onStatusChanged?.Invoke($"正在下载 v{versionText}（{percent}%）");
				}

				if (stopwatch.Elapsed >= speedGracePeriod)
				{
					double bytesPerSecond = totalRead / Math.Max(0.001, stopwatch.Elapsed.TotalSeconds);
					if (bytesPerSecond < minBytesPerSecond)
					{
						AppLog.Event("update_slow", new { bytesPerSecond });
						return false;
					}
				}
			}

			await file.FlushAsync(token).ConfigureAwait(false);
			return totalRead == expectedSize;
		}
		catch (OperationCanceledException) when (token.IsCancellationRequested)
		{
			throw;
		}
		catch (Exception)
		{
			return false;
		}
	}

	private static bool IsHtmlContentType(string? mediaType) =>
		mediaType is not null
		&& (mediaType.Contains("text/html", StringComparison.OrdinalIgnoreCase)
			|| mediaType.Contains("application/xhtml", StringComparison.OrdinalIgnoreCase));

	private static void TryDeleteFile(string path)
	{
		try
		{
			if (File.Exists(path))
				File.Delete(path);
		}
		catch { }
	}

	private static void TryDeleteDirectory(string path)
	{
		try
		{
			if (Directory.Exists(path))
				Directory.Delete(path, recursive: true);
		}
		catch { }
	}

	public void Dispose()
	{
		if (disposed)
			return;
		disposed = true;
		lifetime.Cancel();
		if (ownsClient)
			client.Dispose();
		lifetime.Dispose();
	}
}
