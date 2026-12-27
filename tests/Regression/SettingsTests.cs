using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.VisualTree;
using OfflineAnswer;

internal static class SettingsTests
{
	internal static void Run()
	{
		AppBuilder.Configure<App>().UsePlatformDetect().SetupWithoutStarting();
		var temp = Directory.CreateTempSubdirectory("offlineanswer-settings-");
		try
		{
			var defaults = new AppSettings();
			var models = defaults.Models.Select(m => m with { File = Path.Combine(temp.FullName, m.Name + ".gguf") }).ToArray();
			foreach (var model in models)
				File.WriteAllBytes(model.File, "GGUF"u8.ToArray());
			var settings = defaults with { Models = models, ActiveModel = models[1].File };
			foreach (var theme in new[] { ThemeVariant.Light, ThemeVariant.Dark })
			{
				CheckSettings(settings, theme);
				CheckHotkeyStates(temp.FullName, settings, theme);
			}
			Console.WriteLine("Settings hover, uninstall confirmation, hotkey states and update status passed.");
		}
		finally
		{
			temp.Delete(recursive: true);
		}
	}

	private static void CheckHotkeyStates(string tempDir, AppSettings baseSettings, ThemeVariant theme)
	{
		// 1. Online mode without online_vision: screenshot hotkey should be muted with reason, NOT warning "（未注册）".
		var onlineNoVision = baseSettings with { OnlineMode = true, OnlineVision = false };
		var onlinePicker = new ModelPicker(() => onlineNoVision, () => false, _ => null, (_, _) => { });
		var onlineWin = new SettingsWindow(
			onlineNoVision,
			_ => { },
			_ => true,
			_ => null,
			onlinePicker,
			getRegisteredHotkeys: () => new HotkeyRegistrationState(
				onlineNoVision.AnswerHotkey,
				null,
				onlineNoVision.RestartHotkey,
				onlineNoVision.ExitHotkey,
				ScreenshotEnabled: false,
				ScreenshotDisabledReason: "在线模式未开启截图输入，可在「在线服务」中开启。"))
		{
			Position = new PixelPoint(-30000, -30000),
			ShowActivated = false,
			ShowInTaskbar = false,
			RequestedThemeVariant = theme
		};
		try
		{
			onlineWin.Show();
			var shotBtn = onlineWin.FindControl<Button>("ScreenshotKey")!;
			var shotHint = onlineWin.FindControl<TextBlock>("ScreenshotKeyError")!;
			if (shotBtn.Content as string != "Ctrl + S")
				throw new Exception($"Disabled screenshot should not show unregistered warning: {shotBtn.Content}");
			if (shotBtn.Foreground != AppResources.Brush(onlineWin, "OAMuted"))
				throw new Exception("Disabled screenshot keycap should use muted foreground.");
			if (!shotHint.IsVisible || shotHint.Foreground != AppResources.Brush(onlineWin, "OAMuted") || !(shotHint.Text ?? "").Contains("在线服务"))
				throw new Exception($"Missing muted online vision hint: visible={shotHint.IsVisible}, text={shotHint.Text}");

			var visionSwitch = onlineWin.FindControl<AppleSwitch>("OnlineVisionSwitch")!;
			visionSwitch.ToggleFromAutomation();
			if (shotBtn.Foreground != AppResources.Brush(onlineWin, "OAInk") || !(shotHint.Text ?? "").Contains("保存后"))
				throw new Exception($"Enabling draft online vision should update screenshot hint: text={shotHint.Text}");
		}
		finally
		{
			onlineWin.Close();
		}

		// 2. Real OS conflict on enabled screenshot + fallback mismatch on Answer hotkey.
		var conflictSettings = baseSettings with { OnlineMode = true, OnlineVision = true };
		var conflictPicker = new ModelPicker(() => conflictSettings, () => false, _ => null, (_, _) => { });
		var conflictWin = new SettingsWindow(
			conflictSettings,
			_ => { },
			_ => true,
			_ => null,
			conflictPicker,
			getRegisteredHotkeys: () => new HotkeyRegistrationState(
				"Ctrl+Alt+B",
				null,
				conflictSettings.RestartHotkey,
				conflictSettings.ExitHotkey,
				ScreenshotEnabled: true))
		{
			Position = new PixelPoint(-30000, -30000),
			ShowActivated = false,
			ShowInTaskbar = false,
			RequestedThemeVariant = theme
		};
		try
		{
			conflictWin.Show();
			var ansBtn = conflictWin.FindControl<Button>("AnswerKey")!;
			var ansHint = conflictWin.FindControl<TextBlock>("AnswerKeyError")!;
			var shotBtn = conflictWin.FindControl<Button>("ScreenshotKey")!;
			var shotHint = conflictWin.FindControl<TextBlock>("ScreenshotKeyError")!;
			if (ansBtn.Content as string != "Ctrl + L（已占用）" || ansBtn.Foreground != AppResources.Brush(conflictWin, "OAWarning"))
				throw new Exception($"Fallback answer key should show occupied warning: {ansBtn.Content}");
			if (!ansHint.IsVisible || !(ansHint.Text ?? "").Contains("Ctrl + Alt + B"))
				throw new Exception($"Fallback answer hint should display active fallback: {ansHint.Text}");
			if (shotBtn.Content as string != "Ctrl + S（未注册）" || shotBtn.Foreground != AppResources.Brush(conflictWin, "OAWarning"))
				throw new Exception($"Conflicted screenshot key should show unregistered warning: {shotBtn.Content}");
			if (!shotHint.IsVisible || shotHint.Foreground != AppResources.Brush(conflictWin, "OAWarning"))
				throw new Exception("Conflicted screenshot key should show warning hint.");
		}
		finally
		{
			conflictWin.Close();
		}

		// 3. Local model still missing/downloading: saving hotkeys/general prefs must NOT be blocked, and RefreshHotkeys updates live.
		string missingModelPath = Path.Combine(tempDir, $"missing-{theme}-Q4_K_M.gguf");
		string projectorPath = AppSettings.ProjectorPath(AppLog.RuntimeDirectory, missingModelPath);
		var missingModels = new[] { new ModelEntry("4B", missingModelPath, "测试模型", 8192) };
		var missingSettings = baseSettings with { OnlineMode = false, Models = missingModels, ActiveModel = missingModelPath };
		var missingPicker = new ModelPicker(() => missingSettings, () => false, _ => null, (_, _) => { });
		bool saved = false;
		bool screenshotLive = false;
		var missingWin = new SettingsWindow(
			missingSettings,
			_ => { },
			_ => true,
			_ => { saved = true; return null; },
			missingPicker,
			getRegisteredHotkeys: () => new HotkeyRegistrationState(
				missingSettings.AnswerHotkey,
				screenshotLive ? missingSettings.ScreenshotHotkey : null,
				missingSettings.RestartHotkey,
				missingSettings.ExitHotkey,
				ScreenshotEnabled: screenshotLive,
				ScreenshotDisabledReason: screenshotLive ? null : "安装本机模型后自动生效。"))
		{
			Position = new PixelPoint(-30000, -30000),
			ShowActivated = false,
			ShowInTaskbar = false,
			RequestedThemeVariant = theme
		};
		try
		{
			missingWin.Show();
			var shotBtn = missingWin.FindControl<Button>("ScreenshotKey")!;
			var shotHint = missingWin.FindControl<TextBlock>("ScreenshotKeyError")!;
			if (shotBtn.Content as string != "Ctrl + S" || !shotHint.IsVisible)
				throw new Exception($"Missing model screenshot should show muted hint: {shotBtn.Content}");

			// Simulate model + projector installation completing while settings window is open.
			File.WriteAllBytes(missingModelPath, "GGUF"u8.ToArray());
			File.WriteAllBytes(projectorPath, "MMPROJ"u8.ToArray());
			screenshotLive = true;
			missingWin.RefreshHotkeys();
			if (shotBtn.Content as string != "Ctrl + S" || shotBtn.Foreground != AppResources.Brush(missingWin, "OAInk") || shotHint.IsVisible)
				throw new Exception($"RefreshHotkeys failed to clear screenshot hint after install: visible={shotHint.IsVisible}");

			// Clean up model files before testing save while model is still missing.
			File.Delete(missingModelPath);
			File.Delete(projectorPath);
			screenshotLive = false;
			missingWin.RefreshHotkeys();

			var saveBtn = missingWin.FindControl<Button>("Save")!;
			saveBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
			if (!saved)
				throw new Exception("Saving unrelated settings should succeed while active local model is still missing/downloading.");
		}
		finally
		{
			if (File.Exists(missingModelPath)) File.Delete(missingModelPath);
			if (File.Exists(projectorPath)) File.Delete(projectorPath);
			missingWin.Close();
		}
	}

