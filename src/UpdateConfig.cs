using System.Text;
using System.Text.Json;

namespace OfflineAnswer;

internal static class UpdateConfig
{
	// GitHub repository hosting releases and update-manifest.json.
	internal const string DefaultRepository = "Cyan-7/OfflineAnswer";

	internal const string ManifestAssetName = "update-manifest.json";

	// Optional ECDSA P-256 public key (SPKI PEM). When non-empty, manifest signature verification is mandatory.
	internal const string ManifestPublicKeyPem = "";

	// Prepend your own Cloudflare Worker or reverse-proxy URL here. Empty string "" means direct GitHub fallback.
	internal static readonly string[] DefaultMirrorPrefixes =
	[
		"https://dl.cyanhost.me/",
		"https://gh-proxy.com/",
		"https://ghfast.top/",
		""
	];

	internal const string OverrideManifestEnvVar = "OFFLINEANSWER_UPDATE_MANIFEST_URL";
	internal const string ForceUpdateEnvVar = "OFFLINEANSWER_UPDATE_FORCE";
	internal const string MirrorsCacheFileName = "update-mirrors.json";
	internal const int MaxDynamicMirrors = 8;

	private static readonly UTF8Encoding Utf8NoBom = new(false);

	internal static bool IsPlaceholderRepository(string? repository)
	{
		if (string.IsNullOrWhiteSpace(repository))
			return true;

		string trimmed = repository.Trim();
		if (trimmed.StartsWith("OWNER/", StringComparison.OrdinalIgnoreCase))
			return true;

		string[] parts = trimmed.Split('/');
		if (parts.Length != 2)
			return true;

		foreach (string part in parts)
		{
			if (part.Length == 0 || part is "." or "..")
				return true;
			foreach (char ch in part)
			{
				if (!char.IsAsciiLetterOrDigit(ch) && ch is not '-' and not '_' and not '.')
					return true;
			}
		}
		return false;
	}

	internal static string GetCanonicalManifestUrl(string repository) =>
		$"https://github.com/{repository.Trim()}/releases/latest/download/{ManifestAssetName}";

	internal static string? GetOverrideManifestUrl()
	{
		string? value = Environment.GetEnvironmentVariable(OverrideManifestEnvVar);
		return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
	}

	internal static bool ShouldRunAutoUpdate(bool disableFlag, string? repository = null)
	{
		if (disableFlag)
			return false;

		if (GetOverrideManifestUrl() is not null)
			return true;

		string targetRepo = repository ?? DefaultRepository;
		if (IsPlaceholderRepository(targetRepo))
		{
			AppLog.Write("自动更新仓库地址仍为占位符，本次跳过更新检查。");
			return false;
		}

		string baseDir = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
		bool isPortableLayout = Path.GetFileName(baseDir).Equals(".offlineanswer", StringComparison.OrdinalIgnoreCase);
		bool forceEnabled = string.Equals(Environment.GetEnvironmentVariable(ForceUpdateEnvVar), "1", StringComparison.Ordinal);
		return isPortableLayout || forceEnabled;
	}

	internal static bool TryValidateUrl(string? raw, bool allowLoopbackHttp, out Uri uri)
	{
		uri = null!;
		if (string.IsNullOrWhiteSpace(raw))
			return false;

		string trimmed = raw.Trim();
		if (!Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? parsed)
			|| string.IsNullOrWhiteSpace(parsed.Host)
			|| !string.IsNullOrEmpty(parsed.UserInfo))
		{
			return false;
		}

