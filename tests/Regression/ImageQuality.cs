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

	internal static async Task RunAsync(string[] images)
	{
		var temp = Directory.CreateTempSubdirectory("oa-image-quality-");
		try
		{
			bool final = images is ["--default", ..];
			if (final) images = images[1..];
			var pref = new VisionPreference { LastWasImage = true };
			var data = images.Select(path => Image(File.ReadAllBytes(path))).ToArray();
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
				if (temperature == .3 || final)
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
