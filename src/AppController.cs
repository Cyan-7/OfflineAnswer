using System.Drawing;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using Point = System.Drawing.Point;
using Size = System.Drawing.Size;

namespace OfflineAnswer;

internal sealed class AppController : IDisposable
{
	private readonly Win32MessageHost host;
	private readonly IClassicDesktopStyleApplicationLifetime lifetime;
	private readonly CancellationTokenSource shutdown = new();
	private readonly LibraryIndexService indexService;
	private readonly ModelManager modelManager;
	private readonly ModelPicker picker;
	private readonly AnswerWorkflow workflow;
	private AutoUpdateService? autoUpdater;
	private LogUploadService? logUploader;

	private AppSettings settings;
	private IAnswerProvider provider;
	private OpticalBeadWindow? beadWindow;
	private TrayMenuWindow? trayMenu;
	private AnswerWindow? answerWindow;
	private SettingsWindow? settingsWindow;

	private string status = "正在准备";
	private string updateStatusText = "";
	private string? unreadAlert;
	private StagedUpdate? pendingUpdate;
	private bool applyingUpdate;
	private readonly EngineSlot engineSlot = new();
	private readonly VisionPreference visionPreference = new();
	private readonly RuntimeProfileStore profiles = new(AppLog.RuntimeDirectory);
	private readonly PendingGpuLoadStore pendingLoads = new(AppLog.RuntimeDirectory);
	private readonly object disposalLock = new();
	private readonly List<Task> pendingDisposals = [];
	internal sealed class SwitchCoordinator
	{
		internal int Generation { get; private set; }
		internal int Next() => ++Generation;
		internal bool IsCurrent(int expected, bool sameProvider, bool isDisposed, bool isShuttingDown) =>
			!isDisposed && !isShuttingDown && expected == Generation && sameProvider;
	}

	private readonly SwitchCoordinator switchCoordinator = new();
	private int switchGeneration { get => switchCoordinator.Generation; }
	private bool safeCpuSessionOverride;
	private bool conservativeSameBootFallback;
	private string closeReason = "dispose";
	private bool recording;
	private bool capturing;
	private bool busy;
	private bool disposed;

	internal bool RestartRequested { get; private set; }
	internal EngineSlot SharedEngineSlot => engineSlot;
	internal string HardwareSummary => provider is LocalProvider local ? local.Model.HardwareSummary : "";
	private bool CanApplyUpdateNow =>
		!disposed
		&& !applyingUpdate
		&& !shutdown.IsCancellationRequested
		&& !busy
		&& !capturing
		&& !recording
		&& !modelManager.IsDownloading
		&& settingsWindow is not { IsVisible: true };

