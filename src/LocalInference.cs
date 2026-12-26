using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;

namespace OfflineAnswer;

internal static class LocalInference
{
	// Limit runaway reasoning without trying to infer difficulty from the user's words.
	internal static int ReasoningLimit(int context) => Math.Min(1024, context / 8);

	internal static async Task RunAsync(HttpClient client, Uri address, string model, int context, Question question,
		string reference, Func<AnswerChunk, ValueTask> emit, CancellationToken token, Action<string>? log = null)
	{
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
			var body = new
			{
				model,
				messages = AnswerInstructions.Messages(question, reference, retry),
				chat_template_kwargs = new { enable_thinking = !retry && context >= 2048 },
				max_tokens = context,
				temperature = retry ? 0.0 : 0.3,
				repeat_penalty = 1.06,
				seed = 42,
				cache_prompt = true,
				stream = true
			};
			using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(address, "v1/chat/completions"))
			{
				Content = JsonContent.Create(body)
			};
			var elapsed = Stopwatch.StartNew();
			using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
			if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.RequestEntityTooLarge)
			{
				if (reference.Length > 0) continue;
				throw new AnswerUnavailableException(question.Image.IsEmpty
					? "本地模型无法处理本次输入，请检查上下文容量或分段提问。"
					: "本地模型无法处理这张图片，请缩小选区后重试。");
			}
			response.EnsureSuccessStatusCode();
			using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
			var result = await SseChatStream.ReadAsync(stream, emit, token).ConfigureAwait(false);
			log?.Invoke($"本地作答耗时 {elapsed.Elapsed.TotalSeconds:F1} 秒，结束状态 {result.Status}。");
			switch (result.Status)
			{
				case SseFinishStatus.Stop when !string.IsNullOrWhiteSpace(result.Content):
					return;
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
	}
}
