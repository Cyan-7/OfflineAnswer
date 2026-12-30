using System.Text.RegularExpressions;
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

public sealed partial class AnswerWindow : Window
{
	private const int WmSizing = 0x0214;
	private const double LogicalW = 392;
	private const double IdleWidth = 312;
	private const double ReadingMinWidth = 340;
	private const double HistoryHeightDip = 336;
	private const double ShortMinHeightDip = 148;
	private const double MaxAutoHeightDip = 520;
	private const double DropdownGapDip = 6;
	private const double OuterMarginDip = 8;

	private readonly AnswerWorkflow workflow;
	private readonly ModelPicker picker;
	private readonly Action? openSettings;
	private readonly Action<bool>? onRetry;
	private readonly Action? onShown;

	private TextBlock? modeValueBlock;
	private RotateTransform? modeChevronRotate;
	private ModelPopupWindow? activePopup;
	private Control? activePopupTrigger;
	private DispatcherTimer? deactivateTimer;
	private Win32Properties.CustomWndProcHookCallback? wndProcHook;

	private SelectableTextBlock? streamBlock;
	private string selection = "";
	private bool closing;
	private long dismissed;
	private System.Drawing.Point lastPress;
	private System.Drawing.Point lastAnchor;
	private AnswerView? rendered;
	private Guid? renderedRequestId;
	private bool wasRenderedStreaming;
	private int renderVersion;
	private int renderQueued;
	private int heightAdjustQueued;
	private bool userResized;
	private bool compactLayout;
	private bool dragging;
	private System.Drawing.Point dragCursorStart;
	private PixelPoint dragWindowStart;

	internal AnswerWindow(
		AnswerWorkflow workflow,
		ModelPicker picker,
		Action? openSettings = null,
		Action<bool>? onRetry = null,
		Action? onShown = null)
	{
		this.workflow = workflow;
		this.picker = picker;
		this.openSettings = openSettings;
		this.onRetry = onRetry;
		this.onShown = onShown;

		InitializeComponent();
		NativeGlassWindow.Configure(this);

		UpdateStaticIcons();
		BuildModeTrigger();

		picker.Changed += OnModeChanged;
		workflow.Changed += OnWorkflowChanged;
		workflow.PublishLiveText = false;
		ActualThemeVariantChanged += (_, _) => UpdateStatusIndicator(workflow.View);
		PositionChanged += (_, _) => activePopup?.Dismiss();

		Scroll.ScrollChanged += (_, _) => UpdateScrollRules();

		TitleGrip.PointerPressed += BeginDrag;
		TitleGrip.PointerMoved += MoveDrag;
		TitleGrip.PointerReleased += EndDrag;
		TitleGrip.PointerCaptureLost += OnDragCaptureLost;

		wndProcHook = OnWndProc;
		Win32Properties.AddWndProcHookCallback(this, wndProcHook);

		Deactivated += (_, _) => ScheduleDeactivateCheck();
		Closing += (_, e) =>
		{
			if (closing) return;
			e.Cancel = true;
			activePopup?.Dismiss();
			workflow.PublishLiveText = false;
			Hide();
		};
		AddHandler(PointerPressedEvent, OnOwnerPointerPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
		AddHandler(KeyDownEvent, OnKey, RoutingStrategies.Tunnel);
	}

	private nint OnWndProc(nint hWnd, uint msg, nint wParam, nint lParam, ref bool handled)
	{
		if (msg == WmSizing)
			userResized = true;
		return 0;
	}

	private void UpdateStaticIcons()
	{
		PrevHistory.Content = Icons.Left("OAInk");
		NextHistory.Content = Icons.Right("OAInk");
		MoreButton.Content = Icons.More("OAInk");
	}

	private void BuildModeTrigger()
	{
		Mode.Content = Icons.CreateDropdownTriggerContent(
			picker.Label,
			this,
			out modeValueBlock,
			out modeChevronRotate);
		AutomationProperties.SetName(Mode, $"答题模式，{picker.Label}");
	}

	private void UpdateModeLabel()
	{
		if (modeValueBlock == null)
			BuildModeTrigger();
		else
			modeValueBlock.Text = picker.Label;
		AutomationProperties.SetName(Mode, $"答题模式，{picker.Label}");
	}

	private void ScheduleDeactivateCheck()
	{
		if (closing || !IsVisible) return;
		deactivateTimer?.Stop();
		deactivateTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(35) };
		deactivateTimer.Tick += (_, _) =>
		{
			deactivateTimer?.Stop();
			if (closing || !IsVisible) return;
			bool popupActive = activePopup is { IsVisible: true, IsPopupClosing: false, IsActive: true };
			if (!IsActive && !popupActive)
			{
				activePopup?.Dismiss();
				lastPress = Win32Platform.CursorPosition;
				dismissed = Environment.TickCount64;
				workflow.PublishLiveText = false;
				Hide();
			}
		};
		deactivateTimer.Start();
	}

