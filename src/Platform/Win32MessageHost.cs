using System.Drawing;
using Avalonia.Threading;
using System.Runtime.InteropServices;

namespace OfflineAnswer;

internal enum HotkeyAction
{
	Answer = 1,
	Exit = 2,
	Restart = 3,
	Screenshot = 5
}

// Hidden top-level Win32 window hosting global hotkeys and tray icon.
// Using a hidden top-level window (not HWND_MESSAGE) ensures TaskbarCreated broadcasts are received.
internal sealed class Win32MessageHost : IDisposable
{
	private const string WindowClassName = "OfflineAnswer_MsgHost_Class";
	private const uint WsExToolWindow = 0x00000080;
	private const uint WsExNoActivate = 0x08000000;
	private const int WmQueryEndSession = 0x0011;
	private const int WmEndSession = 0x0016;
	private const int WmHotkey = 0x0312;
	private const int WmTrayCallback = 0x8001; // WM_APP + 1
	private const int WmLButtonUp = 0x0202;
	private const int WmRButtonUp = 0x0205;
	private const int WmContextMenu = 0x007B;
	private const uint NoRepeat = 0x4000;

	private const uint NimAdd = 0x00000000;
	private const uint NimModify = 0x00000001;
	private const uint NimDelete = 0x00000002;
	private const uint NifMessage = 0x00000001;
	private const uint NifIcon = 0x00000002;
	private const uint NifTip = 0x00000004;
	private const uint ImageIcon = 1;
	private const uint LrLoadFromFile = 0x0010;
	private const int ValidationId = 4;
	internal static TimeSpan RetryDelay(int failures) =>
		TimeSpan.FromMilliseconds(failures <= 5 ? 500 : failures <= 10 ? 2000 : 10000);

	private static readonly HotkeyBinding[] AnswerDefaults =
	[
		new HotkeyBinding(2u, 'L', AppSettings.DefaultAnswerHotkey),
		new HotkeyBinding(3u, 'B', "Ctrl+Alt+B"),
		new HotkeyBinding(7u, 'B', "Ctrl+Alt+Shift+B"),
		new HotkeyBinding(7u, 'J', "Ctrl+Alt+Shift+J")
	];

	private static readonly HotkeyBinding[] ExitDefaults =
	[
		new HotkeyBinding(7u, 'X', AppSettings.DefaultExitHotkey),
		new HotkeyBinding(7u, 'E', "Ctrl+Alt+Shift+E")
	];

	private static readonly HotkeyBinding[] RestartDefaults =
		[new HotkeyBinding(7u, 'R', AppSettings.DefaultRestartHotkey)];

	private delegate nint WndProcDelegate(nint hwnd, uint msg, nint wParam, nint lParam);

	private readonly WndProcDelegate wndProcDelegate;
	private readonly uint taskbarCreatedMessage;
	private readonly Dictionary<int, HotkeyBinding> registered = new();
	private readonly Action<HotkeyAction, HotkeyBinding> onHotkey;
	private readonly Action<Point> onTrayLeftClick;
	private readonly Action<Point> onTrayRightClick;
	private readonly Action? onSessionEnding;
	private readonly string iconPath;
	private nint trayIconHandle;
	private bool trayCreated;
	private bool sharedIcon;
	private string currentTooltip = "离线答题";
	private int trayRetryCount;
	private DispatcherTimer? trayRetryTimer;
	internal bool TrayCreated => trayCreated;
	internal event Action? TrayReady;
	private bool recording;
	private bool disposed;

	internal event Action? HotkeysChanged;

	internal nint Handle { get; private set; }
	internal HotkeyBinding? AnswerBinding => registered.GetValueOrDefault((int)HotkeyAction.Answer);
	internal HotkeyBinding? ScreenshotBinding => registered.GetValueOrDefault((int)HotkeyAction.Screenshot);
	internal HotkeyBinding? RestartBinding => registered.GetValueOrDefault((int)HotkeyAction.Restart);
	internal HotkeyBinding? ExitBinding => registered.GetValueOrDefault((int)HotkeyAction.Exit);

