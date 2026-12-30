using OfflineAnswer;

internal static class ExamTests
{
    internal const string Statement = "TCP 是一种无连接的传输层协议。";
    internal const string Heading = "二、判断题（本题共20分，每小题2分，共10题，正确打“√”，错误打“×”）\n";
    internal const string Choice = "TCP 协议属于哪一层？\nA. 应用层\nB. 传输层\nC. 网络层\nD. 数据链路层";
    internal const string MC = "一、单项选择题（本题共40分，每小题2分，共20题）\n";
    internal static void Check(bool pass, string label)
    {
        if (!pass) throw new Exception("Exam tests: " + label);
    }

    internal static async Task Run()
    {
        var root = Directory.CreateTempSubdirectory("exam-tests-");
        try
        {
            CheckDevice(root.FullName);
            var folder = root.CreateSubdirectory("library");
            File.WriteAllText(Path.Combine(folder.FullName, "test.md"),
                $"### 1. {Statement}\n答案：错误。\n### 2. {Choice}\n答案：B\n### 3. TCP 是面向连接的协议。\n答案：正确。");
            using var index = new LibraryIndexService(folder.FullName, root.FullName);
            await index.Library.RefreshAsync(default);
            string ocr = "";
            using var model = new LocalModel(root.FullName, new AppSettings(), index)
                { Recognize = (_, _) => Task.FromResult(ocr), Strategy = new() };
            foreach (string prefix in new[] { "9. ", "9、", "9．", "9)", "(9)", "（9）", "第9题：", "第 9 题 ", "【9】", "9.\n", "9. 单选题：" })
            {
                ocr = MC + prefix + Choice;
                if (prefix == "9. 单选题：") ocr = prefix + Choice;
                Check(model.FindReference(ocr, 4096).Text == "参考答案内容：传输层" &&
                    (await model.ScreenshotReferenceAsync(new byte[1], 4096, default)).Source == "test.md", prefix);
            }
            string multi = Heading + "9. " + Statement + "\n10. TCP 是面向连接的协议。";
            var paper = ExamPaper.Read(multi);
            Check(paper.Parts.Length == 2 && paper.Numbers.SequenceEqual(["9","10"]) &&
                paper.TrueMark == "√" && paper.FalseMark == "×" && paper.Instruction().Contains("2题"), "judgment");
            Check(paper.DeclaredCount == 10 && paper.TotalPoints == "20" && paper.PointsPerQuestion == "2" &&
                paper.Independent && !ExamPaper.Read(multi.Replace("TCP 是面向", "根据上题，TCP 是面向")).Independent, "metadata or shared givens");
            Check(ExamPaper.Read(multi.Replace("正确打", "\n对的打").Replace("错误打", "错的打")).TrueMark == "√", "wrapped title");
            Check(ExamPaper.Read("【单选题】" + Choice).Kind == ExamKind.Single, "bracketed heading");
            Check(ExamPaper.Read("计算机网络的定义是什么？").Kind != ExamKind.Calculation, "computer is not a calculation");
            Check(model.FindReference(multi, 4096).Text.Contains("正确。") &&
                model.FindReference(multi, 4096).Text.Contains("错误。"), "judgment lookup");
            Check(ExamPaper.Read(Heading.Replace("×", "√") + Statement).TrueMark == null, "ambiguous");
            Check(ExamPaper.Read("9.2加3等于多少？").Numbers[0] == "", "decimal");
            Check(model.FindReference("单选题（请选择不正确的一项）\n" + Choice, 4096).Source == null, "negation");
            Check(model.FindReference("单选题（根据上图回答）\n" + Choice, 4096).Source == null, "shared context");
            Check(ExamPaper.Read("简答题（本题共10分）\n2. 请写出推导过程并保留两位小数。").Parts[0].Contains("两位小数"), "rules");
            Check(ExamPaper.Read(MC + "2. " + Choice + "\n3. " + Choice).Parts.Length == 2, "multi choice");
            var nested = ExamPaper.Read(MC + "43. 下列两问共用选项\n（1）第一问\n（2）第二问\nA. 3与2\nB. 1与2");
            Check(nested.SharedOptions && nested.Parts.Length == 1 && nested.Numbers[0] == "43" &&
                nested.Instruction() == "" && nested.Complex, "nested questions must retain shared options");
            Check(ExamPaper.Read("判断题：TCP是无连接的。").Kind == ExamKind.Judgment, "inline");
            Check(ExamPaper.Read(Statement).Kind == ExamKind.Unknown, "no guessing from a statement");
            ExamRequest Query(string q)
            {
                var req = new ExamRequest(new());
                req.Read(q);
                model.FindReference(q, 4096, req);
                return req;
            }
            // ADR-011 1A: raw shuffled choices are refused cleanly; same-order choices match without Shadow.
            var swapped = Query(MC + "4. " + Choice.Replace("B. 传输层", "B. 网络层").Replace("C. 网络层", "C. 传输层"));
            Check(swapped.Match == "none" && swapped.Shadow == null, "raw shuffled choice must be refused under 1A");
            Check(Query(multi).Shadow == "9. ×\n10. √", "judgment shadow preserved");
            Check(Query(Choice.Replace("属于", "不属于")).Shadow == null, "negation must not shadow");
            var sameChoice = Query(MC + "4. " + Choice);
            // ADR-011 3A: exact retrieval match NEVER lowers reasoning budget (keeps unassisted 4B=64 / 2B=384).
            Check(sameChoice.Match == "exact" && sameChoice.Shadow == null &&
                sameChoice.Budget(AppSettings.DefaultModel, 8192, false, 384, 6.27) == 64 &&
                sameChoice.Budget(AppSettings.SmallModel, 4096, false, 512, 11.91) == 384,
                "same-order match keeps normal unassisted budget");
            var plain = Query(MC + Choice.Replace("TCP", "UDP"));
            Check(plain.Budget(AppSettings.DefaultModel, 8192, false, 384, 6.27) == 64 &&
                plain.Budget(AppSettings.SmallModel, 4096, false, 512, 11.91) == 384 &&
                plain.Budget(AppSettings.SmallModel, 4096, true, 0, 11.91) == 0, "dynamic per model");
            Check(Query("计算题：求4个RTT后窗口大小。").Budget(AppSettings.DefaultModel, 8192, false, 384, 6.27) >= 192,
                "complex headroom");
            Check(Query("未知输入").Budget(AppSettings.DefaultModel, 8192, false, 384, 6.27) == 384, "fallback");
            var baseline = new ExamRequest(AnswerStrategy.Baseline);
            baseline.Read(MC + Choice);
            Check(baseline.Paper == null && baseline.Budget(AppSettings.DefaultModel, 8192, false, 384, 6.27) == 384,
                "original strategy remains accessible");
            Check(new ExamRequest(new() { FixedBudget = 1024 }).Budget(AppSettings.SmallModel, 2048, false, 512, 12) == 256,
                "manual allowance bounded by context");
            Check(AnswerReview.Inspect(plain.Paper, "9. b").Text == "B", "number cleanup");
            Check(AnswerReview.Inspect(plain.Paper, "AB").Issue == "single_count", "single");
            Check(AnswerReview.Inspect(plain.Paper, "E").Issue == "option_range", "range");
            Check(AnswerReview.Inspect(paper, "错误\n正确").Text == "9. ×\n10. √", "symbol mapping");
            Check(AnswerReview.Inspect(paper, "9. ×").Issue == "line_count", "missing question");
            var calc = ExamPaper.Read("计算题：求以下结果\n（1）甲\n（2）乙");
            Check(AnswerReview.Inspect(calc, "（1）3").Issue == "missing_part" &&
                AnswerReview.Inspect(calc, "24-16=12").Issue == "arithmetic", "arithmetic and missing part");
            await AnswerTests.CheckQualityRetry(plain);
            Console.WriteLine("Budget and shadow tests passed: reference, cold fallback, P400, CPU, multiple answers, permutations and changed conditions.");
            Console.WriteLine("Exam structure: numbering, score headers, symbols, safe fallback, text and OCR lookup passed.");
        }
        finally { root.Delete(true); }
    }

