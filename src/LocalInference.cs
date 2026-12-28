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
		TimeProvider? clock = null, string? load = null)
	{
		bool conciseVision = !question.Image.IsEmpty && (string.IsNullOrWhiteSpace(question.Text) || question.Text == AnswerInstructions.ScreenshotLabel)
			&& string.Equals(Path.GetFileName(model), AppSettings.SmallModel, StringComparison.OrdinalIgnoreCase);
		long started = Stopwatch.GetTimestamp();
		bool retryLoop = false;
		for (int attempt = recovering ? 1 : 0; attempt < 2; attempt++)
		{
			token.ThrowIfCancellationRequested();
			bool retry = attempt != 0;
			if (retry && !recovering)
			{
				if (!retryLoop) reference = "";
				await emit(new(ReplaceText: "", Stage: "重新作答", ReferenceSource: retryLoop ? null : "")).ConfigureAwait(false);
			}

			// The engine counts the actual prompt (including image tokens) and stops at the
			// context boundary with context shifting disabled. Never cut the original input.
			int maxReasoning = ReasoningLimit(context);
			int budget = retry || !question.Image.IsEmpty || context < 2048
				? 0 : Math.Clamp(reasoningBudget ?? maxReasoning, 0, maxReasoning);
			var body = new
			{
				model,
				messages = AnswerInstructions.Messages(question, reference, retry, local: true, conciseVision: conciseVision),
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
			using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(address, "v1/chat/completions"))
			{
				Content = JsonContent.Create(body)
			};
			long sent = Stopwatch.GetTimestamp();
			using var trace = new InferenceTrace.Attempt(attempt + 1, budget, body.temperature, token, load);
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
						if (conciseVision && AnswerInstructions.BareOption(result.Content) is { } option)
						{
							trace.Metrics.BareOptionNormalized = true;
							trace.Metrics.AnswerChars = option.Length;
							await emit(new(ReplaceText: option)).ConfigureAwait(false);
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
}
