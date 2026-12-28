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
		var engine = CreateEngine()
			?? throw new InvalidOperationException("Windows OCR 不可用，请检查系统语言包。");

		var storageFile = await StorageFile.GetFileFromPathAsync(pdfPath).AsTask(cancellation).ConfigureAwait(false);
		var pdf = await PdfDocument.LoadFromFileAsync(storageFile).AsTask(cancellation).ConfigureAwait(false);

		var output = new StringBuilder();
		for (uint index = 0; index < pdf.PageCount; index++)
		{
			cancellation.ThrowIfCancellationRequested();
			using var page = pdf.GetPage(index);
			using var stream = new InMemoryRandomAccessStream();
			uint maxDim = OcrEngine.MaxImageDimension;
			uint width = Math.Min(1550u, maxDim);
			uint height = Math.Min(2100u, (uint)Math.Max(1, Math.Round(width * page.Size.Height / Math.Max(1, page.Size.Width))));
			var options = new PdfPageRenderOptions
			{
				DestinationWidth = width,
				DestinationHeight = height
			};
			await page.RenderToStreamAsync(stream, options).AsTask(cancellation).ConfigureAwait(false);
			stream.Seek(0);
			var decoder = await BitmapDecoder.CreateAsync(stream).AsTask(cancellation).ConfigureAwait(false);
			using var bitmap = await decoder.GetSoftwareBitmapAsync().AsTask(cancellation).ConfigureAwait(false);
			var ocr = await engine.RecognizeAsync(bitmap).AsTask(cancellation).ConfigureAwait(false);

			if (index > 0) output.Append('\f');
			foreach (var line in ocr.Lines)
			{
				output.AppendLine(CjkSpaces().Replace(line.Text, string.Empty));
			}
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

		var output = new StringBuilder();
		foreach (var line in ocr.Lines)
		{
			output.AppendLine(CjkSpaces().Replace(line.Text, string.Empty));
		}
		return output.ToString().Trim();
	}

	[GeneratedRegex(@"(?<=\p{IsCJKUnifiedIdeographs})\s+(?=\p{IsCJKUnifiedIdeographs})")]
	private static partial Regex CjkSpaces();
}
