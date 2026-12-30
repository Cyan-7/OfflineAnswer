using System.Diagnostics;
using System.Text;

namespace OfflineAnswer;

// Image data can be supplied by a region capture source, with or without OCR text.
internal sealed record Question(string Text, ReadOnlyMemory<byte> Image = default, string? MediaType = null);
internal sealed record CapturedQuestion(Question Content, nint Window, uint ClipboardVersion);

internal sealed record ProviderDescriptor(bool IsOnline, string ServiceName, string Endpoint, string ModelName)
{
	internal string ShortLabel => IsOnline ? $"在线 · {ModelName}" : $"本机 · {ModelName}";
	internal string FullLabel => IsOnline ? $"在线 · {ServiceName} / {ModelName}" : $"本机 · {ModelName}";
}

internal interface IQuestionSource
{
	Task<CapturedQuestion?> CaptureAsync(HotkeyBinding answerBinding, CancellationToken token);
}

internal class AnswerUnavailableException(string message) : Exception(message);

internal sealed record AnswerChunk(
	string? Delta = null,
	string? ReplaceText = null,
	string? Stage = null,
	string? ReferenceSource = null);

internal interface IAnswerProvider : IDisposable
{
	string? OnlineService => null;
	ProviderDescriptor Descriptor => OnlineService is { } service
		? new(true, service, $"https://{service}", service)
		: new(false, "本机", "", "本机");
	Task PrepareAsync(CancellationToken token);
	Task<string> AnswerAsync(Question question, CancellationToken token);
}

// Streams contain public answer text only, never model diagnostics.
internal interface IStreamingAnswerProvider : IAnswerProvider
{
	IAsyncEnumerable<AnswerChunk> StreamAsync(Question question, CancellationToken token);
}

internal interface IAnswerDestination
{
	Task<ClipboardWrite> DeliverAsync(CapturedQuestion question, string answer, TimeSpan generationTime, CancellationToken token);
}

internal enum AnswerPhase { Idle, Running, Complete, Partial, Failed }

internal sealed record AnswerView(
	AnswerPhase Phase = AnswerPhase.Idle,
	string Question = "",
	string Text = "",
	ClipboardWrite? Delivery = null,
	bool Streaming = false,
	string Stage = "",
	string? ReferenceSource = null,
	bool CanRetry = false,
	bool CanRecapture = false,
	bool HasImage = false,
	Guid? RequestId = null,
	ProviderDescriptor? Origin = null,
	bool IsClipboardCurrent = false,
	bool DeliveryPending = false,
	int HistoryIndex = -1,
	int HistoryCount = 0,
	int HistoryImageCount = 0,
	AnswerPresentation? Presentation = null,
	GenerationEndReason? EndReason = null)
{
	internal string CopyAnswer => Presentation?.Plain ?? Text;
}

