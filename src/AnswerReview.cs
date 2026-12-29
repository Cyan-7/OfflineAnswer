using System.Text.RegularExpressions;

namespace OfflineAnswer;

// A format check is not a correctness score. Only normalize entire, unambiguous
// responses. Never pick a letter out of prose or infer a missing answer.
internal readonly record struct AnswerReview(string Text, string? Issue = null)
{
    private const string Retry = "请重新逐题核对，只回答实际给出的题目。逐行按原题号及规定符号输出，答案必须在题目选项范围内。";
    internal string Correction => Issue == "missing_part" ? "请逐项核查小问编号，补齐所有小问的结果和必要过程。"
        : Issue == "arithmetic" ? "请重新核对题中数值、单位和每一步算术，给出一致的计算结果。" : Retry;

    internal static AnswerReview Inspect(ExamPaper? paper, string raw)
    {
        if (paper == null || paper.Parts.Length == 0 || paper.Header.Length > 0 && !paper.SimpleHeader) return new(raw);
        if (paper.Kind is ExamKind.Calculation or ExamKind.Composite)
        {
            if (paper.Parts.Length == 1)
            {
                string[] Labels(string text) => Regex.Matches(text, @"(?m)^[ \t]*[（(](\d{1,2})[）)]")
                    .Select(m => m.Groups[1].Value).Distinct().ToArray();
                string[] ask = Labels(paper.Parts[0]), answered = Labels(raw);
                if (ask.Length > 1 && answered.Length > 0 && ask.Except(answered).Any()) return new(raw, "missing_part");
                if (!Regex.IsMatch(paper.Parts[0], @"进制|取模|模运算|补码|溢出|浮点|舍入|近似"))
                {
                    foreach (Match m in Regex.Matches(raw, @"(?m)^[ \t]*(\d{1,8})[ \t]*([+×*\-])[ \t]*(\d{1,8})[ \t]*=[ \t]*(-?\d{1,16})[ \t]*[。]?\r?$"))
                    {
                        if (!long.TryParse(m.Groups[1].Value, out long x) || !long.TryParse(m.Groups[3].Value, out long y) ||
                            !long.TryParse(m.Groups[4].Value, out long z)) continue;
                        if ((m.Groups[2].Value switch { "+" => x + y, "-" => x - y, _ => x * y }) != z)
                            return new(raw, "arithmetic");
                    }
                }
            }
            return new(raw);
        }
        bool judgment = paper.Kind == ExamKind.Judgment;
        if (!judgment && (paper.Kind is not (ExamKind.Choice or ExamKind.Single or ExamKind.Multiple) ||
            paper.OptionCounts.Any(n => n < 2))) return new(raw);
        if (paper.Parts.Any(p => Regex.IsMatch(p, @"说明理由|解释原因|给出理由|改正|写出原因|原样输出|给出解析|需解释"))) return new(raw);
        string[] lines = raw.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (lines.Length != paper.Parts.Length) return new(raw, "line_count");
        var results = new List<string>();
        for (int i = 0; i < lines.Length; i++)
        {
            string value = lines[i];
            var number = LibraryQuestions.Number.Match(value);
            if (number.Success)
            {
                if (paper.Numbers[i] != "" && number.Groups["id"].Value.Replace(" ", "") != paper.Numbers[i])
                    return new(raw, "wrong_number");
                value = value[number.Length..].Trim();
            }
            value = Regex.Replace(value, @"^(?:答案|答)\s*[:：]\s*", "").TrimEnd('。').Trim('*').Trim();
            if (judgment)
            {
                if (value is "正确" or "对") value = paper.TrueMark ?? value;
                else if (value is "错误" or "错") value = paper.FalseMark ?? value;
                else if (value != paper.TrueMark && value != paper.FalseMark)
                {
                    if (value is "√" or "✓" or "✔") value = paper.TrueMark ?? value;
                    else if (value is "×" or "✗" or "✘") value = paper.FalseMark ?? value;
                    else if (paper.TrueMark != null) return new(raw, "judgment_format");
                    else return new(raw);
                }
            }
            else
            {
                if (!Regex.IsMatch(value, @"^[A-Za-z](?:[、,， \t]*[A-Za-z]){0,7}$")) return new(raw, "choice_format");
                value = Regex.Replace(value, @"[、,， \t]", "").ToUpperInvariant();
                if (value.Any(c => c - 'A' >= paper.OptionCounts[i]) || value.Distinct().Count() != value.Length)
                    return new(raw, "option_range");
                if (paper.Kind == ExamKind.Single && value.Length != 1) return new(raw, "single_count");
            }
            results.Add(lines.Length == 1 ? value : $"{paper.Numbers[i]}. {value}");
        }
        return new(string.Join('\n', results));
    }
}
