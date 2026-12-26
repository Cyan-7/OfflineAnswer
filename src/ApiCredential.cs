using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace OfflineAnswer;

internal interface ICredentialStore
{
	string? Read(string target);
	bool Write(string target, string secret);
	bool Delete(string target);
}

internal sealed class WindowsCredentialStore : ICredentialStore
{
	[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
	private struct Credential
	{
		public uint Flags, Type;
		public string TargetName;
		public nint Comment;
		public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
		public uint Size;
		public nint Blob;
		public uint Persist, Count;
		public nint Attributes, Alias;
		public string UserName;
	}

	public string? Read(string target)
	{
		if (!CredReadW(target, 1, 0, out var pointer)) return null;
		try
		{
			var value = Marshal.PtrToStructure<Credential>(pointer);
			return Marshal.PtrToStringUni(value.Blob, (int)value.Size / 2);
		}
		finally { CredFree(pointer); }
	}

	public bool Write(string target, string secret)
	{
		var value = new Credential
		{
			Type = 1,
			TargetName = target,
			UserName = "OfflineAnswer",
			Size = (uint)secret.Length * 2,
			Blob = Marshal.StringToCoTaskMemUni(secret),
			Persist = 2
		};
		try
		{
			return CredWriteW(ref value, 0);
		}
		finally { Marshal.ZeroFreeCoTaskMemUnicode(value.Blob); }
	}

	public bool Delete(string target) => CredDeleteW(target, 1, 0);

	[DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
	private static extern bool CredReadW(string name, uint type, uint flags, out nint credential);
	[DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
	private static extern bool CredWriteW(ref Credential credential, uint flags);
	[DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
	private static extern bool CredDeleteW(string name, uint type, uint flags);
	[DllImport("advapi32.dll")]
	private static extern void CredFree(nint credential);
}

internal static class ApiCredential
{
	private const string TargetPrefix = "OfflineAnswer/OnlineApi/";
	private const string LegacyOnlineTarget = "OfflineAnswer/OnlineApi";
	private const string LegacyDeepSeekTarget = "OfflineAnswer/DeepSeek";

	private static readonly Dictionary<string, string> sessionKeys = new(StringComparer.OrdinalIgnoreCase);
	private static readonly object sync = new();

	internal static ICredentialStore Store { get; set; } = new WindowsCredentialStore();

	internal static string TargetFor(string normalizedBaseUrl)
	{
		string canonical = normalizedBaseUrl.Trim().TrimEnd('/').ToLowerInvariant();
		string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)))[..16];
		return TargetPrefix + hash;
	}

	internal static string? Read(string normalizedBaseUrl)
	{
		if (string.IsNullOrWhiteSpace(normalizedBaseUrl)) return null;
		string key = normalizedBaseUrl.Trim().TrimEnd('/');
		lock (sync)
		{
			if (sessionKeys.TryGetValue(key, out string? cached) && !string.IsNullOrEmpty(cached))
				return cached;
		}
		string? stored = Store.Read(TargetFor(key));
		if (!string.IsNullOrEmpty(stored))
			return stored;

		// Legacy migration applies ONLY to the original default DeepSeek endpoint.
		if (string.Equals(key, AppSettings.DefaultOnlineBaseUrl, StringComparison.OrdinalIgnoreCase))
			return Store.Read(LegacyOnlineTarget) ?? Store.Read(LegacyDeepSeekTarget);

		return null;
	}

	internal static bool HasCredential(string normalizedBaseUrl) =>
		!string.IsNullOrEmpty(Read(normalizedBaseUrl));

	internal static bool Write(string normalizedBaseUrl, string key, bool persist = true)
	{
		if (string.IsNullOrWhiteSpace(normalizedBaseUrl)) return false;
		if (key.Length is 0 or > 1280 || key.Any(c => c <= ' ' || c > '~')) return false;

		string endpoint = normalizedBaseUrl.Trim().TrimEnd('/');
		if (!persist)
		{
			lock (sync) sessionKeys[endpoint] = key;
			return true;
		}

		// Only update session cache after persistence succeeds; failure must not alter active session key.
		if (!Store.Write(TargetFor(endpoint), key))
			return false;

		lock (sync) sessionKeys.Remove(endpoint);
		return true;
	}

	internal static bool Delete(string normalizedBaseUrl)
	{
		if (string.IsNullOrWhiteSpace(normalizedBaseUrl)) return false;
		string endpoint = normalizedBaseUrl.Trim().TrimEnd('/');
		lock (sync) sessionKeys.Remove(endpoint);
		return Store.Delete(TargetFor(endpoint));
	}

	internal static void ClearSessionCache()
	{
		lock (sync) sessionKeys.Clear();
	}
}
