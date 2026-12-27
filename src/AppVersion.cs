using System.Reflection;

namespace OfflineAnswer;

internal static class AppVersion
{
	internal static readonly Version Current = ResolveCurrent();
	internal static readonly string CurrentText = Format(Current);

	private static Version ResolveCurrent()
	{
		Assembly assembly = typeof(AppVersion).Assembly;
		string? informational = assembly
			.GetCustomAttribute<AssemblyInformationalVersionAttribute>()
			?.InformationalVersion;
		if (TryParse(informational, out Version parsed))
			return parsed;

		Version? asmVersion = assembly.GetName().Version;
		return Normalize(asmVersion ?? throw new InvalidOperationException("程序缺少版本信息。"));
	}

	internal static bool TryParse(string? raw, out Version version)
	{
		version = new Version(0, 0, 0);
		if (string.IsNullOrWhiteSpace(raw))
			return false;

		string text = raw.Trim();
		if (text.StartsWith('v') || text.StartsWith('V'))
			text = text[1..];

		int plus = text.IndexOf('+');
		if (plus >= 0)
			text = text[..plus];

		// Reject pre-release tags so pre-releases never auto-push to stable users.
		if (text.Length == 0 || text.Contains('-'))
			return false;

		string[] parts = text.Split('.');
		if (parts.Length is < 2 or > 4)
			return false;

		int[] nums = new int[4];
		for (int i = 0; i < parts.Length; i++)
		{
			if (parts[i].Length == 0 || !int.TryParse(parts[i], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out nums[i]) || nums[i] < 0)
				return false;
		}

		version = new Version(nums[0], nums[1], parts.Length >= 3 ? nums[2] : 0);
		return true;
	}

	internal static Version Normalize(Version version) =>
		new(Math.Max(0, version.Major), Math.Max(0, version.Minor), Math.Max(0, version.Build));

	internal static string Format(Version version)
	{
		Version normalized = Normalize(version);
		return $"{normalized.Major}.{normalized.Minor}.{normalized.Build}";
	}

	internal static bool IsNewer(Version candidate, Version current) =>
		Normalize(candidate) > Normalize(current);
}
