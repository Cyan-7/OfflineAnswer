using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace OfflineAnswer;

internal static class EngineProbe
{
    [DllImport("kernel32.dll")]
    private static extern bool QueryUnbiasedInterruptTime(out ulong ticks);
    internal static long SleepOffset() => QueryUnbiasedInterruptTime(out var ticks)
        ? Environment.TickCount64 - (long)(ticks / 10000) : 0;

    internal static bool Woke(long before, long after) => Math.Abs(after - before) > 1000;

    internal static (long, long, long, long) Stamp(string engine)
    {
        var exe = new FileInfo(engine);
        var dll = new FileInfo(Path.Combine(exe.DirectoryName!, "llama-server-impl.dll"));
        return (exe.Exists ? exe.Length : -1, exe.LastWriteTimeUtc.Ticks,
            dll.Exists ? dll.Length : -1, dll.LastWriteTimeUtc.Ticks);
    }

    internal static bool DeviceValid(GpuProbe? gpu, IEnumerable<GpuProbe> current) =>
        gpu == null || current.Any(a => a.PhysicalKey == gpu.PhysicalKey && a.Driver == gpu.Driver);

    internal static string[] SupportedArgs(string help, IReadOnlyList<string> args)
    {
        var options = Regex.Matches(help, @"(?<![\w-])--[a-z0-9-]+").Select(m => m.Value).ToHashSet();
        var result = new List<string>();
        for (int i = 0; i < args.Count; i++)
        {
            string flag = args[i];
            bool toggle = flag is "--offline" or "--no-webui" or "--no-context-shift" or "--no-mmproj-offload";
            if (!toggle && (i + 1 >= args.Count || string.IsNullOrWhiteSpace(args[i + 1]) || args[i + 1].StartsWith("--", StringComparison.Ordinal)))
                throw new EngineStartException(EngineFault.Incompatible, "引擎启动参数缺少值。");
            if (!options.Contains(flag))
            {
                // Only omit an optional default. Never weaken authentication, offline or device restrictions.
                if (flag == "--load-mode" && args[i + 1] == "auto") { i++; continue; }
                throw new EngineStartException(EngineFault.Incompatible, "本地引擎缺少必要启动参数，请检查引擎版本。");
            }
            result.Add(flag);
            if (!toggle) result.Add(args[++i]);
        }
        return result.ToArray();
    }

    internal static int? ReadContext(string line)
    {
        if (!line.Contains("n_ctx", StringComparison.Ordinal)) return null;
        var match = Regex.Match(line, @"\bn_ctx_slot\s*=\s*(\d+)");
        if (!match.Success && line.Contains("llama_context:", StringComparison.Ordinal))
            match = Regex.Match(line, @"\bn_ctx\s*=\s*(\d+)");
        return match.Success && int.TryParse(match.Groups[1].Value, out int n) && n > 0 ? n : null;
    }

    internal static async Task<string> ProbeAsync(string directory, CancellationToken token)
    {
        using var process = new Process { StartInfo = HardwareProfile.EngineInfo(directory) };
        process.StartInfo.ArgumentList.Add("--help");
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(8));
        static async Task<string> Read(StreamReader reader, CancellationToken ct)
        {
            char[] buffer = new char[256 * 1024];
            int n = await reader.ReadBlockAsync(buffer.AsMemory(), ct).ConfigureAwait(false);
            if (n == buffer.Length) throw new IOException("引擎参数列表过长。");
            return new string(buffer, 0, n);
        }
        bool started = false;
        nint job = 0;
        try
        {
            token.ThrowIfCancellationRequested();
            started = process.Start();
            if (!started) throw new IOException();
            job = EngineSession.AttachKillOnCloseJob(process);
            if (job == 0 && !process.HasExited) throw new IOException();
            var output = Read(process.StandardOutput, limit.Token);
            var error = Read(process.StandardError, limit.Token);
            await process.WaitForExitAsync(limit.Token).ConfigureAwait(false);
            if (process.ExitCode != 0) throw new IOException();
            return await output + "\n" + await error;
        }
        catch (Exception e) when (!token.IsCancellationRequested && e is IOException or OperationCanceledException or System.ComponentModel.Win32Exception)
        {
            throw new EngineStartException(EngineFault.Incompatible, "无法确认本地引擎支持的参数。");
        }
        finally
        {
            if (job != 0) EngineSession.CloseHandle(job);
            if (started && !process.HasExited)
            {
                try { process.Kill(true); } catch (InvalidOperationException) { }
            }
        }
    }
}
