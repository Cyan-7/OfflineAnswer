using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace OfflineAnswer;

internal enum EngineFault { Unknown, Memory, FlashAttention, Device, Model, Timeout, Projector, EnvironmentChanged, Incompatible, RecoveryLimit }

internal sealed record FailureWindow(EngineFault Reason, int Count, long AvailableMiB, DateTimeOffset Until)
{
	internal static TimeSpan Duration(EngineFault reason, int count) => reason switch
	{
		EngineFault.FlashAttention => TimeSpan.FromDays(7),
		EngineFault.Device => TimeSpan.FromHours(12),
		EngineFault.Memory => TimeSpan.FromMinutes(5 * (1 << (count - 1))),
		_ => TimeSpan.FromMinutes(1 << count)
	};

	internal bool Active(DateTimeOffset now, long free) => Until > now &&
		(Reason != EngineFault.Memory || free < AvailableMiB + 768);
}

// Shared by all local providers under one runtime root. Reads and read/modify/write operations use the same monitor.
// The cache can be discarded at any time. User settings are never written here.
internal sealed class RuntimeProfileStore(string root)
{
	internal const string FileName = "runtime-profile.json";
	internal sealed class Snapshot
	{
		public int Schema { get; set; } = 2;
		public int PolicyVersion { get; set; } = 3;
		public Dictionary<string, PerformanceHistory> Runs { get; set; } = [];
		public Dictionary<string, FailureWindow> Faults { get; set; } = [];
	}

	private readonly string path = Path.Combine(root, FileName);
	private Snapshot? snapshot;
	private DateTimeOffset lastWrite;
	private bool dirty;
	private bool readOnly;
	private Snapshot Data
	{
		get
		{
			if (snapshot != null) return snapshot;
			snapshot = Load(out bool migrated);
			if (migrated) Flush();
			return snapshot;
		}
	}

