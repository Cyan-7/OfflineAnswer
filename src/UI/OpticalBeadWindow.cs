using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using SkiaSharp;

namespace OfflineAnswer;

internal enum BeadState
{
	Hidden,
	Running,
	Completed,
	Warning,
	Error
}

// Ultra-refined 6.5px Liquid Glass optical status bead. Zero text, never steals focus.
// - Running: gentle 2.6s internal caustic breath
// - Completed: emerald glass珠 held 0.6s then smooth fade
// - Warning / Error: held exactly 1.0s then auto fade & hide (never stuck on screen)
internal sealed class OpticalBeadWindow : Window
{
	private const double WindowDip = 22.0;
	private readonly BeadCanvas canvas;
	private readonly SpringValue opacity = new(0.0, SpringSpec.Smooth);
	private SpringDriver? driver;
	private Avalonia.Threading.DispatcherTimer? reducedMotionTimer;
	private BeadState state = BeadState.Hidden;
	private double phase;
	private double holdAge;
	private nint lastForegroundWindow;
	private System.Drawing.Point lastCenter;
	private Win32Properties.CustomWndProcHookCallback? wndProcHook;
	private Win32Properties.CustomWindowStylesCallback? stylesCallback;

	internal event Action<System.Drawing.Point>? Clicked;

