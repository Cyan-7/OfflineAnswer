using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Rectangle = System.Drawing.Rectangle;

namespace OfflineAnswer;

internal sealed record HotkeyRegistrationState(
	string? Answer,
	string? Screenshot,
	string? Restart,
	string? Exit,
	bool ScreenshotEnabled = true,
	string? ScreenshotDisabledReason = null);

public sealed partial class SettingsWindow : Window
{
	private const double LogicalW = 660;
	private const double LogicalH = 440;
	private const double DropdownGapDip = 6;
	private const double OuterMarginDip = 8;

	private readonly AppSettings originalSettings;
	private AppSettings draft;
	private readonly ModelPicker picker;
	private readonly Action<bool> setRecording;
	private readonly Func<HotkeyBinding, bool> canRegister;
	private readonly Func<AppSettings, string?> applySettings;
	private readonly Func<string>? getHardwareSummary;
	private readonly Func<HotkeyRegistrationState>? getRegisteredHotkeys;
	private readonly ModelManager? modelManager;
	private readonly Func<string, Task<string?>>? uninstallModel;

	private readonly Button[] navButtons;
	private readonly TextBlock[] navLabels;
	private readonly Control[] pages;
	private readonly string[] pageTitles = ["常规", "快捷键", "本机模型", "在线服务"];

	private readonly string[] values;
	private readonly string?[] keyValidationErrors = new string?[4];
	private readonly Button[] keyButtons;
	private readonly TextBlock[] errors;
	private readonly List<ModelRowView> modelRows = [];
	private string? pendingUninstallFile;
	private bool uninstallInProgress;

	private TextBlock? modeValueBlock;
	private RotateTransform? modeChevronRotate;
	private ModelPopupWindow? modePopup;
	private DispatcherTimer? deactivateTimer;

	private readonly TranslateTransform navPillShift = new();
	private readonly SpringValue pageOffsetY = new(0, SpringSpec.Snappy);
	private readonly SpringValue pageOpacity = new(1, SpringSpec.Smooth);
	private readonly TranslateTransform pageShift = new();
	private SpringDriver? driver;

	private string connectionColorKey = "OAMuted";
	private bool feedbackIsError = true;
	private bool hasValidNavLayout;
	private bool syncing;
	private bool autoThreads;
	private int manualThreads;
	private int recording = -1;
	private int modelIndex;
	private int activePage = -1;
	private bool confirmedConflictOverwrite;
	private CancellationTokenSource? verifyCts;

