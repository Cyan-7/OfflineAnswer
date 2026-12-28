using System.Text.Json;

namespace OfflineAnswer;

// Kept for one request only. No prompts, generated text or reasoning in the tuning store.
internal sealed record InferenceMetrics
{
	internal int PromptTokens, CachedTokens, EvaluatedTokens, GeneratedTokens, ThinkingChars, AnswerChars;
	internal int SseChunks, RawAnswerChars;
	internal double PromptTps, GenTps, TotalMs, PromptEvalMs, PredictedMs;
	internal double? FirstTokenMs, FirstAnswerMs, RequestFirstMs;
	internal bool Retried, ColdStart, ConciseVision, BareOptionNormalized;
	internal int? OffloadedLayers;
	internal string? StopReasonRaw;

	internal void ReadTimings(JsonElement root)
	{
		static double Number(JsonElement obj, string key, double fallback) =>
			obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(key, out var field)
			&& field.ValueKind == JsonValueKind.Number && field.TryGetDouble(out double n)
			&& n is >= 0 and < 100_000_000 ? n : fallback;
		if (root.ValueKind != JsonValueKind.Object) return;
		if (root.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
		{
			PromptTokens = (int)Number(usage, "prompt_tokens", PromptTokens);
			GeneratedTokens = (int)Number(usage, "completion_tokens", GeneratedTokens);
			if (usage.TryGetProperty("prompt_tokens_details", out var details))
				CachedTokens = (int)Number(details, "cached_tokens", CachedTokens);
		}
		if (!root.TryGetProperty("timings", out var t)) return;
		EvaluatedTokens = (int)Number(t, "prompt_n", EvaluatedTokens);
		CachedTokens = (int)Number(t, "cache_n", CachedTokens);
		GeneratedTokens = (int)Number(t, "predicted_n", GeneratedTokens);
		PromptTps = Number(t, "prompt_per_second", PromptTps);
		GenTps = Number(t, "predicted_per_second", GenTps);
		PromptEvalMs = Number(t, "prompt_ms", PromptEvalMs);
		PredictedMs = Number(t, "predicted_ms", PredictedMs);
	}
}

internal sealed record PerformanceHistory
{
	public int? OffloadedLayers { get; init; }
	public int Completed { get; init; }
	public int ValidSamples { get; init; }
	public int Retries { get; init; }
	public double GenTps { get; init; }
	public double PromptTps { get; init; }
	public int PromptSamples { get; init; }
	public DateTimeOffset LastPrompt { get; init; }
	public DateTimeOffset LastStall { get; init; }
	public double ExperienceFirstMs { get; init; }
	public double FirstAnswerMs { get; init; }
	public double TotalMs { get; init; }
	public int Budget { get; init; }
	public int Trend { get; init; }
	public DateTimeOffset Updated { get; init; }
	public DateTimeOffset LastChange { get; init; }
	public DateTimeOffset LastValid { get; init; }

	internal bool IsSane => Completed is >= 0 and <= 10000000 && ValidSamples >= 0 && ValidSamples <= Completed &&
		PromptSamples >= 0 && PromptSamples <= Completed && ExperienceFirstMs is >= 0 and <= 3600000 &&
		Retries >= 0 && Retries <= Completed && GenTps is >= 0 and <= 10000 && PromptTps is >= 0 and <= 1000000 &&
		Budget is >= 0 and <= 1024 && Trend is >= -5 and <= 5 && TotalMs is >= 0 and <= 3600000 && FirstAnswerMs is >= 0 and <= 3600000;
}

internal static class AdaptivePolicy
{
	// Screenshots already pay a visual prefill cost. Generate the requested
	// steps in the public answer instead of spending a second budget in private.
	internal static int Floor(InferencePlan plan, bool image) => image ? 0 : Math.Max(plan.QualityFloor, 256);
	internal static int Budget(InferencePlan plan, bool image, PerformanceHistory history)
	{
		int limit = LocalInference.ReasoningLimit(plan.EffectiveContextSize);
		if (image || plan.EffectiveContextSize < 2048) return 0;
		int initial = plan.Tier switch
		{
			AccelerationTier.HighVram => limit,
			AccelerationTier.CpuOnly => Math.Clamp(plan.DecodeThreads * 48, 256, 512),
			_ => limit
		};
		return Math.Min(limit, Math.Max(Floor(plan, image), history.Budget > 0 ? history.Budget : initial));
	}

	// The model's thinking budget is distinct from the answer allowance. Never
	// shorten the question or clip the public answer to hit a latency target.
	internal static PerformanceHistory Observe(PerformanceHistory old, InferenceMetrics sample,
		InferencePlan plan, bool image, DateTimeOffset now)
	{
		static double Blend(double prev, double next) => prev <= 0 ? next : prev * 0.75 + next * 0.25;
		int budget = Budget(plan, image, old);
		var result = old with
		{
			Completed = old.Completed + 1, Updated = now, Budget = budget,
			Retries = old.Retries + (sample.Retried ? 1 : 0),
			ExperienceFirstMs = (sample.RequestFirstMs ?? sample.FirstAnswerMs) is double first ? Blend(old.ExperienceFirstMs, first) : old.ExperienceFirstMs,
			TotalMs = Blend(old.TotalMs, sample.TotalMs)
		};
		if (sample.Retried) return result;
		if (!sample.ColdStart && sample.FirstAnswerMs is > 0 and double latency)
			result = result with { FirstAnswerMs = Blend(old.FirstAnswerMs, latency) };
		if (!sample.ColdStart && sample.EvaluatedTokens >= 64 && sample.PromptTps is > 0 and <= 1000000)
			result = result with { PromptTps = Blend(old.PromptTps, sample.PromptTps),
				PromptSamples = old.PromptSamples + 1, LastPrompt = now };
		if (sample.GeneratedTokens < 32 || sample.GenTps is not (> 0 and <= 10000)) return result;
		// Bound isolated cold-start spikes. Let sustained shifts move the estimate.
		double rate = old.GenTps > 0 ? Math.Clamp(sample.GenTps, old.GenTps * .4, old.GenTps * 2) : sample.GenTps;
		double speed = Blend(old.GenTps, rate);
		result = result with { ValidSamples = old.ValidSamples + 1, GenTps = speed, LastValid = now };
		if (budget == 0) return result;
		int limit = LocalInference.ReasoningLimit(plan.EffectiveContextSize);
		int target = Math.Clamp((int)Math.Round(speed * 12), Math.Min(Floor(plan, image), limit), limit);
		// A long prefill is not evidence of slow token generation. Only shrink
		// thinking when it actually consumes time or decode is persistently slow.
		double thinkingMs = Math.Max(0, (sample.FirstAnswerMs ?? 0) - (sample.FirstTokenMs ?? 0));
		int direction = target < budget * .83 && (thinkingMs > 10000 || speed < 10) ? -1
			: target > budget * 1.2 ? 1 : 0;
		int streak = direction == 0 ? 0 : Math.Sign(old.Trend) == direction ? old.Trend + direction : direction;
		if ((streak <= -3 || streak >= 5) && now - old.LastChange >= TimeSpan.FromSeconds(45))
		{
			int next = Math.Clamp(target, budget * 3 / 4, budget * 5 / 4);
			return result with { Budget = next, LastChange = now, Trend = 0 };
		}
		return result with { Trend = Math.Clamp(streak, -3, 5) };
	}
}
