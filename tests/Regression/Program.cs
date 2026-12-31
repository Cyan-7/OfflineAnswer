using Avalonia;
using Size = System.Drawing.Size;
using Point = System.Drawing.Point;
using Avalonia.Layout;
using OfflineAnswer;
using SkiaSharp;
using System.Drawing;
using System.Text;
using System.Text.Json;

if (args is ["--exam"])
{
    await ExamTests.Run();
    return;
}

if (args is ["--retrieval-vision"])
{
    await RetrievalTests.Vision();
    return;
}

if (args is ["--retrieval-audit", var file])
{
    await RetrievalTests.Audit(file);
    return;
}

if (args is ["--config-smoke"])
{
	string path = Path.Combine(Path.GetTempPath(), $"offlineanswer-config-{Guid.NewGuid():N}.json");
	try
	{
		var defaults = AppSettings.Load(path);
		if (defaults.AnswerHotkey != "Ctrl+L"
			|| defaults.ScreenshotHotkey != "Ctrl+S"
			|| defaults.RestartHotkey != "Ctrl+Alt+Shift+R"
			|| defaults.ExitHotkey != "Ctrl+Alt+Shift+X")
			throw new Exception($"Unexpected default hotkeys: {defaults.AnswerHotkey}, {defaults.ScreenshotHotkey}, {defaults.RestartHotkey}, {defaults.ExitHotkey}");
		var settings = defaults with
		{
			AdditionalValues = new()
			{
				["custom"] = JsonSerializer.SerializeToElement(new { url = "https://example.com", items = new[] { 1, 2 } })
			}
		};
		settings.Save(path);
		string text = File.ReadAllText(path);
		using var document = JsonDocument.Parse(text, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip });
		if (!text.Contains("\"answer_hotkey\": \"Ctrl+L\",") ||
			!text.Contains("\"screenshot_hotkey\": \"Ctrl+S\",") ||
			!text.Contains("// 配置中使用的模型名称。") ||
			document.RootElement.GetProperty("custom").GetProperty("url").GetString() != "https://example.com")
			throw new Exception("Invalid generated JSONC");
		var loaded = AppSettings.Load(path);
		if (loaded.AnswerHotkey != settings.AnswerHotkey || loaded.Models.Length != settings.Models.Length ||
			loaded.HotkeyDefaultsVersion != AppSettings.CurrentHotkeyDefaultsVersion ||
			loaded.AdditionalValues?["custom"].GetProperty("items").GetArrayLength() != 2)
			throw new Exception("Configuration round-trip failed");

		// Legacy config without hotkey_defaults_version must be forcibly reset to current defaults once,
		// while preserving other settings and allowing subsequent custom edits to stick.
		File.WriteAllText(path, """
			{
			  "answer_hotkey": "Ctrl+Alt+B",
			  "screenshot_hotkey": "Ctrl+Alt+S",
			  "restart_hotkey": "Ctrl+Alt+R",
			  "exit_hotkey": "Ctrl+Alt+X",
			  "online_mode": true,
			  "online_vision": true,
			  "retrieval_enabled": false
			}
			""");
		var migrated = AppSettings.Load(path);
		if (migrated.AnswerHotkey != AppSettings.DefaultAnswerHotkey
			|| migrated.ScreenshotHotkey != AppSettings.DefaultScreenshotHotkey
			|| migrated.RestartHotkey != AppSettings.DefaultRestartHotkey
			|| migrated.ExitHotkey != AppSettings.DefaultExitHotkey
			|| migrated.HotkeyDefaultsVersion != AppSettings.CurrentHotkeyDefaultsVersion
			|| !migrated.OnlineMode || !migrated.OnlineVision || migrated.RetrievalEnabled)
			throw new Exception("Legacy hotkey migration failed.");

		string persisted = File.ReadAllText(path);
		if (!persisted.Contains("\"hotkey_defaults_version\": 2,") || !persisted.Contains("\"answer_hotkey\": \"Ctrl+L\","))
			throw new Exception("Legacy hotkey migration did not persist to disk.");

		// Verify migration persisted version marker so user customizations afterwards are preserved.
		var customized = migrated with { AnswerHotkey = "Ctrl+Alt+K", ScreenshotHotkey = "Ctrl+Alt+P" };
		customized.Save(path);
		var reloaded = AppSettings.Load(path);
		if (reloaded.AnswerHotkey != "Ctrl+Alt+K" || reloaded.ScreenshotHotkey != "Ctrl+Alt+P")
			throw new Exception("Post-migration hotkey customization was unexpectedly overwritten.");

		Console.WriteLine("Config JSONC smoke passed.");
	}
	finally
	{
		File.Delete(path);
	}
	return;
}

if (args is ["--model-smoke"])
{
	await ModelManagerTests.RunAsync();
	return;
}

if (args is ["--update-smoke"])
{
	await UpdateTests.RunAsync();
	return;
}

if (args is ["--tray-smoke"])
{
	PopupTests.CheckTrayHandoff();
	return;
}

if (args is ["--popup-smoke"])
{
	PopupTests.Run();
	return;
}

if (args is ["--settings-smoke"])
{
	SettingsTests.Run();
	return;
}

if (args is ["--format-smoke"])
{
	AppBuilder.Configure<OfflineAnswer.App>().UsePlatformDetect().SetupWithoutStarting();
	foreach (var section in AnswerPresentation.Create("## 一级标题\n\n* **加粗**：正文\n* 含 `code`。", "").Blocks)
	{
		var block = new Avalonia.Controls.SelectableTextBlock { Text = section.Text };
		AnswerWindow.ApplyFormatting(block, section);
		block.Measure(new Avalonia.Size(340, double.PositiveInfinity));
		var actual = string.Concat(block.Inlines!.OfType<Avalonia.Controls.Documents.Run>().Select(r => r.Text));
		if (actual != (section.Bullet ? "•  " : "") + section.Text || block.DesiredSize.Height <= 0)
			throw new Exception("Invalid inline layout: " + actual);
		block.SelectAll();
		if (block.SelectedText != actual) throw new Exception("Formatted selection cannot be copied: " + block.SelectedText);
		Console.WriteLine($"Rendered [{actual}] {block.DesiredSize}");
	}
	return;
}

if (args is ["--image-quality", .. var images])
{
	await ImageQuality.RunAsync(images);
	return;
}

if (args is ["--vision-smoke"])
{
	await AnswerTests.VisionSmokeAsync();
	return;
}

if (args is ["--evaluate"])
{
	await EvaluationTests.Run(report: true);
	return;
}
if (args is ["--slot-live", var slotAssets])
{
    await SlotRecoveryTests.Run(Path.GetFullPath(slotAssets));
    return;
}
if (args is ["--single-text-live", var assets])
{
    await SingleTextTests.RunAsync(Path.GetFullPath(assets));
    return;
}
if (args is ["--input"])
{
    await InputTests.Run(true);
    return;
}
if (args is ["--coordinator"])
{
    await CoordinatorTests.Run(true);
    return;
}
await InputTests.Run(false);
await CoordinatorTests.Run(false);
await SingleTextTests.RunAsync();
await EvaluationTests.Run(report: false);