	private void OnOwnerPointerPressed(object? sender, PointerPressedEventArgs e)
	{
		if (activePopup is not { IsPopupClosing: false }) return;
		if (activePopupTrigger != null && e.Source is Visual src && IsVisualDescendant(src, activePopupTrigger))
			return;
		activePopup?.Dismiss();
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

	private void OnModeChanged()
	{
		Dispatcher.UIThread.Post(() =>
		{
			if (closing || !IsVisible) return;
			UpdateModeLabel();
			UpdateActionButtons(workflow.View);
		});
	}

	private void OnWorkflowChanged()
	{
		if (closing) return;
		if (Interlocked.Exchange(ref renderQueued, 1) != 0) return;
		Dispatcher.UIThread.Post(() =>
		{
			Interlocked.Exchange(ref renderQueued, 0);
			if (closing) return;
			if (IsVisible) RenderView();
			else rendered = null;
		});
	}

	internal void Toggle(System.Drawing.Point anchor)
	{
		if (IsVisible)
		{
			activePopup?.Dismiss();
			workflow.PublishLiveText = false;
			Hide();
			return;
		}
		var hit = Win32Platform.DoubleClickSize;
		if (Environment.TickCount64 - dismissed < Win32Platform.DoubleClickTimeMs
			&& Math.Abs(lastPress.X - anchor.X) <= hit.Width
			&& Math.Abs(lastPress.Y - anchor.Y) <= hit.Height)
		{
			dismissed = 0;
			return;
		}

		lastAnchor = anchor;
		userResized = false;
		workflow.PublishLiveText = true;
		workflow.FlushLiveView();

		RenderView();
		double initialH = MeasureDesiredHeight(workflow.View);
		PositionForAnchor(initialH);
		Show();
		Activate();
		QueueAutoHeight();
		if (TryGetPlatformHandle()?.Handle is nint hwnd && hwnd != 0)
			Win32Platform.BringToForeground(hwnd);
		onShown?.Invoke();
	}

	private void SetReadingWidth(bool idle)
	{
		if (userResized || compactLayout == idle) return;
		compactLayout = idle;
		double target = idle ? IdleWidth : LogicalW;
		double previous = Width;
		MinWidth = idle ? IdleWidth : ReadingMinWidth;
		if (Math.Abs(previous - target) < 0.5) return;
		Width = target;
		if (!IsVisible || TryGetPlatformHandle()?.Handle is not nint hwnd || hwnd == 0) return;

		// Keep the model trigger in place while expanding toward the left.
		var area = Win32Platform.GetWorkingAreaFromWindow(hwnd);
		int inset = Win32Platform.Pixels(OuterMarginDip, RenderScaling);
		int x = Position.X + (int)Math.Round((previous - target) * RenderScaling);
		int maxX = area.Right - inset - Win32Platform.Pixels(target, RenderScaling);
		Position = new PixelPoint(Math.Clamp(x, area.Left + inset, Math.Max(area.Left + inset, maxX)), Position.Y);
	}

	private void PositionForAnchor(double logicalH)
	{
		var anchor = lastAnchor == System.Drawing.Point.Empty ? Win32Platform.CursorPosition : lastAnchor;
		var area = Win32Platform.GetWorkingAreaFromPoint(anchor);
		double scale = Win32Platform.GetScaleFromPoint(anchor);
		double maxDip = Math.Min(MaxAutoHeightDip, Math.Max(260, area.Height / scale * 0.72));
		double clampedH = Math.Clamp(logicalH, MinHeight, maxDip);
		var avoid = Win32Platform.GetAvoidPanelBounds(area, anchor);
		int w = Win32Platform.Pixels(Width > 0 ? Width : LogicalW, scale);
		int h = Win32Platform.Pixels(clampedH, scale);
		var bounds = MenuPlacement.MenuBounds(area, avoid, anchor, new System.Drawing.Size(w, h), Win32Platform.Pixels(8, scale), preferAbove: true);

		Position = new PixelPoint(bounds.X, bounds.Y);
		Height = clampedH;
	}

	private void ApplyAutoHeight(double logicalH)
	{
		if (userResized || !IsVisible) return;
		var anchor = lastAnchor == System.Drawing.Point.Empty ? Win32Platform.CursorPosition : lastAnchor;
		var area = Win32Platform.GetWorkingAreaFromPoint(anchor);
		double scale = Win32Platform.GetScaleFromPoint(anchor);
		double maxDip = Math.Min(MaxAutoHeightDip, Math.Max(260, area.Height / scale * 0.72));
		double clampedH = Math.Clamp(logicalH, MinHeight, maxDip);
		if (Math.Abs(clampedH - Height) <= 0.5) return;

		int hPx = Win32Platform.Pixels(clampedH, scale);
		int bottomPx = Position.Y + hPx;
		int maxBottomPx = area.Bottom - Win32Platform.Pixels(OuterMarginDip, scale);
		if (bottomPx > maxBottomPx)
		{
			int newY = Math.Max(area.Top + Win32Platform.Pixels(OuterMarginDip, scale), maxBottomPx - hPx);
			Position = new PixelPoint(Position.X, newY);
		}
		Height = clampedH;
	}

	private double MeasureDesiredHeight(AnswerView view)
	{
		// Paging changes only the contents of the viewport, never the reading frame.
		if (view.Phase != AnswerPhase.Idle && view.HistoryCount > 1)
			return HistoryHeightDip;

		double hostW = double.IsFinite(Width) && Width > 0 ? Width : LogicalW;
		TitleGrip.Measure(new Size(hostW, double.PositiveInfinity));
		double topH = Math.Max(52, TitleGrip.DesiredSize.Height);

		if (view.Phase == AnswerPhase.Idle)
		{
			EmptyState.Measure(new Size(hostW, double.PositiveInfinity));
			return Math.Max(MinHeight, topH + EmptyState.DesiredSize.Height);
		}
		if (view.Phase == AnswerPhase.Running && view.Text.Length == 0)
			return ShortMinHeightDip;

		// DesiredSize already includes each element's Margin; never add Margin twice.
		ContentStack.Measure(new Size(hostW, double.PositiveInfinity));
		double footH = 14;
		if (FooterBar.IsVisible)
		{
			FooterBar.Measure(new Size(hostW, double.PositiveInfinity));
			footH = Math.Max(58, FooterBar.DesiredSize.Height);
		}
		return Math.Max(ShortMinHeightDip, topH + ContentStack.DesiredSize.Height + footH);
	}

	private void QueueAutoHeight()
	{
		if (userResized || !IsVisible) return;
		if (Interlocked.Exchange(ref heightAdjustQueued, 1) != 0) return;
		Dispatcher.UIThread.Post(() =>
		{
			Interlocked.Exchange(ref heightAdjustQueued, 0);
			if (closing || !IsVisible || userResized) return;
			var current = workflow.View;
			double targetH = MeasureDesiredHeight(current);
			if (current.Streaming && targetH < Height) return;
			ApplyAutoHeight(targetH);
			UpdateScrollRules();
		}, DispatcherPriority.Loaded);
	}

	internal void UpdateHint()
	{
		if (IsVisible) RenderView();
	}

	internal void DismissForCapture()
	{
		if (IsVisible)
		{
			activePopup?.Dismiss();
			workflow.PublishLiveText = false;
			Hide();
		}
	}

	private void UpdateScrollRules()
	{
		double offsetY = Scroll.Offset.Y;
		double maxOffset = Math.Max(0, Scroll.Extent.Height - Scroll.Viewport.Height);
		TopRule.Opacity = Math.Clamp(offsetY / 16.0, 0.0, 1.0);
		BottomRule.Opacity = maxOffset > 2 ? Math.Clamp((maxOffset - offsetY) / 16.0, 0.0, 1.0) : 0.0;
	}

	private void RenderView()
	{
		var view = workflow.View;
		bool idle = view.Phase == AnswerPhase.Idle;
		bool busy = view.Phase == AnswerPhase.Running;
		bool failed = view.Phase == AnswerPhase.Failed;
		bool loading = busy && view.Text.Length == 0;
		bool recordChanged = renderedRequestId != view.RequestId;
		bool phaseChanged = rendered?.Phase != view.Phase;

		if (!IsVisible || phaseChanged) SetReadingWidth(idle);
		UpdateModeLabel();

		// The model trigger stays on the right across all states.
		State.IsVisible = busy;
		if (busy)
			State.Text = string.IsNullOrEmpty(view.Stage) ? "生成中" : view.Stage;

		bool hasHistory = view.HistoryCount > 1 && !busy && !idle && (!failed || view.RequestId.HasValue);
		PagerPanel.IsVisible = hasHistory;
		if (hasHistory)
		{
			HistoryCounter.Text = $"{view.HistoryIndex + 1} / {view.HistoryCount}";
			PrevHistory.IsEnabled = view.HistoryIndex > 0;
			NextHistory.IsEnabled = view.HistoryIndex < view.HistoryCount - 1;
		}

		// Empty state bound to live registered hotkeys.
		IdleModeLabel.IsVisible = IdleRule.IsVisible = idle;
		EmptyState.IsVisible = idle;
		if (idle)
		{
			string? ansKey = workflow.AnswerShortcut;
			string? shotKey = workflow.ScreenshotShortcut;
			TextHintRow.IsVisible = !string.IsNullOrWhiteSpace(ansKey);
			TextKeyLabel.Text = FormatKeyLabel(ansKey);
			ShotHintRow.IsVisible = !string.IsNullOrWhiteSpace(shotKey);
			ShotKeyLabel.Text = FormatKeyLabel(shotKey);
			ShortcutGrid.IsVisible = TextHintRow.IsVisible || ShotHintRow.IsVisible;
			ShortcutGrid.Columns = TextHintRow.IsVisible && ShotHintRow.IsVisible ? 2 : 1;
			OpenSettings.IsVisible = openSettings != null && string.IsNullOrWhiteSpace(ansKey);
		}

		// Question header with actual historical origin when it differs from current provider.
		string questionSummary = Regex.Replace(view.Question, @"\s+", " ").Trim();
		if (!idle && !failed && view.Origin is { } origin && origin != workflow.CurrentProvider)
		{
			questionSummary = string.IsNullOrEmpty(questionSummary)
				? origin.ShortLabel
				: $"{origin.ShortLabel}　{questionSummary}";
		}
		QuestionHeader.Text = questionSummary;
		QuestionHeader.IsVisible = !idle && !loading && !failed && questionSummary.Length > 0;

		Progress.IsVisible = loading;
		Progress.IsIndeterminate = loading && !Win32Platform.IsReducedMotionEnabled();
		Scroll.IsVisible = !idle && !loading;

		SourceFooter.Text = string.IsNullOrEmpty(view.ReferenceSource) ? "" : $"来源：{view.ReferenceSource}";
		SourceFooter.IsVisible = !idle && !loading && !failed && !string.IsNullOrEmpty(view.ReferenceSource);

		FooterBar.IsVisible = !idle;
		// Give short objective answers a deliberate position within the fixed history viewport.
		bool centerAnswer = hasHistory && view.Phase == AnswerPhase.Complete
			&& AnswerTextFormatter.IsShortObjectiveAnswer(view.Text);
		ContentStack.VerticalAlignment = centerAnswer ? VerticalAlignment.Center : VerticalAlignment.Top;
		QuestionHeader.TextAlignment = centerAnswer ? TextAlignment.Center : TextAlignment.Left;
		SourceFooter.TextAlignment = QuestionHeader.TextAlignment;
		UpdateStatusIndicator(view);
		UpdateActionButtons(view);

		bool historyLayoutChanged = (rendered?.HistoryCount > 1) != (view.HistoryCount > 1);
		if (recordChanged || phaseChanged || historyLayoutChanged || rendered?.Text != view.Text)
		{
			// Capture scroll state & version BEFORE posting UI scroll callback.
			int capturedVersion = ++renderVersion;
			bool prevWasStreaming = wasRenderedStreaming && !recordChanged;
			bool wasAtBottom = Scroll.Offset.Y >= Math.Max(0, Scroll.Extent.Height - Scroll.Viewport.Height - 8);
			double savedOffsetY = Scroll.Offset.Y;

			if (view.Streaming && !loading)
			{
				if (recordChanged || (rendered?.Text is { Length: > 0 } prev && !view.Text.StartsWith(prev, StringComparison.Ordinal)))
					ResetBody();
				AppendStream(view.Text, wasAtBottom, capturedVersion, view.RequestId);
			}
			else
			{
				ResetBody();
				if (view.Text.Length > 0)
					ShowAnswerContent(view);

				Dispatcher.UIThread.Post(() =>
				{
					if (closing || capturedVersion != renderVersion) return;
					double maxOffset = Math.Max(0, Scroll.Extent.Height - Scroll.Viewport.Height);
					if (prevWasStreaming && wasAtBottom && maxOffset > 0)
						Scroll.ScrollToEnd();
					else if (prevWasStreaming && savedOffsetY > 0)
						Scroll.Offset = new Vector(0, Math.Min(savedOffsetY, maxOffset));
					else
						Scroll.Offset = Vector.Zero;
					UpdateScrollRules();
				}, DispatcherPriority.Loaded);
			}

			QueueAutoHeight();
		}
		else if (rendered?.HistoryCount != view.HistoryCount || idle)
		{
			QueueAutoHeight();
		}

		if (IsVisible) workflow.ConfirmPresentation(view);
		rendered = view;
		renderedRequestId = view.RequestId;
		wasRenderedStreaming = view.Streaming;
	}

	private void UpdateStatusIndicator(AnswerView view)
	{
		if (view.Phase is AnswerPhase.Running or AnswerPhase.Failed or AnswerPhase.Idle)
		{
			StatusPanel.IsVisible = false;
			return;
		}

		string dotKey;
		string text;
		string textKey = "OAMuted";

		if (view.Phase == AnswerPhase.Partial)
		{
			dotKey = textKey = "OAWarning";
			text = view.EndReason switch
			{
				GenerationEndReason.TimedOut => "未完成 · 超时",
				GenerationEndReason.Stalled => "未完成 · 无进展",
				GenerationEndReason.UserCancelled => "未完成 · 已停止",
				GenerationEndReason.Repetition => "未完成 · 重复输出",
				GenerationEndReason.ContextLimit or GenerationEndReason.OutputLimit or GenerationEndReason.LengthLimitUnknown => "未完成 · 长度限制",
				_ => "未完成 · 已中断"
			};
			if (view.IsClipboardCurrent) text += " · 已复制";
		}
		else if (view.DeliveryPending)
		{
			dotKey = "OAAccent";
			text = "正在写入…";
		}
		else if (view.IsClipboardCurrent)
		{
			dotKey = "OAPositive";
			text = "已复制";
			textKey = "OAInk";
		}
		else if (view.Delivery == ClipboardWrite.Written)
		{
			dotKey = "OAMuted";
			text = "历史记录";
		}
		else if (view.Delivery == ClipboardWrite.Changed)
		{
			dotKey = "OAWarning";
			text = "未复制 · 剪贴板已更新";
			textKey = "OAWarning";
		}
		else if (view.Delivery == ClipboardWrite.Busy)
		{
			dotKey = "OAError";
			text = "复制失败";
			textKey = "OAError";
		}
		else
		{
			StatusPanel.IsVisible = false;
			return;
		}

		StatusPanel.IsVisible = true;
		StatusDot.Fill = AppResources.Brush(this, dotKey);
		StatusText.Foreground = AppResources.Brush(this, textKey);
		StatusText.Text = text;
	}

	private void UpdateActionButtons(AnswerView view)
	{
		bool busy = view.Phase == AnswerPhase.Running;
		bool ready = view.Phase is AnswerPhase.Complete or AnswerPhase.Partial;
		bool failed = view.Phase == AnswerPhase.Failed;
		bool needsCross = workflow.RequiresCrossTargetConfirmation(out _, out var target, out _);

		MoreButton.IsVisible = ready || (failed && view.CanRetry);

		if (busy)
		{
			SetPrimaryStyle("Secondary");
			PrimaryAction.Content = "停止";
			PrimaryAction.IsEnabled = true;
			AutomationProperties.SetName(PrimaryAction, "停止答题");
		}
		else if (failed)
		{
			if (view.CanRetry && onRetry != null)
			{
				string label = needsCross ? $"发送到 {target.ServiceName}" : "重试";
				SetPrimaryStyle("Primary");
				PrimaryAction.Content = label;
				PrimaryAction.IsEnabled = true;
				AutomationProperties.SetName(PrimaryAction, label);
			}
			else
			{
				SetPrimaryStyle("Secondary");
				PrimaryAction.Content = "关闭";
				PrimaryAction.IsEnabled = true;
				AutomationProperties.SetName(PrimaryAction, "关闭窗口");
			}
		}
		else if (ready)
		{
			bool hasSel = selection.Length > 0;
			string label = hasSel ? "复制所选" : "复制答案";
			SetPrimaryStyle(view.IsClipboardCurrent && !hasSel ? "Secondary" : "Primary");
			PrimaryAction.Content = label;
			PrimaryAction.IsEnabled = view.Text.Length > 0;
			AutomationProperties.SetName(PrimaryAction, label);
		}
	}

	private void SetPrimaryStyle(string styleClass)
	{
		PrimaryAction.Classes.Clear();
		PrimaryAction.Classes.Add(styleClass);
	}

	private static string FormatKeyLabel(string? binding)
	{
		if (string.IsNullOrWhiteSpace(binding)) return "";
		var parts = binding.Split('+', StringSplitOptions.TrimEntries);
		// Keep modifier groups compact and wrap only between complete keys.
		return string.Join(parts.Length > 2 ? "+\u200B" : " + ", parts);
	}

	private void ResetBody()
	{
		streamBlock = null;
		selection = "";
		Blocks.Children.Clear();
	}

	private void AppendStream(string text, bool follow, int capturedVersion, Guid? requestId)
	{
		streamBlock ??= AddText("", code: false, shortHero: false);
		streamBlock.Text = text;
		if (follow)
		{
			Dispatcher.UIThread.Post(() =>
			{
				if (closing || capturedVersion != renderVersion || renderedRequestId != requestId) return;
				Scroll.ScrollToEnd();
				UpdateScrollRules();
			});
		}
	}

	private void ShowAnswerContent(AnswerView view)
	{
		bool isShortHero = view.Phase == AnswerPhase.Complete
			&& AnswerTextFormatter.IsShortObjectiveAnswer(view.Text);
		if (isShortHero)
		{
			var answer = AddText(view.Text.Trim(), code: false, shortHero: true);
			if (view.HistoryCount > 1)
			{
				answer.TextAlignment = TextAlignment.Center;
				answer.FontSize = 30;
				answer.LineHeight = 40;
			}
			return;
		}
		if (view.Presentation is { } presentation)
		{
			foreach (var section in presentation.Blocks)
			{
				var block = AddText(section.Text, section.Code, shortHero: false);
				ApplyFormatting(block, section);
			}
			return;
		}
		foreach (var (segText, isCode) in AnswerTextFormatter.SegmentAnswerText(view.Text))
			AddText(segText, isCode, shortHero: false);
	}

	internal static void ApplyFormatting(SelectableTextBlock block, AnswerBlock section)
	{
		if (section.Code || section.Runs == null) return;
		if (section.Heading > 0)
		{
			block.FontSize = section.Heading <= 2 ? 18 : 16;
			block.FontWeight = FontWeight.SemiBold;
			block.LineHeight = 26;
			block.Margin = new Thickness(0, 5, 0, 2);
		}
		block.Text = null;
		var inlines = block.Inlines!;
		if (section.Bullet)
		{
			block.Margin = new Thickness(8, 0, 0, 0);
			inlines.Add(new Avalonia.Controls.Documents.Run("•  "));
		}
		foreach (var part in section.Runs)
		{
			var run = new Avalonia.Controls.Documents.Run(part.Text);
			if (part.Style.HasFlag(AnswerStyle.Bold)) run.FontWeight = FontWeight.Bold;
			if (part.Style.HasFlag(AnswerStyle.Italic)) run.FontStyle = FontStyle.Italic;
			if (part.Style.HasFlag(AnswerStyle.Mono)) run.FontFamily = AppResources.MonoFontFamily;
			inlines.Add(run);
		}
	}

	private SelectableTextBlock AddText(string text, bool code, bool shortHero)
	{
		var block = new SelectableTextBlock
		{
			Text = text,
			TextWrapping = code ? TextWrapping.NoWrap : TextWrapping.Wrap,
			FontFamily = code ? AppResources.MonoFontFamily : AppResources.InterfaceFontFamily,
			FontSize = code ? 13 : (shortHero ? 22 : 14),
			LineHeight = code ? 20 : (shortHero ? 30 : 21),
			FontWeight = shortHero ? FontWeight.SemiBold : FontWeight.Normal
		};
		AppResources.BindBrush(block, TextBlock.ForegroundProperty, "OAInk");
		AppResources.BindBrush(block, SelectableTextBlock.SelectionBrushProperty, "OASelection");
		block.PropertyChanged += (_, e) =>
		{
			if (e.Property == SelectableTextBlock.SelectedTextProperty)
			{
				selection = block.SelectedText ?? "";
				UpdateActionButtons(workflow.View);
			}
		};

		if (!code)
		{
			Blocks.Children.Add(block);
		}
		else
		{
			block.Margin = new Thickness(12, 2, 12, 10);
			var codeScroll = new ScrollViewer
			{
				HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
				VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
				Content = block
			};

			bool wrapped = false;
			var wrapBtn = new Button
			{
				Content = "换行",
				Height = 24,
				Padding = new Thickness(6, 0),
				FontSize = 12
			};
			wrapBtn.Classes.Add("Ghost");
			AppResources.BindBrush(wrapBtn, Button.ForegroundProperty, "OAMuted");
			AutomationProperties.SetName(wrapBtn, "切换代码换行");
			wrapBtn.Click += (_, _) =>
			{
				wrapped = !wrapped;
				block.TextWrapping = wrapped ? TextWrapping.Wrap : TextWrapping.NoWrap;
				codeScroll.HorizontalScrollBarVisibility = wrapped ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto;
				wrapBtn.Content = wrapped ? "不换行" : "换行";
				QueueAutoHeight();
			};

			var copyBtn = new SpringButton
			{
				Content = "复制",
				Height = 24,
				Padding = new Thickness(6, 0),
				FontSize = 12
			};
			copyBtn.Classes.Add("Ghost");
			AppResources.BindBrush(copyBtn, Button.ForegroundProperty, "OAMuted");
			AutomationProperties.SetName(copyBtn, "复制代码");
			copyBtn.Click += async (_, _) =>
			{
				if (CopyText(text))
				{
					copyBtn.Content = "已复制";
					await Task.Delay(1200);
					copyBtn.Content = "复制";
				}
			};

			var toolbar = new StackPanel
			{
				Orientation = Orientation.Horizontal,
				Spacing = 2,
				HorizontalAlignment = HorizontalAlignment.Right,
				VerticalAlignment = VerticalAlignment.Center,
				Margin = new Thickness(8, 2, 4, 0)
			};
			toolbar.Children.Add(wrapBtn);
			toolbar.Children.Add(copyBtn);

			var host = new Grid
			{
				RowDefinitions = new RowDefinitions("28,Auto")
			};
			Grid.SetRow(toolbar, 0);
			Grid.SetRow(codeScroll, 1);
			host.Children.Add(toolbar);
			host.Children.Add(codeScroll);

			var box = new Border
			{
				CornerRadius = new CornerRadius(8),
				Child = host
			};
			AppResources.BindBrush(box, Border.BackgroundProperty, "OACodeBg");

			Blocks.Children.Add(box);
		}
		return block;
	}

	private bool CopyText(string text)
	{
		if (text.Length == 0) return false;
		nint hwnd = TryGetPlatformHandle()?.Handle ?? 0;
		if (hwnd == 0) return false;
		try
		{
			return NativeMethods.TryWriteClipboardText(hwnd, NativeMethods.GetClipboardSequenceNumber(), text)
				== ClipboardWrite.Written;
		}
		catch (System.ComponentModel.Win32Exception)
		{
			return false;
		}
	}

	private System.Drawing.Rectangle GetTriggerScreenRect(Control trigger, double scale, Avalonia.Point fallbackOrigin, double fallbackSize)
	{
		if (trigger.Bounds.Height > 0 && trigger.IsEffectivelyVisible && TopLevel.GetTopLevel(trigger) != null)
		{
			var screenTopLeft = trigger.PointToScreen(new Avalonia.Point(0, 0));
			var screenBotRight = trigger.PointToScreen(new Avalonia.Point(trigger.Bounds.Width, trigger.Bounds.Height));
			return new System.Drawing.Rectangle(
				screenTopLeft.X,
				screenTopLeft.Y,
				Math.Max(1, screenBotRight.X - screenTopLeft.X),
				Math.Max(1, screenBotRight.Y - screenTopLeft.Y));
		}
		var origin = trigger.TranslatePoint(new Avalonia.Point(0, 0), this) ?? fallbackOrigin;
		return new System.Drawing.Rectangle(
			Position.X + Win32Platform.Pixels(origin.X, scale),
			Position.Y + Win32Platform.Pixels(origin.Y, scale),
			Win32Platform.Pixels(trigger.Bounds.Width > 0 ? trigger.Bounds.Width : fallbackSize, scale),
			Win32Platform.Pixels(trigger.Bounds.Height > 0 ? trigger.Bounds.Height : 28, scale));
	}

	private void OnModeClick(object? sender, RoutedEventArgs e)
	{
		OpenModeDropdown(openedByKeyboard: false);
	}

	private void OpenModeDropdown(bool openedByKeyboard)
	{
		if (activePopup != null)
		{
			activePopup.Dismiss(openedByKeyboard ? PopupCloseReason.Escape : PopupCloseReason.Outside);
			return;
		}

		nint hwnd = TryGetPlatformHandle()?.Handle ?? 0;
		double scale = hwnd != 0 ? Win32Platform.GetScaleFromWindow(hwnd) : Win32Platform.GetScaleFromPoint(new System.Drawing.Point(Position.X, Position.Y));
		if (scale <= 0) scale = RenderScaling > 0 ? RenderScaling : 1.0;
		var area = hwnd != 0
			? Win32Platform.GetWorkingAreaFromWindow(hwnd)
			: Win32Platform.GetWorkingAreaFromPoint(new System.Drawing.Point(Position.X, Position.Y));
		var options = ModelPicker.BuildOptions(picker.Current, enabled: !picker.IsBusy);
		double desiredH = ModelMenuContent.EstimateModelPanelHeight(
			options.Count,
			includeManage: true,
			hasBackHeader: false,
			scale: scale,
			hasCardBorder: true);

		var trigRect = GetTriggerScreenRect(Mode, scale, new Avalonia.Point(Width - 120, 12), 100);

		var placement = MenuPlacement.DropdownBounds(
			area,
			trigRect,
			new System.Drawing.Size(
				Win32Platform.Pixels(ModelMenuContent.PopupWidthDip, scale),
				Win32Platform.Pixels(desiredH, scale)),
			Win32Platform.Pixels(DropdownGapDip, scale),
			Win32Platform.Pixels(OuterMarginDip, scale));

		bool up = placement.Direction == DropdownDirection.Up;
		Mode.Classes.Add("expanded");

		ModelPopupWindow? created = null;
		created = ModelPopupWindow.CreateModelPopup(
			options,
			includeManage: true,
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
				if (item.IsSelected) return;
				if (picker.Select(item.TargetSettings) is { } error)
					picker.OpenManage(item.IsOnline, error);
			},
			onManage: () =>
			{
				workflow.PublishLiveText = false;
				Hide();
				picker.OpenManage(picker.Current.OnlineMode);
			},
			onProgress: p =>
			{
				if (modeChevronRotate != null)
					modeChevronRotate.Angle = 180.0 * p;
			},
			onClosed: reason =>
			{
				if (activePopup == created)
				{
					activePopup = null;
					activePopupTrigger = null;
				}
				if (created != null) picker.UntrackPopup(created);
				Mode.Classes.Remove("expanded");
				if (modeChevronRotate != null) modeChevronRotate.Angle = 0;
				if (IsVisible && reason is PopupCloseReason.Escape or PopupCloseReason.CommitKeyboard)
				{
					Activate();
					Mode.Focus(NavigationMethod.Directional);
				}
				else if (IsVisible && reason is PopupCloseReason.TabNext or PopupCloseReason.TabPrevious)
				{
					Activate();
					var next = KeyboardNavigationHandler.GetNext(
						Mode,
						reason == PopupCloseReason.TabPrevious ? NavigationDirection.Previous : NavigationDirection.Next);
					(next ?? Mode).Focus(NavigationMethod.Tab);
				}
				else
				{
					ScheduleDeactivateCheck();
				}
			});

		created.Deactivated += (_, _) => ScheduleDeactivateCheck();
		activePopup = created;
		activePopupTrigger = Mode;
		picker.TrackPopup(created);
		created.ShowPopup(this, openedByKeyboard);
	}

