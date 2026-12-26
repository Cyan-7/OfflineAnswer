using Avalonia.Controls;

namespace OfflineAnswer;

// Drives one or more SpringValue animations on Avalonia's vsync clock (60/120/165Hz).
// Sleeps completely when idle (0% CPU/GPU usage).
internal sealed class SpringDriver
{
	private readonly TopLevel host;
	private readonly Func<double, bool> onTick;
	private TimeSpan? lastFrame;
	private bool scheduled;

	internal SpringDriver(TopLevel host, Func<double, bool> onTick)
	{
		this.host = host;
		this.onTick = onTick;
	}

	internal void Kick()
	{
		if (scheduled) return;
		scheduled = true;
		lastFrame = null;
		host.RequestAnimationFrame(Frame);
	}

	internal void Stop()
	{
		scheduled = false;
		lastFrame = null;
	}

	private void Frame(TimeSpan timestamp)
	{
		if (!scheduled) return;
		double dt = lastFrame is { } prev ? (timestamp - prev).TotalSeconds : 1.0 / 60.0;
		lastFrame = timestamp;

		bool keepRunning = onTick(dt);
		if (keepRunning && scheduled)
			host.RequestAnimationFrame(Frame);
		else
		{
			scheduled = false;
			lastFrame = null;
		}
	}
}
