using System.Text.Json;

namespace OfflineAnswer;

// Per-install overrides for controlled A/B runs; never change the user's settings.
internal sealed record AnswerStrategy
{
    public bool ParsePaper { get; init; } = true;
    public bool DynamicBudget { get; init; } = true;
    public bool SpecialtyPrompts { get; init; } = true;
    public bool QualityCheck { get; init; } = true;
    public bool ShadowLookup { get; init; } = true;
    public bool DevicePreference { get; init; } = true;
    public string? TargetHostHash { get; init; }
    public int? FixedBudget { get; init; }
    internal static readonly AnswerStrategy Baseline = new()
    {
        ParsePaper = false, DynamicBudget = false, SpecialtyPrompts = false, QualityCheck = false,
        ShadowLookup = false, DevicePreference = false
    };
    internal static AnswerStrategy Load(string root)
    {
        try
        {
            string path = Path.Combine(root, FieldTestLog.Folder, "strategy.json");
            if (!File.Exists(path)) return new();
            var config = JsonSerializer.Deserialize<AnswerStrategy>(File.ReadAllText(path),
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            if (config != null && config.FixedBudget is not (< 0 or > 1024)) return config;
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
        {
            AppLog.Failure("strategy_load_failed", e);
        }
        return new();
    }

    // Only reorder candidates already admitted by the memory and failure guards.
    // The machine selector is local to the test kit. Never pin another user's GPU.
    internal string? PreferDevice(List<PlanCandidate> plans, IReadOnlyList<GpuProbe> devices,
        string host, string model, string mode, CpuTopology cpu, string? cpuName, long ramMiB,
        RuntimeProfileStore profiles, bool image, DateTimeOffset now)
    {
        if (!DevicePreference || mode != "auto" || TargetHostHash == null || TargetHostHash != RuntimeProfileStore.Hash(host) ||
            cpu is not { Physical: 8, Logical: 16 } || cpuName?.Contains("i7-10700 ") != true ||
            ramMiB is < 14500 or > 17500 ||
            !devices.Any(g => g is { VendorId: 0x10de, DeviceId: 7347, IsDiscrete: true }) ||
            devices.Any(g => g.IsDiscrete && g.DeviceId != 7347)) return null;
        var cpuPlan = plans.FirstOrDefault(c => !c.Plan.UseGpu);
        if (cpuPlan == null || profiles.Blocked(cpuPlan.Fault(EngineFault.Unknown, image), cpuPlan.AvailableMiB, now))
            return null;
        var p400 = plans.FirstOrDefault(c => c.Gpu is { VendorId: 0x10de, DeviceId: 7347 });
        if (model != AppSettings.SmallModel && model != AppSettings.DefaultModel) return null;
        bool preferGpu = model == AppSettings.SmallModel && p400 != null &&
            !InferencePlanner.PreferCpu(profiles.History(p400, image, now), profiles.History(cpuPlan, image, now), now);
        plans.Remove(cpuPlan);
        plans.Insert(0, cpuPlan);
        if (preferGpu)
        {
            plans.Remove(p400!);
            plans.Insert(0, p400!);
        }
        return preferGpu ? "field_p400" : "field_cpu";
    }
}
