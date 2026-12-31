using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using OfflineAnswer;
using OfflineAnswer.Contracts;
using OfflineAnswer.Core;

internal static class InputTests
{
    private static void Require(bool passed, [CallerArgumentExpression(nameof(passed))] string? expression = null)
    {
        if (!passed) throw new Exception("Input: " + expression);
    }

    private sealed class Probe : IInferenceBackend, ITokenCounter, IModelDialectAdapter
    {
        internal int Calls;
        internal string? Seen;
        public Prompt Prepare(string text, SupportState thinking) => new(text, null);
        public Task<TokenCount> CountAsync(Prompt prompt, CancellationToken token) =>
            Task.FromResult(new TokenCount(5, CountSource.EngineTemplate));
        public async IAsyncEnumerable<Frame> GenerateAsync(Prompt prompt, int limit,
            [EnumeratorCancellation] CancellationToken token)
        {
            await Task.Yield();
            Calls++;
            Seen = prompt.Content;
            yield return new("done", 0, StopReason.Complete, 5);
        }

        internal async Task<ItemResult> Run(InputRequest input, bool direct = false, string? version = null)
        {
            var core = new AnswerOrchestrator();
            version ??= InputPipeline.Capture(input).InputRevision;
            core.Session.Publish(new(new("cfg","knowledge","caps"),
                ImmutableDictionary<AnswerScope,string>.Empty.Add(new("approved", version, "q"), "verified")));
            var budget = new Budget(1, Input: 20, Output: 10);
            var time = TimeSpan.FromSeconds(5);
            Step step = direct ? new TrustedAnswer("approved", QuestionLayout.CheckDirect) : new ModelStep("obsolete", 10,
                _ => Task.FromResult(new TextFoundation(this, this, this, SupportState.Unknown, 512,
                    new("asset","launch",null,"policy"))));
            var item = new WorkItem("q", step, budget, budget, TimeSpan.Zero, time, Input: input);
            var result = await core.RunBatchAsync(new(time,time,time,budget),
                (_,_) => Task.FromResult(new CapturedBatch(version,[item])));
            return result.Items.Single();
        }
    }

    private static async Task ReviewCases()
    {
        var failures = new List<string>();
        void Check(string name, Func<bool> test)
        {
            try { if (test()) return; }
            catch (ArgumentException e) { name += " " + e.GetType().Name; }
            failures.Add(name);
        }

        const string english = "Which term, e.g. a byte, fits?\nA. red\nB. blue\nC. yellow\nD. green";
        Check("examples", () => LibraryQuestions.Parse(english, false) is { Options.Length:4, MissingContext:false }
            && LibraryQuestions.Parse(english + "\n答案：B", true)?.Answer == "blue");
        Check("drives", () => LibraryQuestions.Parse("请解释 C: 盘符和 D: 盘符的区别", false) is { Options.Length:0, MissingContext:false });
        Check("clauses", () => LibraryQuestions.Parse("比较 (a) 条件与 (b) 结果，哪个成立？ A. 是 B. 否",false)
            is { Options.Length:2, MissingContext:false });
        Check("picture count", () => ExamPaper.Read("1. 如图所示，电流是多少？\nA. 1A\nB. 2A\nC. 3A\nD. 4A").OptionCounts.Single() == 4);
        Check("ellipsis count", () => ExamPaper.Read("1. 哪项是等差数列？\nA. 1, 2, 4, 8\nB. 2, 4, 6, ...").OptionCounts.Single() == 2);
        var probe = new Probe();
        var complete = await probe.Run(new(english), true);
        Check("unproven", () => complete.Body == null && complete.Reason == EndReason.UnverifiedInput);
        Check("missing", () => QuestionLayout.Read(new("选哪个？ A. 一 C. 三")).State == Completeness.Incomplete);

        Check("mixed", () => QuestionLayout.Read(new("题目？ A. 甲 B. 乙 C、丙")).State != Completeness.Complete);
        Check("single", () => QuestionLayout.Read(new("题目？ A. 甲")).State != Completeness.Complete);
        var pair = QuestionLayout.Read(new("B.乙 A.甲", Regions:[
            new(new(0,3),0,30,30,50,50), new(new(4,3),0,0,31,20,51)]));
        Check("jitter", () => !pair.Input.Order.Ambiguous && pair.Options.Select(o => o.Label).SequenceEqual("AB")
            && pair.Options[0].Body.Read(pair.Input.VerbatimText) == "甲");
        const string boxes = "题干\nB.乙 A.甲\nD.丁 C.丙";
        var grid = QuestionLayout.Read(new(boxes, Regions:[
            new(new(0,2),0,0,0,90,20), new(new(3,3),0,50,30,90,50), new(new(7,3),0,0,31,40,51),
            new(new(11,3),0,50,60,90,80), new(new(15,3),0,0,60,40,80)]));
        Check("grid", () => grid.State == Completeness.Complete && grid.Options.Select(o => o.Label).SequenceEqual("ABCD")
            && grid.Options.Select(o => o.Body.Read(boxes)).SequenceEqual(["甲","乙","丙","丁"]));
        const string table = "\n|甲|乙|\n|---|---|\n|1|2|";
        foreach (string cue in new[]{"根据下表计算总和：","See the table below:"})
        {
            Check(cue, () => QuestionLayout.Read(new(cue + table)).State == Completeness.Complete &&
                LibraryQuestions.Parse(cue + table,false) is { MissingContext:false });
            Check("figure", () => QuestionLayout.Read(new(cue + "如图所示" + table)).State == Completeness.Incomplete);
        }
        Check("missing column", () => QuestionLayout.Read(new("根据下表\n|甲|乙|\n|---|---|\n|1|")).State == Completeness.Incomplete);
        Check("previous", () => QuestionLayout.Read(new("根据上题及下表" + table)).State == Completeness.Incomplete);
        Check("limit", () => InputPipeline.Plan(new(new string('x',131073))).Status == EndReason.InputLimit);
        const string original = "若 1KB 不超过 2^10";
        var layout = QuestionLayout.Read(new(original));
        Check("spaces", () => !layout.Differences(QuestionLayout.Read(new("若  1KB 不超过 2^10"))).Contains("condition"));
        foreach (var (before, after, category) in new[]{("1KB","1Kb","unit"),("10","11","number"),
            ("不超过","超过","polarity"),("若","只有","condition"),("2^10","210","number")})
        {
            string changed = original.Replace(before, after);
            var other = QuestionLayout.Read(new(changed));
            Check(category, () => layout.Differences(other).Contains(category) &&
                layout.Input.SearchText != other.Input.SearchText &&
                LibraryQuestions.Parse(original,false)!.Stem != LibraryQuestions.Parse(changed,false)!.Stem);
        }
        Require(failures.Count == 0, string.Join(", ", failures));
    }