	internal AppController(
		AppSettings settings,
		IClassicDesktopStyleApplicationLifetime lifetime,
		bool disableAutoUpdate = false,
		bool disableAutoModelDownload = false,
		(int Pid, long StartTimeUtcTicks)? pendingEngineProcess = null)
	{
		this.settings = settings;
		this.lifetime = lifetime;
		if (pendingEngineProcess is { } inherited)
			engineSlot.SeedExternalPending(inherited.Pid, inherited.StartTimeUtcTicks);
		var startupMem = HardwareProfile.ReadMemory();
		AppLog.DurableEvent("session_start", new
		{
			host = HostIdentity.Current.Id, hostSource = HostIdentity.Current.Source,
			os = Environment.OSVersion.Version.Build, uptimeMs = Environment.TickCount64,
			cpuCount = Environment.ProcessorCount,
			ramTotalMib = startupMem.TotalPhysMiB, ramAvailableMib = startupMem.AvailPhysMiB,
			commitAvailMib = startupMem.AvailCommitMiB, commitTotalMib = startupMem.TotalCommitMiB,
			isRemovableRuntime = HardwareProfile.IsRemovableDrive(AppLog.RuntimeDirectory),
			activeModel = InferenceTrace.Model(settings.ActiveModel),
			inheritedPendingPid = pendingEngineProcess?.Pid,
			settings.OnlineMode, settings.RetrievalEnabled, settings.Threads, settings.GpuMode
		});
		var startupDecision = pendingLoads.ConsumeStartupDecision(HostIdentity.Current.Id, DateTimeOffset.UtcNow, Environment.TickCount64);
		if (startupDecision.Classification != UncleanLoadClassification.None)
		{
			AppLog.DurableEvent("unclean_gpu_load_detected", new
			{
				startupDecision.Classification,
				phase = startupDecision.Entry?.Phase,
				gpuKey = startupDecision.Entry?.GpuKey,
				model = startupDecision.Entry?.Model,
				sameBootInterrupts = startupDecision.Entry?.SameBootInterrupts
			});
		}
		if (startupDecision.SafeCpuOverride && settings.GpuMode == "auto")
		{
			safeCpuSessionOverride = true;
			AppLog.DurableEvent("unclean_gpu_load_recovered", new
			{
				startupDecision.Classification,
				action = "session_safe_cpu",
				phase = startupDecision.Entry?.Phase
			});
		}
		if (startupDecision.Classification == UncleanLoadClassification.SameBoot)
		{
			if (startupDecision.Entry is { ChildPid: int childPid, ChildStartTicks: long childStart })
				engineSlot.SeedExternalPending(childPid, childStart);
			conservativeSameBootFallback = startupDecision.ConservativeSameBootFallback;
		}
		indexService = new LibraryIndexService(Path.Combine(AppLog.LaunchDirectory, "library"), AppLog.RuntimeDirectory);
		indexService.SetEnabled(settings.RetrievalEnabled);
		modelManager = new ModelManager(AppLog.RuntimeDirectory);
		modelManager.StateChanged += OnModelTransferStateChanged;
		modelManager.CatalogChanged += OnModelCatalogChanged;

		bool startupModelMissing = !settings.OnlineMode
			&& !File.Exists(AppSettings.ModelPath(AppLog.RuntimeDirectory, settings.ActiveModel));
		provider = startupModelMissing
			? CreateMissingModelProvider(settings)
			: CreateProvider(settings);
		picker = new(() => this.settings, () => busy || capturing || recording, choice => ApplySettings(choice, fromTrayQuickSwitch: true), Manage);
		host = new Win32MessageHost(
			settings,
			SupportsScreenshots(settings),
			AppLog.AssetPath("AppLogo.ico"),
			OnHotkeyPressed,
			OnTrayLeftClick,
			OnTrayRightClick,
			() => CloseApplication(restart: false, "windows_shutdown"));
		host.HotkeysChanged += SyncHotkeysToWorkflow;

		try
		{
			workflow = new AnswerWorkflow(new SelectionSource(host.Handle), provider, new ClipboardDestination(host.Handle))
			{
				FieldTestRoot = AppLog.LaunchDirectory,
				AnswerShortcut = host.AnswerBinding?.Label,
				ScreenshotShortcut = host.ScreenshotBinding?.Label
			};
			if (settings.ShowInferenceDot)
				EnsureBeadWindow();

			// A live message loop and a registered icon are both required for a usable update.
			Dispatcher.UIThread.Post(ConfirmTrayReady);
			_ = Task.Run(() => UpdateApplier.CleanupStaleTempDirs(AppLog.RuntimeDirectory));
			if (UpdateConfig.ShouldRunAutoUpdate(disableAutoUpdate))
			{
				autoUpdater = new AutoUpdateService(
					AppLog.RuntimeDirectory,
					AppLog.LaunchDirectory,
					OnUpdateReady,
					OnUpdateStatusChanged);
				autoUpdater.Start();
			}
			logUploader = LogUploadService.CreateIfEnabled(AppLog.RuntimeDirectory, AppLog.LaunchDirectory);
			logUploader?.Start();

			if (startupModelMissing)
			{
				bool anyLocalInstalled = settings.Models.Any(m => File.Exists(AppSettings.ModelPath(AppLog.RuntimeDirectory, m.File)));
				if (!anyLocalInstalled && !disableAutoModelDownload && modelManager.FindSpec(settings.ActiveModel) is not null)
				{
					status = $"正在下载模型 {settings.ActiveModelProfile.Name}";
					host.UpdateTrayTooltip($"离线答题 · {status}");
					_ = AutoInstallStartupModelAsync(settings.ActiveModel);
				}
				else
				{
					status = anyLocalInstalled ? "缺少本地模型" : "未安装本地模型";
					host.UpdateTrayTooltip($"离线答题 · {status}");
					AppLog.Event("model_missing");
				}
			}
			else
			{
				_ = WarmUpAsync(provider, previousToDispose: null, settings, previousSettings: null, allowRollback: false, switchGeneration);
			}
		}
		catch
		{
			Dispose();
			throw;
		}
	}

	private void SyncHotkeysToWorkflow()
	{
		if (disposed) return;
		workflow.AnswerShortcut = host.AnswerBinding?.Label;
		workflow.ScreenshotShortcut = host.ScreenshotBinding?.Label;
		Dispatcher.UIThread.Post(() =>
		{
			if (disposed) return;
			answerWindow?.UpdateHint();
			settingsWindow?.RefreshHotkeys();
		});
	}

	private HotkeyRegistrationState BuildHotkeyRegistrationState()
	{
		bool screenshotSupported = SupportsScreenshots(settings);
		string? screenshotReason = null;
		if (!screenshotSupported)
		{
			if (settings.OnlineMode)
			{
				screenshotReason = "在线模式未开启截图输入，可在「在线服务」中开启。";
			}
			else if (modelManager.IsDownloading
				&& string.Equals(modelManager.ActiveDownloadModelFile, settings.ActiveModel, StringComparison.OrdinalIgnoreCase))
			{
				screenshotReason = "本机模型下载完成后自动生效。";
			}
			else if (!File.Exists(AppSettings.ModelPath(AppLog.RuntimeDirectory, settings.ActiveModel)))
			{
				screenshotReason = "安装本机模型后自动生效。";
			}
			else
			{
				screenshotReason = "当前本机模型缺少视觉文件，在「本机模型」补齐视觉后生效。";
			}
		}
		return new HotkeyRegistrationState(
			host.AnswerBinding?.Label,
			host.ScreenshotBinding?.Label,
			host.RestartBinding?.Label,
			host.ExitBinding?.Label,
			screenshotSupported,
			screenshotReason);
	}

	private void RefreshReadyStatus()
	{
		if (status is not ("已就绪" or "截图键不可用")) return;
		status = SupportsScreenshots(settings) && host.ScreenshotBinding == null ? "截图键不可用" : "已就绪";
		trayMenu?.UpdateStatus(DisplayStatus);
	}

