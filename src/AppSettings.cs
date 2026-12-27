using System.Text.Json;
using System.Text.Encodings.Web;
using System.Text.Json.Serialization;

namespace OfflineAnswer;

internal sealed record AppSettings
{
    internal const string SmallModel = "Qwen3.5-2B-Q4_K_M.gguf";
    internal const string DefaultModel = "Qwen3.5-4B-Q4_K_M.gguf";
    private const string LegacyModel = "Qwen3-4B-Instruct-2507-Q4_K_M.gguf";
    internal const string DefaultAnswerHotkey = "Ctrl+L";
    internal const string DefaultScreenshotHotkey = "Ctrl+S";
    internal const string DefaultRestartHotkey = "Ctrl+Alt+Shift+R";
    internal const string DefaultExitHotkey = "Ctrl+Alt+Shift+X";
    internal const int CurrentHotkeyDefaultsVersion = 2;

    internal const string DefaultOnlineBaseUrl = "https://api.deepseek.com";
    internal const string DefaultOnlineModel = "deepseek-flash";

    public int HotkeyDefaultsVersion { get; init; } = CurrentHotkeyDefaultsVersion;
    public string AnswerHotkey { get; init; } = DefaultAnswerHotkey;
    public string ScreenshotHotkey { get; init; } = DefaultScreenshotHotkey;
    public bool OnlineMode { get; init; }
    public string OnlineBaseUrl { get; init; } = DefaultOnlineBaseUrl;
    public string OnlineModel { get; init; } = DefaultOnlineModel;
    public bool OnlineVision { get; init; }
    public bool AllowLocalHttp { get; init; }
    public string GpuMode { get; init; } = "auto";
    public string ExitHotkey { get; init; } = DefaultExitHotkey;
    public string RestartHotkey { get; init; } = DefaultRestartHotkey;
    public bool RetrievalEnabled { get; init; } = true;
    public bool ShowInferenceDot { get; init; } = true;
    public int Threads { get; init; }
    public string ActiveModel { get; init; } = DefaultModel;
    public ModelEntry[] Models { get; init; } = DefaultModels();
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? AdditionalValues { get; init; }

    private static ModelEntry[] DefaultModels() =>
    [
        new("2B", SmallModel, "轻量高速，约 1.3 GB", 8192),
        new("4B", DefaultModel, "准确率优先，约 2.7 GB", 8192)
    ];

    internal ModelEntry ActiveModelProfile =>
        Models.FirstOrDefault(entry => entry.File.Equals(ActiveModel, StringComparison.OrdinalIgnoreCase))
        ?? Models[0];

