using System.Drawing;
using System.Runtime.InteropServices;

namespace OfflineAnswer;

internal static class Win32Platform
{
	internal const int GlassCornerRadiusDip = 12;
	// WinUIComposition accepts one device-pixel radius for the whole process.
	internal static float BackdropRadiusPx => (float)(GlassCornerRadiusDip * GetScaleFromPoint(Point.Empty));

	internal const int WmGetMinMaxInfo = 0x0024;
	internal const int WmNcHitTest = 0x0084;
	internal const int WmMouseActivate = 0x0021;
	internal const int HtTransparent = -1;
	internal const int MaNoActivate = 3;

	internal const int GwlExStyle = -20;
	internal const int WsExTransparent = 0x00000020;
	internal const int WsExToolWindow = 0x00000080;
	internal const int WsExNoActivate = 0x08000000;

	private const int SmCxDoubleClk = 36;
	private const int SmCyDoubleClk = 37;
	private const int SmCxSmIcon = 49;
	private const int SmCySmIcon = 50;
	private const int SmXVirtualScreen = 76;
	private const int SmYVirtualScreen = 77;
	private const int SmCxVirtualScreen = 78;
	private const int SmCyVirtualScreen = 79;

	private const uint MonitorDefaultToNearest = 2;
	private const uint GaRoot = 2;
	private const uint SpiGetClientAreaAnimation = 0x1042;
	private const uint SpiGetHighContrast = 0x0042;
	private const uint HcfHighContrastOn = 0x00000001;
	private const uint SwpNoSize = 0x0001;
	private const uint SwpNoMove = 0x0002;
	private const uint SwpNoZOrder = 0x0004;
	private const uint SwpNoActivate = 0x0010;
	private const uint SwpFrameChanged = 0x0020;
	private const uint SwpShowWindow = 0x0040;
	private static readonly nint HwndTopMost = new(-1);

	internal static Point CursorPosition =>
		GetCursorPos(out var pt) ? new Point(pt.X, pt.Y) : Point.Empty;

	internal static uint DoubleClickTimeMs => GetDoubleClickTime();

	internal static Size DoubleClickSize =>
		new(GetSystemMetrics(SmCxDoubleClk), GetSystemMetrics(SmCyDoubleClk));

	internal static Size SmallIconSize =>
		new(Math.Max(16, GetSystemMetrics(SmCxSmIcon)), Math.Max(16, GetSystemMetrics(SmCySmIcon)));

	internal static Rectangle VirtualScreen =>
		new(
			GetSystemMetrics(SmXVirtualScreen),
			GetSystemMetrics(SmYVirtualScreen),
			GetSystemMetrics(SmCxVirtualScreen),
			GetSystemMetrics(SmCyVirtualScreen));

	internal static bool IsReducedMotionEnabled()
	{
		bool enabled = true;
		return SystemParametersInfoW(SpiGetClientAreaAnimation, 0, ref enabled, 0) && !enabled;
	}

	internal static bool IsHighContrastEnabled()
	{
		var hc = new HighContrast { Size = (uint)Marshal.SizeOf<HighContrast>() };
		return SystemParametersInfoHighContrast(SpiGetHighContrast, hc.Size, ref hc, 0)
			&& (hc.Flags & HcfHighContrastOn) != 0;
	}

	internal static bool IsTransparencyEnabled()
	{
		try
		{
			using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
				@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
			if (key?.GetValue("EnableTransparency") is int value)
				return value != 0;
		}
		catch { }
		return true;
	}

	internal static Rectangle GetWorkingAreaFromPoint(Point point) =>
		GetWorkingArea(MonitorFromPoint(new NativePoint(point.X, point.Y), MonitorDefaultToNearest));

	internal static Rectangle GetWorkingAreaFromWindow(nint hwnd) =>
		GetWorkingArea(MonitorFromWindow(hwnd, MonitorDefaultToNearest));