	internal Win32MessageHost(
		AppSettings settings,
		bool enableScreenshot,
		string iconPath,
		Action<HotkeyAction, HotkeyBinding> onHotkey,
		Action<Point> onTrayLeftClick,
		Action<Point> onTrayRightClick,
		Action? onSessionEnding = null)
	{
		this.iconPath = iconPath;
		this.onHotkey = onHotkey;
		this.onTrayLeftClick = onTrayLeftClick;
		this.onTrayRightClick = onTrayRightClick;
		this.onSessionEnding = onSessionEnding;
		wndProcDelegate = WndProc;
		taskbarCreatedMessage = RegisterWindowMessageW("TaskbarCreated");

		var wc = new WndClassExW
		{
			Size = (uint)Marshal.SizeOf<WndClassExW>(),
			WndProc = Marshal.GetFunctionPointerForDelegate(wndProcDelegate),
			Instance = GetModuleHandleW(null),
			ClassName = WindowClassName
		};
		RegisterClassExW(ref wc);

		// Hidden top-level window (never shown) so Explorer's TaskbarCreated broadcast reaches WndProc.
		Handle = CreateWindowExW(
			WsExToolWindow | WsExNoActivate,
			WindowClassName,
			"OfflineAnswer",
			0,
			0, 0, 0, 0,
			0, 0, wc.Instance, 0);
		if (Handle == 0)
			throw new InvalidOperationException($"创建 Win32 消息窗口失败（错误 {Marshal.GetLastWin32Error()}）。");

		Rebind(settings, enableScreenshot);
		CreateTrayIcon();
	}

	private void CreateTrayIcon()
	{
		if (disposed || Handle == 0) return;
		if (trayIconHandle == 0 && File.Exists(iconPath))
		{
			var small = Win32Platform.SmallIconSize;
			trayIconHandle = LoadImageW(0, iconPath, ImageIcon, small.Width, small.Height, LrLoadFromFile);
		}
		if (trayIconHandle == 0)
		{
			trayIconHandle = LoadIconW(0, 32512); // Shared IDI_APPLICATION fallback.
			sharedIcon = trayIconHandle != 0;
		}
		var data = new NotifyIconDataW
		{
			Size = (uint)Marshal.SizeOf<NotifyIconDataW>(),
			Hwnd = Handle,
			Id = 1,
			Flags = NifMessage | NifIcon | NifTip,
			CallbackMessage = WmTrayCallback,
			Icon = trayIconHandle,
			Tip = currentTooltip
		};
		if (trayIconHandle != 0 && (Shell_NotifyIconW(NimAdd, ref data) || Shell_NotifyIconW(NimModify, ref data)))
		{
			trayCreated = true;
			if (trayRetryCount > 0) AppLog.Event("tray_recovered", new { attempts = trayRetryCount });
			trayRetryCount = 0;
			trayRetryTimer?.Stop();
			TrayReady?.Invoke();
			return;
		}

		trayCreated = false;
		if (++trayRetryCount == 1) AppLog.Event("tray_registration_pending");
		if (trayRetryTimer is null)
		{
			trayRetryTimer = new DispatcherTimer();
			trayRetryTimer.Tick += (_, _) => RefreshTray();
		}
		trayRetryTimer.Interval = RetryDelay(trayRetryCount);
		trayRetryTimer.Start();
	}

	internal void RefreshTray()
	{
		trayRetryTimer?.Stop();
		CreateTrayIcon();
	}

	internal void UpdateTrayTooltip(string tip)
	{
		if (!Dispatcher.UIThread.CheckAccess())
		{
			Dispatcher.UIThread.Post(() => UpdateTrayTooltip(tip));
			return;
		}
		currentTooltip = tip;
		if (!trayCreated || disposed) return;
		var data = new NotifyIconDataW
		{
			Size = (uint)Marshal.SizeOf<NotifyIconDataW>(),
			Hwnd = Handle,
			Id = 1,
			Flags = NifTip,
			Tip = tip
		};
		if (!Shell_NotifyIconW(NimModify, ref data)) RefreshTray();
	}

