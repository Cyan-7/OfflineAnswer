using System.Text.Json;
using System.Text.RegularExpressions;
using OfflineAnswer;
using SkiaSharp;

internal static class RetrievalTests
{
    private sealed class Fixture : IDisposable
    {
        private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("oa-retrieval-");
        internal readonly string Library;
        internal readonly LocalModel Model;
        private readonly LibraryIndexService index;
        private string query = "";

        internal Fixture(string doc)
        {
            Library = root.CreateSubdirectory("library").FullName;
            File.WriteAllText(Path.Combine(Library, "test.md"), doc);
            index = new(Library, root.FullName);
            Model = new(root.FullName, new AppSettings { RetrievalEnabled = true }, index)
            {
                Recognize = (_, _) => Task.FromResult(query)
            };
        }

        internal string Root => root.FullName;
        internal LibraryIndexService Index => index;
        internal Task Refresh() => index.Library.RefreshAsync(default);
        internal async Task<string> Image(string text)
        {
            query = text;
            return (await Model.ScreenshotReferenceAsync(new byte[1], 4096, default)).Text;
        }

        internal async Task Check(string text, string expected = "")
        {
            var shot = await Image(text);
            var typed = Model.FindReference(text, 4096).Text;
            if (shot != expected || typed != expected)
                throw new Exception($"Retrieval mismatch for {text}: expected [{expected}], image [{shot}], text [{typed}]");
        }

        public void Dispose()
        {
            Model.Dispose();
            index.Dispose();
            root.Delete(true);
        }
    }

