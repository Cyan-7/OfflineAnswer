using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace OfflineAnswer;

internal enum PopupCloseReason
{
	Outside,
	Escape,
	CommitKeyboard,
	CommitPointer,
	TabNext,
	TabPrevious
}

internal sealed record CommandMenuItem(string Label, bool IsSeparator = false, bool IsEnabled = true, Action? OnClick = null);

// Shared row & layout builder used by both floating ModelPopupWindow and Tray's locked same-frame fallback.
internal static class ModelMenuContent
{
	internal const double PopupWidthDip = 240;
	internal const double PopupMaxHeightDip = 382;
	internal const double PopupPaddingDip = 6;
	internal const double RowHeightDip = 32;
	internal const double DividerTotalDip = 11; // 1 + 5 + 5
	internal const double CardBorderDip = 1.0;

	internal static Control BuildModelPanel(
		IReadOnlyList<ModelChoiceItem> items,
		bool includeManage,
		string? backTitle,
		double maxHeightDip,
		StyledElement themeHost,
		Action<ModelChoiceItem> onSelect,
		Action? onManage,
		Action? onBack,
		out List<Button> focusableButtons,
		out Button? selectedButton,
		out ScrollViewer scrollViewer)
	{
		focusableButtons = [];
		selectedButton = null;

		var root = new Grid
		{
			Margin = new Thickness(0, PopupPaddingDip, 0, PopupPaddingDip),
			RowDefinitions = new RowDefinitions("Auto,Auto,*,Auto,Auto")
		};

		if (!string.IsNullOrEmpty(backTitle))
		{
			var backBtn = new Button
			{
				Classes = { "MenuRow" },
				Height = RowHeightDip,
				MinHeight = RowHeightDip,
				Margin = new Thickness(PopupPaddingDip, 0),
				Content = CreateBackRowContent(backTitle)
			};
			AutomationProperties.SetName(backBtn, $"返回，{backTitle}");
			backBtn.Click += (_, _) => onBack?.Invoke();
			Grid.SetRow(backBtn, 0);
			root.Children.Add(backBtn);
			focusableButtons.Add(backBtn);

			var topRule = CreateRule(horizontalMargin: PopupPaddingDip + 10);
			Grid.SetRow(topRule, 1);
			root.Children.Add(topRule);
		}

		if (includeManage)
		{
			var bottomRule = CreateRule(horizontalMargin: PopupPaddingDip + 10);
			Grid.SetRow(bottomRule, 3);
			root.Children.Add(bottomRule);
		}

		var listStack = new StackPanel
		{
			Margin = new Thickness(PopupPaddingDip, 0),
			Spacing = 0
		};
		scrollViewer = new ScrollViewer
		{
			HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
			VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
			Content = listStack
		};
		Grid.SetRow(scrollViewer, 2);
		root.Children.Add(scrollViewer);

		if (items.Count == 0)
		{
			var empty = new TextBlock
			{
				Text = "暂无可用模型",
				FontSize = 13,
				VerticalAlignment = VerticalAlignment.Center,
				Margin = new Thickness(10, 0),
				Height = RowHeightDip
			};
			AppResources.BindBrush(empty, TextBlock.ForegroundProperty, "OAMuted");
			listStack.Children.Add(empty);
		}
		else
		{
			foreach (var item in items)
			{
				var rowBtn = CreateChoiceRow(item, onSelect);
				listStack.Children.Add(rowBtn);
				if (item.IsEnabled)
				{
					focusableButtons.Add(rowBtn);
					if (item.IsSelected)
						selectedButton = rowBtn;
				}
			}
		}

		if (includeManage)
		{
			var manageLabel = new TextBlock
			{
				Text = "管理模型…",
				FontSize = 14,
				VerticalAlignment = VerticalAlignment.Center
			};
			AppResources.BindBrush(manageLabel, TextBlock.ForegroundProperty, "OAInk");

			var manageBtn = new Button
			{
				Classes = { "MenuRow" },
				Height = RowHeightDip,
				MinHeight = RowHeightDip,
				Margin = new Thickness(PopupPaddingDip, 0),
				Padding = new Thickness(28, 0, 10, 0),
				Content = manageLabel
			};
			AutomationProperties.SetName(manageBtn, "管理模型");
			manageBtn.Click += (_, _) => onManage?.Invoke();
			Grid.SetRow(manageBtn, 4);
			root.Children.Add(manageBtn);
			focusableButtons.Add(manageBtn);
		}

		return root;
	}

