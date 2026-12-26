using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace OfflineAnswer;

internal sealed class LocalProvider(LocalModel model) : IStreamingAnswerProvider
{
	internal LocalModel Model => model;
	public ProviderDescriptor Descriptor => new(false, "本机", "", model.ActiveModelName);

	public async Task PrepareAsync(CancellationToken token)
	{
		model.StartLibraryIndex();
		await model.WaitUntilReadyAsync(token);
	}

	public Task<string> AnswerAsync(Question question, CancellationToken token) =>
		AnswerStream.CollectAsync(StreamAsync(question, token), token);

	public IAsyncEnumerable<AnswerChunk> StreamAsync(Question question, CancellationToken token) =>
		model.StreamAsync(question, token);

	public void Dispose() => model.Dispose();
}

internal sealed class SelectionSource(nint handle) : IQuestionSource
{
	public async Task<CapturedQuestion?> CaptureAsync(HotkeyBinding answerBinding, CancellationToken token)
	{
		var elapsed = Stopwatch.StartNew();
		nint foreground = NativeMethods.GetForegroundWindow();
		if (foreground == IntPtr.Zero)
		{
			return null;
		}
		while (NativeMethods.KeyIsDown(17) || NativeMethods.KeyIsDown(18) || NativeMethods.KeyIsDown(16) || NativeMethods.KeyIsDown(answerBinding.Key))
		{
			if (elapsed.Elapsed > TimeSpan.FromSeconds(2.0))
			{
				AppLog.Write("快捷键长按超过 2 秒，请松开后重试。");
				return null;
			}
			await Task.Delay(20, token);
		}
		if (NativeMethods.GetForegroundWindow() != foreground)
		{
			AppLog.Write("复制前切换了活动窗口，本次请求已结束。");
			return null;
		}
		uint beforeCopy = NativeMethods.GetClipboardSequenceNumber();
		NativeMethods.CopySelection();
		string question = string.Empty;
		uint selectionVersion = beforeCopy;
		Stopwatch copyTime = Stopwatch.StartNew();
		while (copyTime.Elapsed < TimeSpan.FromSeconds(2.0))
		{
			await Task.Delay(25, token);
			if (NativeMethods.GetForegroundWindow() != foreground)
			{
				AppLog.Write("复制期间切换了活动窗口，本次请求已结束。");
				return null;
			}
			if (NativeMethods.TryReadNewClipboardText(handle, beforeCopy, out question, out selectionVersion))
			{
				break;
			}
		}
		if (string.IsNullOrWhiteSpace(question))
		{
			AppLog.Write($"快捷键已触发，但 2 秒内未从当前应用复制到选中文字。请检查当前注册快捷键 {answerBinding.Label}，并确认已选中题目。");
			return null;
		}
		return new CapturedQuestion(new Question(question), foreground, selectionVersion);
	}
}

internal sealed class ClipboardDestination(nint handle) : IAnswerDestination
{
	public async Task<ClipboardWrite> DeliverAsync(CapturedQuestion question, string answer, TimeSpan generationTime, CancellationToken token)
	{
		Stopwatch writeTime = Stopwatch.StartNew();
		while (writeTime.Elapsed < TimeSpan.FromSeconds(2.0))
		{
			switch (NativeMethods.TryWriteClipboardText(handle, question.ClipboardVersion, answer))
			{
			case ClipboardWrite.Written:
				AppLog.Write($"答案已写入剪贴板。用时 {generationTime.TotalSeconds:F1} 秒。");
				return ClipboardWrite.Written;
			case ClipboardWrite.Changed:
				AppLog.Write("生成期间剪贴板发生变化，保留新的剪贴板内容。");
				return ClipboardWrite.Changed;
			default:
				await Task.Delay(25, token);
				break;
			}
		}
		AppLog.Write("剪贴板持续被占用，答案写入失败。");
		return ClipboardWrite.Busy;
	}
}
