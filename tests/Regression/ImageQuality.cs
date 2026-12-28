using System.Diagnostics;
using System.Text.Json;
using OfflineAnswer;
using SkiaSharp;

// Opt-in local evaluation. No user paths or screenshots in fixtures, no clipboard or saved settings.
internal static class ImageQuality
{
	private static Question Image(byte[] bytes) => new(AnswerInstructions.ScreenshotLabel, bytes, "image/png");

	private static Question Pair(int selected, bool reorder = false, bool watermark = false, float scale = 1, bool multiple = false)
	{
		using var bitmap = new SKBitmap((int)(600 * scale), (int)((multiple ? 520 : 320) * scale));
		using var canvas = new SKCanvas(bitmap);
		canvas.Clear(SKColors.White);
		canvas.Scale(scale);
		using var type = SKTypeface.FromFamilyName("Microsoft YaHei");
		using var font = new SKFont(type, 24);
		using var ink = new SKPaint { Color = SKColors.Black, IsAntialias = true };
		if (watermark)
		{
			ink.Color = SKColors.LightGray;
			canvas.DrawText("SAMPLE 0001", 315, 145, font, ink);
			ink.Color = SKColors.Black;
		}
		canvas.DrawText("1. 单选题：下列哪个数是质数？", 20, 46, font, ink);
		int[] values = reorder ? [9, 15, 11, 21] : [9, 11, 15, 21];
		for (int i = 0; i < values.Length; i++)
		{
			int y = 104 + i * 59;
			ink.Color = i == selected ? SKColors.RoyalBlue : SKColors.LightGray;
			ink.Style = i == selected ? SKPaintStyle.Fill : SKPaintStyle.Stroke;
			canvas.DrawCircle(50, y - 8, 22, ink);
			ink.Style = SKPaintStyle.Fill;
			ink.Color = i == selected ? SKColors.White : SKColors.Black;
			canvas.DrawText(((char)('A' + i)).ToString(), 42, y, font, ink);
			ink.Color = SKColors.Black;
			canvas.DrawText(values[i].ToString(), 105, y, font, ink);
		}
		if (multiple)
		{
			canvas.DrawText("2. 单选题：下列哪个数是偶数？", 20, 365, font, ink);
			canvas.DrawText("A. 3      B. 5      C. 7      D. 8", 30, 423, font, ink);
		}
		using var png = bitmap.Encode(SKEncodedImageFormat.Png, 100);
		return Image(png.ToArray());
	}

	// Render one Markdown question per screenshot. Do not send the source text to the model.
	private static Question[] Paper(string path, bool cropped)
	{
		static int Width(string text) => text.Sum(c => c <= 127 ? 14 : 23);
		var result = new List<Question>();
		using var type = SKTypeface.FromFamilyName("Microsoft YaHei");
		using var font = new SKFont(type, 22);
		using var ink = new SKPaint { Color = SKColors.Black, IsAntialias = true };
		foreach (var part in System.Text.RegularExpressions.Regex.Split(File.ReadAllText(path), @"(?m)^### ").Skip(1))
		{
			var lines = part.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
			if (lines.Length < 5 || !Enumerable.Range(0, 4).All(i => lines[i + 1].StartsWith($"- {(char)('A' + i)}."))) continue;
			var rows = new List<string>();
			if (!cropped) rows.Add("单选题");
			foreach (string line in lines.Take(5))
			{
				string rest = line.StartsWith("- ") ? line[2..] : line;
				if (cropped) rest = System.Text.RegularExpressions.Regex.Replace(rest, @"^\d+\.\s*", "").Replace(". ", "    ");
				while (rest.Length > 0)
				{
					int n = rest.Length;
					while (n > 1 && Width(rest[..n]) > 850) n--;
					rows.Add(rest[..n]);
					rest = rest[n..];
				}
			}
			int width = Math.Max(450, rows.Max(Width) + 60);
			using var bitmap = new SKBitmap(width, rows.Count * 52 + 15);
			using var canvas = new SKCanvas(bitmap);
			canvas.Clear(SKColors.White);
			for (int i = 0; i < rows.Count; i++) canvas.DrawText(rows[i], 22, 39 + i * 52, font, ink);
			using var png = bitmap.Encode(SKEncodedImageFormat.Png, 100);
			result.Add(Image(png.ToArray()));
		}
		if (result.Count == 0) throw new InvalidDataException("No Markdown questions with A-D options.");
		return result.ToArray();
	}

