using System.Collections.Immutable;

namespace OfflineAnswer.Contracts;

internal readonly record struct TextSpan(int Start, int Length)
{
    internal int End => checked(Start + Length);
    internal string Read(string text) => text.Substring(Start, Length);
}

internal readonly record struct SourceRegion(TextSpan Raw, int Page, int Left, int Top, int Right, int Bottom);
internal readonly record struct TextMapping(TextSpan Raw, TextSpan Verbatim, TextSpan Search);
internal enum Completeness { Unknown, Complete, SuspectedIncomplete, Incomplete }
internal enum PositionDependency { Unknown, Independent, Dependent }
internal enum InputIntent { GeneralAssist, Translate, Explain, Calculate, Answer, Transform }
internal sealed record HistoryTurn(string Id, string Text, ImmutableArray<string> Requires);
internal readonly record struct ReadingEdge(int Before, int After);
internal sealed record ReadingOrder(ImmutableArray<int> Indices, bool Ambiguous);
internal sealed record InputFacet(string Kind, ImmutableArray<TextSpan> Spans);
internal delegate InputFacet? FacetExtractor(InputEnvelope input);
internal sealed record InputRequest(string RawText, InputIntent? Intent = null, string? OutputRequirement = null,
    ImmutableArray<HistoryTurn> History = default, ImmutableArray<string> Requires = default,
    int CharacterLimit = 131072, ImmutableArray<SourceRegion> Regions = default,
    string Source = "text", string Extraction = "literal-v1", bool Truncated = false,
    int? ExpectedOptions = null, bool HasCompleteTable = false, ImmutableArray<ReadingEdge> ReadingEdges = default,
    FacetExtractor? Features = null);

internal sealed record InputEnvelope(string SourceRevision, string Extraction, string InputRevision,
    string RawText, string VerbatimText, string SearchText, ImmutableArray<TextMapping> Mappings,
    ImmutableArray<SourceRegion> Regions, ReadingOrder Order)
{
    internal IEnumerable<TextSpan> RawSpans(TextSpan range, bool search = false)
    {
        var text = search ? SearchText : VerbatimText;
        if (range.Start < 0 || range.Length < 0 || range.End > text.Length)
            throw new ArgumentOutOfRangeException(nameof(range));
        foreach (var map in Mappings)
        {
            var output = search ? map.Search : map.Verbatim;
            int start = Math.Max(output.Start, range.Start), end = Math.Min(output.End, range.End);
            if (start >= end) continue;
            // A composed glyph or surrogate pair is indivisible when projecting back to source.
            yield return map.Raw;
        }
    }
}

internal sealed record InputPlan(InputEnvelope? Envelope, InputIntent Intent, string? OutputRequirement,
    ImmutableArray<string> Retained, string Prompt, EndReason Status, InputFacet? Features = null,
    bool ExtensionDegraded = false, ImmutableArray<string> Dropped = default);
