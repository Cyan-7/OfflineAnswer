namespace OfflineAnswer;

// One immutable input and its retrieval evidence. A shadow candidate is diagnostic
// only. It never replaces a model answer or decides whether to retry it.
internal sealed class ExamRequest(AnswerStrategy strategy)
{
    internal AnswerStrategy Strategy { get; } = strategy;
    internal ExamPaper? Paper { get; private set; }
    internal string? Shadow { get; private set; }
    internal string Match { get; private set; } = "none";
    internal string[] References { get; private set; } = [];
    internal ExamRequest ForPart(int i)
    {
        var child = new ExamRequest(Strategy) { Paper = Paper!.Part(i), Match = Match };
        return child;
    }
    internal void Read(string text)
    {
        if (Strategy.ParsePaper) Paper = ExamPaper.Read(text);
    }
    internal void Conflict() => Match = "conflict";
    internal void Notes() => Match = "notes";
    internal readonly record struct ExactEvidence(
        LibraryQuestions.Question Query,
        string Answer,
        bool SameOrder,
        bool VerifiedIndependent);

    internal static bool ValidateExact(ExamPaper? paper, IReadOnlyList<ExactEvidence> found, string[] references)
    {
        if (found.Count == 0 || references.Length != found.Count || references.Any(string.IsNullOrWhiteSpace)) return false;
        if (paper != null && found.Count != paper.Parts.Length) return false;

        foreach (var ev in found)
        {
            if (string.IsNullOrWhiteSpace(ev.Answer) || ev.Query.MissingContext) return false;
            if (ev.Query.Options.Length > 0)
            {
                if (ev.Query.Options.Length < 2 || ev.Query.Options.Any(string.IsNullOrWhiteSpace)) return false;
                if (ev.Query.OrderedContents.Distinct(StringComparer.Ordinal).Count() != ev.Query.Options.Length) return false;
                if (!ev.SameOrder && (!ev.VerifiedIndependent || ev.Query.PositionDependence == LibraryQuestions.OptionPositionDependence.Dependent))
                    return false;
                var values = ev.Answer.Split('\n');
                var letters = ev.Query.Options.Select((option, i) => (option, i))
                    .Where(x => values.Any(value => LibraryQuestions.SameAnswer(value, x.option)))
                    .Select(x => (char)('A' + x.i)).ToArray();
                if (letters.Length == 0 || letters.Length != values.Length ||
                    paper?.Kind == ExamKind.Single && letters.Length != 1) return false;
            }
        }
        return true;
    }

    internal bool Exact(IReadOnlyList<ExactEvidence> found, bool stable, string[] references, ExamPaper? paperOverride = null)
    {
        var paper = Paper;
        var effectivePaper = paper ?? paperOverride;
        // Validate every item BEFORE mutating References, Match, or Shadow.
        if (!ValidateExact(effectivePaper, found, references)) return false;

        References = references.ToArray();
        Match = "exact";
        if (paper == null || paper.HasNumberGap || !stable || !Strategy.ShadowLookup) return true;

        var lines = new List<string>();
        foreach (var ev in found)
        {
            string? candidate = null;
            if (ev.Query.Options.Length > 0)
            {
                if (!ev.VerifiedIndependent || ev.Query.PositionDependence == LibraryQuestions.OptionPositionDependence.Dependent)
                    return true;
                var values = ev.Answer.Split('\n');
                var letters = ev.Query.Options.Select((option, i) => (option, i))
                    .Where(x => values.Any(value => LibraryQuestions.SameAnswer(value, x.option)))
                    .Select(x => (char)('A' + x.i)).ToArray();
                if (letters.Length == 0 || letters.Length != values.Length ||
                    paper.Kind == ExamKind.Single && letters.Length != 1) return true;
                candidate = new string(letters);
            }
            else if (paper.Kind == ExamKind.Judgment)
            {
                candidate = ev.Answer.Trim().TrimEnd('。', '.') switch
                {
                    "正确" or "对" or "√" or "✓" => paper.TrueMark ?? "对",
                    "错误" or "错" or "×" or "✗" => paper.FalseMark ?? "错",
                    _ => null
                };
                if (candidate == null) return true;
            }
            else candidate = ev.Answer;
            lines.Add(found.Count == 1 ? candidate : $"{paper.Numbers[lines.Count]}. {candidate}");
        }
        Shadow = string.Join('\n', lines);
        return true;
    }

    internal int Budget(string model, int context, bool image, int baseline, double tps)
    {
        if (image || context < 2048) return 0;
        int max = LocalInference.ReasoningLimit(context);
        if (Strategy.FixedBudget is int fixedBudget) return Math.Clamp(fixedBudget, 0, max);
        if (!Strategy.DynamicBudget || Paper is not { Parts.Length: > 0 } paper) return baseline;
        bool small = Path.GetFileName(model) == AppSettings.SmallModel;
        if (paper.SharedOptions) return Math.Min(max, small ? 512 : 384);
        var (low, high) = paper.Kind switch
        {
            // ADR-011 3A: Retrieval exact hit NEVER lowers reasoning budget.
            // Unassisted 2B choices regressed in the 0–256 token trial.
            ExamKind.Single or ExamKind.Choice or ExamKind.Multiple when small => (384, 384),
            ExamKind.Judgment or ExamKind.Single or ExamKind.Choice when !paper.Complex => small ? (96, 128) : (64, 96),
            ExamKind.Multiple when !paper.Complex => (96, 160),
            ExamKind.Fill or ExamKind.Short when !paper.Complex => small ? (192, 256) : (128, 192),
            ExamKind.Code or ExamKind.Composite => small ? (512, 768) : (384, 512),
            ExamKind.Unknown when !paper.Complex => (baseline, baseline),
            _ => small ? (256, 512) : (192, 384)
        };
        // Allocate about 12 seconds to a typical objective question. More parts
        // get more headroom, always bounded by the engine's context limit.
        int target = tps > 0 ? (int)Math.Round(tps * 12 / 32) * 32 : low;
        int allowance = Math.Clamp(target, low, high);
        if (paper.Parts.Length > 1) allowance *= Math.Min(paper.Parts.Length, 4);
        return Math.Min(max, allowance);
    }
}
