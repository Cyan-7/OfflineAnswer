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
				CheckSettings(settings, theme);
			Console.WriteLine("Settings hover, uninstall confirmation and update status passed.");
		}
		finally
		{
			temp.Delete(recursive: true);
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
