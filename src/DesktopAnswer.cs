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
				AppLog.Event("hotkey_timeout");
				return null;
			}
			await Task.Delay(20, token);
		}
		if (NativeMethods.GetForegroundWindow() != foreground)
		{
			AppLog.Event("capture_focus_lost");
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
				AppLog.Event("copy_focus_lost");
				return null;
			}
			if (NativeMethods.TryReadNewClipboardText(handle, beforeCopy, out question, out selectionVersion))
			{
				break;
			}
		}
		if (string.IsNullOrWhiteSpace(question))
		{
			AppLog.Event("selection_timeout");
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
				return ClipboardWrite.Written;
			case ClipboardWrite.Changed:
				AppLog.Event("clipboard_changed");
				return ClipboardWrite.Changed;
			default:
				await Task.Delay(25, token);
				break;
			}
		}
		AppLog.Event("clipboard_busy");
		return ClipboardWrite.Busy;
	}
}