// 1. Menu placement across monitors & DPI scales.
foreach (var area in new[] { new Rectangle(-1920, 0, 1920, 1040), new Rectangle(0, 0, 1280, 720) })
foreach (var panel in new[] {
	new Rectangle(area.Right - 360, area.Bottom - 300, 320, 290),
	new Rectangle(area.Left, 0, 320, 290),
	new Rectangle(area.Left, area.Bottom, area.Width, 60),
	new Rectangle(area.Left - 60, 0, 60, area.Height) })
foreach (var scale in new[] { 1d, 1.5, 2d })
{
	var point = new Point(panel.Right - 30, panel.Bottom - 20);
	var size = new Size((int)(240 * scale), (int)(176 * scale));
	var result = MenuPlacement.MenuBounds(area, panel, point, size, (int)(9 * scale));
	if (!area.Contains(result) || result.IntersectsWith(panel) || result.Size != size)
		throw new Exception($"Menu placement {result} for {panel} on {area}");
}

// 2. HardwareProfile tiering for RTX 3070 Laptop, Quadro P400, CPU-only, and USB preload.
var rtx3070 = new GpuProbe("NVIDIA GeForce RTX 3070 Laptop GPU", 0x10DE, 8018, 7250, true);
var plan3070 = HardwareProfile.PlanFor(rtx3070, hasVulkan: true, isRemovable: false, availPhysMiB: 16384, modelSizeMiB: 2614, requestedCtx: 8192, gpuMode: "auto");
if (plan3070.Tier != AccelerationTier.HighVram || !plan3070.UseGpu || plan3070.GpuLayers != "all" || !plan3070.OffloadMmproj || plan3070.PreloadInMemory)
	throw new Exception($"Unexpected RTX 3070 plan: {plan3070}");

var p400 = new GpuProbe("NVIDIA Quadro P400", 0x10DE, 2048, 1600, true);
var planP400 = HardwareProfile.PlanFor(p400, hasVulkan: true, isRemovable: true, availPhysMiB: 16384, modelSizeMiB: 1221, requestedCtx: 8192, gpuMode: "auto");
if (planP400.Tier != AccelerationTier.ConstrainedVram || !planP400.UseGpu || planP400.GpuLayers != "auto"
	|| !planP400.QuantizeKvCache || planP400.OffloadMmproj || !planP400.LazyMmproj || !planP400.PreloadInMemory
	|| planP400.EffectiveContextSize != 4096)
	throw new Exception($"Unexpected Quadro P400 plan: {planP400}");

var planCpu = HardwareProfile.PlanFor(p400, hasVulkan: true, isRemovable: true, availPhysMiB: 2048, modelSizeMiB: 2614, requestedCtx: 8192, gpuMode: "cpu");
if (planCpu.Tier != AccelerationTier.CpuOnly || planCpu.UseGpu || planCpu.PreloadInMemory)
	throw new Exception($"Unexpected CPU-only plan: {planCpu}");

// 3. DocumentLibrary semantic chunking.
var sampleDoc = string.Join("", Enumerable.Repeat("这是一个关于计算机网络 TCP 三次握手与确认号计算的说明段落。", 25));
var chunks = DocumentLibrary.Chunk("notes.md", sampleDoc).ToArray();
if (chunks.Length < 2 || chunks.Any(c => c.Text.Length == 0))
	throw new Exception("Semantic chunking failed.");

// 4. AnswerWorkflow: empty capture, complete, history navigation, rerun, replace streaming, cancel.
var binding = HotkeyBinding.Parse("Ctrl+L")!;
uint fakeClipSeq = 10;
using var fake = new Fixture();
var workflow = new AnswerWorkflow(fake, fake, fake, () => fakeClipSeq);
await workflow.RunAsync(binding, _ => throw new Exception("No selection"), default);
if (fake.Calls != 0) throw new Exception("Empty input reached provider");
if (workflow.View.CanRetry || !workflow.View.CanRecapture)
	throw new Exception("Empty capture must not allow retry of previous question");

foreach (var question in new[] { new Question("first"), new Question("second", new byte[] { 23 }, "image/png") })
{
	fake.Input = new CapturedQuestion(question, 123, fakeClipSeq);
	await workflow.RunAsync(binding, window => { if (window != 123) throw new Exception(); }, default);
}
if (fake.Calls != 2 || fake.Writes != 2) throw new Exception("Missing answers");
if (workflow.View is not { Phase: AnswerPhase.Complete, Text: "answer", Delivery: ClipboardWrite.Changed, HistoryCount: 2, HistoryIndex: 1 })
	throw new Exception("Lost result or history metadata");

// P0-3: Success -> Empty capture -> Retry must NOT re-send previous question!
fake.Input = null;
await workflow.RunAsync(binding, _ => throw new Exception("Should not capture"), default);
if (workflow.View.Phase != AnswerPhase.Failed || workflow.View.CanRetry || !workflow.View.CanRecapture)
	throw new Exception("Empty capture after success should have CanRetry=false");
await workflow.RerunCurrentAsync(_ => throw new Exception("Must not rerun old record"), default);
if (fake.Calls != 2) throw new Exception("Old question was re-sent after empty capture!");

// Navigate back to previous valid history item and test rerun.
workflow.NavigateHistory(0);
if (workflow.View.HistoryIndex != 1 || workflow.View.Question != "second")
	throw new Exception("Could not return from transient capture failure");
workflow.NavigateHistory(-1);
if (workflow.View.HistoryIndex != 0 || workflow.View.Question != "first")
	throw new Exception("History back navigation failed");
workflow.NavigateHistory(1);
if (workflow.View.HistoryIndex != 1 || workflow.View.Question != "second")
	throw new Exception("History forward navigation failed");

// P1-2: Retry uses fresh clipboard sequence number and succeeds.
fake.DeliveryResult = ClipboardWrite.Written;
fake.OnDeliver = () => fakeClipSeq++;
fakeClipSeq = 100;
await workflow.RerunCurrentAsync(_ => { }, default);
if (fake.Calls != 3 || fake.Writes != 3 || fake.LastDeliveredClipVersion != 100)
	throw new Exception($"Rerun did not capture fresh clipboard version (got {fake.LastDeliveredClipVersion})");