		if (parsed.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase))
		{
			uri = parsed;
			return true;
		}

		if (allowLoopbackHttp
			&& parsed.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase)
			&& parsed.IsLoopback)
		{
			uri = parsed;
			return true;
		}

		return false;
	}

	internal static bool TryValidateMirrorPrefix(string? prefix)
	{
		if (prefix is null)
			return false;

		string trimmed = prefix.Trim();
		if (trimmed.Length == 0)
			return true;

		string probe = trimmed.Contains("{url}", StringComparison.Ordinal)
			? trimmed.Replace("{url}", "https://github.com/example/repo/releases/latest/download/update-manifest.json", StringComparison.Ordinal)
			: trimmed;
		return TryValidateUrl(probe, allowLoopbackHttp: false, out _);
	}

	internal static string ApplyMirrorPrefix(string prefix, string canonicalUrl)
	{
		string trimmed = prefix.Trim();
		if (trimmed.Length == 0)
			return canonicalUrl;

		if (trimmed.Contains("{url}", StringComparison.Ordinal))
			return trimmed.Replace("{url}", canonicalUrl, StringComparison.Ordinal);

		return trimmed.TrimEnd('/') + "/" + canonicalUrl;
	}

	internal static string[] BuildCandidateUrls(
		string canonicalUrl,
		IEnumerable<string> mirrorPrefixes,
		bool allowLoopbackHttp)
	{
		if (!TryValidateUrl(canonicalUrl, allowLoopbackHttp, out Uri canonicalUri))
			return [];

		if (allowLoopbackHttp
			&& canonicalUri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase)
			&& canonicalUri.IsLoopback)
		{
			return [canonicalUri.AbsoluteUri];
		}

		var results = new List<string>();
		var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

		foreach (string prefix in mirrorPrefixes)
		{
			if (!TryValidateMirrorPrefix(prefix))
				continue;

			string candidate = ApplyMirrorPrefix(prefix, canonicalUrl);
			if (TryValidateUrl(candidate, allowLoopbackHttp: false, out _) && seen.Add(candidate))
				results.Add(candidate);
		}

		if (seen.Add(canonicalUrl))
			results.Add(canonicalUrl);

		return [.. results];
	}

	internal static string MirrorsCachePath(string runtimeDir) =>
		Path.Combine(runtimeDir, MirrorsCacheFileName);

	internal static string[] LoadDynamicMirrors(string runtimeDir)
	{
		string path = MirrorsCachePath(runtimeDir);
		try
		{
			if (!File.Exists(path))
				return [];

			string json = File.ReadAllText(path, Encoding.UTF8);
			string[]? raw = JsonSerializer.Deserialize<string[]>(json);
			if (raw is null || raw.Length == 0)
				return [];

			return FilterValidRemoteMirrors(raw);
		}
		catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
		{
			return [];
		}
	}

	internal static void SaveDynamicMirrors(string runtimeDir, IEnumerable<string> mirrors)
	{
		string[] valid = FilterValidRemoteMirrors(mirrors);
		if (valid.Length == 0)
			return;

		string path = MirrorsCachePath(runtimeDir);
		string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
		try
		{
			Directory.CreateDirectory(runtimeDir);
			string json = JsonSerializer.Serialize(valid, new JsonSerializerOptions { WriteIndented = true });
			File.WriteAllText(temporary, json, Utf8NoBom);
			File.Move(temporary, path, overwrite: true);
		}
		catch (Exception error) when (error is IOException or UnauthorizedAccessException)
		{
			AppLog.Write($"保存更新镜像缓存失败：{error.Message}");
		}
		finally
		{
			if (File.Exists(temporary))
			{
				try { File.Delete(temporary); }
				catch { }
			}
		}
	}

	internal static string[] FilterValidRemoteMirrors(IEnumerable<string> mirrors)
	{
		var results = new List<string>();
		var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		foreach (string raw in mirrors)
		{
			if (raw is null)
				continue;
			string trimmed = raw.Trim();
			if (trimmed.Length == 0)
				continue;
			if (!TryValidateMirrorPrefix(trimmed))
				continue;
			if (seen.Add(trimmed))
			{
				results.Add(trimmed);
				if (results.Count >= MaxDynamicMirrors)
					break;
			}
		}
		return [.. results];
	}
}