	private void OnMore(object? sender, RoutedEventArgs e)
	{
		OpenMoreMenu(openedByKeyboard: false);
	}

	private void OpenMoreMenu(bool openedByKeyboard)
	{
		if (activePopup != null)
		{
			activePopup.Dismiss(openedByKeyboard ? PopupCloseReason.Escape : PopupCloseReason.Outside);
			return;
		}

		var view = workflow.View;
		var items = new List<CommandMenuItem>();

		if (view.Phase is AnswerPhase.Complete or AnswerPhase.Partial)
			items.Add(new CommandMenuItem("复制原文", OnClick: () =>
			{
				if (workflow.View.RequestId == view.RequestId && CopyText(view.Text))
					workflow.MarkManualCopy(view.RequestId);
			}));

		if (view.CanRetry && onRetry != null)
		{
			bool needsCross = workflow.RequiresCrossTargetConfirmation(out _, out var target, out bool hasImage);
			string label = needsCross
				? (hasImage ? $"发送到 {target.ServiceName}（含截图）" : $"发送到 {target.ServiceName}")
				: "重新回答";
			items.Add(new CommandMenuItem(label, OnClick: () => onRetry(needsCross)));
		}

		items.Add(new CommandMenuItem("移除此条", OnClick: () => workflow.Clear()));

		if (view.HistoryImageCount > 0)
			items.Add(new CommandMenuItem("清除历史截图", OnClick: () => workflow.ClearScreenshots()));

		if (view.HistoryCount > 1)
		{
			items.Add(new CommandMenuItem("", IsSeparator: true));
			items.Add(new CommandMenuItem("清除全部历史", OnClick: () => workflow.ClearAll()));
		}

		nint hwnd = TryGetPlatformHandle()?.Handle ?? 0;
		double scale = hwnd != 0 ? Win32Platform.GetScaleFromWindow(hwnd) : Win32Platform.GetScaleFromPoint(new System.Drawing.Point(Position.X, Position.Y));
		if (scale <= 0) scale = RenderScaling > 0 ? RenderScaling : 1.0;
		var area = hwnd != 0
			? Win32Platform.GetWorkingAreaFromWindow(hwnd)
			: Win32Platform.GetWorkingAreaFromPoint(new System.Drawing.Point(Position.X, Position.Y));
		double desiredH = ModelMenuContent.EstimateCommandPanelHeight(items, scale: scale, hasCardBorder: true);

		var anchorRect = GetTriggerScreenRect(MoreButton, scale, new Avalonia.Point(Width - 100, Height - 40), 28);

		var placement = MenuPlacement.DropdownBounds(
			area,
			anchorRect,
			new System.Drawing.Size(
				Win32Platform.Pixels(176, scale),
				Win32Platform.Pixels(desiredH, scale)),
			Win32Platform.Pixels(DropdownGapDip, scale),
			Win32Platform.Pixels(OuterMarginDip, scale));

		bool up = placement.Direction == DropdownDirection.Up;
		ModelPopupWindow? created = null;
		created = ModelPopupWindow.CreateCommandPopup(
			items,
			placement.Bounds,
			scale,
			originXRatio: 0.9,
			originYRatio: up ? 1.0 : 0.0,
			startDy: up ? 4.0 : -4.0,
			this,
			onClosed: reason =>
			{
				if (activePopup == created)
				{
					activePopup = null;
					activePopupTrigger = null;
				}
				if (created != null) picker.UntrackPopup(created);
				if (IsVisible && reason is PopupCloseReason.Escape or PopupCloseReason.CommitKeyboard)
				{
					Activate();
					MoreButton.Focus(NavigationMethod.Directional);
				}
				else if (IsVisible && reason is PopupCloseReason.TabNext or PopupCloseReason.TabPrevious)
				{
					Activate();
					var next = KeyboardNavigationHandler.GetNext(
						MoreButton,
						reason == PopupCloseReason.TabPrevious ? NavigationDirection.Previous : NavigationDirection.Next);
					(next ?? MoreButton).Focus(NavigationMethod.Tab);
				}
				else
				{
					ScheduleDeactivateCheck();
				}
			});

		created.Deactivated += (_, _) => ScheduleDeactivateCheck();
		activePopup = created;
		activePopupTrigger = MoreButton;
		picker.TrackPopup(created);
		created.ShowPopup(this, openedByKeyboard);
	}

