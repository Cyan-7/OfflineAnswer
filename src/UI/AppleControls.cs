using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;

namespace OfflineAnswer;

// iOS-style toggle switch with UIA IToggleProvider peer, keyboard focus ring, and interruptible spring motion.
internal sealed class AppleSwitch : Control
{
	public static readonly StyledProperty<bool> IsCheckedProperty =
		AvaloniaProperty.Register<AppleSwitch, bool>(nameof(IsChecked));

	private readonly SpringValue position = new(0, SpringSpec.Snappy);
	private readonly SpringValue pressStretch = new(0, SpringSpec.Bouncy);
	private SpringDriver? driver;
	private bool pressed;
	private bool keyboardFocus;

	public bool IsChecked
	{
		get => GetValue(IsCheckedProperty);
		set => SetValue(IsCheckedProperty, value);
	}

	public event EventHandler? CheckedChanged;

	public AppleSwitch()
	{
		Width = 40;
		Height = 24;
		Cursor = new Cursor(StandardCursorType.Hand);
		Focusable = true;
		FocusAdorner = null; // Render a single rounded keyboard indicator, not a second rectangular adorner.
		ActualThemeVariantChanged += (_, _) => InvalidateVisual();
	}

	protected override AutomationPeer OnCreateAutomationPeer() => new AppleSwitchAutomationPeer(this);

	internal void ToggleFromAutomation()
	{
		if (!IsEnabled) return;
		IsChecked = !IsChecked;
		CheckedChanged?.Invoke(this, EventArgs.Empty);
	}

	protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
	{
		base.OnAttachedToVisualTree(e);
		if (TopLevel.GetTopLevel(this) is { } top)
			driver = new SpringDriver(top, Tick);
		position.Snap(IsChecked ? 1.0 : 0.0);
		pressStretch.Snap(0.0);
	}

	protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
	{
		driver?.Stop();
		driver = null;
		base.OnDetachedFromVisualTree(e);
	}

	protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
	{
		base.OnPropertyChanged(change);
		if (change.Property == IsCheckedProperty)
		{
			bool immediate = Win32Platform.IsReducedMotionEnabled() || driver == null;
			position.SetTarget(IsChecked ? 1.0 : 0.0, immediate);
			if (!immediate) driver?.Kick();
			InvalidateVisual();
			if (ControlAutomationPeer.FromElement(this) is AppleSwitchAutomationPeer peer)
				peer.NotifyToggleStateChanged(change.GetOldValue<bool>(), change.GetNewValue<bool>());
		}
		else if (change.Property == IsEnabledProperty || change.Property == IsFocusedProperty)
		{
			InvalidateVisual();
		}
	}

	protected override void OnGotFocus(GotFocusEventArgs e)
	{
		base.OnGotFocus(e);
		keyboardFocus = e.NavigationMethod is NavigationMethod.Tab or NavigationMethod.Directional;
		InvalidateVisual();
	}