	internal static double GetScaleFromPoint(Point point)
	{
		nint monitor = MonitorFromPoint(new NativePoint(point.X, point.Y), MonitorDefaultToNearest);
		return GetDpiForMonitor(monitor, 0, out uint dpiX, out _) == 0 && dpiX > 0 ? dpiX / 96.0 : 1.0;
	}

	internal static double GetScaleFromWindow(nint hwnd)
	{
		uint dpi = GetDpiForWindow(hwnd);
		return dpi > 0 ? dpi / 96.0 : 1.0;
	}

	internal static Rectangle GetAvoidPanelBounds(Rectangle workingArea, Point anchor)
	{
		var avoid = new Rectangle(anchor, new Size(1, 1));
		nint hwnd = WindowFromPoint(new NativePoint(anchor.X, anchor.Y));
		if (hwnd == 0) return avoid;
		nint root = GetAncestor(hwnd, GaRoot);
		if (root != 0 && GetWindowRect(root, out var rect))
		{
			var panel = Rectangle.FromLTRB(rect.Left, rect.Top, rect.Right, rect.Bottom);
			if (panel.Contains(anchor) && (panel.Width < workingArea.Width || panel.Height < workingArea.Height))
				return panel;
		}
		return avoid;
	}

	internal static void ApplyNoActivateToolWindow(nint hwnd, bool clickThrough = false)
	{
		if (hwnd == 0) return;
		nint ex = GetWindowLongPtrW(hwnd, GwlExStyle);
		long updated = ex.ToInt64() | (uint)WsExNoActivate | (uint)WsExToolWindow | (clickThrough ? (uint)WsExTransparent : 0u);
		SetWindowLongPtrW(hwnd, GwlExStyle, new nint(updated));
		SetWindowPos(hwnd, HwndTopMost, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoActivate | SwpFrameChanged);
	}

	internal static void MoveTopMostNoActivate(nint hwnd, int x, int y, int width, int height, bool show = true)
	{
		uint flags = SwpNoActivate | (show ? SwpShowWindow : 0);
		SetWindowPos(hwnd, HwndTopMost, x, y, width, height, flags);
	}

	internal static void MoveWindow(nint hwnd, int x, int y, int width, int height) =>
		SetWindowPos(hwnd, 0, x, y, width, height, SwpNoZOrder | SwpNoActivate);

	internal static void BringToForeground(nint hwnd)
	{
		if (hwnd != 0) SetForegroundWindow(hwnd);
	}

	internal static Avalonia.Controls.WindowTransparencyLevel[] PreferredGlassLevels =>
		Environment.OSVersion.Version.Build >= 22000
			? [Avalonia.Controls.WindowTransparencyLevel.AcrylicBlur, Avalonia.Controls.WindowTransparencyLevel.Blur, Avalonia.Controls.WindowTransparencyLevel.Transparent]
			: [Avalonia.Controls.WindowTransparencyLevel.Blur, Avalonia.Controls.WindowTransparencyLevel.AcrylicBlur, Avalonia.Controls.WindowTransparencyLevel.Transparent];

	internal static void ApplyNativeWindowBackdrop(nint hwnd, bool rounded = true)
	{
		if (hwnd == 0) return;
		if (rounded)
		{
			int preference = 2; // DWMWCP_ROUND (Windows 11; safely ignored on Windows 10)
			DwmSetWindowAttribute(hwnd, 33, ref preference, sizeof(int));
		}
	}

	internal static bool TryGetWindowBounds(nint hwnd, out Rectangle bounds)
	{
		if (hwnd != 0 && GetWindowRect(hwnd, out var rect))
		{
			bounds = Rectangle.FromLTRB(rect.Left, rect.Top, rect.Right, rect.Bottom);
			return true;
		}
		bounds = Rectangle.Empty;
		return false;
	}

