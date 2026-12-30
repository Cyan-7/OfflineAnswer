using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace OfflineAnswer;

internal enum OnlineVerifyStatus
{
	NotConfigured,
	Configured,
	Verifying,
	ModelAvailable,
	ModelNotFound,
	ConnectedModelUnknown,
	Failed
}

internal sealed record OnlineVerifyResult(
	OnlineVerifyStatus Status,
	string Message,
	bool? VisionSupported = null);

internal sealed class DeepSeekProvider : IStreamingAnswerProvider
{
	private readonly Func<string?> readKey;
	private readonly string endpoint;
	private readonly string modelName;
	private readonly bool supportsVision;
	private readonly string serviceLabel;
	private readonly HttpClient client;

	internal string Endpoint => endpoint;
	internal string ModelName => modelName;

	internal DeepSeekProvider(
		Func<string?> readKey,
		string baseUrl,
		string? model = null,
		bool supportsVision = false,
		bool allowLocalHttp = false,
		HttpMessageHandler? handler = null)
	{
		if (!AppSettings.TryNormalizeBaseUrl(baseUrl, allowLocalHttp, out string normalized, out string? error))
			throw new AnswerUnavailableException(error ?? "接口地址无效。");

		this.readKey = readKey;
		endpoint = normalized;
		modelName = string.IsNullOrWhiteSpace(model) ? AppSettings.DefaultOnlineModel : model.Trim();
		this.supportsVision = supportsVision;
		serviceLabel = FormatServiceHost(normalized);
		client = new(handler ?? new HttpClientHandler { AllowAutoRedirect = false })
		{
			BaseAddress = new Uri(normalized + "/"),
			Timeout = Timeout.InfiniteTimeSpan
		};
	}

	private static string FormatServiceHost(string normalizedUrl)
	{
		if (Uri.TryCreate(normalizedUrl, UriKind.Absolute, out var uri))
			return uri.IsDefaultPort ? uri.Host : uri.Authority;
		return "在线";
	}

	public string OnlineService => serviceLabel;
	public ProviderDescriptor Descriptor => new(true, serviceLabel, endpoint, modelName);

	public Task PrepareAsync(CancellationToken token)
	{
		_ = Key();
		return Task.CompletedTask;
	}

	private string Key()
	{
		string? key = readKey()?.Trim();
		if (string.IsNullOrEmpty(key) || key.Any(c => c <= ' ' || c > '~'))
			throw new AnswerUnavailableException("请在「在线服务」中设置有效的 API Key。");
		return key;
	}