// P1-1: Second question throws -> NavigateHistory(-1) -> NavigateHistory(1) keeps Failed (never Running!).
fake.DeliveryResult = ClipboardWrite.Changed;
fake.OnDeliver = null;
fake.Input = new CapturedQuestion(new Question("boom"), 123, fakeClipSeq);
fake.ThrowOnAnswer = new AnswerUnavailableException("simulated error");
try
{
	await workflow.RunAsync(binding, _ => { }, default);
	throw new Exception("Expected exception");
}
catch (AnswerUnavailableException) { }
fake.ThrowOnAnswer = null;
if (workflow.View.Phase != AnswerPhase.Failed || workflow.IsRunning)
	throw new Exception("Failed run did not write terminal Failed state");
workflow.NavigateHistory(-1);
workflow.NavigateHistory(1);
if (workflow.View.Phase != AnswerPhase.Failed || workflow.IsRunning)
	throw new Exception($"History navigation resurrected Running state: {workflow.View.Phase}");

// H14: Retrying a Complete record preserves the original answer even if the retry fails.
fake.DeliveryResult = ClipboardWrite.Changed;
fake.OnDeliver = null;
fake.Response = "original-complete";
fake.Input = new CapturedQuestion(new Question("complete-item"), 123, fakeClipSeq);
await workflow.RunAsync(binding, _ => { }, default);
if (workflow.View.Phase != AnswerPhase.Complete || workflow.View.Text != "original-complete")
	throw new Exception("Setup for Complete retry test failed");
fake.ThrowOnAnswer = new AnswerUnavailableException("retry failed");
try
{
	await workflow.RerunCurrentAsync(_ => { }, default);
	throw new Exception("Expected retry failure");
}
catch (AnswerUnavailableException) { }
fake.ThrowOnAnswer = null;
if (workflow.View.Phase != AnswerPhase.Failed)
	throw new Exception("Retry failure did not mark new record as Failed");
workflow.NavigateHistory(-1);
if (workflow.View.Phase != AnswerPhase.Complete || workflow.View.Text != "original-complete")
	throw new Exception("Retrying a Complete record overwrote the previous answer!");
workflow.NavigateHistory(1);

// P1-2: Delayed delivery after Clear() must NOT pollute another record or write after removal.
var deliveryGate = new TaskCompletionSource<bool>();
var deliveryStarted = new TaskCompletionSource<bool>();
fake.Input = new CapturedQuestion(new Question("delayed-target"), 123, fakeClipSeq);
fake.AsyncDeliverHook = async token =>
{
	deliveryStarted.TrySetResult(true);
	await deliveryGate.Task.WaitAsync(token);
	return ClipboardWrite.Written;
};
var delayedTask = workflow.RunAsync(binding, _ => { }, default);
await deliveryStarted.Task;
workflow.Clear();
deliveryGate.TrySetResult(true);
await delayedTask;
fake.AsyncDeliverHook = null;
if (workflow.View.Question == "delayed-target" || workflow.View.Delivery == ClipboardWrite.Written)
	throw new Exception("Cleared record polluted view after delayed delivery");

workflow.ClearAll();
if (workflow.View != new AnswerView()) throw new Exception("ClearAll failed");

// Empty hints bound to live shortcuts.
workflow.ScreenshotShortcut = "Ctrl+S";
if (workflow.EmptyHint("Ctrl+L") != "选中文字按 Ctrl + L，或按 Ctrl + S 框选即答"
	|| workflow.EmptyHint(null) != "暂无回答，请先设置答题快捷键")
	throw new Exception("Incorrect question hints");

// P0-3: Cross-target rerun safety & origin tracking.
var localProvider = new NamedProvider(false, "本机", "", "4B");
var onlineA = new NamedProvider(true, "a.example.com", "https://a.example.com", "model-a");
var onlineB = new NamedProvider(true, "b.example.com", "https://b.example.com", "model-b");
var crossWf = new AnswerWorkflow(fake, localProvider, fake, () => fakeClipSeq);
fake.Input = new CapturedQuestion(new Question("secret-shot", new byte[] { 1, 2, 3, 4 }, "image/png"), 1, fakeClipSeq);
await crossWf.RunAsync(binding, _ => { }, default);
if (crossWf.View.Origin?.ModelName != "4B") throw new Exception("Origin did not record local model");

crossWf.Switch(fake, onlineA);
if (!crossWf.RequiresCrossTargetConfirmation(out var fromD, out var toD, out bool hasImg)
	|| fromD?.ModelName != "4B" || toD.Endpoint != "https://a.example.com" || !hasImg)
	throw new Exception("Cross-target confirmation was not required for local -> online");
await crossWf.RerunCurrentAsync(_ => { }, default, allowCrossTarget: false);
if (onlineA.Calls != 0) throw new Exception("Unconfirmed cross-target rerun leaked request!");
await crossWf.RerunCurrentAsync(_ => { }, default, allowCrossTarget: true);
if (onlineA.Calls != 1 || crossWf.View.Origin?.Endpoint != "https://a.example.com" || crossWf.View.Origin?.ModelName != "model-a")
	throw new Exception("Confirmed cross-target rerun failed or did not update origin");

crossWf.Switch(fake, onlineB);
if (!crossWf.RequiresCrossTargetConfirmation(out _, out _, out _))
	throw new Exception("Cross-service online A -> online B did not require confirmation");
await crossWf.RerunCurrentAsync(_ => { }, default, allowCrossTarget: false);
if (onlineB.Calls != 0) throw new Exception("Unconfirmed online A -> B rerun leaked request!");

// P2-2: Screenshot history byte cap & ClearScreenshots.
var bigImage = new byte[AnswerWorkflow.MaxImageBytes + 1];
fake.Input = new CapturedQuestion(new Question("too-big", bigImage, "image/png"), 1, fakeClipSeq);
await crossWf.RunAsync(binding, _ => { }, default);
if (crossWf.View.Phase != AnswerPhase.Failed || crossWf.View.Text != "截图过大，请缩小选区。")
	throw new Exception("Oversized image should be rejected before entering history");

var chunk24M = new byte[24 * 1024 * 1024];
chunk24M[0] = 0x89;
var shotWf = new AnswerWorkflow(fake, localProvider, fake, () => fakeClipSeq);
for (int i = 0; i < 3; i++)
{
	fake.Input = new CapturedQuestion(new Question($"img-{i}", chunk24M, "image/png"), 1, fakeClipSeq);
	await shotWf.RunAsync(binding, _ => { }, default);
}
if (shotWf.View.HistoryImageCount > 2)
	throw new Exception($"Expected image eviction under 64 MiB cap, got {shotWf.View.HistoryImageCount} images");
shotWf.ClearScreenshots();
if (shotWf.View.HistoryImageCount != 0)
	throw new Exception("ClearScreenshots failed to clear stored image buffers");

