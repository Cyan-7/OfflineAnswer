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

	internal sealed class Attempt(int number, int budget, double temperature, CancellationToken token) : IDisposable
	{
		private readonly Stopwatch timer = Stopwatch.StartNew();
		internal readonly InferenceMetrics Metrics = new();
		internal int? Http;
		internal string Finish = "interrupted";
		internal int AnswerChars;
		public void Dispose()
		{
			var m = Metrics;
			AppLog.Event("generation", new
			{
				number, budget, temperature, http = Http, finish = token.IsCancellationRequested ? "cancelled" : Finish,
				elapsedMs = timer.ElapsedMilliseconds, m.FirstTokenMs, m.FirstAnswerMs,
				m.PromptTokens, m.CachedTokens, m.EvaluatedTokens, m.GeneratedTokens,
				m.PromptTps, m.GenTps, m.ThinkingChars, answerChars = AnswerChars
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