    private static void CheckDevice(string root)
    {
        var cpu = new CpuTopology(16, 8, 8);
        var now = DateTimeOffset.UtcNow;
        var profiles = new RuntimeProfileStore(root);
        var strategy = new AnswerStrategy { TargetHostHash = RuntimeProfileStore.Hash("test") };
        GpuProbe[] devices = [
            new("NVIDIA Quadro P400", 4318, 1980, 1672, true, 8045, 7347, BudgetMiB: 1897, Device: "Vulkan0"),
            new("Intel(R) UHD Graphics 630", 32902, 128, 7387, false, 8045, 39877, Measured: false, Device: "Vulkan1")
        ];
        List<PlanCandidate> Plan(string model, string mode = "auto", string host = "test")
        {
            var plans = InferencePlanner.Candidates(devices, true, cpu, 0, false, 12000,
                model == AppSettings.DefaultModel ? 2614 : 1222, 638, 8192, mode, model, false, profiles, now, model);
            strategy.PreferDevice(plans, devices, host, model, mode, cpu, "Intel(R) Core(TM) i7-10700 CPU @ 2.90GHz",
                16091, profiles, false, now);
            return plans;
        }
        var large = Plan(AppSettings.DefaultModel);
        Check(!large[0].Plan.UseGpu && large[0].Plan.DecodeThreads == 8 && !large.Any(c => c.Gpu?.DeviceId == 7347), "4B CPU + VRAM guard");
        Check(Plan(AppSettings.DefaultModel, host: "other")[0].Gpu?.DeviceId == 39877, "unrelated host");
        Check(Plan(AppSettings.DefaultModel, "gpu")[0].Plan.UseGpu, "manual GPU");
        Check(!Plan(AppSettings.SmallModel, "cpu")[0].Plan.UseGpu, "manual CPU");
        var small = Plan(AppSettings.SmallModel);
        Check(small[0].Gpu?.DeviceId == 7347 && !small[1].Plan.UseGpu, "P400 and CPU fallback");
        profiles.RecordFailure(small[0].Fault(EngineFault.Device, false), EngineFault.Device, 1672, now);
        Check(!Plan(AppSettings.SmallModel)[0].Plan.UseGpu, "GPU fault cooldown");
        Console.WriteLine("Replayed i7-10700 / P400 / UHD 630 plan: 4B CPU, 2B P400, cooldown, manual overrides and host isolation passed.");
    }
}