	internal static string Hash(string value) =>
		Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..32];

	internal static string EnvironmentKey(string engine, string weights, string projector, CpuTopology cpu,
		bool removable, int context) =>
		EnvironmentKey(engine, weights, projector, cpu, removable, context, HostIdentity.Current.Id);

	internal static string EnvironmentKey(string engine, string weights, string projector, CpuTopology cpu,
		bool removable, int context, string hostId)
	{
		static string Stamp(string path)
		{
			var f = new FileInfo(path);
			return f.Exists ? $"{f.Name}|{f.Length}|{f.LastWriteTimeUtc.Ticks}" : "-";
		}
		string hardware = $"{hostId}|{Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER")}|{cpu}|{GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / (256L << 20)}";
		return Hash($"{hardware}|{Stamp(Path.Combine(engine, "llama-server-impl.dll"))}|{Stamp(Path.Combine(engine, "llama-server.exe"))}|{Stamp(weights)}|{Stamp(projector)}|{removable}|{context}");
	}

	[MethodImpl(MethodImplOptions.Synchronized)]
	internal PerformanceHistory History(string key, DateTimeOffset now)
	{
		if (!Data.Runs.TryGetValue(key, out var h) || now - h.Updated > TimeSpan.FromDays(30)) return new();
		if (now - h.LastValid > TimeSpan.FromDays(7))
			h = h with { ValidSamples = 0, GenTps = 0 };
		if (now - h.Updated > TimeSpan.FromDays(7))
			h = h with { Budget = 0, Trend = 0, LastChange = default, FirstAnswerMs = 0 };
		if (now - h.LastPrompt > TimeSpan.FromDays(7))
			h = h with { PromptSamples = 0, PromptTps = 0 };
		return h;
	}

	[MethodImpl(MethodImplOptions.Synchronized)]
	internal PerformanceHistory History(PlanCandidate candidate, bool image, DateTimeOffset now)
	{
		var scene = History(candidate.Stats(image), now);
		var backend = History(candidate.BackendKey, now);
		return scene with { ValidSamples = backend.ValidSamples, GenTps = backend.GenTps,
			LastValid = backend.LastValid, LastStall = backend.LastStall };
	}

	[MethodImpl(MethodImplOptions.Synchronized)]
	internal PerformanceHistory Observe(PlanCandidate candidate, bool image, InferenceMetrics sample, DateTimeOffset now)
	{
		var old = History(candidate, image, now);
		var backend = History(candidate.BackendKey, now);
		if (!sample.Retried && sample.OffloadedLayers is int count && backend.OffloadedLayers is int prior && prior != count)
			old = old with { ValidSamples = 0, GenTps = 0, LastValid = default, Trend = 0,
				PromptTps = 0, PromptSamples = 0, FirstAnswerMs = 0 };
		var updated = AdaptivePolicy.Observe(old, sample, candidate.Plan, image, now);
		Data.Runs[candidate.BackendKey] = backend with {
			OffloadedLayers = sample.Retried ? backend.OffloadedLayers : sample.OffloadedLayers ?? backend.OffloadedLayers,
			ValidSamples = updated.ValidSamples,
			GenTps = updated.GenTps, LastValid = updated.LastValid, Updated = now, Completed = backend.Completed + 1 };
		RecordSuccess(candidate.Stats(image), updated with { GenTps = 0, ValidSamples = 0, LastValid = default,
			LastStall = default }, candidate.Risks(image));
		return updated;
	}

	[MethodImpl(MethodImplOptions.Synchronized)]
	internal void RecordStall(PlanCandidate candidate, DateTimeOffset now)
	{
		Data.Runs[candidate.BackendKey] = History(candidate.BackendKey, now) with { LastStall = now, Updated = now };
		dirty = true;
		Flush();
	}

	[MethodImpl(MethodImplOptions.Synchronized)]
	internal bool Blocked(string key, long free, DateTimeOffset now) =>
		Data.Faults.TryGetValue(key, out var f) && f.Active(now, free);

	[MethodImpl(MethodImplOptions.Synchronized)]
	internal void RecordFailure(string key, EngineFault reason, long available, DateTimeOffset now)
	{
		if (reason is EngineFault.Model or EngineFault.Timeout or EngineFault.EnvironmentChanged or EngineFault.Incompatible or EngineFault.RecoveryLimit) return;
		int count = Math.Min(6, 1 + (Data.Faults.GetValueOrDefault(key)?.Count ?? 0));
		TimeSpan duration = FailureWindow.Duration(reason, count);
		Data.Faults[key] = new(reason, count, available, now + duration);
		AppLog.Event("cooldown", new { reason, count, minutes = duration.TotalMinutes });
		dirty = true;
		Flush();
	}

	[MethodImpl(MethodImplOptions.Synchronized)]
	internal void RecordSuccess(string key, PerformanceHistory history, IEnumerable<string> recovered)
	{
		Data.Runs[key] = history;
		bool changed = false;
		foreach (string fault in recovered) changed |= Data.Faults.Remove(fault);
		dirty = true;
		if (changed || history.Completed == 3 || history.Updated - lastWrite >= TimeSpan.FromSeconds(20)) Flush();
	}

	private Snapshot Load(out bool migrated)
	{
		migrated = false;
		try
		{
			if (!File.Exists(path)) return new();
			using var file = File.OpenRead(path);
			if (file.Length > 256 * 1024) { readOnly = true; return new(); }
			using var document = JsonDocument.Parse(file);
			var root = document.RootElement;
			if (root.ValueKind != JsonValueKind.Object) return new();
			// Inspect versions before deserializing a potentially incompatible future layout.
			int Version(string name) => root.EnumerateObject().FirstOrDefault(p =>
				string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)).Value is { ValueKind: JsonValueKind.Number } n
				&& n.TryGetInt32(out int value) ? value : 0;
			int schema = Version("Schema"), policy = Version("policy_version");
			if (schema > 2 || policy > 3) { readOnly = true; return new(); }
			var data = root.Deserialize<Snapshot>(AppSettings.JsonOptions);
			if (schema is not (1 or 2) || data is not { Runs: not null, Faults: not null }) return new();
			var now = DateTimeOffset.UtcNow;
			if (schema != 2 || policy != 3)
			{
				// Prior policy versions lacked per-host isolation; discard runs and faults so
				// cross-machine entries from identical-spec PCs cannot contaminate scheduling.
				data.Runs.Clear();
				data.Faults.Clear();
				migrated = true;
			}
			data.Schema = 2;
			data.PolicyVersion = 3;
			DateTimeOffset Clamp(DateTimeOffset t) => t > now ? now : t;
			bool Future(PerformanceHistory h) => new[] { h.Updated, h.LastValid, h.LastChange, h.LastPrompt, h.LastStall }
				.Any(t => t > now.AddDays(1));
			// Preserve the original file on a machine with a grossly incorrect clock.
			if (data.Runs.Values.Any(h => h != null && Future(h)) || data.Faults.Values.Any(f => f?.Until > now.AddDays(8)))
				readOnly = true;
			if (migrated && !readOnly) dirty = true;
			data.Runs = data.Runs.Where(p => p.Key.Length == 32 && p.Value is { IsSane: true } h && !Future(h))
				.OrderByDescending(p => p.Value.Updated).Take(96).ToDictionary(p => p.Key, p =>
				{
					var h = p.Value;
					return h with { Updated = Clamp(h.Updated), LastValid = Clamp(h.LastValid),
						LastChange = Clamp(h.LastChange), LastPrompt = Clamp(h.LastPrompt), LastStall = Clamp(h.LastStall) };
				});
			data.Faults = data.Faults.Where(p => p.Key.Length == 32 && p.Value is { Count: > 0 and <= 6, AvailableMiB: >= 0 } f &&
				f.Until <= now.AddDays(8) && f.Until > now.AddDays(-7) && Enum.IsDefined(f.Reason))
				.OrderByDescending(p => p.Value.Until).Take(48).ToDictionary(p => p.Key, p =>
				{
					var f = p.Value;
					var cap = now + FailureWindow.Duration(f.Reason, f.Count);
					return f.Until > cap ? f with { Until = cap } : f;
				});
			return data;
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
		{
			AppLog.Failure("profile_read_failed", ex);
			return new();
		}
	}

	[MethodImpl(MethodImplOptions.Synchronized)]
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
