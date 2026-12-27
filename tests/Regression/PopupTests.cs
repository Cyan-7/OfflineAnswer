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

	internal static void Run()
	{
		AppBuilder.Configure<App>().UsePlatformDetect().SetupWithoutStarting();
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
