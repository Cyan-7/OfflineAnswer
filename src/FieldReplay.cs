using System.Diagnostics;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace OfflineAnswer;

// Headless, local-only evaluation. Never starts the tray, updater, online provider or uploader.
internal static class FieldReplay
{
    private sealed record Sample(string Id, string Text, string? Image, string? Expected);
    private sealed record Run(string File, string Policy, string Device, int Threads, int Context,
        int? Batch = null, bool Partial = false);
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static string? Value(JsonElement e, string key) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out var x) && x.ValueKind == JsonValueKind.String ? x.GetString() : null;

    private static IEnumerable<Sample> Read(string path)
    {
        var folder = Path.GetDirectoryName(Path.GetFullPath(path))!;
        var labels = new Dictionary<string, string>();
        string keys = Path.Combine(folder, "labels.jsonl");
        if (File.Exists(keys))
            foreach (string line in File.ReadLines(keys).Where(l => !string.IsNullOrWhiteSpace(l)))
            {
                using var label = JsonDocument.Parse(line);
                if (Value(label.RootElement, "question_id") is string id && Value(label.RootElement, "expected") is string expected)
                    labels.Add(id, expected);
            }
        HashSet<string> ids = new(StringComparer.Ordinal);
        foreach (string line in File.ReadLines(path).Where(l => !string.IsNullOrWhiteSpace(l)))
        {
            using var doc = JsonDocument.Parse(line);
            var row = doc.RootElement;
            string text = Value(row, "question") ?? throw new InvalidDataException();
            string? image = Value(row, "screenshot");
            if (image != null)
            {
                if (image != Path.GetFileName(image) || !image.EndsWith(".png", StringComparison.OrdinalIgnoreCase)
                    || image.Contains(':')) throw new InvalidDataException();
                image = Path.Combine(folder, image);
            }
            else if (Value(row, "input") == "screenshot") image = ""; // Report missing pixels instead of sending the label.
            string id = Value(row, "question_id") ?? RuntimeProfileStore.Hash(text + "\n" + image);
            if (ids.Add(id)) yield return new(id, text, image, labels.GetValueOrDefault(id) ?? Value(row, "expected"));
        }
    }

    private static IEnumerable<Run> Runs(string model, string policies, bool bench)
    {
        string[] files = model switch
        {
            "2B" => [AppSettings.SmallModel], "4B" => [AppSettings.DefaultModel],
            "both" => [AppSettings.SmallModel, AppSettings.DefaultModel], _ => throw new ArgumentException()
        };
        foreach (var file in files)
        {
            if (bench)
            {
                if (policies is not ("quick" or "full")) throw new ArgumentException();
                yield return new(file, "64", "auto", 0, 4096);
                yield return new(file, "64", "cpu", 8, 4096);
                if (policies == "full")
                {
                    foreach (int threads in new[] { 4, 6, 10, 12, 16 }.Where(n => n <= Environment.ProcessorCount))
                        yield return new(file, "64", "cpu", threads, 4096);
                    foreach (int size in new[] { 2048, 8192 }) yield return new(file, "64", "cpu", 8, size);
                    yield return new(file, "64", "cpu", 8, 4096, 4);
                    yield return new(file, "64", "gpu", 8, 2048, Partial: true);
                }
                continue;
            }
            foreach (string policy in policies.Split(',').Distinct())
            {
                if (policy is not ("dynamic" or "baseline" or "field-base" or "closed") &&
                    !(int.TryParse(policy, out var budget) && budget is >= 0 and <= 1024)) throw new ArgumentException();
                yield return new(file, policy, "auto", 0, 8192);
            }
        }
    }

    internal static async Task<int> RunAsync(string[] args, string launch, string runtime)
    {
        using (var check = FieldTestLog.Begin(launch)) if (check == null) return 3;
        string output = Path.Combine(FieldTestLog.PrivateDirectory(launch), "results",
            $"{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..6]}");
        Directory.CreateDirectory(output);
        AppLog.OfflineEvaluation = true;
        var temp = Directory.CreateTempSubdirectory("oa-replay-");
        try
        {
            bool bench = args[0] == "--field-benchmark";
            if (args.Length < 2 || args.Length > (bench ? 3 : 5)) return 2;
            var runs = Runs(args.ElementAtOrDefault(2) ?? "both", bench ? args[1] : args.ElementAtOrDefault(3) ?? "dynamic", bench).ToArray();
            int limit = args.Length == 5 ? int.Parse(args[4]) : 200;
            if (limit is < 1 or > 10000) return 2;
            Sample[] samples = bench
                ? [new("warmup", "单选题：计算机网络中 TCP 属于哪一层？\nA. 物理层\nB. 传输层\nC. 应用层\nD. 网络层", null, "B"),
                   new("check1", "单选题：以下哪一项是传输层协议？\nA. IP\nB. TCP\nC. HTTP\nD. ARP", null, "B"),
                   new("check2", "单选题：以下哪一项是应用层协议？\nA. HTTP\nB. UDP\nC. TCP\nD. IP", null, "A")]
                : Read(args[1]).Take(limit).ToArray();
            if (samples.Length == 0) return 2;
            void Write(string file, object obj) => File.AppendAllText(Path.Combine(output, file), JsonSerializer.Serialize(obj, Json) + "\n");
            using var index = new LibraryIndexService(Path.Combine(launch, "library"), temp.FullName);
            if (!bench && runs.Any(r => r.Policy != "closed")) await index.Library.RefreshAsync(default);
            var slot = new EngineSlot();
            int succeeded = 0, failures = 0;
            foreach (var run in runs)
            {
                bool fixedMode = int.TryParse(run.Policy, out int fixedBudget);
                var strategy = run.Policy == "baseline" ? AnswerStrategy.Baseline : AnswerStrategy.Load(launch);
                if (run.Policy == "field-base")
                    strategy = AnswerStrategy.Baseline with { FixedBudget = run.File == AppSettings.SmallModel ? 512 : 384 };
                if (fixedMode) strategy = strategy with { FixedBudget = fixedBudget, QualityCheck = false };
                var settings = new AppSettings
                {
                    OnlineMode = false, ActiveModel = run.File, Threads = run.Threads, GpuMode = run.Device,
                    RetrievalEnabled = !bench && run.Policy != "closed",
                    Models = new AppSettings().Models.Select(m => m with { ContextSize = run.Context }).ToArray()
                };
                var scratch = temp.CreateSubdirectory(Guid.NewGuid().ToString("N"));
                using var model = new LocalModel(runtime, settings, index)
                {
                    Profiles = new(scratch.FullName), PendingLoads = new(scratch.FullName), Strategy = strategy,
                    Slot = slot, MeasurePartialOffload = run.Partial, MeasureBatchThreads = run.Batch
                };
                var times = new List<long>();
                int graded = 0, correct = 0, errors = 0, compared = 0, agree = 0;
                foreach (var sample in samples)
                {
                    if (File.Exists(Path.Combine(launch, FieldTestLog.Folder, "STOP"))) return 5;
                    AppLog.Request.Value = Guid.NewGuid().ToString("N")[..12];
                    using var trace = FieldTestLog.Begin(launch);
                    if (trace == null) return 3;
                    using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(6));
                    var timer = Stopwatch.StartNew();
                    try
                    {
                        Question q = new(sample.Text);
                        if (sample.Image is string path)
                        {
                            if (path.Length == 0 || new FileInfo(path) is not { Exists: true, LinkTarget: null, Length: > 0 and <= AnswerWorkflow.MaxImageBytes })
                                throw new InvalidDataException();
                            q = new(sample.Text, await File.ReadAllBytesAsync(path, cts.Token), "image/png");
                        }
                        var answer = await AnswerStream.CollectAsync(model.StreamAsync(q, cts.Token), cts.Token);
                        long ms = timer.ElapsedMilliseconds;
                        JsonElement events = trace.Snapshot();
                        var details = events.EnumerateArray().LastOrDefault(e => Value(e, "kind") == "exam");
                        var shadow = details.ValueKind == JsonValueKind.Object ? Value(details.GetProperty("data"), "shadow") : null;
                        bool? exact = string.IsNullOrWhiteSpace(sample.Expected) ? null : answer.Trim() == sample.Expected.Trim();
                        bool warmup = bench && sample.Id == "warmup";
                        if (!warmup)
                        {
                            if (exact.HasValue) { graded++; if (exact.Value) correct++; }
                            if (shadow != null) { compared++; if (LibraryQuestions.SameAnswer(shadow, answer)) agree++; }
                            times.Add(ms);
                        }
                        Write("samples.jsonl", new { run, sample.Id, sample.Text, sample.Expected, answer, exact,
                            warmup, ms, shadow, model.HardwareSummary, events });
                        succeeded++;
                    }
                    catch (Exception e) when (e is not OutOfMemoryException)
                    {
                        failures++; errors++;
                        Write("samples.jsonl", new { run, sample.Id, error = e.GetType().Name, events = trace.Snapshot() });
                        if (e is EngineStartException || bench) break;
                    }
                }
                times.Sort();
                Write("summary.jsonl", new { run, count = times.Count, errors, graded, exactMatches = correct,
                    needsReview = times.Count - graded, shadowCompared = compared, shadowAgreement = agree,
                    medianMs = times.Count == 0 ? (double?)null : (times[(times.Count - 1) / 2] + times[times.Count / 2]) / 2.0,
                    p95Ms = times.Count == 0 ? (long?)null : times[(int)Math.Ceiling(times.Count * .95) - 1],
                    model.HardwareSummary });
            }
            return succeeded == 0 ? 1 : failures == 0 ? 0 : 6;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            File.WriteAllText(Path.Combine(output, "error.txt"), ex.GetType().Name);
            return 1;
        }
        finally
        {
            AppLog.Request.Value = null;
            AppLog.OfflineEvaluation = false;
            try { temp.Delete(true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}
