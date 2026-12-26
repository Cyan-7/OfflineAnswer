using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace OfflineAnswer;

// Lightweight native-glass frame helper.
// Falls back to solid opaque surfaces when High Contrast is active or system transparency is disabled.
internal static class NativeGlassWindow
{
	private const int ColorWindow = 5;
	private const int ColorWindowText = 8;
	private const int ColorHighlight = 13;
	private const int ColorHighlightText = 14;
	private const int ColorHotLight = 26;

	internal static void ConfigureBlur(Window window)
	{
		// A transparent window without compositor blur would expose desktop text.
		void SyncMaterial()
		{
			var level = window.ActualTransparencyLevel;
			if (level == WindowTransparencyLevel.AcrylicBlur || level == WindowTransparencyLevel.Blur)
				window.Resources.Remove("OAGlassTint");
			else
				window.Resources["OAGlassTint"] = AppResources.Brush(window, "OACanvas");
		}

		window.TransparencyLevelHint = Win32Platform.PreferredGlassLevels;
		window.Opened += (_, _) => SyncMaterial();
		window.ActualThemeVariantChanged += (_, _) => SyncMaterial();
		window.PropertyChanged += (_, e) =>
		{
			if (e.Property == TopLevel.ActualTransparencyLevelProperty) SyncMaterial();
		};
	}

	internal static void Configure(Window window, bool rounded = true)
	{
		bool highContrast = Win32Platform.IsHighContrastEnabled();
		bool useSolid = highContrast || !Win32Platform.IsTransparencyEnabled();
		if (useSolid) window.TransparencyLevelHint = [WindowTransparencyLevel.None];
		else ConfigureBlur(window);
		window.ExtendClientAreaToDecorationsHint = true;
		window.ExtendClientAreaChromeHints = Avalonia.Platform.ExtendClientAreaChromeHints.NoChrome;
		window.ExtendClientAreaTitleBarHeightHint = -1;
		window.SystemDecorations = SystemDecorations.Full;

		ApplySolidOrHighContrastResources(window, highContrast, useSolid);
		if (useSolid)
		{
			window.ActualThemeVariantChanged += (_, _) =>
				ApplySolidOrHighContrastResources(window, Win32Platform.IsHighContrastEnabled(), useSolid: true);
		}

		// Fix Avalonia 11.3.24 Win32 WindowImpl WM_GETMINMAXINFO adding non-client BorderThickness
		// even when ExtendClientAreaToDecorationsHint is enabled (caused TrayMenuWindow first-open bloat).
		Win32Properties.CustomWndProcHookCallback hook = (nint hWnd, uint msg, nint wParam, nint lParam, ref bool handled) =>
		{
			if (msg == Win32Platform.WmGetMinMaxInfo && window.ExtendClientAreaToDecorationsHint && lParam != 0)
			{
				var mmi = Marshal.PtrToStructure<Win32Platform.MinMaxInfo>(lParam);
				double scale = Win32Platform.GetScaleFromWindow(hWnd);
				if (scale <= 0) scale = window.RenderScaling > 0 ? window.RenderScaling : 1.0;

				if (window.MinWidth > 0)
					mmi.MinTrackSize.X = Win32Platform.Pixels(window.MinWidth, scale);
				if (window.MinHeight > 0)
					mmi.MinTrackSize.Y = Win32Platform.Pixels(window.MinHeight, scale);
				if (double.IsFinite(window.MaxWidth) && window.MaxWidth > 0)
					mmi.MaxTrackSize.X = Win32Platform.Pixels(window.MaxWidth, scale);
				if (double.IsFinite(window.MaxHeight) && window.MaxHeight > 0)
					mmi.MaxTrackSize.Y = Win32Platform.Pixels(window.MaxHeight, scale);

				Marshal.StructureToPtr(mmi, lParam, fDeleteOld: false);
				handled = true;
				return 0;
			}
			return 0;
		};

		Win32Properties.AddWndProcHookCallback(window, hook);
		window.Closed += (_, _) => Win32Properties.RemoveWndProcHookCallback(window, hook);

		window.Opened += (_, _) =>
		{
			if (window.TryGetPlatformHandle()?.Handle is nint hwnd && hwnd != 0)
			{
				Win32Platform.ApplyNativeWindowBackdrop(hwnd, rounded);
			}
			AppLog.Write($"{window.GetType().Name} 透明材质：{window.ActualTransparencyLevel}");
		};
	}

	internal static void ApplySolidOrHighContrastResources(Window window, bool highContrast, bool useSolid)
	{
		if (highContrast)
		{
			var winBg = new SolidColorBrush(Win32Platform.GetSystemColor(ColorWindow));
			var winText = new SolidColorBrush(Win32Platform.GetSystemColor(ColorWindowText));
			var highlight = new SolidColorBrush(Win32Platform.GetSystemColor(ColorHighlight));
			var highlightText = new SolidColorBrush(Win32Platform.GetSystemColor(ColorHighlightText));
			var hotLight = new SolidColorBrush(Win32Platform.GetSystemColor(ColorHotLight));

			window.Resources["OACanvas"] = winBg;
			window.Resources["OAGroup"] = winBg;
			window.Resources["OAGlassTint"] = winBg;
			window.Resources["OAInk"] = winText;
			window.Resources["OAMuted"] = winText;
			window.Resources["OARule"] = winText;
			window.Resources["OACardBorder"] = winText;
			window.Resources["OAInputBorder"] = winText;
			window.Resources["OAAccent"] = highlight;
			window.Resources["OAOnAccent"] = highlightText;
			window.Resources["OAAccentText"] = hotLight;
			window.Background = winBg;
			return;
		}

		if (useSolid)
		{
			var canvas = AppResources.Brush(window, "OACanvas");
			window.Resources["OAGlassTint"] = canvas;
			window.Background = canvas;
		}
		else
		{
			window.Background = Brushes.Transparent;
		}
	}
}
