using System.Security.Cryptography;
using System.Text;
using OfflineAnswer.Contracts;
using OfflineAnswer.Core;

namespace OfflineAnswer.Foundations;

internal static class FoundationRegistry
{
    internal static string Hash(string domain, params string?[] fields)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, new UTF8Encoding(false, true));
        foreach (string? field in fields.Prepend(domain))
        {
            writer.Write((byte)1); // UTF-8
            writer.Write(field != null);
            if (field == null) continue;
            var bytes = new UTF8Encoding(false, true).GetBytes(field);
            writer.Write((uint)bytes.Length);
            writer.Write(bytes);
        }
        return Convert.ToHexString(SHA256.HashData(stream.ToArray()));
    }

    internal static InferencePlan CpuPlan => new(AccelerationTier.CpuOnly, "auto", "0", "off", 0,
        "f16", "f16", false, false, false, 2048, "CPU", 4, 4);

    internal static Fingerprints Identify(string digest, string runtime, string cpu, string policy, InferencePlan? plan)
    {
        plan ??= CpuPlan;
        string asset = Hash("OA-ASSET-V1", "gguf-single-embedded-tokenizer", digest);
        static string Number(int value) => value.ToString(System.Globalization.CultureInfo.InvariantCulture);
        string launch = Hash("OA-LAUNCH-V1", asset, runtime, cpu, "owned-v1", plan.Tier.ToString(),
            plan.DeviceArg, Number(plan.EffectiveContextSize), Number(plan.DecodeThreads), Number(plan.BatchThreads),
            plan.GpuLayers, plan.CacheK, plan.CacheV, plan.FlashAttn);
        // EngineSession reports layers but cannot attest actual KV, backend and flash settings.
        return new(asset, launch, null, Hash("OA-POLICY-V1", policy, "user-json-v1/template-tokenize-v2/temp0/no-cache/prose-v1"));
    }

    // The host supplies its trusted engine installation, never a directory discovered alongside weights.
    internal static async Task<TextResult> RunLocalAsync(string engineDirectory, string weights,
        string text, TimeSpan remaining, CancellationToken cancellation)
    {
        var plan = CpuPlan;
        const int outputLimit = 512;
        using var session = new EngineSession(new(plan, "cpu", null, 0), false)
            { LoadId = Guid.NewGuid().ToString("N") };
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation, session.ExitToken);

        async Task<TextFoundation> Acquire(CancellationToken token)
        {
            using var file = File.OpenRead(weights);
            string architecture = GgufInspector.Inspect(file, token);
            file.Position = 0;
            string digest = Convert.ToHexString(await SHA256.HashDataAsync(file, token));
            if (architecture != "qwen35" || !ModelCatalog.BuiltIn.Any(m =>
                m.Weights.ExpectedSha256.Equals(digest, StringComparison.OrdinalIgnoreCase)))
                throw new NotSupportedException();
            var libraries = new List<string>();
            foreach (string path in Directory.EnumerateFiles(engineDirectory, "*.dll")
                .Append(Path.Combine(engineDirectory, "llama-server.exe")).Order(StringComparer.Ordinal))
            {
                using var library = File.OpenRead(path);
                libraries.Add(Path.GetFileName(path));
                libraries.Add(Convert.ToHexString(await SHA256.HashDataAsync(library, token)));
            }
            string alias = Guid.NewGuid().ToString("N");
            try { await session.StartAsync(engineDirectory, weights, alias, "", token); }
            catch (EngineStartException error) { throw new IOException("Engine startup failed", error); }
            session.BeginRequest();
            var protocol = new LocalTextProtocol(session.Client, session.Address, alias);
            var identity = Identify(digest, Hash("OA-RUNTIME-V1", libraries.ToArray()),
                Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER") ?? "unknown",
                FormattableString.Invariant($"chat-v1/unknown-thinking/{outputLimit}"), plan);
            return new(new ChatDialect(), protocol, protocol, SupportState.Unknown, plan.EffectiveContextSize, identity);
        }

        var result = await new AnswerOrchestrator().RunAsync(text, remaining, outputLimit, Acquire, linked.Token);
        return result.Reason == StopReason.Cancelled && !cancellation.IsCancellationRequested
            ? result with { Reason = StopReason.Failed } : result;
    }
}
