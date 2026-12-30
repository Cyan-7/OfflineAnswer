using System.Text.Json;
namespace OfflineAnswer;

internal static class EvaluationTests
{
	private static void Check(bool ok, string message)
	{
		if (!ok) throw new InvalidOperationException(message);
	}

	private static void CheckReceipts()
	{
		var old = AppLog.EvaluationSink.Value;
		var events = new List<(string Name, JsonElement Data)>();
		AppLog.EvaluationSink.Value = (name, data) => events.Add((name, JsonSerializer.SerializeToElement(data, AppLog.Json)));
		try
		{
			using var meter = new RequestAccounting();
			meter.EngineSummary = new { model = "custom", answerChars = 0 };
			meter.End(GenerationEndReason.EngineFailure, false, 0, 1);
			meter.End(GenerationEndReason.Completed, false, 99, 2);
			meter.Presented(12);
			meter.Presented(12);
			var end = events.Single(x => x.Name == "request_end").Data;
			Check(end.GetProperty("generated_chars").ValueKind == JsonValueKind.Null &&
				end.GetProperty("model").GetString() == "custom" && end.GetProperty("final_chars").GetInt32() == 0 &&
				events.Count(x => x.Name == "presentation_receipt") == 2, "Late/duplicate receipt or unknown converted to zero");
		}
		finally { AppLog.EvaluationSink.Value = old; }
	}

	internal static async Task Run(bool report)
	{
		// Only --evaluate owns these receipts. Default regression may be proving another task.
		string? receipts = report ? Environment.GetEnvironmentVariable("KIT_RESULTS") : null;
		void Passed(string id)
		{
			if (!string.IsNullOrEmpty(receipts)) File.AppendAllText(receipts, $"eval.{id} pass\n");
		}
		CheckReceipts();
		var harness = new EvalHarness();
		harness.RegisterModel("registered-new", "synthetic-model");
		harness.RegisterIndex("new-index", new Dictionary<string,string> { ["sample"] = "fixture-evidence" });
		Fixture Sample(string id, string answer, Fault fault = Fault.None) => new("cluster", id, "v1", "sample", "A", answer, fault);
		var samples = new[] {
			Sample("correct", "A"), Sample("format", "a"), Sample("wrong", "B"),
			Sample("timeout", "", Fault.Timeout), Sample("cancel", "", Fault.Cancel),
			Sample("error", "", Fault.Transport), Sample("partial", new string('x',7312) + "😀", Fault.Truncated),
			Sample("busy", "A", Fault.Busy), Sample("delivery", "A", Fault.DeliveryError),
			Sample("retry", "A", Fault.Retry), Sample("unscored", "B") with { Expected = null }
		};
		try
		{
			await harness.Run("registered-new", "new-index", [samples[0], samples[1] with { Split = "Dev" }]);
			throw new Exception("Cross-split variant accepted");
		}
		catch (InvalidDataException) { }
		foreach (var fault in new[] { Fault.MidTimeout, Fault.MidCancel })
		{
			var interrupted = await harness.Replay("interrupt", "registered-new", "new-index",
				Sample("mid", "AB😀", fault), Layer.EndToEnd);
			Check(interrupted.Outcome == (fault == Fault.MidTimeout ? "TimedOut" : "UserCancelled") &&
				interrupted.End.GetProperty("generated_chars").GetInt32() == 4 &&
				interrupted.End.GetProperty("final_chars").GetInt32() == 0, "Interrupted stream settlement");
		}
		var multi = await harness.Replay("items", "registered-new", "new-index",
			Sample("parts", "对") with { Text = ExamTests.Heading + "9. " + ExamTests.Statement + "\n10. TCP 是面向连接的协议。" }, Layer.EndToEnd);
		Check(multi.Attempts.Select(a => a.GetProperty("item_id").GetInt32()).SequenceEqual(new[] { 1, 2 }), "Item identity");
		var rows = await harness.Run("registered-new", "new-index", samples);
		Check(rows.Count == samples.Length * 4 && rows.DistinctBy(x => x.End.GetProperty("request_id").GetString()).Count() == rows.Count, "Request identity");
		Check(rows.All(r => r.Model == "registered-new" && r.Retriever == "new-index") &&
			rows.Select(r => r.Layer).Distinct().Count() == 4, "Registry routing");
		Passed("registration");
		foreach (var row in rows)
		{
			string id = row.End.GetProperty("request_id").GetString()!;
			Check(row.Presentation.GetProperty("request_id").GetString() == id && row.Delivery.GetProperty("request_id").GetString() == id, "Receipt correlation");
			Check(!row.End.GetRawText().Contains("sample") && row.End.GetRawText().Length < 2048, "Diagnostic content");
			Check(row.Attempts.All(a => a.GetProperty("request_id").GetString() == id &&
				a.GetProperty("product_prompt").GetBoolean() == row.Effective.Prompt &&
				a.GetProperty("quality_check").GetBoolean() == row.Effective.QualityCheck &&
				a.GetProperty("has_reference").GetBoolean() == (row.Effective.Retrieval && a.GetProperty("attempt_id").GetInt32() == 1)), "Actual attempt policy");
			Check(row.AttemptReceipts.Length == row.Attempts.Length &&
				row.AttemptReceipts.Sum(a => a.GetProperty("generated_chars").GetInt32()) == row.End.GetProperty("generated_chars").GetInt32(), "Attempt receipts");
			Check(row.Attempts.Length == row.End.GetProperty("attempt_count").GetInt32(), "Attempts lost");
			Check(row.Attempts.Select(a => a.GetProperty("attempt_id").GetInt32()).SequenceEqual(Enumerable.Range(1, row.Attempts.Length)), "Attempt identity");
			if (row.Layer != Layer.EndToEnd)
				Check(row.Delivery.GetProperty("status").GetString() == "not_attempted", "Unexpected delivery");
		}
		Passed("isolation");
		foreach (var group in rows.GroupBy(r => r.Layer))
		{
			EvaluationRow Row(string id) => group.Single(r => r.CaseId == id);
			Check(Row("timeout").Outcome == "TimedOut" && Row("timeout").End.GetProperty("timeout_reason").GetString() == "deadline", "Deadline classification");
			Check(Row("cancel").Outcome == "UserCancelled" && Row("error").Outcome == "TransportInterrupted", "Failure classification");
			Check(Row("format") is { OptionCorrect: true, FormatStrict: false } && Row("wrong") is { OptionCorrect: false, FormatStrict: true }, "Independent scoring");
			Check(Row("retry").Attempts.Length == 2 && Row("retry").End.GetProperty("generated_chars").GetInt32() == 2, "Retry accounting");
			Check(Row("partial").End.GetProperty("generated_chars").GetInt32() == 7314, "Truncated UTF-16 stream");
			if (group.Key == Layer.EndToEnd)
			{
				var partial = Row("partial").End;
				Check(partial.GetProperty("partial").GetBoolean() && partial.GetProperty("visible_chars").GetInt32() == 7314 &&
					partial.GetProperty("final_chars").GetInt32() == 0 && partial.GetProperty("delivered_chars").GetInt32() == 0, "Partial settlement");
				Check(Row("correct").End.GetProperty("delivered_chars").GetInt32() == 1 &&
					Row("busy").End.GetProperty("delivered_chars").GetInt32() == 0 &&
					Row("delivery").End.GetProperty("delivered_unknown").GetString() == "no_receipt", "Delivery receipt");
			}
			var summary = EvaluationMetrics.Summarize(group);
			Check(summary.Requests == 11 && summary.Cancelled == 1 && summary.Successes == 7 &&
				summary.Timeouts == 1 && summary.MissingReference == 1 && summary.Correct == 5, "Denominators");
			if (report && string.IsNullOrEmpty(receipts))
				Console.WriteLine(JsonSerializer.Serialize(new { source = "scripted", group.Key, summary, rows = group }, AppLog.Json));
		}
		Passed("accounting");
		Check(EvaluationMetrics.Summarize([]).EffectiveAccuracy == null, "Empty sample");
		Passed("denominator");
	}
}

