using System.Diagnostics;
using System.Text.Json;

namespace OfflineAnswer;

internal enum Layer { RawModel, Prompted, WithKnowledge, EndToEnd }
internal enum Fault { None, MidTimeout, MidCancel, Truncated, Timeout, Cancel, Transport, Busy, DeliveryError, Retry }
internal record Fixture(string Cluster, string CaseId, string Variant, string Text, string? Expected,
	string Reply, Fault Fault = Fault.None, int Repeat = 1, string Split = "Smoke");
internal record Policy(bool Prompt, bool Retrieval, bool QualityCheck, bool Delivery, int DeadlineMs)
{
	internal static Policy For(Layer layer) => new(layer != Layer.RawModel,
		layer is Layer.WithKnowledge or Layer.EndToEnd, layer == Layer.EndToEnd, layer == Layer.EndToEnd, 30000);
}

internal record EvaluationRow(string RunId, string Cluster, string CaseId, string Variant, int Repeat,
	string Model, string Retriever, Layer Layer, Policy Effective, string Outcome, bool? OptionCorrect,
	bool? FormatStrict, double Ms, JsonElement End, JsonElement[] Attempts, JsonElement[] AttemptReceipts, JsonElement Presentation, JsonElement Delivery);

internal sealed class EvalHarness
{
	// The registry accepts scripted assets only. No filesystem, sockets, credentials
	// or production clipboard implementations are available to the replay.
	private readonly Dictionary<string, string> models = new();
	private readonly Dictionary<string, IReadOnlyDictionary<string, string>> indexes = new();
	internal void RegisterModel(string id, string asset) => models.Add(id, asset);
	internal void RegisterIndex(string id, IReadOnlyDictionary<string, string> index) =>
		indexes.Add(id, new Dictionary<string, string>(index));

	internal async Task<List<EvaluationRow>> Run(string modelId, string indexId, Fixture[] cases)
	{
		if (cases.GroupBy(c => c.Cluster).Any(g => g.Select(c => c.Split).Distinct().Count() > 1) ||
			cases.DistinctBy(c => (c.Cluster, c.CaseId, c.Variant, c.Repeat)).Count() != cases.Length)
			throw new InvalidDataException("Overlapping source clusters or duplicate comparison keys");
		var rows = new List<EvaluationRow>();
		var run = Guid.NewGuid().ToString("N");
		foreach (var c in cases)
		foreach (var layer in Enum.GetValues<Layer>())
			rows.Add(await Replay(run, modelId, indexId, c, layer));
		return rows;
	}

	private sealed class Ports(Fixture sample) : IQuestionSource, IAnswerDestination
	{
		internal int Writes;
		public Task<CapturedQuestion?> CaptureAsync(HotkeyBinding binding, CancellationToken token) =>
			Task.FromResult<CapturedQuestion?>(new(new(sample.Text), 0, 1));
		public Task<ClipboardWrite> DeliverAsync(CapturedQuestion question, string answer, TimeSpan elapsed, CancellationToken token)
		{
			++Writes;
			token.ThrowIfCancellationRequested();
			if (sample.Fault == Fault.DeliveryError) throw new IOException();
			return Task.FromResult(sample.Fault == Fault.Busy ? ClipboardWrite.Busy : ClipboardWrite.Written);
		}
	}

	private sealed class InterruptedStream(byte[] bytes, CancellationTokenSource stop) : MemoryStream(bytes)
	{
		public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
		{
			if (Position == Length) stop.Cancel();
			return base.ReadAsync(buffer, token);
		}
	}

	private sealed class Script(Fixture sample, string asset, string reference, Policy policy,
		CancellationTokenSource deadline, CancellationTokenSource user) : HttpMessageHandler
	{
		internal int Calls;
		internal bool Invalid;
		protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
		{
			using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
			var messages = body.RootElement.GetProperty("messages");
			Invalid |= body.RootElement.GetProperty("model").GetString() != asset ||
				(messages[0].GetProperty("role").GetString() == "system") != policy.Prompt ||
				(reference.Length > 0 && messages[messages.GetArrayLength()-1].GetProperty("content").GetString()!.Contains(reference)
					!= (Calls == 0 || sample.Fault != Fault.Retry));
			Calls++;
			if (sample.Fault == Fault.Timeout) deadline.Cancel();
			if (sample.Fault == Fault.Cancel) user.Cancel();
			token.ThrowIfCancellationRequested();
			if (sample.Fault == Fault.Transport) throw new HttpRequestException();
			string reply = sample.Fault == Fault.Retry && Calls == 1 ? " " : sample.Reply;
			string? finish = sample.Fault is Fault.Truncated or Fault.MidTimeout or Fault.MidCancel ? null : "stop";
			var chunk = new { choices = new[] { new { delta = new { content = reply, reasoning_content = "abc" }, finish_reason = finish } } };
			var sse = "data: " + JsonSerializer.Serialize(chunk) + "\n\n" + (finish == null ? "" : "data: [DONE]\n\n");
			HttpContent content = sample.Fault is Fault.MidTimeout or Fault.MidCancel
				? new StreamContent(new InterruptedStream(System.Text.Encoding.UTF8.GetBytes(sse),
					sample.Fault == Fault.MidTimeout ? deadline : user))
				: new StringContent(sse);
			return new(System.Net.HttpStatusCode.OK) { Content = content };
		}
	}