	internal void Rebind(AppSettings settings, bool enableScreenshot)
	{
		if (disposed) return;
		UnregisterAll();

		var answerConfigured = HotkeyBinding.Parse(settings.AnswerHotkey);
		var exitConfigured = HotkeyBinding.Parse(settings.ExitHotkey);
		var restartConfigured = HotkeyBinding.Parse(settings.RestartHotkey);
		var screenshotConfigured = enableScreenshot ? HotkeyBinding.Parse(settings.ScreenshotHotkey) : null;

		RegisterAvailable((int)HotkeyAction.Answer, "答题",
			Bindings(settings.AnswerHotkey, AnswerDefaults, [exitConfigured, restartConfigured, screenshotConfigured]));
		RegisterAvailable((int)HotkeyAction.Exit, "退出",
			Bindings(settings.ExitHotkey, ExitDefaults, [answerConfigured, restartConfigured, screenshotConfigured]));
		RegisterAvailable((int)HotkeyAction.Restart, "重启",
			Bindings(settings.RestartHotkey, RestartDefaults, [answerConfigured, exitConfigured, screenshotConfigured]));
		if (screenshotConfigured is { } shot)
		{
			RegisterAvailable((int)HotkeyAction.Screenshot, "截图", [shot]);
		}

		HotkeysChanged?.Invoke();
	}

	internal void SetRecording(bool active)
	{
		if (disposed || recording == active) return;
		recording = active;
		if (active)
		{
			foreach (var id in registered.Keys)
				NativeMethods.UnregisterHotKey(Handle, id);
			return;
		}
		var failed = new List<int>();
		foreach (var (id, binding) in registered)
		{
			if (!NativeMethods.RegisterHotKey(Handle, id, binding.Modifiers | NoRepeat, (uint)binding.Key))
			{
				AppLog.Event("hotkey_restore_failed", new { win32 = Marshal.GetLastWin32Error() });
				failed.Add(id);
			}
		}
		if (failed.Count > 0)
		{
			foreach (int id in failed)
				registered.Remove(id);
			HotkeysChanged?.Invoke();
		}
	}

	internal bool CanRegister(HotkeyBinding binding)
	{
		if (registered.Values.Any(current => current.Key == binding.Key && current.Modifiers == binding.Modifiers))
			return true;
		if (!NativeMethods.RegisterHotKey(Handle, ValidationId, binding.Modifiers | NoRepeat, (uint)binding.Key))
			return false;
		NativeMethods.UnregisterHotKey(Handle, ValidationId);
		return true;
	}

	private static HotkeyBinding[] Bindings(string configured, HotkeyBinding[] defaults, HotkeyBinding?[] reservedByOthers)
	{
		bool Reserved(HotkeyBinding candidate) =>
			reservedByOthers.Any(other => other is not null && other.Key == candidate.Key && other.Modifiers == candidate.Modifiers);

		HotkeyBinding[] fallbacks = defaults.Where(item => !Reserved(item)).ToArray();
		HotkeyBinding? binding = HotkeyBinding.Parse(configured);
		if (binding is null)
		{
			AppLog.Event("hotkey_invalid");
			return fallbacks;
		}
		return fallbacks.Where(item => item.Key != binding.Key || item.Modifiers != binding.Modifiers)
			.Prepend(binding).ToArray();
	}

	private void RegisterAvailable(int id, string action, HotkeyBinding[] bindings)
	{
		int error = 0;
		foreach (HotkeyBinding binding in bindings)
		{
			if (NativeMethods.RegisterHotKey(Handle, id, binding.Modifiers | NoRepeat, (uint)binding.Key))
			{
				registered[id] = binding;
				return;
			}
			error = Marshal.GetLastWin32Error();
		}
		AppLog.Event("hotkey_registration_failed", new { win32 = error });
	}

	private void UnregisterAll()
	{
		foreach (int id in registered.Keys)
			NativeMethods.UnregisterHotKey(Handle, id);
		registered.Clear();
	}

