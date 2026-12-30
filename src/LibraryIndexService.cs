namespace OfflineAnswer;

// Owns DocumentLibrary indexing lifecycle independently of LocalModel.
// Transitions are serialized so rapid disable -> enable toggles never skip restart.
internal sealed class LibraryIndexService : IDisposable
{
	private readonly DocumentLibrary library;
	private readonly string directory;
	private readonly CancellationTokenSource lifetime = new();
	private readonly SemaphoreSlim gate = new(1, 1);

	private bool desiredEnabled;
	private CancellationTokenSource? watchCts;
	private Task? watchTask;
	private bool disposed;

	internal DocumentLibrary Library => library;

	internal LibraryIndexService(string directory, string runtime, ITeacherAuthority? authority = null, IOptionIndependenceOracle? independence = null)
	{
		this.directory = directory;
		library = new DocumentLibrary(directory, runtime, authority, independence);
	}

	internal void SetEnabled(bool enabled)
	{
		if (disposed) return;
		Volatile.Write(ref desiredEnabled, enabled);
		if (!enabled)
		{
			try { watchCts?.Cancel(); }
			catch (ObjectDisposedException) { }
			try { Directory.CreateDirectory(directory); }
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
		}
		_ = ReconcileAsync();
	}

	private async Task ReconcileAsync()
	{
		if (!await gate.WaitAsync(0).ConfigureAwait(false))
			return;

		try
		{
			while (!disposed && !lifetime.IsCancellationRequested)
			{
				bool want = Volatile.Read(ref desiredEnabled);
				bool running = watchTask != null;

				if (!want && running)
				{
					var cts = watchCts;
					var task = watchTask;
					watchCts = null;
					watchTask = null;
					try { cts?.Cancel(); }
					catch (ObjectDisposedException) { }
					if (task != null)
					{
						try { await task.ConfigureAwait(false); }
						catch (OperationCanceledException) { }
						catch (Exception ex) { AppLog.Failure("index_stop_failed", ex); }
					}
					cts?.Dispose();
				}
				else if (want && !running)
				{
					var cts = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
					watchCts = cts;
					var token = cts.Token;
					watchTask = Task.Run(() => library.WatchAsync(token));
					break;
				}
				else
				{
					break;
				}
			}
		}
		finally
		{
			gate.Release();
			// Re-check in case desiredEnabled flipped while releasing the gate.
			if (!disposed && !lifetime.IsCancellationRequested)
			{
				bool want = Volatile.Read(ref desiredEnabled);
				bool running = watchTask != null;
				if (want != running)
					_ = ReconcileAsync();
			}
		}
	}

	internal async Task StopAsync(TimeSpan timeout)
	{
		Volatile.Write(ref desiredEnabled, false);
		try { lifetime.Cancel(); }
		catch (ObjectDisposedException) { }

		var task = watchTask;
		if (task != null)
		{
			try { await task.WaitAsync(timeout).ConfigureAwait(false); }
			catch (OperationCanceledException) { }
			catch (TimeoutException) { AppLog.Event("index_stop_timeout"); }
		}
	}

	public void Dispose()
	{
		if (disposed) return;
		disposed = true;
		Volatile.Write(ref desiredEnabled, false);
		try { lifetime.Cancel(); }
		catch (ObjectDisposedException) { }
		try { watchCts?.Cancel(); }
		catch (ObjectDisposedException) { }
		try { watchCts?.Dispose(); }
		catch (ObjectDisposedException) { }
		lifetime.Dispose();
		gate.Dispose();
	}
}