	private sealed class Provider(HttpClient client, string asset, string reference, Policy policy) : IStreamingAnswerProvider
	{
		public void Dispose() => client.Dispose();
		public Task PrepareAsync(CancellationToken token) => Task.CompletedTask;
		public Task<string> AnswerAsync(Question question, CancellationToken token) =>
			AnswerStream.CollectAsync(StreamAsync(question, token), token);
		public IAsyncEnumerable<AnswerChunk> StreamAsync(Question question, CancellationToken token) =>
			AnswerStream.Run(async (emit, ct) =>
			{
				var exam = new ExamRequest(new AnswerStrategy { ParsePaper = policy.QualityCheck,
					SpecialtyPrompts = policy.QualityCheck, QualityCheck = policy.QualityCheck, DynamicBudget = false });
				exam.Read(question.Text);
				await LocalInference.RunAsync(client, new Uri("http://replay.invalid/"), asset, 4096,
					question, reference, emit, ct, reasoningBudget: 64, seed: 42, exam: exam, protocolOnly: !policy.Prompt);
			}, token);
	}

	internal async Task<EvaluationRow> Replay(string run, string model, string index, Fixture c, Layer layer)
	{
		if (FieldTestLog.Current != null) throw new InvalidOperationException("Private capture active");
		var policy = Policy.For(layer);
		var asset = models[model];
		string reference = policy.Retrieval ? indexes[index].GetValueOrDefault(c.Text, "") : "";
		using var deadline = new CancellationTokenSource(policy.DeadlineMs);
		using var user = new CancellationTokenSource();
		using var linked = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token, user.Token);
		var handler = new Script(c, asset, reference, policy, deadline, user);
		using var provider = new Provider(new HttpClient(handler), asset, reference, policy);
		var ports = new Ports(c);
		var workflow = new AnswerWorkflow(ports, provider, ports, () => 1);
		workflow.Changed += () => workflow.ConfirmPresentation(workflow.View);
		var events = new List<(string Name, JsonElement Data)>();
		var oldSink = AppLog.EvaluationSink.Value;
		var oldDeadline = GenerationMonitor.Deadline.Value;
		var oldId = AppLog.Request.Value;
		AppLog.Request.Value = null;
		GenerationMonitor.Deadline.Value = deadline.Token;
		AppLog.EvaluationSink.Value = (name, data) =>
		{
			lock (events) events.Add((name, JsonSerializer.SerializeToElement(data, AppLog.Json)));
		};
		var timer = Stopwatch.StartNew();
		string? answer = null;
		try
		{
			if (policy.Delivery)
			{
				await workflow.RunAsync(HotkeyBinding.Parse("Ctrl+L")!, _ => { }, linked.Token);
				if (workflow.View.Phase == AnswerPhase.Complete) answer = workflow.View.CopyAnswer;
			}
			else
			{
				using var meter = new RequestAccounting();
				try
				{
					answer = await provider.AnswerAsync(new(c.Text), linked.Token);
					meter.End(GenerationEndReason.Completed, false, 0, timer.ElapsedMilliseconds);
				}
				catch (Exception ex)
				{
					meter.End(GenerationInterrupted.Classify(ex), false, 0, timer.ElapsedMilliseconds);
					throw;
				}
			}
		}
		catch (Exception ex) when (ex is OperationCanceledException or AnswerUnavailableException or HttpRequestException or IOException) { }
		finally
		{
			timer.Stop();
			AppLog.EvaluationSink.Value = oldSink;
			GenerationMonitor.Deadline.Value = oldDeadline;
			AppLog.Request.Value = oldId;
		}
		if (handler.Invalid || (!policy.Delivery && ports.Writes != 0)) throw new InvalidDataException($"Policy mismatch {c.CaseId}/{layer}/{handler.Calls}");
		JsonElement One(string name) => events.Single(e => e.Name == name).Data;
		var end = One("request_end");
		var outcome = end.GetProperty("outcome").GetString()!;
		bool score = c.Expected != null && outcome == "ok";
		return new(run, c.Cluster, c.CaseId, c.Variant, c.Repeat, model, index, layer, policy, outcome,
			score ? string.Equals(answer?.Trim(), c.Expected, StringComparison.OrdinalIgnoreCase) : null,
			score ? answer?.Length == 1 && answer[0] is >= 'A' and <= 'Z' : null,
			timer.Elapsed.TotalMilliseconds, end, events.Where(e => e.Name == "generation").Select(e => e.Data).ToArray(),
			events.Where(e => e.Name == "attempt_receipt").Select(e => e.Data).ToArray(),
			One("presentation_receipt"), One("delivery_receipt"));
	}
}
