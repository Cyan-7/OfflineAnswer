using System.Drawing;
using System.Net;
using System.Text.Json;
using OfflineAnswer;

internal static class OnlineTests
{
	internal static async Task Run()
	{
		if (ScreenSelection.Clip(new Point(110, 120), new Point(-1, 10), new Size(100, 100))
			!= new Rectangle(0, 10, 100, 90)) throw new Exception("Bad crop");

		// 1. Endpoint-bound credentials & strict URL validation.
		var store = new MemoryCredentialStore();
		ApiCredential.Store = store;
		ApiCredential.ClearSessionCache();
		try
		{
			string endpointA = "https://service-a.example.com";
			string endpointB = "https://service-b.example.com";
			if (!ApiCredential.Write(endpointA, "key-for-a"))
				throw new Exception("Failed to persist key for endpoint A");
			if (ApiCredential.Read(endpointA) != "key-for-a")
				throw new Exception("Could not read back key for endpoint A");
			if (ApiCredential.Read(endpointB) != null)
				throw new Exception("Credential leaked from endpoint A to endpoint B!");

			// Failed store write must NOT alter active session key.
			if (!ApiCredential.Write(endpointA, "session-key-a", persist: false))
				throw new Exception("Session write failed");
			store.FailWrites = true;
			if (ApiCredential.Write(endpointA, "bad-new-key", persist: true))
				throw new Exception("Expected store write failure");
			if (ApiCredential.Read(endpointA) != "session-key-a")
				throw new Exception("Failed persist mutated active session key!");
			store.FailWrites = false;
			ApiCredential.ClearSessionCache();

			// Legacy migration applies ONLY to default DeepSeek endpoint.
			store.Seed("OfflineAnswer/DeepSeek", "legacy-ds-key");
			if (ApiCredential.Read(AppSettings.DefaultOnlineBaseUrl) != "legacy-ds-key")
				throw new Exception("Legacy key did not migrate for default DeepSeek endpoint");
			if (ApiCredential.Read("https://other.example.com") != null)
				throw new Exception("Legacy key leaked to non-default endpoint!");

			// Strict URL validation rejects typos and remote HTTP, gates loopback HTTP.
			if (AppSettings.TryNormalizeBaseUrl("htps://api.deepseek.com", false, out _, out _))
				throw new Exception("Accepted invalid scheme typo");
			if (AppSettings.TryNormalizeBaseUrl("http://remote.example.com", false, out _, out _))
				throw new Exception("Accepted remote plaintext HTTP");
			if (AppSettings.TryNormalizeBaseUrl("http://127.0.0.1:11434", false, out _, out _))
				throw new Exception("Accepted loopback HTTP without explicit allow flag");
			if (!AppSettings.TryNormalizeBaseUrl("http://127.0.0.1:11434/v1/", true, out string loopNorm, out _)
				|| loopNorm != "http://127.0.0.1:11434/v1")
				throw new Exception("Rejected explicitly allowed loopback HTTP");

			// Provider constructor refuses invalid URLs (never redirects to default service).
			try
			{
				using var bad = new DeepSeekProvider(() => "k", "htps://wrong.example.com", "m");
				throw new Exception("Provider accepted invalid URL");
			}
			catch (AnswerUnavailableException) { }

			// Service label uses actual host instead of substring brand guessing.
			using var spoof = new DeepSeekProvider(() => "k", "https://evil-deepseek.example.com", "m");
			if (spoof.OnlineService != "evil-deepseek.example.com")
				throw new Exception($"Service label spoofed brand: {spoof.OnlineService}");

			// 2. VerifyAsync checks actual model list.
			var verifyHandler = new VerifyMock();
			using var verifyAvailable = new DeepSeekProvider(() => "k", endpointA, "target-model", handler: verifyHandler);
			verifyHandler.ModelsJson = """{"data":[{"id":"other"},{"id":"target-model"}]}""";
			if ((await verifyAvailable.VerifyAsync(default)).Status != OnlineVerifyStatus.ModelAvailable)
				throw new Exception("Verify did not detect available model");
			verifyHandler.ModelsJson = """{"data":[{"id":"other"}]}""";
			if ((await verifyAvailable.VerifyAsync(default)).Status != OnlineVerifyStatus.ModelNotFound)
				throw new Exception("Verify did not detect missing model");
			verifyHandler.ModelsJson = """{"data":[]}""";
			if ((await verifyAvailable.VerifyAsync(default)).Status != OnlineVerifyStatus.ConnectedModelUnknown)
				throw new Exception("Verify did not handle empty model list");
		}
		finally
		{
			ApiCredential.ClearSessionCache();
			ApiCredential.Store = new WindowsCredentialStore();
		}

		// 3. Direct screenshot capture & streaming (immediate send, buffer zeroed).
		var binding = HotkeyBinding.Parse("Ctrl+L")!;
		var http = new Mock();
		using var api = new DeepSeekProvider(() => "unit-test", "https://api.deepseek.com", "deepseek-flash", supportsVision: true, allowLocalHttp: false, handler: http);
		using var dest = new Fixture();
		var workflow = new AnswerWorkflow(dest, api, dest);

		byte[] image = [1, 2, 3];
		var direct = new DirectScreenshotSource(image, 77, 42);
		var deltas = new List<string>();
		var stages = new List<string>();
		workflow.Changed += () =>
		{
			if (workflow.View.Streaming)
			{
				deltas.Add(workflow.View.Text);
				if (!string.IsNullOrEmpty(workflow.View.Stage)) stages.Add(workflow.View.Stage);
			}
		};
		await workflow.RunAsync(binding, h => { if (h != 77) throw new Exception(); }, default, direct);
		if (image.Any(b => b != 0)) throw new Exception("Screenshot buffer was not zeroed");
		if (!deltas.Contains("ans") || workflow.View.Text != "answer" || dest.Writes != 1)
			throw new Exception("Broken stream or private reasoning exposed");
		if (!stages.Contains("思考中") || !stages.Contains("生成中"))
			throw new Exception("Missing streaming stage callbacks");

		// Calling same consumed direct source again does not re-send.
		await workflow.RunAsync(binding, _ => throw new Exception(), default, direct);
		if (http.Calls != 1) throw new Exception("Repeated send");

		// 4. Online text question (no screenshot required).
		dest.Input = new CapturedQuestion(new Question("单选题：1+1=?\nA. 1\nB. 2"), 88, 43);
		http.ExpectImage = false;
		await workflow.RunAsync(binding, h => { if (h != 88) throw new Exception(); }, default);
		if (http.Calls != 2 || dest.Writes != 2) throw new Exception("Online text question failed");

		http.ExpectedText = "    请用 Markdown 表格比较 TCP 与 UDP。\n";
		if (await api.AnswerAsync(new Question(http.ExpectedText), default) != "answer")
			throw new Exception("Explicit formatting request was lost");

		// 5. Shared SSE strict finish checks: missing finish_reason, [DONE] without stop, length, content_filter, empty body.
		http.ExpectImage = true;
		string[] badEndings =
		[
			"",
			"\ndata: [DONE]\n",
			"\ndata: {\"choices\":[{\"delta\":{},\"finish_reason\":\"length\"}]}\n\ndata: [DONE]\n",
			"\ndata: {\"choices\":[{\"delta\":{},\"finish_reason\":\"content_filter\"}]}\n\ndata: [DONE]\n"
		];
		foreach (var ending in badEndings)
		{
			http.Status = HttpStatusCode.OK;
			http.CustomEnding = ending;
			var retryShot = new DirectScreenshotSource([4, 5, 6], 77, 42);
			await workflow.RunAsync(binding, _ => { }, default, retryShot);
			if (workflow.View is not { Phase: AnswerPhase.Partial, Text.Length: > 0, Delivery: null })
				throw new Exception($"Interrupted SSE did not preserve the partial response: {ending}");
			if (dest.Writes != 2) throw new Exception("Partial answer delivered");
		}
		foreach (var status in new[] { HttpStatusCode.Unauthorized, HttpStatusCode.TooManyRequests })
		{
			http.Status = status;
			http.CustomEnding = "";
			var retryShot = new DirectScreenshotSource([4, 5, 6], 77, 42);
			try
			{
				await workflow.RunAsync(binding, _ => { }, default, retryShot);
				throw new Exception("Error status accepted");
			}
			catch (AnswerUnavailableException) { }
			if (dest.Writes != 2) throw new Exception("Error answer delivered");
		}
	}

