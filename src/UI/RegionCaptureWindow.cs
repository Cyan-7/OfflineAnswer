using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using Avalonia.Threading;
using SkiaSharp;

namespace OfflineAnswer;

// Quiet region capture overlay:
// - Keeps the default arrow cursor (never changes to crosshair)
// - Zero banner text, zero screen dimming, zero confirmation popup
// - A soft rounded outline on the preview only. The actual crop stays rectangular.
// - Instant crop & send on mouse release; Esc or right-click cancels silently
internal sealed class RegionCaptureWindow : Window
{
	private const int WhKeyboardLl = 13;
	private const int WmKeyDown = 0x0100;
	private const int WmSysKeyDown = 0x0104;
	private const int VkEscape = 0x1B;

	private delegate nint LowLevelKeyboardProc(int code, nint wParam, nint lParam);

	private readonly SKBitmap desktop;
	private readonly TaskCompletionSource<byte[]?> result = new(TaskCreationOptions.RunContinuationsAsynchronously);
	private readonly LowLevelKeyboardProc keyboardProc;
	private readonly CaptureCanvas canvas;
	private readonly System.Drawing.Rectangle virtualArea;
	private readonly double displayScale;

	private nint keyboardHook;
	private PixelPoint? startPx;
	private System.Drawing.Rectangle selectionPx;

	internal static async Task<byte[]?> SelectAsync(CancellationToken token)
	{
		token.ThrowIfCancellationRequested();
		var area = Win32Platform.VirtualScreen;
		var desktop = ScreenCapture.CaptureVirtualScreen();
		var overlay = new RegionCaptureWindow(area, desktop);
		using var reg = token.Register(() => Dispatcher.UIThread.Post(overlay.CancelSelection));
		try
		{
			overlay.Show();
			if (overlay.TryGetPlatformHandle()?.Handle is nint hwnd && hwnd != 0)
			{
				Win32Platform.ApplyNoActivateToolWindow(hwnd);
				Win32Platform.MoveTopMostNoActivate(hwnd, area.X, area.Y, area.Width, area.Height, show: true);
			}
			return await overlay.result.Task;
		}
		finally
		{
			overlay.RemoveEscapeHook();
			overlay.Close();
			desktop.Dispose();
		}
	}

	private RegionCaptureWindow(System.Drawing.Rectangle area, SKBitmap desktop)
	{
		virtualArea = area;
		this.desktop = desktop;
		keyboardProc = OnLowLevelKey;

		SystemDecorations = SystemDecorations.None;
		CanResize = false;
		ShowInTaskbar = false;
		ShowActivated = false;
		Topmost = true;
		Background = Brushes.Black;
		Cursor = new Cursor(StandardCursorType.Arrow);

		displayScale = Win32Platform.GetScaleFromPoint(
			new System.Drawing.Point(area.X + area.Width / 2, area.Y + area.Height / 2));
		Position = new PixelPoint(area.X, area.Y);
		Width = area.Width / displayScale;
		Height = area.Height / displayScale;

		canvas = new CaptureCanvas(this);
		Content = canvas;

		canvas.PointerPressed += OnPress;
		canvas.PointerMoved += OnMove;
		canvas.PointerReleased += OnRelease;

		KeyDown += (_, e) =>
		{
			if (e.Key == Key.Escape)
			{
				CancelSelection();
				e.Handled = true;
			}
		};

		InstallEscapeHook();
	}

	private void InstallEscapeHook()
	{
		if (keyboardHook != 0) return;
		keyboardHook = SetWindowsHookExW(WhKeyboardLl, keyboardProc, GetModuleHandleW(null), 0);
	}

	private void RemoveEscapeHook()
	{
		if (keyboardHook == 0) return;
		UnhookWindowsHookEx(keyboardHook);
		keyboardHook = 0;
	}

	private nint OnLowLevelKey(int code, nint wParam, nint lParam)
	{
		if (code >= 0 && (wParam == WmKeyDown || wParam == WmSysKeyDown))
		{
			int vk = Marshal.ReadInt32(lParam);
			if (vk == VkEscape)
			{
				Dispatcher.UIThread.Post(CancelSelection);
				return 1;
			}
		}
		return CallNextHookEx(keyboardHook, code, wParam, lParam);
	}

	private PixelPoint ToDesktopPixel()
	{
		var cur = Win32Platform.CursorPosition;
		return new PixelPoint(cur.X - virtualArea.X, cur.Y - virtualArea.Y);
	}

	private void OnPress(object? sender, PointerPressedEventArgs e)
	{
		if (!e.GetCurrentPoint(canvas).Properties.IsLeftButtonPressed)
		{
			CancelSelection();
			return;
		}
		startPx = ToDesktopPixel();
		e.Pointer.Capture(canvas);
		e.Handled = true;
	}

