using System.Text;
using System.Text.RegularExpressions;

namespace OfflineAnswer;

// A question is an atomic unit. Never recover its answer from an overlapping text chunk.
internal static class LibraryQuestions
{
    internal sealed record Question(string Stem, string[] Options, string? Answer, bool TeacherAnswer = false)
    {
        internal string[] Contents { get; } = Options.Select(Canonical).Order(StringComparer.Ordinal).ToArray();
    }

    internal static readonly Regex Number = new(
        @"^(?:#{1,3}[ \t]+)?(?:(?<id>[0-9](?:[ \t]*[0-9]){0,3})[ \t]*(?:[.．](?![0-9])|[、)）])|[（(](?<id>[0-9]{1,4})[）)]|第[ \t]*(?<id>[0-9]{1,4})[ \t]*题(?:[ \t]*[:：、.]|(?=[ \t]|$))|【(?<id>[0-9]{1,4})】)[ \t]*",
        RegexOptions.Compiled);
    private static readonly Regex Heading = new(@"^#{1,3}\s+", RegexOptions.Compiled);
    private static readonly Regex Option = new(
        @"^(?:[-*•]\s*)?(?:[（(]([A-Ha-h])[）)]|([A-Ha-h])(?:\s*[.．、)）:：]|\s+))\s*(.+)$", RegexOptions.Compiled);
    private static readonly Regex Slot = new(
        @"[（(]\s*(?<key>[A-H](?:[\s,，、]*[A-H]){0,7})?\s*[）)]|_{2,}", RegexOptions.Compiled);
    private static readonly Regex AnswerLine = new(
        @"^(?:>\s*)?(?:\*\*)?(?:(?<teacher>教师答案)|参考答案|正确答案|答案|答)(?:\*\*)?\s*[:：]\s*(?:\*\*)?\s*(?<value>.*)$", RegexOptions.Compiled);
    private static readonly Regex ChoiceKey = new(@"^[（(]?([A-H](?:[\s,，、]*[A-H]){0,7})[）)]?[。.]?$", RegexOptions.Compiled);
    private static readonly Regex Explanation = new(@"^(?:>\s*)?(?:\*\*)?(?:解析|解答|详解)(?:\*\*)?\s*[:：]", RegexOptions.Compiled);
    private static readonly Regex MultiSpace = new(@"\s+", RegexOptions.Compiled);
    private static readonly Regex ChineseSpace = new(@"(?<=[一-鿿，。？！、,?:;]) | (?=[一-鿿，。？！、,?:;])", RegexOptions.Compiled);
    private static readonly Regex UnitSpace = new(@"(?<=[0-9]) (?=(?:MSS|RTT)(?![A-Za-z0-9_]))", RegexOptions.Compiled);

    // Preserve case, decimal points, exponents, signs, blank position and number order.
    // FormKC would collapse e.g. 2² into 22. Only fold full-width ASCII punctuation.
    private static string Canonical(string text)
    {
        var value = new StringBuilder(text.Length);
        foreach (char c in text.Trim().Normalize(NormalizationForm.FormC))
            value.Append(c is >= '！' and <= '～' ? (char)(c - 0xfee0) : c);
        string s = ChineseSpace.Replace(MultiSpace.Replace(value.ToString(), " "), "");
        // Closed list of visual OCR confusions. Never fuzzy-match numbers, operators or negation.
        return s.Replace("亻牛", "件").Replace("亻乍", "作").Replace("亻立", "位")
            .Replace("亻可", "何").Replace("扌巴", "把").Replace("阝艮", "限")
            .Replace("氵去", "法").Replace("冫中", "冲").Replace("提咼", "提高")
            .Replace("尽决", "尽快").Replace("箅法", "算法").Replace("计箅机", "计算机")
            .Replace("决定得。", "决定的。");
    }

    internal static bool LooksLikeQuiz(string text) =>
        text.Contains("选题", StringComparison.Ordinal) || Slot.IsMatch(text) ||
        text.Split('\n').Any(line => Option.IsMatch(line.Trim()) || AnswerLine.IsMatch(line.Trim()));

