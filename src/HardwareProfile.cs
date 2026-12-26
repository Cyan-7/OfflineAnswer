using System.Runtime.InteropServices;

namespace OfflineAnswer;

internal enum AccelerationTier
{
	CpuOnly,
	ConstrainedVram,
	HighVram
}

internal sealed record GpuProbe(
	string Name,
	uint VendorId,
	long TotalVramMiB,
	long FreeVramMiB,
	bool IsDiscrete)
{
	internal long SafeVramMiB => Math.Max(0, FreeVramMiB - HardwareProfile.DesktopMarginMiB);
}

internal sealed record InferencePlan(
	AccelerationTier Tier,
	bool UseGpu,
	string DeviceArg,
	string GpuLayers,
	string FlashAttn,
	bool UseFit,
	int FitTargetMiB,
	int FitCtx,
	bool QuantizeKvCache,
	bool OffloadMmproj,
	bool LazyMmproj,
	bool PreloadInMemory,
	int EffectiveContextSize,
	string Summary)
{
	internal string[] BuildExtraArgs(bool hasMmproj, bool includeMmproj)
	{
		var args = new List<string>();
		if (!UseGpu)
		{
			args.Add("--device");
			args.Add("none");
			args.Add("--n-gpu-layers");
			args.Add("0");
		}
		else
		{
			args.Add("--n-gpu-layers");
			args.Add(GpuLayers);
			args.Add("--flash-attn");
			args.Add(FlashAttn);
			if (UseFit)
			{
				args.Add("--fit");
				args.Add("on");
				args.Add("--fit-target");
				args.Add(FitTargetMiB.ToString());
				if (FitCtx > 0)
				{
					args.Add("--fit-ctx");
					args.Add(FitCtx.ToString());
				}
			}
			else
			{
				args.Add("--fit");
				args.Add("off");
			}
			if (QuantizeKvCache)
			{
				args.Add("--cache-type-k");
				args.Add("q8_0");
				args.Add("--cache-type-v");
				args.Add("q8_0");
			}
		}

		if (PreloadInMemory)
		{
			args.Add("--load-mode");
			args.Add("none");
			args.Add("--lazy-mode");
			args.Add("off");
		}
		else
		{
			args.Add("--load-mode");
			args.Add("auto");
		}

		if (hasMmproj && includeMmproj && !OffloadMmproj)
		{
			args.Add("--no-mmproj-offload");
		}

		return args.ToArray();
	}
}

