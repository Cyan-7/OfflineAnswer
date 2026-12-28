using System.Runtime.CompilerServices;
using System.Text.Json;

namespace OfflineAnswer;

internal enum UncleanLoadClassification { None, DefiniteReboot, HighConfidenceReboot, SameBoot, Uncertain }

internal sealed record PendingGpuLoadEntry(
	string HostId,
	string Phase,
	DateTimeOffset Utc,
	long UptimeMs,
	DateTimeOffset BootUtc,
	string? GpuKey,
	string Model,
	bool Mount,
	int? ChildPid = null,
	long? ChildStartTicks = null,
	int SameBootInterrupts = 0);

internal sealed record StartupLoadDecision(
	UncleanLoadClassification Classification,
	PendingGpuLoadEntry? Entry,
	bool SafeCpuOverride,
	bool ConservativeSameBootFallback);

// Per-host durable breadcrumb written before Vulkan enumeration and GPU engine launch.
// Stored separately from config.json and keyed by HostIdentity so USB portability never
// mixes one machine's unclean shutdown into another.
internal sealed class PendingGpuLoadStore(string root)
{
	internal const string FileName = "pending-gpu-loads.json";
	private const int MaxEntries = 16;
	private readonly string path = Path.Combine(root, FileName);
	private Dictionary<string, PendingGpuLoadEntry>? entries;
	private bool readOnly;

	private Dictionary<string, PendingGpuLoadEntry> Data => entries ??= Load();

	internal static UncleanLoadClassification Evaluate(
		PendingGpuLoadEntry entry,
		DateTimeOffset nowUtc,
		long nowUptimeMs)
	{
		if (nowUptimeMs < entry.UptimeMs)
			return UncleanLoadClassification.DefiniteReboot;

		// Only consult wall-clock boot time when the clock hasn't jumped wildly.
		if (nowUtc >= entry.Utc.AddMinutes(-2) && nowUtc - entry.Utc < TimeSpan.FromDays(365))
		{
			var nowBootUtc = nowUtc - TimeSpan.FromMilliseconds(nowUptimeMs);
			if (Math.Abs((nowBootUtc - entry.BootUtc).TotalSeconds) > 120)
				return UncleanLoadClassification.HighConfidenceReboot;
			return UncleanLoadClassification.SameBoot;
		}
		return UncleanLoadClassification.Uncertain;
	}

	[MethodImpl(MethodImplOptions.Synchronized)]
	internal StartupLoadDecision ConsumeStartupDecision(string hostId, DateTimeOffset nowUtc, long nowUptimeMs)
	{
		if (!Data.TryGetValue(hostId, out var entry))
			return new(UncleanLoadClassification.None, null, false, false);

		var kind = Evaluate(entry, nowUtc, nowUptimeMs);
		switch (kind)
		{
			case UncleanLoadClassification.DefiniteReboot:
			case UncleanLoadClassification.HighConfidenceReboot:
				Data.Remove(hostId);
				Save();
				return new(kind, entry, SafeCpuOverride: true, ConservativeSameBootFallback: false);
			case UncleanLoadClassification.SameBoot:
				int nextCount = entry.SameBootInterrupts + 1;
				Data[hostId] = entry with { SameBootInterrupts = nextCount };
				Save();
				return new(kind, entry, SafeCpuOverride: false, ConservativeSameBootFallback: nextCount >= 2);
			case UncleanLoadClassification.Uncertain:
			default:
				Data.Remove(hostId);
				Save();
				return new(UncleanLoadClassification.Uncertain, entry, SafeCpuOverride: false, ConservativeSameBootFallback: false);
		}
	}

	[MethodImpl(MethodImplOptions.Synchronized)]
	internal void Record(
		string hostId,
		string phase,
		string? gpuKey,
		string model,
		bool mount,
		int? childPid = null,
		long? childStartTicks = null,
		DateTimeOffset? utc = null,
		long? uptimeMs = null)
	{
		var nowUtc = utc ?? DateTimeOffset.UtcNow;
		long nowUptime = uptimeMs ?? Environment.TickCount64;
		var bootUtc = nowUtc - TimeSpan.FromMilliseconds(nowUptime);
		int sameBootCount = Data.TryGetValue(hostId, out var existing) && Evaluate(existing, nowUtc, nowUptime) == UncleanLoadClassification.SameBoot
			? existing.SameBootInterrupts
			: 0;
		Data[hostId] = new PendingGpuLoadEntry(
			hostId,
			phase,
			nowUtc,
			nowUptime,
			bootUtc,
			gpuKey,
			model,
			mount,
			childPid,
			childStartTicks,
			sameBootCount);
		Save();
	}

	[MethodImpl(MethodImplOptions.Synchronized)]
	internal void Clear(string hostId)
	{
		if (Data.Remove(hostId))
			Save();
	}

	private Dictionary<string, PendingGpuLoadEntry> Load()
	{
		try
		{
			if (!File.Exists(path)) return new(StringComparer.Ordinal);
			using var file = File.OpenRead(path);
			if (file.Length > 64 * 1024) { readOnly = true; return new(StringComparer.Ordinal); }
			var loaded = JsonSerializer.Deserialize<Dictionary<string, PendingGpuLoadEntry>>(file, AppSettings.JsonOptions);
			return loaded is null ? new(StringComparer.Ordinal) : new(loaded, StringComparer.Ordinal);
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
		{
			AppLog.Failure("pending_load_read_failed", ex);
			return new(StringComparer.Ordinal);
		}
	}

	private void Save()
	{
		if (readOnly || entries is null) return;
		while (entries.Count > MaxEntries)
		{
			string oldest = entries.MinBy(p => p.Value.Utc).Key;
			entries.Remove(oldest);
		}
		string tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
		try
		{
			byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(entries, AppSettings.JsonOptions);
			using (var stream = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
			{
				stream.Write(bytes, 0, bytes.Length);
				stream.Flush(flushToDisk: true);
			}
			File.Move(tmp, path, overwrite: true);
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
		{
			AppLog.Failure("pending_load_save_failed", ex);
			try { if (File.Exists(tmp)) File.Delete(tmp); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
		}
	}
}
