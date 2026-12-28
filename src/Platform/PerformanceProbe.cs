using System.Runtime.InteropServices;

namespace OfflineAnswer;

internal readonly record struct CpuTopology(int Logical, int Physical, int Performance)
{
	internal static CpuTopology Read()
	{
		int logical = Environment.ProcessorCount;
		uint bytes = 0;
		GetLogicalProcessorInformationEx(0, null, ref bytes); // RelationProcessorCore
		if (bytes is > 0 and < 1048576)
		{
			byte[] data = new byte[bytes];
			if (GetLogicalProcessorInformationEx(0, data, ref bytes))
			{
				List<byte> classes = [];
				for (int offset = 0; offset + 10 <= bytes;)
				{
					int length = BitConverter.ToInt32(data, offset + 4);
					if (length < 10 || length > bytes - offset) break;
					classes.Add(data[offset + 9]); // PROCESSOR_RELATIONSHIP.EfficiencyClass
					offset += length;
				}
				if (classes.Count > 0)
				{
					byte highest = classes.Max();
					return new(logical, Math.Min(logical, classes.Count), Math.Min(logical, classes.Count(c => c == highest)));
				}
			}
		}
		return new(logical, AppSettings.AutoThreads, AppSettings.AutoThreads);
	}

	internal (int Decode, int Batch) Threads(int manual, bool fullyOffloaded)
	{
		int available = Math.Max(1, Logical);
		if (manual > 0) return (Math.Min(manual, available), Math.Min(manual, available));
		int room = available > 3 ? available - 1 : available;
		int decode = fullyOffloaded ? Math.Clamp((Performance + 1) / 2, 2, 4)
			: Math.Clamp(Math.Max(Performance, Math.Min(Physical, 4)), 1, 8);
		return (Math.Min(decode, room), Math.Clamp(Physical, 1, Math.Min(room, 16)));
	}

	[DllImport("kernel32.dll")]
	private static extern bool GetLogicalProcessorInformationEx(int relationship, [Out] byte[]? buffer, ref uint bytes);
}

internal static class AdapterMetrics
{
	// DXCoreAdapterProperty.IsIntegrated and DriverVersion. Match the DXGI adapter
	// by its current LUID only. LUIDs change at reboot and are not profile IDs.
	internal static unsafe (bool? Integrated, ulong Driver) Describe(long luid)
	{
		Guid factoryId = new("78ee5945-c36e-4b13-a669-005dd11c0f06");
		Guid adapterId = new("f0db4c7f-fe5a-42a2-bd62-f2a6cf6fc83e");
		nint factory = 0, adapter = 0;
		try
		{
			if (DXCoreCreateAdapterFactory(ref factoryId, out factory) != 0) return default;
			var find = (delegate* unmanaged[Stdcall]<nint, long*, Guid*, nint*, int>)(*(nint**)factory)[4];
			if (find(factory, &luid, &adapterId, &adapter) != 0) return default;
			var read = (delegate* unmanaged[Stdcall]<nint, uint, nuint, void*, int>)(*(nint**)adapter)[6];
			ulong driver = 0;
			byte integrated = 0;
			if (read(adapter, 1, sizeof(ulong), &driver) != 0) driver = 0;
			return (read(adapter, 12, sizeof(byte), &integrated) == 0 ? integrated != 0 : null, driver);
		}
		catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { return default; }
		finally
		{
			if (adapter != 0) Marshal.Release(adapter);
			if (factory != 0) Marshal.Release(factory);
		}
	}

	// DXGI Budget - CurrentUsage is per process. Include usage from other apps
	// through Windows' adapter-wide gauge, including on AMD and Intel hardware.
	internal static long? DedicatedUsageMiB(long luid)
	{
		nint query = 0;
		try
		{
			string instance = $"luid_0x{(uint)(luid >> 32):X8}_0x{(uint)luid:X8}_phys_0";
			if (PdhOpenQueryW(null, 0, out query) != 0 ||
				PdhAddEnglishCounterW(query, $@"\GPU Adapter Memory({instance})\Dedicated Usage", 0, out nint counter) != 0 ||
				PdhCollectQueryData(query) != 0 ||
				PdhGetFormattedCounterValue(counter, 0x400, 0, out var value) != 0 ||
				value.Status > 1 || value.Bytes < 0) return null;
			return value.Bytes / (1024 * 1024);
		}
		catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { return null; }
		finally { if (query != 0) PdhCloseQuery(query); }
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct CounterValue { public uint Status; public long Bytes; }

	[DllImport("dxcore.dll"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
	private static extern int DXCoreCreateAdapterFactory(ref Guid id, out nint factory);
	[DllImport("pdh.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
	private static extern int PdhOpenQueryW(string? file, nint user, out nint query);
	[DllImport("pdh.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
	private static extern int PdhAddEnglishCounterW(nint query, string path, nint user, out nint counter);
	[DllImport("pdh.dll")]
	private static extern int PdhCollectQueryData(nint query);
	[DllImport("pdh.dll")]
	private static extern int PdhGetFormattedCounterValue(nint counter, uint format, nint type, out CounterValue value);
	[DllImport("pdh.dll")]
	private static extern int PdhCloseQuery(nint query);
}
