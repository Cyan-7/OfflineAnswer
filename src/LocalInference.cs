using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;

namespace OfflineAnswer;

internal static class LocalInference
{
	// Limit runaway reasoning without trying to infer difficulty from the user's words.
	internal static int ReasoningLimit(int context) => Math.Min(1024, context / 8);

	internal static async Task<InferenceMetrics> RunAsync(HttpClient client, Uri address, string model, int context, Question question,
		string reference, Func<AnswerChunk, ValueTask> emit, CancellationToken token,
		int? reasoningBudget = null)
	{
		long started = Stopwatch.GetTimestamp();
		for (int attempt = 0; attempt < 2; attempt++)
		{
			token.ThrowIfCancellationRequested();
			bool retry = attempt != 0;
			if (retry)
			{
				reference = "";
				await emit(new(ReplaceText: "", Stage: "重新作答", ReferenceSource: "")).ConfigureAwait(false);
			}

			// The engine counts the actual prompt (including image tokens) and stops at the
			// context boundary with context shifting disabled. Never cut the original input.
			int maxReasoning = ReasoningLimit(context);
			int budget = retry || context < 2048 ? 0 : Math.Clamp(reasoningBudget ?? maxReasoning, 0, maxReasoning);
			var body = new
			{
				model,
				messages = AnswerInstructions.Messages(question, reference, retry),
				chat_template_kwargs = new { enable_thinking = !retry && context >= 2048 },
				reasoning_budget_tokens = budget,
				max_tokens = context,
				// Keep full-budget sampling intact. Reduce variance when reasoning is constrained.
				temperature = retry || budget < maxReasoning ? 0.0 : 0.3,
				repeat_penalty = 1.06,
				seed = 42,
				cache_prompt = true,
				stream_options = new { include_usage = true },
				stream = true
			};
			using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(address, "v1/chat/completions"))
			{
				Content = JsonContent.Create(body)
			};
			long sent = Stopwatch.GetTimestamp();
			using var trace = new InferenceTrace.Attempt(attempt + 1, budget, body.temperature, token);
			using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
			trace.Http = (int)response.StatusCode;
			trace.Finish = response.IsSuccessStatusCode ? "interrupted" : "http_error";
			if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.RequestEntityTooLarge)
			{
				if (reference.Length > 0) continue;
				throw new AnswerUnavailableException(question.Image.IsEmpty
					? "本地模型无法处理本次输入，请检查上下文容量或分段提问。"
					: "本地模型无法处理这张图片，请缩小选区后重试。");
			}
			response.EnsureSuccessStatusCode();
			using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
			var result = await SseChatStream.ReadAsync(stream, emit, token, sent, trace.Metrics).ConfigureAwait(false);
			trace.Finish = result.Status == SseFinishStatus.Stop && string.IsNullOrWhiteSpace(result.Content)
				? "empty" : result.Status.ToString();
			trace.AnswerChars = result.Content.Length;
			switch (result.Status)
			{
				case SseFinishStatus.Stop when !string.IsNullOrWhiteSpace(result.Content):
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
					if (!retry) continue;
					throw new AnswerUnavailableException("本地模型未返回正文，请重试。");
				case SseFinishStatus.Length:
					if (!retry) continue;
					throw new AnswerUnavailableException("回答超出本机上下文，请分段提问。");
				default:
					throw new AnswerUnavailableException("本地模型输出未正常结束，请重试。");
			}
		}
		throw new UnreachableException();
	}
}
