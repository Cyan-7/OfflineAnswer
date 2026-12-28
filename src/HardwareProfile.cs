using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace OfflineAnswer;

internal enum AccelerationTier { CpuOnly, ConstrainedVram, HighVram, SafeGpu }

internal sealed record GpuProbe(
	string Name, uint VendorId, long TotalVramMiB, long FreeVramMiB, bool IsDiscrete,
	long SharedMiB = 0, uint DeviceId = 0, ulong Driver = 0, long BudgetMiB = 0,
	bool Measured = true, string Device = "auto")
{
	internal long Margin => Measured ? HardwareProfile.DesktopMarginMiB : 896;
	internal long SafeVramMiB => Math.Max(0, FreeVramMiB - Margin);
	internal string PhysicalKey => $"{VendorId:X4}:{DeviceId:X4}:{Name}";
}

internal readonly record struct MemorySnapshot(
	long AvailPhysMiB,
	long TotalPhysMiB,
	long? AvailCommitMiB,
	long? TotalCommitMiB);

internal sealed record InferencePlan(
	AccelerationTier Tier, string DeviceArg, string GpuLayers, string FlashAttn,
	int FitTargetMiB, string CacheK, string CacheV, bool OffloadMmproj, bool LazyMmproj,
	bool PreloadInMemory, int EffectiveContextSize, string Summary,
	int DecodeThreads = 1, int BatchThreads = 1, int QualityFloor = 256)
{
	internal bool UseGpu => Tier != AccelerationTier.CpuOnly;
	internal bool QuantizeKvCache => CacheK == "q8_0" && CacheV == "q8_0";

	internal string[] BuildExtraArgs(bool hasMmproj, bool includeMmproj)
	{
		List<string> args = ["--n-gpu-layers", GpuLayers];
		if (DeviceArg != "auto") args.AddRange(["--device", DeviceArg]);
		if (UseGpu)
		{
			if (FlashAttn == "off" && CacheV != "f16")
				throw new InvalidOperationException("量化 V 缓存需要 Flash Attention。");
			args.AddRange(["--flash-attn", FlashAttn, "--fit", "on", "--fit-target", FitTargetMiB.ToString(),
				"--cache-type-k", CacheK, "--cache-type-v", CacheV]);
		}
		if (PreloadInMemory) args.AddRange(["--load-mode", "none", "--lazy-mode", "off"]);
		else args.AddRange(["--load-mode", "auto"]);
		if (hasMmproj && includeMmproj && !OffloadMmproj) args.Add("--no-mmproj-offload");
		return [.. args];
	}
}

internal static class HardwareProfile
{
	internal const long DesktopMarginMiB = 512;
	private const long MiB = 1024L * 1024L;
	private const uint DxgiAdapterFlagSoftware = 0x2;
	private static readonly Guid IidDxgiFactory1 = new("770aae78-f26f-4dba-a829-253c83d1b387");
	private static readonly Guid IidDxgiAdapter3 = new("645967A4-1392-4310-A798-8053CE3E93FD");

	internal static bool HasVulkanBackend(string engineDirectory)
	{
		string dll = Path.Combine(engineDirectory, "ggml-vulkan.dll");
		string systemVulkan = Path.Combine(Environment.SystemDirectory, "vulkan-1.dll");
		return File.Exists(dll) && File.Exists(systemVulkan);
	}