// Streaming replace & cancellation.
using var stream = new StreamFixture();
var live = new AnswerWorkflow(fake, stream, fake, () => fakeClipSeq);
var updates = new List<string>();
live.Changed += () => { if (live.View.Streaming && live.View.Text.Length > 0) updates.Add(live.View.Text); };
await live.RunAsync(binding, _ => { }, default);
if (!updates.Contains("ans") || !updates.Contains("ANSWER") || live.View.Text != "ANSWER"
	|| live.Mode != "在线 · DeepSeek")
	throw new Exception("Stream replace failed");

foreach (var end in new[] { GenerationEndReason.LengthLimitUnknown, GenerationEndReason.Repetition,
	GenerationEndReason.Stalled, GenerationEndReason.TimedOut, GenerationEndReason.TransportInterrupted })
{
	var before = fake.Writes;
	var interrupted = new AnswerWorkflow(fake, new StreamFixture(end), fake, () => 101) { PublishLiveText = false };
	await interrupted.RunAsync(binding, _ => { }, default);
	if (interrupted.View is not { Phase: AnswerPhase.Partial, Text: "ans", CanRetry: true } ||
		interrupted.View.EndReason != end || fake.Writes != before) throw new Exception("Partial answer lost or auto-copied");
	interrupted.MarkManualCopy(interrupted.View.RequestId);
	if (!interrupted.View.IsClipboardCurrent) throw new Exception("Partial manual copy failed");
	await interrupted.RerunCurrentAsync(_ => { }, default);
	interrupted.NavigateHistory(-1);
	if (interrupted.View.Phase != AnswerPhase.Partial || interrupted.View.HistoryCount != 2 || fake.Writes != before)
		throw new Exception("Partial overwritten on retry");
}
using (var deadline = new CancellationTokenSource())
{
	GenerationMonitor.Deadline.Value = deadline.Token;
	try
	{
		var timed = new AnswerWorkflow(fake, new StreamFixture(), fake);
		timed.Changed += () => { if (timed.View.Streaming && timed.View.Text == "ans") deadline.Cancel(); };
		int writes = fake.Writes;
		await timed.RunAsync(binding, _ => { }, deadline.Token);
		if (timed.View is not { Text: "ans", Phase: AnswerPhase.Partial, EndReason: GenerationEndReason.TimedOut } || fake.Writes != writes)
			throw new Exception("Actual deadline did not preserve the partial response");
	}
	finally { GenerationMonitor.Deadline.Value = default; }
}
var cleared = new AnswerWorkflow(fake, new StreamFixture(), fake);
cleared.Changed += () => { if (cleared.View.Streaming && cleared.View.Text == "ans") cleared.ClearAll(); };
await cleared.RunAsync(binding, _ => { }, default);
if (cleared.View != new AnswerView()) throw new Exception("Late stream repopulated cleared history");
fake.AsyncDeliverHook = _ => throw new IOException("offline clipboard");
await live.RunAsync(binding, _ => { }, default);
fake.AsyncDeliverHook = null;
if (live.View is not { Text: "ANSWER", Phase: AnswerPhase.Complete, Delivery: ClipboardWrite.Busy })
	throw new Exception("Delivery failure lost the completed generation");
using var stop = new CancellationTokenSource();
fake.OnAnswer = stop.Cancel;
try
{
	await workflow.RunAsync(binding, _ => { }, stop.Token);
	throw new Exception("Cancellation was ignored");
}
catch (OperationCanceledException) when (stop.IsCancellationRequested) { }

// 5. Streaming allocation benchmark (1,024 / 2,048 / 4,096 / 8,192 chars).
foreach (int total in new[] { 1024, 2048, 4096, 8192 })
{
	var benchHidden = new AnswerWorkflow(fake, new BenchStreamProvider(total), fake, () => fakeClipSeq)
	{
		PublishLiveText = false
	};
	int hiddenChanges = 0;
	benchHidden.Changed += () => hiddenChanges++;
	fake.Input = new CapturedQuestion(new Question("bench"), 1, fakeClipSeq);
	long beforeH = GC.GetTotalAllocatedBytes(precise: true);
	await benchHidden.RunAsync(binding, _ => { }, default);
	long hiddenBytes = GC.GetTotalAllocatedBytes(precise: true) - beforeH;
	if (benchHidden.View.Text.Length != total)
		throw new Exception($"Bench hidden final length mismatch: {benchHidden.View.Text.Length}");

	var benchVisible = new AnswerWorkflow(fake, new BenchStreamProvider(total), fake, () => fakeClipSeq)
	{
		PublishLiveText = true,
		StreamFlushInterval = TimeSpan.FromMilliseconds(40)
	};
	int visibleChanges = 0;
	benchVisible.Changed += () => visibleChanges++;
	long beforeV = GC.GetTotalAllocatedBytes(precise: true);
	await benchVisible.RunAsync(binding, _ => { }, default);
	long visibleBytes = GC.GetTotalAllocatedBytes(precise: true) - beforeV;
	if (benchVisible.View.Text.Length != total)
		throw new Exception($"Bench visible final length mismatch: {benchVisible.View.Text.Length}");
	Console.WriteLine($"Stream bench {total} chars: hidden={hiddenBytes / 1024.0:F1} KiB ({hiddenChanges} events), visible={visibleBytes / 1024.0:F1} KiB ({visibleChanges} events)");
	if (total == 8192 && visibleBytes > 4 * 1024 * 1024)
		throw new Exception($"Visible 8192-char stream allocation too high: {visibleBytes / (1024.0 * 1024.0):F2} MiB");
}

// 6. Interruptible spring physics checks.
var smooth = new SpringValue(0, SpringSpec.Smooth);
smooth.SetTarget(1.0);
for (int i = 0; i < 120; i++) smooth.Step(1.0 / 60.0);
if (!smooth.IsSettled || Math.Abs(smooth.Value - 1.0) > 0.002)
	throw new Exception($"Smooth spring failed to settle: {smooth.Value}");

var bouncy = new SpringValue(0, SpringSpec.Bouncy);
bouncy.SetTarget(1.0);
double maxVal = 0;
for (int i = 0; i < 90; i++) maxVal = Math.Max(maxVal, bouncy.Step(1.0 / 60.0));
if (maxVal <= 1.01) throw new Exception($"Bouncy spring expected slight overshoot, got {maxVal}");

var interrupt = new SpringValue(0, SpringSpec.Snappy);
interrupt.SetTarget(1.0);
for (int i = 0; i < 5; i++) interrupt.Step(1.0 / 60.0);
double vBefore = interrupt.Velocity;
interrupt.SetTarget(0.0);
if (Math.Abs(interrupt.Velocity - vBefore) > 1e-6)
	throw new Exception("Spring interruption lost instantaneous velocity");