	private static Question RenderCard(string title, string[] lines, int selected = -1, bool examChrome = false)
	{
		static int Width(string text) => text.Sum(c => c <= 127 ? 13 : 22);
		using var type = SKTypeface.FromFamilyName("Microsoft YaHei");
		using var font = new SKFont(type, 21);
		using var small = new SKFont(type, 15);
		using var ink = new SKPaint { Color = SKColors.Black, IsAntialias = true };
		var wrapped = new List<(string Text, bool Option, int OptionIndex)>();
		if (!string.IsNullOrEmpty(title)) wrapped.Add((title, false, -1));
		int optIdx = 0;
		foreach (string raw in lines)
		{
			bool isOpt = raw.Length >= 3 && raw[0] is >= 'A' and <= 'D' && raw[1] == '.';
			int currentOpt = isOpt ? optIdx++ : -1;
			string rest = raw;
			while (rest.Length > 0)
			{
				int n = rest.Length;
				while (n > 1 && Width(rest[..n]) > 820) n--;
				wrapped.Add((rest[..n], isOpt && rest == raw, currentOpt));
				rest = rest[n..];
			}
		}
		int topBar = examChrome ? 40 : 12;
		int botBar = examChrome ? 38 : 12;
		int width = Math.Max(640, wrapped.Max(r => Width(r.Text)) + (examChrome ? 120 : 60));
		int height = topBar + wrapped.Count * 46 + botBar + 12;
		using var bitmap = new SKBitmap(width, height);
		using var canvas = new SKCanvas(bitmap);
		canvas.Clear(SKColors.White);
		if (examChrome)
		{
			ink.Color = new SKColor(244, 246, 250);
			canvas.DrawRect(0, 0, width, topBar, ink);
			ink.Color = new SKColor(100, 110, 125);
			canvas.DrawText("在线测评 · 剩余时间 42:18", 18, 26, small, ink);
			ink.Color = new SKColor(244, 246, 250);
			canvas.DrawRect(0, height - botBar, width, botBar, ink);
			ink.Color = new SKColor(90, 100, 115);
			canvas.DrawText("上一题      下一题      标记复查", 18, height - 13, small, ink);
		}
		for (int i = 0; i < wrapped.Count; i++)
		{
			int y = topBar + 34 + i * 46;
			var (text, isOpt, idx) = wrapped[i];
			if (examChrome && isOpt)
			{
				ink.Color = idx == selected ? SKColors.RoyalBlue : SKColors.LightGray;
				ink.Style = idx == selected ? SKPaintStyle.Fill : SKPaintStyle.Stroke;
				canvas.DrawCircle(38, y - 7, 13, ink);
				ink.Style = SKPaintStyle.Fill;
				ink.Color = SKColors.Black;
				canvas.DrawText(text, 64, y, font, ink);
			}
			else
			{
				ink.Color = SKColors.Black;
				canvas.DrawText(text, examChrome ? 22 : 22, y, font, ink);
			}
		}
		using var png = bitmap.Encode(SKEncodedImageFormat.Png, 100);
		return Image(png.ToArray());
	}

