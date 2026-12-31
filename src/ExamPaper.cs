using System.Text.RegularExpressions;

namespace OfflineAnswer;

internal enum ExamKind { Unknown, Choice, Single, Multiple, Judgment, Fill, Short, Calculation, Code, Composite }

// Keep source text unchanged. Only discard a header from the lookup key if its
// ENTIRE contents are recognized metadata. In particular, don't strip shared givens.
internal sealed record ExamPaper(ExamKind Kind, string[] Parts, string[] Numbers,
    string Header, string? TrueMark, string? FalseMark, int[] OptionCounts, bool Complex, bool SimpleHeader)
{
    private static readonly Regex Heading = new(
        @"^\s*(?:[一二三四五六七八九十百]+[、.．]\s*)?[【（(]?(?<type>单项选择题|多项选择题|单选题|多选题|选择题|判断题|是非题|填空题|简答题|问答题|计算题|编程题|程序设计题|综合题|分析题)[】）)]?[ \t]*(?:[（(](?<info>[^()（）]{1,220})[）)])?[ \t]*(?:[:：][ \t]*|\n|(?<=】)|(?=第\s*\d+\s*题|\d+[.、．]))",
        RegexOptions.Compiled);
    private static readonly Regex Marks = new(
        @"(?<truth>正确|错误|对|错)(?:的|者)?\s*(?:请)?(?:打|填|选|写|用|标|记|为)(?:上|写|为)?\s*[“‘""']?(?<mark>[√✓✔×✗✘TFtf01ABXx对错])[”’""']?",
        RegexOptions.Compiled);
    private static readonly Regex Score = new(
        @"(?:本大题|本题|本部分|总计|合计|共计|一共|共|每小题|每题|满分|总分|各|每道题|小题|[0-9一二三四五六七八九十百零两]+(?:\.\d+)?\s*(?:分|道题|小题|题)|[\s,，。；;、:：])", RegexOptions.Compiled);
    private static readonly Regex OptionLine = new(
        @"(?m)^[ \t]*(?:[-*•][ \t]*)?(?:[（(]([A-Ha-h])[）)]|([A-Ha-h])(?:[.．、)）:：]|[ \t]+))", RegexOptions.Compiled);
    private static readonly Regex Heavy = new(
        @"计算(?!机)|推导|求解|证明|公式|下列程序|运行结果|时间复杂度|调度算法|求出|求下列|画出|[0-9]\s*[-+*/×÷^]\s*[0-9]|cwnd|RTT|子网掩码", RegexOptions.Compiled);

    internal static ExamPaper Read(string input)
    {
        string raw = input.ReplaceLineEndings("\n").Trim();
        var first = LibraryQuestions.Number.Match(raw);
        var title = Heading.Match(raw);
        bool afterNumber = false;
        if (!title.Success && first.Success)
        {
            title = Heading.Match(raw[first.Length..]);
            afterNumber = title.Success;
        }
        string type = title.Groups["type"].Value;
        var kind = type switch
        {
            "单选题" or "单项选择题" => ExamKind.Single,
            "多选题" or "多项选择题" => ExamKind.Multiple,
            "选择题" => ExamKind.Choice,
            "判断题" or "是非题" => ExamKind.Judgment,
            "填空题" => ExamKind.Fill,
            "简答题" or "问答题" => ExamKind.Short,
            "计算题" => ExamKind.Calculation,
            "编程题" or "程序设计题" => ExamKind.Code,
            "综合题" or "分析题" => ExamKind.Composite,
            _ => ExamKind.Unknown
        };
        string? yes = null, no = null;
        string info = title.Groups["info"].Value;
        var symbols = Marks.Matches(info);
        if (kind == ExamKind.Judgment && symbols.Count == 2)
        {
            foreach (Match m in symbols)
            {
                if (m.Groups["truth"].Value is "正确" or "对") yes = m.Groups["mark"].Value;
                else no = m.Groups["mark"].Value;
            }
            if (yes == no || no == null || yes == null) yes = no = null;
        }
        string metadata = yes == null ? info : Marks.Replace(info, "");
        bool safe = title.Success && Score.Replace(metadata, "").Length == 0;
        string query = safe ? (afterNumber ? first.Value : "") +
            raw[((afterNumber ? first.Length : 0) + title.Length)..].Trim() : raw;
        if (query.Length == 0) query = raw;
        var parts = LibraryQuestions.SplitQuery(query, kind == ExamKind.Judgment);
        // A numbered problem may have several parenthesized subquestions sharing
        // one set of choices. Never treat the subquestions as independent items.
        bool nested = parts.Length > 1 && CountOptions(query) >= 2 &&
            parts.Take(parts.Length - 1).All(p => CountOptions(p) == 0) &&
            parts.Skip(1).All(p => Regex.IsMatch(p, @"^[（(]\d{1,3}[）)]"));
        if (nested) parts = [query];
        // When sections are mixed, do not propagate one section's rules to all of them.
        if (parts.Length > 1 && parts.Skip(1).Any(p => Heading.IsMatch(LibraryQuestions.Number.Replace(p, "", 1))))
            return new(ExamKind.Unknown, [], [], "", null, null, [], true, false);
        string[] ids = parts.Select(p => LibraryQuestions.Number.Match(p).Groups["id"].Value.Replace(" ", "")).ToArray();
        int[] counts = parts.Select(CountOptions).ToArray();
        bool complex = nested || Heavy.IsMatch(query) || query.Length > 450;
        if (kind == ExamKind.Unknown)
        {
            if (counts.Length > 0 && counts.All(n => n >= 2))
                kind = query.Contains("多选") || query.Contains("哪些") ? ExamKind.Multiple : ExamKind.Choice;
            else if (Regex.IsMatch(query, @"编写.{0,20}(程序|代码|函数)|实现.{0,10}算法|编程实现")) kind = ExamKind.Code;
            else if (complex && Heavy.IsMatch(query)) kind = ExamKind.Calculation;
            else if (Regex.IsMatch(query, @"简述|简要说明|请简答|简要回答")) kind = ExamKind.Short;
            else if (Regex.IsMatch(query, @"判断正误|是否正确[？?]|判断下列.*对错")) kind = ExamKind.Judgment;
            else if (Regex.IsMatch(query, @"_{3,}")) kind = ExamKind.Fill;
        }
        return new(kind, parts, ids, title.Value.Trim(), yes, no, counts, complex, safe);
    }

    internal bool SharedOptions => Parts.Length == 1 && OptionCounts[0] > 1 &&
        Regex.IsMatch(Parts[0], @"\n\s*[（(]\d{1,3}[）)]");
    public int? DeclaredCount => int.TryParse(Regex.Match(Header, @"(?:共|合计)\s*(\d+)\s*(?:道|小)?题").Groups[1].Value, out int count) ? count : null;
    public string? PointsPerQuestion => Regex.Match(Header, @"每(?:小|道)?题\s*(\d+(?:\.\d+)?)\s*分") is { Success: true } m ? m.Groups[1].Value : null;
    public string? TotalPoints => Regex.Match(Header, @"(?:共|满分|总分|合计|本题)\s*(\d+(?:\.\d+)?)\s*分") is { Success: true } m ? m.Groups[1].Value : null;

    internal bool HasNumberGap => Numbers.Zip(Numbers.Skip(1)).Any(pair =>
        int.TryParse(pair.First, out int a) && int.TryParse(pair.Second, out int b) && b != a + 1);

    internal bool Independent => !HasNumberGap && Parts.Length > 1 && (Header.Length == 0 || SimpleHeader) &&
        (Kind == ExamKind.Judgment || Kind is ExamKind.Choice or ExamKind.Single or ExamKind.Multiple && OptionCounts.All(n => n >= 2)) &&
        Parts.All(p => !Regex.IsMatch(p, @"上述|上题|前一题|共用|以下材料|根据材料|下图|如下图|根据下表|如图|材料题|根据第\s*\d+\s*题|上文|前文|第?\d+[~～至—-]\d+题|[共同]一材料|上一问|上一个问题|如上|据此|接上题"));

    internal ExamPaper Part(int i) => this with
    {
        Parts = [Parts[i]], Numbers = [Numbers[i]], OptionCounts = [OptionCounts[i]]
    };

    private static int CountOptions(string part)
    {
        if (part.Length <= 131072)
        {
            var layout = QuestionLayout.Read(new(part));
            if (layout.Options.Length >= 2)
                return layout.ValidOptions ? layout.Options.Length : 0;
        }
        var matches = OptionLine.Matches(part);
        if (matches.Count is < 2 or > 8) return 0;
        for (int i = 0; i < matches.Count; i++)
            if (char.ToUpperInvariant((matches[i].Groups[1].Value + matches[i].Groups[2].Value)[0]) != 'A' + i) return 0;
        return matches.Count;
    }

    internal string Instruction()
    {
        if (Parts.Length == 0 || Kind == ExamKind.Unknown || SharedOptions || (Header.Length > 0 && !SimpleHeader) ||
            Parts.Any(p => Regex.IsMatch(p, @"说明理由|解释原因|给出理由|改正|写出原因|原样输出|给出解析|需解释"))) return "";
        string rule = Kind switch
        {
            ExamKind.Single => "每题只输出一个正确选项的大写字母。",
            ExamKind.Multiple => "逐项核对，输出所有正确选项大写字母，按原顺序连写。",
            ExamKind.Choice => "核对原选项顺序及否定词，只输出正确选项字母。",
            ExamKind.Judgment when TrueMark != null => $"判断正误。正确只输出“{TrueMark}”，错误只输出“{FalseMark}”。",
            ExamKind.Judgment => "按原题指定符号判断正误，未指定时回答对或错。",
            ExamKind.Fill => "按空位顺序填写答案，保留单位。",
            ExamKind.Short => "按要求列出关键得分点，避免无关扩展。",
            ExamKind.Calculation => "核对已知条件和单位，按小问依次列出必要算式和最终结果。",
            ExamKind.Code => "按指定语言给出完整可运行的代码，遵循输入输出约定。",
            _ => "按原题各小问顺序回答，逐项检查是否遗漏。"
        };
        if (Parts.Length > 1) rule += $"只答实际提供的{Parts.Length}题，按原题号{string.Join("、", Numbers)}逐题分行。";
        else if (Kind is ExamKind.Choice or ExamKind.Single or ExamKind.Multiple or ExamKind.Judgment)
            rule += "仅答当前这一题，不带题号。";
        return rule;
    }
}
