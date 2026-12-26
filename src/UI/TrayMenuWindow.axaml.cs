using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using System.Drawing;

namespace OfflineAnswer;

public sealed partial class TrayMenuWindow : Window
{
	private const double LogicalW = 240;
	private const double LogicalH = 222;
	private const double SideGapDip = 8;
	private const double OuterPaddingDip = 6;
	private const double TopInsetDip = 6;

	private readonly Action<System.Drawing.Point> showAnswer;
	private readonly Action<Rectangle> showSettings;
	private readonly Action<bool> shutdown;
	private readonly ModelPicker picker;

	private readonly Button[] mainButtons;
	private Rectangle bounds;
	private System.Drawing.Point lastAnchor;
	private string lastStatus = "正在准备";
	private double currentScale = 1.0;
	private SubmenuSide currentPreferredSide = SubmenuSide.Right;

	private ModelPopupWindow? submenu;
	private bool inSameFrameModels;
	private List<Button> sameFrameButtons = [];
	private bool suppressDismiss;
	private DispatcherTimer? deactivateTimer;
	private bool closing;

	internal TrayMenuWindow(
		Action<System.Drawing.Point> showAnswer,
		Action<Rectangle> showSettings,
		Action<bool> shutdown,
		ModelPicker picker)
	{
		this.showAnswer = showAnswer;
		this.showSettings = showSettings;
		this.shutdown = shutdown;
		this.picker = picker;

		InitializeComponent();
		NativeGlassWindow.Configure(this);

		mainButtons = [ShowAnswer, Models, Settings, Restart, Quit];

		picker.Changed += UpdateModeSummary;
		ActualThemeVariantChanged += (_, _) => UpdateStatus(lastStatus);
		UpdateModeSummary();

		Deactivated += (_, _) => ScheduleDeactivateCheck();
		Closing += (_, e) =>
		{
			if (closing) return;
			e.Cancel = true;
			HideAll();
		};
		AddHandler(PointerPressedEvent, OnOwnerPointerPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
		AddHandler(KeyDownEvent, OnKey, RoutingStrategies.Tunnel);
	}

	internal void ShowAt(System.Drawing.Point anchor, string status)
	{
		HideSubmenu(immediate: true, returnFocus: false);
		ExitSameFrameModels(focusModels: false);

		lastAnchor = anchor;
		var area = Win32Platform.GetWorkingAreaFromPoint(anchor);
		currentScale = Win32Platform.GetScaleFromPoint(anchor);
		var avoid = Win32Platform.GetAvoidPanelBounds(area, anchor);
		int gap = Win32Platform.Pixels(SideGapDip, currentScale);
		int w = Win32Platform.Pixels(LogicalW, currentScale);
		int h = Win32Platform.Pixels(LogicalH, currentScale);
		bounds = MenuPlacement.MenuBounds(area, avoid, anchor, new System.Drawing.Size(w, h), gap, preferAbove: true);

		currentPreferredSide = MenuPlacement.PreferredTraySide(
			area,
			bounds,
			Win32Platform.Pixels(ModelMenuContent.PopupWidthDip, currentScale),
			gap,
			Win32Platform.Pixels(OuterPaddingDip, currentScale));

		UpdateModeSummary();
		UpdateStatus(status);

		Position = new PixelPoint(bounds.X, bounds.Y);
		Width = LogicalW;
		Height = LogicalH;

		Show();
		Activate();
		if (TryGetPlatformHandle()?.Handle is nint hwnd && hwnd != 0)
			Win32Platform.BringToForeground(hwnd);
	}

	private void ScheduleDeactivateCheck()
	{
		if (closing || !IsVisible || suppressDismiss) return;
		deactivateTimer?.Stop();
		deactivateTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(35) };
		deactivateTimer.Tick += (_, _) =>
		{
			deactivateTimer?.Stop();
			if (closing || !IsVisible || suppressDismiss) return;
			bool popupActive = submenu is { IsVisible: true, IsPopupClosing: false, IsActive: true };
			if (!IsActive && !popupActive)
				HideAll();
		};
		deactivateTimer.Start();
	}

