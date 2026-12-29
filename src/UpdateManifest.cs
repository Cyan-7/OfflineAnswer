using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace OfflineAnswer;

internal sealed record AppUpdatePackage(
	string Asset,
	string Url,
	string Sha256,
	long Size,
	string RuntimeHash,
	string? Signature);

internal sealed record UpdateManifest(
	string VersionText,
	Version Version,
	string Asset,
	string Url,
	string Sha256,
	long Size,
	bool IncludesEngine,
	Version? MinVersion,
	string[] Mirrors,
	string? Notes,
	string? Signature,
	AppUpdatePackage? AppPackage = null)
{
	internal const long MinPackageBytes = 1024;
	internal const long MaxPackageBytes = 512L * 1024 * 1024;

	private static readonly JsonSerializerOptions ParseOptions = new()
	{
		PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
		PropertyNameCaseInsensitive = true
	};

	private sealed record RawAppPackage
	{
		public string? Asset { get; init; }
		public string? Url { get; init; }
		public string? Sha256 { get; init; }
		public long Size { get; init; }
		public string? RuntimeHash { get; init; }
		public string? Signature { get; init; }
	}

	private sealed record RawManifest
	{
		public string? Version { get; init; }
		public string? Asset { get; init; }
		public string? Url { get; init; }
		public string? Sha256 { get; init; }
		public long Size { get; init; }
		public bool IncludesEngine { get; init; }
		public string? MinVersion { get; init; }
		public string[]? Mirrors { get; init; }
		public string? Notes { get; init; }
		public string? Signature { get; init; }
		public RawAppPackage? AppPackage { get; init; }
	}

	internal static string BuildSigningPayload(string versionText, string asset, string sha256Lower, long size) =>
		$"{versionText}\n{asset}\n{sha256Lower}\n{size}";

	internal static string BuildAppSigningPayload(
		string versionText,
		string asset,
		string sha256Lower,
		long size,
		string runtimeHashLower) =>
		$"{versionText}\n{asset}\n{sha256Lower}\n{size}\n{runtimeHashLower}";

	internal static bool TryParse(
		string json,
		bool allowLoopbackHttp,
		string? publicKeyPem,
		out UpdateManifest? manifest,
		out string? error)
	{
		manifest = null;
		error = null;

		if (string.IsNullOrWhiteSpace(json))
		{
			error = "更新清单为空。";
			return false;
		}

		string trimmed = json.TrimStart();
		if (!trimmed.StartsWith('{'))
		{
			error = "更新清单不是有效的 JSON 对象。";
			return false;
		}

		RawManifest? raw;
		try
		{
			raw = JsonSerializer.Deserialize<RawManifest>(json, ParseOptions);
		}
		catch (JsonException ex)
		{
			error = $"解析更新清单失败：{ex.Message}";
			return false;
		}

		if (raw is null)
		{
			error = "更新清单内容为空。";
			return false;
		}

		if (!AppVersion.TryParse(raw.Version, out Version parsedVersion))
		{
			error = "更新清单中的版本号无效。";
			return false;
		}

		string asset = raw.Asset?.Trim() ?? "";
		if (!IsSafeAssetName(asset))
		{
			error = "更新清单中的安装包文件名无效。";
			return false;
		}

		string url = raw.Url?.Trim() ?? "";
		if (!UpdateConfig.TryValidateUrl(url, allowLoopbackHttp, out _))
		{
			error = "更新清单中的下载地址无效。";
			return false;
		}

		string sha256 = raw.Sha256?.Trim().ToLowerInvariant() ?? "";
		if (!IsValidSha256Hex(sha256))
		{
			error = "更新清单中的 SHA-256 校验值无效。";
			return false;
		}

		if (raw.Size is < MinPackageBytes or > MaxPackageBytes)
		{
			error = "更新清单中的安装包大小超出允许范围。";
			return false;
		}

		Version? minVersion = null;
		if (!string.IsNullOrWhiteSpace(raw.MinVersion))
		{
			if (!AppVersion.TryParse(raw.MinVersion, out Version parsedMin))
			{
				error = "更新清单中的最低支持版本号无效。";
				return false;
			}
			minVersion = parsedMin;
		}

		string[] mirrors = raw.Mirrors is { Length: > 0 }
			? UpdateConfig.FilterValidRemoteMirrors(raw.Mirrors)
			: [];

		string normalizedVersionText = AppVersion.Format(parsedVersion);
		string? signature = string.IsNullOrWhiteSpace(raw.Signature) ? null : raw.Signature.Trim();

		if (!string.IsNullOrWhiteSpace(publicKeyPem))
		{
			if (signature is null)
			{
				error = "更新清单缺少签名。";
				return false;
			}

			if (!VerifySignature(publicKeyPem, normalizedVersionText, asset, sha256, raw.Size, signature))
			{
				error = "更新清单签名校验未通过。";
				return false;
			}
		}

		AppUpdatePackage? appPackage = ParseAppPackage(
			raw.AppPackage,
			normalizedVersionText,
			allowLoopbackHttp,
			publicKeyPem);

		manifest = new UpdateManifest(
			normalizedVersionText,
			parsedVersion,
			asset,
			url,
			sha256,
			raw.Size,
			raw.IncludesEngine,
			minVersion,
			mirrors,
			raw.Notes,
			signature,
			appPackage);
		return true;
	}

	private static AppUpdatePackage? ParseAppPackage(
		RawAppPackage? rawApp,
		string normalizedVersionText,
		bool allowLoopbackHttp,
		string? publicKeyPem)
	{
		if (rawApp is null)
			return null;

		string asset = rawApp.Asset?.Trim() ?? "";
		if (!IsSafeAssetName(asset))
			return null;

		string url = rawApp.Url?.Trim() ?? "";
		if (!UpdateConfig.TryValidateUrl(url, allowLoopbackHttp, out _))
			return null;

		string sha256 = rawApp.Sha256?.Trim().ToLowerInvariant() ?? "";
		if (!IsValidSha256Hex(sha256))
			return null;

		if (rawApp.Size is < MinPackageBytes or > MaxPackageBytes)
			return null;

		string runtimeHash = rawApp.RuntimeHash?.Trim().ToLowerInvariant() ?? "";
		if (!IsValidSha256Hex(runtimeHash))
			return null;

		string? signature = string.IsNullOrWhiteSpace(rawApp.Signature) ? null : rawApp.Signature.Trim();
		if (!string.IsNullOrWhiteSpace(publicKeyPem))
		{
			if (signature is null)
				return null;

			string payload = BuildAppSigningPayload(normalizedVersionText, asset, sha256, rawApp.Size, runtimeHash);
			if (!VerifySignaturePayload(publicKeyPem, payload, signature))
				return null;
		}

		return new AppUpdatePackage(asset, url, sha256, rawApp.Size, runtimeHash, signature);
	}

	private static bool VerifySignature(
		string publicKeyPem,
		string versionText,
		string asset,
		string sha256Lower,
		long size,
		string signatureBase64) =>
		VerifySignaturePayload(publicKeyPem, BuildSigningPayload(versionText, asset, sha256Lower, size), signatureBase64);

	private static bool VerifySignaturePayload(
		string publicKeyPem,
		string payloadText,
		string signatureBase64)
	{
		try
		{
			byte[] signatureBytes = Convert.FromBase64String(signatureBase64);
			byte[] payload = Encoding.UTF8.GetBytes(payloadText);
			using var ecdsa = ECDsa.Create();
			ecdsa.ImportFromPem(publicKeyPem);
			return ecdsa.VerifyData(payload, signatureBytes, HashAlgorithmName.SHA256);
		}
		catch (Exception error) when (error is FormatException or CryptographicException or ArgumentException)
		{
			return false;
		}
	}

	private static bool IsSafeAssetName(string asset) =>
		asset.Length > 4
		&& asset.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
		&& !asset.Contains('/')
		&& !asset.Contains('\\')
		&& !asset.Contains("..", StringComparison.Ordinal)
		&& asset.IndexOfAny(Path.GetInvalidFileNameChars()) < 0;

	private static bool IsValidSha256Hex(string text)
	{
		if (text.Length != 64)
			return false;
		foreach (char ch in text)
		{
			if (!char.IsAsciiHexDigit(ch))
				return false;
		}
		return true;
	}
}