	private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
	{
		request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Key());
		var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
		if (response.IsSuccessStatusCode) return response;
		var error = (int)response.StatusCode switch
		{
			401 or 403 => "验证失败，请检查 API Key。",
			402 => "余额不足，请检查账户。",
			429 => "请求过于频繁，请稍后重试。",
			413 => "内容过大，请缩小选区。",
			_ => $"服务请求失败（{(int)response.StatusCode}），请稍后重试。"
		};
		response.Dispose();
		throw new AnswerUnavailableException(error);
	}

	internal async Task<OnlineVerifyResult> VerifyAsync(CancellationToken token)
	{
		using var request = new HttpRequestMessage(HttpMethod.Get, "models");
		using var response = await SendAsync(request, token).ConfigureAwait(false);
		using var json = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(token), cancellationToken: token);
		if (!json.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
			throw new AnswerUnavailableException("服务响应异常，请稍后重试。");

		int count = 0;
		bool found = false;
		foreach (var item in data.EnumerateArray())
		{
			count++;
			if (item.ValueKind == JsonValueKind.Object
				&& item.TryGetProperty("id", out var idProp)
				&& idProp.ValueKind == JsonValueKind.String
				&& string.Equals(idProp.GetString(), modelName, StringComparison.OrdinalIgnoreCase))
			{
				found = true;
				break;
			}
		}

		if (count == 0)
			return new(OnlineVerifyStatus.ConnectedModelUnknown, "连接成功，但服务未返回模型列表，无法确认当前模型。");
		if (found)
			return new(OnlineVerifyStatus.ModelAvailable, $"连接成功，模型 {modelName} 可用。");
		return new(OnlineVerifyStatus.ModelNotFound, $"连接成功，但模型列表中未找到 {modelName}。");
	}

	public IAsyncEnumerable<AnswerChunk> StreamAsync(Question question, CancellationToken token) =>
		AnswerStream.Run((emit, cancellation) => GenerateAsync(question, emit, cancellation), token);

	private async Task GenerateAsync(Question question, Func<AnswerChunk, ValueTask> emit, CancellationToken token)
	{
		token.ThrowIfCancellationRequested();
		AnswerInstructions.Validate(question);
		if (!question.Image.IsEmpty && !supportsVision)
			throw new AnswerUnavailableException("当前在线模型未启用视觉输入。");

		using var request = new HttpRequestMessage(HttpMethod.Post, "chat/completions");
		request.Content = JsonContent.Create(new
		{
			model = modelName,
			stream = true,
			messages = AnswerInstructions.Messages(question)
		});

		await emit(new AnswerChunk(Stage: "连接中")).ConfigureAwait(false);
		long started = System.Diagnostics.Stopwatch.GetTimestamp();
		int? httpStatus = null;
		string finish = "interrupted";
		var metrics = new InferenceMetrics();
		using var monitor = new GenerationMonitor(token);
		try
		{
			using var response = await SendAsync(request, monitor.Token).ConfigureAwait(false);
			httpStatus = (int)response.StatusCode;
			using var stream = await response.Content.ReadAsStreamAsync(monitor.Token).ConfigureAwait(false);
			var result = await SseChatStream.ReadAsync(
				stream,
				emit,
				monitor.Token, started, metrics, monitor: monitor).ConfigureAwait(false);

			switch (result.Status)
			{
				case SseFinishStatus.Stop:
					if (string.IsNullOrWhiteSpace(result.Content))
					{
						finish = GenerationEndReason.EmptyResponse.ToString();
						throw new GenerationInterrupted(GenerationEndReason.EmptyResponse);
					}
					finish = GenerationEndReason.Completed.ToString();
					break;
				case SseFinishStatus.Length:
					finish = GenerationEndReason.LengthLimitUnknown.ToString();
					throw new GenerationInterrupted(GenerationEndReason.LengthLimitUnknown);
				case SseFinishStatus.OtherReason:
					finish = "other_reason";
					throw new AnswerUnavailableException("回答未完成，请调整题目后重试。");
				default:
					finish = GenerationEndReason.TransportInterrupted.ToString();
					throw new AnswerUnavailableException("连接中断，回答未完成，请重试。");
			}
		}
		catch (Exception ex) when (monitor.Token.IsCancellationRequested && !token.IsCancellationRequested &&
			ex is OperationCanceledException or IOException or HttpRequestException)
		{
			finish = GenerationEndReason.Stalled.ToString();
			throw new GenerationInterrupted(GenerationEndReason.Stalled);
		}
		finally
		{
			AppLog.Event("online_generation", new
			{
				attemptId = RequestAccounting.Current?.Attempt(metrics), itemId = RequestAccounting.Current?.ItemId,
				requestId = AppLog.Request.Value, generatedChars = metrics.RawAnswerChars,
				isLoopback = AppSettings.IsLoopbackHttpUrl(endpoint),
				image = !question.Image.IsEmpty, imageBytes = question.Image.Length,
				http = httpStatus, finish = token.IsCancellationRequested ? GenerationMonitor.CancellationReason.ToString() : finish,
				finishReason = metrics.StopReasonRaw,
				elapsedMs = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds,
				metrics.FirstTokenMs, metrics.FirstAnswerMs,
				sseChunks = metrics.SseChunks > 0 ? (int?)metrics.SseChunks : null,
				metrics.ThinkingChars, metrics.AnswerChars,
				promptTokens = metrics.PromptTokens > 0 ? (int?)metrics.PromptTokens : null,
				generatedTokens = metrics.GeneratedTokens > 0 ? (int?)metrics.GeneratedTokens : null
			});
		}
	}

	public Task<string> AnswerAsync(Question question, CancellationToken token) =>
		AnswerStream.CollectAsync(StreamAsync(question, token), token);

	public void Dispose() => client.Dispose();
}