	private void EnsureBeadWindow()
	{
		if (beadWindow != null) return;
		beadWindow = new OpticalBeadWindow();
		beadWindow.Clicked += center => Dispatcher.UIThread.Post(() => ShowAnswerAt(center));
	}

	private IAnswerProvider CreateMissingModelProvider(AppSettings config) =>
		new MissingLocalModelProvider(
			config.ActiveModelProfile.Name,
			() => modelManager.IsDownloading && string.Equals(modelManager.ActiveDownloadModelFile, config.ActiveModel, StringComparison.OrdinalIgnoreCase)
				? $"正在下载模型 {config.ActiveModelProfile.Name}，完成后自动就绪。"
				: $"尚未安装模型 {config.ActiveModelProfile.Name}，请在「设置 → 本机模型」中下载或切换至在线服务。");

	private IAnswerProvider CreateProvider(AppSettings config) => config.OnlineMode
		? new DeepSeekProvider(
			() => ApiCredential.Read(config.OnlineBaseUrl),
			config.OnlineBaseUrl,
			config.OnlineModel,
			config.OnlineVision,
			config.AllowLocalHttp)
		: new LocalProvider(new LocalModel(AppLog.RuntimeDirectory, config, indexService)
		{
			Profiles = profiles,
			PendingLoads = pendingLoads,
			HostId = HostIdentity.Current.Id,
			SafeCpuOverride = safeCpuSessionOverride,
			ConservativeSameBootFallback = conservativeSameBootFallback,
			Preference = visionPreference,
			Slot = engineSlot
		});

	private static bool SupportsScreenshots(AppSettings config) =>
		config.OnlineMode
			? config.OnlineVision
			: File.Exists(AppSettings.ProjectorPath(AppLog.RuntimeDirectory, config.ActiveModel));

	private string DisplayStatus => busy ? "正在答题" : (unreadAlert ?? status);

	private void SetUnreadAlert(string? alert)
	{
		unreadAlert = alert;
		string tip = alert != null ? $"离线答题 · {alert}" : "离线答题";
		host.UpdateTrayTooltip(tip);
		Dispatcher.UIThread.Post(() =>
		{
			if (!disposed) trayMenu?.UpdateStatus(DisplayStatus);
		});
	}

	private void OnHotkeyPressed(HotkeyAction action, HotkeyBinding binding)
	{
		if (disposed || shutdown.IsCancellationRequested || recording) return;

		switch (action)
		{
		case HotkeyAction.Answer:
			if (!busy && !capturing)
			{
				_ = ExecuteWorkflowAsync(
					(onCap, token) => workflow.RunAsync(binding, onCap, token, directSource: null),
					"处理失败，请检查题目和模型后重试。",
					"answer");
			}
			break;
		case HotkeyAction.Screenshot:
			if (!busy && !capturing)
				_ = CaptureAndAnswerAsync(binding);
			break;
		case HotkeyAction.Restart:
			CloseApplication(restart: true, "hotkey_restart");
			break;
		case HotkeyAction.Exit:
			CloseApplication(restart: false, "hotkey_exit");
			break;
		}
	}

	private void ConfirmTrayReady()
	{
		if (disposed) return;
		if (!host.TrayCreated)
		{
			host.TrayReady += ConfirmTrayReady;
			return;
		}
		host.TrayReady -= ConfirmTrayReady;
		UpdateStateStore.MarkHealthy(AppLog.RuntimeDirectory, AppVersion.CurrentText);
	}

	internal void ActivateTray()
	{
		if (disposed || applyingUpdate) return;
		host.RefreshTray();
		OnTrayRightClick(Win32Platform.CursorPosition);
		AppLog.Event("tray_reactivated", new { registered = host.TrayCreated });
	}

	private void OnTrayLeftClick(Point point)
	{
		Dispatcher.UIThread.Post(() =>
		{
			if (!disposed) ShowAnswerAt(point);
		});
	}

	private void OnTrayRightClick(Point point)
	{
		Dispatcher.UIThread.Post(() =>
		{
			if (disposed) return;
			trayMenu ??= new TrayMenuWindow(ShowAnswerAt, ShowSettings, restart => CloseApplication(restart, "tray_menu"), picker);
			trayMenu.ShowAt(point, DisplayStatus);
		});
	}

	private void ShowAnswerAt(Point point)
	{
		answerWindow ??= new AnswerWindow(
			workflow,
			picker,
			openSettings: () => ShowSettings(new Rectangle(Win32Platform.CursorPosition, Size.Empty)),
			onRetry: allowCross => _ = ExecuteWorkflowAsync(
				(onCap, token) => workflow.RerunCurrentAsync(onCap, token, allowCross),
				"重试失败，请检查题目和模型后重试。",
				"retry"),
			onShown: () =>
			{
				if (unreadAlert != null) SetUnreadAlert(null);
			});
		answerWindow.Toggle(point);
	}

