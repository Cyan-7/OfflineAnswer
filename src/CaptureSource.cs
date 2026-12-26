using System.Drawing;

namespace OfflineAnswer;

internal static class ScreenSelection
{
	internal static Rectangle Clip(Point a, Point b, Size size) =>
		Rectangle.Intersect(
			new Rectangle(Point.Empty, size),
			Rectangle.FromLTRB(
				Math.Min(a.X, b.X),
				Math.Min(a.Y, b.Y),
				Math.Max(a.X, b.X),
				Math.Max(a.Y, b.Y)));
}

internal sealed class DirectScreenshotSource(byte[] png, nint window, uint clipboardVersion) : IQuestionSource
{
	private byte[]? buffer = png;

	public Task<CapturedQuestion?> CaptureAsync(HotkeyBinding binding, CancellationToken token)
	{
		token.ThrowIfCancellationRequested();
		var image = buffer;
		buffer = null;
		if (image == null || image.Length == 0)
			return Task.FromResult<CapturedQuestion?>(null);

		byte[] payload = image.ToArray();
		Array.Clear(image);
		return Task.FromResult<CapturedQuestion?>(
			new CapturedQuestion(new Question(AnswerInstructions.ScreenshotLabel, payload, "image/png"), window, clipboardVersion));
	}
}