	private void OnPrimaryAction(object? sender, RoutedEventArgs e)
	{
		var view = workflow.View;
		if (view.Phase == AnswerPhase.Running)
		{
			workflow.CancelCurrent();
			return;
		}
		if (view.Phase == AnswerPhase.Failed)
		{
			if (view.CanRetry && onRetry != null)
			{
				bool needsCross = workflow.RequiresCrossTargetConfirmation(out _, out _, out _);
				onRetry(needsCross);
			}
			else
			{
				workflow.PublishLiveText = false;
				Hide();
			}
			return;
		}
		if (view.Phase is AnswerPhase.Complete or AnswerPhase.Partial)
		{
			if (selection.Length > 0)
			{
				if (CopyText(selection))
					PrimaryAction.Content = "已复制";
			}
			else if (CopyText(view.CopyAnswer))
			{
				workflow.MarkManualCopy(view.RequestId);
			}
		}
	}

	private void OnPrevHistory(object? sender, RoutedEventArgs e) => workflow.NavigateHistory(-1);
	private void OnNextHistory(object? sender, RoutedEventArgs e) => workflow.NavigateHistory(1);

	private void OnOpenSettings(object? sender, RoutedEventArgs e)
	{
		activePopup?.Dismiss();
		workflow.PublishLiveText = false;
		Hide();
		openSettings?.Invoke();
	}