// 7. OCR cache key collision check, orphan cleanup, token budget trimming, LibraryIndexService rapid toggle.
string tempLib = Path.Combine(Path.GetTempPath(), "oa-lib-test-" + Guid.NewGuid().ToString("N"));
string tempRuntime = Path.Combine(Path.GetTempPath(), "oa-rt-test-" + Guid.NewGuid().ToString("N"));
try
{
	string subA = Path.Combine(tempLib, "a");
	string subB = Path.Combine(tempLib, "b");
	Directory.CreateDirectory(subA);
	Directory.CreateDirectory(subB);
	string pdfA = Path.Combine(subA, "same.pdf");
	string pdfB = Path.Combine(subB, "same.pdf");
	byte[] sameBytes = Encoding.UTF8.GetBytes("%PDF-1.4 same size test content 123456");
	File.WriteAllBytes(pdfA, sameBytes);
	File.WriteAllBytes(pdfB, sameBytes);
	var mtime = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
	File.SetLastWriteTimeUtc(pdfA, mtime);
	File.SetLastWriteTimeUtc(pdfB, mtime);

	string keyA = DocumentLibrary.ComputePdfCacheKey(tempLib, pdfA, sameBytes.Length);
	string keyB = DocumentLibrary.ComputePdfCacheKey(tempLib, pdfB, sameBytes.Length);
	if (keyA == keyB)
		throw new Exception("OCR cache keys collided for two subdirectories with identical filename/size/mtime!");

	// Orphan cache cleanup.
	string cacheDir = Directory.CreateDirectory(Path.Combine(tempRuntime, "library-cache")).FullName;
	string orphan = Path.Combine(cacheDir, "OBSOLETE.txt");
	File.WriteAllText(orphan, "stale ocr");
	var docLib = new DocumentLibrary(tempLib, tempRuntime);
	docLib.CleanupOrphanCache();
	if (File.Exists(orphan))
		throw new Exception("Orphan OCR cache file was not cleaned up!");

	// Token budget incremental trimming.
	var longRef = new List<(string Text, string Source)>
	{
		(string.Join("", Enumerable.Repeat("第一段参考资料说明计算机网络分层原理。", 40)), "doc-1"),
		(string.Join("", Enumerable.Repeat("第二段补充资料。", 30)), "doc-2")
	};
	var (fitted, fittedSrc) = LocalModel.FitReferenceToBudget(longRef, budgetTokens: 160);
	if (string.IsNullOrWhiteSpace(fitted) || fittedSrc != "doc-1" || LocalModel.EstimateTokens(fitted) > 165)
		throw new Exception($"Token budget trimming failed: len={fitted.Length}, src={fittedSrc}, est={LocalModel.EstimateTokens(fitted)}");

	// Rapid toggle on LibraryIndexService.
	using var svc = new LibraryIndexService(tempLib, tempRuntime);
	svc.SetEnabled(true);
	svc.SetEnabled(false);
	svc.SetEnabled(true);
	File.WriteAllText(Path.Combine(tempLib, "note.txt"), "分布式共识算法 Raft 领导者选举 日志复制 心跳机制");
	var waitStart = DateTime.UtcNow;
	while (DateTime.UtcNow - waitStart < TimeSpan.FromSeconds(5))
	{
		if (svc.Library.Find("Raft 领导者选举 日志复制") != null) break;
		await Task.Delay(100);
	}
	if (svc.Library.Find("Raft 领导者选举 日志复制") == null)
		throw new Exception("LibraryIndexService skipped restart after rapid disable -> enable toggle!");
}
finally
{
	if (Directory.Exists(tempLib)) Directory.Delete(tempLib, recursive: true);
	if (Directory.Exists(tempRuntime)) Directory.Delete(tempRuntime, recursive: true);
}

// 8. AppLog sanitization.
string sanitized = AppLog.Sanitize("Error calling Bearer eyJhbGciOiJIUzI1NiJ9.abc with sk-1234567890abcdef");
if (sanitized.Contains("eyJhbGciOiJIUzI1NiJ9") || sanitized.Contains("sk-1234567890abcdef"))
	throw new Exception($"AppLog.Sanitize failed to redact secrets: {sanitized}");

// 9. Endpoint credentials, strict URL validation, verification, SSE completion tests.
await OnlineTests.Run();

// 10. Provider invariants and local data checks.
await AnswerTests.Run();
await SlotRecoveryTests.Run();
await AdaptiveTests.Run();
await PresentationTests.Run();
RunModelFreeSelfTests();

// 11. UI handoff pure logic: SideSubmenuBounds, DropdownBounds, AnswerTextFormatter, MergeDraft, ModelPicker.BuildOptions.
RunUiHandoffTests();

// 12. Auto-update system: version, mirror fallback, manifest/signature, zip verifier, state store, slow-speed switch, swap/rollback.
await UpdateTests.RunAsync();

// 13. Local model mirror manager: catalog, Range resume, slow-speed switch, cancel/resume, disk guard, lock-safe uninstall.
await ModelManagerTests.RunAsync();

// 14. Background incremental gzip log uploader.
await ExamTests.Run();
await AnswerTests.CheckFieldTestLog();
await LogUploadTests.RunAsync();

// Cache evidence invariants use the same Node implementation as the offline verifier.
// This entry never starts an engine or reads a benchmark campaign.
var tree = new DirectoryInfo(AppContext.BaseDirectory);
while (tree != null && !File.Exists(Path.Combine(tree.FullName, "tests", "Regression", "Regression.csproj")))
    tree = tree.Parent;
if (tree == null) throw new DirectoryNotFoundException("Regression worktree not found.");
var cacheBenchTest = Path.Combine(tree.FullName, "tools", "CacheBench.test.mjs");
if (File.Exists(cacheBenchTest))
{
    using var tests = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("node")
    {
        WorkingDirectory = tree.FullName,
        UseShellExecute = false,
        CreateNoWindow = true,
        ArgumentList = { "--test", "tools/CacheBench.test.mjs" }
    }) ?? throw new InvalidOperationException("Could not start cache evidence tests.");
    await tests.WaitForExitAsync();
    if (tests.ExitCode != 0) throw new Exception("Cache evidence tests failed.");
}

Console.WriteLine("ALL REGRESSION TESTS PASSED: placement, side/dropdown placement, hardware, chunking, workflow safety, cross-target rerun, image byte caps, streaming coalescing benchmark, spring physics, OCR cache keys, budget trimming, rapid index toggle, log redaction, endpoint credentials, strict URLs, SSE completion, code formatter, draft merge, model options, rich text, clipboard fidelity, recovery, local data checks, auto-update, and model manager.");

