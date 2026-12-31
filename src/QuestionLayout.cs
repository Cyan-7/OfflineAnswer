using System.Collections.Immutable;
using System.Text.RegularExpressions;
using OfflineAnswer.Contracts;
using OfflineAnswer.Core;

namespace OfflineAnswer;

internal sealed record OptionSpan(char Label, TextSpan Marker, TextSpan Body, int Row, int Column);
internal sealed record QuestionLayout(InputEnvelope Input, ImmutableArray<OptionSpan> Options,
    Completeness State, PositionDependency Position)
{
    private static Regex Pattern(string expression) => new(expression,
        RegexOptions.Compiled | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200));

    private static readonly Regex Marker = Pattern(
        @"(?:(?<!\S)|(?<=[？?：:]))(?:[（(](?<label>[A-Ha-h])[）)]|(?<label>[A-Ha-h])(?:[.．](?![a-zA-Z]\.)|[、:：)）]))");
    private static readonly Regex Ending = Pattern(@"(?i)(?:\.{3,}|…+|\[截断\]|（未完）|\[truncated\])\s*$");
    private static readonly Regex Fence = Pattern(@"(?m)^[ \t]*```");
    private static readonly Regex TableReference = Pattern(
        @"(?i)(?:根据|参见|见|如|依据|由)?(?:下表|上表|表格中|表中|下列表格|如下表格)|\b(?:the\s+)?(?:following\s+)?table(?:\s+(?:below|above))?\b");
    private static readonly Regex Separator = Pattern(@"^:?-{3,}:?$");

    internal static bool HasTable(string text)
    {
        string[] lines = text.Split('\n');
        static string[] Cells(string row) => row.Trim().Trim('|').Split('|', StringSplitOptions.TrimEntries);
        for (int i = 1; i + 1 < lines.Length; i++)
        {
            if (!lines[i].Contains('|') || !lines[i].Contains("---")) continue;
            var divider = Cells(lines[i]);
            if (divider.Length < 2 || !divider.All(Separator.IsMatch)) continue;
            var header = Cells(lines[i - 1]);
            var row = Cells(lines[i + 1]);
            if (header.Length == divider.Length && row.Length == divider.Length &&
                header.All(c => c.Length != 0) && row.All(c => c.Length != 0)) return true;
        }
        return false;
    }

    internal static string Context(string text, bool table) => table ? TableReference.Replace(text, " ") : text;

    private static Match[] Markers(string text, out bool suspect)
    {
        var candidates = Marker.Matches(text).Cast<Match>().ToArray();
        suspect = candidates.Any(m => m.Value[0] is >= 'A' and <= 'H' && m.Value[^1] is not (':' or '：'));
        if (candidates.Length == 0) return [];
        // Prefer uppercase labels over parenthesized subclauses in the stem.
        var groups = candidates.GroupBy(m => (Upper: char.IsUpper(m.Groups["label"].Value[0]), Style: m.Value[^1]))
            .OrderByDescending(g => g.Key.Upper);
        foreach (var group in groups)
        {
            var matches = group.ToArray();
            if (matches.Length < 2 || !matches.Any(m => char.ToUpperInvariant(m.Groups["label"].Value[0]) == 'A'))
                continue;
            if ((!group.Key.Upper && group.Key.Style is ')' or '）' || group.Key.Style is ':' or '：') &&
                matches.Any(m => m.Index > 0 && text[m.Index - 1] != '\n')) continue;
            suspect = matches.Length > 8 || candidates.Any(m => m.Index > matches[0].Index &&
                char.IsUpper(m.Groups["label"].Value[0]) && m.Value[^1] != group.Key.Style &&
                m.Value[^1] is not (':' or '：'));
            return matches.Length > 8 ? [] : matches;
        }
        return [];
    }

    internal bool ValidOptions => Options.Length is >= 2 and <= 8 &&
        Options.Select((o,i) => o.Label == 'A' + i && o.Body.Length > 0).All(valid => valid);

    internal static QuestionLayout Read(InputRequest request) => Analyze(InputPipeline.Capture(request), request);

    internal static QuestionLayout Analyze(InputEnvelope input, InputRequest request)
    {
        string text = input.VerbatimText;
        var marks = Markers(text, out bool suspect);
        var options = ImmutableArray.CreateBuilder<OptionSpan>();
        bool incomplete = request.Truncated || request.ExpectedOptions is int count && count != marks.Length;
        int row = 0, previous = 0, line = 0;
        for (int i = 0; i < marks.Length; i++)
        {
            var mark = marks[i];
            for (int j = previous; j < mark.Index; j++)
                if (text[j] == '\n') { row++; line = j + 1; }
            previous = mark.Index;
            char label = char.ToUpperInvariant(mark.Groups["label"].Value[0]);
            int start = mark.Index + mark.Length;
            int end = i + 1 < marks.Length ? marks[i + 1].Index : text.Length;
            while (start < end && char.IsWhiteSpace(text[start])) start++;
            while (end > start && char.IsWhiteSpace(text[end - 1])) end--;
            incomplete |= end == start;
            options.Add(new(label, new(mark.Index, mark.Length), new(start, end - start), row, mark.Index - line));
        }

        string stem = marks.Length == 0 ? text : text[..marks[0].Index];
        bool ambiguous = suspect || input.Order.Ambiguous || string.IsNullOrWhiteSpace(stem);
        if (options.Count > 0 && !input.Order.Ambiguous && !input.Regions.IsEmpty)
        {
            var order = input.Order.Indices.ToArray();
            var ranks = new Dictionary<int,int>();
            foreach (var option in options)
            {
                int offset = input.RawSpans(option.Marker).First().Start;
                int rank = Array.FindIndex(order, index =>
                    input.Regions[index].Raw.Start <= offset && offset < input.Regions[index].Raw.End);
                if (rank < 0) ambiguous = true;
                ranks.Add(option.Marker.Start, rank);
            }
            if (ranks.Values.All(r => r >= 0))
            {
                var sorted = options.OrderBy(o => ranks[o.Marker.Start]).ToArray();
                options.Clear();
                options.AddRange(sorted);
            }
        }
        incomplete |= options.Where((o,i) => o.Label != 'A' + i).Any();
        var bodies = options.Select(o => o.Body.Read(text)).ToArray();
        ambiguous |= bodies.Distinct(StringComparer.Ordinal).Count() != bodies.Length;
        bool table = request.HasCompleteTable || HasTable(text);
        string context = LibraryQuestions.Number.Replace(Context(text,table).TrimStart(), "", 1);
        incomplete |= LibraryQuestions.HasExternalContextReference(context);
        bool unclosed = Fence.Matches(text).Count % 2 != 0;
        var state = incomplete ? Completeness.Incomplete :
            unclosed || Ending.IsMatch(text) ? Completeness.SuspectedIncomplete :
            ambiguous || string.IsNullOrWhiteSpace(text) ? Completeness.Unknown : Completeness.Complete;
        var position = LibraryQuestions.AnalyzePositionDependence(stem, bodies) switch
        {
            LibraryQuestions.OptionPositionDependence.Dependent => PositionDependency.Dependent,
            LibraryQuestions.OptionPositionDependence.Independent => PositionDependency.Independent,
            _ => PositionDependency.Unknown
        };
        return new(input, options.ToImmutable(), state, position);
    }

    internal static DirectEligibility CheckDirect(InputEnvelope input, InputRequest request)
    {
        var layout = Analyze(input, request);
        if (layout.State is Completeness.Incomplete or Completeness.SuspectedIncomplete)
            return DirectEligibility.Incomplete;
        return layout.State == Completeness.Complete && layout.Position == PositionDependency.Independent
            ? DirectEligibility.Eligible : DirectEligibility.Unverified;
    }

    // Preserve original line breaks and coordinates. Only the legacy parser needs synthetic rows.
    internal string ParserText()
    {
        string text = Input.VerbatimText;
        if (!ValidOptions) return text;
        if (!Options.Select(o => o.Marker.Start).SequenceEqual(Options.Select(o => o.Marker.Start).Order()))
        {
            string stem = text[..Options.Min(o => o.Marker.Start)];
            return stem.TrimEnd() + "\n" + string.Join("\n", Options.Select(o =>
                o.Marker.Read(text) + " " + o.Body.Read(text)));
        }
        var result = new System.Text.StringBuilder();
        int start = 0;
        foreach (var option in Options)
        {
            result.Append(text, start, option.Marker.Start - start);
            if (option.Column != 0 && !string.IsNullOrWhiteSpace(text[(option.Marker.Start - option.Column)..option.Marker.Start]))
                result.Append('\n');
            start = option.Marker.Start;
        }
        return result.Append(text, start, text.Length - start).ToString();
    }

    private static readonly Regex Parts = Pattern(
        @"(?<number>\d+(?:\.\d+)?(?:\^[+-]?\d+)?|[⁰¹²³⁴⁵⁶⁷⁸⁹]+)|(?<unit>(?<=\d)[ \t]*[a-zA-Zµμ%°]+)|(?<polarity>不|非|无|否|未|禁止|错误|正确|(?i:\bnot\b|\bnever\b))|(?<space>\s+)|(?<condition>.)");

    private static IEnumerable<string> Compare(string left, string right)
    {
        if (left == right) yield break;
        static ILookup<string,string> Tokens(string text) => Parts.Matches(text).Cast<Match>()
            .Where(m => !m.Groups["space"].Success)
            .ToLookup(m => m.Groups["number"].Success ? "number" : m.Groups["unit"].Success ? "unit" :
                m.Groups["polarity"].Success ? "polarity" : "condition", m => m.Value.Trim());
        var a = Tokens(left);
        var b = Tokens(right);
        bool changed = false;
        foreach (string key in new[]{"number","unit","polarity","condition"})
        {
            if (a[key].SequenceEqual(b[key])) continue;
            changed = true;
            yield return key;
        }
        if (!changed)
            yield return string.Concat(left.Where(c => !char.IsWhiteSpace(c))) ==
                string.Concat(right.Where(c => !char.IsWhiteSpace(c))) ? "whitespace" : "condition";
    }

    internal IEnumerable<string> Differences(QuestionLayout other)
    {
        static string Stem(QuestionLayout layout) => layout.Options.IsEmpty ? layout.Input.VerbatimText :
            layout.Input.VerbatimText[..layout.Options.Min(o => o.Marker.Start)];
        foreach (string difference in Compare(Stem(this), Stem(other))) yield return difference;
        if (State != other.State || Position != other.Position) yield return "dependency";
        if (!Options.Select(o => (o.Label, o.Row, o.Column)).SequenceEqual(
            other.Options.Select(o => (o.Label, o.Row, o.Column))) ||
            !Input.Order.Indices.SequenceEqual(other.Input.Order.Indices) ||
            !Input.Regions.SequenceEqual(other.Input.Regions)) yield return "topology";
        for (int i = 0; i < Math.Min(Options.Length, other.Options.Length); i++)
        {
            string left = Options[i].Body.Read(Input.VerbatimText);
            string right = other.Options[i].Body.Read(other.Input.VerbatimText);
            if (left == right) continue;
            yield return "option-" + Options[i].Label;
            foreach (string difference in Compare(left, right)) yield return difference;
        }
    }
}