	private nint WndProc(nint hwnd, uint msg, nint wParam, nint lParam)
	{
		if (!disposed)
		{
			if (msg == WmQueryEndSession)
				return 1;
			if (msg == WmEndSession)
			{
				if (wParam != 0) onSessionEnding?.Invoke();
				return 0;
			}
			if (msg == WmHotkey && !recording)
			{
				int id = wParam.ToInt32();
				if (registered.TryGetValue(id, out var binding))
					onHotkey((HotkeyAction)id, binding);
				return 0;
			}
			if (msg == WmTrayCallback)
			{
				int code = lParam.ToInt32() & 0xFFFF;
				if (code == WmLButtonUp)
				{
					onTrayLeftClick(Win32Platform.CursorPosition);
					return 0;
				}
				if (code == WmRButtonUp || code == WmContextMenu)
				{
					onTrayRightClick(Win32Platform.CursorPosition);
					return 0;
				}
			}
			if (taskbarCreatedMessage != 0 && msg == taskbarCreatedMessage)
			{
				trayCreated = false;
				trayRetryCount = 0;
				CreateTrayIcon();
				return 0;
			}
		}
		return DefWindowProcW(hwnd, msg, wParam, lParam);
	}

	public void Dispose()
	{
		if (disposed) return;
		disposed = true;
		trayRetryTimer?.Stop();
		trayRetryTimer = null;
		UnregisterAll();
		if (trayCreated && Handle != 0)
		{
			var data = new NotifyIconDataW
			{
				Size = (uint)Marshal.SizeOf<NotifyIconDataW>(),
				Hwnd = Handle,
				Id = 1
			};
			Shell_NotifyIconW(NimDelete, ref data);
			trayCreated = false;
		}
		if (trayIconHandle != 0)
		{
			if (!sharedIcon) DestroyIcon(trayIconHandle);
			trayIconHandle = 0;
		}
		if (Handle != 0)
		{
			DestroyWindow(Handle);
			Handle = 0;
		}
		UnregisterClassW(WindowClassName, GetModuleHandleW(null));
	}

	[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
	private struct WndClassExW
	{
		public uint Size;
		public uint Style;
		public nint WndProc;
		public int ClsExtra;
		public int WndExtra;
		public nint Instance;
		public nint Icon;
		public nint Cursor;
		public nint Background;
		public string? MenuName;
		public string ClassName;
		public nint IconSm;
	}

	[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
	private struct NotifyIconDataW
	{
		public uint Size;
		public nint Hwnd;
		public uint Id;
		public uint Flags;
		public uint CallbackMessage;
		public nint Icon;
		[MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
		public string Tip;
		public uint State;
		public uint StateMask;
		[MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
		public string Info;
		public uint TimeoutOrVersion;
		[MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
		public string InfoTitle;
		public uint InfoFlags;
		public Guid GuidItem;
		public nint BalloonIcon;
	}

	[DllImport("user32.dll", CharSet = CharSet.Unicode)]
	private static extern uint RegisterWindowMessageW(string message);

	[DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
	private static extern ushort RegisterClassExW(ref WndClassExW wc);

	[DllImport("user32.dll", CharSet = CharSet.Unicode)]
	private static extern bool UnregisterClassW(string className, nint instance);

	[DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
	private static extern nint CreateWindowExW(
		uint exStyle, string className, string windowName, uint style,
		int x, int y, int width, int height, nint parent, nint menu, nint instance, nint param);

	[DllImport("user32.dll")]
	private static extern bool DestroyWindow(nint hwnd);

	[DllImport("user32.dll")]
	private static extern nint DefWindowProcW(nint hwnd, uint msg, nint wParam, nint lParam);

	[DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
	private static extern nint GetModuleHandleW(string? moduleName);

	[DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
	private static extern nint LoadImageW(nint instance, string name, uint type, int cx, int cy, uint loadFlags);

	[DllImport("user32.dll")]
	private static extern bool DestroyIcon(nint icon);

	[DllImport("user32.dll", ExactSpelling = true)]
	private static extern nint LoadIconW(nint instance, nint name);

	[DllImport("shell32.dll", CharSet = CharSet.Unicode)]
	private static extern bool Shell_NotifyIconW(uint message, ref NotifyIconDataW data);
}
