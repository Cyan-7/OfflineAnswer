using System.Diagnostics;

namespace OfflineAnswer;

// Fixed-schema measurements only. Do not attach Question, settings, filenames or responses.
internal static class InferenceTrace
{
	internal static string Model(string file) => Path.GetFileName(file) switch
	{
		AppSettings.SmallModel => "2B",
		AppSettings.DefaultModel => "4B",
		_ => "custom"
	};

	internal static object Plan(PlanCandidate candidate)
	{
		var p = candidate.Plan;
		return new
		{
			p.Tier, device = p.DeviceArg, gpu = candidate.Gpu?.Name, p.GpuLayers, p.FlashAttn,
			p.CacheK, p.CacheV, fitTargetMib = p.FitTargetMiB, context = p.EffectiveContextSize,
			p.DecodeThreads, p.BatchThreads, p.QualityFloor, p.OffloadMmproj, p.PreloadInMemory
		};
	}

	internal sealed class Attempt(int number, int budget, double temperature, CancellationToken token, string? load) : IDisposable
	{
		private readonly Stopwatch timer = Stopwatch.StartNew();
		internal readonly InferenceMetrics Metrics = new();
		internal int? Http;
		internal bool ProductPrompt, HasReference, QualityCheck;
		internal string Finish = "interrupted";
		public void Dispose()
		{
			var m = Metrics;
			AppLog.Event("generation", new
			{
				attemptId = RequestAccounting.Current?.Attempt(m), itemId = RequestAccounting.Current?.ItemId,
				requestId = AppLog.Request.Value, generatedChars = m.RawAnswerChars,
				ProductPrompt, HasReference, QualityCheck,
				load, number, budget, temperature, http = Http, finish = token.IsCancellationRequested ? GenerationMonitor.CancellationReason.ToString() : Finish,
				finishReason = m.StopReasonRaw,
				conciseVision = m.ConciseVision,
				bareOptionNormalized = m.BareOptionNormalized ? true : (bool?)null,
				rawAnswerChars = m.BareOptionNormalized ? (int?)m.RawAnswerChars : null,
				sseChunks = m.SseChunks > 0 ? (int?)m.SseChunks : null,
				elapsedMs = timer.ElapsedMilliseconds, m.FirstTokenMs, m.FirstAnswerMs,
				promptMs = m.PromptEvalMs > 0 ? (double?)m.PromptEvalMs : null,
				predictedMs = m.PredictedMs > 0 ? (double?)m.PredictedMs : null,
				promptTokens = m.PromptTokens > 0 ? (int?)m.PromptTokens : null,
				cachedTokens = m.PromptTokens > 0 || m.EvaluatedTokens > 0 ? (int?)m.CachedTokens : null,
				evaluatedTokens = m.PromptTokens > 0 || m.EvaluatedTokens > 0 ? (int?)m.EvaluatedTokens : null,
				usageKnown = m.GeneratedTokens > 0,
				generatedTokens = m.GeneratedTokens > 0 ? (int?)m.GeneratedTokens : null,
				promptTps = m.PromptTps > 0 ? (double?)m.PromptTps : null,
				genTps = m.GenTps > 0 ? (double?)m.GenTps : null, m.ThinkingChars, m.AnswerChars
			});
		}
	}

	internal static string? CpuName()
	{
		try
		{
			return (Microsoft.Win32.Registry.GetValue(@"HKEY_LOCAL_MACHINE\HARDWARE\DESCRIPTION\System\CentralProcessor\0",
				"ProcessorNameString", null) as string)?.Trim();
		}
		catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { return null; }
	}
}
