using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;

namespace OfflineAnswer;

internal enum ModelTransferPhase
{
	Idle,
	Downloading,
	Verifying,
	Failed,
	Cancelled
}

internal sealed record ModelTransferState(
	string ModelFile,
	ModelTransferPhase Phase,
	long DownloadedBytes,
	long TotalBytes,
	double BytesPerSecond,
	string? MirrorName,
	string? StageLabel,
	string? ErrorMessage);

internal sealed class ModelManager : IDisposable
{
	private readonly string runtimeDir;
	private readonly HttpClient client;
	private readonly bool ownsClient;
	private readonly IReadOnlyList<ModelPackageSpec> catalog;
	private readonly IReadOnlyList<ModelMirrorSource>? overrideMirrors;
	private readonly Func<string, long>? availableFreeSpaceProvider;
	private readonly TimeSpan connectTimeout;
	private readonly TimeSpan speedGracePeriod;
	private readonly long minBytesPerSecond;
	private readonly long diskSafetyMarginBytes;
	private readonly bool allowLoopbackHttp;

	private readonly object transferLock = new();
	private readonly ConcurrentDictionary<string, ModelTransferState> states = new(StringComparer.OrdinalIgnoreCase);

	private CancellationTokenSource? activeCts;
	private Task<bool>? activeTask;
	private string? activeModelFile;
	private bool disposed;

	internal event Action<ModelTransferState>? StateChanged;
	internal event Action? CatalogChanged;

	internal bool IsDownloading
	{
		get
		{
			lock (transferLock)
				return activeTask is { IsCompleted: false };
		}
	}

	internal string? ActiveDownloadModelFile
	{
		get
		{
			lock (transferLock)
				return activeTask is { IsCompleted: false } ? activeModelFile : null;
		}
	}