    internal static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true
    };

    private static readonly JsonSerializerOptions SettingsFileOptions = new(JsonOptions)
    {
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    internal static string ConfigPath => Path.Combine(AppLog.LaunchDirectory, "config.json");

    internal static AppSettings Load() => Load(ConfigPath);

    internal static AppSettings Load(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                var defaults = new AppSettings();
                using var file = new FileStream(path, FileMode.CreateNew);
                WriteDefaultConfig(file, defaults);
                return defaults;
            }

            string rawJson = File.ReadAllText(path);
            int fileHotkeyDefaultsVersion = 0;
            using (var doc = JsonDocument.Parse(rawJson, new JsonDocumentOptions
            {
                CommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true
            }))
            {
                if (doc.RootElement.ValueKind != JsonValueKind.Object)
                    throw new JsonException("配置必须是 JSON 对象。");
                if (doc.RootElement.TryGetProperty("hotkey_defaults_version", out var verProp)
                    && verProp.ValueKind == JsonValueKind.Number
                    && verProp.TryGetInt32(out int parsedVer))
                {
                    fileHotkeyDefaultsVersion = parsedVer;
                }
            }

            var settings = JsonSerializer.Deserialize<AppSettings>(rawJson, SettingsFileOptions)
                ?? throw new JsonException("配置必须是 JSON 对象。");
            if (settings.Threads is < 0 or > 64)
                throw new JsonException("threads 必须是 0 到 64 的整数。");
            ModelEntry[] configured = settings.Models ?? [];
            ModelEntry[] defaultModels = DefaultModels();
            ModelEntry[] models = defaultModels.Select(model =>
            {
                ModelEntry? entry = configured.FirstOrDefault(entry => entry is { ContextSize: >= 512 and <= 65536 }
                    && string.Equals(ModelFile(entry.File), model.File, StringComparison.OrdinalIgnoreCase));
                return entry is null ? model : model with
                {
                    Name = string.IsNullOrWhiteSpace(entry.Name) ? model.Name : entry.Name.Trim(),
                    Description = string.IsNullOrWhiteSpace(entry.Description) ? model.Description : entry.Description.Trim(),
                    ContextSize = entry.ContextSize
                };
            }).ToList().Concat(configured.Where(entry =>
                entry is { ContextSize: >= 512 and <= 65536 }
                && !string.IsNullOrWhiteSpace(entry.File)
                && entry.File.Trim().EndsWith(".gguf", StringComparison.OrdinalIgnoreCase)
                && !defaultModels.Any(d => d.File.Equals(ModelFile(entry.File), StringComparison.OrdinalIgnoreCase)))
                .Select(entry => entry with
                {
                    Name = string.IsNullOrWhiteSpace(entry.Name) ? Path.GetFileNameWithoutExtension(entry.File.Trim()) : entry.Name.Trim(),
                    File = entry.File.Trim(),
                    Description = string.IsNullOrWhiteSpace(entry.Description) ? entry.File.Trim() : entry.Description.Trim()
                })).ToArray();
            string? activeFile = ModelFile(settings.ActiveModel);
            string active = models.FirstOrDefault(model => model.File.Equals(activeFile, StringComparison.OrdinalIgnoreCase))?.File ?? DefaultModel;
            string gpuMode = settings.GpuMode?.Trim().ToLowerInvariant() switch
            {
                "gpu" => "gpu",
                "cpu" => "cpu",
                _ => "auto"
            };
            bool onlineMode = settings.OnlineMode;
            string baseUrl;
            if (string.IsNullOrWhiteSpace(settings.OnlineBaseUrl))
            {
                baseUrl = DefaultOnlineBaseUrl;
            }
            else if (TryNormalizeBaseUrl(settings.OnlineBaseUrl, settings.AllowLocalHttp, out string normalized, out string? urlError))
            {
                baseUrl = normalized;
            }
            else
            {
                AppLog.Write($"配置中的在线接口地址无效：{urlError}");
                baseUrl = settings.OnlineBaseUrl.Trim();
                if (onlineMode)
                {
                    AppLog.Write("已自动关闭在线模式，避免将请求发送到非预期地址。");
                    onlineMode = false;
                }
            }
            string onlineModel = string.IsNullOrWhiteSpace(settings.OnlineModel) ? DefaultOnlineModel : settings.OnlineModel.Trim();
            bool needsHotkeyReset = fileHotkeyDefaultsVersion < CurrentHotkeyDefaultsVersion;
            var loaded = settings with
            {
                HotkeyDefaultsVersion = needsHotkeyReset ? CurrentHotkeyDefaultsVersion : fileHotkeyDefaultsVersion,
                AnswerHotkey = needsHotkeyReset ? DefaultAnswerHotkey : settings.AnswerHotkey,
                ScreenshotHotkey = needsHotkeyReset ? DefaultScreenshotHotkey : settings.ScreenshotHotkey,
                RestartHotkey = needsHotkeyReset ? DefaultRestartHotkey : settings.RestartHotkey,
                ExitHotkey = needsHotkeyReset ? DefaultExitHotkey : settings.ExitHotkey,
                ActiveModel = active,
                Models = models,
                GpuMode = gpuMode,
                OnlineMode = onlineMode,
                OnlineBaseUrl = baseUrl,
                OnlineModel = onlineModel
            };
            if (needsHotkeyReset)
            {
                try
                {
                    loaded.Save(path);
                    AppLog.Write($"已将旧版快捷键重置为默认配置（答题 {DefaultAnswerHotkey}，截图 {DefaultScreenshotHotkey}）。");
                }
                catch (Exception saveError) when (saveError is IOException or UnauthorizedAccessException)
                {
                    AppLog.Write($"保存重置后的快捷键配置失败：{saveError.Message}");
                }
            }
            return loaded;
        }
        catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException)
        {
            AppLog.Write($"读取配置失败，使用默认值。{error.Message}");
            return new();
        }
    }

    internal static AppSettings MergeDraft(
        AppSettings baseline,
        AppSettings latest,
        AppSettings draft,
        out bool modelConflict)
    {
        bool draftChangedModel = draft.OnlineMode != baseline.OnlineMode
            || !string.Equals(draft.ActiveModel, baseline.ActiveModel, StringComparison.OrdinalIgnoreCase);
        bool latestChangedModel = latest.OnlineMode != baseline.OnlineMode
            || !string.Equals(latest.ActiveModel, baseline.ActiveModel, StringComparison.OrdinalIgnoreCase);
        bool sameModel = draft.OnlineMode == latest.OnlineMode
            && string.Equals(draft.ActiveModel, latest.ActiveModel, StringComparison.OrdinalIgnoreCase);

        modelConflict = draftChangedModel && latestChangedModel && !sameModel;

        return latest with
        {
            AnswerHotkey = draft.AnswerHotkey != baseline.AnswerHotkey ? draft.AnswerHotkey : latest.AnswerHotkey,
            ScreenshotHotkey = draft.ScreenshotHotkey != baseline.ScreenshotHotkey ? draft.ScreenshotHotkey : latest.ScreenshotHotkey,
            RestartHotkey = draft.RestartHotkey != baseline.RestartHotkey ? draft.RestartHotkey : latest.RestartHotkey,
            ExitHotkey = draft.ExitHotkey != baseline.ExitHotkey ? draft.ExitHotkey : latest.ExitHotkey,
            RetrievalEnabled = draft.RetrievalEnabled != baseline.RetrievalEnabled ? draft.RetrievalEnabled : latest.RetrievalEnabled,
            ShowInferenceDot = draft.ShowInferenceDot != baseline.ShowInferenceDot ? draft.ShowInferenceDot : latest.ShowInferenceDot,
            Threads = draft.Threads != baseline.Threads ? draft.Threads : latest.Threads,
            GpuMode = !string.Equals(draft.GpuMode, baseline.GpuMode, StringComparison.OrdinalIgnoreCase) ? draft.GpuMode : latest.GpuMode,
            OnlineBaseUrl = !string.Equals(draft.OnlineBaseUrl, baseline.OnlineBaseUrl, StringComparison.Ordinal) ? draft.OnlineBaseUrl : latest.OnlineBaseUrl,
            OnlineModel = !string.Equals(draft.OnlineModel, baseline.OnlineModel, StringComparison.Ordinal) ? draft.OnlineModel : latest.OnlineModel,
            OnlineVision = draft.OnlineVision != baseline.OnlineVision ? draft.OnlineVision : latest.OnlineVision,
            AllowLocalHttp = draft.AllowLocalHttp != baseline.AllowLocalHttp ? draft.AllowLocalHttp : latest.AllowLocalHttp,
            OnlineMode = draftChangedModel ? draft.OnlineMode : latest.OnlineMode,
            ActiveModel = draftChangedModel ? draft.ActiveModel : latest.ActiveModel
        };
    }

    internal static int AutoThreads => Math.Clamp(Environment.ProcessorCount / 2, 1, 6);

    internal int ThreadCount => Threads == 0 ? AutoThreads
        : Math.Min(Environment.ProcessorCount, Threads);

    internal static string ModelPath(string root, string file)
    {
        if (Path.IsPathRooted(file))
            return file;
        string primary = Path.Combine(root, "model", file);
        if (File.Exists(primary))
            return primary;
        string runtime = Path.Combine(AppLog.RuntimeDirectory, "model", file);
        if (File.Exists(runtime))
            return runtime;
        string launch = Path.Combine(AppLog.LaunchDirectory, "model", file);
        if (File.Exists(launch))
            return launch;
        return primary;
    }

    internal static string ProjectorPath(string root, string file)
    {
        string name = Path.GetFileNameWithoutExtension(file);
        if (name.EndsWith("-Q4_K_M", StringComparison.OrdinalIgnoreCase))
            name = name[..^"-Q4_K_M".Length];
        if (Path.IsPathRooted(file) && Path.GetDirectoryName(file) is { Length: > 0 } dir)
        {
            string sibling = Path.Combine(dir, name + "-mmproj-F16.gguf");
            if (File.Exists(sibling))
                return sibling;
            int siblingDash = name.LastIndexOf('-');
            if (siblingDash > 0)
            {
                string siblingFallback = Path.Combine(dir, name[..siblingDash] + "-mmproj-F16.gguf");
                if (File.Exists(siblingFallback))
                    return siblingFallback;
            }
            return sibling;
        }
        string candidate = ModelPath(root, name + "-mmproj-F16.gguf");
        if (File.Exists(candidate))
            return candidate;
        int dash = name.LastIndexOf('-');
        if (dash > 0)
        {
            string fallback = ModelPath(root, name[..dash] + "-mmproj-F16.gguf");
            if (File.Exists(fallback))
                return fallback;
        }
        return candidate;
    }

    internal void Save(string path)
    {
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var file = new FileStream(temporary, FileMode.CreateNew))
                WriteDefaultConfig(file, this);
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary))
                File.Delete(temporary);
        }
    }

    internal static bool IsLoopbackHttpUrl(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;
        string trimmed = value.Trim().TrimEnd('/');
        return Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)
            && uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase)
            && uri.IsLoopback;
    }

    internal static bool TryNormalizeBaseUrl(string? value, bool allowLocalHttp, out string normalized, out string? error)
    {
        normalized = "";
        error = null;
        if (string.IsNullOrWhiteSpace(value))
        {
            error = "请输入接口地址，例如 https://api.deepseek.com。";
            return false;
        }
        string trimmed = value.Trim().TrimEnd('/');
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)
            || (!uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase)
                && !uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase))
            || string.IsNullOrWhiteSpace(uri.Host)
            || !string.IsNullOrEmpty(uri.UserInfo)
            || !string.IsNullOrEmpty(uri.Query)
            || !string.IsNullOrEmpty(uri.Fragment))
        {
            error = "接口地址格式无效，请以 https:// 开头。";
            return false;
        }
        if (uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase))
        {
            if (!uri.IsLoopback)
            {
                error = "远端服务仅支持 HTTPS 地址。";
                return false;
            }
            if (!allowLocalHttp)
            {
                error = "本机回环地址使用 HTTP 需先开启「允许本机回环使用 HTTP」，或改用 HTTPS。";
                return false;
            }
        }
        string path = uri.AbsolutePath.TrimEnd('/');
        string scheme = uri.Scheme.ToLowerInvariant();
        string authority = uri.IsDefaultPort ? uri.Host.ToLowerInvariant() : $"{uri.Host.ToLowerInvariant()}:{uri.Port}";
        normalized = $"{scheme}://{authority}{path}";
        return true;
    }

    internal static string NormalizeBaseUrl(string? value, bool allowLocalHttp = false) =>
        TryNormalizeBaseUrl(value, allowLocalHttp, out string normalized, out _)
            ? normalized
            : DefaultOnlineBaseUrl;

    private static string? ModelFile(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "2b" => SmallModel,
        "4b" => DefaultModel,
        _ when string.Equals(value?.Trim(), LegacyModel, StringComparison.OrdinalIgnoreCase) => DefaultModel,
        _ => value?.Trim()
    };

    private static void WriteDefaultConfig(Stream file, AppSettings settings)
    {
        var values = JsonSerializer.SerializeToElement(settings, JsonOptions);
        var options = new JsonSerializerOptions(JsonOptions)
        {
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };
        using var writer = new StreamWriter(file, new System.Text.UTF8Encoding(false), leaveOpen: true);
        WriteObject(values, "", isModel: false);
        writer.WriteLine();

        void WriteObject(JsonElement value, string indent, bool isModel)
        {
            writer.WriteLine("{");
            string propertyIndent = indent + "  ";
            bool first = true;
            foreach (var property in value.EnumerateObject())
            {
                if (!first)
                    writer.WriteLine(",");
                first = false;
                string description = isModel ? property.Name switch
                {
                    "name" => "配置中使用的模型名称。",
                    "file" => "相对于 .offlineanswer/model 的 GGUF 文件名。",
                    "description" => "用于说明模型特点的文字。",
                    "context_size" => "此模型使用的上下文 token 上限。",
                    _ => string.Empty
                } : property.Name switch
                {
                    "hotkey_defaults_version" => "默认快捷键方案版本（程序自动维护，无需手动修改）。",
                    "answer_hotkey" => "优先发送选中文字，按截图键框选即答。",
                    "screenshot_hotkey" => "框选松手即发送，拖拽时按 Esc 或右键取消。",
                    "online_mode" => "使用在线 OpenAI 兼容服务答题。密钥保存在 Windows 凭据管理器中。",
                    "online_base_url" => "OpenAI 兼容接口地址，例如 https://api.deepseek.com。",
                    "online_model" => "在线模型名称，例如 deepseek-flash。",
                    "online_vision" => "在线模型是否支持直接发送截图（默认关闭）。",
                    "allow_local_http" => "仅在明确使用本机回环 HTTP 接口时设为 true。",
                    "gpu_mode" => "本机推理加速模式：auto、gpu 或 cpu。",
                    "exit_hotkey" => "退出程序并关闭本地模型。",
                    "restart_hotkey" => "关闭本地模型并重新启动程序，重新读取本文件。",
                    "retrieval_enabled" => "设为 true 启用离线资料检索，false 关闭。",
                    "show_inference_dot" => "设为 true 显示推理时的右下角圆点，false 隐藏。",
                    "threads" => "CPU 推理线程数。0 为自动，手动可设 1 到 64。",
                    "active_model" => "当前使用的模型。从下方 models 列表复制 file 的值。",
                    "models" => "可选模型。name 为名称，file 为模型文件名，description 为说明，context_size 为上下文 token 上限。",
                    _ => string.Empty
                };
                if (description.Length != 0)
                    writer.WriteLine($"{propertyIndent}// {description}");
                writer.Write($"{propertyIndent}{JsonSerializer.Serialize(property.Name, options)}: ");
                if (!isModel && property.NameEquals("models") && property.Value.ValueKind == JsonValueKind.Array)
                {
                    writer.WriteLine("[");
                    bool firstModel = true;
                    foreach (JsonElement model in property.Value.EnumerateArray())
                    {
                        if (!firstModel)
                            writer.WriteLine(",");
                        firstModel = false;
                        writer.Write(propertyIndent + "  ");
                        WriteObject(model, propertyIndent + "  ", isModel: true);
                    }
                    if (!firstModel)
                        writer.WriteLine();
                    writer.Write(propertyIndent + "]");
                }
                else
                {
                    string json = JsonSerializer.Serialize(property.Value, options);
                    writer.Write(json.Replace("\n", writer.NewLine + propertyIndent));
                }
            }
            if (!first)
                writer.WriteLine();
            writer.Write(indent + "}");
        }
    }

}

internal sealed record ModelEntry(string Name, string File, string Description, int ContextSize);

internal sealed record HotkeyBinding(uint Modifiers, int Key, string Label)
{
    internal static HotkeyBinding? Parse(string? setting)
    {
        if (string.IsNullOrWhiteSpace(setting))
            return null;

        string[] parts = setting.Split('+', StringSplitOptions.TrimEntries);
        uint modifiers = 0;
        foreach (string part in parts[..^1])
        {
            uint flag = part.ToLowerInvariant() switch
            {
                "alt" => 1,
                "ctrl" or "control" => 2,
                "shift" => 4,
                _ => 0
            };
            if (flag == 0 || (flag & modifiers) != 0)
                return null;
            modifiers |= flag;
        }

        string keyName = parts[^1].ToUpperInvariant();
        int key = keyName switch
        {
            { Length: 1 } when char.IsAsciiLetterOrDigit(keyName[0]) => keyName[0],
            "SPACE" => 0x20,
            _ when keyName.StartsWith('F') && int.TryParse(keyName.AsSpan(1), out int n) && n is >= 1 and <= 12
                => 0x70 + n - 1,
            _ => 0
        };
        return key != 0 && modifiers != 0 ? new(modifiers, key, setting) : null;
    }
}
