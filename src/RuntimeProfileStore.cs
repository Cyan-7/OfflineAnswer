using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace OfflineAnswer;

internal enum EngineFault { Unknown, Memory, FlashAttention, Device, Model, Timeout }

internal sealed record FailureWindow(EngineFault Reason, int Count, long AvailableMiB, DateTimeOffset Until)
{
	internal bool Active(DateTimeOffset now, long free) => Until > now &&
		(Reason != EngineFault.Memory || free < AvailableMiB + 768);
}

// One store per LocalModel, used by its serialized inference/prepare path.
// The cache can be discarded at any time. User settings are never written here.
internal sealed class RuntimeProfileStore(string root)
{
	internal const string FileName = "runtime-profile.json";
	private sealed class Snapshot
	{
		public int Schema { get; set; } = 1;
		public Dictionary<string, PerformanceHistory> Runs { get; set; } = [];
		public Dictionary<string, FailureWindow> Faults { get; set; } = [];
	}

	private readonly string path = Path.Combine(root, FileName);
	private Snapshot? snapshot;
	private DateTimeOffset lastWrite;
	private bool dirty;
	private bool readOnly;
	private Snapshot Data => snapshot ??= Load();

	internal static string Hash(string value) =>
		Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..32];

	internal static string EnvironmentKey(string engine, string weights, string projector, CpuTopology cpu,
		bool removable, int context)
	{
		static string Stamp(string path)
		{
			var f = new FileInfo(path);
			return f.Exists ? $"{f.Name}|{f.Length}|{f.LastWriteTimeUtc.Ticks}" : "-";
		}
		string hardware = $"{Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER")}|{cpu}|{GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / (256L << 20)}";
		return Hash($"{hardware}|{Stamp(Path.Combine(engine, "llama-server-impl.dll"))}|{Stamp(Path.Combine(engine, "llama-server.exe"))}|{Stamp(weights)}|{Stamp(projector)}|{removable}|{context}");
	}

	internal PerformanceHistory History(string key, DateTimeOffset now)
	{
		if (!Data.Runs.TryGetValue(key, out var h) || now - h.Updated > TimeSpan.FromDays(30)) return new();
		if (now - h.LastValid > TimeSpan.FromDays(7))
			return h with { ValidSamples = 0, GenTps = 0, Budget = 0, Trend = 0, LastChange = default };
		return h;
	}

	internal bool Blocked(string key, long free, DateTimeOffset now) =>
		Data.Faults.TryGetValue(key, out var f) && f.Active(now, free);

	internal void RecordFailure(string key, EngineFault reason, long available, DateTimeOffset now)
	{
		if (reason is EngineFault.Model or EngineFault.Timeout) return;
		int count = Math.Min(6, 1 + (Data.Faults.GetValueOrDefault(key)?.Count ?? 0));
		TimeSpan duration = reason switch
		{
			EngineFault.FlashAttention => TimeSpan.FromDays(7),
			EngineFault.Device => TimeSpan.FromHours(12),
			EngineFault.Memory => TimeSpan.FromMinutes(5 * (1 << (count - 1))),
			_ => TimeSpan.FromMinutes(1 << count)
		};
		Data.Faults[key] = new(reason, count, available, now + duration);
		AppLog.Event("cooldown", new { reason, count, minutes = duration.TotalMinutes });
		dirty = true;
		Flush();
	}

	internal void RecordSuccess(string key, PerformanceHistory history, IEnumerable<string> recovered)
	{
		Data.Runs[key] = history;
		bool changed = false;
		foreach (string fault in recovered) changed |= Data.Faults.Remove(fault);
		dirty = true;
		if (changed || history.Completed == 3 || history.Updated - lastWrite >= TimeSpan.FromSeconds(20)) Flush();
	}

	private Snapshot Load()
	{
		try
		{
			if (!File.Exists(path)) return new();
			using var file = File.OpenRead(path);
			if (file.Length > 256 * 1024) return new();
			var data = JsonSerializer.Deserialize<Snapshot>(file, AppSettings.JsonOptions);
			if (data?.Schema > 1) readOnly = true;
			if (data is not { Schema: 1, Runs: not null, Faults: not null }) return new();
			var now = DateTimeOffset.UtcNow;
			data.Runs = data.Runs.Where(p => p.Key.Length == 32 && p.Value is { IsSane: true } h &&
				h.Updated <= now && h.LastChange <= now && h.LastValid <= now)
				.OrderByDescending(p => p.Value.Updated).Take(96).ToDictionary();
			data.Faults = data.Faults.Where(p => p.Key.Length == 32 && p.Value is { Count: > 0 and <= 6, AvailableMiB: >= 0 } f &&
				f.Until <= now.AddDays(8) && f.Until > now.AddDays(-7) && Enum.IsDefined(f.Reason))
				.OrderByDescending(p => p.Value.Until).Take(48).ToDictionary();
			return data;
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
		{
			AppLog.Failure("profile_read_failed", ex);
			return new();
		}
	}

	internal void Flush()
	{
		if (!dirty || readOnly || snapshot == null) return;
		string tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
		try
		{
			while (snapshot.Runs.Count > 96) snapshot.Runs.Remove(snapshot.Runs.MinBy(p => p.Value.Updated).Key);
			while (snapshot.Faults.Count > 48) snapshot.Faults.Remove(snapshot.Faults.MinBy(p => p.Value.Until).Key);
			File.WriteAllBytes(tmp, JsonSerializer.SerializeToUtf8Bytes(snapshot, AppSettings.JsonOptions));
			File.Move(tmp, path, overwrite: true);
			dirty = false;
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
		{
			AppLog.Failure("profile_save_failed", ex);
			try { File.Delete(tmp); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
		}
		finally { lastWrite = DateTimeOffset.UtcNow; }
	}
}