    internal static async Task Run()
    {
        await SafetyGuardTests.Run();
        await CheckTeacherAnswers();
        await CheckWorkedAnswer();
        CheckTextbook();
        const string doc = """
            ### 1. 在下列物理文件中，（B）最不适合对文件进行随机访问。
            - A. 顺序
            - B. 链接
            - C. 索引
            - D. 散列
            > **解析**：选 B。不要带上解析。

            ### 2. 当 x < 2.5 且 y = -3 时，最大值是（AC）
            A. 2²
            B. 22
            C. 4
            D. 0

            ### 3. 下列有关进程调度的说法正确的是（ ）
            A. 甲
            B. 乙
            C. 丙
            D. 丁
            答案：D

            ### 4.（5 分）
            为什么需要引入虚拟内存？
            **答：**
            扩大可用的逻辑地址空间。
            ### 5. 其他内容
            不应混入前一题。
            """;
        using var f = new Fixture(doc);
        await f.Refresh();
        const string q = "1 5 ． 在下列物理文件中， （ ） 最不适合对文件进行随机访问。\nA. 链接\nB. 索引\nC. 散列\nD. 顺序";
        const string qSame = "1 5 ． 在下列物理文件中， （ ） 最不适合对文件进行随机访问。\nA. 顺序\nB. 链接\nC. 索引\nD. 散列";
        const string value = "参考答案内容：链接";
        // ADR-011 1A: raw Markdown shuffled choices are suspended; same-order matches are preserved.
        await f.Check(q, "");
        await f.Check(qSame, value);
        foreach (string changed in new[] { qSame.Replace("最不", "最"), qSame.Replace("随机", "顺序"),
            qSame.Replace("链接", "其他"), qSame.Replace("顺序", "索引"), qSame.Replace("D.", "C."),
            qSame.Replace("最不适合", "不适合"), qSame.Split('\n')[0], qSame + "\n第二道没有题号的题目" })
            await f.Check(changed);
        const string multi = "2. 当 x < 2.5 且 y = -3 时，最大值是（）\nA. 4\nB. 22\nC. 0\nD. 2²";
        const string multiSame = "2. 当 x < 2.5 且 y = -3 时，最大值是（）\nA. 2²\nB. 22\nC. 4\nD. 0";
        await f.Check(multi, "");
        await f.Check(multiSame, "参考答案内容：2²\n4");
        foreach (var bad in new[] { multiSame.Replace("<", ">"), multiSame.Replace("2.5", "25"), multiSame.Replace("-3", "3"),
            multiSame.Replace("最大", "最小"), multiSame.Replace("2²", "22"), multiSame.Replace("x", "X"),
            multiSame.Replace("2.5", "-3").Replace("= -3", "= 2.5"), multiSame.Replace("A. 2²", "A. 2³") })
            await f.Check(bad);
        const string single = "3. 下列有关进程调度的说法正确的是（）\nA. 丁\nB. 乙\nC. 甲\nD. 丙";
        const string singleSame = "3. 下列有关进程调度的说法正确的是（）\nA. 甲\nB. 乙\nC. 丙\nD. 丁";
        await f.Check(single, "");
        await f.Check(singleSame, "参考答案内容：丁");
        await f.Check(qSame + "\n" + singleSame, "第1道题（按原题顺序）参考答案内容：链接\n\n第2道题（按原题顺序）参考答案内容：丁");
        await f.Check(qSame + "\n" + singleSame.Replace("正确", "错误"));
        await f.Check("为什么需要引入虚拟内存？", "参考要点：扩大可用的逻辑地址空间。");
        File.WriteAllText(Path.Combine(f.Library, "notes.txt"), """
            虚拟存储器的主要特点：允许部分装入程序。不要注入第二句。
            1. 这是一道只有字母的题目？
            答案：B
            2. 分区管理主要分为哪些类型？
            答：固定分区和可变分区。
            """);
        await f.Refresh();
        await f.Check("虚拟存储器的主要特点", "虚拟存储器的主要特点：允许部分装入程序。");
        await f.Check("这是一道只有字母的题目？");
        await f.Check("分区管理主要分为哪些类型？", "参考要点：固定分区和可变分区。");
        var written = LibraryQuestions.Parse("简述操作系统的主要特征？", false)!;
        string huge = new string('长', 300);
        if (LibraryQuestions.Format(written, "并发执行。\n" + huge, 80) != "参考要点：并发执行。" ||
            LibraryQuestions.Format(LibraryQuestions.Parse(multiSame, false)!, "短\n" + huge, 80) != "")
            throw new Exception("Partial answer leaked across budget boundary");
        for (int i = 0; i < 5; i++) File.WriteAllText(Path.Combine(f.Library, i + ".txt"), doc);
        await f.Refresh();
        await f.Check(qSame, value);
        File.WriteAllText(Path.Combine(f.Library, "conflict.txt"), doc.Replace("（B）", "（A）"));
        await f.Refresh();
        await f.Check(qSame);
        File.Delete(Path.Combine(f.Library, "conflict.txt"));
        await f.Refresh();
        await f.Check(qSame, value);
        var prompt = AnswerInstructions.Messages(new Question(AnswerInstructions.ScreenshotLabel, new byte[1], "image/png"),
            value, local: true, conciseVision: true);
        if (!JsonSerializer.SerializeToElement(prompt)[0].GetProperty("content").GetString()!.Contains("按截图中的选项内容"))
            throw new Exception("Missing option order warning");
        // Render a two-page PDF to exercise the actual page renderer, OCR and page boundary.
        string pdf = Path.Combine(f.Library, "ocr.pdf");
        using (var stream = File.Create(pdf))
        using (var document = SKDocument.CreatePdf(stream))
        {
            foreach (string text in new[] { "Document page one", "Document page two" })
            {
                var page = document.BeginPage(650, 450);
                using var paint = new SKPaint { Color = SKColors.Black, IsAntialias = true };
                using var font = new SKFont(SKTypeface.Default, 28);
                page.DrawText(text, 30, 60, font, paint);
                document.EndPage();
            }
            document.Close();
        }
        string[] pages = (await WindowsOcr.RecognizePdfAsync(pdf, default)).Split('\f');
        if (pages.Length != 2 || !pages[0].Contains("one", StringComparison.OrdinalIgnoreCase) ||
            !pages[1].Contains("two", StringComparison.OrdinalIgnoreCase))
            throw new Exception("PDF OCR page order: " + string.Join(" | ", pages));
        Console.WriteLine("Strict question retrieval and PDF OCR passed.");
    }

