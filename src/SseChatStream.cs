using System.Text;
using System.Text.Json;

namespace OfflineAnswer;

internal enum SseFinishStatus
{
	Stop,
	Length,
	OtherReason,
	Incomplete
}

internal sealed record SseStreamResult(
	string Content,
	SseFinishStatus Status,
	string? FinishReason,
	bool SawDoneMarker);

internal static class SseChatStream
{
	internal static async Task<SseStreamResult> ReadAsync(
		Stream stream,
		Func<AnswerChunk, ValueTask>? emit,
		CancellationToken token)
	{
		using var reader = new StreamReader(stream);
		var buffer = new StringBuilder();
		string? finishReason = null;
		bool sawDone = false;
		bool thinkingNotified = false;
		bool generatingNotified = false;

		while (await reader.ReadLineAsync(token).ConfigureAwait(false) is { } line)
		{
			if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
			string data = line[5..].Trim();
			if (data == "[DONE]")
			{
				sawDone = true;
				break;
			}
			if (data.Length == 0) continue;

			using var json = JsonDocument.Parse(data);
			if (!json.RootElement.TryGetProperty("choices", out var choices)
				|| choices.ValueKind != JsonValueKind.Array)
			{
				throw new AnswerUnavailableException("服务响应异常，请重试。");
			}
			if (choices.GetArrayLength() == 0) continue;

			var choice = choices[0];
			if (choice.TryGetProperty("finish_reason", out var reason)
				&& reason.ValueKind == JsonValueKind.String)
			{
				string? value = reason.GetString();
				if (!string.IsNullOrEmpty(value))
					finishReason = value;
			}

			if (choice.TryGetProperty("delta", out var delta) && delta.ValueKind == JsonValueKind.Object)
			{
				if (!thinkingNotified && delta.TryGetProperty("reasoning_content", out var reasoning)
					&& reasoning.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(reasoning.GetString()))
				{
					thinkingNotified = true;
					if (emit != null)
						await emit(new AnswerChunk(Stage: "思考中")).ConfigureAwait(false);
				}
				if (delta.TryGetProperty("content", out var content)
					&& content.ValueKind == JsonValueKind.String
					&& content.GetString() is { Length: > 0 } part)
				{
					buffer.Append(part);
					if (emit != null)
					{
						if (!generatingNotified)
						{
							generatingNotified = true;
							await emit(new AnswerChunk(Delta: part, Stage: "生成中")).ConfigureAwait(false);
						}
						else
						{
							await emit(new AnswerChunk(Delta: part)).ConfigureAwait(false);
						}
					}
				}
			}
		}

		SseFinishStatus status = finishReason switch
		{
			"stop" => SseFinishStatus.Stop,
			"length" => SseFinishStatus.Length,
			{ Length: > 0 } => SseFinishStatus.OtherReason,
			_ => SseFinishStatus.Incomplete
		};
		return new SseStreamResult(buffer.ToString(), status, finishReason, sawDone);
	}
}
