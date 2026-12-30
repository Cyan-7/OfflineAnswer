using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;

namespace OfflineAnswer;

internal static class LocalInference
{
	// Limit runaway reasoning without trying to infer difficulty from the user's words.
	internal static int ReasoningLimit(int context) => Math.Min(1024, context / 8);

	// Pick by input mode, independently of the hidden reasoning allowance.
	internal static double Temperature(bool image, bool retry) => image || retry ? 0.0 : 0.3;

	internal static GenerationEndReason LengthReason(InferenceMetrics m, int context, int outputLimit)
	{
		if (m.GeneratedTokens <= 0) return GenerationEndReason.LengthLimitUnknown;
		if (m.PromptTokens > 0 && m.PromptTokens + m.GeneratedTokens >= context) return GenerationEndReason.ContextLimit;
		return m.GeneratedTokens >= outputLimit ? GenerationEndReason.OutputLimit : GenerationEndReason.LengthLimitUnknown;
	}

	internal static async Task<InferenceMetrics> RunAsync(HttpClient client, Uri address, string model, int context, Question question,
		string reference, Func<AnswerChunk, ValueTask> emit, CancellationToken token,
		int? reasoningBudget = null, CancellationToken exited = default, bool recovering = false, double? temperature = null, int seed = 42,
		TimeProvider? clock = null, string? load = null, ExamRequest? exam = null, bool protocolOnly = false)
	{
		if (question.Image.IsEmpty && exam is { Strategy.SpecialtyPrompts: true, Paper.Independent: true } &&
			(reference.Length == 0 || exam.References.Length == exam.Paper.Parts.Length))
			return await RunPartsAsync(client, address, model, context, reference, emit, token, reasoningBudget,
				exited, recovering, temperature, seed, clock, load, exam).ConfigureAwait(false);
		var promptPaper = exam?.Strategy.SpecialtyPrompts == true ? exam.Paper : null;
		if (question.Image.IsEmpty && exam?.Strategy.QualityCheck == true &&
			promptPaper is { Kind: ExamKind.Judgment, SimpleHeader: true, TrueMark: not null, Parts.Length: 1 } judge &&
			!System.Text.RegularExpressions.Regex.IsMatch(judge.Parts[0], @"改正|解释|理由|说明原因|解析|正确打|错误打"))
		{
			// Ask for the truth value. Map it to the user's symbols only after the
			// whole answer is available. Small models otherwise invert 0/1 easily.
			question = new Question("判断正误，只回答对或错。\n" + LibraryQuestions.Number.Replace(judge.Parts[0], "", 1));
			promptPaper = judge with { TrueMark = null, FalseMark = null };
		}
		bool conciseVision = !question.Image.IsEmpty && (string.IsNullOrWhiteSpace(question.Text) || question.Text == AnswerInstructions.ScreenshotLabel)
			&& string.Equals(Path.GetFileName(model), AppSettings.SmallModel, StringComparison.OrdinalIgnoreCase);
		long started = Stopwatch.GetTimestamp();
		bool retryLoop = false;
		string? correction = null;
		for (int attempt = recovering ? 1 : 0; attempt < 2; attempt++)
		{
			token.ThrowIfCancellationRequested();
			bool retry = attempt != 0;
			if (retry && !recovering)
			{
				bool retain = retryLoop || correction != null;
				if (!retain) reference = "";
				await emit(new(ReplaceText: "", Stage: "重新作答", ReferenceSource: retain ? null : "")).ConfigureAwait(false);
			}

			// The engine counts the actual prompt (including image tokens) and stops at the
			// context boundary with context shifting disabled. Never cut the original input.
			int maxReasoning = ReasoningLimit(context);
			int budget = (retry && correction == null) || !question.Image.IsEmpty || context < 2048
				? 0 : Math.Clamp(reasoningBudget ?? maxReasoning, 0, maxReasoning);
			if (correction != null) budget = Math.Min(maxReasoning, Math.Max(96, budget * 2));
			var body = new
			{
				model,
				messages = protocolOnly ? new object[] { new { role = "user", content = question.Text } }
					: AnswerInstructions.Messages(question, reference, retry, local: true, conciseVision: conciseVision,
					paper: promptPaper, correction: correction),
				chat_template_kwargs = new { enable_thinking = budget > 0 },
				reasoning_budget_tokens = budget,
				max_tokens = context,
				temperature = !retry && temperature.HasValue ? temperature.Value : Temperature(!question.Image.IsEmpty, retry),
				repeat_penalty = 1.06,
				seed,
				cache_prompt = true,
				stream_options = new { include_usage = true },
				stream = true
			};
			FieldTestLog.Current?.Add("inference_input", new { attempt = attempt + 1, reference, question.Text,
				seed, context, body.temperature, budget, body.repeat_penalty, retry, recovering });
			using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(address, "v1/chat/completions"))
			{
				Content = JsonContent.Create(body)
			};
			long sent = Stopwatch.GetTimestamp();
			using var trace = new InferenceTrace.Attempt(attempt + 1, budget, body.temperature, token, load);
			trace.ProductPrompt = !protocolOnly;
			trace.HasReference = reference.Length > 0;
			trace.QualityCheck = exam?.Strategy.QualityCheck == true;
			trace.Metrics.ConciseVision = conciseVision;
			using var monitor = new GenerationMonitor(token, exited, clock);
			try
			{
				using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, monitor.Token).ConfigureAwait(false);
				trace.Http = (int)response.StatusCode;
				trace.Finish = response.IsSuccessStatusCode ? "interrupted" : "http_error";
				if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.RequestEntityTooLarge)
				{
					trace.Finish = "input_rejected";
					if (!retry && reference.Length > 0) continue;
					throw new AnswerUnavailableException(question.Image.IsEmpty
						? "本地模型无法处理本次输入，请检查上下文容量或分段提问。"
						: "本地模型无法处理这张图片，请缩小选区后重试。");
				}
				response.EnsureSuccessStatusCode();
				using var stream = await response.Content.ReadAsStreamAsync(monitor.Token).ConfigureAwait(false);
				var result = await SseChatStream.ReadAsync(stream, emit, monitor.Token, sent, trace.Metrics, monitor,
					budget > 0 ? new ReasoningLoopDetector() : null).ConfigureAwait(false);
				FieldTestLog.Current?.Add("inference_output", new { attempt = attempt + 1, result.Status, answer = result.Content });
				bool empty = string.IsNullOrWhiteSpace(result.Content);
				trace.Finish = GenerationEndReason.Completed.ToString();
				switch (result.Status)
				{
					case SseFinishStatus.ReasoningLoop:
						// Only the initial thinking attempt can signal this. Dispose the
						// stream before the single direct retry, keeping the same evidence.
						trace.Finish = "ReasoningLoop";
						retryLoop = true;
						continue;
					case SseFinishStatus.Stop when !empty:
						trace.Metrics.RawAnswerChars = result.Content.Length;
						var review = question.Image.IsEmpty && exam?.Strategy.QualityCheck == true
							? AnswerReview.Inspect(exam.Paper, result.Content) : new AnswerReview(result.Content);
						if (review.Issue != null && !retry)
						{
							FieldTestLog.Current?.Add("quality_retry", new { review.Issue, budget });
							correction = review.Correction;
							trace.Finish = "quality_retry";
							continue;
						}
						string output = conciseVision && AnswerInstructions.BareOption(result.Content) is { } option
							? option : review.Text;
						FieldTestLog.Current?.Add("quality_result", new { review.Issue, retried = correction != null,
							shadowAgreement = exam?.Shadow == null ? (bool?)null : LibraryQuestions.SameAnswer(exam.Shadow, output) });
						if (output != result.Content)
						{
							trace.Metrics.BareOptionNormalized = conciseVision;
							trace.Metrics.AnswerChars = output.Length;
							await emit(new(ReplaceText: output)).ConfigureAwait(false);
						}
						var completed = result.Metrics with { Retried = retry };
						if (retry)
						{
							double previousMs = Stopwatch.GetElapsedTime(started, sent).TotalMilliseconds;
							completed.FirstAnswerMs += previousMs;
							completed.FirstTokenMs += previousMs;
						}
						completed.TotalMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
						return completed;
					case SseFinishStatus.Stop:
						trace.Finish = GenerationEndReason.EmptyResponse.ToString();
						if (!retry && (budget > 0 || reference.Length > 0)) continue;
						throw new GenerationInterrupted(GenerationEndReason.EmptyResponse);
					case SseFinishStatus.Length:
						var reason = LengthReason(result.Metrics, context, body.max_tokens);
						trace.Finish = reason.ToString();
						if (empty && !retry && (budget > 0 || reference.Length > 0)) continue;
						throw new GenerationInterrupted(reason);
					default:
						throw new GenerationInterrupted(GenerationEndReason.TransportInterrupted);
				}
			}
			catch (Exception ex) when (ex is OperationCanceledException or IOException or HttpRequestException or System.Text.Json.JsonException or AnswerUnavailableException)
			{
				token.ThrowIfCancellationRequested();
				var reason = exited.IsCancellationRequested ? GenerationEndReason.EngineFailure :
					monitor.Token.IsCancellationRequested ? GenerationEndReason.Stalled : GenerationInterrupted.Classify(ex);
				if (trace.Http is null or 200) trace.Finish = reason.ToString();
				if (reason is GenerationEndReason.Stalled or GenerationEndReason.EngineFailure)
					throw new GenerationInterrupted(reason);
				throw;
			}
		}
		throw new UnreachableException();
	}

	private static async Task<InferenceMetrics> RunPartsAsync(HttpClient client, Uri address, string model,
		int context, string reference, Func<AnswerChunk, ValueTask> emit, CancellationToken token,
		int? reasoningBudget, CancellationToken exited, bool recovering, double? temperature, int seed,
		TimeProvider? clock, string? load, ExamRequest exam)
	{
		var paper = exam.Paper!;
		var totals = new InferenceMetrics();
		var watch = Stopwatch.StartNew();
		var lines = new List<string>();
		int? each = exam.Strategy.FixedBudget != null || !exam.Strategy.DynamicBudget
			? reasoningBudget : reasoningBudget / Math.Min(paper.Parts.Length, 4);
		for (int i = 0; i < paper.Parts.Length; i++)
		{
			token.ThrowIfCancellationRequested();
			if (RequestAccounting.Current is { } accounting) accounting.ItemId = i + 1;
			var sub = exam.ForPart(i);
			var answer = new System.Text.StringBuilder();
			async ValueTask Collect(AnswerChunk chunk)
			{
				if (chunk.Stage != null) await emit(new(Stage: chunk.Stage)).ConfigureAwait(false);
				if (chunk.ReplaceText != null) answer.Clear().Append(chunk.ReplaceText);
				else answer.Append(chunk.Delta);
			}
			FieldTestLog.Current?.Add("part", new { index = i, number = paper.Numbers[i] });
			var sample = await RunAsync(client, address, model, context, new Question(paper.Parts[i]),
				reference.Length == 0 ? "" : exam.References[i], Collect, token, each, exited,
				recovering, temperature, seed, clock, load, sub).ConfigureAwait(false);
			var line = $"{paper.Numbers[i]}. {answer.ToString().Trim()}";
			lines.Add(line);
			string visible = i == 0 ? line : "\n" + line;
			totals.FirstAnswerMs ??= watch.Elapsed.TotalMilliseconds;
			await emit(new(Delta: visible)).ConfigureAwait(false);
			totals.AnswerChars += visible.Length;
			totals.ThinkingChars += sample.ThinkingChars;
			totals.GeneratedTokens += sample.GeneratedTokens;
			totals.EvaluatedTokens += sample.EvaluatedTokens;
			totals.PromptEvalMs += sample.PromptEvalMs;
			totals.PredictedMs += sample.PredictedMs;
			totals.FirstTokenMs ??= sample.FirstTokenMs;
			totals.Retried |= sample.Retried;
		}
		if (totals.PredictedMs > 0) totals.GenTps = 1000 * totals.GeneratedTokens / totals.PredictedMs;
		if (totals.PromptEvalMs > 0) totals.PromptTps = 1000 * totals.EvaluatedTokens / totals.PromptEvalMs;
		FieldTestLog.Current?.Add("batch_result", new { count = lines.Count,
			shadowAgreement = exam.Shadow == null ? (bool?)null : LibraryQuestions.SameAnswer(exam.Shadow, string.Join('\n', lines)) });
		return totals;
	}
}
