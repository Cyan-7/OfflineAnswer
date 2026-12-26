using System.Drawing;
using System.Runtime.InteropServices;
using SkiaSharp;

namespace OfflineAnswer;

// Zero-dependency Win32 BitBlt capture straight into a SkiaSharp SKBitmap (BGRA premultiplied).
internal static class ScreenCapture
{
	private const int SrcCopy = 0x00CC0020;
	private const int CaptureBlt = 0x40000000;
	private const uint DibRgbColors = 0;

	internal static SKBitmap CaptureVirtualScreen()
	{
		var v = Win32Platform.VirtualScreen;
		return CaptureRegion(v.X, v.Y, v.Width, v.Height);
	}

	internal static SKBitmap CaptureRegion(int x, int y, int width, int height)
	{
		width = Math.Max(1, width);
		height = Math.Max(1, height);

		nint screenDc = GetDC(0);
		if (screenDc == 0)
			throw new InvalidOperationException("无法获取屏幕设备上下文。");

		nint memDc = 0;
		nint dib = 0;
		nint oldObj = 0;
		try
		{
			memDc = CreateCompatibleDC(screenDc);
			if (memDc == 0)
				throw new InvalidOperationException("无法创建兼容设备上下文。");

			var bmi = new BitmapInfoHeader
			{
				Size = (uint)Marshal.SizeOf<BitmapInfoHeader>(),
				Width = width,
				Height = -height, // top-down DIB
				Planes = 1,
				BitCount = 32,
				Compression = 0
			};
			dib = CreateDIBSection(screenDc, ref bmi, DibRgbColors, out nint bits, 0, 0);
			if (dib == 0 || bits == 0)
				throw new InvalidOperationException("无法创建抓屏位图缓冲。");

			oldObj = SelectObject(memDc, dib);
			if (oldObj == 0)
				throw new InvalidOperationException("无法选入抓屏位图缓冲。");

			if (!BitBlt(memDc, 0, 0, width, height, screenDc, x, y, SrcCopy | CaptureBlt))
				throw new InvalidOperationException($"截取屏幕区域失败（错误 {Marshal.GetLastWin32Error()}）。");

			var info = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Opaque);
			var bitmap = new SKBitmap(info);
			int byteCount = width * height * 4;
			unsafe
			{
				Buffer.MemoryCopy((void*)bits, (void*)bitmap.GetPixels(), byteCount, byteCount);
			}
			return bitmap;
		}
		finally
		{
			if (oldObj != 0 && memDc != 0) SelectObject(memDc, oldObj);
			if (dib != 0) DeleteObject(dib);
			if (memDc != 0) DeleteDC(memDc);
			ReleaseDC(0, screenDc);
		}
	}

	internal static byte[] EncodeCropPng(SKBitmap source, Rectangle rect)
	{
		var clipped = ScreenSelection.Clip(
			new Point(rect.Left, rect.Top),
			new Point(rect.Right, rect.Bottom),
			new Size(source.Width, source.Height));
		if (clipped.Width < 1 || clipped.Height < 1) return [];

		var subsetInfo = new SKImageInfo(clipped.Width, clipped.Height, source.ColorType, source.AlphaType);
		using var cropped = new SKBitmap(subsetInfo);
		using (var canvas = new SKCanvas(cropped))
		{
			canvas.DrawBitmap(
				source,
				new SKRect(clipped.Left, clipped.Top, clipped.Right, clipped.Bottom),
				new SKRect(0, 0, clipped.Width, clipped.Height));
		}
		using var image = SKImage.FromBitmap(cropped);
		if (image == null) return [];
		using var data = image.Encode(SKEncodedImageFormat.Png, 100);
		return data?.ToArray() ?? [];
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct BitmapInfoHeader
	{
		public uint Size;
		public int Width;
		public int Height;
		public ushort Planes;
		public ushort BitCount;
		public uint Compression;
		public uint SizeImage;
		public int XPelsPerMeter;
		public int YPelsPerMeter;
		public uint ClrUsed;
		public uint ClrImportant;
	}

	[DllImport("user32.dll")]
	private static extern nint GetDC(nint hwnd);

	[DllImport("user32.dll")]
	private static extern int ReleaseDC(nint hwnd, nint hdc);

	[DllImport("gdi32.dll")]
	private static extern nint CreateCompatibleDC(nint hdc);

	[DllImport("gdi32.dll")]
	private static extern bool DeleteDC(nint hdc);

	[DllImport("gdi32.dll")]
	private static extern nint SelectObject(nint hdc, nint h);

	[DllImport("gdi32.dll")]
	private static extern bool DeleteObject(nint ho);

	[DllImport("gdi32.dll")]
	private static extern nint CreateDIBSection(nint hdc, ref BitmapInfoHeader pbmi, uint usage, out nint ppvBits, nint section, uint offset);

	[DllImport("gdi32.dll", SetLastError = true)]
	private static extern bool BitBlt(nint dest, int x, int y, int cx, int cy, nint src, int x1, int y1, int rop);
}
