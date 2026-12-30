using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using OfflineAnswer.Contracts;

namespace OfflineAnswer.Foundations;

internal sealed class ChatDialect : IModelDialectAdapter
{
    public bool AcceptBody(string question, string body)
    {
        const StringComparison comparison = StringComparison.OrdinalIgnoreCase;
        const string start = "<think>", end = "</think>";
        bool allowStart = question.Contains(start, comparison);
        bool allowEnd = question.Contains(end, comparison);
        int contentStart = -1, markers = 0;
        // A lone literal is valid in an explanation. Multiple markers must form empty pairs.
        for (int i = 0; i < body.Length; i++)
        {
            if (body[i] != '<') continue;
            if (body.AsSpan(i).StartsWith(start, comparison))
            {
                if (!allowStart || contentStart >= 0) return false;
                contentStart = i + start.Length;
                markers++;
            }
            else if (body.AsSpan(i).StartsWith(end, comparison))
            {
                if (!allowEnd) return false;
                if (contentStart < 0)
                    return markers == 0 && !body.AsSpan(i + end.Length).Contains(start, comparison) &&
                        !body.AsSpan(i + end.Length).Contains(end, comparison);
                if (!body.AsSpan(contentStart, i - contentStart).IsWhiteSpace()) return false;
                contentStart = -1;
                markers++;
            }
        }
        return markers <= 1 || contentStart < 0;
    }

    public Prompt Prepare(string text, SupportState thinking)
    {
        // Preserve literal template markers visibly without allowing a new role boundary.
        if (text.Contains("<|", StringComparison.Ordinal) || text.Contains("<think", StringComparison.OrdinalIgnoreCase)
            || text.Contains("</think", StringComparison.OrdinalIgnoreCase))
            text = "以下是用 JSON 字符串表示的用户输入，请按字面理解转义符。\n" + JsonSerializer.Serialize(text);
        return new(text, thinking == SupportState.Supported ? false : null);
    }
}

// Constructed only for the current owned EngineSession or an in-memory test handler.
internal sealed class LocalTextProtocol(HttpClient client, Uri address, string alias) : IInferenceBackend, ITokenCounter
{
    private static Dictionary<string, object> Messages(Prompt prompt)
    {
        var body = new Dictionary<string, object>
        {
            ["messages"] = new[] { new { role = "user", content = prompt.Content } }
        };
        if (prompt.Thinking is bool enabled) body["chat_template_kwargs"] = new { enable_thinking = enabled };
        return body;
    }