internal static class UpdatePackageVerifier
{
	internal const long MaxUncompressedBytes = 1024L * 1024 * 1024;

	private static readonly HashSet<string> ExcludedRuntimeTopDirs = new(StringComparer.OrdinalIgnoreCase)
	{
		"model",
		"library",
		"library-cache",
		"logs",
		"temp",
		"engine-13045",
		"knowledge",
		"licenses"
	};

	private static readonly HashSet<string> ExcludedRuntimeTopFiles = new(StringComparer.OrdinalIgnoreCase)
	{
		"OfflineAnswer.exe",
		"OfflineAnswer.dll",
		"OfflineAnswer.deps.json",
		"OfflineAnswer.runtimeconfig.json",
		"build-manifest.json",
		"AppLogo.ico",
		"AppLogo.png",
		"Markdig-LICENSE.txt",
		"使用说明.md",
		UpdateStateStore.FileName,
		RuntimeProfileStore.FileName,
		LogUploadConfig.ConfigFileName,
		LogUploadService.StateFileName,
		PendingGpuLoadStore.FileName,
		UpdateConfig.MirrorsCacheFileName
	};

	private static readonly string[] RequiredEntries =
	[
		"OfflineAnswer.exe",
		".offlineanswer/OfflineAnswer.exe",
		".offlineanswer/OfflineAnswer.dll"
	];

