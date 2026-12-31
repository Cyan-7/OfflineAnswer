using System.Text;
using System.Text.RegularExpressions;
using Windows.Data.Pdf;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage;
using Windows.Storage.Streams;

namespace OfflineAnswer;

internal static partial class WindowsOcr
{
	private static OcrEngine? CreateEngine()
	{
		try
		{
			var zh = new Language("zh-Hans-CN");
			var engine = OcrEngine.TryCreateFromLanguage(zh);
			if (engine != null) return engine;
		}
		catch { }
		return OcrEngine.TryCreateFromUserProfileLanguages();
	}

	internal static async Task<string> RecognizePdfAsync(string pdfPath, CancellationToken cancellation)
	{

		var storageFile = await StorageFile.GetFileFromPathAsync(pdfPath).AsTask(cancellation).ConfigureAwait(false);
		var pdf = await PdfDocument.LoadFromFileAsync(storageFile).AsTask(cancellation).ConfigureAwait(false);

		var output = new StringBuilder();
		for (uint index = 0; index < pdf.PageCount; index++)
		{
			cancellation.ThrowIfCancellationRequested();
			await RuntimeGuard.YieldPageAsync(cancellation).ConfigureAwait(false);
			using var page = pdf.GetPage(index);
			using var stream = new InMemoryRandomAccessStream();
			double scale = Math.Min(1550 / Math.Max(1, page.Size.Width), 2100 / Math.Max(1, page.Size.Height));
			uint width = (uint)Math.Max(1, Math.Round(page.Size.Width * scale));
			uint height = (uint)Math.Max(1, Math.Round(page.Size.Height * scale));
			var options = new PdfPageRenderOptions
			{
				BitmapEncoderId = BitmapEncoder.PngEncoderId,
				DestinationWidth = width,
				DestinationHeight = height
			};
			await page.RenderToStreamAsync(stream, options).AsTask(cancellation).ConfigureAwait(false);
			stream.Seek(0);
			using var reader = new DataReader(stream.GetInputStreamAt(0));
			var bytes = new byte[checked((int)stream.Size)];
			await reader.LoadAsync((uint)bytes.Length).AsTask(cancellation).ConfigureAwait(false);
			reader.ReadBytes(bytes);
			string pageText = await PaddleOcr.WithFallbackAsync(bytes, cancellation).ConfigureAwait(false);
			if (index > 0) output.Append('\f');
			output.Append(pageText);
		}
		return output.ToString();
	}

	internal static async Task<string> RecognizeImageAsync(ReadOnlyMemory<byte> imageBytes, CancellationToken cancellation)
	{
		cancellation.ThrowIfCancellationRequested();
		if (imageBytes.IsEmpty || imageBytes.Length > AnswerWorkflow.MaxImageBytes) return "";
		var engine = CreateEngine();
		if (engine == null) return "";

		using var stream = new InMemoryRandomAccessStream();
		using (var writer = new DataWriter(stream.GetOutputStreamAt(0)))
		{
			writer.WriteBytes(imageBytes.ToArray());
			await writer.StoreAsync().AsTask(cancellation).ConfigureAwait(false);
			await writer.FlushAsync().AsTask(cancellation).ConfigureAwait(false);
		}
		stream.Seek(0);
		var decoder = await BitmapDecoder.CreateAsync(stream).AsTask(cancellation).ConfigureAwait(false);
		if (decoder.PixelWidth > OcrEngine.MaxImageDimension || decoder.PixelHeight > OcrEngine.MaxImageDimension ||
			(long)decoder.PixelWidth * decoder.PixelHeight > 8_000_000) return "";
		using var bitmap = await decoder.GetSoftwareBitmapAsync().AsTask(cancellation).ConfigureAwait(false);
		var ocr = await engine.RecognizeAsync(bitmap).AsTask(cancellation).ConfigureAwait(false);

		// Windows sometimes returns the right half of a stem after all options.
		// Rejoin fragments only when they share a baseline and are physically adjacent.
		var fragments = ocr.Lines.Where(line => line.Words.Count > 0).Select(line =>
		{
			var bounds = line.Words.Select(w => w.BoundingRect).ToArray();
			double top = bounds.Min(r => r.Top), bottom = bounds.Max(r => r.Bottom);
			return (Text: line.Text, Left: bounds.Min(r => r.Left), Right: bounds.Max(r => r.Right),
				Center: (top + bottom) / 2, Height: bottom - top);
		}).OrderBy(f => f.Center).ToArray();
		var output = new StringBuilder();
		for (int i = 0; i < fragments.Length;)
		{
			var first = fragments[i];
			int end = i + 1;
			while (end < fragments.Length && fragments[end].Center - first.Center <
				Math.Min(first.Height, fragments[end].Height) * 0.4) end++;
			double right = double.NegativeInfinity;
			foreach (var part in fragments[i..end].OrderBy(f => f.Left))
			{
				if (output.Length > 0)
					output.Append(part.Left - right > 1.5 * part.Height ? '\n' : ' ');
				output.Append(CjkSpaces().Replace(part.Text, ""));
				right = part.Right;
			}
			i = end;
		}
		return output.ToString().Trim();
	}

	[GeneratedRegex(@"(?<=\p{IsCJKUnifiedIdeographs})\s+(?=\p{IsCJKUnifiedIdeographs})")]
	private static partial Regex CjkSpaces();
}
