namespace OfflineAnswer;

internal sealed record ModelArtifactSpec(
	string LocalFileName,
	string RemoteFileName,
	long ExpectedBytes,
	string ExpectedSha256);

internal sealed record ModelPackageSpec(
	string ModelFile,
	string DisplayName,
	string RepoId,
	ModelArtifactSpec Weights,
	ModelArtifactSpec? VisionProjector)
{
	internal long TotalBytes => Weights.ExpectedBytes + (VisionProjector?.ExpectedBytes ?? 0);
}

internal sealed record ModelMirrorSource(string Name, string Template);

internal sealed record ModelFileStatus(
	bool WeightsInstalled,
	bool VisionInstalled,
	bool HasPartialDownload,
	long InstalledBytes,
	long PartialBytes);

internal static class ModelCatalog
{
	internal const string OverrideMirrorTemplateEnvVar = "OFFLINEANSWER_MODEL_MIRROR_TEMPLATE";

	internal static readonly ModelPackageSpec[] BuiltIn =
	[
		new(
			ModelFile: AppSettings.SmallModel,
			DisplayName: "2B",
			RepoId: "unsloth/Qwen3.5-2B-GGUF",
			Weights: new(
				LocalFileName: AppSettings.SmallModel,
				RemoteFileName: "Qwen3.5-2B-Q4_K_M.gguf",
				ExpectedBytes: 1280835840L,
				ExpectedSha256: "aaf42c8b7c3cab2bf3d69c355048d4a0ee9973d48f16c731c0520ee914699223"),
			VisionProjector: new(
				LocalFileName: "Qwen3.5-2B-mmproj-F16.gguf",
				RemoteFileName: "mmproj-F16.gguf",
				ExpectedBytes: 668227264L,
				ExpectedSha256: "7035e9cb8d7c6a9681d07eef9a364783e86ea4cd73faab2eabb4f43a101830c7")),
		new(
			ModelFile: AppSettings.DefaultModel,
			DisplayName: "4B",
			RepoId: "unsloth/Qwen3.5-4B-GGUF",
			Weights: new(
				LocalFileName: AppSettings.DefaultModel,
				RemoteFileName: "Qwen3.5-4B-Q4_K_M.gguf",
				ExpectedBytes: 2740937888L,
				ExpectedSha256: "00fe7986ff5f6b463e62455821146049db6f9313603938a70800d1fb69ef11a4"),
			VisionProjector: new(
				LocalFileName: "Qwen3.5-4B-mmproj-F16.gguf",
				RemoteFileName: "mmproj-F16.gguf",
				ExpectedBytes: 672423616L,
				ExpectedSha256: "cd88edcf8d031894960bb0c9c5b9b7e1fea6ebee02b9f7ce925a00d12891f864"))
	];

	internal static readonly ModelMirrorSource[] DefaultMirrors =
	[
		new("ModelScope", "https://modelscope.cn/models/{repo}/resolve/master/{file}"),
		new("HF-Mirror", "https://hf-mirror.com/{repo}/resolve/main/{file}"),
		new("HuggingFace", "https://huggingface.co/{repo}/resolve/main/{file}")
	];

	internal static ModelPackageSpec? FindByModelFile(string? modelFile, IReadOnlyList<ModelPackageSpec>? catalog = null)
	{
		if (string.IsNullOrWhiteSpace(modelFile))
			return null;

		IReadOnlyList<ModelPackageSpec> source = catalog ?? BuiltIn;
		string trimmed = modelFile.Trim();
		foreach (ModelPackageSpec spec in source)
		{
			if (string.Equals(spec.ModelFile, trimmed, StringComparison.OrdinalIgnoreCase))
				return spec;
		}
		return null;
	}

	internal static bool HasGgufHeader(ReadOnlySpan<byte> header) =>
		header.Length >= 4
		&& header[0] == (byte)'G'
		&& header[1] == (byte)'G'
		&& header[2] == (byte)'U'
		&& header[3] == (byte)'F';

	internal static bool HasValidGgufFile(string path)
	{
		try
		{
			if (!File.Exists(path))
				return false;

			using FileStream stream = File.OpenRead(path);
			if (stream.Length < 4)
				return false;

			Span<byte> header = stackalloc byte[4];
			int read = stream.Read(header);
			return read == 4 && HasGgufHeader(header);
		}
		catch (Exception error) when (error is IOException or UnauthorizedAccessException)
		{
			return false;
		}
	}

