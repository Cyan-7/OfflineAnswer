using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace OfflineAnswer;

// Acrylic affects the entire HWND. Keep the shadow outside the glass in an
// owned, non-activating surface so its transparent margins never blur the desktop.
internal sealed class GlassShadow : Window
{
	private const double Pad = 44;
	private readonly Window owner;
	private readonly Border shape = new()
	{
		CornerRadius = new CornerRadius(Win32Platform.GlassCornerRadiusDip),
		Margin = new Thickness(Pad),
		Background = Brushes.Transparent
	};

	internal GlassShadow(Window owner)
	{
		this.owner = owner;
		Topmost = owner.Topmost;
		ShowInTaskbar = false;
		ShowActivated = false;
		CanResize = false;
		SystemDecorations = SystemDecorations.None;
		Background = Brushes.Transparent;
		TransparencyLevelHint = [WindowTransparencyLevel.Transparent];
		Content = shape;
		Win32Properties.AddWindowStylesCallback(this, (style, ex) =>
			(style, ex | Win32Platform.WsExToolWindow | Win32Platform.WsExNoActivate | Win32Platform.WsExTransparent));
		Win32Properties.AddWndProcHookCallback(this, HitTestShadow);
	}

	internal void Attach()
	{
		UpdateTheme();
		UpdateFrame();
		owner.PositionChanged += FollowOwner;
		owner.ScalingChanged += UpdateFrame;
		owner.SizeChanged += UpdateFrame;
		owner.ActualThemeVariantChanged += UpdateTheme;
		Closed += (_, _) =>
		{
			owner.PositionChanged -= FollowOwner;
			owner.ScalingChanged -= UpdateFrame;
			owner.SizeChanged -= UpdateFrame;
			owner.ActualThemeVariantChanged -= UpdateTheme;
		};
		Show(owner);
		if (ActualTransparencyLevel == WindowTransparencyLevel.None) Close();
	}

	private void UpdateTheme(object? sender = null, EventArgs? e = null) => shape.BoxShadow = BoxShadows.Parse(AppResources.IsDark(owner)
		? "0 2 9 -1 #39000000, 0 11 38 -4 #74000000"
		: "0 2 9 -1 #24131A28, 0 11 38 -4 #40142136");

	private void FollowOwner(object? sender = null, EventArgs? e = null)
	{
		int margin = Win32Platform.Pixels(Pad, owner.RenderScaling);
		Position = new PixelPoint(owner.Position.X - margin, owner.Position.Y - margin);
	}

	private void UpdateFrame(object? sender = null, EventArgs? e = null)
	{
		Width = owner.ClientSize.Width + Pad * 2;
		Height = owner.ClientSize.Height + Pad * 2;
		FollowOwner();
	}

	private static nint HitTestShadow(nint hwnd, uint msg, nint wParam, nint lParam, ref bool handled)
	{
		if (msg != Win32Platform.WmNcHitTest) return 0;
		handled = true;
		return Win32Platform.HtTransparent;
	}
}