	private void ShowSettings(Rectangle anchor)
	{
		if (settingsWindow is { } open)
		{
			open.Activate();
			if (open.TryGetPlatformHandle()?.Handle is nint hwnd && hwnd != 0)
				Win32Platform.BringToForeground(hwnd);
			return;
		}
		var window = new SettingsWindow(
			settings,
			SetRecording,
			host.CanRegister,
			updated => ApplySettings(updated, fromTrayQuickSwitch: false),
			picker,
			() => HardwareSummary,
			() => BuildHotkeyRegistrationState(),
			updateStatusText,
			modelManager,
			UninstallModelAsync);
		settingsWindow = window;
		window.Closed += (_, _) =>
		{
			settingsWindow = null;
			TryApplyPendingUpdate();
		};
		window.ShowAt(anchor);
	}

	private void OnUpdateStatusChanged(string message)
	{
		Dispatcher.UIThread.Post(() =>
		{
			if (disposed) return;
			updateStatusText = message;
			settingsWindow?.SetUpdateStatus(message);
		});
	}

	private void OnUpdateReady(StagedUpdate staged)
	{
		Dispatcher.UIThread.Post(() =>
		{
			if (disposed) return;
			pendingUpdate = staged;
			TryApplyPendingUpdate();
		});
	}

	private void TryApplyPendingUpdate()
	{
		if (pendingUpdate is not { } staged || !CanApplyUpdateNow)
			return;

		string previousStatus = status;
		applyingUpdate = true;
		pendingUpdate = null;
		status = "正在更新";
		host.UpdateTrayTooltip("离线答题 · 正在更新");
		trayMenu?.UpdateStatus(DisplayStatus);

		try
		{
			UpdateApplier.LaunchApplyHelper(staged, AppLog.LaunchDirectory, AppVersion.CurrentText);
			CloseApplication(restart: false, "update_apply");
		}
		catch (Exception error)
		{
			AppLog.Failure("update_launch_failed", error);
			applyingUpdate = false;
			updateStatusText = "更新未能安装，已保留当前版本";
			status = previousStatus;
			host.UpdateTrayTooltip("离线答题");
			trayMenu?.UpdateStatus(DisplayStatus);
		}
	}

	private void Manage(bool online, string? error = null)
	{
		ShowSettings(new Rectangle(Win32Platform.CursorPosition, Size.Empty));
		settingsWindow?.ShowModels(online, error);
	}

	private void SetRecording(bool active)
	{
		if (shutdown.IsCancellationRequested || recording == active) return;
		recording = active;
		host.SetRecording(active);
	}

	private static bool HasProviderChanged(AppSettings current, AppSettings next)
	{
		if (current.OnlineMode != next.OnlineMode) return true;
		return current.OnlineMode
			? !string.Equals(current.OnlineBaseUrl, next.OnlineBaseUrl, StringComparison.OrdinalIgnoreCase)
				|| !string.Equals(current.OnlineModel, next.OnlineModel, StringComparison.Ordinal)
				|| current.OnlineVision != next.OnlineVision
				|| current.AllowLocalHttp != next.AllowLocalHttp
			: !string.Equals(current.ActiveModel, next.ActiveModel, StringComparison.OrdinalIgnoreCase)
				|| current.Threads != next.Threads
				|| !string.Equals(current.GpuMode, next.GpuMode, StringComparison.OrdinalIgnoreCase);
	}

	private string? ApplySettings(AppSettings updated, bool fromTrayQuickSwitch)
	{
		bool keepingMissingLocalModel = false;
		if (updated.OnlineMode)
		{
			if (!AppSettings.TryNormalizeBaseUrl(updated.OnlineBaseUrl, updated.AllowLocalHttp, out string normalized, out string? urlError))
				return urlError ?? "接口地址无效。";
			updated = updated with { OnlineBaseUrl = normalized };
			if (!ApiCredential.HasCredential(normalized))
				return "请先为当前接口填写并保存 API Key。";
		}
		else if (!File.Exists(AppSettings.ModelPath(AppLog.RuntimeDirectory, updated.ActiveModel)))
		{
			bool sameMissingModel = !fromTrayQuickSwitch
				&& !settings.OnlineMode
				&& string.Equals(updated.ActiveModel, settings.ActiveModel, StringComparison.OrdinalIgnoreCase);
			if (!sameMissingModel)
				return $"尚未安装模型 {updated.ActiveModel}，请点击「下载」安装。";
			keepingMissingLocalModel = true;
		}

		bool hotkeysChanged = updated.AnswerHotkey != settings.AnswerHotkey
			|| updated.ScreenshotHotkey != settings.ScreenshotHotkey
			|| updated.RestartHotkey != settings.RestartHotkey
			|| updated.ExitHotkey != settings.ExitHotkey;
		bool dotChanged = updated.ShowInferenceDot != settings.ShowInferenceDot;
		bool retrievalChanged = updated.RetrievalEnabled != settings.RetrievalEnabled;
		bool providerChanged = HasProviderChanged(settings, updated);

		if (!providerChanged || keepingMissingLocalModel)
		{
			try { updated.Save(AppSettings.ConfigPath); }
			catch (Exception error) { return $"保存配置失败：{error.Message}"; }

			settings = updated;
			if (dotChanged) UpdateBeadVisibility(updated.ShowInferenceDot);
			if (retrievalChanged) indexService.SetEnabled(updated.RetrievalEnabled);
			if (hotkeysChanged)
			{
				host.Rebind(updated, SupportsScreenshots(updated));
				SyncHotkeysToWorkflow();
				RefreshReadyStatus();
			}
			picker.Refresh();
			answerWindow?.UpdateHint();
			return null;
		}

		bool clearedSafeCpu = safeCpuSessionOverride || conservativeSameBootFallback;
		// Clear one-shot reboot safety override when the user explicitly changes provider/GPU settings.
		safeCpuSessionOverride = false;
		conservativeSameBootFallback = false;

		// Provider changed: instantiate before touching active state, and persist only after warmup succeeds.
		IAnswerProvider replacement;
		try
		{
			replacement = CreateProvider(updated);
		}
		catch (Exception error)
		{
			return error is AnswerUnavailableException ? error.Message : "切换失败，请检查配置和模型。";
		}

		AppSettings previousSettings = settings;
		IAnswerProvider previousProvider = provider;

		bool wasBusy = busy;
		if (busy) workflow.CancelCurrent();
		int generation = switchCoordinator.Next();
		LogProviderSwitch(fromTrayQuickSwitch ? "tray" : "settings", generation, previousSettings, updated, wasBusy, clearedSafeCpu);
		provider = replacement;
		settings = updated;
		if (dotChanged) UpdateBeadVisibility(updated.ShowInferenceDot);
		if (retrievalChanged) indexService.SetEnabled(updated.RetrievalEnabled);
		workflow.Switch(new SelectionSource(host.Handle), provider);
		if (hotkeysChanged || SupportsScreenshots(previousSettings) != SupportsScreenshots(updated))
		{
			host.Rebind(updated, SupportsScreenshots(updated));
			SyncHotkeysToWorkflow();
		}
		status = "正在准备";
		picker.Refresh();
		trayMenu?.UpdateStatus(DisplayStatus);
		_ = WarmUpAsync(replacement, previousProvider, updated, previousSettings, allowRollback: true, generation);
		return null;
	}