	protected override void OnPointerPressed(PointerPressedEventArgs e)
	{
		base.OnPointerPressed(e);
		if (!IsEnabled || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
		keyboardFocus = false;
		InvalidateVisual();
		pressed = true;
		e.Pointer.Capture(this);
		pressStretch.SetTarget(1.0, Win32Platform.IsReducedMotionEnabled());
		driver?.Kick();
		e.Handled = true;
	}

	protected override void OnPointerReleased(PointerReleasedEventArgs e)
	{
		base.OnPointerReleased(e);
		if (!pressed) return;
		pressed = false;
		e.Pointer.Capture(null);
		pressStretch.SetTarget(0.0, Win32Platform.IsReducedMotionEnabled());
		if (new Rect(Bounds.Size).Contains(e.GetPosition(this)))
		{
			IsChecked = !IsChecked;
			CheckedChanged?.Invoke(this, EventArgs.Empty);
		}
		driver?.Kick();
		e.Handled = true;
	}

	protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
	{
		base.OnPointerCaptureLost(e);
		pressed = false;
		pressStretch.SetTarget(0.0, Win32Platform.IsReducedMotionEnabled());
		driver?.Kick();
	}

	protected override void OnKeyDown(KeyEventArgs e)
	{
		base.OnKeyDown(e);
		if (IsEnabled && e.Key is Key.Space or Key.Enter)
		{
			keyboardFocus = true;
			IsChecked = !IsChecked;
			CheckedChanged?.Invoke(this, EventArgs.Empty);
			e.Handled = true;
		}
	}

	private bool Tick(double dt)
	{
		position.Step(dt);
		pressStretch.Step(dt);
		InvalidateVisual();
		return !position.IsSettled || !pressStretch.IsSettled;
	}

	public override void Render(DrawingContext context)
	{
		double t = Math.Clamp(position.Value, 0.0, 1.0);
		double stretch = Math.Max(0.0, pressStretch.Value);
		bool highContrast = Win32Platform.IsHighContrastEnabled();
		bool isDark = AppResources.IsDark(this);
		double alpha = IsEnabled ? 1.0 : 0.4;

		IBrush trackBrush;
		Pen? trackPen = null;
		IBrush knobBrush;
		if (highContrast)
		{
			trackBrush = AppResources.Brush(this, t > 0.5 ? "OAAccent" : "OAGroup");
			trackPen = new Pen(AppResources.Brush(this, "OAInk"), 1.5);
			knobBrush = AppResources.Brush(this, t > 0.5 ? "OAOnAccent" : "OAInk");
		}
		else
		{
			Color offColor = isDark ? Color.FromRgb(90, 90, 96) : Color.FromRgb(202, 202, 207);
			Color onColor = isDark ? Color.FromRgb(48, 209, 88) : Color.FromRgb(52, 199, 89);
			trackBrush = new SolidColorBrush(Lerp(offColor, onColor, t));
			knobBrush = Brushes.White;
		}

		using (context.PushOpacity(alpha))
		{
			if (IsFocused && keyboardFocus)
			{
				var focusPen = new Pen(AppResources.Brush(this, highContrast ? "OAAccentText" : "OAAccent"), 2);
				context.DrawRectangle(null, focusPen, new Rect(-2, -2, Width + 4, Height + 4), 14, 14);
			}

			context.DrawRectangle(
				trackBrush,
				trackPen,
				new Rect(0, 0, Width, Height),
				12, 12);

			double knobW = 20.0 + stretch * 5.0;
			double knobH = 20.0;
			double travel = Width - 4.0 - knobW;
			double knobX = 2.0 + travel * t;

			if (!highContrast)
			{
				context.DrawRectangle(
					new SolidColorBrush(Color.FromArgb(42, 0, 0, 0)),
					null,
					new Rect(knobX, 3.0, knobW, knobH),
					10, 10);
			}

			context.DrawRectangle(
				knobBrush,
				null,
				new Rect(knobX, 2.0, knobW, knobH),
				10, 10);
		}
	}

	private static Color Lerp(Color a, Color b, double t) => Color.FromArgb(
		(byte)(a.A + (b.A - a.A) * t),
		(byte)(a.R + (b.R - a.R) * t),
		(byte)(a.G + (b.G - a.G) * t),
		(byte)(a.B + (b.B - a.B) * t));

	private sealed class AppleSwitchAutomationPeer(AppleSwitch owner) : ControlAutomationPeer(owner), IToggleProvider
	{
		protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.CheckBox;

		public ToggleState ToggleState => owner.IsChecked ? ToggleState.On : ToggleState.Off;

		public void Toggle() => owner.ToggleFromAutomation();

		internal void NotifyToggleStateChanged(bool oldVal, bool newVal)
		{
			if (oldVal == newVal) return;
			RaisePropertyChangedEvent(
				TogglePatternIdentifiers.ToggleStateProperty,
				oldVal ? ToggleState.On : ToggleState.Off,
				newVal ? ToggleState.On : ToggleState.Off);
		}
	}
}

// Accessible segmented control backed by real RadioButton items with a sliding elevated pill thumb.
internal sealed class AppleSegmentedControl : Border
{
	private readonly Grid host = new();
	private readonly Border pill = new()
	{
		CornerRadius = new CornerRadius(5.5),
		IsHitTestVisible = false,
		HorizontalAlignment = HorizontalAlignment.Left,
		VerticalAlignment = VerticalAlignment.Stretch,
		Margin = new Thickness(0, 2, 0, 2)
	};
	private readonly TranslateTransform pillShift = new();
	private readonly UniformGridFallback itemsGrid = new();
	private readonly string groupName = "OASeg_" + Guid.NewGuid().ToString("N");
	private readonly List<RadioButton> buttons = [];

	private readonly SpringValue activeIndex = new(0, SpringSpec.Snappy);
	private SpringDriver? driver;
	private string[] items = [];
	private int selectedIndex;
	private bool syncing;

