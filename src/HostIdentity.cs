using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace OfflineAnswer;

internal sealed record HostIdentityInfo(string Id, string Source);

// Combines MachineGuid with volume serial and static hardware traits so cloned
// lab images remain distinguishable and no raw machine identifiers leave disk.
internal static class HostIdentity
{
	private const string Salt = "OfflineAnswer-Host-v1|";
	private static readonly Lazy<HostIdentityInfo> Cached = new(ReadCurrent);

	internal static HostIdentityInfo Current => Cached.Value;

	internal static string Compute(string? machineGuid, uint volumeSerial, string hardwareSummary, out string source)
	{
		string normalizedGuid = string.IsNullOrWhiteSpace(machineGuid) ? "" : machineGuid.Trim().ToLowerInvariant();
		source = normalizedGuid.Length > 0 ? "machine_guid_hw" : "hardware_fallback";
		string payload = $"{Salt}{source}|{normalizedGuid}|{volumeSerial:X8}|{hardwareSummary}";
		return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload)))[..16];
	}

	private static HostIdentityInfo ReadCurrent()
	{
		string? guid = ReadMachineGuid();
		uint serial = ReadSystemVolumeSerial();
		string hw = ReadHardwareSummary();
		string id = Compute(guid, serial, hw, out string source);
		return new(id, source);
	}

	private static string? ReadMachineGuid()
	{
		try
		{
			return Microsoft.Win32.Registry.GetValue(
				@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Cryptography",
				"MachineGuid",
				null) as string;
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
		{
			return null;
		}
	}

	private static uint ReadSystemVolumeSerial()
	{
		try
		{
			string? root = Path.GetPathRoot(Environment.SystemDirectory);
			if (string.IsNullOrEmpty(root)) return 0;
			return GetVolumeInformationW(root, null, 0, out uint serial, out _, out _, null, 0) ? serial : 0;
		}
		catch (Exception)
		{
			return 0;
		}
	}

	private static string ReadHardwareSummary()
	{
		string proc = Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER") ?? "";
		var cpu = CpuTopology.Read();
		long totalRam = HardwareProfile.TotalMemoryMiB();
		string adapters = string.Join(";", HardwareProfile.StaticAdapterSignatures());
		return $"{proc}|{cpu.Logical},{cpu.Physical},{cpu.Performance}|{totalRam}|{adapters}";
	}

	[DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
	private static extern bool GetVolumeInformationW(
		string rootPathName,
		StringBuilder? volumeNameBuffer,
		int volumeNameSize,
		out uint volumeSerialNumber,
		out uint maximumComponentLength,
		out uint fileSystemFlags,
		StringBuilder? fileSystemNameBuffer,
		int fileSystemNameSize);
}