	private void OnKey(object? sender, KeyEventArgs e)
	{
		if (e.Key == Key.Escape)
		{
			e.Handled = true;
			if (activePopup != null)
				activePopup.Dismiss(PopupCloseReason.Escape);
			else
			{
				workflow.PublishLiveText = false;
				Hide();
			}
		}
		else if (activePopup == null && e.Key is Key.Down or Key.Enter or Key.Space)
		{
			var focused = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement();
			if (focused == Mode)
			{
				e.Handled = true;
				OpenModeDropdown(openedByKeyboard: true);
			}
			else if (focused == MoreButton)
			{
				e.Handled = true;
				OpenMoreMenu(openedByKeyboard: true);
			}
			else if (e.Key == Key.Enter && PrimaryAction.IsEnabled && focused is not Button)
			{
				OnPrimaryAction(sender, e);
				e.Handled = true;
			}
		}
		else if (e.Key == Key.C && e.KeyModifiers == KeyModifiers.Control && workflow.View.Phase is AnswerPhase.Complete or AnswerPhase.Partial)
		{
			if (selection.Length > 0)
			{
				if (CopyText(selection))
					PrimaryAction.Content = "已复制";
			}
			else if (CopyText(workflow.View.CopyAnswer))
			{
				workflow.MarkManualCopy(workflow.View.RequestId);
			}
			e.Handled = true;
		}
	}