	public string[] Items
	{
		get => items;
		set
		{
			items = value ?? [];
			RebuildItems();
		}
	}

	public int SelectedIndex
	{
		get => selectedIndex;
		set
		{
			int clamped = items.Length == 0 ? 0 : Math.Clamp(value, 0, items.Length - 1);
			if (selectedIndex == clamped) return;
			selectedIndex = clamped;
			SyncSelection(notify: true);
		}
	}

	public event EventHandler<int>? SelectionChanged;

	public AppleSegmentedControl()
	{
		Height = 28;
		CornerRadius = new CornerRadius(7);
		Padding = new Thickness(2);
		pill.RenderTransform = pillShift;
		host.Children.Add(pill);
		host.Children.Add(itemsGrid);
		Child = host;
		ActualThemeVariantChanged += (_, _) => UpdateThemeBrushes();
	}

	protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
	{
		base.OnAttachedToVisualTree(e);
		if (TopLevel.GetTopLevel(this) is { } top)
			driver = new SpringDriver(top, Tick);
		UpdateThemeBrushes();
		activeIndex.Snap(selectedIndex);
		UpdatePillGeometry();
	}

	protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
	{
		driver?.Stop();
		driver = null;
		base.OnDetachedFromVisualTree(e);
	}

	protected override Size ArrangeOverride(Size finalSize)
	{
		var arranged = base.ArrangeOverride(finalSize);
		UpdatePillGeometry();
		return arranged;
	}

	protected override Size MeasureOverride(Size availableSize)
	{
		double minW = double.IsFinite(Width) && Width > 0 ? Width : Math.Max(144, items.Length * 56);
		var baseSize = base.MeasureOverride(availableSize);
		return new Size(Math.Max(minW, baseSize.Width), Height);
	}

	private void UpdateThemeBrushes()
	{
		Background = AppResources.Brush(this, "OAHover");
		pill.Background = AppResources.Brush(this, "OAGroup");
		pill.BoxShadow = BoxShadows.Parse("0 1 3 0 #22000000");
		UpdateTextBrushes();
	}

	private void UpdateTextBrushes()
	{
		var ink = AppResources.Brush(this, "OAInk");
		var muted = AppResources.Brush(this, "OAMuted");
		for (int i = 0; i < buttons.Count; i++)
			buttons[i].Foreground = i == selectedIndex ? ink : muted;
	}

	private void RebuildItems()
	{
		itemsGrid.Children.Clear();
		itemsGrid.ColumnDefinitions.Clear();
		buttons.Clear();

		for (int i = 0; i < items.Length; i++)
		{
			int idx = i;
			itemsGrid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
			var rb = new RadioButton
			{
				Content = items[i],
				GroupName = groupName,
				IsChecked = i == selectedIndex
			};
			rb.Classes.Add("SegmentItem");
			AutomationProperties.SetName(rb, items[i]);
			rb.IsCheckedChanged += (_, _) =>
			{
				if (syncing || rb.IsChecked != true) return;
				if (selectedIndex != idx)
				{
					selectedIndex = idx;
					SyncSelection(notify: true);
				}
			};
			rb.KeyDown += (_, e) =>
			{
				if (items.Length == 0) return;
				if (e.Key is Key.Right or Key.Down)
				{
					int next = (idx + 1) % items.Length;
					SelectedIndex = next;
					buttons[next].Focus(NavigationMethod.Directional);
					e.Handled = true;
				}
				else if (e.Key is Key.Left or Key.Up)
				{
					int next = (idx - 1 + items.Length) % items.Length;
					SelectedIndex = next;
					buttons[next].Focus(NavigationMethod.Directional);
					e.Handled = true;
				}
				else if (e.Key == Key.Home)
				{
					SelectedIndex = 0;
					buttons[0].Focus(NavigationMethod.Directional);
					e.Handled = true;
				}
				else if (e.Key == Key.End)
				{
					SelectedIndex = items.Length - 1;
					buttons[^1].Focus(NavigationMethod.Directional);
					e.Handled = true;
				}
			};
			Grid.SetColumn(rb, i);
			itemsGrid.Children.Add(rb);
			buttons.Add(rb);
		}
		if (items.Length > 0 && selectedIndex >= items.Length)
			selectedIndex = 0;
		UpdateThemeBrushes();
		activeIndex.Snap(selectedIndex);
		UpdatePillGeometry();
	}