	private static readonly string[] ForbiddenExactPaths =
	[
		"config.json",
		".offlineanswer/update-state.json",
		".offlineanswer/" + RuntimeProfileStore.FileName,
		".offlineanswer/" + LogUploadConfig.ConfigFileName,
		".offlineanswer/" + LogUploadService.StateFileName,
		".offlineanswer/" + PendingGpuLoadStore.FileName,
		".offlineanswer/update-mirrors.json"
	];

	private static readonly string[] ForbiddenPrefixes =
	[
		"library/",
		".offlineanswer/model/",
		".offlineanswer/library/",
		".offlineanswer/library-cache/",
		".offlineanswer/logs/",
		".offlineanswer/temp/"
	];

	internal static bool HasZipHeader(ReadOnlySpan<byte> header) =>
		header.Length >= 4
		&& header[0] == 0x50
		&& header[1] == 0x4B
		&& header[2] == 0x03
		&& header[3] == 0x04;

	internal static string ComputeSha256Hex(string filePath)
	{
		using FileStream stream = File.OpenRead(filePath);
		byte[] hash = SHA256.HashData(stream);
		return Convert.ToHexString(hash).ToLowerInvariant();
	}

	internal static IReadOnlyList<string> EnumerateRuntimeDepsFiles(string runtimeDir)
	{
		if (!Directory.Exists(runtimeDir))
			return [];

		var results = new List<string>();
		string root = Path.GetFullPath(runtimeDir);
		foreach (string entryPath in Directory.EnumerateFileSystemEntries(root))
		{
			string name = Path.GetFileName(entryPath);
			if (Directory.Exists(entryPath))
			{
				if (ExcludedRuntimeTopDirs.Contains(name))
					continue;
				foreach (string file in Directory.EnumerateFiles(entryPath, "*", SearchOption.AllDirectories))
					results.Add(Path.GetRelativePath(root, file));
			}
			else if (File.Exists(entryPath))
			{
				if (ExcludedRuntimeTopFiles.Contains(name))
					continue;
				results.Add(name);
			}
		}

		return results;
	}

	internal static string? ComputeRuntimeHash(string runtimeDir)
	{
		IReadOnlyList<string> relativeFiles = EnumerateRuntimeDepsFiles(runtimeDir);
		if (relativeFiles.Count == 0)
			return null;

		var entries = new List<(string NormalizedPath, string Sha256)>(relativeFiles.Count);
		foreach (string relPath in relativeFiles)
		{
			string fullPath = Path.Combine(runtimeDir, relPath);
			string normalized = relPath.Replace('\\', '/').ToLowerInvariant();
			entries.Add((normalized, ComputeSha256Hex(fullPath)));
		}

		entries.Sort(static (a, b) => string.Compare(a.NormalizedPath, b.NormalizedPath, StringComparison.Ordinal));

		var sb = new StringBuilder(entries.Count * 96);
		foreach (var (normalized, sha) in entries)
		{
			sb.Append(normalized).Append(':').Append(sha).Append('\n');
		}

		byte[] digest = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
		return Convert.ToHexString(digest).ToLowerInvariant();
	}

	internal static bool VerifyZipAndExtract(
		string zipPath,
		UpdateManifest manifest,
		string stageDirectory,
		out string? error) =>
		VerifyZipAndExtract(zipPath, manifest.Size, manifest.Sha256, stageDirectory, out error);

