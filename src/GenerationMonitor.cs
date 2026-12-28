using System.Text;

namespace OfflineAnswer;

internal enum GenerationEndReason
{
	Completed, OutputLimit, ContextLimit, LengthLimitUnknown, Repetition, Stalled,
	TimedOut, UserCancelled, EngineFailure, TransportInterrupted, EmptyResponse
}

internal sealed class GenerationInterrupted(GenerationEndReason reason) : AnswerUnavailableException(MessageFor(reason))
{
	internal GenerationEndReason Reason => reason;
	internal static string MessageFor(GenerationEndReason reason) => reason switch
	{
		GenerationEndReason.Stalled => "生成长时间无进展",
		GenerationEndReason.TimedOut => "本次请求超时",
		GenerationEndReason.UserCancelled => "已停止",
		GenerationEndReason.Repetition => "已停止重复输出",
		GenerationEndReason.OutputLimit => "达到输出上限",
		GenerationEndReason.ContextLimit => "上下文已满",
		GenerationEndReason.LengthLimitUnknown => "达到长度限制",
		GenerationEndReason.EmptyResponse => "模型未返回正文",
		GenerationEndReason.EngineFailure => "推理引擎已退出",
		_ => "连接中断"
	};

	internal static GenerationEndReason Classify(Exception error) => error switch
	{
		GenerationInterrupted stopped => stopped.Reason,
		EngineStartException => GenerationEndReason.EngineFailure,
		TimeoutException => GenerationEndReason.TimedOut,
		OperationCanceledException => GenerationMonitor.CancellationReason,
		_ => GenerationEndReason.TransportInterrupted
	};
}

// Per attempt. The deadline belongs to the whole workflow, including recovery.
internal sealed class GenerationMonitor : IDisposable
{
	internal static readonly AsyncLocal<CancellationToken> Deadline = new();
	internal static GenerationEndReason CancellationReason => Deadline.Value.IsCancellationRequested
		? GenerationEndReason.TimedOut : GenerationEndReason.UserCancelled;
	private readonly CancellationTokenSource source;
	private readonly ITimer timer;
	private readonly TimeSpan gap;
	private int lastChecked;
	internal CancellationToken Token => source.Token;
	internal GenerationMonitor(CancellationToken token, CancellationToken exited = default,
		TimeProvider? clock = null, TimeSpan? first = null, TimeSpan? interval = null)
	{
		gap = interval ?? TimeSpan.FromSeconds(60);
		source = CancellationTokenSource.CreateLinkedTokenSource(token, exited);
		timer = (clock ?? TimeProvider.System).CreateTimer(static state =>
		{
			try { ((CancellationTokenSource)state!).Cancel(); }
			catch (ObjectDisposedException) { }
		}, source, first ?? TimeSpan.FromSeconds(240), Timeout.InfiniteTimeSpan);
	}

	internal void Progress(string text)
	{
		if (!string.IsNullOrWhiteSpace(text)) timer.Change(gap, Timeout.InfiniteTimeSpan);
	}

	// Structured output often repeats legitimately. Require a much longer
	// exact cycle for lists, calculations, code and tabular data.
	internal bool Repeats(StringBuilder text)
	{
		if (text.Length < 128 || text.Length - lastChecked < 16) return false;
		lastChecked = text.Length;
		int count = Math.Min(text.Length, 384 * 12);
		var tail = text.ToString(text.Length - count, count).AsSpan();
		int maxPeriod = Math.Min(384, count / 4);
		Span<bool> skipMultiple = stackalloc bool[385];
		for (int period = 1; period <= maxPeriod; period++)
		{
			if (skipMultiple[period]) continue;
			int size = period * Math.Max(4, (128 + period - 1) / period);
			if (size > count || !tail[^size..^period].SequenceEqual(tail[^(size - period)..])) continue;
			var unit = tail[^period..];
			int letters = 0;
			foreach (char c in unit) if (char.IsLetter(c)) letters++;
			if (unit.IndexOfAny("|{}[];\u0060\t=<>") < 0 &&
				letters >= Math.Min(4, period) && letters * 2 >= period) return true;

			// The shortest cycle also matches its multiples. Classify only that cycle,
			// so a repeated single row cannot masquerade as a multi-line block.
			int minimum = letters == 0 || unit.Contains('|') ||
				(unit.IndexOfAny(";{}") >= 0 && unit.Count('\n') <= 1) ? 2048 : 512;
			size = period * Math.Max(12, (minimum + period - 1) / period);
			if (size <= count && tail[^size..^period].SequenceEqual(tail[^(size - period)..])) return true;
			// Skip integer multiples of this base cycle so a single-line block cannot
			// masquerade as a multi-line cycle, while independent periods remain testable.
			for (int multiple = period * 2; multiple <= maxPeriod; multiple += period)
				skipMultiple[multiple] = true;
		}
		return false;
	}

	public void Dispose()
	{
		timer.Dispose();
		source.Dispose();
	}
}