	private sealed class MemoryCredentialStore : ICredentialStore
	{
		private readonly Dictionary<string, string> data = new(StringComparer.OrdinalIgnoreCase);
		internal bool FailWrites;

		internal void Seed(string target, string secret) => data[target] = secret;
		public string? Read(string target) => data.GetValueOrDefault(target);
		public bool Write(string target, string secret)
		{
			if (FailWrites) return false;
			data[target] = secret;
			return true;
		}
		public bool Delete(string target) => data.Remove(target);
	}

	private sealed class VerifyMock : HttpMessageHandler
	{
		internal string ModelsJson = """{"data":[]}""";
		protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
			Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(ModelsJson) });
	}

	private sealed class Mock : HttpMessageHandler
	{
		internal int Calls;
		internal HttpStatusCode Status = HttpStatusCode.OK;
		internal string? CustomEnding;
		internal bool ExpectImage = true;
		internal string ExpectedText = "单选题：1+1=?\nA. 1\nB. 2";

		protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
		{
			Calls++;
			if (request.RequestUri?.AbsoluteUri != "https://api.deepseek.com/chat/completions" ||
				request.Headers.Authorization?.ToString() != "Bearer unit-test")
				throw new Exception("Endpoint mismatch: " + request.RequestUri);

			using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
			var body = json.RootElement;
			foreach (string key in new[] { "grammar", "reasoning_budget_tokens", "chat_template_kwargs", "cache_prompt", "repeat_penalty" })
				if (body.TryGetProperty(key, out _)) throw new Exception($"Local parameter leaked: {key}");
			var instructions = body.GetProperty("messages")[0].GetProperty("content").GetString()!;
			if (!instructions.StartsWith(AnswerInstructions.General, StringComparison.Ordinal) || instructions.Contains("禁止用 Markdown") || (!ExpectImage && instructions != AnswerInstructions.General))
				throw new Exception("Unexpected task or format restrictions");
			if (!body.GetProperty("stream").GetBoolean() || body.GetProperty("model").GetString() != "deepseek-flash")
				throw new Exception("Request body mismatch");

			var userContent = body.GetProperty("messages")[1].GetProperty("content");
			if (ExpectImage)
			{
				if (userContent.ValueKind != JsonValueKind.Array
					|| userContent[1].GetProperty("image_url").GetProperty("url").GetString() != "data:image/png;base64,AQID"
						&& userContent[1].GetProperty("image_url").GetProperty("url").GetString() != "data:image/png;base64,BAUG")
					throw new Exception("Expected image_url payload");
			}
			else
			{
				if (userContent.ValueKind != JsonValueKind.String || userContent.GetString() != ExpectedText)
					throw new Exception("Expected plain text user message");
			}

			const string stream = """
				: keep-alive

				data: {"choices":[{"delta":{"reasoning_content":"private"}}]}

				data: {"choices":[{"delta":{"content":"ans"}}]}

				data: {"choices":[{"delta":{"content":"wer"}}]}

				""";
			string ending = CustomEnding ?? "\ndata: {\"choices\":[{\"delta\":{},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n";
			return new HttpResponseMessage(Status) { Content = new StringContent(stream + ending) };
		}
	}
}