	private void BeginDrag(object? sender, PointerPressedEventArgs e)
	{
		if (!e.GetCurrentPoint(TitleGrip).Properties.IsLeftButtonPressed) return;
		if (e.Source is Control c && (c is Button || c.Parent is Button)) return;
		activePopup?.Dismiss();
		dragging = true;
		dragCursorStart = Win32Platform.CursorPosition;
		dragWindowStart = Position;
		e.Pointer.Capture(TitleGrip);
	}

	private void MoveDrag(object? sender, PointerEventArgs e)
	{
		if (!dragging) return;
		var cur = Win32Platform.CursorPosition;
		Position = new PixelPoint(
			dragWindowStart.X + (cur.X - dragCursorStart.X),
			dragWindowStart.Y + (cur.Y - dragCursorStart.Y));
	}

	private void EndDrag(object? sender, PointerReleasedEventArgs e) => FinishDrag(e.Pointer);
	private void OnDragCaptureLost(object? sender, PointerCaptureLostEventArgs e) => FinishDrag(null);

	private void FinishDrag(IPointer? pointer)
	{
		if (!dragging) return;
		dragging = false;
		pointer?.Capture(null);
	}

	internal void DisposeWindow()
	{
		closing = true;
		deactivateTimer?.Stop();
		activePopup?.Dismiss();
		if (wndProcHook != null)
		{
			Win32Properties.RemoveWndProcHookCallback(this, wndProcHook);
			wndProcHook = null;
		}
		workflow.PublishLiveText = false;
		picker.Changed -= OnModeChanged;
		workflow.Changed -= OnWorkflowChanged;
		Close();
	}
}