internal record EvaluationMetrics(int Requests, int Successes, int Cancelled, int Timeouts, int MissingReference,
	int Correct, int Strict, double? EffectiveAccuracy, double? SuccessAccuracy, double? SuccessRate,
	double? TimeoutRate, Latency? AllLatency, Latency? SuccessLatency)
{
	internal static EvaluationMetrics Summarize(IEnumerable<EvaluationRow> rows)
	{
		var all = rows.ToArray();
		var evaluated = all.Where(x => x.Outcome != "UserCancelled").ToArray();
		var ok = evaluated.Where(x => x.Outcome == "ok").ToArray();
		int correct = ok.Count(x => x.OptionCorrect == true);
		int missing = ok.Count(x => x.OptionCorrect == null);
		int timeouts = evaluated.Count(x => x.Outcome is "TimedOut" or "Stalled");
		static double? Rate(int n, int d) => d == 0 ? null : (double)n / d;
		return new(all.Length, ok.Length, all.Length - evaluated.Length, timeouts, missing,
			correct, ok.Count(x => x.FormatStrict == true), Rate(correct, evaluated.Length - missing),
			Rate(correct, ok.Length - missing), Rate(ok.Length, evaluated.Length), Rate(timeouts, evaluated.Length),
			Latency.Of(evaluated), Latency.Of(ok));
	}
}
internal record Latency(double P50, double Mean, double P95)
{
	internal static Latency? Of(EvaluationRow[] rows)
	{
		var ms = rows.Select(x => x.Ms).Order().ToArray();
		return ms.Length == 0 ? null : new(ms[(ms.Length-1)/2], ms.Average(), ms[(int)Math.Ceiling(ms.Length * 0.95)-1]);
	}
}