	internal ModelManager(
		string runtimeDir,
		HttpMessageHandler? handler = null,
		IReadOnlyList<ModelPackageSpec>? catalog = null,
		IReadOnlyList<ModelMirrorSource>? mirrors = null,
		Func<string, long>? availableFreeSpaceProvider = null,
		TimeSpan? connectTimeout = null,
		TimeSpan? speedGracePeriod = null,
		long? minBytesPerSecond = null,
		long? diskSafetyMarginBytes = null,
		bool? allowLoopbackHttp = null)
	{
		this.runtimeDir = runtimeDir;
		this.catalog = catalog ?? ModelCatalog.BuiltIn;
		this.overrideMirrors = mirrors;
		this.availableFreeSpaceProvider = availableFreeSpaceProvider;
		this.connectTimeout = connectTimeout ?? TimeSpan.FromSeconds(15);
		this.speedGracePeriod = speedGracePeriod ?? TimeSpan.FromSeconds(8);
		this.minBytesPerSecond = minBytesPerSecond ?? 64 * 1024;
		this.diskSafetyMarginBytes = diskSafetyMarginBytes ?? 256L * 1024 * 1024;
		this.allowLoopbackHttp = allowLoopbackHttp ?? false;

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
				MaxAutomaticRedirections = 8
			};
			client = new HttpClient(httpHandler, disposeHandler: true)
			{
				Timeout = Timeout.InfiniteTimeSpan
			};
			ownsClient = true;
		}

		client.DefaultRequestHeaders.UserAgent.Clear();
		client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("OfflineAnswer", AppVersion.CurrentText));
	}

	internal ModelPackageSpec? FindSpec(string? modelFile) =>
		ModelCatalog.FindByModelFile(modelFile, catalog);

	internal ModelFileStatus GetStatus(string modelFile) =>
		ModelCatalog.GetInstallStatus(runtimeDir, modelFile, FindSpec(modelFile));

	internal ModelTransferState? GetTransferState(string modelFile) =>
		states.TryGetValue(modelFile, out ModelTransferState? state) ? state : null;

	internal Task<bool> InstallModelAsync(string modelFile, CancellationToken externalToken = default)
	{
		if (disposed)
			return Task.FromResult(false);

		ModelPackageSpec? spec = FindSpec(modelFile);
		if (spec is null)
		{
			PublishState(new ModelTransferState(
				modelFile,
				ModelTransferPhase.Failed,
				0,
				0,
				0,
				null,
				null,
				"该自定义模型未配置镜像下载地址，请手动放入 .offlineanswer\\model 目录。"));
			return Task.FromResult(false);
		}

		lock (transferLock)
		{
			if (activeTask is { IsCompleted: false })
			{
				if (string.Equals(activeModelFile, spec.ModelFile, StringComparison.OrdinalIgnoreCase))
					return activeTask;

				PublishState(new ModelTransferState(
					spec.ModelFile,
					ModelTransferPhase.Failed,
					0,
					spec.TotalBytes,
					0,
					null,
					null,
					"已有其他模型正在下载，请等待完成或先取消。"));
				return Task.FromResult(false);
			}

			var cts = CancellationTokenSource.CreateLinkedTokenSource(externalToken);
			activeCts = cts;
			activeModelFile = spec.ModelFile;
			Task<bool> task = RunInstallAsync(spec, cts);
			activeTask = task;
			return task;
		}
	}

	internal void CancelDownload(string? modelFile = null)
	{
		lock (transferLock)
		{
			if (activeCts is null || activeTask is not { IsCompleted: false })
				return;
			if (modelFile is not null && !string.Equals(activeModelFile, modelFile, StringComparison.OrdinalIgnoreCase))
				return;
			activeCts.Cancel();
		}
	}

	internal async Task<string?> UninstallModelAsync(string modelFile, Func<Task>? releaseLockAsync = null)
	{
		if (string.IsNullOrWhiteSpace(modelFile))
			return "模型文件名无效。";

		Task<bool>? runningToWait = null;
		lock (transferLock)
		{
			if (activeTask is { IsCompleted: false }
				&& string.Equals(activeModelFile, modelFile, StringComparison.OrdinalIgnoreCase))
			{
				activeCts?.Cancel();
				runningToWait = activeTask;
			}
		}

		if (runningToWait is not null)
		{
			try
			{
				await runningToWait.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
			}
			catch
			{
				// Proceed after cancel attempt.
			}
		}

		if (releaseLockAsync is not null)
		{
			try
			{
				await releaseLockAsync().ConfigureAwait(false);
			}
			catch (Exception error)
			{
				return $"停止当前模型失败：{error.Message}";
			}
		}

		string modelDir = Path.Combine(runtimeDir, "model");
		var targets = CollectUninstallTargets(modelDir, modelFile, FindSpec(modelFile));
		if (targets.Count == 0)
		{
			states.TryRemove(modelFile, out _);
			CatalogChanged?.Invoke();
			return null;
		}

		foreach (string path in targets)
		{
			string? deleteError = DeleteFileWithRetry(path);
			if (deleteError is not null)
				return $"卸载失败：{deleteError}";
		}

		states.TryRemove(modelFile, out _);
		AppLog.Write($"已卸载本地模型 {modelFile}。");
		CatalogChanged?.Invoke();
		return null;
	}

	private async Task<bool> RunInstallAsync(ModelPackageSpec spec, CancellationTokenSource cts)
	{
		CancellationToken token = cts.Token;
		string modelDir = Path.Combine(runtimeDir, "model");

		try
		{
			Directory.CreateDirectory(modelDir);

			bool weightsReady = IsArtifactComplete(modelDir, spec.Weights);
			bool visionReady = spec.VisionProjector is null || IsArtifactComplete(modelDir, spec.VisionProjector);

			if (weightsReady && visionReady)
			{
				PublishState(new ModelTransferState(spec.ModelFile, ModelTransferPhase.Idle, spec.TotalBytes, spec.TotalBytes, 0, null, null, null));
				CatalogChanged?.Invoke();
				return true;
			}

			long remainingBytes = ComputeRemainingBytes(modelDir, spec);
			long requiredBytes = remainingBytes + Math.Max(diskSafetyMarginBytes, remainingBytes / 10);
			long? freeBytes = GetAvailableFreeBytes(modelDir);
			if (freeBytes is long available && available < requiredBytes)
			{
				PublishState(new ModelTransferState(
					spec.ModelFile,
					ModelTransferPhase.Failed,
					ComputeCompletedBytes(modelDir, spec),
					spec.TotalBytes,
					0,
					null,
					null,
					$"磁盘空间不足（需要约 {ModelCatalog.FormatSize(requiredBytes)}，当前可用 {ModelCatalog.FormatSize(available)}）。"));
				return false;
			}

			long priorCompleted = 0;
			if (!weightsReady)
			{
				bool ok = await DownloadArtifactAsync(spec, spec.Weights, priorCompleted, spec.TotalBytes, "主模型", token).ConfigureAwait(false);
				if (!ok)
					return false;
				priorCompleted += spec.Weights.ExpectedBytes;
			}
			else
			{
				priorCompleted += spec.Weights.ExpectedBytes;
			}

			if (spec.VisionProjector is { } vision && !visionReady)
			{
				bool ok = await DownloadArtifactAsync(spec, vision, priorCompleted, spec.TotalBytes, "视觉模块", token).ConfigureAwait(false);
				if (!ok)
					return false;
			}

			PublishState(new ModelTransferState(spec.ModelFile, ModelTransferPhase.Idle, spec.TotalBytes, spec.TotalBytes, 0, null, null, null));
			AppLog.Write($"模型 {spec.DisplayName} 已安装完成。");
			CatalogChanged?.Invoke();
			return true;
		}
		catch (OperationCanceledException) when (token.IsCancellationRequested)
		{
			long completed = ComputeCompletedBytes(modelDir, spec);
			PublishState(new ModelTransferState(
				spec.ModelFile,
				ModelTransferPhase.Cancelled,
				completed,
				spec.TotalBytes,
				0,
				null,
				null,
				"已暂停下载，下次可继续。"));
			return false;
		}
		catch (Exception error)
		{
			long completed = ComputeCompletedBytes(modelDir, spec);
			AppLog.Write($"下载模型 {spec.DisplayName} 失败：{error.Message}");
			PublishState(new ModelTransferState(
				spec.ModelFile,
				ModelTransferPhase.Failed,
				completed,
				spec.TotalBytes,
				0,
				null,
				null,
				"下载失败，请检查网络连接后重试。"));
			return false;
		}
		finally
		{
			lock (transferLock)
			{
				if (ReferenceEquals(activeCts, cts))
				{
					activeCts = null;
					activeTask = null;
					activeModelFile = null;
				}
			}
			cts.Dispose();
		}
	}

	private async Task<bool> DownloadArtifactAsync(
		ModelPackageSpec spec,
		ModelArtifactSpec artifact,
		long priorCompletedBytes,
		long totalPackageBytes,
		string stageLabel,
		CancellationToken token)
	{
		string modelDir = Path.Combine(runtimeDir, "model");
		string finalPath = Path.Combine(modelDir, artifact.LocalFileName);
		string partPath = finalPath + ".part";

		SanitizePartFile(partPath, artifact.ExpectedBytes);

		if (File.Exists(partPath) && new FileInfo(partPath).Length == artifact.ExpectedBytes)
		{
			if (await VerifyAndCommitAsync(spec, artifact, partPath, finalPath, priorCompletedBytes, totalPackageBytes, token).ConfigureAwait(false))
				return true;
			TryDeleteFile(partPath);
		}

		var candidates = ModelCatalog.BuildArtifactUrls(spec, artifact, overrideMirrors, allowLoopbackHttp);
		if (candidates.Length == 0)
		{
			PublishState(new ModelTransferState(
				spec.ModelFile,
				ModelTransferPhase.Failed,
				priorCompletedBytes,
				totalPackageBytes,
				0,
				null,
				stageLabel,
				"未配置可用的模型镜像地址。"));
			return false;
		}

		foreach (var (mirrorName, url) in candidates)
		{
			token.ThrowIfCancellationRequested();

			for (int rangeAttempt = 0; rangeAttempt < 2; rangeAttempt++)
			{
				long existingLen = SafeFileLength(partPath);
				if (existingLen == artifact.ExpectedBytes)
				{
					if (await VerifyAndCommitAsync(spec, artifact, partPath, finalPath, priorCompletedBytes, totalPackageBytes, token).ConfigureAwait(false))
						return true;
					TryDeleteFile(partPath);
					existingLen = 0;
				}

				bool retryFromStartOnSameMirror = false;
				bool completedOnMirror = false;

				try
				{
					using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(token);
					connectCts.CancelAfter(connectTimeout);

					using var request = new HttpRequestMessage(HttpMethod.Get, url);
					if (existingLen > 0)
						request.Headers.Range = new RangeHeaderValue(existingLen, null);

					using HttpResponseMessage response = await client
						.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, connectCts.Token)
						.ConfigureAwait(false);

					if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable && existingLen > 0 && rangeAttempt == 0)
					{
						TryDeleteFile(partPath);
						retryFromStartOnSameMirror = true;
					}
					else if (!response.IsSuccessStatusCode || IsHtmlContentType(response.Content.Headers.ContentType?.MediaType))
					{
						break;
					}
					else
					{
						FileMode fileMode;
						long writtenBytes;
						if (response.StatusCode == HttpStatusCode.PartialContent && existingLen > 0)
						{
							ContentRangeHeaderValue? range = response.Content.Headers.ContentRange;
							if (range is null || range.From != existingLen || (range.Length.HasValue && range.Length.Value != artifact.ExpectedBytes))
								break;
							fileMode = FileMode.Open;
							writtenBytes = existingLen;
						}
						else if (response.StatusCode == HttpStatusCode.OK)
						{
							if (response.Content.Headers.ContentLength is long contentLength && contentLength != artifact.ExpectedBytes)
								break;
							fileMode = FileMode.Create;
							writtenBytes = 0;
						}
						else
						{
							break;
						}

						await using Stream network = await response.Content.ReadAsStreamAsync(connectCts.Token).ConfigureAwait(false);
						await using var file = new FileStream(partPath, fileMode, FileAccess.Write, FileShare.None, 131072, useAsync: true);
						if (writtenBytes > 0)
							file.Seek(writtenBytes, SeekOrigin.Begin);

						byte[] buffer = new byte[131072];
						byte[] header = new byte[4];
						int headerRead = 0;
						bool checkedHeader = writtenBytes >= 4;
						long sessionBytes = 0;
						var sessionWatch = Stopwatch.StartNew();
						var notifyWatch = Stopwatch.StartNew();

						PublishState(new ModelTransferState(
							spec.ModelFile,
							ModelTransferPhase.Downloading,
							priorCompletedBytes + writtenBytes,
							totalPackageBytes,
							0,
							mirrorName,
							stageLabel,
							null));

						bool abortedMirror = false;
						while (true)
						{
							using var readCts = CancellationTokenSource.CreateLinkedTokenSource(token);
							readCts.CancelAfter(connectTimeout);

							int read = await network.ReadAsync(buffer, readCts.Token).ConfigureAwait(false);
							if (read == 0)
								break;

							if (!checkedHeader)
							{
								int copy = Math.Min(header.Length - headerRead, read);
								buffer.AsSpan(0, copy).CopyTo(header.AsSpan(headerRead));
								headerRead += copy;
								if (headerRead >= header.Length)
								{
									if (!ModelCatalog.HasGgufHeader(header))
									{
										abortedMirror = true;
										break;
									}
									checkedHeader = true;
								}
							}

							await file.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
							writtenBytes += read;
							sessionBytes += read;

							if (writtenBytes > artifact.ExpectedBytes)
							{
								abortedMirror = true;
								break;
							}

							double elapsedSec = Math.Max(0.001, sessionWatch.Elapsed.TotalSeconds);
							double speed = sessionBytes / elapsedSec;

							if (notifyWatch.ElapsedMilliseconds >= 200 || writtenBytes == artifact.ExpectedBytes)
							{
								notifyWatch.Restart();
								PublishState(new ModelTransferState(
									spec.ModelFile,
									ModelTransferPhase.Downloading,
									priorCompletedBytes + writtenBytes,
									totalPackageBytes,
									speed,
									mirrorName,
									stageLabel,
									null));
							}

							if (sessionWatch.Elapsed >= speedGracePeriod && speed < minBytesPerSecond)
							{
								AppLog.Write($"模型镜像 {mirrorName} 下载过慢（{ModelCatalog.FormatSpeed(speed)}），切换备用镜像续传。");
								await file.FlushAsync(token).ConfigureAwait(false);
								abortedMirror = true;
								break;
							}
						}

						await file.FlushAsync(token).ConfigureAwait(false);
						if (!abortedMirror && writtenBytes == artifact.ExpectedBytes)
							completedOnMirror = true;
					}
				}
				catch (OperationCanceledException) when (token.IsCancellationRequested)
				{
					throw;
				}
				catch (Exception)
				{
					// Fall through to next mirror, keeping valid .part for resume.
					break;
				}

				if (retryFromStartOnSameMirror)
					continue;

				if (completedOnMirror)
				{
					if (await VerifyAndCommitAsync(spec, artifact, partPath, finalPath, priorCompletedBytes, totalPackageBytes, token).ConfigureAwait(false))
						return true;

					AppLog.Write($"模型文件 {artifact.LocalFileName} SHA-256 校验失败（镜像 {mirrorName}），尝试备用镜像。");
					TryDeleteFile(partPath);
				}
				break;
			}
		}

		PublishState(new ModelTransferState(
			spec.ModelFile,
			ModelTransferPhase.Failed,
			priorCompletedBytes + SafeFileLength(partPath),
			totalPackageBytes,
			0,
			null,
			stageLabel,
			"下载失败，请检查网络连接后重试。"));
		return false;
	}

	private async Task<bool> VerifyAndCommitAsync(
		ModelPackageSpec spec,
		ModelArtifactSpec artifact,
		string partPath,
		string finalPath,
		long priorCompletedBytes,
		long totalPackageBytes,
		CancellationToken token)
	{
		PublishState(new ModelTransferState(
			spec.ModelFile,
			ModelTransferPhase.Verifying,
			priorCompletedBytes + artifact.ExpectedBytes,
			totalPackageBytes,
			0,
			null,
			"校验文件",
			null));

		await using FileStream stream = File.OpenRead(partPath);
		if (stream.Length != artifact.ExpectedBytes)
			return false;

		byte[] actualHash = await SHA256.HashDataAsync(stream, token).ConfigureAwait(false);
		byte[] expectedHash = Convert.FromHexString(artifact.ExpectedSha256);
		stream.Close();

		if (!CryptographicOperations.FixedTimeEquals(actualHash, expectedHash))
			return false;

		File.Move(partPath, finalPath, overwrite: true);
		return true;
	}

	private static bool IsArtifactComplete(string modelDir, ModelArtifactSpec artifact)
	{
		string path = Path.Combine(modelDir, artifact.LocalFileName);
		return SafeFileLength(path) == artifact.ExpectedBytes && ModelCatalog.HasValidGgufFile(path);
	}

	private static long ComputeCompletedBytes(string modelDir, ModelPackageSpec spec)
	{
		long total = 0;
		string weightsPath = Path.Combine(modelDir, spec.Weights.LocalFileName);
		if (IsArtifactComplete(modelDir, spec.Weights))
			total += spec.Weights.ExpectedBytes;
		else
			total += Math.Min(spec.Weights.ExpectedBytes, SafeFileLength(weightsPath + ".part"));

		if (spec.VisionProjector is { } vision)
		{
			string visionPath = Path.Combine(modelDir, vision.LocalFileName);
			if (IsArtifactComplete(modelDir, vision))
				total += vision.ExpectedBytes;
			else
				total += Math.Min(vision.ExpectedBytes, SafeFileLength(visionPath + ".part"));
		}

		return total;
	}

	private static long ComputeRemainingBytes(string modelDir, ModelPackageSpec spec) =>
		Math.Max(0, spec.TotalBytes - ComputeCompletedBytes(modelDir, spec));

	private long? GetAvailableFreeBytes(string directory)
	{
		if (availableFreeSpaceProvider is not null)
			return availableFreeSpaceProvider(directory);

		try
		{
			string? root = Path.GetPathRoot(Path.GetFullPath(directory));
			if (string.IsNullOrEmpty(root))
				return null;
			return new DriveInfo(root).AvailableFreeSpace;
		}
		catch
		{
			return null;
		}
	}

	private List<string> CollectUninstallTargets(string modelDir, string modelFile, ModelPackageSpec? spec)
	{
		var results = new List<string>();
		var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

		void AddIfInsideModelDir(string? candidate)
		{
			if (string.IsNullOrWhiteSpace(candidate))
				return;

			try
			{
				string fullModelDir = Path.GetFullPath(modelDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
				string fullPath = Path.GetFullPath(candidate);
				if (!fullPath.StartsWith(fullModelDir, StringComparison.OrdinalIgnoreCase))
					return;
				if (File.Exists(fullPath) && seen.Add(fullPath))
					results.Add(fullPath);
			}
			catch { }
		}

		if (!Path.IsPathRooted(modelFile))
		{
			string weightsPath = Path.Combine(modelDir, Path.GetFileName(modelFile));
			AddIfInsideModelDir(weightsPath);
			AddIfInsideModelDir(weightsPath + ".part");
		}
		else
		{
			AddIfInsideModelDir(modelFile);
			AddIfInsideModelDir(modelFile + ".part");
		}

		if (spec?.VisionProjector is { } vision)
		{
			string visionPath = Path.Combine(modelDir, vision.LocalFileName);
			AddIfInsideModelDir(visionPath);
			AddIfInsideModelDir(visionPath + ".part");
		}
		else
		{
			string inferredProjector = AppSettings.ProjectorPath(runtimeDir, modelFile);
			AddIfInsideModelDir(inferredProjector);
			AddIfInsideModelDir(inferredProjector + ".part");
		}

		return results;
	}

	private static string? DeleteFileWithRetry(string path)
	{
		for (int attempt = 1; attempt <= 5; attempt++)
		{
			try
			{
				if (!File.Exists(path))
					return null;
				File.Delete(path);
				return null;
			}
			catch (Exception error) when (error is IOException or UnauthorizedAccessException)
			{
				if (attempt == 5)
					return error.Message;
				Thread.Sleep(200);
			}
		}
		return null;
	}

	private static void SanitizePartFile(string partPath, long expectedBytes)
	{
		if (!File.Exists(partPath))
			return;
		long len = SafeFileLength(partPath);
		if (len > expectedBytes || (len >= 4 && !ModelCatalog.HasValidGgufFile(partPath)))
			TryDeleteFile(partPath);
	}

	private static bool IsHtmlContentType(string? mediaType) =>
		mediaType is not null
		&& (mediaType.Contains("text/html", StringComparison.OrdinalIgnoreCase)
			|| mediaType.Contains("application/xhtml", StringComparison.OrdinalIgnoreCase));

	private static long SafeFileLength(string path)
	{
		try
		{
			var info = new FileInfo(path);
			return info.Exists ? info.Length : 0;
		}
		catch
		{
			return 0;
		}
	}

	private static void TryDeleteFile(string path)
	{
		try
		{
			if (File.Exists(path))
				File.Delete(path);
		}
		catch { }
	}

	private void PublishState(ModelTransferState state)
	{
		states[state.ModelFile] = state;
		StateChanged?.Invoke(state);
	}

	public void Dispose()
	{
		if (disposed)
			return;
		disposed = true;
		CancelDownload();
		if (ownsClient)
			client.Dispose();
	}
}