	internal SettingsWindow(
		AppSettings settings,
		Action<bool> setRecording,
		Func<HotkeyBinding, bool> canRegister,
		Func<AppSettings, string?> applySettings,
		ModelPicker picker,
		Func<string>? getHardwareSummary = null,
		Func<HotkeyRegistrationState>? getRegisteredHotkeys = null,
		string updateStatus = "",
		ModelManager? modelManager = null,
		Func<string, Task<string?>>? uninstallModel = null)
	{
		originalSettings = settings;
		draft = settings;
		this.picker = picker;
		this.setRecording = setRecording;
		this.canRegister = canRegister;
		this.applySettings = applySettings;
		this.getHardwareSummary = getHardwareSummary;
		this.getRegisteredHotkeys = getRegisteredHotkeys;
		this.modelManager = modelManager;
		this.uninstallModel = uninstallModel;

		InitializeComponent();
		if (Win32Platform.IsHighContrastEnabled() || !Win32Platform.IsTransparencyEnabled())
		{
			SidebarRule.Opacity = 1;
			NativeGlassWindow.Configure(this);
		}
		else
		{
			NativeGlassWindow.ConfigureBlur(this);
			Opened += (_, _) =>
			{
				SidebarRule.Width = 1 / RenderScaling;
				new GlassShadow(this).Attach();
			};
			ScalingChanged += (_, _) => SidebarRule.Width = 1 / RenderScaling;
		}

		NavPill.RenderTransform = navPillShift;
		PageStage.RenderTransform = pageShift;
		CloseBtn.Content = Icons.Close("OAMuted");

		navButtons = [GeneralNav, KeysNav, ModelNav, OnlineNav];
		navLabels = [GeneralNavText, KeysNavText, ModelNavText, OnlineNavText];
		pages = [GeneralPage, KeysPage, ModelPage, OnlinePage];

		values = [draft.AnswerHotkey, draft.RestartHotkey, draft.ExitHotkey, draft.ScreenshotHotkey];
		keyButtons = [AnswerKey, RestartKey, ExitKey, ScreenshotKey];
		errors = [AnswerKeyError, RestartKeyError, ExitKeyError, ScreenshotKeyError];

		BuildModeTrigger();

		syncing = true;
		Retrieval.IsChecked = draft.RetrievalEnabled;
		Indicator.IsChecked = draft.ShowInferenceDot;
		SetUpdateStatus(updateStatus);
		OnlineEnabledSwitch.IsChecked = draft.OnlineMode;
		OnlineVisionSwitch.IsChecked = draft.OnlineVision;
		AllowLocalHttpSwitch.IsChecked = draft.AllowLocalHttp;

		autoThreads = draft.Threads == 0;
		manualThreads = draft.Threads > 0 ? draft.Threads : AppSettings.AutoThreads;

		GpuSegment.Items = ["自动", "GPU", "CPU"];
		GpuSegment.SelectedIndex = draft.GpuMode switch { "gpu" => 1, "cpu" => 2, _ => 0 };
		GpuSegment.SelectionChanged += (_, idx) =>
		{
			if (syncing) return;
			draft = draft with { GpuMode = idx switch { 1 => "gpu", 2 => "cpu", _ => "auto" } };
		};

		ThreadModeSegment.Items = ["自动", "手动"];
		ThreadModeSegment.SelectedIndex = autoThreads ? 0 : 1;
		ThreadModeSegment.SelectionChanged += (_, idx) =>
		{
			if (syncing) return;
			bool nextAuto = idx == 0;
			if (autoThreads && !nextAuto)
				manualThreads = AppSettings.AutoThreads;
			autoThreads = nextAuto;
			draft = draft with { Threads = autoThreads ? 0 : manualThreads };
			UpdateThreadControls();
		};

		OnlineBaseUrlBox.Text = draft.OnlineBaseUrl;
		OnlineModelBox.Text = draft.OnlineModel;
		syncing = false;

		Retrieval.CheckedChanged += (_, _) =>
		{
			if (!syncing) draft = draft with { RetrievalEnabled = Retrieval.IsChecked };
		};
		Indicator.CheckedChanged += (_, _) =>
		{
			if (!syncing) draft = draft with { ShowInferenceDot = Indicator.IsChecked };
		};
		OnlineEnabledSwitch.CheckedChanged += (_, _) =>
		{
			if (syncing) return;
			confirmedConflictOverwrite = false;
			draft = draft with { OnlineMode = OnlineEnabledSwitch.IsChecked };
			SyncDraftUI();
		};
		OnlineVisionSwitch.CheckedChanged += (_, _) =>
		{
			if (syncing) return;
			draft = draft with { OnlineVision = OnlineVisionSwitch.IsChecked };
			if (recording < 0) RefreshKeys();
		};
		AllowLocalHttpSwitch.CheckedChanged += (_, _) =>
		{
			if (syncing) return;
			draft = draft with { AllowLocalHttp = AllowLocalHttpSwitch.IsChecked };
			OnOnlineFieldChanged(cancelVerify: true);
		};

		OnlineBaseUrlBox.TextChanged += (_, _) =>
		{
			if (!syncing) OnOnlineFieldChanged(cancelVerify: true);
		};
		OnlineModelBox.TextChanged += (_, _) =>
		{
			if (!syncing) OnOnlineFieldChanged(cancelVerify: true);
		};
		Secret.TextChanged += (_, _) =>
		{
			if (!syncing) OnOnlineFieldChanged(cancelVerify: true);
		};

		modelIndex = Array.FindIndex(draft.Models,
			entry => entry.File.Equals(draft.ActiveModel, StringComparison.OrdinalIgnoreCase));
		for (int i = 0; i < draft.Models.Length; i++)
			AddModel(i);

		if (this.modelManager != null)
		{
			this.modelManager.StateChanged += OnModelTransferChanged;
			this.modelManager.CatalogChanged += OnModelCatalogUpdated;
		}

		RefreshKeys();
		UpdateThreadControls();
		SyncDraftUI();
		OnOnlineFieldChanged(cancelVerify: false);

		// P0-A fix: explicitly assign readable foregrounds immediately before first layout.
		SelectPage(0, immediate: true);

		NavHost.LayoutUpdated += OnNavLayoutUpdated;
		ActualThemeVariantChanged += (_, _) =>
		{
			ApplyNavSelectionColors(activePage);
			RefreshKeys();
			if (recording >= 0 && recording < keyButtons.Length)
			{
				var accent = AppResources.Brush(this, "OAAccentText");
				keyButtons[recording].BorderBrush = accent;
				keyButtons[recording].Foreground = accent;
			}
			ConnectionDot.Fill = AppResources.Brush(this, connectionColorKey);
			Feedback.Foreground = AppResources.Brush(this, feedbackIsError ? "OAError" : "OAPositive");
			RefreshModelRows();
		};
		PositionChanged += (_, _) => modePopup?.Dismiss();

		TitleGrip.PointerPressed += BeginDrag;

		AddHandler(PointerPressedEvent, OnOwnerPointerPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
		AddHandler(KeyDownEvent, OnWindowKeyDown, RoutingStrategies.Tunnel);

		Deactivated += (_, _) =>
		{
			StopRecording();
			ScheduleDeactivateCheck();
		};
		Closed += (_, _) =>
		{
			deactivateTimer?.Stop();
			modePopup?.Dismiss();
			NavHost.LayoutUpdated -= OnNavLayoutUpdated;
			if (this.modelManager != null)
			{
				this.modelManager.StateChanged -= OnModelTransferChanged;
				this.modelManager.CatalogChanged -= OnModelCatalogUpdated;
			}
			verifyCts?.Cancel();
			verifyCts?.Dispose();
			verifyCts = null;
			driver?.Stop();
			StopRecording();
		};
	}

	private void OnNavLayoutUpdated(object? sender, EventArgs e)
	{
		if (hasValidNavLayout) return;
		if (!TryGetValidNavY(out double[] ys)) return;
		hasValidNavLayout = true;

		int idx = Math.Clamp(activePage, 0, ys.Length - 1);
		navPillShift.Y = ys[idx];
		ApplyNavSelectionColors(idx);
	}

	private bool TryGetValidNavY(out double[] ys)
	{
		ys = new double[navButtons.Length];
		if (navButtons.Length < 2 || navButtons[0].Bounds.Height <= 1 || navButtons[1].Bounds.Height <= 1)
			return false;
		for (int i = 0; i < navButtons.Length; i++)
		{
			if (navButtons[i].TranslatePoint(new Point(0, 0), NavHost) is not { } pt)
				return false;
			ys[i] = pt.Y;
			if (i > 0 && ys[i] <= ys[i - 1] + 1)
				return false;
		}
		return true;
	}

	private void BuildModeTrigger()
	{
		string modeLabel = GetDraftModeLabel();
		ModePicker.Content = Icons.CreateDropdownTriggerContent(
			modeLabel,
			this,
			out modeValueBlock,
			out modeChevronRotate);
		AutomationProperties.SetName(ModePicker, $"答题模式，{modeLabel}");
	}

	private string GetDraftModeLabel()
	{
		string onlineModel = string.IsNullOrWhiteSpace(OnlineModelBox.Text) ? draft.OnlineModel : OnlineModelBox.Text.Trim();
		return draft.OnlineMode ? $"在线 · {onlineModel}" : "本机 · " + draft.ActiveModelProfile.Name;
	}

	private void ScheduleDeactivateCheck()
	{
		if (!IsVisible) return;
		deactivateTimer?.Stop();
		deactivateTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(35) };
		deactivateTimer.Tick += (_, _) =>
		{
			deactivateTimer?.Stop();
			bool popupActive = modePopup is { IsVisible: true, IsPopupClosing: false, IsActive: true };
			if (!IsActive && !popupActive)
				modePopup?.Dismiss();
		};
		deactivateTimer.Start();
	}