	internal static double EstimateModelPanelHeight(
		int itemCount,
		bool includeManage,
		bool hasBackHeader,
		double scale = 1.0,
		bool hasCardBorder = true)
	{
		double s = scale > 0 ? scale : 1.0;
		double borderV = hasCardBorder ? 2.0 * LayoutHelper.RoundLayoutValue(CardBorderDip, s) : 0.0;
		double padV = 2.0 * LayoutHelper.RoundLayoutValue(PopupPaddingDip, s);
		double ruleV = LayoutHelper.RoundLayoutValue(1.0, s) + 2.0 * LayoutHelper.RoundLayoutValue(5.0, s);
		double rowV = LayoutHelper.RoundLayoutValue(RowHeightDip, s);
		int rows = Math.Max(1, itemCount);
		double h = borderV + padV + rows * rowV;
		if (hasBackHeader) h += rowV + ruleV;
		if (includeManage) h += ruleV + rowV;
		double maxH = LayoutHelper.RoundLayoutValue(PopupMaxHeightDip, s);
		return Math.Min(maxH, h);
	}

	internal static Control BuildCommandPanel(
		IReadOnlyList<CommandMenuItem> items,
		StyledElement themeHost,
		Action<CommandMenuItem> onInvoke,
		out List<Button> focusableButtons)
	{
		focusableButtons = [];
		var stack = new StackPanel
		{
			Margin = new Thickness(PopupPaddingDip),
			Spacing = 0
		};

		foreach (var item in items)
		{
			if (item.IsSeparator)
			{
				stack.Children.Add(CreateRule());
				continue;
			}
			var label = new TextBlock
			{
				Text = item.Label,
				FontSize = 14,
				VerticalAlignment = VerticalAlignment.Center,
				TextTrimming = TextTrimming.CharacterEllipsis
			};
			AppResources.BindBrush(label, TextBlock.ForegroundProperty, "OAInk");

			var btn = new Button
			{
				Classes = { "MenuRow" },
				Height = RowHeightDip,
				MinHeight = RowHeightDip,
				IsEnabled = item.IsEnabled,
				Content = label
			};
			AutomationProperties.SetName(btn, item.Label);
			btn.Click += (_, _) => onInvoke(item);
			stack.Children.Add(btn);
			if (item.IsEnabled)
				focusableButtons.Add(btn);
		}

		return stack;
	}

	internal static double EstimateCommandPanelHeight(
		IReadOnlyList<CommandMenuItem> items,
		double scale = 1.0,
		bool hasCardBorder = true)
	{
		double s = scale > 0 ? scale : 1.0;
		double borderV = hasCardBorder ? 2.0 * LayoutHelper.RoundLayoutValue(CardBorderDip, s) : 0.0;
		double padV = 2.0 * LayoutHelper.RoundLayoutValue(PopupPaddingDip, s);
		double ruleV = LayoutHelper.RoundLayoutValue(1.0, s) + 2.0 * LayoutHelper.RoundLayoutValue(5.0, s);
		double rowV = LayoutHelper.RoundLayoutValue(RowHeightDip, s);
		double h = borderV + padV;
		foreach (var item in items)
			h += item.IsSeparator ? ruleV : rowV;
		return h;
	}

	internal static void EnsureItemVisibleAndFocused(
		ScrollViewer? scrollViewer,
		Control? target,
		bool focusForKeyboard,
		Func<bool>? isStillValid = null)
	{
		if (target == null) return;
		if (scrollViewer == null)
		{
			if (focusForKeyboard && (isStillValid?.Invoke() ?? true))
				target.Focus(NavigationMethod.Directional);
			return;
		}

		bool applied = false;
		void ApplyIfReady()
		{
			if (applied) return;
			if (isStillValid != null && !isStillValid())
			{
				applied = true;
				scrollViewer.LayoutUpdated -= OnLayout;
				return;
			}
			if (scrollViewer.Viewport.Height <= 0 || scrollViewer.Extent.Height <= 0 || target.Bounds.Height <= 0)
				return;

			applied = true;
			scrollViewer.LayoutUpdated -= OnLayout;

			double itemTop = target.Bounds.Top;
			double itemBottom = target.Bounds.Bottom;
			double viewH = scrollViewer.Viewport.Height;
			double maxOff = Math.Max(0, scrollViewer.Extent.Height - viewH);
			if (maxOff > 0 && (itemTop < scrollViewer.Offset.Y || itemBottom > scrollViewer.Offset.Y + viewH))
			{
				double targetY = Math.Clamp(itemTop - (viewH - target.Bounds.Height) / 2.0, 0.0, maxOff);
				scrollViewer.Offset = new Vector(0, targetY);
			}
			target.BringIntoView();
			if (focusForKeyboard)
				target.Focus(NavigationMethod.Directional);
		}

		void OnLayout(object? sender, EventArgs e) => ApplyIfReady();

		ApplyIfReady();
		if (!applied)
		{
			scrollViewer.LayoutUpdated += OnLayout;
			Dispatcher.UIThread.Post(ApplyIfReady, DispatcherPriority.Loaded);
		}
	}