static void RunUiHandoffTests()
{
	// SideSubmenuBounds: right, left, same-frame fallback, negative monitor coordinates, multi-DPI clamping.
	foreach (var scale in new[] { 1d, 1.25, 1.5, 2d })
	{
		int gap = (int)Math.Round(8 * scale);
		int pad = (int)Math.Round(6 * scale);
		int topInset = (int)Math.Round(6 * scale);
		int popW = (int)Math.Round(240 * scale);
		int popH = (int)Math.Round(151 * scale);
		int parW = (int)Math.Round(240 * scale);
		int parH = (int)Math.Round(222 * scale);

		var area = new Rectangle(-1920, 0, 1920, 1040);

		// Right side fits
		var leftParent = new Rectangle(-1800, 300, parW, parH);
		var leftTrigger = new Rectangle(leftParent.Left, leftParent.Top + (int)Math.Round(80 * scale), parW, (int)Math.Round(32 * scale));
		var rightPlace = MenuPlacement.SideSubmenuBounds(area, leftParent, leftTrigger, new Size(popW, popH), gap, pad, topInset);
		if (rightPlace.Side != SubmenuSide.Right || !area.Contains(rightPlace.Bounds) || rightPlace.Bounds.Left != leftParent.Right + gap)
			throw new Exception($"Expected Right placement at scale {scale}, got {rightPlace}");

		// Right blocked -> Left side fits
		var rightParent = new Rectangle(area.Right - parW - pad, area.Bottom - parH - pad, parW, parH);
		var rightTrigger = new Rectangle(rightParent.Left, rightParent.Top + (int)Math.Round(80 * scale), parW, (int)Math.Round(32 * scale));
		var leftPlace = MenuPlacement.SideSubmenuBounds(area, rightParent, rightTrigger, new Size(popW, popH), gap, pad, topInset);
		if (leftPlace.Side != SubmenuSide.Left || !area.Contains(leftPlace.Bounds) || leftPlace.Bounds.Right != rightParent.Left - gap)
			throw new Exception($"Expected Left placement at scale {scale}, got {leftPlace}");

		// Narrow work area -> SameFrame fallback locked to parent bounds
		var narrowArea = new Rectangle(0, 0, parW + (int)Math.Round(100 * scale), 600);
		var narrowParent = new Rectangle((int)Math.Round(20 * scale), 100, parW, parH);
		var narrowTrigger = new Rectangle(narrowParent.Left, narrowParent.Top + 60, parW, 32);
		var fallback = MenuPlacement.SideSubmenuBounds(narrowArea, narrowParent, narrowTrigger, new Size(popW, popH), gap, pad, topInset);
		if (fallback.Side != SubmenuSide.SameFrame || fallback.Bounds != narrowParent)
			throw new Exception($"Expected SameFrame fallback at scale {scale}, got {fallback}");
	}

	// DropdownBounds: down preferred, up flip near bottom, horizontal clamp.
	var work = new Rectangle(0, 0, 1280, 720);
	var topTrig = new Rectangle(900, 100, 120, 28);
	var ddDown = MenuPlacement.DropdownBounds(work, topTrig, new Size(240, 151), 6, 8);
	if (ddDown.Direction != DropdownDirection.Down || ddDown.Bounds.Right != topTrig.Right || ddDown.Bounds.Top != topTrig.Bottom + 6)
		throw new Exception($"Expected Down dropdown, got {ddDown}");

	var botTrig = new Rectangle(100, 660, 120, 28);
	var ddUp = MenuPlacement.DropdownBounds(work, botTrig, new Size(240, 151), 6, 8);
	if (ddUp.Direction != DropdownDirection.Up || ddUp.Bounds.Left < work.Left + 8 || ddUp.Bounds.Bottom != botTrig.Top - 6)
		throw new Exception($"Expected Up dropdown clamped left, got {ddUp}");

	// AnswerTextFormatter: short objective answers.
	foreach (var ok in new[] { "A", "B", "AC", "A、C", "正确", "错误", "True", "False", "T", "F" })
		if (!AnswerTextFormatter.IsShortObjectiveAnswer(ok))
			throw new Exception($"Expected short objective answer for '{ok}'");
	foreach (var no in new[] { "42", "total", "TCP 协议", "B\n解析如下", "" })
		if (AnswerTextFormatter.IsShortObjectiveAnswer(no))
			throw new Exception($"Did not expect short objective answer for '{no}'");

	// AnswerTextFormatter: fenced, unfenced 7-line C function with prose, and negative "int 表示整型".
	string cFunc = "实现如下：\nint sum(int *a, int n) {\n    int total = 0;\n    for (int i = 0; i < n; i++) {\n        if (a[i] > 0) total += a[i];\n    }\n    return total;\n}\n复杂度为 O(n)。";
	var segs = AnswerTextFormatter.SegmentAnswerText(cFunc);
	if (segs.Count != 3 || segs[0].IsCode || !segs[1].IsCode || segs[2].IsCode || !segs[1].Text.StartsWith("int sum("))
		throw new Exception($"Unexpected unfenced code segmentation: {string.Join(" | ", segs.Select(s => $"{s.IsCode}:{s.Text.Length}"))}");

	var negSegs = AnswerTextFormatter.SegmentAnswerText("在 C 语言中，int 表示整型。");
	if (negSegs.Count != 1 || negSegs[0].IsCode)
		throw new Exception("Prose mentioning 'int' was falsely detected as code!");

	var fencedSegs = AnswerTextFormatter.SegmentAnswerText("示例：\n```c\nint x = 1;\n```\n结束");
	if (fencedSegs.Count != 3 || !fencedSegs[1].IsCode || fencedSegs[1].Text != "int x = 1;")
		throw new Exception("Fenced code segmentation failed.");

	// AppSettings.MergeDraft: concurrent non-conflicting & conflicting edits.
	var baseCfg = new AppSettings { OnlineMode = false, ActiveModel = AppSettings.DefaultModel, ShowInferenceDot = true };
	var externalTraySwitch = baseCfg with { ActiveModel = AppSettings.SmallModel };
	var userToggledDot = baseCfg with { ShowInferenceDot = false };
	var mergedOk = AppSettings.MergeDraft(baseCfg, externalTraySwitch, userToggledDot, out bool conflict1);
	if (conflict1 || mergedOk.ActiveModel != AppSettings.SmallModel || mergedOk.ShowInferenceDot)
		throw new Exception($"MergeDraft lost concurrent change: conflict={conflict1}, model={mergedOk.ActiveModel}, dot={mergedOk.ShowInferenceDot}");

	var userSwitchedOnline = baseCfg with { OnlineMode = true };
	_ = AppSettings.MergeDraft(baseCfg, externalTraySwitch, userSwitchedOnline, out bool conflict2);
	if (!conflict2)
		throw new Exception("MergeDraft failed to flag concurrent model conflict!");

	var sameBoth = AppSettings.MergeDraft(baseCfg, externalTraySwitch, baseCfg with { ActiveModel = AppSettings.SmallModel }, out bool conflict3);
	if (conflict3 || sameBoth.ActiveModel != AppSettings.SmallModel)
		throw new Exception("MergeDraft falsely flagged identical concurrent model change!");

	// ModelPicker.BuildOptions: 0 / 3 / 13 models, duplicate display names distinguished by file id.
	var dupCfg = new AppSettings
	{
		Models =
		[
			new("Same", "a.gguf", "A", 4096),
			new("Same", "b.gguf", "B", 4096)
		],
		ActiveModel = "b.gguf",
		OnlineMode = false
	};
	var dupOpts = ModelPicker.BuildOptions(dupCfg, enabled: true);
	if (dupOpts.Count != 3 || dupOpts[0].IsSelected || !dupOpts[1].IsSelected || dupOpts[0].Id == dupOpts[1].Id
		|| dupOpts[0].Name.StartsWith("本机") || dupOpts[0].SourceLabel != "本机" || dupOpts[2].SourceLabel != "在线")
		throw new Exception("ModelPicker.BuildOptions failed duplicate-name/source checks.");

	// P1·02: Popup height math includes border and Avalonia LayoutHelper rounding across all scales.
	foreach (double scale in new[] { 1.0, 1.25, 1.5, 2.0 })
	{
		double borderV = 2.0 * LayoutHelper.RoundLayoutValue(ModelMenuContent.CardBorderDip, scale);
		double padV = 2.0 * LayoutHelper.RoundLayoutValue(ModelMenuContent.PopupPaddingDip, scale);
		double ruleV = LayoutHelper.RoundLayoutValue(1.0, scale) + 2.0 * LayoutHelper.RoundLayoutValue(5.0, scale);
		double rowV = LayoutHelper.RoundLayoutValue(ModelMenuContent.RowHeightDip, scale);

		foreach (bool includeManage in new[] { false, true })
		{
			foreach (int count in new[] { 1, 3 })
			{
				double estH = ModelMenuContent.EstimateModelPanelHeight(count, includeManage, hasBackHeader: false, scale: scale, hasCardBorder: true);
				double cardH = Math.Round(estH * scale) / scale;
				double innerH = cardH - borderV - padV - (includeManage ? ruleV + rowV : 0.0);
				if (innerH + 0.001 < count * rowV)
					throw new Exception($"Popup inner height too small at scale {scale} count={count} manage={includeManage}: inner={innerH}, need={count * rowV}");
			}

			double est13 = ModelMenuContent.EstimateModelPanelHeight(13, includeManage, hasBackHeader: false, scale: scale, hasCardBorder: true);
			if (est13 > LayoutHelper.RoundLayoutValue(ModelMenuContent.PopupMaxHeightDip, scale) + 0.001)
				throw new Exception($"Popup 13-item height exceeded cap at scale {scale}: {est13}");
		}

		CommandMenuItem[] cmds =
		[
			new("重新回答"),
			new("移除此条"),
			new("", IsSeparator: true),
			new("清除全部历史")
		];
		double cmdH = ModelMenuContent.EstimateCommandPanelHeight(cmds, scale: scale, hasCardBorder: true);
		double cmdInner = Math.Round(cmdH * scale) / scale - borderV - padV;
		double cmdNeed = 3 * rowV + ruleV;
		if (cmdInner + 0.001 < cmdNeed)
			throw new Exception($"Command popup inner height too small at scale {scale}: inner={cmdInner}, need={cmdNeed}");
	}

	// P2·09: Loopback HTTP validation message explicitly names the toggle.
	if (AppSettings.TryNormalizeBaseUrl("http://127.0.0.1:8000/v1", false, out _, out string? loopbackErr)
		|| loopbackErr == null
		|| !loopbackErr.Contains("允许本机回环使用 HTTP", StringComparison.Ordinal)
		|| loopbackErr.Contains("下方确认项", StringComparison.Ordinal))
		throw new Exception($"Loopback HTTP error message mismatch: {loopbackErr}");

	// Rounded selection: visible on all surfaces without an opaque black or white stroke.
	(string Name, Func<int, int, SKColor> Bg)[] captureBgs =
	[
		("white", (_, _) => new SKColor(255, 255, 255)),
		("gray", (_, _) => new SKColor(128, 134, 144)),
		("dark", (_, _) => new SKColor(28, 28, 32)),
		("striped", (x, y) => ((x / 4 + y / 4) % 2 == 0) ? new SKColor(245, 245, 245) : new SKColor(20, 20, 20))
	];
	foreach (var (name, bgFn) in captureBgs)
	{
		using var bmp = new SKBitmap(120, 80);
		for (int y = 0; y < bmp.Height; y++)
		for (int x = 0; x < bmp.Width; x++)
			bmp.SetPixel(x, y, bgFn(x, y));

		using var orig = bmp.Copy();
		using (var canvas = new SKCanvas(bmp))
			RegionCaptureWindow.DrawSelectionOutline(canvas, new SKRect(20, 15, 100, 65));

		static double Lum(SKColor c) => 0.2126 * c.Red + 0.7152 * c.Green + 0.0722 * c.Blue;

		double topDiff = 0, botDiff = 0, leftDiff = 0, rightDiff = 0;
		for (int x = 22; x < 98; x++)
		{
			topDiff = Math.Max(topDiff, Math.Max(Math.Abs(Lum(bmp.GetPixel(x, 15)) - Lum(orig.GetPixel(x, 15))), Math.Abs(Lum(bmp.GetPixel(x, 16)) - Lum(orig.GetPixel(x, 16)))));
			botDiff = Math.Max(botDiff, Math.Max(Math.Abs(Lum(bmp.GetPixel(x, 64)) - Lum(orig.GetPixel(x, 64))), Math.Abs(Lum(bmp.GetPixel(x, 63)) - Lum(orig.GetPixel(x, 63)))));
		}
		for (int y = 17; y < 63; y++)
		{
			leftDiff = Math.Max(leftDiff, Math.Max(Math.Abs(Lum(bmp.GetPixel(20, y)) - Lum(orig.GetPixel(20, y))), Math.Abs(Lum(bmp.GetPixel(21, y)) - Lum(orig.GetPixel(21, y)))));
			rightDiff = Math.Max(rightDiff, Math.Max(Math.Abs(Lum(bmp.GetPixel(99, y)) - Lum(orig.GetPixel(99, y))), Math.Abs(Lum(bmp.GetPixel(98, y)) - Lum(orig.GetPixel(98, y)))));
		}
		foreach (double delta in new[] { topDiff, botDiff, leftDiff, rightDiff })
			if (delta is < 30 or > 85)
				throw new Exception($"Capture outline too faint or harsh on {name}: {delta:F1}");
		if (bmp.GetPixel(20, 15) != orig.GetPixel(20, 15) || bmp.GetPixel(60, 40) != orig.GetPixel(60, 40))
			throw new Exception($"Selection must preserve the rounded corner and crop interior on {name}.");
	}
}