	private static void CheckSettings(AppSettings settings, ThemeVariant theme)
	{
		var picker = new ModelPicker(() => settings, () => false, _ => null, (_, _) => { });
		bool uninstalled = false;
		var window = new SettingsWindow(settings, _ => { }, _ => true, _ => null, picker,
			updateStatus: "正在下载 v1.2.0（20%）",
			uninstallModel: _ => { uninstalled = true; return Task.FromResult<string?>(null); })
		{
			Position = new PixelPoint(-30000, -30000), ShowActivated = false, ShowInTaskbar = false,
			RequestedThemeVariant = theme
		};
		try
		{
			window.Show();
			var summary = window.FindControl<TextBlock>("VersionSummaryText")!;
			if (!summary.Text!.Contains("20%")) throw new Exception("Missing initial update status.");
			window.SetUpdateStatus("正在校验 v1.2.0");
			if (!summary.Text.Contains("正在校验") || summary.Text.Contains("20%"))
				throw new Exception("Stale update status.");
			window.SetUpdateStatus("");
			if (summary.Text != $"版本 v{AppVersion.CurrentText}") throw new Exception("Update status did not reset.");

			window.ShowModels(false);
			window.UpdateLayout();
			var row = window.GetVisualDescendants().OfType<Border>().First(b => b.Classes.Contains("ModelRow"));
			var select = row.GetVisualDescendants().OfType<Button>().First();
			var uninstall = row.GetVisualDescendants().OfType<Button>().Single(b => b.Content as string == "卸载");
			((IPseudoClasses)row.Classes).Add(":pointerover");
			((IPseudoClasses)select.Classes).Add(":pointerover");
			var selectionBg = select.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "PART_Bg");
			if (row.Background != AppResources.Brush(window, "OAHover") || !Transparent(selectionBg.Background))
				throw new Exception("Selection added a second hover background.");
			if (select.GetVisualDescendants().OfType<Control>().Append(select).Any(c => ToolTip.GetTip(c) != null))
				throw new Exception("Unclipped model label should not show a tooltip.");

			((IPseudoClasses)select.Classes).Remove(":pointerover");
			((IPseudoClasses)uninstall.Classes).Add(":pointerover");
			var presenter = uninstall.GetVisualDescendants().OfType<ContentPresenter>().First();
			if (!Transparent(presenter.Background) || presenter.Foreground != AppResources.Brush(window, "OAError"))
				throw new Exception("Uninstall should only change text color on hover.");
			uninstall.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
			window.UpdateLayout();
			if (uninstalled || !row.GetVisualDescendants().OfType<Button>().Any(b => b.Content as string == "确认卸载"))
				throw new Exception("Uninstall must require a second click.");
			select.MaxWidth = 128;
			window.UpdateLayout();
			if (!select.GetVisualDescendants().OfType<Control>().Any(c =>
				ToolTip.GetTip(c) is string tip && tip.Contains(settings.Models[0].Description)))
				throw new Exception("Clipped description must still be available.");
		}
		finally
		{
			window.Close();
		}
	}

	private static bool Transparent(IBrush? brush) => brush is null or ISolidColorBrush { Color.A: 0 };
}