	internal static bool IsRemovableDrive(string path)
	{
		try
		{
			string? root = Path.GetPathRoot(Path.GetFullPath(path));
			if (string.IsNullOrEmpty(root)) return false;
			var type = new DriveInfo(root).DriveType;
			if (type == DriveType.Removable) return true;
			if (type != DriveType.Fixed || root.Length != 3 || root[1] != ':') return false;
			// Some USB disks advertise themselves as fixed. Query the bus with
			// zero access rights, falling back to ordinary mmap if not supported.
			using var volume = CreateFileW(@"\\.\" + root[..2], 0, 7, 0, 3, 0, 0);
			if (volume.IsInvalid) return false;
			byte[] descriptor = new byte[1024];
			const uint StorageQueryProperty = 0x2D1400;
			return DeviceIoControl(volume, StorageQueryProperty, new byte[12], 12, descriptor,
				descriptor.Length, out int returned, 0) && returned >= 32 &&
				BitConverter.ToUInt32(descriptor, 28) == 7; // STORAGE_DEVICE_DESCRIPTOR.BusTypeUsb
		}
		catch
		{
			return false;
		}
	}

	internal static MemorySnapshot ReadMemory()
	{
		var status = new MemoryStatusEx { Length = (uint)Marshal.SizeOf<MemoryStatusEx>() };
		if (!GlobalMemoryStatusEx(ref status))
			return new(0, 0, null, null);
		return new(
			(long)(status.AvailPhys / (ulong)MiB),
			(long)(status.TotalPhys / (ulong)MiB),
			(long)(status.AvailPageFile / (ulong)MiB),
			(long)(status.TotalPageFile / (ulong)MiB));
	}

	internal static long? AvailableCommitMiB() => ReadMemory().AvailCommitMiB;

	internal static long TotalMemoryMiB() => ReadMemory().TotalPhysMiB;

	internal static long GetAvailablePhysicalMemoryMiB() => ReadMemory().AvailPhysMiB;

	internal static List<string> StaticAdapterSignatures()
	{
		nint factory = 0;
		Guid iidFactory = IidDxgiFactory1;
		int hr = CreateDXGIFactory1(ref iidFactory, out factory);
		if (hr != 0 || factory == 0) return [];
		try
		{
			List<string> result = [];
			for (uint index = 0; index < 16; index++)
			{
				nint adapter = EnumAdapters1(factory, index);
				if (adapter == 0) break;
				try
				{
					if (!TryGetAdapterDesc1(adapter, out var desc)) continue;
					if ((desc.Flags & DxgiAdapterFlagSoftware) != 0) continue;
					long totalMiB = (long)((ulong)desc.DedicatedVideoMemory / (ulong)MiB);
					result.Add($"{desc.VendorId:X4}|{desc.DeviceId:X4}|{desc.SubSysId:X8}|{desc.Revision:X2}|{totalMiB}");
				}
				finally { Marshal.Release(adapter); }
			}
			result.Sort(StringComparer.Ordinal);
			return result;
		}
		catch { return []; }
		finally { Marshal.Release(factory); }
	}

	internal static List<GpuProbe> EnumerateAdapters()
	{
		nint factory = 0;
		Guid iidFactory = IidDxgiFactory1;
		int hr = CreateDXGIFactory1(ref iidFactory, out factory);
		if (hr != 0 || factory == 0) return [];

		try
		{
			List<GpuProbe> result = [];
			for (uint index = 0; index < 16; index++)
			{
				nint adapter = EnumAdapters1(factory, index);
				if (adapter == 0) break;
				try
				{
					if (!TryGetAdapterDesc1(adapter, out var desc)) continue;
					if ((desc.Flags & DxgiAdapterFlagSoftware) != 0) continue;

					long totalMiB = (long)((ulong)desc.DedicatedVideoMemory / (ulong)MiB);
					long budget = QueryFreeVramMiB(adapter, totalMiB);
					long shared = (long)((ulong)desc.SharedSystemMemory / (ulong)MiB);
					var (integrated, driver) = AdapterMetrics.Describe(desc.AdapterLuid);
					bool uma = integrated ?? (desc.VendorId is 0x8086 or 0x1002 && totalMiB < 1024 && shared >= 2048);
					long? used = uma ? null : AdapterMetrics.DedicatedUsageMiB(desc.AdapterLuid);
					long free = used.HasValue ? Math.Min(budget, Math.Max(0, totalMiB - used.Value)) : budget;
					result.Add(new(desc.Name, desc.VendorId, totalMiB, free, !uma, shared, desc.DeviceId, driver,
						BudgetMiB: budget, Measured: used.HasValue));
				}
				finally
				{
					Marshal.Release(adapter);
				}
			}
			return result;
		}
		catch
		{
			return [];
		}
		finally
		{
			Marshal.Release(factory);
		}
	}


	internal static bool HasValidGgufHeader(string path)
	{
		try
		{
			var info = new FileInfo(path);
			if (!info.Exists || info.Length < 24) return false;
			Span<byte> header = stackalloc byte[8];
			using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
			if (stream.Read(header) != 8) return false;
			if (header[0] != (byte)'G' || header[1] != (byte)'G' || header[2] != (byte)'U' || header[3] != (byte)'F')
				return false;
			uint version = BitConverter.ToUInt32(header[4..]);
			return version is 2 or 3;
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
		{
			return false;
		}
	}

	internal static async Task<List<GpuProbe>> DevicesAsync(string engine, CancellationToken token, string? load = null)
	{
		List<GpuProbe> Failed(string reason)
		{
			AppLog.Event("gpu_probe", new { load, reason, adapters = EnumerateAdapters().Select(a =>
				new { a.Name, a.VendorId, a.DeviceId, a.IsDiscrete }) });
			return [];
		}
		if (!HasVulkanBackend(engine)) return Failed("no_vulkan");
		using var proc = new Process { StartInfo = EngineInfo(engine) };
		proc.StartInfo.ArgumentList.Add("--list-devices");
		using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
		timeout.CancelAfter(TimeSpan.FromSeconds(8));
		try
		{
			if (!proc.Start()) return Failed("launch_failed");
			try
			{
				var stdout = proc.StandardOutput.ReadToEndAsync(timeout.Token);
				var stderr = proc.StandardError.ReadToEndAsync(timeout.Token);
				await proc.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
				var text = await stdout + "\n" + await stderr;
				if (proc.ExitCode != 0) return Failed("enumeration_failed");
				// Sample after enumeration. WDDM can still be releasing a previous
				// model's allocations at the start of a model/vision switch.
				var adapters = EnumerateAdapters();
				var listed = ParseDevices(text);
				var methods = new Dictionary<string, string>();
				var matched = MatchDevices(adapters, listed, methods);
				AppLog.Event("gpu_probe", new
				{
					load, adapters = adapters.Select(a => new { a.Name, a.VendorId, a.DeviceId, a.IsDiscrete, a.Measured,
						totalMib = a.TotalVramMiB, freeMib = a.FreeVramMiB }),
					vulkan = listed.Select(d => new { d.Device, d.Name, d.TotalMib, d.FreeMib,
						method = methods.GetValueOrDefault(d.Device), matched = matched.Any(m => m.Device == d.Device) })
				});
				return matched;
			}
			finally
			{
				try
				{
					if (!proc.HasExited)
					{
						proc.Kill(entireProcessTree: true);
						proc.WaitForExit(500);
					}
				}
				catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException) { }
			}
		}
		catch (OperationCanceledException) when (!token.IsCancellationRequested) { return Failed("timeout"); }
		catch (Exception e) when (e is IOException or System.ComponentModel.Win32Exception or InvalidOperationException) { return Failed("probe_failed"); }
	}

	internal static ProcessStartInfo EngineInfo(string engine)
	{
		var start = new ProcessStartInfo(Path.Combine(engine, "llama-server.exe"))
		{
			WorkingDirectory = engine, UseShellExecute = false, CreateNoWindow = true,
			RedirectStandardOutput = true, RedirectStandardError = true
		};
		foreach (string key in start.Environment.Keys.ToArray())
			if (key.StartsWith("LLAMA_", StringComparison.OrdinalIgnoreCase) || key.StartsWith("GGML_", StringComparison.OrdinalIgnoreCase))
				start.Environment.Remove(key);
		return start;
	}

	internal sealed record VulkanDevice(string Device, string Name, long TotalMib, long FreeMib);

	internal static List<VulkanDevice> ParseDevices(string text)
	{
		List<VulkanDevice> devices = [];
		foreach (Match m in Regex.Matches(text,
			@"(?m)^[ \t]*(Vulkan\d+):[ \t]*([^\r\n]+?)[ \t]+\((\d+) MiB,[ \t]*(\d+) MiB free\)"))
		{
			if (long.TryParse(m.Groups[3].Value, out long total) && long.TryParse(m.Groups[4].Value, out long free))
				devices.Add(new(m.Groups[1].Value, m.Groups[2].Value, total, free));
		}
		return devices;
	}

	internal static List<GpuProbe> MatchDevices(List<GpuProbe> adapters, List<VulkanDevice> listed,
		Dictionary<string, string>? methods = null)
	{
		static string Canonical(string name) => new(name.Where(char.IsLetterOrDigit).Select(char.ToUpperInvariant).ToArray());
		static string Alias(string name, uint vendor)
		{
			name = Regex.Replace(name.ToUpperInvariant(), @"\(R\)|\(TM\)|[®™]", "").Trim();
			if (vendor == 0x8086) name = Regex.Replace(name, @"\s*\([A-Z0-9-]{2,8}\s+GT[0-9]+\)$", "");
			name = Regex.Replace(name, @"\s+SERIES$", "");
			string prefix = vendor switch { 0x10DE => "NVIDIA", 0x1002 => "AMD", 0x8086 => "INTEL", _ => "" };
			return Canonical(name.StartsWith(prefix + " ", StringComparison.Ordinal) ? name[prefix.Length..] : name);
		}
		List<GpuProbe> result = [];
		foreach (var device in listed)
		{
			var matches = adapters.Where(a => Canonical(a.Name) == Canonical(device.Name)).ToArray();
			bool exact = matches.Length > 0;
			if (!exact)
				matches = adapters.Where(a => a.VendorId is 0x10DE or 0x1002 or 0x8086 &&
					Alias(a.Name, a.VendorId) == Alias(device.Name, a.VendorId)).ToArray();
			bool ambiguous = matches.Select(a => (a.VendorId, a.DeviceId, a.IsDiscrete, a.TotalVramMiB, a.Driver)).Distinct().Count() > 1;
			if (methods != null) methods[device.Device] = ambiguous ? "ambiguous" : matches.Length switch
			{
				0 => "unmatched", 1 => exact ? "exact" : "vendor_alias", _ => "identical_minimum"
			};
			if (matches.Length == 0 || ambiguous) continue;
			var a = matches.MinBy(x => x.SafeVramMiB)!;
			result.Add(a with { Device = device.Device, BudgetMiB = device.FreeMib,
				SharedMiB = matches.Min(x => x.SharedMiB), FreeVramMiB = Math.Min(a.FreeVramMiB, device.FreeMib) });
		}
		return result;
	}

	internal static InferencePlan PlanFor(GpuProbe? gpu, bool hasVulkan, bool isRemovable,
		long availPhysMiB, long modelSizeMiB, int requestedCtx, string gpuMode, long projectorMiB = 0,
		long? availCommitMiB = null)
	{
		int ctx = Math.Clamp(requestedCtx, 512, 65536);
		long work = 320 + ctx * (modelSizeMiB > 2000 ? 72L : 48L) / 1024;
		long effectiveAvail = availCommitMiB.HasValue ? Math.Min(availPhysMiB, availCommitMiB.Value) : availPhysMiB;
		bool preload = isRemovable && effectiveAvail > modelSizeMiB + projectorMiB + work + 2048;
		string cpu = gpuMode == "cpu" ? "CPU" : !hasVulkan ? "CPU · 无 Vulkan" :
			gpu is null ? "CPU · 无兼容 GPU" : $"{gpu.Name} · 显存不足已回退 CPU";
		var fallback = new InferencePlan(AccelerationTier.CpuOnly, "none", "0", "off", 0,
			"f16", "f16", false, true, preload, ctx, cpu);
		if (gpuMode == "cpu" || !hasVulkan || gpu is null || modelSizeMiB <= 0) return fallback;
		bool uma = !gpu.IsDiscrete;
		long safe = uma ? Math.Min(gpu.SharedMiB, Math.Max(0, effectiveAvail - 2560 - projectorMiB)) : gpu.SafeVramMiB;
		if (uma && (safe < modelSizeMiB + 640 || effectiveAvail < modelSizeMiB + projectorMiB + 3072)) return fallback;
		if (!uma && safe < Math.Max(900, modelSizeMiB * 45 / 100) && gpuMode != "gpu") return fallback;

		// --fit sees a process budget. Reserve the gap to the OS-wide free memory too.
		int target = (int)Math.Clamp(gpu.BudgetMiB - safe, 512, 1048576);
		if (!uma && gpu.Measured && safe >= modelSizeMiB + work)
		{
			bool visionFits = safe >= modelSizeMiB + work + projectorMiB + (projectorMiB > 0 ? 256 : 0);
			return new(AccelerationTier.HighVram, gpu.Device, "all", "on", target, "f16", "f16",
				visionFits, !visionFits || isRemovable, preload, ctx, $"{gpu.Name} · Vulkan");
		}
		return new(AccelerationTier.ConstrainedVram, gpu.Device, "auto", "auto", target, "q8_0", "q8_0",
			false, true, preload && !uma, Math.Min(4096, ctx), $"{gpu.Name} · Vulkan (省显存)");
	}

	private static long QueryFreeVramMiB(nint adapter, long totalMiB)
	{
		Guid iidAdapter3 = IidDxgiAdapter3;
		int hr = Marshal.QueryInterface(adapter, ref iidAdapter3, out nint adapter3);
		if (hr != 0 || adapter3 == 0)
			return Math.Max(0, totalMiB - 384);

		try
		{
			var info = new DxgiVideoMemoryInfo();
			int queryHr = QueryVideoMemoryInfo(adapter3, 0, 0, out info);
			if (queryHr != 0 || info.Budget == 0)
				return Math.Max(0, totalMiB - 384);

			long freeBytes = info.Budget > info.CurrentUsage ? (long)(info.Budget - info.CurrentUsage) : 0;
			return freeBytes / MiB;
		}
		finally
		{
			Marshal.Release(adapter3);
		}
	}

	private static unsafe nint EnumAdapters1(nint factory, uint index)
	{
		// IDXGIFactory1::EnumAdapters1 is vtable slot 12
		var vtable = *(nint**)factory;
		var fn = (delegate* unmanaged[Stdcall]<nint, uint, out nint, int>)vtable[12];
		int hr = fn(factory, index, out nint adapter);
		return hr == 0 ? adapter : 0;
	}

	private static unsafe bool TryGetAdapterDesc1(nint adapter, out DxgiAdapterDesc1 desc)
	{
		// IDXGIAdapter1::GetDesc1 is vtable slot 10
		var vtable = *(nint**)adapter;
		var fn = (delegate* unmanaged[Stdcall]<nint, out DxgiAdapterDesc1, int>)vtable[10];
		desc = default;
		return fn(adapter, out desc) == 0;
	}

	private static unsafe int QueryVideoMemoryInfo(nint adapter3, uint nodeIndex, uint segmentGroup, out DxgiVideoMemoryInfo info)
	{
		// IDXGIAdapter3::QueryVideoMemoryInfo is vtable slot 14
		var vtable = *(nint**)adapter3;
		var fn = (delegate* unmanaged[Stdcall]<nint, uint, uint, out DxgiVideoMemoryInfo, int>)vtable[14];
		info = default;
		return fn(adapter3, nodeIndex, segmentGroup, out info);
	}

	[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
	private unsafe struct DxgiAdapterDesc1
	{
		public fixed char Description[128];
		public string Name { get { fixed (char* p = Description) return new string(p, 0, 128).TrimEnd('\0', ' '); } }
		public uint VendorId;
		public uint DeviceId;
		public uint SubSysId;
		public uint Revision;
		public nuint DedicatedVideoMemory;
		public nuint DedicatedSystemMemory;
		public nuint SharedSystemMemory;
		public long AdapterLuid;
		public uint Flags;
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct DxgiVideoMemoryInfo
	{
		public ulong Budget;
		public ulong CurrentUsage;
		public ulong AvailableForReservation;
		public ulong CurrentReservation;
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct MemoryStatusEx
	{
		public uint Length;
		public uint MemoryLoad;
		public ulong TotalPhys;
		public ulong AvailPhys;
		public ulong TotalPageFile;
		public ulong AvailPageFile;
		public ulong TotalVirtual;
		public ulong AvailVirtual;
		public ulong AvailExtendedVirtual;
	}

	[DllImport("dxgi.dll")]
	private static extern int CreateDXGIFactory1(ref Guid riid, out nint factory);

	[DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
	private static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFileW(string path,
		uint access, uint share, nint security, uint disposition, uint flags, nint template);

	[DllImport("kernel32.dll")]
	private static extern bool DeviceIoControl(Microsoft.Win32.SafeHandles.SafeFileHandle volume,
		uint code, byte[] input, int inputSize, [Out] byte[] output, int outputSize, out int bytes, nint overlapped);

	[DllImport("kernel32.dll", SetLastError = true)]
	private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx buffer);
}