internal static class HardwareProfile
{
	internal const long DesktopMarginMiB = 512;
	private const long HighVramThresholdMiB = 4500;
	private const long MinGpuVramThresholdMiB = 900;
	private const long RemovableHeadroomMiB = 2048;
	private const long MiB = 1024L * 1024L;
	private const uint DxgiAdapterFlagSoftware = 0x2;
	private const uint VendorNvidia = 0x10DE;
	private const uint VendorAmd = 0x1002;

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
			return new DriveInfo(root).DriveType == DriveType.Removable;
		}
		catch
		{
			return false;
		}
	}

	internal static long GetAvailablePhysicalMemoryMiB()
	{
		var status = new MemoryStatusEx { Length = (uint)Marshal.SizeOf<MemoryStatusEx>() };
		return GlobalMemoryStatusEx(ref status) ? (long)(status.AvailPhys / (ulong)MiB) : 0;
	}

	internal static GpuProbe? ProbeBestGpu()
	{
		nint factory = 0;
		Guid iidFactory = IidDxgiFactory1;
		int hr = CreateDXGIFactory1(ref iidFactory, out factory);
		if (hr != 0 || factory == 0) return null;

		try
		{
			GpuProbe? best = null;
			for (uint index = 0; index < 16; index++)
			{
				nint adapter = EnumAdapters1(factory, index);
				if (adapter == 0) break;
				try
				{
					if (!TryGetAdapterDesc1(adapter, out var desc)) continue;
					if ((desc.Flags & DxgiAdapterFlagSoftware) != 0) continue;

					long totalMiB = (long)((ulong)desc.DedicatedVideoMemory / (ulong)MiB);
					long freeMiB = QueryFreeVramMiB(adapter, totalMiB);
					bool discrete = desc.VendorId is VendorNvidia or VendorAmd && totalMiB >= 512;
					string name = desc.Description?.Trim() ?? "GPU";
					var candidate = new GpuProbe(name, desc.VendorId, totalMiB, freeMiB, discrete);

					if (best is null
						|| (candidate.IsDiscrete && !best.IsDiscrete)
						|| (candidate.IsDiscrete == best.IsDiscrete && candidate.TotalVramMiB > best.TotalVramMiB))
					{
						best = candidate;
					}
				}
				finally
				{
					Marshal.Release(adapter);
				}
			}
			return best;
		}
		catch
		{
			return null;
		}
		finally
		{
			Marshal.Release(factory);
		}
	}

	internal static InferencePlan Resolve(
		string engineDirectory,
		string modelPath,
		int requestedContextSize,
		string gpuMode)
	{
		bool hasVulkan = HasVulkanBackend(engineDirectory);
		bool isRemovable = IsRemovableDrive(modelPath);
		long availPhysMiB = GetAvailablePhysicalMemoryMiB();
		long modelSizeMiB = 0;
		try
		{
			if (File.Exists(modelPath))
				modelSizeMiB = new FileInfo(modelPath).Length / MiB;
		}
		catch { }

		GpuProbe? gpu = hasVulkan ? ProbeBestGpu() : null;
		return PlanFor(gpu, hasVulkan, isRemovable, availPhysMiB, modelSizeMiB, requestedContextSize, gpuMode);
	}

	internal static InferencePlan PlanFor(
		GpuProbe? gpu,
		bool hasVulkan,
		bool isRemovable,
		long availPhysMiB,
		long modelSizeMiB,
		int requestedCtx,
		string gpuMode)
	{
		string mode = (gpuMode ?? "auto").Trim().ToLowerInvariant();
		bool preloadInMemory = isRemovable && availPhysMiB > modelSizeMiB + RemovableHeadroomMiB;
		int normalizedCtx = Math.Clamp(requestedCtx, 512, 65536);

		if (mode == "cpu" || !hasVulkan || gpu is null)
		{
			string reason = mode == "cpu"
				? "CPU"
				: !hasVulkan ? "CPU · 无 Vulkan" : "CPU · 无兼容 GPU";
			return new InferencePlan(
				Tier: AccelerationTier.CpuOnly,
				UseGpu: false,
				DeviceArg: "none",
				GpuLayers: "0",
				FlashAttn: "off",
				UseFit: false,
				FitTargetMiB: 0,
				FitCtx: 0,
				QuantizeKvCache: false,
				OffloadMmproj: false,
				LazyMmproj: true,
				PreloadInMemory: preloadInMemory,
				EffectiveContextSize: normalizedCtx,
				Summary: reason);
		}

		long safeVram = gpu.SafeVramMiB;
		if (safeVram >= HighVramThresholdMiB)
		{
			return new InferencePlan(
				Tier: AccelerationTier.HighVram,
				UseGpu: true,
				DeviceArg: "auto",
				GpuLayers: "all",
				FlashAttn: "on",
				UseFit: true,
				FitTargetMiB: (int)DesktopMarginMiB,
				FitCtx: 0,
				QuantizeKvCache: false,
				OffloadMmproj: true,
				LazyMmproj: isRemovable,
				PreloadInMemory: preloadInMemory,
				EffectiveContextSize: normalizedCtx,
				Summary: $"{gpu.Name} · Vulkan");
		}

		if (safeVram >= MinGpuVramThresholdMiB || (mode == "gpu" && gpu.TotalVramMiB >= 1536))
		{
			int constrainedCtx = Math.Min(normalizedCtx, 4096);
			return new InferencePlan(
				Tier: AccelerationTier.ConstrainedVram,
				UseGpu: true,
				DeviceArg: "auto",
				GpuLayers: "auto",
				FlashAttn: "auto",
				UseFit: true,
				FitTargetMiB: (int)DesktopMarginMiB,
				FitCtx: Math.Min(constrainedCtx, 2048),
				QuantizeKvCache: true,
				OffloadMmproj: false,
				LazyMmproj: true,
				PreloadInMemory: preloadInMemory,
				EffectiveContextSize: constrainedCtx,
				Summary: $"{gpu.Name} · Vulkan (省显存)");
		}

		return new InferencePlan(
			Tier: AccelerationTier.CpuOnly,
			UseGpu: false,
			DeviceArg: "none",
			GpuLayers: "0",
			FlashAttn: "off",
			UseFit: false,
			FitTargetMiB: 0,
			FitCtx: 0,
			QuantizeKvCache: false,
			OffloadMmproj: false,
			LazyMmproj: true,
			PreloadInMemory: preloadInMemory,
			EffectiveContextSize: normalizedCtx,
			Summary: $"{gpu.Name} · 显存不足已回退 CPU");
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
	private struct DxgiAdapterDesc1
	{
		[MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
		public string Description;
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

	[DllImport("kernel32.dll", SetLastError = true)]
	private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx buffer);
}