    // Split before BM25 chunking. On Markdown papers, keep numbered steps within a
    // section together. Plain-text question numbers are boundaries in their own right.
    internal static IEnumerable<(string Text, bool Quiz)> Sections(string text)
    {
        string[] lines = text.Split('\n');
        bool headings = lines.Any(l => Heading.IsMatch(l.TrimStart()) && Number.IsMatch(l.TrimStart()));
        int start = 0;
        for (int i = 1; i <= lines.Length; i++)
        {
            if (i < lines.Length)
            {
                string line = lines[i].TrimStart();
                if (!Heading.IsMatch(line) && (headings || !Number.IsMatch(line))) continue;
            }
            string block = string.Join('\n', lines, start, i - start).Trim();
            if (block.Length > 0) yield return (block, LooksLikeQuiz(block));
            start = i;
        }
    }

    internal static string[] SplitQuery(string query, bool separateStatements = false)
    {
        var lines = query.ReplaceLineEndings("\n").Trim().Split('\n');
        var starts = new List<int>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < lines.Length; i++)
        {
            var match = Number.Match(lines[i].Trim());
            if (!match.Success) continue;
            if (!ids.Add(MultiSpace.Replace(match.Groups["id"].Value, ""))) return [];
            starts.Add(i);
        }
        if (starts.Count <= 1 || (!separateStatements && !LooksLikeQuiz(query))) return [query];
        if (starts[0] != 0 || starts.Count > 12) return [];
        starts.Add(lines.Length);
        return starts.SkipLast(1).Select((start, i) =>
            string.Join('\n', lines, start, starts[i + 1] - start).Trim()).ToArray();
    }

    internal static Question? Parse(string text, bool document, string? bankKey = null)
    {
        string[] lines = text.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length == 0) return null;
        var stem = new List<string>();
        var options = new List<string>();
        string? key = bankKey;
        string? written = null;
        bool teacherAnswer = false;
        bool explanation = false;
        for (int i = 0; i < lines.Length; i++)
        {
            string line = lines[i];
            if (i == 0)
            {
                line = Heading.Replace(Number.Replace(line, "", 1), "");
                if (Regex.IsMatch(line, @"^[（(]\s*\d+\s*分[）)]$")) continue;
            }
            if (line == "- 选项：") continue;
            var answer = AnswerLine.Match(line);
            if (answer.Success)
            {
                if (!document) return null;
                string content = answer.Groups["value"].Value.Trim();
                if (options.Count == 0)
                {
                    // Only a self-contained, explicitly marked line opts into verbatim delivery.
                    teacherAnswer = answer.Groups["teacher"].Success && i == lines.Length - 1;
                    written = (content + "\n" + string.Join('\n', lines.Skip(i + 1))).Trim();
                    if (written.Length == 0 || LooksLikeQuiz(written) || ChoiceKey.IsMatch(written) ||
                        Regex.IsMatch(written, @"^(?:选|选择|应选)?[A-H]{1,8}(?:[。．、.，,\s]|$)")) return null;
                    break;
                }
                var letters = ChoiceKey.Match(content);
                if (!letters.Success || key != null) return null;
                key = letters.Groups[1].Value;
                continue;
            }
            if (document && Explanation.IsMatch(line)) explanation = true;
            var opt = Option.Match(line);
            if (opt.Success)
            {
                char label = char.ToUpperInvariant((opt.Groups[1].Value + opt.Groups[2].Value)[0]);
                if (explanation || label != 'A' + options.Count) return null;
                options.Add(opt.Groups[3].Value.Trim());
            }
            else if (explanation) continue;
            else if (options.Count == 0) stem.Add(line);
            else if (document || Number.IsMatch(line) || Heading.IsMatch(line)) return null;
            else options[^1] += " " + line; // wrapped OCR line, verified in full below
        }

        string raw = string.Join('\n', stem);
        if (options.Count == 0)
        {
            if ((document && written == null) || LooksLikeQuiz(raw)) return null;
            // Markdown hard breaks in copied prose. Keep literal backslashes in
            // paths, code, standalone equations and ordinary single line breaks.
            if (stem.Count >= 3 && (raw.Contains('？') || raw.Contains('?')) &&
                !raw.Contains('\u0060') && !raw.Contains("://") && !raw.Contains(":\\") &&
                raw.Count(c => c == '\\') == stem.Count - 1 &&
                stem.SkipLast(1).All(line => line.EndsWith('\\')))
                raw = raw.Replace("\\\n", "\n");
            string name = UnitSpace.Replace(Canonical(raw), "");
            return name.Length < (document ? 8 : 1) ? null : new(name, [], written, teacherAnswer);
        }
        if (options.Count < 2 || options.Any(string.IsNullOrWhiteSpace)) return null;
        string[] contents = options.Select(Canonical).ToArray();
        if (contents.Distinct(StringComparer.Ordinal).Count() != contents.Length) return null;

        // A blank is significant. Never erase an arbitrary parenthesized variable from the query.
        var slots = Slot.Matches(raw);
        if (slots.Count > 1 && slots.Any(slot => slot.Groups["key"].Success)) return null;
        if (slots.Count == 1)
        {
            var slot = slots[0];
            string inline = slot.Groups["key"].Value;
            if (inline.Length > 0 && document && key == null) key = inline;
            else if (inline.Length > 0) return null;
            raw = raw.Remove(slot.Index, slot.Length).Insert(slot.Index, "（）");
        }
        string normalized = Canonical(raw);
        if (normalized.Length < 6) return null;
        if (key == null) return document ? null : new(normalized, options.ToArray(), null);
        if (!ChoiceKey.IsMatch(key)) return null;
        var indices = key.Where(c => c is >= 'A' and <= 'H').Select(c => c - 'A').ToArray();
        if (indices.Length == 0 || indices.Distinct().Count() != indices.Length || indices.Any(i => i >= options.Count)) return null;
        if (options.Any(o => Regex.IsMatch(o, @"(?:选项|上述|以上)?[A-H](?:[、和与及或,，][A-H])+(?:均|都|项|正确|错误)|[A-H]项(?:正确|错误)")))
            return null; // a reference to other labels has no stable meaning after shuffling
        string result = string.Join('\n', indices.OrderBy(i => contents[i], StringComparer.Ordinal).Select(i => options[i]));
        return new(normalized, options.ToArray(), result);
    }

    internal static bool SameAnswer(string a, string b) =>
        a.Split('\n').Select(Canonical).SequenceEqual(b.Split('\n').Select(Canonical));

    internal static string Format(Question question, string answer, int budget)
    {
        string prefix = question.Options.Length > 0 ? "参考答案内容：" : "参考要点：";
        string full = prefix + answer;
        if (LocalModel.EstimateTokens(full) <= budget) return full;
        if (question.Options.Length > 0) return "";
        // A long final explanation can hide the very step the question asks for.
        // Keep the complete derivation through the last assignment only when
        // the explanation explicitly confirms the same result at the end.
        int lastLine = answer.LastIndexOf('\n');
        if (lastLine >= 0 && !answer.Contains('|') && !answer.Contains('\u0060'))
        {
            string line = answer[(lastLine + 1)..];
            var step = Regex.Match(line, @"^[^（(]{1,120}?[=＝]\s*(?<value>[+-]?\d+(?:\.\d+)?)\s*(?=[（(])");
            if (step.Success)
            {
                var conclusion = Regex.Match(line, @"(?:最终)?答案(?:为|是|[：:])\s*(?<value>[+-]?\d+(?:\.\d+)?)[。.]?$");
                if (conclusion.Success && step.Groups["value"].Value == conclusion.Groups["value"].Value)
                {
                    string compact = prefix + answer[..(lastLine + 1)] + step.Value.TrimEnd();
                    if (LocalModel.EstimateTokens(compact) <= budget) return compact;
                }
            }
        }
        // Never cut off a fact, a list heading, an equation or a table mid-way.
        var points = answer.Split('\n').Where(line => line.EndsWith('。') || line.EndsWith('；'))
            .Where(line => !line.Contains('|') && !line.Contains('\u0060')).ToArray();
        var result = new List<string>();
        foreach (string point in points)
        {
            if (LocalModel.EstimateTokens(prefix + string.Join('\n', result.Append(point))) > budget) break;
            result.Add(point);
        }
        return result.Count == 0 ? "" : prefix + string.Join('\n', result);
    }
}