	private void SyncSelection(bool notify)
	{
		syncing = true;
		for (int i = 0; i < buttons.Count; i++)
			buttons[i].IsChecked = i == selectedIndex;
		syncing = false;

		UpdateTextBrushes();
		bool immediate = Win32Platform.IsReducedMotionEnabled() || driver == null;
		activeIndex.SetTarget(selectedIndex, immediate);
		if (immediate) UpdatePillGeometry();
		else driver?.Kick();

		if (notify)
			SelectionChanged?.Invoke(this, selectedIndex);
	}

	private void UpdatePillGeometry()
	{
		if (items.Length == 0 || host.Bounds.Width <= 0) return;
		double segW = host.Bounds.Width / items.Length;
		pill.Width = Math.Max(0, segW);
		pillShift.X = activeIndex.Value * segW;
	}

	private bool Tick(double dt)
	{
		activeIndex.Step(dt);
		UpdatePillGeometry();
		return !activeIndex.IsSettled;
	}

	private sealed class UniformGridFallback : Grid { }
}

// Reusable button with gentle spring press feedback while inheriting Button's template and class styles.
internal sealed class SpringButton : Button
{
	protected override Type StyleKeyOverride => typeof(Button);

	private readonly SpringValue scale = new(1.0, SpringSpec.Snappy);
	private readonly ScaleTransform scaleTransform = new(1, 1);
	private SpringDriver? driver;

	public SpringButton()
	{
		RenderTransform = scaleTransform;
		RenderTransformOrigin = new RelativePoint(0.5, 0.5, RelativeUnit.Relative);
	}

	protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
	{
		base.OnAttachedToVisualTree(e);
		if (TopLevel.GetTopLevel(this) is { } top)
			driver = new SpringDriver(top, Tick);
	}

	protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
	{
		driver?.Stop();
		driver = null;
		base.OnDetachedFromVisualTree(e);
	}

	protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
	{
		base.OnPropertyChanged(change);
		if (change.Property == IsEnabledProperty && !IsEnabled)
		{
			scale.SetTarget(1.0, immediate: true);
			scaleTransform.ScaleX = 1.0;
			scaleTransform.ScaleY = 1.0;
		}
	}

	protected override void OnPointerPressed(PointerPressedEventArgs e)
	{
		base.OnPointerPressed(e);
		if (!IsEnabled) return;
		double target = Math.Max(0.96, 1.0 - 3.0 / Math.Max(1.0, Bounds.Width));
		scale.SetTarget(target, Win32Platform.IsReducedMotionEnabled());
		driver?.Kick();
	}

	protected override void OnPointerReleased(PointerReleasedEventArgs e)
	{
		base.OnPointerReleased(e);
		scale.SetTarget(1.0, Win32Platform.IsReducedMotionEnabled());
		driver?.Kick();
	}

	protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
	{
		base.OnPointerCaptureLost(e);
		scale.SetTarget(1.0, Win32Platform.IsReducedMotionEnabled());
		driver?.Kick();
	}

	private bool Tick(double dt)
	{
		double s = scale.Step(dt);
		scaleTransform.ScaleX = s;
		scaleTransform.ScaleY = s;
		return !scale.IsSettled;
	}
}

internal static class AppResources
{
	internal static readonly FontFamily InterfaceFontFamily =
		new("Segoe UI Variable Text, Segoe UI, Microsoft YaHei UI");

	internal static readonly FontFamily MonoFontFamily =
		new("Cascadia Mono, Consolas");

	internal static bool IsDark(StyledElement? host)
	{
		var variant = host?.ActualThemeVariant;
		if (variant == null || variant == ThemeVariant.Default)
			variant = Application.Current?.ActualThemeVariant;
		return variant == ThemeVariant.Dark;
	}

	internal static IBrush Brush(StyledElement? host, string key)
	{
		var variant = host?.ActualThemeVariant;
		if (variant == null || variant == ThemeVariant.Default)
			variant = Application.Current?.ActualThemeVariant ?? ThemeVariant.Light;
		if (host != null && host.TryFindResource(key, variant, out var local) && local is IBrush localBrush)
			return localBrush;
		if (Application.Current != null && Application.Current.TryFindResource(key, variant, out var app) && app is IBrush appBrush)
			return appBrush;
		return Brushes.Gray;
	}

	internal static IDisposable BindBrush(StyledElement target, AvaloniaProperty property, string resourceKey) =>
		target.Bind(property, target.GetResourceObservable(resourceKey));
}
