using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;

namespace OfflineAnswer;

public sealed partial class App : Application
{
	private static readonly ConditionalWeakTable<ScrollViewer, DispatcherTimer> ScrollTimers = new();
	private static bool scrollHooked;

	public override void Initialize()
	{
		AvaloniaXamlLoader.Load(this);
		if (!scrollHooked)
		{
			scrollHooked = true;
			ScrollViewer.ScrollChangedEvent.AddClassHandler<ScrollViewer>(OnAnyScrollChanged);
		}
	}

	private static void OnAnyScrollChanged(ScrollViewer viewer, ScrollChangedEventArgs e)
	{
		if (Math.Abs(e.OffsetDelta.X) <= 0.01 && Math.Abs(e.OffsetDelta.Y) <= 0.01)
			return;

		viewer.Classes.Add("scrolling");
		if (!ScrollTimers.TryGetValue(viewer, out var timer))
		{
			timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(650) };
			timer.Tick += (_, _) =>
			{
				timer.Stop();
				viewer.Classes.Remove("scrolling");
			};
			ScrollTimers.Add(viewer, timer);
		}
		timer.Stop();
		timer.Start();
	}
}