	private static Border CreateRule(double horizontalMargin = 10)
	{
		var rule = new Border
		{
			Classes = { "MenuRule" },
			Height = 1,
			Margin = new Thickness(horizontalMargin, 5)
		};
		AppResources.BindBrush(rule, Border.BackgroundProperty, "OARule");
		return rule;
	}

	private static Grid CreateBackRowContent(string title)
	{
		var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 6 };
		var arrow = Icons.Left("OAMuted");
		var text = new TextBlock
		{
			Text = title,
			FontSize = 14,
			FontWeight = FontWeight.SemiBold,
			VerticalAlignment = VerticalAlignment.Center
		};
		AppResources.BindBrush(text, TextBlock.ForegroundProperty, "OAInk");
		grid.Children.Add(arrow);
		Grid.SetColumn(text, 1);
		grid.Children.Add(text);
		return grid;
	}

	private static Button CreateChoiceRow(
		ModelChoiceItem item,
		Action<ModelChoiceItem> onSelect)
	{
		var tick = Icons.Tick("OAAccentText");
		tick.Opacity = item.IsSelected ? 1.0 : 0.0;
		tick.HorizontalAlignment = HorizontalAlignment.Left;

		var nameText = new TextBlock
		{
			Text = item.Name,
			FontSize = 14,
			TextTrimming = TextTrimming.CharacterEllipsis,
			VerticalAlignment = VerticalAlignment.Center,
			Margin = new Thickness(0, 0, 8, 0)
		};
		AppResources.BindBrush(nameText, TextBlock.ForegroundProperty, "OAInk");

		var sourceText = new TextBlock
		{
			Text = item.SourceLabel,
			FontSize = 12,
			VerticalAlignment = VerticalAlignment.Center
		};
		AppResources.BindBrush(sourceText, TextBlock.ForegroundProperty, "OAMuted");

		var rowGrid = new Grid
		{
			ColumnDefinitions = new ColumnDefinitions("18,*,Auto")
		};
		rowGrid.Children.Add(tick);
		Grid.SetColumn(nameText, 1);
		rowGrid.Children.Add(nameText);
		Grid.SetColumn(sourceText, 2);
		rowGrid.Children.Add(sourceText);

		var btn = new Button
		{
			Classes = { "MenuRow" },
			Height = RowHeightDip,
			MinHeight = RowHeightDip,
			IsEnabled = item.IsEnabled,
			Content = rowGrid
		};
		ToolTip.SetTip(btn, $"{item.Name}（{item.SourceLabel}）");
		AutomationProperties.SetName(btn, item.IsSelected
			? $"{item.Name}，{item.SourceLabel}，已选中"
			: $"{item.Name}，{item.SourceLabel}");
		btn.Click += (_, _) => onSelect(item);
		return btn;
	}
}

// Borderless glass floating popup used for Tray side submenu, AnswerWindow/Settings dropdowns, and More menu.
// The backdrop occupies exactly the menu rect. Its external shadow is click-through.
internal sealed class ModelPopupWindow : Window
{
	private const double OpenTransformMs = 200;
	private const double OpenOpacityMs = 150;

	private readonly Border card;
	private readonly TranslateTransform shift = new();
	private readonly ScaleTransform scale = new(1, 1);
	private readonly List<Button> focusableButtons;
	private readonly Button? initialFocusButton;
	private readonly ScrollViewer? scrollViewer;
	private readonly double startDx;
	private readonly double startDy;
	private readonly GlassShadow? shadow;
	private readonly Key? inwardCloseKey;
	private readonly Action<double>? onProgress;

	private SpringDriver? driver;
	private double openElapsedMs;
	private PopupCloseReason closeReason = PopupCloseReason.Outside;
	private bool isClosing;
	private bool openedByKeyboard;

	internal bool IsPopupClosing => isClosing;