    private static async Task CheckWorkedAnswer()
    {
        const string stem = "初始门限为16 MSS，窗口为24 MSS。\n超时后的门限是多少？\n经过4 RTT后窗口是多少？";
        const string steps = "门限减半为12 MSS。\n第一轮=2\n第二轮=4\n第三轮=8\n第四轮=16";
        string explanation = " （" + new string('长', 700) + "）答案为16。";
        using var f = new Fixture(stem + "\n答：" + steps + explanation);
        await f.Refresh();
        string pasted = stem.Replace("\n", "\\\r\n").Replace(" MSS", "MSS").Replace("4 RTT", "4RTT");
        const string expected = "参考要点：" + steps;
        if (await f.Image(pasted) != expected || await f.Image(stem) != expected ||
            f.Model.FindReference(pasted, 8192).Text != expected + explanation ||
            f.Model.Library.TeacherAnswer(pasted) != null)
            throw new Exception("Worked answer lost its last step or bypassed verification");
        foreach (string changed in new[] { pasted.Replace("24", "-24"), pasted.Replace("4RTT", "5RTT"),
            pasted.Replace("16MSS，窗口为24", "24MSS，窗口为16"), pasted.Replace("窗口", "非窗口"),
            stem.Replace("。\n", "。\\\n"), pasted.Replace("24", @"C:\24") })
            await f.Check(changed);
        var question = LibraryQuestions.Parse(stem, false)!;
        if (LibraryQuestions.Format(question, steps + explanation.Replace("为16", "为15"), 256).Contains("第四轮") ||
            LibraryQuestions.Format(question, steps + explanation, 12).Length != 0)
            throw new Exception("Unconfirmed or oversized result in reference");
    }

    private static async Task CheckTeacherAnswers()
    {
        const string stem = "TCP 慢启动，初始门限为 16 MSS。当 cwnd=24 MSS 时发生超时。\n新的门限是多少？经过4个RTT后窗口是多少？";
        const string answer = "门限为 12 MSS，按每轮翻倍得到 16 MSS。";
        using var f = new Fixture("### 9. " + stem + "\n教师答案：" + answer);
        await f.Refresh();
        string selected = "3. " + stem.Replace("16 MSS", "16\nMSS");
        // ADR-011 2A: production denies teacher direct delivery; ordinary reference is preserved.
        if (f.Model.Library.TeacherAnswer(selected) != null ||
            f.Model.Library.Resolve(LibraryQuestions.Parse(selected, document: false)!).TeacherAnswer ||
            f.Model.FindReference(selected, 4096).Text != "参考要点：" + answer)
            throw new Exception("Production must deny teacher bypass while preserving ordinary reference");

        // Controlled InMemoryTeacherAuthority contract check through real LibraryIndexService + LocalModel.
        var authority = new InMemoryTeacherAuthority();
        using var contractIndex = new LibraryIndexService(f.Library, f.Root, authority);
        await contractIndex.Library.RefreshAsync(default);
        using var contractModel = new LocalModel(f.Root, new AppSettings { RetrievalEnabled = true }, contractIndex)
        {
            Recognize = (_, _) => Task.FromResult(selected)
        };
        authority.Grant(f.Library, "test.md");
        if (await contractModel.AnswerAsync(selected, default) != answer ||
            contractModel.Library.TeacherAnswer(selected)?.Source != "test.md" ||
            (await contractModel.ScreenshotReferenceAsync(new byte[1], 4096, default)).Text != "参考要点：" + answer)
            throw new Exception("Explicit teacher key contract failed or bypassed image verification");
        foreach (string changed in new[] { stem.Replace("24", "20"), stem.Replace("4个", "5个"),
            stem.Replace("=", "<"), stem.Split('\n')[0], stem + "\n请另写证明。", stem + "\n" + stem })
            if (contractModel.Library.TeacherAnswer(changed) != null)
                throw new Exception("Teacher key applied to changed question");
        string other = Path.Combine(f.Library, "other.txt");
        File.WriteAllText(other, stem + "\n答：其他结果。");
        await f.Refresh();
        await contractIndex.Library.RefreshAsync(default);
        if (contractModel.Library.TeacherAnswer(stem) != null || contractModel.FindReference(stem, 4096).Text != "")
            throw new Exception("Conflicting keys were not rejected");
        File.WriteAllText(other, "普通资料应该如何处理？\n答：仅供参考。");
        await f.Refresh();
        await contractIndex.Library.RefreshAsync(default);
        if (contractModel.Library.TeacherAnswer("普通资料应该如何处理？") != null)
            throw new Exception("Ordinary reference bypassed generation");
    }