    private async Task<HttpResponseMessage> Send(string path, object body, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(address, path))
        { Content = JsonContent.Create(body) };
        return await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
    }

    private async Task<JsonDocument> Read(string path, object body, CancellationToken token)
    {
        using var response = await Send(path, body, token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        byte[] block = new byte[8192];
        int read;
        while ((read = await stream.ReadAsync(block, token).ConfigureAwait(false)) != 0)
        {
            if (buffer.Length + read > 2 << 20) throw new InvalidDataException();
            buffer.Write(block, 0, read);
        }
        return JsonDocument.Parse(buffer.ToArray());
    }

    public async Task<TokenCount> CountAsync(Prompt prompt, CancellationToken token)
    {
        string? rendered = null;
        try
        {
            using var template = await Read("apply-template", Messages(prompt), token).ConfigureAwait(false);
            rendered = template.RootElement.GetProperty("prompt").GetString();
            string required = prompt.Content.Trim();
            if (string.IsNullOrEmpty(rendered) || required.Length == 0 || !rendered.Contains(required, StringComparison.Ordinal))
                throw new InvalidDataException();
            using var result = await Read("tokenize",
                new { content = rendered, add_special = true, parse_special = true }, token).ConfigureAwait(false);
            var tokens = result.RootElement.GetProperty("tokens");
            if (tokens.GetArrayLength() > 0 && tokens.EnumerateArray().All(t => t.TryGetInt32(out int id) && id >= 0))
                return new(tokens.GetArrayLength(), CountSource.EngineTemplate);
        }
        catch (Exception e) when (e is HttpRequestException or IOException or InvalidDataException or JsonException
            or KeyNotFoundException or InvalidOperationException) { token.ThrowIfCancellationRequested(); }
        return new(Math.Max(Encoding.UTF8.GetByteCount(prompt.Content) + 256,
            Encoding.UTF8.GetByteCount(rendered ?? "") + 32), CountSource.Conservative);
    }

    public async IAsyncEnumerable<Frame> GenerateAsync(Prompt prompt, int limit,
        [EnumeratorCancellation] CancellationToken token)
    {
        var body = Messages(prompt);
        body["model"] = alias;
        body["max_tokens"] = limit;
        body["temperature"] = 0;
        body["stream"] = true;
        body["stream_options"] = new { include_usage = true };
        body["cache_prompt"] = false;
        using var response = await Send("v1/chat/completions", body, token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var reader = new StreamReader(stream, new UTF8Encoding(false, true), false);
        var line = new StringBuilder();
        var buffer = new char[4096];
        int read, total = 0;
        StopReason? end = null;
        int? actual = null;
        var loop = new ReasoningLoopDetector();
        while ((read = await reader.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
        {
            if ((total += read) > 16 << 20) throw new InvalidDataException();
            for (int i = 0; i < read; i++)
            {
                if (buffer[i] != '\n')
                {
                    if (line.Length >= 65536) throw new InvalidDataException();
                    line.Append(buffer[i]);
                    continue;
                }
                string value = line.ToString().TrimEnd('\r');
                line.Clear();
                if (value.Length == 0 || value.StartsWith(':')) continue;
                if (!value.StartsWith("data:", StringComparison.Ordinal)) throw new InvalidDataException();
                string data = value[5..].Trim();
                if (data == "[DONE]")
                {
                    yield return new("", 0, end ?? throw new InvalidDataException(), actual);
                    yield break;
                }
                using var doc = JsonDocument.Parse(data);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object || root.TryGetProperty("error", out _))
                    throw new InvalidDataException();
                bool hasChoices = root.TryGetProperty("choices", out var choices);
                if (hasChoices && choices.ValueKind != JsonValueKind.Array) throw new InvalidDataException();
                bool metadata = root.TryGetProperty("timings", out var timings) && timings.ValueKind == JsonValueKind.Object;
                if (root.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
                {
                    if (usage.TryGetProperty("prompt_tokens", out var count) && count.ValueKind == JsonValueKind.Number &&
                        count.TryGetInt32(out var observed) && observed > 0) actual = observed;
                    metadata = true;
                }
                if (metadata && end != null && (!hasChoices || choices.GetArrayLength() == 0)) continue;
                if (!hasChoices) throw new InvalidDataException();
                if (choices.GetArrayLength() != 1 || end != null || choices[0].ValueKind != JsonValueKind.Object ||
                    !choices[0].TryGetProperty("delta", out var delta) || delta.ValueKind != JsonValueKind.Object)
                    throw new InvalidDataException();
                string content = Field(delta, "content");
                string reasoning = Field(delta, "reasoning_content");
                if (loop.Append(reasoning))
                {
                    yield return new("", reasoning.Length, StopReason.Repetition);
                    yield break;
                }
                end = Field(choices[0], "finish_reason") switch
                {
                    "" => null, "stop" => StopReason.Complete, "length" => StopReason.Length,
                    _ => throw new InvalidDataException()
                };
                yield return new(content, reasoning.Length);
            }
        }
        throw new EndOfStreamException();
    }

    private static string Field(JsonElement obj, string key) =>
        !obj.TryGetProperty(key, out var field) || field.ValueKind == JsonValueKind.Null ? "" :
        field.ValueKind == JsonValueKind.String ? field.GetString()! : throw new InvalidDataException();
}