	internal static ModelPopupWindow CreateModelPopup(
		IReadOnlyList<ModelChoiceItem> items,
		bool includeManage,
		System.Drawing.Rectangle cardBoundsPx,
		double scale,
		double originXRatio,
		double originYRatio,
		double startDx,
		double startDy,
		Key? inwardCloseKey,
		StyledElement themeHost,
		Action<ModelChoiceItem> onSelect,
		Action? onManage,
		Action<double>? onProgress = null,
		Action<PopupCloseReason>? onClosed = null)
	{
		ModelPopupWindow? popup = null;
		double cardW = cardBoundsPx.Width / scale;
		double cardH = cardBoundsPx.Height / scale;

		var content = ModelMenuContent.BuildModelPanel(
			items,
			includeManage,
			backTitle: null,
			maxHeightDip: cardH,
			themeHost,
			item =>
			{
				if (popup == null || popup.isClosing) return;
				var reason = popup.openedByKeyboard ? PopupCloseReason.CommitKeyboard : PopupCloseReason.CommitPointer;
				popup.Dismiss(reason);
				onSelect(item);
			},
			() =>
			{
				if (popup == null || popup.isClosing) return;
				popup.Dismiss(PopupCloseReason.Outside);
				onManage?.Invoke();
			},
			onBack: null,
			out var buttons,
			out var selectedBtn,
			out var scroll);

		popup = new ModelPopupWindow(
			content,
			buttons,
			selectedBtn ?? buttons.FirstOrDefault(),
			scroll,
			cardBoundsPx,
			scale,
			originXRatio,
			originYRatio,
			startDx,
			startDy,
			inwardCloseKey,
			themeHost,
			onProgress,
			onClosed);
		return popup;
	}

	internal static ModelPopupWindow CreateCommandPopup(
		IReadOnlyList<CommandMenuItem> items,
		System.Drawing.Rectangle cardBoundsPx,
		double scale,
		double originXRatio,
		double originYRatio,
		double startDy,
		StyledElement themeHost,
		Action<PopupCloseReason>? onClosed = null)
	{
		ModelPopupWindow? popup = null;
		var content = ModelMenuContent.BuildCommandPanel(
			items,
			themeHost,
			item =>
			{
				if (popup == null || popup.isClosing) return;
				var reason = popup.openedByKeyboard ? PopupCloseReason.CommitKeyboard : PopupCloseReason.CommitPointer;
				popup.Dismiss(reason);
				item.OnClick?.Invoke();
			},
			out var buttons);

		popup = new ModelPopupWindow(
			content,
			buttons,
			buttons.FirstOrDefault(),
			scrollViewer: null,
			cardBoundsPx,
			scale,
			originXRatio,
			originYRatio,
			startDx: 0,
			startDy,
			inwardCloseKey: null,
			themeHost,
			onProgress: null,
			onClosed);
		return popup;
	}

	private ModelPopupWindow(
		Control content,
		List<Button> focusableButtons,
		Button? initialFocusButton,
		ScrollViewer? scrollViewer,
		System.Drawing.Rectangle cardBoundsPx,
		double windowScale,
		double originXRatio,
		double originYRatio,
		double startDx,
		double startDy,
		Key? inwardCloseKey,
		StyledElement themeHost,
		Action<double>? onProgress,
		Action<PopupCloseReason>? onClosedNotify)
	{
		this.focusableButtons = focusableButtons;
		this.initialFocusButton = initialFocusButton;
		this.scrollViewer = scrollViewer;
		this.startDx = startDx;
		this.startDy = startDy;
		this.inwardCloseKey = inwardCloseKey;
		this.onProgress = onProgress;

		Width = cardBoundsPx.Width / windowScale;
		Height = cardBoundsPx.Height / windowScale;
		Position = new PixelPoint(cardBoundsPx.X, cardBoundsPx.Y);

		SystemDecorations = SystemDecorations.None;
		CanResize = false;
		ShowInTaskbar = false;
		Topmost = true;
		Background = Brushes.Transparent;

		bool highContrast = Win32Platform.IsHighContrastEnabled();
		bool useSolid = highContrast || !Win32Platform.IsTransparencyEnabled();
		if (useSolid) TransparencyLevelHint = [WindowTransparencyLevel.Transparent];
		else NativeGlassWindow.ConfigureBlur(this);
		if (!highContrast) shadow = new GlassShadow(this) { Opacity = 0 };
		if (highContrast)
			NativeGlassWindow.ApplySolidOrHighContrastResources(this, highContrast: true, useSolid: true);

		var groupTransform = new TransformGroup();
		groupTransform.Children.Add(scale);
		groupTransform.Children.Add(shift);

		// Animate content inside the stationary native blur, keeping the edge aligned.
		content.RenderTransformOrigin = new RelativePoint(originXRatio, originYRatio, RelativeUnit.Relative);
		content.RenderTransform = groupTransform;
		card = new Border
		{
			CornerRadius = new CornerRadius(Win32Platform.GlassCornerRadiusDip),
			BorderThickness = new Thickness(1),
			ClipToBounds = true,
			Opacity = 0,
			Child = content
		};
		AppResources.BindBrush(card, Border.BackgroundProperty, useSolid ? "OAGroup" : "OAGlassTint");
		AppResources.BindBrush(card, Border.BorderBrushProperty, "OARule");

		Content = card;

		Closed += (_, _) =>
		{
			isClosing = true;
			driver?.Stop();
			onClosedNotify?.Invoke(closeReason);
		};
		AddHandler(KeyDownEvent, OnPopupKeyDown, RoutingStrategies.Tunnel);
	}