static void RunModelFreeSelfTests()
{
	var fixture = Directory.CreateTempSubdirectory("oa-worktree-");
	try
	{
		Directory.CreateDirectory(Path.Combine(fixture.FullName, ".offlineanswer", "model"));
		string nested = Path.Combine(fixture.FullName, ".worktrees", "agent");
		Directory.CreateDirectory(Path.Combine(nested, "src"));
		File.WriteAllText(Path.Combine(nested, "src", "OfflineAnswer.csproj"), "");
		if (AnswerTests.FindRuntimeDirectory(Path.Combine(nested, "tests", "bin")) != Path.Combine(nested, ".offlineanswer"))
			throw new Exception("Regression discovered a model outside its worktree.");
	}
	finally { fixture.Delete(true); }

	// Hotkeys
	if (HotkeyBinding.Parse("Alt+Shift+F8") is not { Modifiers: 5, Key: 0x77 }
		|| HotkeyBinding.Parse("ctrl + Alt + b") is not { Modifiers: 3, Key: 'B' }
		|| HotkeyBinding.Parse("Ctrl + Alt + Shift + R") is not { Modifiers: 7, Key: 'R' }
		|| HotkeyBinding.Parse("Ctrl+Ctrl+B") is not null || HotkeyBinding.Parse("B") is not null)
		throw new Exception("Hotkey self-test failed.");

	// Course answer bank, network textbook, and algorithm knowledge (run against workspace .offlineanswer if present).
	string runtimeDir = AnswerTests.RuntimeDirectory;
	if (Directory.Exists(Path.Combine(runtimeDir, "knowledge")))
	{
		var bank = new CourseAnswerBank(runtimeDir);
		var original = """
			单选题：分析下列顺序搜索算法在最坏情况下的时间复杂度。
			int seqSearch(int a[], int n, int k) {
			    for (int i = 0; i < n; i++)
			        if (a[i] == k) return i;
			    return -1;
			}
			A. O(1)
			B. O(log n)
			C. O(n)
			D. O(n²)
			""";
		if (bank.Find(original) != "C"
			|| bank.Find(original.Replace("i++", "i *= 2", StringComparison.Ordinal)) is not null)
			throw new Exception("Course answer bank self-test failed.");

		var net = new NetworkTextbook(runtimeDir);
		if (!NetworkTextbook.IsNetworkQuestion("TCP 确认号和字节序号有什么关系？")
			|| !net.Find("TCP 确认号和字节序号有什么关系？", 2).Any(e => e.Page is >= 232 and <= 242))
			throw new Exception("Network textbook retrieval self-test failed.");
		foreach (int window in new[] { 20, 24 })
		{
			string query = $"TCP 慢启动，初始拥塞窗口 cwnd=1 MSS，慢启动门限 ssthresh=16 MSS。当 cwnd={window} MSS 时发生超时，经过 4 个 RTT 后窗口是多少？";
			if (net.Find(query, 1).FirstOrDefault() is not { Reviewed: true } note ||
				!note.Text.Contains("超时前") || !note.Text.Contains("门限") || note.Text.Contains("cwnd < 时"))
				throw new Exception("TCP calculation did not retrieve a complete rule.");
		}

		var algo = new AlgorithmKnowledge(runtimeDir);
		if (algo.Find("志愿者最多一人领一件装备，装备尺寸至少达到门槛，最多满足多少人？").FirstOrDefault()?.Id != "greedy-matching")
			throw new Exception("Algorithm knowledge retrieval self-test failed.");
	}
}

