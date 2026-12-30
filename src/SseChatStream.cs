using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace OfflineAnswer;

internal enum SseFinishStatus
{
	Stop,
	Length,
	ReasoningLoop,
	OtherReason,
	Incomplete
}

internal sealed record SseStreamResult(
	string Content,
	SseFinishStatus Status,
	string? FinishReason,
	bool SawDoneMarker,
	InferenceMetrics Metrics);

internal static class SseChatStream
{
	internal static async Task<SseStreamResult> ReadAsync(
		Stream stream,
		Func<AnswerChunk, ValueTask>? emit,
		CancellationToken token,
		long requestStart = 0, InferenceMetrics? measurement = null, GenerationMonitor? monitor = null,
		ReasoningLoopDetector? reasoningLoop = null)
	{
		using var reader = new StreamReader(stream);
		var buffer = new StringBuilder();
		var metrics = measurement ?? new InferenceMetrics();
		long started = requestStart != 0 ? requestStart : Stopwatch.GetTimestamp();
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
			metrics.SseChunks++;
			// llama-server can put usage and timings in a separate, empty choices chunk.
			if (requestStart != 0) metrics.ReadTimings(json.RootElement);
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
				{
					finishReason = value;
					metrics.StopReasonRaw = value;
				}
			}

			if (choice.TryGetProperty("delta", out var delta) && delta.ValueKind == JsonValueKind.Object)
			{
				if (delta.TryGetProperty("reasoning_content", out var reasoning)
					&& reasoning.ValueKind == JsonValueKind.String && reasoning.GetString() is { Length: > 0 } thought)
				{
					monitor?.Progress(thought);
					metrics.ThinkingChars += thought.Length;
					if (!string.IsNullOrWhiteSpace(thought)) metrics.FirstTokenMs ??= Stopwatch.GetElapsedTime(started).TotalMilliseconds;
					if (!thinkingNotified && emit != null)
						await emit(new AnswerChunk(Stage: "思考中")).ConfigureAwait(false);
					thinkingNotified = true;
					// A co-delivered answer always wins, even at the loop boundary.
					if (!metrics.FirstAnswerMs.HasValue && reasoningLoop?.Append(thought) == true &&
						!(delta.TryGetProperty("content", out var answer) && answer.ValueKind == JsonValueKind.String &&
							!string.IsNullOrWhiteSpace(answer.GetString())))
						return new("", SseFinishStatus.ReasoningLoop, null, false, metrics);
				}
				if (delta.TryGetProperty("content", out var content)
					&& content.ValueKind == JsonValueKind.String
					&& content.GetString() is { Length: > 0 } part)
				{
					if (!string.IsNullOrWhiteSpace(part))
					{
						monitor?.Progress(part);
						metrics.FirstAnswerMs ??= Stopwatch.GetElapsedTime(started).TotalMilliseconds;
						metrics.FirstTokenMs ??= metrics.FirstAnswerMs;
					}
					buffer.Append(part);
					metrics.RawAnswerChars = metrics.AnswerChars = buffer.Length;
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
					if (monitor?.Repeats(buffer) == true)
						throw new GenerationInterrupted(GenerationEndReason.Repetition);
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
		metrics.TotalMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
		return new SseStreamResult(buffer.ToString(), status, finishReason, sawDone, metrics);
	}
}
