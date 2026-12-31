namespace OfflineAnswer;

internal sealed record PlanCandidate(InferencePlan Plan, string Machine, GpuProbe? Gpu, long AvailableMiB)
{
	private string Device => Gpu is null ? "cpu" :
		$"{Gpu.Name}|{Gpu.VendorId}|{Gpu.DeviceId}|{Gpu.Driver}|{Gpu.TotalVramMiB}";
	private string Key(string suffix) => RuntimeProfileStore.Hash($"{Machine}|{Device}|{suffix}");
	internal string BackendKey => Key($"decode|{Plan.Tier}|{Plan.GpuLayers}|{Plan.DecodeThreads}|{Plan.BatchThreads}|{Plan.CacheK}|{Plan.CacheV}|{Plan.FlashAttn}|{Plan.EffectiveContextSize}");
	internal string Stats(bool image) => Key($"scene|{BackendKey}|{image}|{image && Plan.OffloadMmproj}");

	internal string Fault(EngineFault fault, bool image) => fault switch
	{
		EngineFault.FlashAttention => Key("flash"),
		EngineFault.Device => Key("device"),
		_ => Key($"launch|{Plan.Tier}|{image}")
	};

	internal IEnumerable<string> Risks(bool image)
	{
		if (!Plan.UseGpu) { yield return Fault(EngineFault.Unknown, image); yield break; }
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
		string modelFile = "", Action<PlanCandidate, string>? explain = null, long? availCommitMiB = null)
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
			devices.Count == 0 ? mode : "cpu", projector, availCommitMiB), null);
		if (mode == "cpu") return [cpuPlan];

		var candidates = new List<PlanCandidate>();
		foreach (var gpu in devices.OrderByDescending(g => g.IsDiscrete).ThenByDescending(g => g.SafeVramMiB))
		{
			var primary = HardwareProfile.PlanFor(gpu, hasVulkan, removable, ram, weights, context, mode, projector, availCommitMiB);
			if (!primary.UseGpu)
			{
				explain?.Invoke(Make(primary, gpu), hasVulkan ? "memory_guard" : "no_vulkan");
				continue;
			}
			if (primary.Tier == AccelerationTier.HighVram) candidates.Add(Make(primary, gpu));
			var reduced = primary with
			{
				Tier = AccelerationTier.ConstrainedVram, GpuLayers = "auto", FlashAttn = "auto",
				CacheK = "q8_0", CacheV = "q8_0", EffectiveContextSize = Math.Min(context, 4096),
				OffloadMmproj = false, LazyMmproj = true, Summary = $"{gpu.Name} · Vulkan (省显存)"
			};
			var standard = Make(reduced, gpu);
			candidates.Add(standard);
			// Quantized V forces FA on even in auto mode in the bundled engine.
			candidates.Add(Make(reduced with
			{
				Tier = AccelerationTier.SafeGpu, FlashAttn = "off", CacheV = "f16",
				EffectiveContextSize = Math.Min(context, 2048), PreloadInMemory = false
			}, gpu));
		}

		// Evaluate only on natural loads. Never synthesize traffic or start a second model to benchmark it.
		if (mode == "auto")
			candidates.RemoveAll(c =>
			{
				if (!c.Risks(image).Any(k => profiles.Blocked(k, c.AvailableMiB, now))) return false;
				explain?.Invoke(c, "cooldown");
				return true;
			});
		PerformanceHistory Read(PlanCandidate c) => profiles.History(c, image, now);
		var ordered = candidates.OrderBy(c => c.Plan.Tier switch
			{ AccelerationTier.HighVram => 0, AccelerationTier.ConstrainedVram => 1, _ => 2 }).ToList();
		if (mode == "auto")
		{
			// Compare each physical device's safest primary plan, never its own fallback tiers.
			if (ordered.Count > 1 && Slow(Read(ordered[0]), now))
			{
				var incumbent = Read(ordered[0]);
				var alternatives = ordered.DistinctBy(c => c.Gpu?.Device).Skip(1)
					.Select(c => (Plan: c, Stats: Read(c))).Where(x => !RecentStall(x.Stats, now)).ToArray();
				var alternative = alternatives.FirstOrDefault(x => x.Stats.ValidSamples == 0 && x.Stats.PromptSamples < 2).Plan
					?? alternatives.Where(x => Faster(x.Stats, incumbent)).OrderByDescending(x => x.Stats.GenTps)
						.Select(x => x.Plan).FirstOrDefault();
				if (alternative != null)
				{
					ordered.Remove(alternative);
					ordered.Insert(0, alternative);
					explain?.Invoke(alternative, "alternative_gpu");
				}
			}
			var first = ordered.FirstOrDefault();
			bool cpuAllowed = !profiles.Blocked(cpuPlan.Fault(EngineFault.Unknown, image), cpuPlan.AvailableMiB, now);
			bool exploreIntegrated = first?.Gpu is { IsDiscrete: false } &&
				cpuAllowed && PreferCpu(Read(first), Read(cpuPlan), now);
			bool exploreConstrainedDiscrete = first?.Gpu is { IsDiscrete: true } &&
				first.Plan.Tier != AccelerationTier.HighVram &&
				cpuAllowed && PreferCpu(Read(first), Read(cpuPlan), now);
			bool explore = exploreIntegrated || exploreConstrainedDiscrete;
			ordered.Insert(explore ? 0 : ordered.Count, cpuPlan);
			explain?.Invoke(cpuPlan, exploreIntegrated ? "slow_igpu_or_stall"
				: exploreConstrainedDiscrete ? "slow_constrained_dgpu_or_stall"
				: "fallback");
		}
		return ordered;
	}

	private static bool RecentStall(PerformanceHistory h, DateTimeOffset now) =>
		h.LastStall > h.LastValid && now - h.LastStall < TimeSpan.FromHours(1);

	private static bool Slow(PerformanceHistory h, DateTimeOffset now) => RecentStall(h, now) ||
		(h.ValidSamples >= 1 && h.GenTps > 0 && now - h.LastValid < TimeSpan.FromDays(7) &&
			(h.GenTps < 6 || h.ValidSamples >= 3 && h.GenTps < 10)) ||
		(h.PromptSamples >= 2 && h.PromptTps is > 0 and < 12 && now - h.LastPrompt < TimeSpan.FromDays(7));

	private static bool Faster(PerformanceHistory challenger, PerformanceHistory current)
	{
		if (challenger.ValidSamples > 0 && current.ValidSamples > 0)
			return challenger.GenTps > current.GenTps * 1.15 &&
				(current.PromptSamples < 2 || challenger.PromptSamples < 2 || challenger.PromptTps >= current.PromptTps * .9);
		return challenger.PromptSamples >= 2 && current.PromptSamples >= 2 && challenger.PromptTps > current.PromptTps * 1.15;
	}

	internal static bool PreferCpu(PerformanceHistory gpu, PerformanceHistory cpu, DateTimeOffset now)
	{
		if (RecentStall(cpu, now) || !Slow(gpu, now)) return false;
		if (RecentStall(gpu, now)) return true;
		if (cpu.ValidSamples > 0 && gpu.ValidSamples > 0 || cpu.PromptSamples >= 2 && gpu.PromptSamples >= 2)
			return Faster(cpu, gpu);
		// Allow a trial to collect comparable evidence, but do not get stuck on short answers.
		return now - (gpu.LastValid > gpu.LastPrompt ? gpu.LastValid : gpu.LastPrompt) < TimeSpan.FromDays(1) &&
			(cpu.Completed < 3 || now - cpu.Updated >= TimeSpan.FromHours(1));
	}

	internal static EngineFault Classify(string diagnostic)
	{
		string d = diagnostic.ToLowerInvariant();
		if ((d.Contains("mmproj") || d.Contains("mtmd") || d.Contains("clip_model") || d.Contains("clip")) &&
			(d.Contains("fail") || d.Contains("invalid") || d.Contains("error") || d.Contains("unexpected") ||
			 d.Contains("cannot") || d.Contains("unable") || d.Contains("unknown")))
			return EngineFault.Projector;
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
		if (fault is EngineFault.Model or EngineFault.Projector) return true;
		if (fault == EngineFault.EnvironmentChanged) return false;
		if (fault is EngineFault.Timeout or EngineFault.RecoveryLimit or EngineFault.Incompatible) return next.Plan.UseGpu;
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