	private void HideAll()
	{
		deactivateTimer?.Stop();
		HideSubmenu(immediate: true, returnFocus: false);
		ExitSameFrameModels(focusModels: false);
		if (IsVisible) Hide();
	}

	private void HideSubmenu(bool immediate, bool returnFocus)
	{
		if (submenu is not { } open) return;
		submenu = null;
		picker.UntrackPopup(open);
		Models.Classes.Remove("expanded");
		if (immediate) open.ForceCloseImmediate();
		else open.Dismiss(returnFocus ? PopupCloseReason.Escape : PopupCloseReason.Outside, immediate: false);
	}

	private Rectangle GetActualWindowBounds(out double scale)
	{
		nint hwnd = TryGetPlatformHandle()?.Handle ?? 0;
		scale = hwnd != 0 ? Win32Platform.GetScaleFromWindow(hwnd) : currentScale;
		if (scale <= 0) scale = currentScale > 0 ? currentScale : 1.0;
		if (hwnd != 0 && Win32Platform.TryGetWindowBounds(hwnd, out var rect))
			return rect;
		return bounds;
	}

	private void OnOwnerPointerPressed(object? sender, PointerPressedEventArgs e)
	{
		if (submenu is not { IsPopupClosing: false }) return;
		if (e.Source is Visual src)
		{
			foreach (var btn in mainButtons)
			{
				if (IsVisualDescendant(src, btn))
					return;
			}
		}
		HideSubmenu(immediate: false, returnFocus: false);
		e.Handled = true;
	}

	private static bool IsVisualDescendant(Visual? visual, Visual ancestor)
	{
		for (var cur = visual; cur != null; cur = cur.Parent as Visual)
		{
			if (ReferenceEquals(cur, ancestor))
				return true;
		}
		return false;
	}

	private void UpdateModeSummary()
	{
		string label = picker.Label;
		ModeValue.Text = label;
		AutomationProperties.SetName(Models, $"答题模式，当前 {label}");
	}

	internal void UpdateStatus(string status)
	{
		lastStatus = status;
		Status.Text = status;
		string key = status switch
		{
			"已就绪" => "OAPositive",
			"正在答题" or "正在准备" => "OAAccent",
			"截图键不可用" or "未复制 · 剪贴板已更新" or "截图未启用" => "OAWarning",
			"启动失败" or "答题失败" or "复制失败" or "截图失败" => "OAError",
			_ when status.StartsWith("切换失败") => "OAWarning",
			_ => "OAMuted"
		};
		Dot.Fill = AppResources.Brush(this, key);
	}

	private void OpenModelsClick(object? sender, RoutedEventArgs e)
	{
		OpenModels(openedByKeyboard: false);
	}

