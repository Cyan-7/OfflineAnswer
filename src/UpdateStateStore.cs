using System.Text;
using System.Text.Json;

namespace OfflineAnswer;

internal sealed record UpdateState
{
	public string Phase { get; init; } = "idle";
	public string? TargetVersion { get; init; }
	public string? PreviousVersion { get; init; }
	public string? UpdatedAtUtc { get; init; }
	public string[] FailedVersions { get; init; } = [];
}

internal static class UpdateStateStore
{
	internal const string FileName = "update-state.json";
	private const int MaxFailedVersions = 16;

	private static readonly UTF8Encoding Utf8NoBom = new(false);
	private static readonly JsonSerializerOptions JsonOptions = new()
	{
		PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
		PropertyNameCaseInsensitive = true,
		WriteIndented = true
	};

	internal static string StatePath(string runtimeDir) => Path.Combine(runtimeDir, FileName);

	internal static UpdateState Load(string runtimeDir)
	{
		string path = StatePath(runtimeDir);
		try
		{
			if (!File.Exists(path))
				return new UpdateState();

			string json = File.ReadAllText(path, Encoding.UTF8);
			UpdateState? loaded = JsonSerializer.Deserialize<UpdateState>(json, JsonOptions);
			return loaded is null
				? new UpdateState()
				: loaded with { FailedVersions = loaded.FailedVersions ?? [] };
		}
		catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
		{
			return new UpdateState();
		}
	}

	internal static void Save(string runtimeDir, UpdateState state)
	{
		string path = StatePath(runtimeDir);
		string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
		try
		{
			Directory.CreateDirectory(runtimeDir);
			string json = JsonSerializer.Serialize(state, JsonOptions);
			File.WriteAllText(temporary, json, Utf8NoBom);
			File.Move(temporary, path, overwrite: true);
		}
		catch (Exception error) when (error is IOException or UnauthorizedAccessException)
		{
			AppLog.Write($"写入更新状态失败：{error.Message}");
		}
		finally
		{
			if (File.Exists(temporary))
			{
				try { File.Delete(temporary); }
				catch { }
			}
		}
	}

	internal static bool IsVersionFailed(string runtimeDir, string versionText) =>
		Load(runtimeDir).FailedVersions.Any(v => string.Equals(v, versionText, StringComparison.OrdinalIgnoreCase));

	internal static void MarkPhase(string runtimeDir, string phase, string targetVersion, string previousVersion)
	{
		UpdateState current = Load(runtimeDir);
		Save(runtimeDir, current with
		{
			Phase = phase,
			TargetVersion = targetVersion,
			PreviousVersion = previousVersion,
			UpdatedAtUtc = DateTimeOffset.UtcNow.ToString("o")
		});
	}

	internal static void RecordFailure(string runtimeDir, string failedVersion, string? previousVersion)
	{
		UpdateState current = Load(runtimeDir);
		var failed = current.FailedVersions.ToList();
		if (!failed.Any(v => string.Equals(v, failedVersion, StringComparison.OrdinalIgnoreCase)))
		{
			failed.Add(failedVersion);
			if (failed.Count > MaxFailedVersions)
				failed.RemoveRange(0, failed.Count - MaxFailedVersions);
		}
		Save(runtimeDir, current with
		{
			Phase = "rolled_back",
			TargetVersion = failedVersion,
			PreviousVersion = previousVersion ?? current.PreviousVersion,
			UpdatedAtUtc = DateTimeOffset.UtcNow.ToString("o"),
			FailedVersions = [.. failed]
		});
	}

	internal static void MarkHealthy(string runtimeDir, string currentVersion)
	{
		UpdateState current = Load(runtimeDir);
		if (!string.Equals(current.Phase, "verifying", StringComparison.OrdinalIgnoreCase)
			|| !string.Equals(current.TargetVersion, currentVersion, StringComparison.OrdinalIgnoreCase))
		{
			return;
		}

		Save(runtimeDir, current with
		{
			Phase = "completed",
			UpdatedAtUtc = DateTimeOffset.UtcNow.ToString("o")
		});
		AppLog.Write($"已成功更新至版本 v{currentVersion}。");
	}
}