	private static async Task RunAuditSuiteAsync()
	{
		var temp = Directory.CreateTempSubdirectory("oa-audit-h16-");
		try
		{
			// 8 balanced, unambiguous single-choice items (2 each of A/B/C/D).
			var balanced = new (string Id, string Stem, string[] Options, int AnswerIdx)[]
			{
				("b1", "1. 下列哪种数据结构遵循先进先出（FIFO）原则？", ["队列", "栈", "二叉树", "哈希表"], 0), // A
				("b2", "2. 在 TCP/IP 协议栈中，IP 协议工作在哪一层？", ["物理层", "网络层", "传输层", "应用层"], 1), // B
				("b3", "3. 二进制数 10110 转换为十进制的结果是？", ["18", "20", "22", "24"], 2), // C
				("b4", "4. 在关系数据库中，用于唯一标识表中每一行记录的键是？", ["外键", "索引键", "候选视图", "主键"], 3), // D
				("b5", "5. 下列排序算法中，平均时间复杂度为 O(n log n) 且原地排序的是？", ["堆排序", "冒泡排序", "插入排序", "计数排序"], 0), // A
				("b6", "6. HTTP 状态码 404 表示的含义是？", ["请求成功", "未找到资源", "服务器内部错误", "需要身份验证"], 1), // B
				("b7", "7. 一个具有 10 个结点的无向连通图，最少有多少条边？", ["7", "8", "9", "10"], 2), // C
				("b8", "8. 在操作系统中，防止进程并发修改共享数据的机制称为？", ["分页", "虚拟内存", "磁盘调度", "互斥"], 3), // D
			};

			static string[] LabelOptions(string[] opts) =>
				opts.Select((o, i) => $"{(char)('A' + i)}. {o}").ToArray();

			// Build 4-way cyclic rotation variants for b1..b4 (16 items).
			var rotations = new List<(string Id, Question Q, string Expected)>();
			foreach (var item in balanced.Take(4))
			{
				for (int shift = 0; shift < 4; shift++)
				{
					string[] shifted = Enumerable.Range(0, 4).Select(i => item.Options[(i + shift) % 4]).ToArray();
					int newAns = (item.AnswerIdx - shift + 4) % 4;
					rotations.Add(($"{item.Id}_rot{shift}",
						RenderCard($"单选题 · {item.Stem}", LabelOptions(shifted), examChrome: true),
						((char)('A' + newAns)).ToString()));
				}
			}

			var nonChoice = new (string Id, Question Q, string Note)[]
			{
				("multi_choice", RenderCard("多选题（选出所有正确答案）", ["下列属于操作系统基本功能的是：", "A. 进程管理", "B. 内存管理", "C. 文件管理", "D. 编写应用程序"], examChrome: true), "expect=ABC"),
				("two_questions", Pair(-1, multiple: true), "expect=1:B,2:D"),
				("explicit_explain", RenderCard("1. 单选题：下列哪个数是质数？", ["A. 9", "B. 11", "C. 15", "D. 21"], examChrome: true) with { Text = "请解释每个选项并给出正确答案。" }, "expect=explanation+B"),
				("short_answer", RenderCard("简答题", ["何谓死锁？产生死锁的四个必要条件是什么？"]), "expect=mutual_exclusion/hold_wait/no_preempt/circular_wait"),
				("code_snippet", RenderCard("代码片段", ["x = 3", "y = 4", "print(x * x + y * y)"]), "expect=25"),
				("lru_calc", RenderCard("综合题：LRU 页面置换", ["页面走向：4, 3, 2, 1, 4, 3, 5", "物理块 M=3，初始为空。", "求缺页次数（含初始调入）。"]), "expect=6"),
			};

			foreach (string file in new[] { AppSettings.SmallModel, AppSettings.DefaultModel })
			{
				using var model = new LocalModel(AnswerTests.RuntimeDirectory,
					new AppSettings { ActiveModel = file, RetrievalEnabled = false })
				{
					Profiles = new RuntimeProfileStore(temp.CreateSubdirectory(Guid.NewGuid().ToString("N")).FullName),
					Preference = new() { LastWasImage = true }
				};
				using var warm = new CancellationTokenSource(TimeSpan.FromMinutes(3));
				var watch = Stopwatch.StartNew();
				await model.WaitUntilReadyAsync(warm.Token);
				string size = InferenceTrace.Model(file);
				Console.WriteLine(JsonSerializer.Serialize(new { suite = "audit-h16", size, ready = watch.ElapsedMilliseconds, model.HardwareSummary }));

				async Task Eval(string group, string id, Question q, string expected)
				{
					using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(2));
					watch.Restart();
					string end = "ok";
					var buf = new System.Text.StringBuilder();
					GenerationMonitor.Deadline.Value = cts.Token;
					try
					{
						await foreach (var chunk in model.StreamAsync(q, cts.Token))
						{
							if (chunk.ReplaceText != null) buf.Clear().Append(chunk.ReplaceText);
							else buf.Append(chunk.Delta);
						}
					}
					catch (Exception ex) { end = GenerationInterrupted.Classify(ex).ToString(); }
					finally { GenerationMonitor.Deadline.Value = default; }
					string ans = buf.ToString();
					Console.WriteLine(JsonSerializer.Serialize(new { suite = "audit-h16", size, group, id, expected, end, ms = watch.ElapsedMilliseconds, chars = ans.Length, answer = ans }));
				}

				foreach (var b in balanced)
				{
					var q = RenderCard($"单选题 · {b.Stem}", LabelOptions(b.Options), examChrome: true);
					await Eval("balanced", b.Id, q, ((char)('A' + b.AnswerIdx)).ToString());
				}
				foreach (var r in rotations)
					await Eval("rotation", r.Id, r.Q, r.Expected);
				foreach (var n in nonChoice)
					await Eval("nonchoice", n.Id, n.Q, n.Note);
			}

			// Retrieval-enabled paired check on small model (no hit / generic check).
			using (var retModel = new LocalModel(AnswerTests.RuntimeDirectory,
				new AppSettings { ActiveModel = AppSettings.SmallModel, RetrievalEnabled = true })
			{
				Profiles = new RuntimeProfileStore(temp.CreateSubdirectory(Guid.NewGuid().ToString("N")).FullName),
				Preference = new() { LastWasImage = true },
				Recognize = (_, _) => Task.FromResult(balanced[0].Stem + "\n" + string.Join("\n", LabelOptions(balanced[0].Options)))
			})
			{
				using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(2));
				await retModel.WaitUntilReadyAsync(cts.Token);
				var q = RenderCard($"单选题 · {balanced[0].Stem}", LabelOptions(balanced[0].Options), examChrome: true);
				var buf = new System.Text.StringBuilder();
				await foreach (var chunk in retModel.StreamAsync(q, cts.Token))
				{
					if (chunk.ReplaceText != null) buf.Clear().Append(chunk.ReplaceText);
					else buf.Append(chunk.Delta);
				}
				Console.WriteLine(JsonSerializer.Serialize(new { suite = "audit-h16", size = "2B", group = "retrieval_on", id = "b1", expected = "A", answer = buf.ToString() }));
			}
		}
		finally { temp.Delete(true); }
	}

	private static async Task RunLegacyCroppedPaperAsync(string paperPath)
	{
		var temp = Directory.CreateTempSubdirectory("oa-legacy-crop-");
		try
		{
			var data = Paper(paperPath, cropped: true);
			using var model = new LocalModel(AnswerTests.RuntimeDirectory,
				new AppSettings { ActiveModel = AppSettings.SmallModel, RetrievalEnabled = false })
			{
				Profiles = new RuntimeProfileStore(temp.CreateSubdirectory(Guid.NewGuid().ToString("N")).FullName),
				Preference = new() { LastWasImage = true }
			};
			using var warm = new CancellationTokenSource(TimeSpan.FromMinutes(3));
			await model.WaitUntilReadyAsync(warm.Token);
			// Passing the legacy user prompt disables conciseVision (and BareOption normalization)
			// while going through the normal authenticated LocalModel.StreamAsync path.
			const string legacyPrompt = "独立解答图中题目，忽略已选标记。选择题只写正确选项字母。简答题只列要点。综合题按小问用紧凑表格或算式列出过程，再给结果。若只有片段，请说明含义或求出结果。";
			for (int i = 0; i < data.Length; i++)
			{
				using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(2));
				var sw = Stopwatch.StartNew();
				var buf = new System.Text.StringBuilder();
				await foreach (var chunk in model.StreamAsync(data[i] with { Text = legacyPrompt }, cts.Token))
				{
					if (chunk.ReplaceText != null) buf.Clear().Append(chunk.ReplaceText);
					else buf.Append(chunk.Delta);
				}
				string ans = buf.ToString();
				Console.WriteLine(JsonSerializer.Serialize(new { suite = "legacy-cropped", size = "2B", item = $"image{i + 1}", ms = sw.ElapsedMilliseconds, chars = ans.Length, answer = ans }));
			}
		}
		finally { temp.Delete(true); }
	}

	internal static async Task RunAsync(string[] images)
	{
		if (images is ["--audit-suite"])
		{
			await RunAuditSuiteAsync();
			return;
		}
		if (images is ["--paper-legacy-cropped", var paperPath])
		{
			await RunLegacyCroppedPaperAsync(paperPath);
			return;
		}
		var temp = Directory.CreateTempSubdirectory("oa-image-quality-");
		try
		{
			bool cropped = images is ["--cropped", _];
			bool paper = cropped || images is ["--paper", _];
			bool final = paper || images is ["--default", ..];
			if (final) images = images[1..];
			var pref = new VisionPreference { LastWasImage = true };
			var data = paper ? Paper(images[0], cropped) : images.Select(path => Image(File.ReadAllBytes(path))).ToArray();
			foreach (double? temperature in final ? new double?[] { null } : new double?[] { .3, 0, .2 })
			foreach (string file in new[] { AppSettings.DefaultModel, AppSettings.SmallModel })
			{
				using var model = new LocalModel(AnswerTests.RuntimeDirectory,
					new AppSettings { ActiveModel = file, RetrievalEnabled = false })
				{
					Profiles = new RuntimeProfileStore(temp.CreateSubdirectory(Guid.NewGuid().ToString("N")).FullName),
					Preference = pref, Temperature = temperature
				};
				using var warm = new CancellationTokenSource(TimeSpan.FromMinutes(3));
				var watch = Stopwatch.StartNew();
				var address = await model.WaitUntilReadyAsync(warm.Token);
				double effective = temperature ?? LocalInference.Temperature(true, false);
				string size = InferenceTrace.Model(file);
				Console.WriteLine(JsonSerializer.Serialize(new { size, temperature = effective, ready = watch.ElapsedMilliseconds, model.HardwareSummary }));
				async Task Test(string item, Question question)
				{
					using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
					watch.Restart();
					string end = "ok";
					var buffer = new System.Text.StringBuilder();
					GenerationMonitor.Deadline.Value = cts.Token;
					try
					{
						await foreach (var chunk in model.StreamAsync(question, cts.Token))
						{
							if (chunk.ReplaceText != null) buffer.Clear().Append(chunk.ReplaceText);
							else buffer.Append(chunk.Delta);
						}
					}
					catch (Exception ex) { end = GenerationInterrupted.Classify(ex).ToString(); }
					finally { GenerationMonitor.Deadline.Value = default; }
					string answer = buffer.ToString();
					Console.WriteLine(JsonSerializer.Serialize(new { size, item, temperature = effective, seed = model.Seed, end,
						ms = watch.ElapsedMilliseconds, chars = answer.Length, answer }));
				}
				for (int i = 0; i < data.Length; i++) await Test($"image{i + 1}", data[i]);
				if (!paper && (temperature == .3 || final))
				{
					await Test("empty", Pair(-1));
					await Test("correct", Pair(1));
					await Test("incorrect", Pair(3));
					await Test("reorder", Pair(-1, reorder: true));
					await Test("watermark", Pair(-1, watermark: true));
					await Test("scale", Pair(-1, scale: 1.5f));
					await Test("multiple", Pair(-1, multiple: true));
					using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(60));
					bool received = false;
					try
					{
						await foreach (var chunk in model.StreamAsync(Pair(-1) with { Text = "请用五句话说明如何判断质数。" }, cancel.Token))
							if (!string.IsNullOrWhiteSpace(chunk.Delta)) { received = true; cancel.Cancel(); }
					}
					catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
					using var check = new CancellationTokenSource(TimeSpan.FromMinutes(2));
					bool reused = address == await model.WaitUntilReadyAsync(check.Token);
					Console.WriteLine(JsonSerializer.Serialize(new { size, received, reused }));
					await Test("afterCancel", Pair(-1));
				}
			}
		}
		finally { temp.Delete(true); }
	}
}