	internal static Avalonia.Media.Color GetSystemColor(int index)
	{
		uint raw = GetSysColor(index);
		return Avalonia.Media.Color.FromArgb(
			255,
			(byte)(raw & 0xFF),
			(byte)((raw >> 8) & 0xFF),
			(byte)((raw >> 16) & 0xFF));
	}

	internal static int Pixels(double dips, double scale) => (int)Math.Round(dips * scale);

	private static Rectangle GetWorkingArea(nint monitor)
	{
		var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
		if (GetMonitorInfoW(monitor, ref info))
		{
			return Rectangle.FromLTRB(
				info.WorkArea.Left,
				info.WorkArea.Top,
				info.WorkArea.Right,
				info.WorkArea.Bottom);
		}
		return VirtualScreen;
	}

	[StructLayout(LayoutKind.Sequential)]
	internal struct NativePoint(int x, int y)
	{
		public int X = x;
		public int Y = y;
	}

	[StructLayout(LayoutKind.Sequential)]
	internal struct NativeRect
	{
		public int Left, Top, Right, Bottom;
	}

	[StructLayout(LayoutKind.Sequential)]
	internal struct MinMaxInfo
	{
		public NativePoint Reserved;
		public NativePoint MaxSize;
		public NativePoint MaxPosition;
		public NativePoint MinTrackSize;
		public NativePoint MaxTrackSize;
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct MonitorInfo
	{
		public int Size;
		public NativeRect MonitorArea;
		public NativeRect WorkArea;
		public uint Flags;
	}

	[DllImport("user32.dll")]
	private static extern bool GetCursorPos(out NativePoint point);

	[DllImport("user32.dll")]
	private static extern uint GetDoubleClickTime();

	[DllImport("user32.dll")]
	private static extern int GetSystemMetrics(int index);

	[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
	private struct HighContrast
	{
		public uint Size;
		public uint Flags;
		public nint DefaultScheme;
	}

	[DllImport("user32.dll")]
	private static extern bool SystemParametersInfoW(uint action, uint param, ref bool value, uint winIni);

	[DllImport("user32.dll", EntryPoint = "SystemParametersInfoW", CharSet = CharSet.Unicode)]
	private static extern bool SystemParametersInfoHighContrast(uint action, uint param, ref HighContrast value, uint winIni);

	[DllImport("user32.dll")]
	private static extern nint MonitorFromPoint(NativePoint point, uint flags);

	[DllImport("user32.dll")]
	private static extern nint MonitorFromWindow(nint hwnd, uint flags);

	[DllImport("user32.dll", CharSet = CharSet.Unicode)]
	private static extern bool GetMonitorInfoW(nint monitor, ref MonitorInfo info);

	[DllImport("shcore.dll")]
	private static extern int GetDpiForMonitor(nint monitor, int dpiType, out uint dpiX, out uint dpiY);

	[DllImport("user32.dll")]
	private static extern uint GetDpiForWindow(nint hwnd);

	[DllImport("user32.dll")]
	private static extern nint WindowFromPoint(NativePoint point);

	[DllImport("user32.dll")]
	private static extern nint GetAncestor(nint hwnd, uint flags);

	[DllImport("user32.dll")]
	private static extern bool GetWindowRect(nint hwnd, out NativeRect rect);

	[DllImport("user32.dll")]
	private static extern bool SetForegroundWindow(nint hwnd);

	[DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
	private static extern nint GetWindowLongPtrW(nint hwnd, int index);

	[DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
	private static extern nint SetWindowLongPtrW(nint hwnd, int index, nint newLong);

	[DllImport("user32.dll", SetLastError = true)]
	private static extern bool SetWindowPos(nint hwnd, nint insertAfter, int x, int y, int width, int height, uint flags);

	[DllImport("dwmapi.dll")]
	private static extern int DwmSetWindowAttribute(nint hwnd, int attribute, ref int value, int size);

	[DllImport("user32.dll")]
	private static extern uint GetSysColor(int nIndex);
}