	internal OpticalBeadWindow()
	{
		Width = WindowDip;
		Height = WindowDip;
		MinWidth = WindowDip;
		MaxWidth = WindowDip;
		MinHeight = WindowDip;
		MaxHeight = WindowDip;
		CanResize = false;
		ShowInTaskbar = false;
		ShowActivated = false;
		Topmost = true;
		SystemDecorations = SystemDecorations.None;
		Background = Brushes.Transparent;
		TransparencyLevelHint = [WindowTransparencyLevel.Transparent];
		Cursor = new Cursor(StandardCursorType.Arrow);

		canvas = new BeadCanvas(this);
		Content = canvas;

		stylesCallback = (uint style, uint exStyle) =>
			(style | 0x80000000u, exStyle | (uint)Win32Platform.WsExNoActivate | (uint)Win32Platform.WsExToolWindow);
		Win32Properties.AddWindowStylesCallback(this, stylesCallback);

		wndProcHook = OnWndProc;
		Win32Properties.AddWndProcHookCallback(this, wndProcHook);

		Opened += (_, _) =>
		{
			EnsureHandleStyle();
			PositionFor(lastForegroundWindow);
		};

		PointerPressed += (_, e) =>
		{
			if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed && state != BeadState.Hidden)
			{
				Clicked?.Invoke(lastCenter);
				e.Handled = true;
			}
		};
	}

	private nint OnWndProc(nint hWnd, uint msg, nint wParam, nint lParam, ref bool handled)
	{
		if (msg == Win32Platform.WmGetMinMaxInfo && lParam != 0)
		{
			var mmi = Marshal.PtrToStructure<Win32Platform.MinMaxInfo>(lParam);
			double scale = Win32Platform.GetScaleFromWindow(hWnd);
			if (scale <= 0) scale = RenderScaling > 0 ? RenderScaling : 1.0;
			int sizePx = Win32Platform.Pixels(WindowDip, scale);
			mmi.MinTrackSize.X = sizePx;
			mmi.MinTrackSize.Y = sizePx;
			mmi.MaxTrackSize.X = sizePx;
			mmi.MaxTrackSize.Y = sizePx;
			Marshal.StructureToPtr(mmi, lParam, fDeleteOld: false);
			handled = true;
			return 0;
		}
		return 0;
	}

	private void EnsureHandleStyle()
	{
		if (TryGetPlatformHandle()?.Handle is nint hwnd && hwnd != 0)
			Win32Platform.ApplyNoActivateToolWindow(hwnd, clickThrough: false);
	}

	internal void SetState(BeadState next, nint foregroundWindow = 0)
	{
		reducedMotionTimer?.Stop();

		if (next == BeadState.Hidden)
		{
			state = BeadState.Hidden;
			bool reduced = Win32Platform.IsReducedMotionEnabled();
			opacity.SetTarget(0.0, reduced);
			if (reduced)
			{
				driver?.Stop();
				Hide();
				return;
			}
			driver?.Kick();
			if (opacity.IsSettled) Hide();
			return;
		}

		state = next;
		holdAge = 0;
		phase = 0;
		if (foregroundWindow != 0)
			lastForegroundWindow = foregroundWindow;

		if (!IsVisible)
		{
			Show();
			EnsureHandleStyle();
			PositionFor(lastForegroundWindow);
		}
		else if (foregroundWindow != 0)
		{
			PositionFor(lastForegroundWindow);
		}

		if (Win32Platform.IsReducedMotionEnabled())
		{
			driver?.Stop();
			opacity.Snap(1.0);
			canvas.InvalidateVisual();
			if (next is BeadState.Completed or BeadState.Warning or BeadState.Error)
			{
				reducedMotionTimer ??= new Avalonia.Threading.DispatcherTimer();
				reducedMotionTimer.Interval = TimeSpan.FromSeconds(next == BeadState.Completed ? 0.6 : 1.0);
				reducedMotionTimer.Tick -= OnReducedMotionTick;
				reducedMotionTimer.Tick += OnReducedMotionTick;
				reducedMotionTimer.Start();
			}
			return;
		}

		driver ??= new SpringDriver(this, Tick);
		opacity.SetTarget(1.0, immediate: false);
		canvas.InvalidateVisual();
		driver.Kick();
	}

	private void OnReducedMotionTick(object? sender, EventArgs e)
	{
		reducedMotionTimer?.Stop();
		state = BeadState.Hidden;
		opacity.Snap(0.0);
		Hide();
	}

	private void PositionFor(nint foreground)
	{
		var area = foreground != 0
			? Win32Platform.GetWorkingAreaFromWindow(foreground)
			: Win32Platform.GetWorkingAreaFromPoint(Win32Platform.CursorPosition);
		double scale = foreground != 0
			? Win32Platform.GetScaleFromWindow(foreground)
			: Win32Platform.GetScaleFromPoint(Win32Platform.CursorPosition);

		int sizePx = Win32Platform.Pixels(WindowDip, scale);
		int marginPx = Win32Platform.Pixels(8, scale);
		int x = area.Right - sizePx - marginPx;
		int y = area.Bottom - sizePx - marginPx;
		lastCenter = new System.Drawing.Point(x + sizePx / 2, y + sizePx / 2);

		Position = new PixelPoint(x, y);
		Width = WindowDip;
		Height = WindowDip;
		if (TryGetPlatformHandle()?.Handle is nint hwnd && hwnd != 0)
			Win32Platform.MoveTopMostNoActivate(hwnd, x, y, sizePx, sizePx, show: IsVisible);
	}

	private bool Tick(double dt)
	{
		opacity.Step(dt);

		if (state == BeadState.Running)
		{
			if (!Win32Platform.IsReducedMotionEnabled()) phase += dt;
			canvas.InvalidateVisual();
			return true;
		}

		// Auto-dismiss transient feedback beads:
		// Completed: 0.6s | Warning / Error (red/amber): 1.0s
		if (state is BeadState.Completed or BeadState.Warning or BeadState.Error)
		{
			holdAge += dt;
			double holdDuration = state == BeadState.Completed ? 0.6 : 1.0;
			if (holdAge >= holdDuration)
			{
				state = BeadState.Hidden;
				opacity.SetTarget(0.0, Win32Platform.IsReducedMotionEnabled());
			}
			canvas.InvalidateVisual();
			return true;
		}

		canvas.InvalidateVisual();
		if (state == BeadState.Hidden && opacity.IsSettled)
		{
			Hide();
			return false;
		}
		return !opacity.IsSettled;
	}

	protected override void OnClosed(EventArgs e)
	{
		if (stylesCallback != null)
		{
			Win32Properties.RemoveWindowStylesCallback(this, stylesCallback);
			stylesCallback = null;
		}
		if (wndProcHook != null)
		{
			Win32Properties.RemoveWndProcHookCallback(this, wndProcHook);
			wndProcHook = null;
		}
		reducedMotionTimer?.Stop();
		driver?.Stop();
		base.OnClosed(e);
	}

	private sealed class BeadCanvas(OpticalBeadWindow owner) : Control
	{
		public override void Render(DrawingContext context)
		{
			float alpha = (float)Math.Clamp(owner.opacity.Value, 0.0, 1.0);
			if (alpha <= 0.01f) return;

			context.Custom(new BeadDrawOp(
				new Rect(Bounds.Size),
				owner.state,
				owner.phase,
				alpha));
		}
	}

	private sealed class BeadDrawOp(Rect bounds, BeadState state, double phase, float alpha) : ICustomDrawOperation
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

			float cx = (float)(bounds.Width / 2);
			float cy = (float)(bounds.Height / 2);
			const float radius = 3.25f; // refined 6.5px optical diameter

			// Git_Course restrained optical semantic palette.
			(SKColor topColor, SKColor bottomColor, SKColor causticColor) = state switch
			{
				BeadState.Completed => (new SKColor(78, 224, 174), new SKColor(14, 125, 96), new SKColor(180, 255, 228)),
				BeadState.Warning => (new SKColor(246, 173, 118), new SKColor(184, 90, 30), new SKColor(255, 228, 198)),
				BeadState.Error => (new SKColor(242, 126, 118), new SKColor(193, 53, 43), new SKColor(255, 212, 208)),
				_ => (new SKColor(122, 172, 255), new SKColor(31, 90, 224), new SKColor(204, 226, 255))
			};

			// Gentle 2.6s internal breath while running (no harsh outer halo ring).
			float breath = state == BeadState.Running
				? (float)(0.5 + 0.5 * Math.Sin(phase * (2.0 * Math.PI / 2.6)))
				: 0.75f;
			float beadAlpha = state == BeadState.Running
				? alpha * (0.76f + 0.24f * breath)
				: alpha;

			// 1. Subtle grounded contact shadow only.
			using (var shadowFilter = SKImageFilter.CreateDropShadowOnly(0f, 0.9f, 1.4f, 1.4f, new SKColor(0, 0, 0, (byte)(36 * beadAlpha))))
			using (var shadowPaint = new SKPaint { IsAntialias = true, ImageFilter = shadowFilter })
			{
				canvas.DrawCircle(cx, cy, radius, shadowPaint);
			}

			// 2. Translucent liquid-glass spherical body gradient.
			using (var bodyShader = SKShader.CreateLinearGradient(
				new SKPoint(cx, cy - radius),
				new SKPoint(cx, cy + radius),
				[topColor.WithAlpha((byte)(190 * beadAlpha)), bottomColor.WithAlpha((byte)(232 * beadAlpha))],
				[0f, 1f],
				SKShaderTileMode.Clamp))
			using (var bodyPaint = new SKPaint { IsAntialias = true, Shader = bodyShader })
			{
				canvas.DrawCircle(cx, cy, radius, bodyPaint);
			}

			// 3. Soft internal bottom caustic refraction (clipped inside the sphere).
			canvas.Save();
			using (var clip = new SKPath())
			{
				clip.AddCircle(cx, cy, radius);
				canvas.ClipPath(clip, SKClipOperation.Intersect, antialias: true);

				using (var causticShader = SKShader.CreateRadialGradient(
					new SKPoint(cx, cy + radius * 0.55f),
					radius * 0.85f,
					[causticColor.WithAlpha((byte)((95 + 55 * breath) * beadAlpha)), causticColor.WithAlpha(0)],
					[0f, 1f],
					SKShaderTileMode.Clamp))
				using (var causticPaint = new SKPaint { IsAntialias = true, Shader = causticShader })
				{
					canvas.DrawCircle(cx, cy + radius * 0.55f, radius * 0.85f, causticPaint);
				}

				// 4. Curved meniscus specular reflection along top inner arc (not a cartoon dot).
				var arcRect = new SKRect(cx - radius + 0.8f, cy - radius + 0.65f, cx + radius - 0.8f, cy + radius * 0.1f);
				using (var arcPath = new SKPath())
				{
					arcPath.AddArc(arcRect, 200f, 140f);
					using var arcShader = SKShader.CreateLinearGradient(
						new SKPoint(cx, cy - radius),
						new SKPoint(cx, cy),
						[new SKColor(255, 255, 255, (byte)(210 * beadAlpha)), new SKColor(255, 255, 255, 0)],
						[0f, 1f],
						SKShaderTileMode.Clamp);
					using var arcPaint = new SKPaint
					{
						IsAntialias = true,
						Style = SKPaintStyle.Stroke,
						StrokeWidth = 0.8f,
						StrokeCap = SKStrokeCap.Round,
						Shader = arcShader
					};
					canvas.DrawPath(arcPath, arcPaint);
				}
			}
			canvas.Restore();

			// 5. Hairline specular grazing rim (0.7px).
			using (var rimShader = SKShader.CreateLinearGradient(
				new SKPoint(cx, cy - radius),
				new SKPoint(cx, cy + radius),
				[new SKColor(255, 255, 255, (byte)(195 * beadAlpha)), new SKColor(255, 255, 255, (byte)(36 * beadAlpha))],
				[0f, 1f],
				SKShaderTileMode.Clamp))
			using (var rimPaint = new SKPaint
			{
				IsAntialias = true,
				Style = SKPaintStyle.Stroke,
				StrokeWidth = 0.7f,
				Shader = rimShader
			})
			{
				canvas.DrawCircle(cx, cy, radius - 0.35f, rimPaint);
			}
		}
	}
}