    private static void CheckTextbook()
    {
        var dir = Directory.CreateTempSubdirectory("oa-textbook-");
        try
        {
            var entries = new List<object[]>
            {
                new object[] { 10, "示例", "当 cwnd < 时，采用慢开始。", true },
                new object[] { 10, "示例", "当 cwnd = 24 时发生超时。", false },
                new object[] { 11, "原理", "超时后重新进入慢开始。", false }
            };
            while (entries.Count < 30) entries.Add([entries.Count, "", "", false]);
            var postings = new Dictionary<string, int[]> { ["cwnd"] = [0, 1, 2], ["超时"] = [0, 1, 2],
                ["发生"] = [0, 1, 2], ["慢开"] = [0, 1, 2], ["开始"] = [0, 1, 2] };
            string path = Path.Combine(dir.CreateSubdirectory("knowledge").FullName, "network-textbook.json");
            File.WriteAllText(path, JsonSerializer.Serialize(new { entries, postings }));
            var book = new NetworkTextbook(dir.FullName);
            const string query = "cwnd=24 时发生超时，进入慢开始。";
            if (!book.Find(query, 1).Single().Text.Contains("24") ||
                book.Find(query.Replace("24", "20"), 1).Single().Page != 11)
                throw new Exception("Malformed formula or mismatched worked example selected");
        }
        finally { dir.Delete(true); }
    }

    private static byte[] Render(string text)
    {
        var lines = text.Split('\n');
        using var bitmap = new SKBitmap(lines.Max(l => l.Length * 27) + 80, 300);
        using var canvas = new SKCanvas(bitmap);
        using var tf = SKTypeface.FromFamilyName("Microsoft YaHei");
        using var font = new SKFont(tf, 26);
        using var paint = new SKPaint { Color = SKColors.Black, IsAntialias = true };
        canvas.Clear(SKColors.White);
        for (int j = 0; j < lines.Length; j++) canvas.DrawText(lines[j], 24, 48 + j * 52, font, paint);
        using var png = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        return png.ToArray();
    }