sealed class Fixture : IQuestionSource, IAnswerProvider, IAnswerDestination
{
	public CapturedQuestion? Input;
	public Question? LastQuestion;
	public int Calls, Writes;
	public string Response = "answer";
	public string? Delivered;
	public Action? OnAnswer;
	public Exception? ThrowOnAnswer;
	public Action? OnDeliver;
	public Func<CancellationToken, Task<ClipboardWrite>>? AsyncDeliverHook;
	public ClipboardWrite DeliveryResult = ClipboardWrite.Changed;
	public uint? LastDeliveredClipVersion;

	public Task<CapturedQuestion?> CaptureAsync(HotkeyBinding binding, CancellationToken token) => Task.FromResult(Input);
	public Task PrepareAsync(CancellationToken token) => Task.CompletedTask;
	public Task<string> AnswerAsync(Question question, CancellationToken token)
	{
		if (ThrowOnAnswer != null) throw ThrowOnAnswer;
		LastQuestion = question;
		Calls++;
		OnAnswer?.Invoke();
		return Task.FromResult(Response);
	}
	public async Task<ClipboardWrite> DeliverAsync(CapturedQuestion question, string answer, TimeSpan elapsed, CancellationToken token)
	{
		Writes++;
		Delivered = answer;
		LastDeliveredClipVersion = question.ClipboardVersion;
		if (AsyncDeliverHook != null)
			return await AsyncDeliverHook(token);
		OnDeliver?.Invoke();
		return DeliveryResult;
	}
	public void Dispose() { }
}

sealed class NamedProvider(bool isOnline, string service, string endpoint, string model) : IAnswerProvider
{
	public int Calls;
	public string? OnlineService => isOnline ? service : null;
	public ProviderDescriptor Descriptor => new(isOnline, service, endpoint, model);
	public Task PrepareAsync(CancellationToken token) => Task.CompletedTask;
	public Task<string> AnswerAsync(Question question, CancellationToken token)
	{
		Calls++;
		return Task.FromResult($"from-{model}");
	}
	public void Dispose() { }
}

sealed class StreamFixture(GenerationEndReason? interrupted = null) : IStreamingAnswerProvider
{
	public string OnlineService => "DeepSeek";
	public Task PrepareAsync(CancellationToken token) => Task.CompletedTask;
	public Task<string> AnswerAsync(Question question, CancellationToken token) => throw new Exception("Duplicate call");
	public async IAsyncEnumerable<AnswerChunk> StreamAsync(Question question,
		[System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token)
	{
		yield return new AnswerChunk(Delta: "ans", Stage: "生成中");
		await Task.Yield();
		token.ThrowIfCancellationRequested();
		if (interrupted.HasValue) throw new GenerationInterrupted(interrupted.Value);
		yield return new AnswerChunk(Delta: "wer");
		yield return new AnswerChunk(ReplaceText: "ANSWER");
	}
	public void Dispose() { }
}

sealed class BenchStreamProvider(int count) : IStreamingAnswerProvider
{
	public Task PrepareAsync(CancellationToken token) => Task.CompletedTask;
	public Task<string> AnswerAsync(Question question, CancellationToken token) => throw new Exception("Duplicate call");
	public async IAsyncEnumerable<AnswerChunk> StreamAsync(Question question,
		[System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token)
	{
		for (int i = 0; i < count; i++)
		{
			token.ThrowIfCancellationRequested();
			yield return new AnswerChunk(Delta: "答");
		}
		await Task.CompletedTask;
	}
	public void Dispose() { }
}