	internal static IReadOnlyList<ModelMirrorSource> GetEffectiveMirrors(IReadOnlyList<ModelMirrorSource>? overrideMirrors = null)
	{
		if (overrideMirrors is not null)
			return overrideMirrors;

		string? customTemplate = Environment.GetEnvironmentVariable(OverrideMirrorTemplateEnvVar);
		if (string.IsNullOrWhiteSpace(customTemplate))
			return DefaultMirrors;

		var list = new List<ModelMirrorSource>(DefaultMirrors.Length + 1)
		{
			new("自定义镜像", customTemplate.Trim())
		};
		list.AddRange(DefaultMirrors);
		return list;
	}

	internal static (string MirrorName, string Url)[] BuildArtifactUrls(
		ModelPackageSpec pkg,
		ModelArtifactSpec artifact,
		IReadOnlyList<ModelMirrorSource>? mirrors = null,
		bool allowLoopbackHttp = false)
	{
		IReadOnlyList<ModelMirrorSource> sources = mirrors ?? GetEffectiveMirrors();
		var results = new List<(string MirrorName, string Url)>();
		var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

		foreach (ModelMirrorSource source in sources)
		{
			if (string.IsNullOrWhiteSpace(source.Template))
				continue;

			string url = source.Template
				.Replace("{repo}", pkg.RepoId, StringComparison.Ordinal)
				.Replace("{file}", artifact.RemoteFileName, StringComparison.Ordinal);

			bool permitLoopback = allowLoopbackHttp || IsLoopbackTemplate(source.Template);
			if (UpdateConfig.TryValidateUrl(url, permitLoopback, out Uri uri) && seen.Add(uri.AbsoluteUri))
				results.Add((source.Name, uri.AbsoluteUri));
		}

		return [.. results];
	}

	internal static ModelFileStatus GetInstallStatus(
		string runtimeDir,
		string modelFile,
		ModelPackageSpec? spec = null)
	{
		string weightsPath = AppSettings.ModelPath(runtimeDir, modelFile);
		string projectorPath = spec?.VisionProjector is { } vp
			? Path.Combine(runtimeDir, "model", vp.LocalFileName)
			: AppSettings.ProjectorPath(runtimeDir, modelFile);

		bool weightsInstalled = HasValidGgufFile(weightsPath);
		bool visionInstalled = HasValidGgufFile(projectorPath);

		long installedBytes = 0;
		if (weightsInstalled)
			installedBytes += SafeFileLength(weightsPath);
		if (visionInstalled)
			installedBytes += SafeFileLength(projectorPath);

		long partialBytes = 0;
		if (!weightsInstalled)
			partialBytes += SafeFileLength(weightsPath + ".part");
		if (!visionInstalled && spec?.VisionProjector is not null)
			partialBytes += SafeFileLength(projectorPath + ".part");

		return new ModelFileStatus(
			WeightsInstalled: weightsInstalled,
			VisionInstalled: visionInstalled,
			HasPartialDownload: partialBytes > 0,
			InstalledBytes: installedBytes,
			PartialBytes: partialBytes);
	}

	internal static string FormatSize(long bytes)
	{
		if (bytes >= 1024L * 1024 * 1024)
			return $"{bytes / (1024.0 * 1024 * 1024):F1} GB";
		if (bytes >= 1024L * 1024)
			return $"{bytes / (1024.0 * 1024):F0} MB";
		if (bytes >= 1024L)
			return $"{bytes / 1024.0:F0} KB";
		return $"{bytes} B";
	}

	internal static string FormatSpeed(double bytesPerSecond)
	{
		if (bytesPerSecond >= 1024.0 * 1024)
			return $"{bytesPerSecond / (1024.0 * 1024):F1} MB/s";
		if (bytesPerSecond >= 1024.0)
			return $"{bytesPerSecond / 1024.0:F0} KB/s";
		return $"{bytesPerSecond:F0} B/s";
	}

	private static bool IsLoopbackTemplate(string template)
	{
		if (!Uri.TryCreate(template.Replace("{repo}", "a/b", StringComparison.Ordinal).Replace("{file}", "f.gguf", StringComparison.Ordinal), UriKind.Absolute, out Uri? uri))
			return false;
		return uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase) && uri.IsLoopback;
	}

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
}
