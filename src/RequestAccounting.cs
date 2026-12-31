using System.Text.Json;

namespace OfflineAnswer;

// One workflow owns the terminal event. Producer tasks inherit this reference,
// and AnswerStream joins the producer before the workflow settles the request.
internal sealed class RequestAccounting : IDisposable
{
	private static readonly AsyncLocal<RequestAccounting?> Active = new();
	internal static RequestAccounting? Current => Active.Value;
	private readonly RequestAccounting? previous = Current;
	internal RecoveryBudget Recovery { get; } = Current?.Recovery ?? new(TimeProvider.System);
	private readonly IDisposable foreground = RuntimeGuard.EnterForeground();
	private readonly string? previousId = AppLog.Request.Value;
	private readonly string id;
	private readonly List<(int Item, int Body)> attempts = [];
	private int generated, thinking;
	private bool ended;
	private int? visible;
	internal int ItemId = 1;
	internal object? EngineSummary;
	internal bool NoGeneration;
	internal bool DeliveryStarted;
	internal ClipboardWrite? Delivery;

	internal RequestAccounting()
	{
		id = previousId ?? Guid.NewGuid().ToString("N")[..12];
		AppLog.Request.Value = id;
		Active.Value = this;
	}

	internal int Attempt(InferenceMetrics metrics)
	{
		generated += metrics.RawAnswerChars;
		thinking += metrics.ThinkingChars;
		attempts.Add((ItemId, metrics.RawAnswerChars));
		return attempts.Count;
	}

	// A replacement is a snapshot, never an increment. The UI may render after
	// the clipboard has already completed, so preserve the original correlation.
	internal void Presented(int length)
	{
		if (visible == length) return;
		visible = length;
		if (!ended) return;
		var old = AppLog.Request.Value;
		try
		{
			AppLog.Request.Value = id;
			AppLog.Event("presentation_receipt", new { requestId = id, visibleChars = length });
		}
		finally { AppLog.Request.Value = old; }
	}

	internal void End(GenerationEndReason reason, bool partial, int finalChars, long elapsedMs)
	{
		if (ended) return;
		ended = true;
		int? delivered = Delivery == ClipboardWrite.Written ? finalChars :
			DeliveryStarted && Delivery == null ? null : 0;
		int? body = attempts.Count > 0 || NoGeneration ? generated : null;
		var fields = EngineSummary == null ? new Dictionary<string, object?>() :
			JsonSerializer.SerializeToElement(EngineSummary, AppLog.Json).EnumerateObject()
				.ToDictionary(x => x.Name, x => (object?)x.Value);
		fields["request_id"] = id;
		fields["outcome"] = reason == GenerationEndReason.Completed ? "ok" : reason.ToString();
		fields["end_reason"] = reason;
		fields["timeout_reason"] = reason switch
		{
			GenerationEndReason.TimedOut => "deadline", GenerationEndReason.Stalled => "stream_idle", _ => null
		};
		fields["partial"] = partial;
		fields["total_ms"] = elapsedMs;
		fields["attempt_count"] = attempts.Count;
		fields["generated_chars"] = body;
		fields["answer_chars"] = body;
		fields["thinking_chars"] = attempts.Count > 0 ? thinking : null;
		fields["visible_chars"] = visible;
		fields["final_chars"] = finalChars;
		fields["delivered_chars"] = delivered;
		if (body == null) fields["generated_unknown"] = "no_measurement";
		if (visible == null) fields["visible_unknown"] = "no_receipt";
		if (delivered == null) fields["delivered_unknown"] = "no_receipt";
		AppLog.Event("request_end", fields);
		AppLog.Event("presentation_receipt", new { requestId = id, visibleChars = visible,
			unknown = visible == null ? "no_receipt" : null });
		AppLog.Event("delivery_receipt", new { requestId = id, deliveredChars = delivered,
			status = Delivery?.ToString() ?? (DeliveryStarted ? "unconfirmed" : "not_attempted") });
		// Only a single attempt has unambiguous ownership of the whole output.
		// Never apportion a joined/rewritten answer by its relative text lengths.
		for (int i = 0; i < attempts.Count; i++)
		{
			bool single = attempts.Count == 1;
			AppLog.Event("attempt_receipt", new
			{
				requestId = id, itemId = attempts[i].Item, attemptId = i + 1,
				generatedChars = attempts[i].Body, visibleChars = single ? visible : null,
				finalChars = single || finalChars == 0 ? finalChars : (int?)null,
				deliveredChars = single || delivered == 0 ? delivered : null,
				unknown = !single ? "request_level_only" : visible == null || delivered == null ? "no_receipt" : null
			});
		}
		EngineSummary = null;
	}

	public void Dispose()
	{
		foreground.Dispose();
		Active.Value = previous;
		AppLog.Request.Value = previousId;
	}
}