internal sealed class AnswerWorkflow(
	IQuestionSource source,
	IAnswerProvider provider,
	IAnswerDestination destination,
	Func<uint>? readClipboardVersion = null)
{
	internal const int MaxHistory = 20;
	internal const int MaxImageBytes = 32 * 1024 * 1024;
	internal const long MaxHistoryImageBytes = 64L * 1024 * 1024;

	private sealed class AnswerRecord
	{
		internal RequestAccounting? Accounting;
		internal required Guid RequestId { get; init; }
		internal required CapturedQuestion Captured { get; set; }
		internal byte[]? ImageCopy { get; set; }
		internal bool HasImage { get; init; }
		internal required ProviderDescriptor Origin { get; set; }
		internal required string Text { get; set; }
		internal GenerationEndReason? EndReason { get; set; }
		internal AnswerPresentation? Presentation { get; set; }
		internal ClipboardWrite? Delivery { get; set; }
		internal uint? DeliveredClipboardVersion { get; set; }
		internal bool DeliveryPending { get; set; }
		internal string? ReferenceSource { get; set; }
		internal AnswerPhase Phase { get; set; }
		internal bool Removed { get; set; }
		internal CancellationTokenSource? DeliveryCts { get; set; }

		internal void ZeroImage()
		{
			if (ImageCopy != null)
			{
				Array.Clear(ImageCopy);
				ImageCopy = null;
			}
			Captured = Captured with { Content = Captured.Content with { Image = ReadOnlyMemory<byte>.Empty } };
		}
	}

	private readonly Func<uint> getClipboardVersion = readClipboardVersion ?? NativeMethods.GetClipboardSequenceNumber;
	private readonly List<AnswerRecord> history = [];
	private int historyIndex = -1;
	private CancellationTokenSource? activeRun;
	private AnswerRecord? activeRecord;
	private AnswerRecord? lastWrittenRecord;
	private bool showingTransientFailure;

	private StringBuilder? liveBuffer;
	private string liveStage = "";
	private string? liveReference;

	public AnswerView View { get; private set; } = new();

	internal void ConfirmPresentation(AnswerView view)
	{
		if (view.Phase is AnswerPhase.Running or AnswerPhase.Complete or AnswerPhase.Partial &&
			view.Text.Length > 0 && ReferenceEquals(view, View))
			history.Find(r => r.RequestId == view.RequestId)?.Accounting?.Presented(view.Text.Length);
	}
	public ProviderDescriptor CurrentProvider => provider.Descriptor;
	public string Mode => provider.OnlineService is { } service ? $"在线 · {service}" : "本机";
	public bool IsRunning => activeRun != null;

	internal string? AnswerShortcut { get; set; }
	internal string? FieldTestRoot { get; init; }
	internal string? ScreenshotShortcut { get; set; }
	internal string? AnswerOrigin => showingTransientFailure ? null
		: (historyIndex >= 0 && historyIndex < history.Count ? history[historyIndex].Origin.FullLabel : null);

	internal TimeSpan StreamFlushInterval { get; set; } = TimeSpan.FromMilliseconds(40);
	internal bool PublishLiveText { get; set; } = true;

	public event Action? Changed;

	internal void Switch(IQuestionSource nextSource, IAnswerProvider nextProvider)
	{
		source = nextSource;
		provider = nextProvider;
		Changed?.Invoke();
	}

	public string EmptyHint(string? shortcut)
	{
		if (string.IsNullOrWhiteSpace(shortcut)) return "暂无回答，请先设置答题快捷键";
		var keys = shortcut.Replace("+", " + ");
		if (ScreenshotShortcut == null)
			return $"选中题目后按 {keys}";
		string capture = $"按 {ScreenshotShortcut.Replace("+", " + ")} 框选";
		return $"选中文字按 {keys}，或{capture}即答";
	}

	private void Publish(AnswerView view)
	{
		View = view;
		Changed?.Invoke();
	}

	private int CountHistoryImages()
	{
		int count = 0;
		foreach (var item in history)
			if (item.ImageCopy != null) count++;
		return count;
	}

	private long TotalHistoryImageBytes()
	{
		long total = 0;
		foreach (var item in history)
			if (item.ImageCopy != null) total += item.ImageCopy.Length;
		return total;
	}

	private void EvictOldImagesIfNeeded(long incomingBytes)
	{
		long total = TotalHistoryImageBytes();
		foreach (var record in history)
		{
			if (total + incomingBytes <= MaxHistoryImageBytes) break;
			if (record.ImageCopy != null)
			{
				total -= record.ImageCopy.Length;
				record.ZeroImage();
			}
		}
	}

	internal void FlushLiveView()
	{
		if (!IsRunning || activeRecord is not { } record || liveBuffer == null) return;
		Publish(new(
			Phase: AnswerPhase.Running,
			Question: record.Captured.Content.Text,
			Text: liveBuffer.ToString(),
			Delivery: null,
			Streaming: true,
			Stage: liveStage,
			ReferenceSource: liveReference,
			CanRetry: false,
			CanRecapture: false,
			HasImage: record.HasImage,
			RequestId: record.RequestId,
			Origin: record.Origin,
			HistoryIndex: historyIndex,
			HistoryCount: history.Count,
			HistoryImageCount: CountHistoryImages()));
	}

	public void CancelCurrent() => activeRun?.Cancel();

	public void Clear()
	{
		if (showingTransientFailure)
		{
			showingTransientFailure = false;
			if (historyIndex >= 0 && historyIndex < history.Count)
				PublishRecord(history[historyIndex]);
			else
				Publish(new());
			return;
		}
		if (historyIndex >= 0 && historyIndex < history.Count)
		{
			var removed = history[historyIndex];
			removed.Removed = true;
			removed.DeliveryCts?.Cancel();
			removed.ZeroImage();
			if (ReferenceEquals(lastWrittenRecord, removed)) lastWrittenRecord = null;
			if (ReferenceEquals(activeRecord, removed))
			{
				activeRecord = null;
				activeRun?.Cancel();
			}
			history.RemoveAt(historyIndex);
			historyIndex = Math.Min(historyIndex, history.Count - 1);
		}
		if (historyIndex >= 0)
			PublishRecord(history[historyIndex]);
		else
			Publish(new());
	}

	public void ClearAll()
	{
		showingTransientFailure = false;
		foreach (var record in history)
		{
			record.Removed = true;
			record.DeliveryCts?.Cancel();
			record.ZeroImage();
		}
		if (activeRecord != null) activeRun?.Cancel();
		history.Clear();
		historyIndex = -1;
		activeRecord = null;
		lastWrittenRecord = null;
		Publish(new());
	}

	public void ClearScreenshots()
	{
		foreach (var record in history)
			record.ZeroImage();
		if (showingTransientFailure)
			Publish(View with { HistoryImageCount = 0 });
		else if (historyIndex >= 0 && historyIndex < history.Count)
			PublishRecord(history[historyIndex]);
		else
			Publish(new());
	}

	public void NavigateHistory(int delta)
	{
		if (IsRunning || history.Count == 0) return;
		if (showingTransientFailure)
		{
			showingTransientFailure = false;
			historyIndex = Math.Clamp(historyIndex, 0, history.Count - 1);
			PublishRecord(history[historyIndex]);
			return;
		}
		int next = Math.Clamp(historyIndex + delta, 0, history.Count - 1);
		if (next == historyIndex) return;
		historyIndex = next;
		PublishRecord(history[historyIndex]);
	}

	internal bool RequiresCrossTargetConfirmation(out ProviderDescriptor? from, out ProviderDescriptor to, out bool hasImage)
	{
		to = provider.Descriptor;
		from = null;
		hasImage = false;
		if (showingTransientFailure || historyIndex < 0 || historyIndex >= history.Count)
			return false;
		var record = history[historyIndex];
		from = record.Origin;
		hasImage = record.HasImage;
		return to.IsOnline
			&& (!record.Origin.IsOnline
				|| !string.Equals(record.Origin.Endpoint, to.Endpoint, StringComparison.OrdinalIgnoreCase));
	}

	internal void MarkManualCopy(Guid? requestId)
	{
		if (showingTransientFailure || historyIndex < 0 || historyIndex >= history.Count) return;
		var record = history[historyIndex];
		if (requestId.HasValue && record.RequestId != requestId.Value) return;
		record.Delivery = ClipboardWrite.Written;
		record.DeliveredClipboardVersion = getClipboardVersion();
		record.DeliveryPending = false;
		lastWrittenRecord = record;
		PublishRecord(record);
	}

	private void PublishRecord(AnswerRecord record)
	{
		// Defensive guard: never display Running when no active execution exists.
		AnswerPhase phase = record.Phase;
		if (phase == AnswerPhase.Running && !IsRunning)
			phase = AnswerPhase.Failed;

		bool isCurrent = record.Delivery == ClipboardWrite.Written
			&& record.DeliveredClipboardVersion is { } v
			&& v == getClipboardVersion()
			&& ReferenceEquals(record, lastWrittenRecord);

		int idx = history.IndexOf(record);
		Publish(new(
			Phase: phase,
			Question: record.Captured.Content.Text,
			Text: record.Text,
			Presentation: phase is AnswerPhase.Complete or AnswerPhase.Partial ? record.Presentation : null,
			EndReason: record.EndReason,
			Delivery: record.Delivery,
			Streaming: false,
			Stage: phase == AnswerPhase.Running ? liveStage : "",
			ReferenceSource: record.ReferenceSource,
			CanRetry: phase is AnswerPhase.Complete or AnswerPhase.Partial or AnswerPhase.Failed && (!record.HasImage || record.ImageCopy != null),
			CanRecapture: phase == AnswerPhase.Failed && record.HasImage && record.ImageCopy == null,
			HasImage: record.HasImage,
			RequestId: record.RequestId,
			Origin: record.Origin,
			IsClipboardCurrent: isCurrent,
			DeliveryPending: record.DeliveryPending,
			HistoryIndex: idx,
			HistoryCount: history.Count,
			HistoryImageCount: CountHistoryImages()));
	}

	public void Fail(string message)
	{
		if (activeRecord is { Removed: false } active)
		{
			active.Phase = AnswerPhase.Failed;
			active.Text = message;
			active.Delivery = null;
			active.DeliveryPending = false;
			active.ReferenceSource = null;
			active.DeliveredClipboardVersion = null;
			if (!showingTransientFailure && historyIndex >= 0 && historyIndex < history.Count && ReferenceEquals(history[historyIndex], active))
				PublishRecord(active);
			return;
		}
		if (View.Phase == AnswerPhase.Complete && !showingTransientFailure)
		{
			if (historyIndex >= 0 && historyIndex < history.Count)
			{
				var record = history[historyIndex];
				record.Delivery = ClipboardWrite.Busy;
				record.DeliveryPending = false;
				PublishRecord(record);
			}
			return;
		}
		showingTransientFailure = true;
		Publish(new(
			Phase: AnswerPhase.Failed,
			Text: message,
			Streaming: false,
			Stage: "",
			CanRetry: false,
			CanRecapture: true,
			HistoryIndex: historyIndex,
			HistoryCount: history.Count,
			HistoryImageCount: CountHistoryImages()));
	}

	public async Task RunAsync(
		HotkeyBinding binding,
		Action<nint> onCaptured,
		CancellationToken token,
		IQuestionSource? directSource = null)
	{
		Guid requestId = Guid.NewGuid();
		using var request = new RequestAccounting();
		var captureTime = Stopwatch.StartNew();
		var captureReason = GenerationEndReason.EmptyResponse;
		using var linked = CancellationTokenSource.CreateLinkedTokenSource(token);
		activeRun = linked;
		activeRecord = null;
		showingTransientFailure = false;
		try
		{
			var runToken = linked.Token;
			var elapsed = captureTime;
			Publish(new(
				Phase: AnswerPhase.Running,
				Stage: "读取中",
				RequestId: requestId,
				HistoryIndex: history.Count > 0 ? historyIndex : -1,
				HistoryCount: history.Count,
				HistoryImageCount: CountHistoryImages()));

			CapturedQuestion? captured;
			try
			{
				captured = await (directSource ?? source).CaptureAsync(binding, runToken);
			}
			catch (OperationCanceledException)
			{
				throw;
			}
			catch (Exception ex)
			{
				captureReason = GenerationInterrupted.Classify(ex);
				Fail(ex.Message);
				return;
			}

			if (captured is null)
			{
				Fail(directSource is null
					? "未获取到题目，请选中可复制的文字后重试。"
					: "未获取到截图，请重新框选题目。");
				return;
			}
			runToken.ThrowIfCancellationRequested();

			if (!captured.Content.Image.IsEmpty && captured.Content.Image.Length > MaxImageBytes)
			{
				Fail("截图过大，请缩小选区。");
				return;
			}

			onCaptured(captured.Window);

			var record = PushRecord(requestId, captured, provider.Descriptor);
			activeRecord = record;
			await ExecuteRecordAsync(record, record.Captured, elapsed, runToken, request: request);
		}
		catch (OperationCanceledException) when (activeRecord == null && linked.IsCancellationRequested && !token.IsCancellationRequested)
		{
			captureReason = GenerationMonitor.CancellationReason;
		}
		catch (OperationCanceledException)
		{
			captureReason = GenerationMonitor.CancellationReason;
			if (activeRecord is { Removed: false } current && current.Phase == AnswerPhase.Running)
			{
				current.Phase = AnswerPhase.Failed;
				current.EndReason = GenerationMonitor.CancellationReason;
				current.Text = GenerationInterrupted.MessageFor(current.EndReason.Value);
				current.Delivery = null;
				current.DeliveryPending = false;
				PublishRecord(current);
			}
			throw;
		}
		catch (Exception ex)
		{
			captureReason = GenerationInterrupted.Classify(ex);
			if (activeRecord is { Removed: false } current && current.Phase == AnswerPhase.Running)
			{
				current.Phase = AnswerPhase.Failed;
				current.EndReason = GenerationInterrupted.Classify(ex);
				current.Text = ex is AnswerUnavailableException ? ex.Message : "处理失败，请检查题目和模型后重试。";
				current.Delivery = null;
				current.DeliveryPending = false;
				PublishRecord(current);
			}
			throw;
		}
		finally
		{
			liveBuffer = null;
			liveStage = "";
			liveReference = null;
			activeRecord = null;
			if (ReferenceEquals(activeRun, linked)) activeRun = null;
			request.End(captureReason, false, 0, captureTime.ElapsedMilliseconds);
		}
	}

	public async Task RerunCurrentAsync(
		Action<nint> onCaptured,
		CancellationToken token,
		bool allowCrossTarget = false)
	{
		if (IsRunning || showingTransientFailure || historyIndex < 0 || historyIndex >= history.Count)
			return;
		if (RequiresCrossTargetConfirmation(out _, out _, out _) && !allowCrossTarget)
			return;

		var record = history[historyIndex];
		if (record.HasImage && record.ImageCopy == null)
		{
			record.Phase = AnswerPhase.Failed;
			record.Text = "该条记录的截图缓存已清理，请重新框选题目。";
			record.Delivery = null;
			record.DeliveryPending = false;
			PublishRecord(record);
			return;
		}

		// Capture a fresh clipboard sequence number at the start of the rerun.
		uint freshClipVersion = getClipboardVersion();
		var question = record.ImageCopy != null
			? record.Captured.Content with { Image = record.ImageCopy }
			: record.Captured.Content;
		var replay = record.Captured with { Content = question, ClipboardVersion = freshClipVersion };

		using var linked = CancellationTokenSource.CreateLinkedTokenSource(token);
		if (record.Phase is AnswerPhase.Partial or AnswerPhase.Complete)
		{
			// Keep the previous answer available even if its retry fails or is cancelled.
			record = PushRecord(Guid.NewGuid(), replay, provider.Descriptor);
			replay = record.Captured;
		}
		activeRun = linked;
		activeRecord = record;
		record.EndReason = null;
		record.Origin = provider.Descriptor;
		record.Delivery = null;
		record.DeliveredClipboardVersion = null;
		record.DeliveryPending = false;
		record.ReferenceSource = null;
		record.Phase = AnswerPhase.Running;

		try
		{
			var runToken = linked.Token;
			var elapsed = Stopwatch.StartNew();
			onCaptured(replay.Window);
			await ExecuteRecordAsync(record, replay, elapsed, runToken, rerun: true);
		}
		catch (OperationCanceledException) when (record.Removed) { }
		catch (OperationCanceledException)
		{
			if (!record.Removed && record.Phase == AnswerPhase.Running)
			{
				record.Phase = AnswerPhase.Failed;
				record.EndReason = GenerationMonitor.CancellationReason;
				record.Text = GenerationInterrupted.MessageFor(record.EndReason.Value);
				record.Delivery = null;
				record.DeliveryPending = false;
				PublishRecord(record);
			}
			throw;
		}
		catch (Exception ex)
		{
			if (!record.Removed && record.Phase == AnswerPhase.Running)
			{
				record.Phase = AnswerPhase.Failed;
				record.EndReason = GenerationInterrupted.Classify(ex);
				record.Text = ex is AnswerUnavailableException ? ex.Message : "重试失败，请检查题目和模型后重试。";
				record.Delivery = null;
				record.DeliveryPending = false;
				PublishRecord(record);
			}
			throw;
		}
		finally
		{
			liveBuffer = null;
			liveStage = "";
			liveReference = null;
			activeRecord = null;
			if (ReferenceEquals(activeRun, linked)) activeRun = null;
		}
	}

	private AnswerRecord PushRecord(Guid requestId, CapturedQuestion captured, ProviderDescriptor origin)
	{
		bool hasImage = !captured.Content.Image.IsEmpty;
		byte[]? copy = null;
		if (hasImage)
		{
			copy = captured.Content.Image.ToArray();
			EvictOldImagesIfNeeded(copy.Length);
		}
		var record = new AnswerRecord
		{
			RequestId = requestId,
			Captured = captured with { Content = captured.Content with { Image = copy ?? ReadOnlyMemory<byte>.Empty } },
			ImageCopy = copy,
			HasImage = hasImage,
			Origin = origin,
			Text = "",
			Phase = AnswerPhase.Running
		};
		history.Add(record);
		while (history.Count > MaxHistory)
		{
			var oldest = history[0];
			oldest.Removed = true;
			oldest.DeliveryCts?.Cancel();
			oldest.ZeroImage();
			if (ReferenceEquals(lastWrittenRecord, oldest)) lastWrittenRecord = null;
			history.RemoveAt(0);
		}
		historyIndex = history.Count - 1;
		return record;
	}

	private async Task ExecuteRecordAsync(AnswerRecord record, CapturedQuestion captured, Stopwatch elapsed, CancellationToken token, bool rerun = false,
		RequestAccounting? request = null)
	{
		using var rerunRequest = request == null ? new RequestAccounting() : null;
		var accounting = request ?? rerunRequest!;
		record.Accounting = accounting;
		using var test = FieldTestLog.Begin(FieldTestRoot);
		Exception? failure = null;
		try
		{
			await GenerateAndDeliverAsync(record, captured, elapsed, token);
		}
		catch (Exception error) when (error is not OutOfMemoryException && !record.Removed &&
			(error is not OperationCanceledException || GenerationMonitor.CancellationReason == GenerationEndReason.TimedOut) &&
			record.Phase == AnswerPhase.Running && liveBuffer is { Length: > 0 } &&
			!string.IsNullOrWhiteSpace(liveBuffer.ToString()))
		{
			// Do not reuse the cancelled generation token for saving a partial answer.
			record.EndReason = GenerationInterrupted.Classify(error);
			record.Text = liveBuffer.ToString();
			record.Presentation = AnswerPresentation.Create(record.Text, captured.Content.Text);
			record.Phase = AnswerPhase.Partial;
			record.ReferenceSource = liveReference;
			record.Delivery = null;
			record.DeliveryPending = false;
			if (historyIndex >= 0 && historyIndex < history.Count && history[historyIndex] == record)
				PublishRecord(record);
		}
		catch (Exception error)
		{
			failure = error;
			throw;
		}
		finally
		{
			var reason = failure == null ? record.EndReason : GenerationInterrupted.Classify(failure);
			accounting.End(reason ?? GenerationMonitor.CancellationReason, record.Phase == AnswerPhase.Partial,
				record.Phase == AnswerPhase.Complete ? record.Presentation!.Plain.Length : 0, elapsed.ElapsedMilliseconds);
			if (test != null && !record.Removed)
			{
				await test.SaveAsync(captured.Content, record.Origin, rerun, liveBuffer?.ToString() ?? "",
					record.Phase == AnswerPhase.Complete ? record.Presentation?.Plain : null,
					liveReference, record.Delivery, failure == null ? record.Phase : AnswerPhase.Failed,
					reason, failure?.GetType().Name, elapsed.ElapsedMilliseconds);
			}
		}
	}

	private async Task GenerateAndDeliverAsync(
		AnswerRecord record,
		CapturedQuestion captured,
		Stopwatch elapsed,
		CancellationToken token)
	{
		bool isStreaming = provider is IStreamingAnswerProvider;
		liveStage = "准备中";
		liveReference = null;
		liveBuffer = new StringBuilder();

		Publish(new(
			Phase: AnswerPhase.Running,
			Question: captured.Content.Text,
			Text: "",
			Delivery: null,
			Streaming: isStreaming,
			Stage: liveStage,
			ReferenceSource: null,
			CanRetry: false,
			CanRecapture: false,
			HasImage: record.HasImage,
			RequestId: record.RequestId,
			Origin: record.Origin,
			HistoryIndex: historyIndex,
			HistoryCount: history.Count,
			HistoryImageCount: CountHistoryImages()));

		string answer;
		if (provider is IStreamingAnswerProvider streaming)
		{
			var buffer = liveBuffer;
			var lastFlush = Stopwatch.StartNew();
			bool firstDeltaFlushed = false;

			await foreach (AnswerChunk chunk in streaming.StreamAsync(captured.Content, token).WithCancellation(token))
			{
				if (record.Removed) return;
				bool stageChanged = false;
				bool refChanged = false;
				bool replaced = false;
				bool appended = false;

				if (!string.IsNullOrEmpty(chunk.Stage) && chunk.Stage != liveStage)
				{
					liveStage = chunk.Stage;
					stageChanged = true;
				}
				if (chunk.ReferenceSource != null)
				{
					string? nextRef = chunk.ReferenceSource.Length == 0 ? null : chunk.ReferenceSource;
					if (nextRef != liveReference)
					{
						liveReference = nextRef;
						refChanged = true;
					}
				}
				if (chunk.ReplaceText != null)
				{
					buffer.Clear();
					buffer.Append(chunk.ReplaceText);
					replaced = true;
				}
				else if (!string.IsNullOrEmpty(chunk.Delta))
				{
					buffer.Append(chunk.Delta);
					appended = true;
				}

				bool shouldFlush = false;
				if (PublishLiveText)
				{
					shouldFlush = stageChanged
						|| refChanged
						|| replaced
						|| (appended && (!firstDeltaFlushed || lastFlush.Elapsed >= StreamFlushInterval));
				}
				else
				{
					// When window is hidden, avoid allocating full string snapshots on deltas.
					shouldFlush = stageChanged || refChanged;
				}

				if (shouldFlush)
				{
					if (PublishLiveText && (appended || replaced))
						firstDeltaFlushed = true;
					lastFlush.Restart();
					Publish(new(
						Phase: AnswerPhase.Running,
						Question: captured.Content.Text,
						Text: PublishLiveText ? buffer.ToString() : "",
						Delivery: null,
						Streaming: true,
						Stage: liveStage,
						ReferenceSource: liveReference,
						CanRetry: false,
						CanRecapture: false,
						HasImage: record.HasImage,
						RequestId: record.RequestId,
						Origin: record.Origin,
						HistoryIndex: historyIndex,
						HistoryCount: history.Count,
						HistoryImageCount: CountHistoryImages()));
				}
			}
			answer = buffer.ToString();
		}
		else
		{
			answer = await provider.AnswerAsync(captured.Content, token);
			liveBuffer.Append(answer);
		}

		token.ThrowIfCancellationRequested();
		if (string.IsNullOrWhiteSpace(answer))
			throw new AnswerUnavailableException("没有收到回答，请重试。");

		var presentation = await Task.Run(() => AnswerPresentation.Create(answer, captured.Content.Text), token);
		token.ThrowIfCancellationRequested();
		if (record.Removed) return;
		record.Presentation = presentation;
		record.Text = answer;
		record.Phase = AnswerPhase.Complete;
		record.EndReason = GenerationEndReason.Completed;
		record.ReferenceSource = liveReference;
		record.Delivery = null;
		record.DeliveryPending = !record.Removed;

		if (!record.Removed && !showingTransientFailure && historyIndex >= 0 && historyIndex < history.Count && ReferenceEquals(history[historyIndex], record))
			PublishRecord(record);

		if (record.Removed)
			return;

		using var deliveryCts = CancellationTokenSource.CreateLinkedTokenSource(token);
		record.DeliveryCts = deliveryCts;
		try
		{
			record.Accounting!.DeliveryStarted = true;
			ClipboardWrite result = await destination.DeliverAsync(captured, presentation.Plain, elapsed.Elapsed, deliveryCts.Token);
			record.Accounting.Delivery = result;
			if (record.Removed || deliveryCts.IsCancellationRequested)
				return;

			record.Delivery = result;
			record.DeliveryPending = false;
			if (result == ClipboardWrite.Written)
			{
				record.DeliveredClipboardVersion = getClipboardVersion();
				lastWrittenRecord = record;
			}
			if (!showingTransientFailure && historyIndex >= 0 && historyIndex < history.Count && ReferenceEquals(history[historyIndex], record))
				PublishRecord(record);
		}
		catch (Exception error) when (error is not OutOfMemoryException)
		{
			// A clipboard failure cannot turn a finished answer into a generation failure.
			if (!record.Removed)
			{
				AppLog.Failure("delivery_interrupted", error);
				record.DeliveryPending = false;
				record.Delivery = ClipboardWrite.Busy;
				if (historyIndex >= 0 && historyIndex < history.Count && history[historyIndex] == record) PublishRecord(record);
			}
		}
		finally
		{
			record.DeliveryPending = false;
			record.DeliveryCts = null;
		}
	}
}