    internal static async Task Run(bool receipts)
    {
        await ReviewCases();
        string? path = receipts ? Environment.GetEnvironmentVariable("KIT_RESULTS") : null;
        void Pass(string name)
        {
            if (path != null) File.AppendAllText(path, "input." + name + " pass\n");
        }

        const string raw = " \t😀e\u0301\r\n2^10 2² 1KB 1Kb 不等于\0";
        var tracks = InputPipeline.Capture(new(raw));
        Require(tracks.RawText == raw && tracks.VerbatimText == raw.Replace("\r\n", "\n"));
        Require(tracks.SearchText.Contains("é\n2^10 2² 1KB 1Kb 不等于\0"));
        Require(tracks.RawSpans(new(4,1), true).Single() == new TextSpan(4,2));
        Require(tracks.RawSpans(new(6,1)).Single() == new TextSpan(6,2));
        Require(tracks.RawSpans(new(3,1)).Single() == new TextSpan(2,2));
        Pass("tracks");

        var region = new SourceRegion(new(2,2), 1,-40,0,0,20);
        var image = InputPipeline.Capture(new(raw, Regions:[region], Extraction:"ocr1"));
        Require(image.Regions.Single().Raw.Read(raw) == "😀" && image.SourceRevision == tracks.SourceRevision);
        Require(image.InputRevision != tracks.InputRevision);
        var boxes = ImmutableArray.Create(new SourceRegion(new(0,3),0,30,0,50,20),
            new SourceRegion(new(4,3),0,0,0,20,20));
        var row = new InputRequest("B.乙 A.甲", Regions:boxes);
        Require(InputPipeline.Capture(row).Order.Indices.SequenceEqual([1,0]));
        Require(InputPipeline.Capture(row with { RawText="正文甲 正文乙" }).Order.Ambiguous);
        Require(InputPipeline.Capture(row with { ReadingEdges=[new(0,1),new(1,0)] }).Order.Ambiguous);
        Require(InputPipeline.Capture(row with { ReadingEdges=[new(0,1)] }).Order.Indices.SequenceEqual([0,1]));
        Pass("coordinates");

        const string stem = "下列哪个条件正确？";
        const string grid = stem + "\nA. 10  B. 20\nC. 30  D. 40";
        var q = LibraryQuestions.Parse(grid, false)!;
        Require(q.Options.SequenceEqual(["10","20","30","40"]) && !q.MissingContext);
        Require(q.Layout!.Options[2].Row == 2 && q.Layout.Options[1].Body.Read(grid) == "20");
        Require(LibraryQuestions.Parse(stem + " A. 甲 B. 乙 C. 丙", false) is { Options.Length: 3, MissingContext:false });
        Require(QuestionLayout.Read(new(stem + " A. 甲 B. 乙 C. 以上都对")).Position == PositionDependency.Dependent);
        Require(ExamPaper.Read(grid).OptionCounts.Single() == 4);
        var combo = QuestionLayout.Read(new("①甲②乙③丙\nA. ①②\n补充\nB. ②③"));
        Require(combo.Options[0].Body.Read(combo.Input.VerbatimText) == "①②\n补充");
        Require(LibraryQuestions.Parse("第9题：" + grid, false) is { MissingContext:false });
        Pass("layout");

        foreach (var s in new[]{ stem + " A. 甲 C. 丙", stem + " A. 甲 B.", "如图所示，求面积", grid + "…" })
            Require(QuestionLayout.Read(new(s)).State != Completeness.Complete);
        Require(QuestionLayout.Read(new(grid,ExpectedOptions:5)).State == Completeness.Incomplete);
        Require(QuestionLayout.Read(new("见下表\n甲\t乙\n1\t2",HasCompleteTable:true)).State == Completeness.Complete);
        Require(QuestionLayout.Read(new("```cs\nint n;")).State == Completeness.SuspectedIncomplete);
        Require(ExamPaper.Read("1. " + grid + "\n3. " + grid).HasNumberGap);
        Require(QuestionLayout.Read(new("见下表\n|甲|乙|\n|---|---|\n|1|2|")).State == Completeness.Complete);
        Pass("incomplete");

        var probe = new Probe();
        Require((await probe.Run(new("求和"),true)).Body == "verified");
        Require((await probe.Run(new("如图所示，求面积"),true)).Reason == EndReason.IncompleteInput);
        Require((await probe.Run(new(grid),true)).Body == null);
        Require((await probe.Run(new("求差"),true,"other")).Body == null);
        Pass("direct");

        const string condition = "若 2^10 不超过 1KB 且 t < 3ms";
        var baseline = QuestionLayout.Read(new(condition));
        foreach (var alternate in new[]{ "2^10|210", "1KB|1Kb", "1KB|1KiB", "不超过|超过", "<|>", "3ms|3s", "3|4" })
        {
            var pair = alternate.Split('|');
            Require(baseline.Differences(QuestionLayout.Read(new(condition.Replace(pair[0],pair[1])))).Any());
        }
        Require(q.Layout.Differences(QuestionLayout.Read(new(grid.Replace("  B.", "\nB.")))).Contains("topology"));
        Require(q.Layout.Differences(QuestionLayout.Read(new(grid.Replace("20","21")))).Contains("option-B"));
        Pass("diff");

        var explicitPlan = InputPipeline.Plan(new("计算范围", InputIntent.Translate, "仅一行"));
        Require(explicitPlan.Intent == InputIntent.Translate && explicitPlan.Prompt == "翻译\n计算范围\n仅一行");
        Require(InputPipeline.Plan(new("你好")).Intent == InputIntent.GeneralAssist);
        var optional = InputPipeline.Plan(new("润色", Features:_ => throw new TimeoutException()));
        Require(optional.ExtensionDegraded && optional.Prompt == "润色" && optional.Status == EndReason.Completed);
        Require(InputPipeline.Plan(new("润色", Features:_ => new("span",[new(0,2)]))).Features?.Kind == "span");
        Pass("intent");

        var follow = new InputRequest("继续", History:[new("a","条件",[]),new("b","结论",["a"]),
            new("c","无关的最近内容",[])], Requires:["b"], CharacterLimit:8);
        var plan = InputPipeline.Plan(follow);
        Require(plan.Dropped.SequenceEqual(["c"]));
        Require(plan.Retained.SequenceEqual(["a","b"]) && plan.Prompt == "条件\n结论\n继续");
        Require(InputPipeline.Plan(follow with { CharacterLimit=7 }).Status == EndReason.InputLimit);
        Require(InputPipeline.Plan(follow with { History=[new("b","结论",["a"])] }).Status == EndReason.MissingDependency);
        Require(InputPipeline.Plan(follow with { History=[new("b","结论",["b"])] }).Status == EndReason.MissingDependency);
        var trimmed = InputPipeline.Plan(new("x", History:[new("1","a",[]),new("2","b",[]),new("3","b",[])],
            CharacterLimit:5));
        Require(trimmed.Retained.SequenceEqual(["1","3"]) && trimmed.Dropped.SequenceEqual(["2"]));
        Pass("history");

        Require((await probe.Run(follow with { Requires=["missing"] })).Reason == EndReason.MissingDependency);
        Require((await probe.Run(new("短任务"))).Reason == EndReason.Completed && probe.Calls == 1 && probe.Seen == "短任务");
        Require((await probe.Run(follow)).Reason == EndReason.Completed && probe.Calls == 2 && probe.Seen == plan.Prompt);
        Pass("dispatch");
        Console.WriteLine("Input fidelity: 9/9 passed");
    }
}
