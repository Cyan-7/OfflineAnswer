namespace OfflineAnswer;

internal sealed record PlanCandidate(InferencePlan Plan, string Machine, GpuProbe? Gpu, long AvailableMiB)
{
	private string Device => Gpu is null ? "cpu" :
		$"{Gpu.Name}|{Gpu.VendorId}|{Gpu.DeviceId}|{Gpu.Driver}|{Gpu.TotalVramMiB}";
	private string Key(string suffix) => RuntimeProfileStore.Hash($"{Machine}|{Device}|{suffix}");
	internal string Stats(bool image) =>
		Key($"{Plan.Tier}|{Plan.DecodeThreads}|{Plan.BatchThreads}|{Plan.CacheK}|{Plan.CacheV}|{Plan.EffectiveContextSize}|{Plan.OffloadMmproj}|{(Plan.GpuLayers == "auto" ? Plan.FitTargetMiB / 512 : 0)}|{image}");

	internal string Fault(EngineFault fault, bool image) => fault switch
	{
		EngineFault.FlashAttention => Key("flash"),
		EngineFault.Device => Key("device"),
		_ => Key($"launch|{Plan.Tier}|{image}")
	};

	internal IEnumerable<string> Risks(bool image)
	{
		if (!Plan.UseGpu) yield break;
		yield return Fault(EngineFault.Device, image);
		if (Plan.FlashAttn != "off") yield return Fault(EngineFault.FlashAttention, image);
		yield return Fault(EngineFault.Unknown, image);
	}
}

internal static class InferencePlanner
{
	internal static List<PlanCandidate> Candidates(IReadOnlyList<GpuProbe> devices, bool hasVulkan,
		CpuTopology cpu, int threads, bool removable, long ram, long weights, long projector,
		int context, string mode, string machine, bool image, RuntimeProfileStore profiles, DateTimeOffset now,
		string modelFile = "")
	{
		// The smaller bundled model needs more reasoning headroom to finish
		// multi-step tasks. Never infer a question's difficulty from its wording.
		int floor = Path.GetFileName(modelFile) switch
		{
			AppSettings.SmallModel => 512,
			AppSettings.DefaultModel => 384,
			_ => 256
		};
		PlanCandidate Make(InferencePlan plan, GpuProbe? gpu)
		{
			var (decode, batch) = cpu.Threads(threads, plan.Tier == AccelerationTier.HighVram);
			return new(plan with { DecodeThreads = decode, BatchThreads = batch, QualityFloor = floor }, machine, gpu,
				gpu is { IsDiscrete: true } ? gpu.FreeVramMiB : ram);
		}
		var cpuPlan = Make(HardwareProfile.PlanFor(null, hasVulkan, removable, ram, weights, context,
			devices.Count == 0 ? mode : "cpu", projector), null);
		if (mode == "cpu") return [cpuPlan];

		var candidates = new List<PlanCandidate>();
		foreach (var gpu in devices.OrderByDescending(g => g.IsDiscrete).ThenByDescending(g => g.SafeVramMiB))
		{
			var primary = HardwareProfile.PlanFor(gpu, hasVulkan, removable, ram, weights, context, mode, projector);
			if (!primary.UseGpu) continue;
			if (primary.Tier == AccelerationTier.HighVram) candidates.Add(Make(primary, gpu));
			var reduced = primary with
			{
				Tier = AccelerationTier.ConstrainedVram, GpuLayers = "auto", FlashAttn = "auto",
				CacheK = "q8_0", CacheV = "q8_0", EffectiveContextSize = Math.Min(context, 4096),
				OffloadMmproj = false, LazyMmproj = true, Summary = $"{gpu.Name} · Vulkan (省显存)"
			};
			var standard = Make(reduced, gpu);
			if (!gpu.IsDiscrete && mode == "auto" && PreferCpu(profiles.History(standard.Stats(image), now),
				profiles.History(cpuPlan.Stats(image), now), now)) continue;
			candidates.Add(standard);
			// Quantized V forces FA on even in auto mode in the bundled engine.
			candidates.Add(Make(reduced with
			{
				Tier = AccelerationTier.SafeGpu, FlashAttn = "off", CacheV = "f16",
				EffectiveContextSize = Math.Min(context, 2048), PreloadInMemory = false
			}, gpu));
		}

		// Give other capable devices a chance before retrying a less capable
		// tier on the first one. Never compare single cold starts as benchmarks.
		if (devices.Count > 1)
		{
			double EstablishedRate(PlanCandidate c)
			{
				var run = profiles.History(c.Stats(image), now);
				return run.ValidSamples >= 3 ? run.GenTps : 0;
			}
			candidates = candidates.OrderBy(c => c.Plan.Tier switch
			{
				AccelerationTier.HighVram => 0,
				AccelerationTier.ConstrainedVram => 1,
				_ => 2
			}).ThenByDescending(EstablishedRate).ToList();
		}
		if (mode == "auto")
		{
			candidates.RemoveAll(c => c.Risks(image).Any(k => profiles.Blocked(k, c.AvailableMiB, now)));
			candidates.Add(cpuPlan);
		}
		return candidates;
	}

