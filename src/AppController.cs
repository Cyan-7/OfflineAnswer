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
	private readonly ModelPicker picker;
	private readonly AnswerWorkflow workflow;

	private AppSettings settings;
	private IAnswerProvider provider;
	private OpticalBeadWindow? beadWindow;
	private TrayMenuWindow? trayMenu;
	private AnswerWindow? answerWindow;
	private SettingsWindow? settingsWindow;

	private string status = "正在准备";
	private string? unreadAlert;
	private bool recording;
	private bool capturing;
	private bool busy;
	private bool disposed;

	internal bool RestartRequested { get; private set; }
	internal string HardwareSummary => provider is LocalProvider local ? local.Model.CurrentPlan.Summary : "";

	internal AppController(AppSettings settings, IClassicDesktopStyleApplicationLifetime lifetime)
	{
		this.settings = settings;
		this.lifetime = lifetime;
		indexService = new LibraryIndexService(Path.Combine(AppLog.LaunchDirectory, "library"), AppLog.RuntimeDirectory);
		indexService.SetEnabled(settings.RetrievalEnabled);
		provider = CreateProvider(settings);
		picker = new(() => this.settings, () => busy || capturing || recording, choice => ApplySettings(choice, fromTrayQuickSwitch: true), Manage);
		host = new Win32MessageHost(
			settings,
			SupportsScreenshots(settings),
			AppLog.AssetPath("AppLogo.ico"),
			OnHotkeyPressed,
			OnTrayLeftClick,
			OnTrayRightClick);
		host.HotkeysChanged += SyncHotkeysToWorkflow;

		try
		{
			workflow = new AnswerWorkflow(new SelectionSource(host.Handle), provider, new ClipboardDestination(host.Handle))
			{
				AnswerShortcut = host.AnswerBinding?.Label,
				ScreenshotShortcut = host.ScreenshotBinding?.Label
			};
			if (settings.ShowInferenceDot)
				EnsureBeadWindow();

			AppLog.Write("后台工具已启动（Avalonia 11 + Skia）。");
			_ = WarmUpAsync(provider, previousToDispose: null, settings, previousSettings: null, allowRollback: false);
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
			if (!disposed) answerWindow?.UpdateHint();
		});
	}

	private void EnsureBeadWindow()
	{
		if (beadWindow != null) return;
		beadWindow = new OpticalBeadWindow();
		beadWindow.Clicked += center => Dispatcher.UIThread.Post(() => ShowAnswerAt(center));
	}

	private IAnswerProvider CreateProvider(AppSettings config) => config.OnlineMode
		? new DeepSeekProvider(
			() => ApiCredential.Read(config.OnlineBaseUrl),
			config.OnlineBaseUrl,
			config.OnlineModel,
			config.OnlineVision,
			config.AllowLocalHttp)
		: new LocalProvider(new LocalModel(AppLog.RuntimeDirectory, config, indexService));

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
				AppLog.Write("已触发答题快捷键。");
				_ = ExecuteWorkflowAsync(
					(onCap, token) => workflow.RunAsync(binding, onCap, token, directSource: null),
					"处理失败，请检查题目和模型后重试。");
			}
			break;
		case HotkeyAction.Screenshot:
			if (!busy && !capturing)
				_ = CaptureAndAnswerAsync(binding);
			break;
		case HotkeyAction.Restart:
			AppLog.Write("已触发重启快捷键。");
			CloseApplication(restart: true);
			break;
		case HotkeyAction.Exit:
			CloseApplication(restart: false);
			break;
		}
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
			trayMenu ??= new TrayMenuWindow(ShowAnswerAt, ShowSettings, CloseApplication, picker);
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
				"重试失败，请检查题目和模型后重试。"),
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
			() => new HotkeyRegistrationState(
				host.AnswerBinding?.Label,
				host.ScreenshotBinding?.Label,
				host.RestartBinding?.Label,
				host.ExitBinding?.Label));
		settingsWindow = window;
		window.Closed += (_, _) => settingsWindow = null;
		window.ShowAt(anchor);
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
			return $"找不到模型文件 {updated.ActiveModel}（应位于 .offlineanswer\\model 目录）。";
		}

		bool hotkeysChanged = updated.AnswerHotkey != settings.AnswerHotkey
			|| updated.ScreenshotHotkey != settings.ScreenshotHotkey
			|| updated.RestartHotkey != settings.RestartHotkey
			|| updated.ExitHotkey != settings.ExitHotkey;
		bool dotChanged = updated.ShowInferenceDot != settings.ShowInferenceDot;
		bool retrievalChanged = updated.RetrievalEnabled != settings.RetrievalEnabled;
		bool providerChanged = HasProviderChanged(settings, updated);

		if (!providerChanged)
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
			}
			picker.Refresh();
			answerWindow?.UpdateHint();
			if (!fromTrayQuickSwitch) AppLog.Write("设置已热更新。");
			return null;
		}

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

		if (busy) workflow.CancelCurrent();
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
		_ = WarmUpAsync(replacement, previousProvider, updated, previousSettings, allowRollback: true);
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
			AppLog.Write($"截图失败：{error.Message}");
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

		if (bytes == null || bytes.Length == 0 || disposed || shutdown.IsCancellationRequested) return;

		var direct = new DirectScreenshotSource(bytes, foreground, NativeMethods.GetClipboardSequenceNumber());
		var answerKey = host.AnswerBinding ?? screenshotBinding;
		await ExecuteWorkflowAsync(
			(onCap, token) => workflow.RunAsync(answerKey, onCap, token, direct),
			"处理失败，请检查题目和模型后重试。");
	}

	private async Task ExecuteWorkflowAsync(
		Func<Action<nint>, CancellationToken, Task> run,
		string fallbackError)
	{
		if (busy || capturing || disposed) return;
		busy = true;
		SetUnreadAlert(null);
		trayMenu?.UpdateStatus("正在答题");
		using var timeout = CancellationTokenSource.CreateLinkedTokenSource(shutdown.Token);
		timeout.CancelAfter(TimeSpan.FromMinutes(settings.OnlineMode ? 2 : 12));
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
			workflow.Fail(timeout.IsCancellationRequested ? "本次请求超时，请稍后重试。" : "已取消。");
		}
		catch (AnswerUnavailableException error)
		{
			failed = true;
			workflow.Fail(error.Message);
			AppLog.Write(error.Message);
		}
		catch (Exception ex)
		{
			failed = true;
			workflow.Fail(ex is InvalidOperationException && ex.Message.StartsWith("所选文字超过")
				? ex.Message
				: fallbackError);
			AppLog.Write("处理失败。" + (settings.OnlineMode ? ex.GetType().Name : ex.Message));
		}
		finally
		{
			var view = workflow.View;
			bool windowVisible = answerWindow?.IsVisible == true;
			if (!windowVisible)
			{
				if (failed || view.Phase == AnswerPhase.Failed)
					SetUnreadAlert("答题失败");
				else if (view.Phase == AnswerPhase.Complete && view.Delivery == ClipboardWrite.Changed)
					SetUnreadAlert("未复制 · 剪贴板已更新");
				else if (view.Phase == AnswerPhase.Complete && view.Delivery == ClipboardWrite.Busy)
					SetUnreadAlert("复制失败");
			}
			UpdateBeadAfterRun(failed);
			busy = false;
			if (!disposed) trayMenu?.UpdateStatus(DisplayStatus);
		}
	}

	private void UpdateBeadAfterRun(bool failed)
	{
		if (disposed || beadWindow == null) return;
		Dispatcher.UIThread.Post(() =>
		{
			if (disposed || beadWindow == null) return;
			var view = workflow.View;
			if (failed || view.Phase == AnswerPhase.Failed)
				beadWindow.SetState(BeadState.Error);
			else if (view.Phase == AnswerPhase.Complete && view.Delivery == ClipboardWrite.Written)
				beadWindow.SetState(BeadState.Completed);
			else if (view.Phase == AnswerPhase.Complete)
				beadWindow.SetState(BeadState.Warning);
			else
				beadWindow.SetState(BeadState.Hidden);
		});
	}

	private async Task WarmUpAsync(
		IAnswerProvider active,
		IAnswerProvider? previousToDispose,
		AppSettings activeSettings,
		AppSettings? previousSettings,
		bool allowRollback)
	{
		CancellationToken token = shutdown.Token;
		if (previousToDispose != null)
		{
			try
			{
				await Task.Run(previousToDispose.Dispose).ConfigureAwait(false);
			}
			catch (Exception error)
			{
				AppLog.Write($"释放旧模型时出错：{error.Message}");
			}
		}
		if (active != provider || token.IsCancellationRequested)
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
			if (active != provider || disposed) return;
			AppLog.Write("模型启动失败。" + error.Message);

			if (allowRollback && previousSettings != null)
			{
				AppLog.Write("正在回滚至上一份可用配置。");
				try
				{
					var restored = CreateProvider(previousSettings);
					settings = previousSettings;
					provider = restored;
					workflow.Switch(new SelectionSource(host.Handle), provider);
					host.Rebind(previousSettings, SupportsScreenshots(previousSettings));
					SyncHotkeysToWorkflow();
					SetUnreadAlert("切换失败，已恢复上一配置");
					Dispatcher.UIThread.Post(() =>
					{
						picker.Refresh();
						trayMenu?.UpdateStatus(DisplayStatus);
					});
					await WarmUpAsync(restored, active, previousSettings, previousSettings: null, allowRollback: false).ConfigureAwait(false);
					return;
				}
				catch (Exception rollbackError)
				{
					AppLog.Write($"回滚失败：{rollbackError.Message}");
				}
			}

			status = "启动失败";
			Dispatcher.UIThread.Post(() => trayMenu?.UpdateStatus(DisplayStatus));
			host.UpdateTrayTooltip("离线答题 · 启动失败");
			return;
		}
		if (active == provider && !token.IsCancellationRequested)
		{
			if (allowRollback)
			{
				try { activeSettings.Save(AppSettings.ConfigPath); }
				catch (Exception error) { AppLog.Write($"写入配置失败：{error.Message}"); }
			}
			status = SupportsScreenshots(settings) && host.ScreenshotBinding == null ? "截图键不可用" : "已就绪";
			Dispatcher.UIThread.Post(() => { if (!busy) trayMenu?.UpdateStatus(DisplayStatus); });
			if (unreadAlert == null) host.UpdateTrayTooltip("离线答题");
			AppLog.Write("模型已就绪。");
		}
	}

	private void CloseApplication(bool restart)
	{
		if (disposed || shutdown.IsCancellationRequested) return;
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
		workflow.ClearAll();
		provider.Dispose();
		indexService.Dispose();
		settingsWindow?.Close();
		trayMenu?.DisposeMenu();
		answerWindow?.DisposeWindow();
		beadWindow?.Close();
		host.Dispose();
		shutdown.Dispose();
	}
}