	private void UpdateBeadVisibility(bool show)
	{
		if (show)
		{
			EnsureBeadWindow();
		}
		else
		{
			beadWindow?.Close();
			beadWindow = null;
		}
	}

	private async Task CaptureAndAnswerAsync(HotkeyBinding screenshotBinding)
	{
		if (settings.OnlineMode && !settings.OnlineVision)
		{
			workflow.Fail("当前在线服务未启用截图输入，请在「在线服务」中开启。");
			SetUnreadAlert("截图未启用");
			return;
		}

		capturing = true;
		using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(shutdown.Token);
		cancellation.CancelAfter(TimeSpan.FromMinutes(2));
		byte[]? bytes = null;
		nint foreground = NativeMethods.GetForegroundWindow();

		try
		{
			answerWindow?.DismissForCapture();
			trayMenu?.Hide();
			await Task.Delay(40, cancellation.Token);
			bytes = await RegionCaptureWindow.SelectAsync(cancellation.Token);
		}
		catch (OperationCanceledException) { }
		catch (Exception error)
		{
			AppLog.Failure("capture_failed", error);
			if (!disposed)
			{
				workflow.Fail("截图失败，请重新框选题目。");
				SetUnreadAlert("截图失败");
			}
		}
		finally
		{
			capturing = false;
		}

		if (bytes == null || bytes.Length == 0 || disposed || shutdown.IsCancellationRequested)
		{
			Dispatcher.UIThread.Post(TryApplyPendingUpdate);
			return;
		}

		var direct = new DirectScreenshotSource(bytes, foreground, NativeMethods.GetClipboardSequenceNumber());
		var answerKey = host.AnswerBinding ?? screenshotBinding;
		await ExecuteWorkflowAsync(
			(onCap, token) => workflow.RunAsync(answerKey, onCap, token, direct),
			"处理失败，请检查题目和模型后重试。",
			"screenshot");
	}

	private static string ModelLabel(AppSettings cfg) =>
		cfg.OnlineMode ? "online" : InferenceTrace.Model(cfg.ActiveModel);

	private static void LogProviderSwitch(string trigger, int generation, AppSettings from, AppSettings to, bool wasBusy, bool clearedSafeCpu) =>
		AppLog.Event("provider_switch", new
		{
			trigger, generation, wasBusy, clearedSafeCpu,
			fromOnline = from.OnlineMode, toOnline = to.OnlineMode,
			fromModel = ModelLabel(from), toModel = ModelLabel(to),
			fromGpuMode = from.GpuMode, toGpuMode = to.GpuMode,
			fromThreads = from.Threads, toThreads = to.Threads
		});