	internal void ShowPopup(Window owner, bool openedByKeyboard)
	{
		this.openedByKeyboard = openedByKeyboard;
		Show(owner);
		if (isClosing) return;
		shadow?.Attach();
		if (openedByKeyboard)
			Activate();

		ModelMenuContent.EnsureItemVisibleAndFocused(
			scrollViewer,
			initialFocusButton,
			focusForKeyboard: openedByKeyboard,
			isStillValid: () => !isClosing);

		if (isClosing) return;
		if (openedByKeyboard || Win32Platform.IsReducedMotionEnabled())
			ApplyFrame(1, 1);
		else
		{
			driver = new SpringDriver(this, TickOpen);
			driver.Kick();
		}
	}

	internal void Dismiss(PopupCloseReason reason = PopupCloseReason.Outside)
	{
		if (isClosing) return;
		isClosing = true;
		closeReason = reason;
		driver?.Stop();

		// The native blur ignores card opacity. Close the popup and its owned
		// shadow together before running a command. Hiding detaches the shadow.
		Close();
	}

	private bool TickOpen(double dt)
	{
		openElapsedMs += dt * 1000.0;
		double transform = Math.Clamp(openElapsedMs / OpenTransformMs, 0, 1);
		double opacity = Math.Clamp(openElapsedMs / OpenOpacityMs, 0, 1);
		ApplyFrame(CubicBezier02310321(transform), EaseOut(opacity));
		return transform < 1 || opacity < 1;
	}

	private void ApplyFrame(double tp, double op)
	{
		double s = 0.97 + 0.03 * tp;
		scale.ScaleX = s;
		scale.ScaleY = s;
		shift.X = startDx * (1.0 - tp);
		shift.Y = startDy * (1.0 - tp);
		card.Opacity = op;
		if (shadow != null) shadow.Opacity = op;
		onProgress?.Invoke(tp);
	}

	private void OnPopupKeyDown(object? sender, KeyEventArgs e)
	{
		if (isClosing) return;

		if (e.Key == Key.Escape || (inwardCloseKey.HasValue && e.Key == inwardCloseKey.Value))
		{
			e.Handled = true;
			Dismiss(PopupCloseReason.Escape);
			return;
		}
		if (e.Key == Key.Tab)
		{
			e.Handled = true;
			Dismiss(e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? PopupCloseReason.TabPrevious : PopupCloseReason.TabNext);
			return;
		}
		if (e.Key is Key.Up or Key.Down && focusableButtons.Count > 0)
		{
			e.Handled = true;
			var focused = FocusManager?.GetFocusedElement() as Button;
			int idx = focused != null ? focusableButtons.IndexOf(focused) : -1;
			int next = idx < 0
				? (e.Key == Key.Down ? 0 : focusableButtons.Count - 1)
				: (idx + (e.Key == Key.Down ? 1 : focusableButtons.Count - 1)) % focusableButtons.Count;
			focusableButtons[next].BringIntoView();
			focusableButtons[next].Focus(NavigationMethod.Directional);
		}
	}

	private static double EaseOut(double t) => 1.0 - Math.Pow(1.0 - t, 2.2);

	// Fast Newton approximation for CSS cubic-bezier(0.23, 1, 0.32, 1).
	private static double CubicBezier02310321(double x)
	{
		if (x <= 0) return 0;
		if (x >= 1) return 1;
		double t = x;
		for (int i = 0; i < 6; i++)
		{
			double mt = 1.0 - t;
			double bx = 3.0 * mt * mt * t * 0.23 + 3.0 * mt * t * t * 0.32 + t * t * t;
			double dbx = 3.0 * mt * mt * 0.23 + 6.0 * mt * t * (0.32 - 0.23) + 3.0 * t * t * (1.0 - 0.32);
			if (Math.Abs(dbx) < 1e-6) break;
			t = Math.Clamp(t - (bx - x) / dbx, 0.0, 1.0);
		}
		double inv = 1.0 - t;
		return 3.0 * inv * inv * t * 1.0 + 3.0 * inv * t * t * 1.0 + t * t * t;
	}
}