	private void OpenModels(bool openedByKeyboard)
	{
		if (submenu != null)
		{
			HideSubmenu(immediate: false, returnFocus: openedByKeyboard);
			return;
		}

		var parentRect = GetActualWindowBounds(out double scale);
		currentScale = scale;
		var area = Win32Platform.GetWorkingAreaFromPoint(new System.Drawing.Point(
			parentRect.Left + parentRect.Width / 2,
			parentRect.Top + parentRect.Height / 2));
		var options = ModelPicker.BuildOptions(picker.Current, enabled: !picker.IsBusy);
		double desiredHDip = ModelMenuContent.EstimateModelPanelHeight(
			options.Count,
			includeManage: true,
			hasBackHeader: false,
			scale: scale,
			hasCardBorder: true);

		Rectangle triggerRect;
		if (Models.Bounds.Height > 0 && Models.IsEffectivelyVisible && TopLevel.GetTopLevel(Models) != null)
		{
			var screenTopLeft = Models.PointToScreen(new Avalonia.Point(0, 0));
			var screenBotRight = Models.PointToScreen(new Avalonia.Point(Models.Bounds.Width, Models.Bounds.Height));
			triggerRect = new Rectangle(parentRect.X, screenTopLeft.Y, parentRect.Width, Math.Max(1, screenBotRight.Y - screenTopLeft.Y));
		}
		else
		{
			var triggerOrigin = Models.TranslatePoint(new Avalonia.Point(0, 0), this) ?? new Avalonia.Point(OuterPaddingDip, 50);
			int trigTopPx = parentRect.Y + Win32Platform.Pixels(triggerOrigin.Y, scale);
			int trigH = Win32Platform.Pixels(Models.Bounds.Height > 0 ? Models.Bounds.Height : 32, scale);
			triggerRect = new Rectangle(parentRect.X, trigTopPx, parentRect.Width, trigH);
		}

		var popupSizePx = new System.Drawing.Size(
			Win32Platform.Pixels(ModelMenuContent.PopupWidthDip, scale),
			Win32Platform.Pixels(desiredHDip, scale));

		var placement = MenuPlacement.SideSubmenuBounds(
			area,
			parentRect,
			triggerRect,
			popupSizePx,
			Win32Platform.Pixels(SideGapDip, scale),
			Win32Platform.Pixels(OuterPaddingDip, scale),
			Win32Platform.Pixels(TopInsetDip, scale));

		if (placement.Side == SubmenuSide.SameFrame)
		{
			EnterSameFrameModels(options, openedByKeyboard);
			return;
		}

		currentPreferredSide = placement.Side;
		Models.Classes.Add("expanded");

		bool left = placement.Side == SubmenuSide.Left;
		double originX = left ? 1.0 : 0.0;
		double dx = left ? 5.0 : -5.0;
		Key inwardKey = left ? Key.Right : Key.Left;

		ModelPopupWindow? created = null;
		created = ModelPopupWindow.CreateModelPopup(
			options,
			includeManage: true,
			placement.Bounds,
			scale,
			originX,
			placement.OriginYRatio,
			dx,
			startDy: 0,
			inwardKey,
			this,
			onSelect: item => ApplyChoice(item),
			onManage: () =>
			{
				HideAll();
				picker.OpenManage(picker.Current.OnlineMode);
			},
			onProgress: null,
			onClosed: reason =>
			{
				if (submenu == created) submenu = null;
				if (created != null) picker.UntrackPopup(created);
				Models.Classes.Remove("expanded");
				if (IsVisible && reason is PopupCloseReason.Escape or PopupCloseReason.CommitKeyboard)
				{
					Activate();
					Models.Focus(NavigationMethod.Directional);
				}
				else if (IsVisible && reason is PopupCloseReason.TabNext or PopupCloseReason.TabPrevious)
				{
					Activate();
					var next = KeyboardNavigationHandler.GetNext(
						Models,
						reason == PopupCloseReason.TabPrevious ? NavigationDirection.Previous : NavigationDirection.Next);
					(next ?? Models).Focus(NavigationMethod.Tab);
				}
				else
				{
					ScheduleDeactivateCheck();
				}
			});

		created.Deactivated += (_, _) => ScheduleDeactivateCheck();
		submenu = created;
		picker.TrackPopup(created);
		created.ShowPopup(this, openedByKeyboard);
	}

	private void EnterSameFrameModels(IReadOnlyList<ModelChoiceItem> options, bool openedByKeyboard)
	{
		inSameFrameModels = true;
		var content = ModelMenuContent.BuildModelPanel(
			options,
			includeManage: true,
			backTitle: "答题模式",
			maxHeightDip: LogicalH,
			this,
			onSelect: item => ApplyChoice(item),
			onManage: () =>
			{
				HideAll();
				picker.OpenManage(picker.Current.OnlineMode);
			},
			onBack: () => ExitSameFrameModels(focusModels: true),
			out var buttons,
			out var selectedBtn,
			out var scrollViewer);

		sameFrameButtons = buttons;
		InsideModelsHost.Content = content;
		MainPanel.IsVisible = false;
		InsideModelsHost.IsVisible = true;

		ModelMenuContent.EnsureItemVisibleAndFocused(
			scrollViewer,
			selectedBtn ?? buttons.FirstOrDefault(),
			focusForKeyboard: openedByKeyboard,
			isStillValid: () => inSameFrameModels && ReferenceEquals(InsideModelsHost.Content, content));
	}