	private async Task ExecuteWorkflowAsync(
		Func<Action<nint>, CancellationToken, Task> run,
		string fallbackError,
		string trigger = "answer")
	{
		if (busy || capturing || disposed) return;
		busy = true;
		AppLog.Request.Value = Guid.NewGuid().ToString("N")[..12];
		var workflowTime = System.Diagnostics.Stopwatch.StartNew();
		bool online = settings.OnlineMode;
		SetUnreadAlert(null);
		trayMenu?.UpdateStatus("正在答题");
		using var timeout = CancellationTokenSource.CreateLinkedTokenSource(shutdown.Token);
		using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(settings.OnlineMode ? 2 : 12));
		using var deadlineRegistration = deadline.Token.Register(timeout.Cancel);
		GenerationMonitor.Deadline.Value = deadline.Token;
		bool failed = false;
		try
		{
			await run(
				window => Dispatcher.UIThread.Post(() => beadWindow?.SetState(BeadState.Running, window)),
				timeout.Token);
		}
		catch (OperationCanceledException) when (shutdown.IsCancellationRequested) { }
		catch (OperationCanceledException)
		{
			failed = true;
			if (workflow.View.EndReason == null) workflow.Fail(timeout.IsCancellationRequested ? "本次请求超时，请稍后重试。" : "已取消。");
		}
		catch (AnswerUnavailableException error)
		{
			failed = true;
			if (workflow.View.EndReason == null) workflow.Fail(error.Message);
			AppLog.Failure("answer_unavailable", error);
		}
		catch (Exception ex)
		{
			failed = true;
			if (workflow.View.EndReason == null) workflow.Fail(ex is InvalidOperationException && ex.Message.StartsWith("所选文字超过")
				? ex.Message
				: fallbackError);
			AppLog.Failure("workflow_failed", ex);
		}
		finally
		{
			GenerationMonitor.Deadline.Value = default;
			var view = workflow.View;
			bool windowVisible = answerWindow?.IsVisible == true;
			AppLog.Event("workflow", new { trigger, online, model = online ? "online" : InferenceTrace.Model(settings.ActiveModel),
				image = view.HasImage, answerChars = view.Text.Length,
				elapsedMs = workflowTime.ElapsedMilliseconds, failed,
				timeout = timeout.IsCancellationRequested && !shutdown.IsCancellationRequested, view.Phase, view.Delivery, view.EndReason });
			AppLog.Request.Value = null;
			if (!windowVisible)
			{
				if (view.Phase == AnswerPhase.Partial)
					SetUnreadAlert("回答未完成");
				else if (failed || view.Phase == AnswerPhase.Failed)
					SetUnreadAlert("答题失败");
				else if (view.Phase == AnswerPhase.Complete && view.Delivery == ClipboardWrite.Changed)
					SetUnreadAlert("未复制 · 剪贴板已更新");
				else if (view.Phase == AnswerPhase.Complete && view.Delivery == ClipboardWrite.Busy)
					SetUnreadAlert("复制失败");
			}
			UpdateBeadAfterRun(failed);
			busy = false;
			if (!disposed) trayMenu?.UpdateStatus(DisplayStatus);
			Dispatcher.UIThread.Post(TryApplyPendingUpdate);
		}
	}

	private void UpdateBeadAfterRun(bool failed)
	{
		if (disposed || beadWindow == null) return;
		Dispatcher.UIThread.Post(() =>
		{
			if (disposed || beadWindow == null) return;
			var view = workflow.View;
			if (view.Phase == AnswerPhase.Partial)
				beadWindow.SetState(BeadState.Warning);
			else if (failed || view.Phase == AnswerPhase.Failed)
				beadWindow.SetState(BeadState.Error);
			else if (view.Phase == AnswerPhase.Complete && view.Delivery == ClipboardWrite.Written)
				beadWindow.SetState(BeadState.Completed);
			else if (view.Phase == AnswerPhase.Complete)
				beadWindow.SetState(BeadState.Warning);
			else
				beadWindow.SetState(BeadState.Hidden);
		});
	}

	private Task TrackDisposal(IAnswerProvider target)
	{
		var task = Task.Run(() =>
		{
			try { target.Dispose(); }
			catch (Exception error) { AppLog.Failure("dispose_failed", error); }
		});
		lock (disposalLock) pendingDisposals.Add(task);
		_ = task.ContinueWith(completed =>
		{
			lock (disposalLock) pendingDisposals.Remove(completed);
		}, TaskScheduler.Default);
		return task;
	}

	private async Task WarmUpAsync(
		IAnswerProvider active,
		IAnswerProvider? previousToDispose,
		AppSettings activeSettings,
		AppSettings? previousSettings,
		bool allowRollback,
		int generation)
	{
		CancellationToken token = shutdown.Token;
		if (previousToDispose != null)
		{
			await TrackDisposal(previousToDispose).ConfigureAwait(false);
		}
		if (token.IsCancellationRequested || disposed)
			return;
		bool isCurrent = await Dispatcher.UIThread.InvokeAsync(() =>
			!disposed && generation == switchGeneration && active == provider).GetTask().ConfigureAwait(false);
		if (!isCurrent || token.IsCancellationRequested)
			return;
		try
		{
			await active.PrepareAsync(token).ConfigureAwait(false);
		}
		catch (OperationCanceledException) when (token.IsCancellationRequested)
		{
			return;
		}
		catch (Exception error)
		{
			if (disposed || token.IsCancellationRequested) return;
			AppLog.Failure("warmup_failed", error);

			if (allowRollback && previousSettings != null)
			{
				(IAnswerProvider Restored, int Generation)? rollback = await Dispatcher.UIThread.InvokeAsync<(IAnswerProvider, int)?>(() =>
				{
					if (!switchCoordinator.IsCurrent(generation, active == provider, disposed, shutdown.IsCancellationRequested))
						return null;
					AppLog.Event("config_rollback", new { generation, errorType = error.GetType().Name,
						engineFault = (error as EngineStartException)?.Fault });
					try
					{
						var restored = CreateProvider(previousSettings);
						int rollbackGen = switchCoordinator.Next();
						LogProviderSwitch("rollback", rollbackGen, activeSettings, previousSettings, busy, clearedSafeCpu: false);
						settings = previousSettings;
						provider = restored;
						workflow.Switch(new SelectionSource(host.Handle), provider);
						host.Rebind(previousSettings, SupportsScreenshots(previousSettings));
						SyncHotkeysToWorkflow();
						SetUnreadAlert("切换失败，已恢复上一配置");
						picker.Refresh();
						trayMenu?.UpdateStatus(DisplayStatus);
						return (restored, rollbackGen);
					}
					catch (Exception rollbackError)
					{
						AppLog.Failure("rollback_failed", rollbackError);
						return null;
					}
				}).GetTask().ConfigureAwait(false);

				if (rollback is { } next)
				{
					await WarmUpAsync(next.Restored, active, previousSettings, previousSettings: null, allowRollback: false, next.Generation).ConfigureAwait(false);
					return;
				}
			}

			await Dispatcher.UIThread.InvokeAsync(() =>
			{
				if (disposed || generation != switchGeneration || active != provider) return;
				status = "启动失败";
				trayMenu?.UpdateStatus(DisplayStatus);
				host.UpdateTrayTooltip("离线答题 · 启动失败");
			}).GetTask().ConfigureAwait(false);
			return;
		}
		if (token.IsCancellationRequested || disposed) return;
		await Dispatcher.UIThread.InvokeAsync(() =>
		{
			if (disposed || shutdown.IsCancellationRequested || generation != switchGeneration || active != provider) return;
			if (allowRollback)
			{
				try { activeSettings.Save(AppSettings.ConfigPath); }
				catch (Exception error) { AppLog.Failure("config_save_failed", error); }
			}
			status = SupportsScreenshots(settings) && host.ScreenshotBinding == null ? "截图键不可用" : "已就绪";
			if (!busy) trayMenu?.UpdateStatus(DisplayStatus);
			if (unreadAlert == null) host.UpdateTrayTooltip("离线答题");
		}).GetTask().ConfigureAwait(false);
	}

	private async Task AutoInstallStartupModelAsync(string modelFile)
	{
		try
		{
			bool ok = await modelManager.InstallModelAsync(modelFile, shutdown.Token).ConfigureAwait(false);
			if (disposed || shutdown.IsCancellationRequested)
				return;

			if (!ok && !settings.OnlineMode && string.Equals(settings.ActiveModel, modelFile, StringComparison.OrdinalIgnoreCase))
			{
				Dispatcher.UIThread.Post(() =>
				{
					if (disposed) return;
					status = "缺少本地模型";
					host.UpdateTrayTooltip("离线答题 · 缺少本地模型");
					trayMenu?.UpdateStatus(DisplayStatus);
				});
			}
		}
		finally
		{
			Dispatcher.UIThread.Post(TryApplyPendingUpdate);
		}
	}

	private void OnModelTransferStateChanged(ModelTransferState state)
	{
		Dispatcher.UIThread.Post(() =>
		{
			if (disposed) return;

			bool affectsActiveMissing = !settings.OnlineMode
				&& string.Equals(settings.ActiveModel, state.ModelFile, StringComparison.OrdinalIgnoreCase)
				&& !File.Exists(AppSettings.ModelPath(AppLog.RuntimeDirectory, settings.ActiveModel));

			if (affectsActiveMissing)
			{
				status = state.Phase switch
				{
					ModelTransferPhase.Downloading => state.TotalBytes > 0
						? $"正在下载模型（{Math.Clamp((int)(state.DownloadedBytes * 100 / state.TotalBytes), 0, 100)}%）"
						: "正在下载模型",
					ModelTransferPhase.Verifying => "正在校验模型",
					_ => "缺少本地模型"
				};
				host.UpdateTrayTooltip(status == "缺少本地模型" ? "离线答题 · 缺少本地模型" : $"离线答题 · {status}");
				trayMenu?.UpdateStatus(DisplayStatus);
			}

			if (state.Phase is ModelTransferPhase.Idle or ModelTransferPhase.Failed or ModelTransferPhase.Cancelled)
				TryApplyPendingUpdate();
		});
	}

	private void OnModelCatalogChanged()
	{
		Dispatcher.UIThread.Post(() =>
		{
			if (disposed) return;
			picker.Refresh();
			host.Rebind(settings, SupportsScreenshots(settings));
			SyncHotkeysToWorkflow();
			RefreshReadyStatus();

			if (provider is MissingLocalModelProvider
				&& !settings.OnlineMode
				&& File.Exists(AppSettings.ModelPath(AppLog.RuntimeDirectory, settings.ActiveModel)))
			{
				IAnswerProvider previous = provider;
				IAnswerProvider replacement = CreateProvider(settings);
				int generation = switchCoordinator.Next();
				provider = replacement;
				workflow.Switch(new SelectionSource(host.Handle), provider);
				status = "正在准备";
				trayMenu?.UpdateStatus(DisplayStatus);
				_ = WarmUpAsync(replacement, previous, settings, previousSettings: null, allowRollback: false, generation);
			}
		});
	}

	private async Task<string?> UninstallModelAsync(string modelFile)
	{
		if (busy || capturing)
			return "答题进行中，请稍后卸载。";

		bool isActiveLocal = !settings.OnlineMode
			&& string.Equals(settings.ActiveModel, modelFile, StringComparison.OrdinalIgnoreCase);

		Func<Task>? releaseLock = null;
		if (isActiveLocal)
		{
			releaseLock = async () =>
			{
				IAnswerProvider oldProvider = provider;
				provider = CreateMissingModelProvider(settings);
				workflow.Switch(new SelectionSource(host.Handle), provider);
				await Task.Run(oldProvider.Dispose).ConfigureAwait(false);
			};
		}

		string? error = await modelManager.UninstallModelAsync(modelFile, releaseLock).ConfigureAwait(false);
		if (error is not null)
		{
			if (isActiveLocal && File.Exists(AppSettings.ModelPath(AppLog.RuntimeDirectory, modelFile)))
			{
				IAnswerProvider previous = provider;
				IAnswerProvider restored = CreateProvider(settings);
				int generation = switchCoordinator.Next();
				provider = restored;
				workflow.Switch(new SelectionSource(host.Handle), provider);
				_ = WarmUpAsync(restored, previous, settings, previousSettings: null, allowRollback: false, generation);
			}
			return error;
		}

		if (isActiveLocal && !disposed)
		{
			ModelEntry? fallback = settings.Models.FirstOrDefault(m =>
				!string.Equals(m.File, modelFile, StringComparison.OrdinalIgnoreCase)
				&& File.Exists(AppSettings.ModelPath(AppLog.RuntimeDirectory, m.File)));

			if (fallback is not null)
			{
				AppSettings next = settings with { ActiveModel = fallback.File };
				try { next.Save(AppSettings.ConfigPath); }
				catch (Exception saveError) { AppLog.Failure("config_save_failed", saveError); }

				IAnswerProvider previous = provider;
				settings = next;
				IAnswerProvider replacement = CreateProvider(next);
				int generation = switchCoordinator.Next();
				provider = replacement;
				workflow.Switch(new SelectionSource(host.Handle), provider);
				host.Rebind(next, SupportsScreenshots(next));
				SyncHotkeysToWorkflow();
				status = "正在准备";
				picker.Refresh();
				trayMenu?.UpdateStatus(DisplayStatus);
				_ = WarmUpAsync(replacement, previous, next, previousSettings: null, allowRollback: false, generation);
			}
			else
			{
				status = "未安装本地模型";
				host.Rebind(settings, SupportsScreenshots(settings));
				SyncHotkeysToWorkflow();
				host.UpdateTrayTooltip("离线答题 · 未安装本地模型");
				picker.Refresh();
				trayMenu?.UpdateStatus(DisplayStatus);
			}
		}

		return null;
	}

	private void CloseApplication(bool restart, string reason = "tray_menu")
	{
		if (disposed || shutdown.IsCancellationRequested) return;
		closeReason = reason;
		RestartRequested = restart;
		Dispose();
		lifetime.Shutdown();
	}

	public void Dispose()
	{
		if (disposed) return;
		disposed = true;
		shutdown.Cancel();
		host.HotkeysChanged -= SyncHotkeysToWorkflow;
		modelManager.StateChanged -= OnModelTransferStateChanged;
		modelManager.CatalogChanged -= OnModelCatalogChanged;
		autoUpdater?.Dispose();
		modelManager.Dispose();
		workflow.ClearAll();
		provider.Dispose();
		Task[] draining;
		lock (disposalLock) draining = pendingDisposals.ToArray();
		bool drained = true;
		if (draining.Length > 0)
		{
			try
			{
				drained = Task.WaitAll(draining, TimeSpan.FromSeconds(3));
				if (!drained) AppLog.Event("dispose_drain_timeout", new { pending = draining.Length });
			}
			catch (Exception) { drained = false; }
		}
		pendingLoads.Clear(HostIdentity.Current.Id);
		indexService.Dispose();
		settingsWindow?.Close();
		trayMenu?.DisposeMenu();
		answerWindow?.DisposeWindow();
		beadWindow?.Close();
		host.Dispose();
		if (drained) shutdown.Dispose();
		var endMem = HardwareProfile.ReadMemory();
		AppLog.DurableEvent("session_end", new { host = HostIdentity.Current.Id, reason = closeReason, drained,
			ramAvailableMib = endMem.AvailPhysMiB, commitAvailMib = endMem.AvailCommitMiB,
			uptimeMs = Environment.TickCount64, RestartRequested });
		// Compare against the last upload cursor and only flush when new complete lines exist.
		logUploader?.FlushBeforeExit(closeReason == "windows_shutdown" ? TimeSpan.FromSeconds(1) : TimeSpan.FromSeconds(3));
		logUploader?.Dispose();
	}
}

internal sealed class MissingLocalModelProvider(string activeModelName, Func<string> getMessage) : IAnswerProvider
{
	public ProviderDescriptor Descriptor => new(IsOnline: false, ServiceName: "本机", Endpoint: "", ModelName: activeModelName);
	public Task PrepareAsync(CancellationToken token) => Task.CompletedTask;
	public Task<string> AnswerAsync(Question question, CancellationToken token) =>
		throw new AnswerUnavailableException(getMessage());
	public void Dispose() { }
}