	private void OnMove(object? sender, PointerEventArgs e)
	{
		if (startPx is not { } first) return;
		var cur = ToDesktopPixel();
		selectionPx = ScreenSelection.Clip(
			new System.Drawing.Point(first.X, first.Y),
			new System.Drawing.Point(cur.X, cur.Y),
			new System.Drawing.Size(desktop.Width, desktop.Height));
		canvas.InvalidateVisual();
	}

	private void OnRelease(object? sender, PointerReleasedEventArgs e)
	{
		if (startPx is not { } first) return;
		e.Pointer.Capture(null);
		var cur = ToDesktopPixel();
		startPx = null;
		selectionPx = ScreenSelection.Clip(
			new System.Drawing.Point(first.X, first.Y),
			new System.Drawing.Point(cur.X, cur.Y),
			new System.Drawing.Size(desktop.Width, desktop.Height));

		if (selectionPx.Width < 8 || selectionPx.Height < 8)
		{
			CancelSelection();
			return;
		}

		try
		{
			byte[] png = ScreenCapture.EncodeCropPng(desktop, selectionPx);
			RemoveEscapeHook();
			result.TrySetResult(png);
		}
		catch (Exception ex)
		{
			RemoveEscapeHook();
			result.TrySetException(ex);
		}
	}

	private void CancelSelection()
	{
		RemoveEscapeHook();
		result.TrySetResult(null);
	}

	private sealed class CaptureCanvas(RegionCaptureWindow owner) : Control
	{
		public override void Render(DrawingContext context)
		{
			context.Custom(new CaptureDrawOp(
				new Rect(Bounds.Size),
				owner.desktop,
				owner.selectionPx));
		}
	}

	internal static void DrawSelectionOutline(SKCanvas canvas, SKRect rect)
	{
		// Keep the stroke one device pixel wide while the corner radius stays in DIPs.
		float scale = Math.Max(1f, Math.Abs(canvas.TotalMatrix.ScaleX));
		float px = 1f / scale;
		var edge = new SKRect(
			(MathF.Round(rect.Left * scale) + .5f) / scale,
			(MathF.Round(rect.Top * scale) + .5f) / scale,
			(MathF.Round(rect.Right * scale) - .5f) / scale,
			(MathF.Round(rect.Bottom * scale) - .5f) / scale);
		float span = Math.Min(edge.Width, edge.Height);
		if (span <= 0) return;
		float radius = Math.Min(12f - px / 2, span / 2);
		using var line = new SKPaint
		{
			Style = SKPaintStyle.Stroke,
			StrokeWidth = px,
			IsAntialias = true,
			Color = new SKColor(104, 111, 122, 112)
		};
		canvas.DrawRoundRect(edge, radius, radius, line);
		if (span < 4 * px) return;

		// A faint inner edge keeps the selection visible on charcoal and mid-gray surfaces.
		edge.Inflate(-px, -px);
		line.Color = new SKColor(246, 248, 251, 82);
		canvas.DrawRoundRect(edge, radius - px, radius - px, line);
	}

	internal sealed class CaptureDrawOp(
		Rect bounds,
		SKBitmap desktop,
		System.Drawing.Rectangle selPx) : ICustomDrawOperation
	{
		public Rect Bounds => bounds;
		public void Dispose() { }
		public bool Equals(ICustomDrawOperation? other) => false;
		public bool HitTest(Point p) => bounds.Contains(p);

		public void Render(ImmediateDrawingContext context)
		{
			var leaseFeature = context.TryGetFeature<ISkiaSharpApiLeaseFeature>();
			if (leaseFeature == null) return;
			using var lease = leaseFeature.Lease();
			var canvas = lease.SkCanvas;

			var dest = new SKRect(0, 0, (float)bounds.Width, (float)bounds.Height);
			canvas.DrawBitmap(desktop, dest);

			if (selPx.Width <= 1 || selPx.Height <= 1) return;

			float sx = (float)(bounds.Width / Math.Max(1, desktop.Width));
			float sy = (float)(bounds.Height / Math.Max(1, desktop.Height));
			DrawSelectionOutline(canvas, new SKRect(selPx.Left * sx, selPx.Top * sy, selPx.Right * sx, selPx.Bottom * sy));
		}
	}

	[DllImport("user32.dll", SetLastError = true)]
	private static extern nint SetWindowsHookExW(int idHook, LowLevelKeyboardProc lpfn, nint hMod, uint dwThreadId);

	[DllImport("user32.dll", SetLastError = true)]
	private static extern bool UnhookWindowsHookEx(nint hhk);

	[DllImport("user32.dll")]
	private static extern nint CallNextHookEx(nint hhk, int nCode, nint wParam, nint lParam);

	[DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
	private static extern nint GetModuleHandleW(string? lpModuleName);
}