	private void OnOwnerPointerPressed(object? sender, PointerPressedEventArgs e)
	{
		if (modePopup is not { IsPopupClosing: false }) return;
		if (e.Source is Visual src && IsVisualDescendant(src, ModePicker))
			return;
		modePopup?.Dismiss();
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

	internal void ShowAt(Rectangle menu)
	{
		var anchor = new System.Drawing.Point(menu.Left + menu.Width / 2, menu.Top + menu.Height / 2);
		var area = Win32Platform.GetWorkingAreaFromPoint(anchor);
		double scale = Win32Platform.GetScaleFromPoint(anchor);
		double winW = Math.Min(LogicalW, Math.Max(360, area.Width / scale - OuterMarginDip * 2));
		double winH = Math.Min(LogicalH, Math.Max(280, area.Height / scale - OuterMarginDip * 2));
		int w = Win32Platform.Pixels(winW, scale);
		int h = Win32Platform.Pixels(winH, scale);
		int x = Math.Clamp(area.Left + (area.Width - w) / 2, area.Left, Math.Max(area.Left, area.Right - w));
		int y = Math.Clamp(area.Top + (area.Height - h) / 2, area.Top, Math.Max(area.Top, area.Bottom - h));

		Position = new PixelPoint(x, y);
		Width = winW;
		Height = winH;

		driver ??= new SpringDriver(this, Tick);
		ApplyNavSelectionColors(activePage);
		Show();
		Activate();
		if (TryGetPlatformHandle()?.Handle is nint hwnd && hwnd != 0)
			Win32Platform.BringToForeground(hwnd);
	}

	internal void SetUpdateStatus(string message)
	{
		string version = $"版本 v{AppVersion.CurrentText}";
		VersionSummaryText.Text = string.IsNullOrWhiteSpace(message) ? version : $"当前{version} · {message}";
	}

	internal void ShowModels(bool online, string? error = null)
	{
		SelectPage(online ? 3 : 2, immediate: true);
		SetFeedback(error);
	}

	private void OnModePickerClick(object? sender, RoutedEventArgs e)
	{
		OpenModePicker(openedByKeyboard: false);
	}

	private void OpenModePicker(bool openedByKeyboard)
	{
		if (modePopup != null)
		{
			modePopup.Dismiss(openedByKeyboard ? PopupCloseReason.Escape : PopupCloseReason.Outside);
			return;
		}

		nint hwnd = TryGetPlatformHandle()?.Handle ?? 0;
		double scale = hwnd != 0 ? Win32Platform.GetScaleFromWindow(hwnd) : Win32Platform.GetScaleFromPoint(new System.Drawing.Point(Position.X, Position.Y));
		if (scale <= 0) scale = RenderScaling > 0 ? RenderScaling : 1.0;
		var area = hwnd != 0
			? Win32Platform.GetWorkingAreaFromWindow(hwnd)
			: Win32Platform.GetWorkingAreaFromPoint(new System.Drawing.Point(Position.X, Position.Y));

		string? overrideOnline = string.IsNullOrWhiteSpace(OnlineModelBox.Text) ? null : OnlineModelBox.Text.Trim();
		var options = ModelPicker.BuildOptions(draft, enabled: true, overrideOnline);
		double desiredH = ModelMenuContent.EstimateModelPanelHeight(
			options.Count,
			includeManage: false,
			hasBackHeader: false,
			scale: scale,
			hasCardBorder: true);

		Rectangle trigRect;
		if (ModePicker.Bounds.Height > 0 && ModePicker.IsEffectivelyVisible && TopLevel.GetTopLevel(ModePicker) != null)
		{
			var screenTopLeft = ModePicker.PointToScreen(new Point(0, 0));
			var screenBotRight = ModePicker.PointToScreen(new Point(ModePicker.Bounds.Width, ModePicker.Bounds.Height));
			trigRect = new Rectangle(
				screenTopLeft.X,
				screenTopLeft.Y,
				Math.Max(1, screenBotRight.X - screenTopLeft.X),
				Math.Max(1, screenBotRight.Y - screenTopLeft.Y));
		}
		else
		{
			var trigOrigin = ModePicker.TranslatePoint(new Point(0, 0), this) ?? new Point(Width - 160, 80);
			trigRect = new Rectangle(
				Position.X + Win32Platform.Pixels(trigOrigin.X, scale),
				Position.Y + Win32Platform.Pixels(trigOrigin.Y, scale),
				Win32Platform.Pixels(ModePicker.Bounds.Width > 0 ? ModePicker.Bounds.Width : 100, scale),
				Win32Platform.Pixels(ModePicker.Bounds.Height > 0 ? ModePicker.Bounds.Height : 28, scale));
		}

		var placement = MenuPlacement.DropdownBounds(
			area,
			trigRect,
			new System.Drawing.Size(
				Win32Platform.Pixels(ModelMenuContent.PopupWidthDip, scale),
				Win32Platform.Pixels(desiredH, scale)),
			Win32Platform.Pixels(DropdownGapDip, scale),
			Win32Platform.Pixels(OuterMarginDip, scale));

		bool up = placement.Direction == DropdownDirection.Up;
		ModePicker.Classes.Add("expanded");

		ModelPopupWindow? created = null;
		created = ModelPopupWindow.CreateModelPopup(
			options,
			includeManage: false,
			placement.Bounds,
			scale,
			originXRatio: 0.9,
			originYRatio: up ? 1.0 : 0.0,
			startDx: 0,
			startDy: up ? 4.0 : -4.0,
			inwardCloseKey: null,
			this,
			onSelect: item =>
			{
				confirmedConflictOverwrite = false;
				draft = item.TargetSettings;
				modelIndex = Array.FindIndex(draft.Models, m => m.File.Equals(draft.ActiveModel, StringComparison.OrdinalIgnoreCase));
				SyncDraftUI();
			},
			onManage: null,
			onProgress: p =>
			{
				if (modeChevronRotate != null)
					modeChevronRotate.Angle = 180.0 * p;
			},
			onClosed: reason =>
			{
				if (modePopup == created) modePopup = null;
				if (created != null) picker.UntrackPopup(created);
				ModePicker.Classes.Remove("expanded");
				if (modeChevronRotate != null) modeChevronRotate.Angle = 0;
				if (IsVisible && reason is PopupCloseReason.Escape or PopupCloseReason.CommitKeyboard)
				{
					Activate();
					ModePicker.Focus(NavigationMethod.Directional);
				}
				else if (IsVisible && reason is PopupCloseReason.TabNext or PopupCloseReason.TabPrevious)
				{
					Activate();
					var next = KeyboardNavigationHandler.GetNext(
						ModePicker,
						reason == PopupCloseReason.TabPrevious ? NavigationDirection.Previous : NavigationDirection.Next);
					(next ?? ModePicker).Focus(NavigationMethod.Tab);
				}
			});

		created.Deactivated += (_, _) => ScheduleDeactivateCheck();
		modePopup = created;
		picker.TrackPopup(created);
		created.ShowPopup(this, openedByKeyboard);
	}

	private double GetNavTargetY(int index)
	{
		if (hasValidNavLayout && index >= 0 && index < navButtons.Length
			&& navButtons[index].TranslatePoint(new Point(0, 0), NavHost) is { } pt)
		{
			return pt.Y;
		}
		return index * 34.0;
	}

	private bool Tick(double dt)
	{
		pageOffsetY.Step(dt);
		pageOpacity.Step(dt);

		pageShift.Y = pageOffsetY.Value;
		PageStage.Opacity = Math.Clamp(pageOpacity.Value, 0.0, 1.0);

		return !pageOffsetY.IsSettled || !pageOpacity.IsSettled;
	}

	private void ApplyNavSelectionColors(int selectedIdx)
	{
		var ink = AppResources.Brush(this, "OAInk");
		var onAccent = AppResources.Brush(this, "OAOnAccent");
		for (int i = 0; i < navButtons.Length; i++)
		{
			bool active = i == selectedIdx;
			if (active) navButtons[i].Classes.Add("active");
			else navButtons[i].Classes.Remove("active");
			navLabels[i].Foreground = active ? onAccent : ink;
		}
	}

	private void OnNavClick(object? sender, RoutedEventArgs e)
	{
		int index = Array.IndexOf(navButtons, sender);
		if (index >= 0)
		{
			bool fromKeyboard = sender is Button btn && btn.IsFocused && !btn.IsPointerOver;
			SelectPage(index, immediate: fromKeyboard);
		}
	}

	private void SelectPage(int index, bool immediate = false)
	{
		if (activePage == index && !immediate) return;
		modePopup?.Dismiss();
		StopRecording();
		pendingUninstallFile = null;
		SetFeedback();
		activePage = index;

		PageTitle.Text = pageTitles[index];
		for (int i = 0; i < pages.Length; i++)
			pages[i].IsVisible = i == index;

		// Keep sidebar active pill and label contrast locked together on the target page (never highlight passing rows).
		double targetY = GetNavTargetY(index);
		navPillShift.Y = targetY;
		ApplyNavSelectionColors(index);

		bool reduced = immediate || !hasValidNavLayout || Win32Platform.IsReducedMotionEnabled() || driver == null;
		if (reduced)
		{
			pageOffsetY.Snap(0);
			pageOpacity.Snap(1);
			pageShift.Y = 0;
			PageStage.Opacity = 1;
		}
		else
		{
			// Subtle 4 DIP entrance without resetting to full transparency on rapid switches.
			pageOffsetY.Snap(4);
			pageOffsetY.SetTarget(0);
			if (pageOpacity.Value > 0.85) pageOpacity.Snap(0.68);
			pageOpacity.SetTarget(1.0);
			driver?.Kick();
		}
		PageScroll.Offset = Vector.Zero;
	}

	private void SyncDraftUI()
	{
		bool prev = syncing;
		syncing = true;

		string modeLabel = GetDraftModeLabel();
		if (modeValueBlock == null)
			BuildModeTrigger();
		else
			modeValueBlock.Text = modeLabel;
		AutomationProperties.SetName(ModePicker, $"答题模式，{modeLabel}");

		OnlineEnabledSwitch.IsChecked = draft.OnlineMode;
		Retrieval.IsEnabled = !draft.OnlineMode;

		for (int i = 0; i < modelRows.Count; i++)
			modelRows[i].Tick.IsVisible = i == modelIndex && !draft.OnlineMode;
		RefreshModelRows();

		bool switchesMode = draft.OnlineMode != originalSettings.OnlineMode
			|| (!draft.OnlineMode && !string.Equals(draft.ActiveModel, originalSettings.ActiveModel, StringComparison.OrdinalIgnoreCase));
		Save.Content = switchesMode ? "保存并切换" : "保存";

		string summary = getHardwareSummary?.Invoke() ?? "";
		HardwareSummaryText.Text = summary;
		HardwareSummaryText.IsVisible = !string.IsNullOrEmpty(summary);

		if (recording < 0)
			RefreshKeys();

		syncing = prev;
	}

	private void SetConnectionState(string text, string colorKey)
	{
		connectionColorKey = colorKey;
		Connection.Text = text;
		ConnectionDot.Fill = AppResources.Brush(this, colorKey);
	}

	private void OnOnlineFieldChanged(bool cancelVerify)
	{
		if (cancelVerify)
		{
			verifyCts?.Cancel();
			verifyCts?.Dispose();
			verifyCts = null;
			Verify.IsEnabled = true;
		}

		string rawUrl = OnlineBaseUrlBox.Text ?? "";
		bool showLoopback = AppSettings.IsLoopbackHttpUrl(rawUrl);
		LoopbackSep.IsVisible = showLoopback;
		LoopbackRow.IsVisible = showLoopback;

		bool urlOk = AppSettings.TryNormalizeBaseUrl(rawUrl, AllowLocalHttpSwitch.IsChecked, out string normalized, out string? urlError);
		UrlErrorText.Text = urlError ?? "";
		UrlErrorText.IsVisible = !urlOk;
		Verify.IsEnabled = urlOk;

		string pendingKey = (Secret.Text ?? "").Trim();
		if (!urlOk)
		{
			Secret.Watermark = "请先修正接口地址";
			SetConnectionState("地址无效", "OAError");
		}
		else
		{
			bool saved = ApiCredential.HasCredential(normalized);
			Secret.Watermark = saved ? "已保存（留空保留）" : "输入 API Key";
			if (pendingKey.Length > 0)
				SetConnectionState("密钥已修改，尚未验证", "OAMuted");
			else if (saved)
				SetConnectionState("已配置", "OAMuted");
			else
				SetConnectionState("未设置密钥", "OAMuted");
		}

		SyncDraftUI();
	}

	private async void OnVerify(object? sender, RoutedEventArgs e)
	{
		verifyCts?.Cancel();
		verifyCts?.Dispose();

		if (!AppSettings.TryNormalizeBaseUrl(OnlineBaseUrlBox.Text, AllowLocalHttpSwitch.IsChecked, out string baseUrl, out string? urlError))
		{
			UrlErrorText.Text = urlError ?? "接口地址无效。";
			UrlErrorText.IsVisible = true;
			SetConnectionState("地址无效", "OAError");
			return;
		}

		string input = (Secret.Text ?? "").Trim();
		string model = string.IsNullOrWhiteSpace(OnlineModelBox.Text) ? AppSettings.DefaultOnlineModel : OnlineModelBox.Text.Trim();
		if (input.Length == 0 && !ApiCredential.HasCredential(baseUrl))
		{
			SetConnectionState("请先输入此接口的 API Key", "OAError");
			return;
		}

		using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
		verifyCts = cts;
		var token = cts.Token;

		Verify.IsEnabled = false;
		SetConnectionState("正在验证…", "OAAccent");
		try
		{
			using var api = new DeepSeekProvider(
				() => input.Length == 0 ? ApiCredential.Read(baseUrl) : input,
				baseUrl,
				model,
				OnlineVisionSwitch.IsChecked,
				AllowLocalHttpSwitch.IsChecked);
			var result = await api.VerifyAsync(token);
			if (token.IsCancellationRequested || verifyCts != cts) return;

			string colorKey = result.Status switch
			{
				OnlineVerifyStatus.ModelAvailable => "OAPositive",
				OnlineVerifyStatus.ConnectedModelUnknown or OnlineVerifyStatus.ModelNotFound => "OAWarning",
				_ => "OAError"
			};
			SetConnectionState(result.Message, colorKey);
		}
		catch (OperationCanceledException) when (verifyCts != cts) { }
		catch (AnswerUnavailableException error)
		{
			if (verifyCts == cts) SetConnectionState(error.Message, "OAError");
		}
		catch
		{
			if (verifyCts == cts) SetConnectionState("连接失败，请检查网络。", "OAError");
		}
		finally
		{
			if (verifyCts == cts)
			{
				verifyCts = null;
				Verify.IsEnabled = true;
			}
		}
	}

	private sealed record ModelRowView(
		int Index,
		ModelEntry Entry,
		Button SelectButton,
		Control Tick,
		TextBlock StatusText,
		StackPanel ActionPanel,
		Border ProgressTrack,
		Border ProgressFill);

	private void OnModelTransferChanged(ModelTransferState state)
	{
		Dispatcher.UIThread.Post(() =>
		{
			if (!IsVisible && !IsLoaded)
				return;
			RefreshModelRows();
			if (recording < 0) RefreshKeys();
			if (state.Phase == ModelTransferPhase.Failed && !string.IsNullOrWhiteSpace(state.ErrorMessage))
				SetFeedback(state.ErrorMessage, isError: true);
		});
	}

	private void OnModelCatalogUpdated()
	{
		Dispatcher.UIThread.Post(() =>
		{
			var live = picker.Current;
			if (!draft.OnlineMode && !live.OnlineMode
				&& !string.Equals(draft.ActiveModel, live.ActiveModel, StringComparison.OrdinalIgnoreCase)
				&& !File.Exists(AppSettings.ModelPath(AppLog.RuntimeDirectory, draft.ActiveModel)))
			{
				draft = draft with { ActiveModel = live.ActiveModel };
				modelIndex = Array.FindIndex(draft.Models, m => m.File.Equals(draft.ActiveModel, StringComparison.OrdinalIgnoreCase));
			}
			RefreshModelRows();
			if (recording < 0) RefreshKeys();
		});
	}

	private void AddModel(int index)
	{
		var entry = draft.Models[index];
		if (index > 0)
			ModelRows.Children.Add(new Border { Classes = { "Sep" }, Margin = default });

		var rowCorner = draft.Models.Length == 1
			? new CornerRadius(9)
			: index == 0
				? new CornerRadius(9, 9, 0, 0)
				: index == draft.Models.Length - 1
					? new CornerRadius(0, 0, 9, 9)
					: new CornerRadius(0);

		var nameBlock = new TextBlock
		{
			Text = entry.Name,
			FontSize = 14,
			FontWeight = FontWeight.Normal,
			TextWrapping = TextWrapping.NoWrap,
			TextTrimming = TextTrimming.CharacterEllipsis,
			VerticalAlignment = VerticalAlignment.Center
		};
		AppResources.BindBrush(nameBlock, TextBlock.ForegroundProperty, "OAInk");

		TextBlock? descBlock = null;
		if (!string.IsNullOrWhiteSpace(entry.Description))
		{
			descBlock = new TextBlock
			{
				Text = entry.Description,
				FontSize = 12,
				TextWrapping = TextWrapping.NoWrap,
				VerticalAlignment = VerticalAlignment.Center
			};
			AppResources.BindBrush(descBlock, TextBlock.ForegroundProperty, "OAMuted");
		}

		var labelPanel = new ModelRowLabelPanel(nameBlock, descBlock, ModelLabel(entry));
		var statusText = new TextBlock
		{
			FontSize = 12,
			TextWrapping = TextWrapping.NoWrap,
			VerticalAlignment = VerticalAlignment.Center,
			IsVisible = false
		};
		AppResources.BindBrush(statusText, TextBlock.ForegroundProperty, "OAMuted");

		var tick = Icons.Tick("OAAccentText");
		tick.HorizontalAlignment = HorizontalAlignment.Right;
		tick.VerticalAlignment = VerticalAlignment.Center;
		tick.IsVisible = index == modelIndex && !draft.OnlineMode;

		var selectGrid = new Grid
		{
			ColumnDefinitions = new ColumnDefinitions("*,Auto,20"),
			ColumnSpacing = 8,
			Margin = new Thickness(16, 0, 8, 0)
		};
		Grid.SetColumn(labelPanel, 0);
		selectGrid.Children.Add(labelPanel);
		Grid.SetColumn(statusText, 1);
		selectGrid.Children.Add(statusText);
		Grid.SetColumn(tick, 2);
		selectGrid.Children.Add(tick);

		var selectButton = new Button
		{
			Classes = { "MenuRow" },
			MinHeight = 44,
			Height = 44,
			// A full-bleed list row must not inherit Fluent's pressed scale.
			RenderTransform = null,
			CornerRadius = new CornerRadius(rowCorner.TopLeft, 0, 0, rowCorner.BottomLeft),
			Padding = new Thickness(0),
			Content = selectGrid
		};

		selectButton.Click += (_, _) =>
		{
			pendingUninstallFile = null;
			bool exists = File.Exists(AppSettings.ModelPath(AppLog.RuntimeDirectory, entry.File));
			if (!exists)
			{
				SetFeedback($"尚未安装模型 {entry.File}，请点击「下载」安装。", isError: true);
				RefreshModelRows();
				return;
			}
			confirmedConflictOverwrite = false;
			SetFeedback();
			modelIndex = index;
			draft = draft with { OnlineMode = false, ActiveModel = entry.File };
			SyncDraftUI();
		};

		var actionPanel = new StackPanel
		{
			Orientation = Orientation.Horizontal,
			Spacing = 4,
			VerticalAlignment = VerticalAlignment.Center,
			Margin = new Thickness(0, 0, 12, 0)
		};

		var progressTrack = new Border
		{
			Height = 2,
			VerticalAlignment = VerticalAlignment.Bottom,
			HorizontalAlignment = HorizontalAlignment.Stretch,
			IsHitTestVisible = false,
			IsVisible = false
		};
		AppResources.BindBrush(progressTrack, Border.BackgroundProperty, "OAKeyFill");

		var progressFill = new Border
		{
			Height = 2,
			HorizontalAlignment = HorizontalAlignment.Left,
			Width = 0
		};
		AppResources.BindBrush(progressFill, Border.BackgroundProperty, "OAAccent");
		progressTrack.Child = progressFill;

		var rowContainer = new Grid
		{
			ColumnDefinitions = new ColumnDefinitions("*,Auto"),
			MinHeight = 44
		};
		Grid.SetColumn(selectButton, 0);
		rowContainer.Children.Add(selectButton);
		Grid.SetColumn(actionPanel, 1);
		rowContainer.Children.Add(actionPanel);
		Grid.SetColumnSpan(progressTrack, 2);
		rowContainer.Children.Add(progressTrack);

		modelRows.Add(new ModelRowView(index, entry, selectButton, tick, statusText, actionPanel, progressTrack, progressFill));
		ModelRows.Children.Add(new Border
		{
			Classes = { "ModelRow" },
			CornerRadius = rowCorner,
			Child = rowContainer
		});
	}

	private static string ModelLabel(ModelEntry entry) => string.IsNullOrWhiteSpace(entry.Description)
		? entry.Name : $"{entry.Name}（{entry.Description}）";

	private void RefreshModelRows()
	{
		foreach (ModelRowView row in modelRows)
		{
			ModelEntry entry = row.Entry;
			ModelPackageSpec? spec = modelManager?.FindSpec(entry.File) ?? ModelCatalog.FindByModelFile(entry.File);
			ModelFileStatus status = modelManager?.GetStatus(entry.File)
				?? ModelCatalog.GetInstallStatus(AppLog.RuntimeDirectory, entry.File, spec);
			ModelTransferState? transfer = modelManager?.GetTransferState(entry.File);

			bool isDownloading = transfer is { Phase: ModelTransferPhase.Downloading };
			bool isVerifying = transfer is { Phase: ModelTransferPhase.Verifying };
			bool isTransferActive = isDownloading || isVerifying;
			bool needsVision = spec?.VisionProjector is not null && status.WeightsInstalled && !status.VisionInstalled;
			bool isPendingUninstall = string.Equals(pendingUninstallFile, entry.File, StringComparison.OrdinalIgnoreCase);

			if (isVerifying)
			{
				row.StatusText.Text = "校验中…";
				row.StatusText.Foreground = AppResources.Brush(this, "OAAccentText");
				row.StatusText.IsVisible = true;
			}
			else if (isDownloading && transfer is not null)
			{
				int pct = transfer.TotalBytes > 0
					? (int)Math.Clamp(transfer.DownloadedBytes * 100 / transfer.TotalBytes, 0, 100)
					: 0;
				string speed = transfer.BytesPerSecond > 0 ? $" · {ModelCatalog.FormatSpeed(transfer.BytesPerSecond)}" : "";
				row.StatusText.Text = $"{pct}%{speed}";
				row.StatusText.Foreground = AppResources.Brush(this, "OAAccentText");
				row.StatusText.IsVisible = true;
			}
			else if (!status.WeightsInstalled)
			{
				if (status.HasPartialDownload && spec is not null && spec.TotalBytes > 0)
				{
					int pct = (int)Math.Clamp(status.PartialBytes * 100 / spec.TotalBytes, 0, 100);
					row.StatusText.Text = $"已暂停 {pct}%";
					row.StatusText.Foreground = AppResources.Brush(this, "OAWarning");
				}
				else
				{
					row.StatusText.Text = spec is null ? "缺少文件" : "未安装";
					row.StatusText.Foreground = AppResources.Brush(this, spec is null ? "OAError" : "OAMuted");
				}
				row.StatusText.IsVisible = true;
			}
			else if (needsVision)
			{
				row.StatusText.Text = "无截图识别";
				row.StatusText.Foreground = AppResources.Brush(this, "OAWarning");
				row.StatusText.IsVisible = true;
			}
			else
			{
				row.StatusText.Text = "";
				row.StatusText.IsVisible = false;
			}

			if (isTransferActive && transfer is not null && transfer.TotalBytes > 0)
			{
				double ratio = Math.Clamp((double)transfer.DownloadedBytes / transfer.TotalBytes, 0.0, 1.0);
				double trackWidth = row.ProgressTrack.Bounds.Width > 0 ? row.ProgressTrack.Bounds.Width : 440;
				row.ProgressFill.Width = trackWidth * ratio;
				row.ProgressTrack.IsVisible = true;
			}
			else
			{
				row.ProgressTrack.IsVisible = false;
			}

			row.Tick.IsVisible = row.Index == modelIndex && !draft.OnlineMode && status.WeightsInstalled;

			string fullTip = ModelLabel(entry);
			if (!status.WeightsInstalled)
				fullTip += " · 未安装";
			AutomationProperties.SetName(row.SelectButton, $"本机模型 {fullTip}");

			row.ActionPanel.Children.Clear();
			if (modelManager is null && uninstallModel is null)
				continue;

			if (isPendingUninstall)
			{
				var cancelBtn = CreateRowActionButton("取消", "OAMuted", () =>
				{
					pendingUninstallFile = null;
					RefreshModelRows();
				});
				cancelBtn.IsEnabled = !uninstallInProgress;
				var confirmBtn = CreateRowActionButton("确认卸载", "OAError", async () =>
				{
					if (uninstallModel is null || uninstallInProgress) return;
					uninstallInProgress = true;
					RefreshModelRows();
					try
					{
						string? err = await uninstallModel(entry.File);
						pendingUninstallFile = null;
						if (err is not null)
							SetFeedback(err, isError: true);
						else
							SetFeedback($"已卸载 {entry.Name}。", isError: false);
					}
					finally
					{
						uninstallInProgress = false;
						RefreshModelRows();
					}
				});
				confirmBtn.IsEnabled = !uninstallInProgress;
				row.ActionPanel.Children.Add(cancelBtn);
				row.ActionPanel.Children.Add(confirmBtn);
			}
			else if (isTransferActive && modelManager is not null)
			{
				var cancelDownloadBtn = CreateRowActionButton("取消", "OAAccentText", () =>
				{
					modelManager.CancelDownload(entry.File);
					RefreshModelRows();
				});
				row.ActionPanel.Children.Add(cancelDownloadBtn);
			}
			else if (!status.WeightsInstalled && spec is not null && modelManager is not null)
			{
				string label = status.HasPartialDownload ? "继续" : "下载";
				var downloadBtn = CreateRowActionButton(label, "OAAccentText", () =>
				{
					SetFeedback();
					_ = modelManager.InstallModelAsync(entry.File);
					RefreshModelRows();
				});
				downloadBtn.IsEnabled = !modelManager.IsDownloading;
				row.ActionPanel.Children.Add(downloadBtn);
			}
			else if (status.WeightsInstalled)
			{
				if (needsVision && modelManager is not null)
				{
					var repairBtn = CreateRowActionButton("补齐视觉", "OAAccentText", () =>
					{
						SetFeedback();
						_ = modelManager.InstallModelAsync(entry.File);
						RefreshModelRows();
					});
					repairBtn.IsEnabled = !modelManager.IsDownloading;
					row.ActionPanel.Children.Add(repairBtn);
				}
				if (uninstallModel is not null)
				{
					var uninstallBtn = CreateRowActionButton("卸载", "OAMuted", () =>
					{
						pendingUninstallFile = entry.File;
						SetFeedback();
						RefreshModelRows();
					});
					uninstallBtn.Classes.Add("Uninstall");
					uninstallBtn.IsEnabled = !uninstallInProgress;
					row.ActionPanel.Children.Add(uninstallBtn);
				}
			}
		}
	}

	private Button CreateRowActionButton(string text, string foregroundKey, Action onClick)
	{
		var button = new Button
		{
			Classes = { "Ghost" },
			Content = text,
			Height = 28,
			Padding = new Thickness(8, 0),
			FontSize = 12,
			VerticalAlignment = VerticalAlignment.Center
		};
		AppResources.BindBrush(button, Button.ForegroundProperty, foregroundKey);
		AutomationProperties.SetName(button, text);
		button.Click += (_, _) => onClick();
		return button;
	}

	private sealed class ModelRowLabelPanel : Panel
	{
		private const double Spacing = 8;
		private readonly TextBlock nameBlock;
		private readonly TextBlock? descBlock;
		private readonly string fullLabel;
		private double nameNaturalW;
		private bool showDesc;

		public ModelRowLabelPanel(TextBlock nameBlock, TextBlock? descBlock, string fullLabel)
		{
			this.nameBlock = nameBlock;
			this.descBlock = descBlock;
			this.fullLabel = fullLabel;
			Children.Add(nameBlock);
			if (descBlock != null)
				Children.Add(descBlock);
		}

		protected override Size MeasureOverride(Size availableSize)
		{
			nameBlock.Measure(new Size(double.PositiveInfinity, availableSize.Height));
			nameNaturalW = nameBlock.DesiredSize.Width;
			double maxH = nameBlock.DesiredSize.Height;

			double descNaturalW = 0;
			if (descBlock != null)
			{
				descBlock.Measure(new Size(double.PositiveInfinity, availableSize.Height));
				descNaturalW = descBlock.DesiredSize.Width;
			}

			if (descBlock != null && (double.IsInfinity(availableSize.Width) || nameNaturalW + Spacing + descNaturalW <= availableSize.Width))
			{
				showDesc = true;
				maxH = Math.Max(maxH, descBlock.DesiredSize.Height);
				return new Size(nameNaturalW + Spacing + descNaturalW, maxH);
			}

			showDesc = false;
			descBlock?.Measure(new Size(0, 0));
			double constrainedW = double.IsInfinity(availableSize.Width) ? nameNaturalW : Math.Max(0, availableSize.Width);
			nameBlock.Measure(new Size(constrainedW, availableSize.Height));
			return new Size(Math.Min(constrainedW, nameBlock.DesiredSize.Width), nameBlock.DesiredSize.Height);
		}

		protected override Size ArrangeOverride(Size finalSize)
		{
			bool clipped = nameNaturalW > finalSize.Width || (descBlock != null && !showDesc);
			ToolTip.SetTip(this, clipped ? fullLabel : null);
			double nameW = showDesc
				? Math.Min(nameBlock.DesiredSize.Width, finalSize.Width)
				: finalSize.Width;
			double nameY = Math.Max(0, (finalSize.Height - nameBlock.DesiredSize.Height) / 2.0);
			nameBlock.Arrange(new Rect(0, nameY, nameW, nameBlock.DesiredSize.Height));

			if (descBlock != null)
			{
				if (showDesc)
				{
					double descX = nameW + Spacing;
					double descW = Math.Max(0, Math.Min(descBlock.DesiredSize.Width, finalSize.Width - descX));
					double descY = Math.Max(0, (finalSize.Height - descBlock.DesiredSize.Height) / 2.0);
					descBlock.Arrange(new Rect(descX, descY, descW, descBlock.DesiredSize.Height));
				}
				else
				{
					descBlock.Arrange(default);
				}
			}
			return finalSize;
		}
	}

	private void OnDecreaseThread(object? sender, RoutedEventArgs e)
	{
		if (autoThreads)
		{
			autoThreads = false;
			manualThreads = Math.Max(1, AppSettings.AutoThreads - 1);
			syncing = true;
			ThreadModeSegment.SelectedIndex = 1;
			syncing = false;
		}
		else
		{
			manualThreads = Math.Clamp(manualThreads - 1, 1, Math.Clamp(Environment.ProcessorCount, 1, 64));
		}
		draft = draft with { Threads = manualThreads };
		UpdateThreadControls();
	}

	private void OnIncreaseThread(object? sender, RoutedEventArgs e)
	{
		int maxThreads = Math.Clamp(Environment.ProcessorCount, 1, 64);
		if (autoThreads)
		{
			autoThreads = false;
			manualThreads = Math.Clamp(AppSettings.AutoThreads + 1, 1, maxThreads);
			syncing = true;
			ThreadModeSegment.SelectedIndex = 1;
			syncing = false;
		}
		else
		{
			manualThreads = Math.Clamp(manualThreads + 1, 1, maxThreads);
		}
		draft = draft with { Threads = manualThreads };
		UpdateThreadControls();
	}

	private void UpdateThreadControls()
	{
		int maxThreads = Math.Clamp(Environment.ProcessorCount, 1, 64);
		ThreadCountSep.IsVisible = !autoThreads;
		ThreadCountRow.IsVisible = !autoThreads;
		ThreadValue.Text = manualThreads.ToString();
		Decrease.IsEnabled = manualThreads > 1;
		Increase.IsEnabled = manualThreads < maxThreads;
	}

	internal void RefreshHotkeys()
	{
		if (recording < 0)
			RefreshKeys();
	}

	private static bool SameHotkeyBinding(string? left, string? right)
	{
		var a = HotkeyBinding.Parse(left);
		var b = HotkeyBinding.Parse(right);
		return a != null && b != null && a.Key == b.Key && a.Modifiers == b.Modifiers;
	}

	private static string FormatHotkeyDisplay(string value) =>
		string.Join(" + ", value.Split('+', StringSplitOptions.TrimEntries));

	private bool DraftSupportsScreenshots() =>
		draft.OnlineMode
			? draft.OnlineVision
			: File.Exists(AppSettings.ProjectorPath(AppLog.RuntimeDirectory, draft.ActiveModel));

	private string GetDraftScreenshotDisabledReason(HotkeyRegistrationState? reg)
	{
		if (draft.OnlineMode)
			return "在线模式未开启截图输入，可在「在线服务」中开启。";
		if (modelManager is { IsDownloading: true }
			&& string.Equals(modelManager.ActiveDownloadModelFile, draft.ActiveModel, StringComparison.OrdinalIgnoreCase))
			return "本机模型下载完成后自动生效。";
		if (!File.Exists(AppSettings.ModelPath(AppLog.RuntimeDirectory, draft.ActiveModel)))
			return "安装本机模型后自动生效。";
		if (!File.Exists(AppSettings.ProjectorPath(AppLog.RuntimeDirectory, draft.ActiveModel)))
			return "当前本机模型缺少视觉文件，在「本机模型」补齐视觉后生效。";
		return reg?.ScreenshotDisabledReason ?? "当前模式未启用截图输入。";
	}

	private void RefreshKeys()
	{
		var ink = AppResources.Brush(this, "OAInk");
		var muted = AppResources.Brush(this, "OAMuted");
		var warn = AppResources.Brush(this, "OAWarning");
		var err = AppResources.Brush(this, "OAError");
		var reg = getRegisteredHotkeys?.Invoke();
		string?[] registered = [reg?.Answer, reg?.Restart, reg?.Exit, reg?.Screenshot];
		bool draftScreenshotEnabled = DraftSupportsScreenshots();

		for (int i = 0; i < keyButtons.Length; i++)
		{
			string value = values[i];
			bool parsed = HotkeyBinding.Parse(value) != null;
			bool unchanged = SameHotkeyBinding(value, OriginalKeyValue(i))
				|| string.Equals(value, OriginalKeyValue(i), StringComparison.OrdinalIgnoreCase);
			string label = !parsed ? "未设置" : FormatHotkeyDisplay(value);
			IBrush keyForeground = ink;
			string? hintText = null;
			IBrush hintForeground = muted;

			if (i == 3 && reg != null)
			{
				if (!draftScreenshotEnabled)
				{
					if (parsed)
						keyForeground = muted;
					hintText = GetDraftScreenshotDisabledReason(reg);
					hintForeground = muted;
				}
				else if (!reg.ScreenshotEnabled)
				{
					hintText = "保存后将自动注册截图快捷键。";
					hintForeground = muted;
				}
				else if (unchanged && parsed && string.IsNullOrWhiteSpace(registered[i]))
				{
					label += "（未注册）";
					keyForeground = warn;
					hintText = "此快捷键已被系统或其他应用占用，请点击更换。";
					hintForeground = warn;
				}
			}
			else if (reg != null && unchanged && parsed)
			{
				if (string.IsNullOrWhiteSpace(registered[i]))
				{
					label += "（未注册）";
					keyForeground = warn;
					hintText = "此快捷键已被系统或其他应用占用，请点击更换。";
					hintForeground = warn;
				}
				else if (!SameHotkeyBinding(value, registered[i]))
				{
					label += "（已占用）";
					keyForeground = warn;
					hintText = $"已被其他应用占用，当前临时使用 {FormatHotkeyDisplay(registered[i]!)}。";
					hintForeground = warn;
				}
			}

			if (recording != i)
			{
				keyButtons[i].Content = label;
				keyButtons[i].Foreground = keyForeground;
			}

			if (!string.IsNullOrEmpty(keyValidationErrors[i]))
			{
				errors[i].Text = keyValidationErrors[i];
				errors[i].Foreground = err;
				errors[i].IsVisible = true;
			}
			else if (!string.IsNullOrEmpty(hintText))
			{
				errors[i].Text = hintText;
				errors[i].Foreground = hintForeground;
				errors[i].IsVisible = true;
			}
			else
			{
				errors[i].Text = "";
				errors[i].IsVisible = false;
			}
		}
	}

	private string OriginalKeyValue(int index) => index switch
	{
		0 => originalSettings.AnswerHotkey,
		1 => originalSettings.RestartHotkey,
		2 => originalSettings.ExitHotkey,
		_ => originalSettings.ScreenshotHotkey
	};

	private void OnRecord(object? sender, RoutedEventArgs e)
	{
		int index = Array.IndexOf(keyButtons, sender);
		bool cancel = recording == index;
		StopRecording();
		SetFeedback();
		if (cancel || index < 0) return;
		recording = index;
		setRecording(true);
		var accent = AppResources.Brush(this, "OAAccentText");
		if (!keyButtons[index].IsFocused)
			keyButtons[index].Focus(NavigationMethod.Pointer);
		keyButtons[index].Content = "按下组合键…";
		keyButtons[index].Foreground = accent;
	}

	private void StopRecording()
	{
		if (recording < 0) return;
		recording = -1;
		setRecording(false);
		RefreshKeys();
	}

	private void OnWindowKeyDown(object? sender, KeyEventArgs e)
	{
		if (recording < 0)
		{
			if (e.Key == Key.Escape)
			{
				e.Handled = true;
				if (modePopup != null)
					modePopup.Dismiss(PopupCloseReason.Escape);
				else
					Close();
			}
			else if (modePopup == null
				&& TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() == ModePicker
				&& e.Key is Key.Down or Key.Enter or Key.Space)
			{
				e.Handled = true;
				OpenModePicker(openedByKeyboard: true);
			}
			else if (e.Key == Key.Enter
				&& TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() is not (Button or AppleSwitch))
			{
				e.Handled = true;
				OnSave(Save, e);
			}
			return;
		}

		if (e.Key == Key.Tab) { StopRecording(); return; }
		e.Handled = true;
		if (e.Key == Key.Escape) { StopRecording(); SetFeedback(); return; }
		if (e.Key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift) return;

		string keyName = e.Key switch
		{
			>= Key.A and <= Key.Z => e.Key.ToString(),
			>= Key.D0 and <= Key.D9 => ((char)('0' + (e.Key - Key.D0))).ToString(),
			>= Key.F1 and <= Key.F12 => e.Key.ToString(),
			Key.Space => "Space",
			_ => string.Empty
		};
		string mods = (e.KeyModifiers.HasFlag(KeyModifiers.Control) ? "Ctrl+" : "")
			+ (e.KeyModifiers.HasFlag(KeyModifiers.Alt) ? "Alt+" : "")
			+ (e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? "Shift+" : "");
		string label = mods + keyName;

		if (HotkeyBinding.Parse(label) is null)
		{
			KeyError(recording, "请使用 Ctrl、Alt 或 Shift 搭配字母、数字、空格或 F1–F12。");
			return;
		}
		int action = recording;
		values[action] = label;
		StopRecording();
		SetFeedback();
		ValidateKey(action);
	}

	private void KeyError(int button, string message)
	{
		keyValidationErrors[button] = message;
		RefreshKeys();
	}

	private bool ValidateKey(int index, bool checkAvailability = true)
	{
		keyValidationErrors[index] = null;
		var binding = HotkeyBinding.Parse(values[index]);
		if (binding is null)
			KeyError(index, "请设置有效的快捷键。");
		else if (values.Where((_, i) => i != index).Select(HotkeyBinding.Parse)
			.Any(other => other?.Key == binding.Key && other.Modifiers == binding.Modifiers))
			KeyError(index, "此快捷键已用于其他操作，请重新录制。");
		else if (checkAvailability && !canRegister(binding))
			KeyError(index, "此快捷键已被系统或其他应用占用。");
		else
		{
			RefreshKeys();
			return true;
		}
		return false;
	}

	private void SetFeedback(string? message = null, bool isError = true)
	{
		feedbackIsError = isError;
		Array.Clear(keyValidationErrors);
		RefreshKeys();
		Feedback.Text = message ?? "";
		Feedback.Foreground = AppResources.Brush(this, isError ? "OAError" : "OAPositive");
		Feedback.IsVisible = !string.IsNullOrEmpty(message);
	}

	private void OnCancel(object? sender, RoutedEventArgs e) => Close();

	private void OnSave(object? sender, RoutedEventArgs e)
	{
		modePopup?.Dismiss();
		StopRecording();
		SetFeedback();

		bool draftScreenshotEnabled = DraftSupportsScreenshots();
		for (int i = 0; i < values.Length; i++)
		{
			bool checkAvailability = i != 3
				|| draftScreenshotEnabled
				|| !SameHotkeyBinding(values[3], originalSettings.ScreenshotHotkey);
			if (ValidateKey(i, checkAvailability)) continue;
			string error = keyValidationErrors[i] ?? "";
			SelectPage(1);
			KeyError(i, error);
			return;
		}

		if (modelIndex < 0)
		{
			SelectPage(2);
			SetFeedback("请选择一个模型。");
			return;
		}

		string rawUrl = OnlineBaseUrlBox.Text ?? "";
		bool urlOk = AppSettings.TryNormalizeBaseUrl(rawUrl, AllowLocalHttpSwitch.IsChecked, out string normalizedUrl, out string? urlError);
		if (draft.OnlineMode && !urlOk)
		{
			SelectPage(3);
			UrlErrorText.Text = urlError ?? "接口地址无效。";
			UrlErrorText.IsVisible = true;
			SetFeedback("请先修正接口地址。");
			return;
		}

		string rawSecret = (Secret.Text ?? "").Trim();
		if (rawSecret.Length > 0)
		{
			if (!urlOk)
			{
				SelectPage(3);
				SetFeedback("请先修正接口地址再保存 API Key。");
				return;
			}
			if (!ApiCredential.Write(normalizedUrl, rawSecret))
			{
				SelectPage(3);
				SetFeedback("密钥保存失败，当前会话密钥未改变。");
				return;
			}
			Secret.Text = "";
		}

		if (draft.OnlineMode && !ApiCredential.HasCredential(normalizedUrl))
		{
			SelectPage(3);
			SetFeedback("请先为当前接口填写 API Key。");
			return;
		}

		string file = draft.Models[modelIndex].File;
		bool switchingToLocalModel = originalSettings.OnlineMode
			|| !string.Equals(file, originalSettings.ActiveModel, StringComparison.OrdinalIgnoreCase);
		if (!draft.OnlineMode && switchingToLocalModel && !File.Exists(AppSettings.ModelPath(AppLog.RuntimeDirectory, file)))
		{
			SelectPage(2);
			SetFeedback($"缺少模型文件 {file}。");
			return;
		}

		var updated = draft with
		{
			AnswerHotkey = values[0],
			RestartHotkey = values[1],
			ExitHotkey = values[2],
			ScreenshotHotkey = values[3],
			RetrievalEnabled = Retrieval.IsChecked,
			ShowInferenceDot = Indicator.IsChecked,
			Threads = autoThreads ? 0 : manualThreads,
			OnlineMode = draft.OnlineMode,
			OnlineBaseUrl = urlOk ? normalizedUrl : rawUrl.Trim(),
			OnlineModel = string.IsNullOrWhiteSpace(OnlineModelBox.Text) ? AppSettings.DefaultOnlineModel : OnlineModelBox.Text.Trim(),
			OnlineVision = OnlineVisionSwitch.IsChecked,
			AllowLocalHttp = AllowLocalHttpSwitch.IsChecked,
			ActiveModel = file
		};

		var merged = AppSettings.MergeDraft(originalSettings, picker.Current, updated, out bool modelConflict);
		if (modelConflict && !confirmedConflictOverwrite)
		{
			confirmedConflictOverwrite = true;
			SetFeedback("答题模式已从外部变更，再次点击保存将覆盖为当前选择。");
			return;
		}

		try
		{
			if (applySettings(merged) is { } error)
			{
				SetFeedback(error);
				return;
			}
			Close();
		}
		catch (Exception error) when (error is IOException or UnauthorizedAccessException)
		{
			SetFeedback($"保存配置失败。{error.Message}");
		}
	}

	private void BeginDrag(object? sender, PointerPressedEventArgs e)
	{
		if (!e.GetCurrentPoint(TitleGrip).Properties.IsLeftButtonPressed) return;
		modePopup?.Dismiss();
		BeginMoveDrag(e);
	}
}