	internal static bool VerifyZipAndExtract(
		string zipPath,
		long expectedSize,
		string expectedSha256,
		string stageDirectory,
		out string? error)
	{
		error = null;
		if (!File.Exists(zipPath))
		{
			error = "更新包文件不存在。";
			return false;
		}

		var info = new FileInfo(zipPath);
		if (info.Length != expectedSize)
		{
			error = $"更新包大小不匹配（期望 {expectedSize} 字节，实际 {info.Length} 字节）。";
			return false;
		}

		string actualHash = ComputeSha256Hex(zipPath);
		byte[] expectedBytes = Convert.FromHexString(expectedSha256);
		byte[] actualBytes = Convert.FromHexString(actualHash);
		if (!CryptographicOperations.FixedTimeEquals(expectedBytes, actualBytes))
		{
			error = "更新包 SHA-256 校验失败。";
			return false;
		}

		try
		{
			using ZipArchive archive = ZipFile.OpenRead(zipPath);
			long totalUncompressed = 0;
			var foundRequired = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

			foreach (ZipArchiveEntry entry in archive.Entries)
			{
				string normalized = entry.FullName.Replace('\\', '/');
				if (!IsSafeArchivePath(normalized, out bool isDirectory))
				{
					error = $"更新包包含非法路径：{entry.FullName}";
					return false;
				}

				if (IsForbiddenPath(normalized))
				{
					error = $"更新包试图覆盖受保护的用户数据：{entry.FullName}";
					return false;
				}

				if (isDirectory)
					continue;

				totalUncompressed += Math.Max(0, entry.Length);
				if (totalUncompressed > MaxUncompressedBytes)
				{
					error = "更新包解压后体积超出安全上限。";
					return false;
				}

				foreach (string required in RequiredEntries)
				{
					if (string.Equals(normalized, required, StringComparison.OrdinalIgnoreCase))
						foundRequired.Add(required);
				}
			}

			if (foundRequired.Count != RequiredEntries.Length)
			{
				error = "更新包缺少必要的程序入口文件。";
				return false;
			}

			if (Directory.Exists(stageDirectory))
				Directory.Delete(stageDirectory, recursive: true);
			Directory.CreateDirectory(stageDirectory);

			string fullStageRoot = Path.GetFullPath(stageDirectory);
			if (!fullStageRoot.EndsWith(Path.DirectorySeparatorChar))
				fullStageRoot += Path.DirectorySeparatorChar;

			foreach (ZipArchiveEntry entry in archive.Entries)
			{
				string normalized = entry.FullName.Replace('\\', '/');
				if (normalized.EndsWith('/'))
					continue;

				string relativeNative = normalized.Replace('/', Path.DirectorySeparatorChar);
				string destPath = Path.GetFullPath(Path.Combine(fullStageRoot, relativeNative));
				if (!destPath.StartsWith(fullStageRoot, StringComparison.OrdinalIgnoreCase))
				{
					error = $"更新包解压路径越界：{entry.FullName}";
					return false;
				}

				string? parentDir = Path.GetDirectoryName(destPath);
				if (!string.IsNullOrEmpty(parentDir))
					Directory.CreateDirectory(parentDir);

				entry.ExtractToFile(destPath, overwrite: true);
			}

			return true;
		}
		catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
		{
			error = $"更新包解压或校验失败：{ex.Message}";
			if (Directory.Exists(stageDirectory))
			{
				try { Directory.Delete(stageDirectory, recursive: true); }
				catch { }
			}
			return false;
		}
	}

	private static bool IsSafeArchivePath(string normalized, out bool isDirectory)
	{
		isDirectory = normalized.EndsWith('/');
		if (string.IsNullOrEmpty(normalized) || normalized.StartsWith('/') || normalized.Contains(':'))
			return false;

		string trimmed = isDirectory ? normalized.TrimEnd('/') : normalized;
		if (trimmed.Length == 0)
			return false;

		string[] segments = trimmed.Split('/');
		foreach (string segment in segments)
		{
			if (segment.Length == 0 || segment is "." or "..")
				return false;
		}
		return true;
	}

	private static bool IsForbiddenPath(string normalized)
	{
		string check = normalized.TrimEnd('/');
		foreach (string exact in ForbiddenExactPaths)
		{
			if (string.Equals(check, exact, StringComparison.OrdinalIgnoreCase))
				return true;
		}
		foreach (string prefix in ForbiddenPrefixes)
		{
			string dirName = prefix.TrimEnd('/');
			if (string.Equals(check, dirName, StringComparison.OrdinalIgnoreCase)
				|| normalized.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
			{
				return true;
			}
		}
		return false;
	}
}