	// Compare the same model and modality on natural reloads. Don't launch a
	// second model or send synthetic prompts while the user is waiting.
	internal static bool PreferCpu(PerformanceHistory gpu, PerformanceHistory cpu, DateTimeOffset now)
	{
		if (gpu.ValidSamples < 3 || gpu.GenTps <= 0 || now - gpu.LastValid >= TimeSpan.FromDays(7)) return false;
		if (cpu.ValidSamples < 3) return gpu.GenTps < 10 && now - gpu.LastValid < TimeSpan.FromDays(1);
		return cpu.GenTps > gpu.GenTps * 1.15 &&
			(cpu.FirstAnswerMs <= gpu.FirstAnswerMs * 1.1 || gpu.FirstAnswerMs == 0);
	}

	internal static EngineFault Classify(string diagnostic)
	{
		string d = diagnostic.ToLowerInvariant();
		if (d.Contains("invalid magic") || d.Contains("invalid gguf") || d.Contains("unexpected end of file") ||
			d.Contains("unknown model architecture") || d.Contains("failed to open gguf") || d.Contains("tensor data is not within"))
			return EngineFault.Model;
		if (d.Contains("out of memory") || d.Contains("out_of_device_memory") || d.Contains("out_of_host_memory") ||
			d.Contains("failed to allocate") || d.Contains("bad_alloc") || d.Contains("cannot allocate memory"))
			return EngineFault.Memory;
		if (d.Contains("quantized v cache") || (d.Contains("flash_attn") || d.Contains("flash attention") || d.Contains("flash-attn"))
			&& (d.Contains("fail") || d.Contains("error") || d.Contains("not support") || d.Contains("unsupported")))
			return EngineFault.FlashAttention;
		if (d.Contains("device_lost") || d.Contains("device lost") || d.Contains("invalid device") ||
			d.Contains("vk_error") || d.Contains("failed to initialize vulkan") || d.Contains("no vulkan devices"))
			return EngineFault.Device;
		return EngineFault.Unknown;
	}

	internal static bool SkipAfter(PlanCandidate failed, PlanCandidate next, EngineFault fault)
	{
		if (fault == EngineFault.Model) return true;
		if (fault == EngineFault.Timeout) return next.Plan.UseGpu;
		if (next.Gpu?.Device != failed.Gpu?.Device || next.Gpu?.DeviceId != failed.Gpu?.DeviceId) return false;
		return fault switch
		{
			EngineFault.Device => true,
			EngineFault.FlashAttention => next.Plan.FlashAttn != "off",
			EngineFault.Memory => failed.Plan.Tier != AccelerationTier.HighVram,
			_ => next.Plan.Tier == failed.Plan.Tier
		};
	}
}
