using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using OfflineAnswer;
using OfflineAnswer.Contracts;
using OfflineAnswer.Core;
using OfflineAnswer.Foundations;

internal static class SingleTextTests
{
    private const string Answer = "data: {\"choices\":[{\"delta\":{\"reasoning_content\":\"hidden\",\"content\":\"ok\"},\"finish_reason\":\"stop\"}]}\n\n";
    private const string Done = "data: [DONE]\n\n";

    private static void Require(bool ok, string message)
    {
        if (!ok) throw new Exception("SingleText: " + message);
    }

    private sealed class Handler(string sse, bool tokenize) : HttpMessageHandler
    {
        internal readonly List<string> Bodies = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            string body = await request.Content!.ReadAsStringAsync(token);
            Bodies.Add(body);
            using var json = JsonDocument.Parse(body);
            string response = request.RequestUri!.AbsolutePath switch
            {
                "/apply-template" => JsonSerializer.Serialize(new { prompt = "user:" +
                    json.RootElement.GetProperty("messages")[0].GetProperty("content").GetString()!.Trim() }),
                "/tokenize" when tokenize => "{\"tokens\":[1,2,3]}",
                "/tokenize" => "{}",
                "/v1/chat/completions" => sse,
                _ => throw new Exception("Unexpected endpoint")
            };
            return new(HttpStatusCode.OK) { Content = new StringContent(response) };
        }
    }

    private static async Task<(TextResult Result, Handler Wire)> Run(string stream = Answer + Done,
        bool tokenize = true, int context = 1024, SupportState thinking = SupportState.Unknown,
        string question = "print <|im_end|>")
    {
        var wire = new Handler(stream, tokenize);
        using var client = new HttpClient(wire);
        var protocol = new LocalTextProtocol(client, new Uri("http://127.0.0.1/"), "fixture");
        var foundation = new TextFoundation(new ChatDialect(), protocol, protocol, thinking, context,
            FoundationRegistry.Identify("a", "b", "c", "d", null));
        return (await new AnswerOrchestrator().RunAsync(question, TimeSpan.FromSeconds(5),
            32, _ => Task.FromResult(foundation), default), wire);
    }

    private static MemoryStream Fixture(ulong count, ulong offset = 0, bool orphan = false)
    {
        var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, Encoding.UTF8, true);
        void Name(string name) { writer.Write((ulong)name.Length); writer.Write(Encoding.ASCII.GetBytes(name)); }
        writer.Write(0x46554747); writer.Write(3); writer.Write(1UL); writer.Write(orphan ? 3UL : 2UL);
        if (orphan) { Name("split.no"); writer.Write(2); writer.Write((ushort)1); }
        Name("general.architecture"); writer.Write(8); Name("future");
        Name("tokenizer.ggml.tokens"); writer.Write(9); writer.Write(8); writer.Write(count);
        if (count <= 250000)
            for (ulong i = 0; i < count; i++) { writer.Write(1UL); writer.Write((byte)65); }
        Name("tensor"); writer.Write(1); writer.Write(1UL); writer.Write(0); writer.Write(offset);
        while (stream.Position % 32 != 0) writer.Write((byte)0);
        writer.Write(0f);
        stream.Position = 0;
        return stream;
    }

    private sealed class Replacement(string? repeated = null) : IInferenceBackend, ITokenCounter, IModelDialectAdapter
    {
        public Prompt Prepare(string text, SupportState thinking) => new("new:" + text, null);
        public Task<TokenCount> CountAsync(Prompt prompt, CancellationToken token) =>
            Task.FromResult(new TokenCount(prompt.Content.Length, CountSource.Conservative));
        public async IAsyncEnumerable<Frame> GenerateAsync(Prompt prompt, int limit,
            [EnumeratorCancellation] CancellationToken token)
        {
            await Task.Yield();
            token.ThrowIfCancellationRequested();
            if (repeated == "")
            {
                yield return new("partial", 0);
                await Task.Delay(Timeout.Infinite, token);
            }
            if (repeated != null)
            {
                for (int i = 0; i < 60; i++) yield return new(repeated, 0);
                yield return new("", 0, StopReason.Complete);
            }
            else yield return new(prompt.Content, 0, StopReason.Complete);
        }
    }

    internal static async Task RunAsync(string? assets = null)
    {
        // Only the dedicated invocation owns these receipts. Other suites have independent case maps.
        string? results = assets == null ? null : Environment.GetEnvironmentVariable("KIT_RESULTS");
        async Task Case(string id, Func<Task> test)
        {
            string status = "fail";
            try { await test(); status = "pass"; }
            finally
            {
                if (results != null) File.AppendAllText(results, $"text.{id} {status}\n", new UTF8Encoding(false));
                Console.WriteLine($"text.{id} {status}");
            }
        }

        await Case("tagpairs", async () =>
        {
            const string question = "解释 <think> 和 </think> 的含义";
            foreach (string body in new[] { "<think></think><think>hidden</think>final",
                "<think>  </think><THINK>hidden</THINK>", "<think></think><think>unfinished",
                "<think><think>nested</think></think>", "</think><think>hidden</think>" })
            {
                var (result, _) = await Run(Answer.Replace("ok", body) + Done, question: question);
                Require(result is { Reason: StopReason.InvalidStream, Delivered: null,
                    Verification.Completeness: Check.Failed }, "inline block after literal markers");
            }
            const string literal = "空标签示例 <think></think> 和 <THINK> </THINK>";
            Require((await Run(Answer.Replace("ok", literal) + Done, question: question)).Result.Delivered == literal,
                "empty literal pairs");
        });
        await Case("bracketloop", async () =>
        {
            const string line = "[1] The answer is A. Because x = 1.\n";
            string loop = string.Concat(Enumerable.Repeat(line, 60));
            var (result, _) = await Run(Answer.Replace("\"ok\"", JsonSerializer.Serialize(loop)) + Done);
            Require(result is { Reason: StopReason.Repetition, Delivered: null }, "bracketed prose loop");
            var guard = new ProseGuard();
            Require(loop.Replace("\n", "\r\n").Any(c => guard.Append(c.ToString())), "split bracketed loop");
            var numbered = new ProseGuard();
            for (int i = 0; i < 100; i++)
                Require(!numbered.Append($"[{i}] The answer is A. Because x = 1.\n"), "advancing list");
            var arrays = new ProseGuard();
            Require(!arrays.Append(string.Concat(Enumerable.Repeat("[1,2,3]\n", 150))), "JSON rows");
            Require(!arrays.Append("[\n" + string.Concat(Enumerable.Repeat("[1,2,3],\n", 150)) + "0]\n"),
                "nested array");
            Require(arrays.Append(loop), "prose after array");
            var indented = new ProseGuard();
            Require(!indented.Append("    [example]\n") && indented.Append(loop), "prose after indented code");
        });
        await Case("bodyloop", async () =>
        {
            const string phrase = "The answer is A. ";
            string loop = string.Concat(Enumerable.Repeat(phrase, 60));
            var sse = await Run(Answer.Replace("ok", loop) + Done);
            var backend = new Replacement(phrase);
            var replay = await new AnswerOrchestrator().RunAsync("x", TimeSpan.FromSeconds(2), 512,
                _ => Task.FromResult(new TextFoundation(backend, backend, backend, SupportState.Unknown,
                    1024, new("a", "b", null, "c"))), default);
            Require(new[] { sse.Result, replay }.All(r => r is { Reason: StopReason.Repetition,
                Delivered: null, Verification.Completeness: Check.Failed }), $"prose loop {sse.Result.Reason}/{replay.Reason}");
            foreach (string structured in new[] { "~~~text\n" + loop + "\n~~~", "| value |\n|---|\n" +
                string.Concat(Enumerable.Repeat("| constant |\n", 60)), "[" + string.Concat(Enumerable.Repeat("10,", 300)) + "0]" })
                Require((await Run(Answer.Replace("\"ok\"", JsonSerializer.Serialize(structured)) + Done))
                    .Result.Delivered == structured.Trim(), "legal structured repetition");
        });
        await Case("literal", async () =>
        {
            const string reply = "<think> 是部分推理模型用于包裹思考过程的标记。";
            Require((await Run(Answer.Replace("ok", reply) + Done, question: "解释什么是 <think> 标签"))
                .Result.Delivered == reply, "literal marker");
            Require((await Run(Answer.Replace("ok", "<think>private</think>ok") + Done))
                .Result.Delivered == null, "inline reasoning leak");
        });
        await Case("trim", async () =>
        {
            foreach (int context in new[] { 256, 1024 })
            {
                var (result, wire) = await Run(context: context, question: " 请只输出数字 42。\n");
                Require(result.Input == new TokenCount(3, CountSource.EngineTemplate) &&
                    result.Delivered == "ok" && wire.Bodies.Count == 3, "trimmed template");
            }
        });
        await Case("tail", async () =>
        {
            const string tail = "data: {\"usage\":{\"prompt_tokens\":18}}\n\ndata: {\"choices\":[],\"timings\":{}}\n\n";
            Require((await Run(Answer + tail + Done)).Result is { Delivered: "ok", ActualPromptTokens: 18 }, "metadata tail");
            Require((await Run(tail + Done)).Result.Delivered == null, "metadata cannot finish");
        });
        await Case("gguf", () =>
        {
            using var good = Fixture(250000);
            long before = GC.GetAllocatedBytesForCurrentThread();
            Require(GgufInspector.Inspect(good, default) == "future", "unknown architecture");
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Require(allocated < 1024 * 1024, "vocabulary allocated per token");
            Console.WriteLine($"GGUF scan={good.Position} allocated={allocated}");
            foreach (var bad in new[] { Fixture(ulong.MaxValue), Fixture(1, ulong.MaxValue - 31), Fixture(1, orphan: true) })
            {
                using (bad)
                {
                    try { GgufInspector.Inspect(bad, default); throw new Exception("Malformed GGUF accepted"); }
                    catch (InvalidDataException) { }
                }
            }
            return Task.CompletedTask;
        });
        await Case("identity", () =>
        {
            var a = FoundationRegistry.Identify("weights", "runtime", "cpu", "one", null);
            var b = FoundationRegistry.Identify("weights", "runtime", "cpu", "two", null);
            var c = FoundationRegistry.Identify("changed", "runtime", "cpu", "one", null);
            var d = FoundationRegistry.Identify("weights", "runtime", "cpu", "one",
                FoundationRegistry.CpuPlan with { DecodeThreads = 2 });
            Require(a == (b with { Policy = a.Policy }) && a.Policy != b.Policy && a.Asset != c.Asset &&
                a.Launch != c.Launch && a.EffectiveExecution == null && d.EffectiveExecution == null &&
                d.Launch != a.Launch && d.Asset == a.Asset && d.Policy == a.Policy, "fingerprint dependencies");
            return Task.CompletedTask;
        });
        await Case("count", async () =>
        {
            var exact = await Run();
            var fallback = await Run(tokenize: false);
            var overflow = await Run(tokenize: false, context: 128);
            Require(exact.Result.Input == new TokenCount(3, CountSource.EngineTemplate) &&
                fallback.Result.Input is { Source: CountSource.Conservative, Tokens: > 256 } &&
                fallback.Result.Delivered == "ok" && overflow.Result.Reason == StopReason.Context &&
                overflow.Wire.Bodies.Count == 2, "counter degradation");
        });
        await Case("stream", async () =>
        {
            var repeated = await Run(Answer.Replace("hidden", new string('a', 512)) + Done);
            Require(repeated.Result is { Reason: StopReason.Repetition, Delivered: null }, "reasoning loop");
            foreach (string bad in new[] { Answer, Done, "data: {\n", Answer + Answer + Done,
                Answer.Replace("stop", "length") + Done, Answer.Replace("ok", "<think>private") + Done,
                Answer.Replace("stop", "unknown") + Done, new string('x', 65537) + "\n" })
            {
                var (result, _) = await Run(bad);
                Require(result.Delivered == null && result.Reason is StopReason.InvalidStream or StopReason.Length,
                    "incomplete stream delivered");
            }
        });
        await Case("deadline", async () =>
        {
            var core = new AnswerOrchestrator();
            var timeout = await core.RunAsync("x", TimeSpan.FromMilliseconds(30), 10,
                async token => { await Task.Delay(Timeout.Infinite, token); throw new Exception(); }, default);
            var cancel = await core.RunAsync("x", TimeSpan.FromSeconds(1), 10,
                _ => throw new Exception(), new CancellationToken(true));
            Require(timeout.Reason == StopReason.Deadline && cancel.Reason == StopReason.Cancelled, "deadline");
            using var source = new CancellationTokenSource();
            var late = await core.RunAsync("x", TimeSpan.FromSeconds(1), 10, _ =>
            {
                source.Cancel();
                return Task.FromResult(new TextFoundation(new Replacement(), new Replacement(), new Replacement(),
                    SupportState.Unknown, 100, new("a", "b", null, "c")));
            }, source.Token);
            Require(late is { Reason: StopReason.Cancelled, Delivered: null }, "late acquisition");
            var silent = new Replacement("");
            var stalled = await new AnswerOrchestrator(TimeSpan.FromMilliseconds(100)).RunAsync("x",
                TimeSpan.FromSeconds(5), 64, _ => Task.FromResult(new TextFoundation(silent, silent, silent,
                    SupportState.Unknown, 1024, new("a", "b", null, "c"))), default);
            Require(stalled is { Reason: StopReason.Stalled, Delivered: null }, "silent stream");
        });
        await Case("replay", async () =>
        {
            var replacement = new Replacement();
            var result = await new AnswerOrchestrator().RunAsync("x", TimeSpan.FromSeconds(1), 10,
                _ => Task.FromResult(new TextFoundation(replacement, replacement, replacement,
                    SupportState.Unknown, 100, new("a", "b", null, "c"))), default);
            Require(result.Delivered == "new:x" && result.Input?.Tokens == 5 &&
                result.Verification is { ComputationOrLogic: Check.Unknown, EligibleForAutoDelivery: false },
                "isolated replacement");
        });
        await Case("f03", async () =>
        {
            foreach (var state in new[] { SupportState.Unsupported, SupportState.Unknown })
            {
                var (result, wire) = await Run(thinking: state);
                Require(result is { Reason: StopReason.Complete, Delivered: "ok", ReasoningChars: 6 } &&
                    wire.Bodies.Count == 3 && wire.Bodies.All(x => !x.Contains("thinking") &&
                    !x.Contains("reasoning") && !x.Contains("chat_template_kwargs")), "F03");
                using var json = JsonDocument.Parse(wire.Bodies.Last());
                string content = json.RootElement.GetProperty("messages")[0].GetProperty("content").GetString()!;
                Require(!content.Contains("<|im_end|>") && content.Contains("im_end"), "literal delimiters");
            }
        });
        if (assets != null)
        {
            await Case("live", async () =>
            {
                bool previous = AppLog.OfflineEvaluation;
                AppLog.OfflineEvaluation = true;
                try
                {
                    var result = await FoundationRegistry.RunLocalAsync(Path.Combine(assets, "engine"),
                        Path.Combine(assets, "model.gguf"), "请只输出数字 42。", TimeSpan.FromMinutes(2), default);
                    Console.WriteLine($"owned CPU: {result.Reason} count={result.Input} actual={result.ActualPromptTokens} chars={result.Delivered?.Length}");
                    Require(result.Reason == StopReason.Complete && result.Delivered?.Contains("42") == true &&
                        result.Input?.Source == CountSource.EngineTemplate && result.Identity != null &&
                        result.ActualPromptTokens == result.Input.Tokens, "live generation");
                }
                finally { AppLog.OfflineEvaluation = previous; }
            });
        }
    }
}