    internal static async Task Vision()
    {
        string[] options = ["节省主存空间", "加快文件查找速度", "节省辅存空间", "便于打开文件"];
        string Build(int shift) => "1. 设置当前目录的主要原因是（ ）\n" +
            string.Join("\n", Enumerable.Range(0, 4).Select(i => $"{(char)('A' + i)}. {options[(i + shift) % 4]}"));
        using var f = new Fixture(Build(0).Replace("（ ）", "（B）"));
        await f.Refresh();
        int failures = 0;
        foreach (string file in new[] { AppSettings.SmallModel, AppSettings.DefaultModel })
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
            using var live = new LocalModel(AnswerTests.RuntimeDirectory, new AppSettings { ActiveModel = file, RetrievalEnabled = true },
                f.Index)
            {
                Profiles = new(f.Library), PendingLoads = new(f.Library),
                Preference = new VisionPreference { LastWasImage = true }
            };
            await live.WaitUntilReadyAsync(cts.Token);
            for (int shift = 1; shift <= 3; shift++)
            {
                var question = new Question(AnswerInstructions.ScreenshotLabel, Render(Build(shift)), "image/png");
                string expected = ((char)('A' + (5 - shift) % 4)).ToString();
                string answer = "", source = "";
                await foreach (var chunk in live.StreamAsync(question, cts.Token))
                {
                    if (chunk.ReferenceSource != null) source = chunk.ReferenceSource;
                    answer = chunk.ReplaceText ?? answer + chunk.Delta;
                }
                Console.WriteLine($"{file} expected={expected}, returned={answer.Trim()}, reference={source}");
                if (source != "test.md" || answer.Trim() != expected)
                    failures++;
            }
        }
        if (failures != 0) throw new Exception($"Vision option remapping failed {failures} times");
    }

    // Opt-in audit. Personal source files are never included in the regression fixtures.
    internal static async Task Audit(string file)
    {
        await Run();
        string doc = File.ReadAllText(file).ReplaceLineEndings("\n");
        using var f = new Fixture(doc);
        await f.Refresh();
        var blocks = Regex.Split(doc, @"(?m)^### ").Skip(1).ToArray();
        (int Id, string From, string To)[] changes = [
            (3,"正确","错误"),(5,"错误","正确"),(8,"不适用","适用"),(10,"正确","错误"),(12,"不可能","可能"),
            (13,"最高","最低"),(15,"最小","最大"),(16,"不正确","正确"),(17,"最不适合","最适合"),(25,"最大","最小"),
            (6,"高响应比","低响应比"),(9,"动态建立","静态建立"),(12,"删除","创建"),(13,"读写","删除"),(14,"段式","页式"),
            (17,"随机","顺序"),(18,"最容易","最难"),(21,"打开","关闭"),(23,"随机","顺序"),(24,"增加","减少"),
            (24,"105","106"),(24,"35，45","45，35"),(25,"32 位","16 位"),(25,"32 位，其中段号占 8","8 位，其中段号占 32"),(25,"8 位","18 位")];
        bool paddle = Environment.GetEnvironmentVariable("OA_AUDIT_OCR") == "paddle";
        var times = new List<double>();
        int negatives = 0, numbered = 0, plain = 0, shuffled = 0;
        for (int id = 1; id <= 25; id++)
        {
            var block = blocks[id - 1];
            var stem = block.Split('\n')[0];
            var key = Regex.Match(stem, "（([A-D])）").Groups[1].Value[0];
            var options = Regex.Matches(block, @"(?m)^- [A-D]\. (.+)$").Select(m => m.Groups[1].Value).ToArray();
            string Build(string[] choices) => stem.Replace($"（{key}）", "（ ）") + "\n" +
                string.Join("\n", choices.Select((o,j) => $"{(char)('A'+j)}. {o}"));
            string expected = "参考答案内容：" + options[key - 'A'];
            string normal = Build(options), rotated = Build([..options.Skip(1), options[0]]);
            await f.Check(normal, expected);
            await f.Check(rotated, expected);
            var bad = new List<string> {
                Build(options.Select((o,j) => j == key - 'A' ? "此项已被替换" : o).ToArray()),
                Build(["远程过程调用","服务注册与发现","网络负载均衡","连接超时重试"]), Build(["甲","乙","丙","丁"]) };
            foreach (var (_, from, to) in changes.Where(c => c.Id == id))
            {
                string other = normal.Split('\n')[0].Replace(from, to) + normal[normal.IndexOf('\n')..];
                if (normal == other) throw new Exception("Invalid mutation");
                bad.Add(other);
            }
            foreach (var test in bad) { await f.Check(test); negatives++; }
            async Task<int> Read(string text, bool reject = false)
            {
                var bytes = Render(text);
                var timer = System.Diagnostics.Stopwatch.StartNew();
                string ocr = paddle ? await PaddleOcr.ReadAsync(bytes, default) : await WindowsOcr.RecognizeImageAsync(bytes, default);
                times.Add(timer.Elapsed.TotalMilliseconds);
                string result = await f.Image(ocr);
                if (result.Length > 0 && (reject || result != expected)) throw new Exception($"Wrong OCR match at {id}");
                if (result.Length == 0 && text == normal) Console.WriteLine($"OCR miss {id}" + (Environment.GetEnvironmentVariable("OA_OCR_DETAIL") == "1" ? "\n" + ocr : ""));
                return result.Length == 0 ? 0 : 1;
            }
            foreach (var test in bad) await Read(test, true);
            numbered += await Read(normal);
            plain += await Read(Regex.Replace(normal, @"^\d+\. ", ""));
            shuffled += await Read(rotated);
        }
        Console.WriteLine($"Both paths: 25/25 normal, 25/25 shuffled, 0/{negatives} false hits. {(paddle ? "Paddle" : "Windows")} OCR (cold {times[0]:F0} ms, warm p95 {times.Skip(1).Order().ElementAt((int)((times.Count-1)*0.95)):F0} ms): 0/{negatives} false hits, numbered {numbered}, unnumbered {plain}, shuffled {shuffled} of 25.");
    }
}
