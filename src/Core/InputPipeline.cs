using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OfflineAnswer.Contracts;

namespace OfflineAnswer.Core;

internal static class InputPipeline
{
    private static string Digest(object data) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(data)));

    internal static InputEnvelope Capture(InputRequest request)
    {
        string raw = request.RawText;
        if (raw.Length > 131072) throw new ArgumentOutOfRangeException(nameof(request));
        var regions = request.Regions.IsDefault ? [] : request.Regions;
        if (regions.Length > 4096) throw new ArgumentOutOfRangeException(nameof(request));
        foreach (var region in regions)
            if (region.Page < 0 || region.Raw.Start < 0 || region.Raw.Length <= 0 || region.Raw.End > raw.Length ||
                region.Left >= region.Right || region.Top >= region.Bottom)
                throw new ArgumentException("Invalid source region");

        var edges = request.ReadingEdges.IsDefault ? [] : request.ReadingEdges;
        var order = ResolveOrder(raw, regions, edges);
        var verbatim = new StringBuilder(raw.Length);
        var search = new StringBuilder(raw.Length);
        var maps = ImmutableArray.CreateBuilder<TextMapping>();
        var elements = StringInfo.GetTextElementEnumerator(raw);
        while (elements.MoveNext())
        {
            string original = elements.GetTextElement();
            string value = original.ReplaceLineEndings("\n");
            string key = value.Normalize(NormalizationForm.FormC);
            maps.Add(new(new(elements.ElementIndex, original.Length), new(verbatim.Length, value.Length),
                new(search.Length, key.Length)));
            verbatim.Append(value);
            search.Append(key);
        }
        string source = Digest(new { request.Source, raw });
        string revision = Digest(new { source, request.Extraction, regions, edges, request.Truncated,
            request.ExpectedOptions, request.HasCompleteTable, recipe = "tracks-v1" });
        return new(source, request.Extraction, revision, raw, verbatim.ToString(), search.ToString(),
            maps.ToImmutable(), regions, order);
    }

    private static ReadingOrder ResolveOrder(string raw, ImmutableArray<SourceRegion> regions,
        ImmutableArray<ReadingEdge> edges)
    {
        int n = regions.Length;
        if (edges.Length > 16384) throw new ArgumentOutOfRangeException(nameof(regions));
        var original = Enumerable.Range(0,n).ToImmutableArray();
        if (!edges.IsEmpty)
        {
            int[] incoming = new int[n];
            var graph = edges.ToLookup(edge => edge.Before, edge => edge.After);
            foreach (var edge in edges)
            {
                if ((uint)edge.Before >= n || (uint)edge.After >= n) throw new ArgumentException("Invalid reading edge");
                incoming[edge.After]++;
            }
            var ready = new SortedSet<int>(original.Where(i => incoming[i] == 0));
            var ordered = ImmutableArray.CreateBuilder<int>();
            while (ready.Count == 1)
            {
                int next = ready.Min;
                ready.Remove(next);
                ordered.Add(next);
                foreach (int after in graph[next])
                    if (--incoming[after] == 0) ready.Add(after);
            }
            return ordered.Count == n ? new(ordered.ToImmutable(), false) : new(original, true);
        }
        if (n < 2) return new(original, false);
        var sorted = original.OrderBy(i => regions[i].Page).ThenBy(i => regions[i].Top).ToArray();
        var order = ImmutableArray.CreateBuilder<int>(n);
        int firstSharedRow = -1;
        for (int start = 0; start < n;)
        {
            var anchor = regions[sorted[start]];
            int end = start + 1;
            while (end < n)
            {
                var next = regions[sorted[end]];
                long overlap = (long)Math.Min(anchor.Bottom, next.Bottom) - next.Top;
                long height = Math.Min((long)anchor.Bottom - anchor.Top, (long)next.Bottom - next.Top);
                if (next.Page != anchor.Page || overlap * 2 < height) break;
                end++;
            }
            if (end - start > 1 && firstSharedRow < 0) firstSharedRow = start;
            order.AddRange(sorted[start..end].OrderBy(i => regions[i].Left));
            start = end;
        }
        // An unlabelled prefix may precede a grid. Never guess a reading order for parallel prose.
        if (firstSharedRow >= 0)
        {
            int label = 0;
            for (int i = 0; i < n; i++)
            {
                var text = regions[order[i]].Raw.Read(raw).TrimStart();
                bool labelled = text.Length >= 2 && text[0] == 'A' + label && ".．、)）".Contains(text[1]);
                if (labelled) label++;
                else if (i >= firstSharedRow || label != 0) return new(original, true);
            }
        }
        return new(order.MoveToImmutable(), false);
    }

    internal static InputPlan Plan(InputRequest request)
    {
        if (request.RawText.Length > 131072)
            return new(null, request.Intent ?? InputIntent.GeneralAssist, request.OutputRequirement, [], "",
                EndReason.InputLimit);
        var input = Capture(request);
        string text = input.VerbatimText;
        var intent = request.Intent ?? (text.TrimStart() switch
        {
            var s when s.StartsWith("翻译", StringComparison.Ordinal) => InputIntent.Translate,
            var s when s.StartsWith("解释", StringComparison.Ordinal) => InputIntent.Explain,
            var s when s.StartsWith("计算", StringComparison.Ordinal) => InputIntent.Calculate,
            _ => InputIntent.GeneralAssist
        });
        InputPlan Stop(EndReason why) => new(input, intent, request.OutputRequirement, [], "", why);
        if (string.IsNullOrWhiteSpace(text) || !Enum.IsDefined(intent)) return Stop(EndReason.InvalidPlan);
        if (request.Truncated) return Stop(EndReason.IncompleteInput);
        var history = request.History.IsDefault ? [] : request.History;
        var roots = request.Requires.IsDefault ? [] : request.Requires;
        if (history.Length > 1024 || roots.Length > 1024 ||
            history.Sum(t => t.Requires.IsDefault ? 0L : t.Requires.Length) > 4096) return Stop(EndReason.InputLimit);
        var indices = new Dictionary<string,int>(StringComparer.Ordinal);
        for (int i = 0; i < history.Length; i++)
            if (string.IsNullOrWhiteSpace(history[i].Id) || !indices.TryAdd(history[i].Id, i))
                return Stop(EndReason.InvalidPlan);

        string suffix = string.IsNullOrWhiteSpace(request.OutputRequirement) ? "" : "\n" + request.OutputRequirement;
        string prefix = request.Intent switch
        {
            InputIntent.Translate => "翻译\n", InputIntent.Explain => "解释\n",
            InputIntent.Calculate => "计算\n", InputIntent.Answer => "回答\n",
            InputIntent.Transform => "转换\n", _ => ""
        };
        long left = Math.Min(request.CharacterLimit, 131072) - (long)text.Length - prefix.Length - suffix.Length;
        if (left < 0) return Stop(EndReason.InputLimit);
        HashSet<int> retained = [];
        // Edges point strictly backwards. Add the entire ancestor closure or none of it.
        EndReason Include(IEnumerable<string> ids, int before)
        {
            HashSet<int> pending = [];
            long size = 0;
            bool Resolve(IEnumerable<string> dependencies, int index)
            {
                foreach (string id in dependencies)
                {
                    if (string.IsNullOrWhiteSpace(id) || !indices.TryGetValue(id, out int i) || i >= index ||
                        string.IsNullOrWhiteSpace(history[i].Text)) return false;
                    if (!retained.Contains(i) && pending.Add(i)) size += history[i].Text.Length + 1L;
                }
                return true;
            }
            if (!Resolve(ids, before)) return EndReason.MissingDependency;
            for (int i = before - 1; i >= 0; i--)
                if (pending.Contains(i) && !history[i].Requires.IsDefaultOrEmpty && !Resolve(history[i].Requires, i))
                    return EndReason.MissingDependency;
            if (size > left) return EndReason.InputLimit;
            left -= size;
            retained.UnionWith(pending);
            return EndReason.Completed;
        }
        var status = Include(roots, history.Length);
        if (status != EndReason.Completed) return Stop(status);
        var seen = retained.Select(i => history[i].Text).ToHashSet(StringComparer.Ordinal);
        var duplicates = new List<int>();
        for (int i = history.Length - 1; i >= 0 && left > 0; i--)
        {
            if (retained.Contains(i)) continue;
            if (seen.Contains(history[i].Text)) duplicates.Add(i);
            else if (Include([history[i].Id], i + 1) == EndReason.Completed) seen.Add(history[i].Text);
        }
        foreach (int i in duplicates)
            if (left > 0 && !retained.Contains(i)) Include([history[i].Id], i + 1);
        var dropped = history.Where((_, i) => !retained.Contains(i)).Select(t => t.Id).ToImmutableArray();
        var turns = retained.Order().Select(i => history[i]).ToArray();
        string prompt = string.Concat(turns.Select(t => t.Text + "\n")) + prefix + text + suffix;
        InputFacet? feature = null;
        bool degraded = false;
        if (request.Features != null)
        {
            try
            {
                feature = request.Features(input);
                if (feature != null && (feature.Spans.IsDefault || feature.Spans.Any(s =>
                    s.Start < 0 || s.Length < 0 || s.End > text.Length))) throw new ArgumentException("Invalid facet");
            }
            catch (Exception error) when (error is not OperationCanceledException and not OutOfMemoryException)
            {
                degraded = true;
                feature = null;
            }
        }
        return new(input, intent, request.OutputRequirement, [.. turns.Select(t => t.Id)], prompt, status, feature, degraded, dropped);
    }
}
