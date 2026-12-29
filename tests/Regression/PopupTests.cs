using System.Drawing;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using OfflineAnswer;

internal static class PopupTests
{
	[DllImport("user32.dll")]
	private static extern bool IsWindow(nint hwnd);

	private static void CheckPartialWindow()
	{
		using var fixture = new Fixture { Input = new(new("question"), 1, 0) };
		using var provider = new StreamFixture(GenerationEndReason.TimedOut);
		var workflow = new AnswerWorkflow(fixture, provider, fixture, () => 0);
		var picker = new ModelPicker(() => new(), () => false, _ => null, (_, _) => { });
		var window = new AnswerWindow(workflow, picker, onRetry: _ => { })
		{
			Position = new PixelPoint(-30000, -30000), ShowActivated = false, ShowInTaskbar = false
		};
		try
		{
			var task = workflow.RunAsync(HotkeyBinding.Parse("Ctrl+L")!, _ => { }, default);
			using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
			while (!task.IsCompleted)
			{
				deadline.Token.ThrowIfCancellationRequested();
				Dispatcher.UIThread.RunJobs();
				Thread.Sleep(1);
			}
			task.GetAwaiter().GetResult();
			window.Show();
			foreach (var theme in new[] { Avalonia.Styling.ThemeVariant.Light, Avalonia.Styling.ThemeVariant.Dark })
			{
				window.RequestedThemeVariant = theme;
				window.UpdateHint();
				Dispatcher.UIThread.RunJobs();
				var status = window.FindControl<TextBlock>("StatusText")!;
				var primary = window.FindControl<Button>("PrimaryAction")!;
				if (status.Text != "未完成 · 超时" || !status.IsEffectivelyVisible ||
					primary.Content?.ToString() != "复制答案" || !primary.IsEnabled ||
					!window.FindControl<Button>("MoreButton")!.IsVisible || fixture.Writes != 0 || workflow.View.CopyAnswer != "ans")
					throw new Exception("Partial footer, copy button, or retry menu unavailable");
			}
			Console.WriteLine("Partial answer window passed in light and dark themes.");
		}
		finally { window.DisposeWindow(); }
	}

	internal static void CheckTrayHandoff()
	{
		using var primary = new Mutex(true, OfflineAnswer.Program.InstanceName, out bool created);
		if (!created) throw new Exception("Close the running instance before testing tray activation.");
		using var signal = new EventWaitHandle(false, EventResetMode.AutoReset, OfflineAnswer.Program.ActivateName);
		void LaunchAgain()
		{
			using var child = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
				Path.Combine(AppContext.BaseDirectory, "OfflineAnswer.exe")) { UseShellExecute = false });
			if (child == null || !child.WaitForExit(10000) || child.ExitCode != 0 || !signal.WaitOne(1000))
				throw new Exception("Repeated launch did not signal the primary instance.");
		}

		primary.ReleaseMutex();
		using (var gate = new EventWaitHandle(true, EventResetMode.ManualReset, OfflineAnswer.Program.UpdatingName))
			LaunchAgain();
		if (!primary.WaitOne(0)) throw new Exception("Update gate allowed a competing primary.");
		try
		{
			AppBuilder.Configure<App>().UsePlatformDetect().SetupWithoutStarting();
			using var host = new Win32MessageHost(new(), false, Path.Combine(AppContext.BaseDirectory, "AppLogo.ico"),
				(_, _) => { }, _ => { }, _ => { });
			if (!host.TrayCreated) throw new Exception("Initial tray registration failed.");
			LaunchAgain();
			host.RefreshTray();
			if (!host.TrayCreated) throw new Exception("Tray refresh failed.");
			Console.WriteLine("Tray registration, update handoff and repeated launch passed.");
		}
		finally { primary.ReleaseMutex(); }
	}

	internal static void Run()
	{
		AppBuilder.Configure<App>().UsePlatformDetect().SetupWithoutStarting();
		CheckPartialWindow();
		var owner = new Window
		{
			Position = new PixelPoint(-30000, -30000), Width = 400, Height = 320,
			ShowActivated = false, ShowInTaskbar = false
		};
		owner.Show();
		try
		{
			var bounds = new Rectangle(owner.Position.X, owner.Position.Y, 360, 240);
			var choices = ModelPicker.BuildOptions(new AppSettings(), enabled: true);
			foreach (int delay in new[] { 0, 50, 250 })
			foreach (string kind in new[] { "dropdown", "side", "command" })
			{
				var closed = new List<PopupCloseReason>();
				bool side = kind == "side";
				bool invoked = false;
				void OnCommit()
				{
					if (closed is not [PopupCloseReason.CommitPointer] || invoked)
						throw new Exception("The menu should close once before invoking the action.");
					invoked = true;
				}
				var popup = kind == "command"
					? ModelPopupWindow.CreateCommandPopup([new("复制原文", OnClick: OnCommit)], bounds, 1.5, .9, 0, -4, owner, closed.Add)
					: ModelPopupWindow.CreateModelPopup(choices, true, bounds, 1.5,
						side ? 1 : .9, 0, side ? 5 : 0, side ? 0 : -4, null, owner, _ => OnCommit(), null, onClosed: closed.Add);
				popup.ShowActivated = false;
				popup.ShowPopup(owner, openedByKeyboard: false);
				var handles = popup.OwnedWindows.Append(popup).Select(w => w.TryGetPlatformHandle()!.Handle).ToArray();
				if (delay > 0)
				{
					using var stop = new CancellationTokenSource(delay);
					Dispatcher.UIThread.MainLoop(stop.Token);
				}
				if (!popup.IsVisible) throw new Exception("Popup closed before dismissal.");
				if (delay == 250)
				{
					var row = popup.GetVisualDescendants().OfType<Button>().First(b => b.Classes.Contains("MenuRow"));
					row.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
				}
				else popup.Dismiss();
				popup.Dismiss(PopupCloseReason.Escape);
				if (popup.IsVisible || handles.Any(IsWindow) || owner.OwnedWindows.Contains(popup)
					|| invoked != (delay == 250) || closed.Count != 1
					|| closed[0] != (invoked ? PopupCloseReason.CommitPointer : PopupCloseReason.Outside))
					throw new Exception($"{kind} did not close synchronously after {delay} ms. " +
						$"Shadow and popup HWNDs alive: {string.Join(", ", handles.Select(IsWindow))}, closed: {string.Join(", ", closed)}.");
			}
			Console.WriteLine("Popup dismissal passed before, during and after opening.");
		}
		finally
		{
			owner.Close();
		}
	}
}