	private void ExitSameFrameModels(bool focusModels)
	{
		if (!inSameFrameModels) return;
		inSameFrameModels = false;
		InsideModelsHost.IsVisible = false;
		InsideModelsHost.Content = null;
		sameFrameButtons.Clear();
		MainPanel.IsVisible = true;
		if (focusModels && IsVisible)
			Models.Focus(NavigationMethod.Directional);
	}

	private void ApplyChoice(ModelChoiceItem item)
	{
		suppressDismiss = true;
		try
		{
			if (item.IsSelected)
			{
				HideAll();
				return;
			}
			string? error = picker.Select(item.TargetSettings);
			HideAll();
			if (error != null)
				picker.OpenManage(item.IsOnline, error);
		}
		finally
		{
			suppressDismiss = false;
		}
	}

	private void OnKey(object? sender, KeyEventArgs e)
	{
		if (inSameFrameModels)
		{
			if (e.Key is Key.Escape or Key.Left)
			{
				e.Handled = true;
				ExitSameFrameModels(focusModels: true);
				return;
			}
			if (e.Key == Key.Tab)
			{
				e.Handled = true;
				bool shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
				ExitSameFrameModels(focusModels: false);
				int modelIdx = Array.IndexOf(mainButtons, Models);
				int targetIdx = (modelIdx + (shift ? -1 : 1) + mainButtons.Length) % mainButtons.Length;
				mainButtons[targetIdx].Focus(NavigationMethod.Tab);
				return;
			}
			if (e.Key is Key.Up or Key.Down && sameFrameButtons.Count > 0)
			{
				e.Handled = true;
				MoveFocus(sameFrameButtons, e.Key == Key.Down ? 1 : -1);
			}
			return;
		}

		if (e.Key == Key.Escape)
		{
			e.Handled = true;
			if (submenu != null)
				HideSubmenu(immediate: true, returnFocus: true);
			else
				HideAll();
			return;
		}

		if (e.Key is Key.Up or Key.Down)
		{
			e.Handled = true;
			MoveFocus(mainButtons, e.Key == Key.Down ? 1 : -1);
			return;
		}

		var focused = FocusManager?.GetFocusedElement();
		Key outwardKey = currentPreferredSide == SubmenuSide.Left ? Key.Left : Key.Right;
		if (focused == Models && (e.Key == outwardKey || e.Key == Key.Enter || e.Key == Key.Space))
		{
			e.Handled = true;
			OpenModels(openedByKeyboard: true);
		}
	}

	private void MoveFocus(IReadOnlyList<Button> list, int delta)
	{
		var enabled = list.Where(b => b.IsEnabled).ToList();
		if (enabled.Count == 0) return;
		var focused = FocusManager?.GetFocusedElement() as Button;
		int idx = focused != null ? enabled.IndexOf(focused) : -1;
		int next = idx < 0
			? (delta > 0 ? 0 : enabled.Count - 1)
			: (idx + delta + enabled.Count) % enabled.Count;
		enabled[next].BringIntoView();
		enabled[next].Focus(NavigationMethod.Directional);
	}

	private void OpenAnswer(object? sender, RoutedEventArgs e)
	{
		HideAll();
		showAnswer(lastAnchor);
	}

	private void OpenSettings(object? sender, RoutedEventArgs e)
	{
		var actual = GetActualWindowBounds(out _);
		HideAll();
		showSettings(actual);
	}

	private void OnRestart(object? sender, RoutedEventArgs e) => shutdown(true);
	private void OnExit(object? sender, RoutedEventArgs e) => shutdown(false);

	internal void DisposeMenu()
	{
		closing = true;
		deactivateTimer?.Stop();
		HideSubmenu(immediate: true, returnFocus: false);
		picker.Changed -= UpdateModeSummary;
		Close();
	}
}
