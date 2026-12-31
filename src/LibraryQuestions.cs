using System.Text;
using System.Text.RegularExpressions;

namespace OfflineAnswer;

// A question is an atomic unit. Never recover its answer from an overlapping text chunk.
internal static class LibraryQuestions
{
    internal enum OptionPositionDependence
    {
        Independent,
        Dependent,
        Unknown
    }

    internal readonly record struct PositionDependenceResult(OptionPositionDependence Dependence, string Reason);

    internal sealed record Question(
        string Stem,
        string[] Options,
        string? Answer,
        bool TeacherLabel = false,
        OptionPositionDependence PositionDependence = OptionPositionDependence.Unknown,
        string PositionDependenceReason = "unverified",
        bool MissingContext = false)
    {
        internal QuestionLayout? Layout { get; init; }
        internal string[] OrderedContents { get; } = Options.Select(Canonical).ToArray();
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

    // =========================================================================
    // M1 safety guard (S1-013, ADR-011 1A); satisfies B04-L11 / B04-22 / B05-L13.
    // Raw documents carry no verifiable proof of option independence.
    // Therefore, choice questions are classified strictly as:
    //   - Dependent: structural disqualifiers, cross-option label references,
    //                or explicit positional/aggregate anchors.
    //   - Unknown:   everything else (including missing external context).
    // Raw prose NEVER returns Independent, and no heuristic synonym wordlist is
    // used to guess order-neutrality. Shuffled set-remapping requires an
    // explicit IOptionIndependenceOracle certification (DenyRawShuffleOracle in
    // production). Formal recovery is owned by S1-006 / S1-008.
    // =========================================================================

    private static readonly Regex LabelRefStem = new(
        @"(?:选项\s*[A-H]|[A-H]\s*项|(?i:\b(?:option|choice)s?\s+[A-H]\b))",
        RegexOptions.Compiled);

    private static readonly Regex LabelRefOption = new(
        @"(?:选项|上述|以上|仅选|只选|除选项)\s*[A-H]" +
        @"|[A-H]\s*项" +
        @"|除\s*[A-H]\s*(?:项|选项)?(?:外|以外|之外)" +
        @"|与\s*[A-H]\s*(?:项|选项)?(?:相同|相反)" +
        @"|^(?:仅|只有|同|选)\s*[A-H](?:\s*项)?[。.]?$" +
        @"|(?i:\b(?:option|choice)s?\s+[A-H]\b)" +
        @"|[①-⑧Ⅰ-Ⅷ]\s*[、和与及或,，/＆&]\s*[①-⑧Ⅰ-Ⅷ]" +
        @"|^(?:仅|只有)\s*[①-⑧Ⅰ-Ⅷ][。.]?$",
        RegexOptions.Compiled);

    private static readonly Regex LabelComboOption = new(
        @"^(?:(?:仅|只有|选项|上述|以上|选|同时选|(?i:both|either|neither|only))\s*)?" +
        @"(?<list>[A-H](?:\s*(?:[、和与及或,，/＆&]|(?i:and|or))\s*[A-H])+)" +
        @"(?:\s*(?:两项|三项|四项|项|选项|(?i:(?:are|is)\s+(?:correct|true|false|wrong|incorrect))))?[。.]?$",
        RegexOptions.Compiled);

    private static readonly Regex ExplicitPositionalOption = new(
        @"(?:以上|上述|前述|其余|前者|后者" +
        @"|(?:前|后|上|下|首|尾|最前|最后|相邻)[一二两三四五六七八\d]?(?:个)?(?:项|选项)" +
        @"|第[一二三四五六七八1-8](?:个)?(?:项|选项)" +
        @"|(?i:\b(?:all|none|both|neither|either)\s+of\s+the\s+(?:above|following|preceding|below|options|choices)\b))",
        RegexOptions.Compiled);

    private static readonly Regex ExplicitAggregateOption = new(
        @"^(?:全部|全|均|都|皆|两者|三者|无一|无)(?:是|非|对|错|正确|错误|成立|不成立|不对|不是|都是|都不是|可|正确选项|正确答案)[。.]?$",
        RegexOptions.Compiled);

    private static readonly Regex ExplicitPositionalStem = new(
        @"(?:前|后|头|尾|首|末|相邻|连续|紧邻)[一二两三四五六七八\d]?(?:个)?(?:选项|项)" +
        @"|第[一二三四五六七八1-8](?:个)?(?:选项|项)" +
        @"|(?:选项|上述|以下)(?:的)?(?:先后|排列|展示|原有)?顺序" +
        @"|(?i:\b(?:first|second|third|fourth|last|previous|next|preceding|following)\s+(?:two|three|option|options|item|items|choice|choices)\b)",
        RegexOptions.Compiled);

    private static readonly Regex ExternalContextRef = new(
        // Chinese spatial/anaphoric figure & table cues (guard CS compound nouns like 路由表 / 哈希表 / 无向图)
        @"(?:如|下|上|左|右|附|原|见|据|看)图|(?<!理)由图|(?:如|下|上|左|右|附|原|见|据|看)表|(?<!路|理)由表" +
        @"|(?<!无向|有向|连通|简单|完全|二分|加权|平面|带权|树和|子|补|原(?<=原))图中|图所示|图示" +
        @"|(?<!路由|哈希|顺序|页|链|符号|状态|邻接|真值|索引|查找|散列|数据|分节|段|转置|对照|列)表中|表所示|表格中|表格所示" +
        // Chinese numbered/lettered/labeled visual & tabular artifacts (e.g. 图A, 图1, 图甲, 图(a), 表1, 表格2; guard graph theory 无向图G / 图G=)
        @"|(?<!无向|有向|连通|简单|完全|二分|加权|平面|带权|子|补)(?:图|表|表格|图表|示意图|流程图|电路图|波形图|曲线图|统计图|地图|图片|插图|照片)\s*(?:[A-Za-z](?![A-Za-z=])|[甲乙丙丁戊己庚辛一二三四五六七八九十0-9①-⑧Ⅰ-Ⅷ]|[（(]\s*[A-Za-z0-9甲乙丙丁一二三四五六七八]\s*[）)])" +
        // Chinese verb/ordinal/deictic visual, tabular, material, passage, and previous-question references
        @"|(?:根据|依据|按照|结合|参照|参考|阅读|观察|分析)\s*(?:上述|以下|下列|下面|上面|左侧|右侧|前面|后面|所给|给出(?:的)?|提供(?:的)?|本|该|此|第[一二三四五六七八九十0-9]+(?:个|张|幅|份|段|则|篇)?)?\s*(?:图|图表|图示|图片|插图|照片|示意图|流程图|电路图|波形图|曲线图|统计图|地图|表|表格|数据表|统计表|材料|资料|短文|文章|文本|片段|案例|情景|对话)" +
        @"|(?:材料|资料|短文|片段|案例|文本)\s*(?:[一二三四五六七八九十0-9①-⑧Ⅰ-Ⅷ甲乙丙丁A-Za-z]|[（(]\s*[一二三四五六七八九十0-9甲乙丙丁A-Za-z]\s*[）)])" +
        @"|第[一二三四五六七八九十0-9]+(?:个|张|幅|份|段|则|篇)?(?:图|图表|图片|表|表格|材料|资料|短文|片段|案例|题)" +
        @"|(?:以下|上述|下列|如下|前面|后面|所给|给出(?:的)?)(?:材料|资料|表格|图表|短文|案例|数据)|材料中|资料中|上题|上一题|前题|上文|前文" +
        // English visual/tabular abbreviations with dot (Fig. 1, Figs. 1-2, Tab. 1, Tbl. 2)
        @"|(?i:\b(?:figs?\.|tabs?\.|tbls?\.)(?:\s*(?:[0-9]+(?:\.[0-9]+)?|[A-Za-z]\b|[IVX]+\b|\([a-z0-9]\)|below|above|shown|given))?)" +
        // English definite external visual/tabular/material nouns (the table/chart/plot/passage/excerpt/figure/previous question; does NOT match "the hash table" or "a routing table")
        @"|(?i:\bthe\s+(?:(?:first|second|third|fourth|next|previous|following|above|below|given|attached|accompanying|left|right)\s+)?(?:fig(?:ure)?s?|diagrams?|images?|pictures?|photos?|illustrations?|screenshots?|schematics?|waveforms?|tables?|charts?|plots?|passages?|excerpts?|materials?|transcripts?|previous\s+question|above\s+(?:text|passage|question|problem|table|chart|graph|data))\b)" +
        // English numbered/labeled visual/tabular/material artifacts (Figure A, Table 1, Table II, Passage 1)
        @"|(?i:\b(?:fig(?:ure)?s?|diagrams?|images?|pictures?|photos?|illustrations?|charts?|graphs?|plots?|circuits?|schematics?|tables?|waveforms?|screenshots?|passages?|excerpts?|materials?)\s+(?:[0-9]+(?:\.[0-9]+)?|[IVX]+\b|[A-F]\b|\([a-z0-9]\)))" +
        // English positional/ordinal/deictic visual/tabular/material cues
        @"|(?i:\b(?:below|above|following|attached|given|accompanying|first|second|third)\s+(?:fig(?:ure)?s?|diagrams?|images?|pictures?|photos?|illustrations?|charts?|graphs?|plots?|circuits?|schematics?|tables?|waveforms?|screenshots?|passages?|excerpts?|materials?)\b)" +
        @"|(?i:\b(?:fig(?:ure)?s?|diagrams?|images?|pictures?|photos?|illustrations?|charts?|graphs?|plots?|circuits?|schematics?|tables?|waveforms?|screenshots?|passages?|excerpts?|materials?)\s+(?:below|above|shown|given|attached|illustrated|depicted|on\s+the\s+(?:left|right))\b)" +
        // English prepositional/verb-linked external references (restoring standalone "in" & covering "in the table/passage/excerpt/previous question")
        @"|(?i:\b(?:see|shown\s+in|illustrated\s+in|depicted\s+in|given\s+in|based\s+on|according\s+to|refer(?:ring)?\s+to|read(?:ing)?|in|from)\s+(?:the\s+)?(?:(?:first|second|third|above|below|following|given|attached|previous)\s+)?(?:fig(?:ure)?s?|diagrams?|images?|pictures?|photos?|illustrations?|charts?|plots?|schematics?|tables?|waveforms?|screenshots?|passages?|excerpts?|materials?|transcripts?|previous\s+question|above\s+(?:text|passage|question|problem|data))\b)" +
        @"|(?i:\b(?:see|shown\s+in|illustrated\s+in|depicted\s+in|given\s+in|based\s+on|according\s+to|refer(?:ring)?\s+to)\s+(?:the\s+)?(?:(?:first|second|third|above|below|following|given)\s+)?(?:graphs?|circuits?)\b)" +
        @"|(?i:\b(?:in|from)\s+the\s+(?:(?:first|second|third|above|below|following|given)\s+)?(?:graphs?|circuits?)\b)",
        RegexOptions.Compiled);

    internal static bool HasExternalContextReference(string canonicalText) =>
        ExternalContextRef.IsMatch(canonicalText);

    internal static bool HasExternalContextReference(string canonicalStem, IReadOnlyList<string> canonicalOptions) =>
        HasExternalContextReference(canonicalStem) || canonicalOptions.Any(HasExternalContextReference);

    internal static PositionDependenceResult AnalyzePositionDependenceDetailed(string stem, IReadOnlyList<string> options)
    {
        if (options.Count == 0)
            return new(OptionPositionDependence.Independent, "non_choice");
        string[] canonicalOptions = options.Select(Canonical).ToArray();
        return AnalyzePositionDependenceFromCanonical(Canonical(stem), canonicalOptions);
    }

    internal static OptionPositionDependence AnalyzePositionDependence(string stem, IReadOnlyList<string> options) =>
        AnalyzePositionDependenceDetailed(stem, options).Dependence;

    private static PositionDependenceResult AnalyzePositionDependenceFromCanonical(string canonicalStem, string[] canonicalOptions)
    {
        // Structural disqualifiers + cross-option reference graph + compact explicit positional/aggregate anchors.
        if (canonicalOptions.Length < 2 || canonicalOptions.Any(string.IsNullOrWhiteSpace))
            return new(OptionPositionDependence.Dependent, "invalid_option_count_or_blank");

        if (canonicalOptions.Distinct(StringComparer.Ordinal).Count() != canonicalOptions.Length)
            return new(OptionPositionDependence.Dependent, "duplicate_options");

        if (HasCrossOptionLabelReference(canonicalStem, canonicalOptions))
            return new(OptionPositionDependence.Dependent, "cross_option_label_reference");

        if (ExplicitPositionalStem.IsMatch(canonicalStem))
            return new(OptionPositionDependence.Dependent, "explicit_positional_stem");

        foreach (string opt in canonicalOptions)
        {
            if (ExplicitPositionalOption.IsMatch(opt))
                return new(OptionPositionDependence.Dependent, "explicit_positional_option");
            if (ExplicitAggregateOption.IsMatch(opt))
                return new(OptionPositionDependence.Dependent, "explicit_aggregate_option");
        }

        if (HasExternalContextReference(canonicalStem, canonicalOptions))
            return new(OptionPositionDependence.Unknown, "external_context_dependency");

        // ADR-011 1A: Never infer Independent from raw natural-language prose.
        return new(OptionPositionDependence.Unknown, "unproven_raw_document");
    }

    private static bool HasCrossOptionLabelReference(string canonicalStem, string[] canonicalOptions)
    {
        if (LabelRefStem.IsMatch(canonicalStem))
            return true;

        char maxLabel = (char)('A' + Math.Min(canonicalOptions.Length, 8) - 1);
        foreach (string opt in canonicalOptions)
        {
            if (LabelRefOption.IsMatch(opt))
                return true;

            var combo = LabelComboOption.Match(opt);
            if (combo.Success)
            {
                bool allActiveLabels = true;
                int letterCount = 0;
                foreach (Match letter in Regex.Matches(combo.Groups["list"].Value, @"[A-H]"))
                {
                    char ch = letter.Value[0];
                    if (ch < 'A' || ch > maxLabel)
                    {
                        allActiveLabels = false;
                        break;
                    }
                    letterCount++;
                }
                if (allActiveLabels && letterCount >= 2)
                    return true;
            }
        }
        return false;
    }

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
        if (text.Length > 131072) return null;
        var layout = QuestionLayout.Read(new(text));
        bool table = QuestionLayout.HasTable(layout.Input.VerbatimText);
        bool incomplete = !document && layout.State != Contracts.Completeness.Complete;
        if (layout.Options.Length >= 2 && (layout.Options[0].Row == 0 ||
            layout.Options.GroupBy(o => o.Row).Any(group => group.Count() > 1)))
            text = layout.ParserText();
        string[] lines = text.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length == 0) return null;
        var stem = new List<string>();
        var options = new List<string>();
        string? key = bankKey;
        string? written = null;
        bool teacherLabel = false;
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
                    // Only parses the text label; external authority is checked separately by TeacherAuthority.
                    teacherLabel = answer.Groups["teacher"].Success && i == lines.Length - 1;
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
            return name.Length < (document ? 8 : 1) ? null : new(name, [], written, teacherLabel, OptionPositionDependence.Independent, "non_choice", incomplete || HasExternalContextReference(QuestionLayout.Context(name, table))) { Layout = layout };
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
        var dep = AnalyzePositionDependenceFromCanonical(normalized, contents);
        bool missingContext = incomplete || HasExternalContextReference(QuestionLayout.Context(normalized, table), contents);
        if (key == null) return document ? null : new(normalized, options.ToArray(), null, false, dep.Dependence, dep.Reason, missingContext) { Layout = layout };
        if (!ChoiceKey.IsMatch(key)) return null;
        var indices = key.Where(c => c is >= 'A' and <= 'H').Select(c => c - 'A').ToArray();
        if (indices.Length == 0 || indices.Distinct().Count() != indices.Length || indices.Any(i => i >= options.Count)) return null;
        // Order-first decoupling: preserve valid non-duplicate choice questions for exact same-order lookup.
        // Shuffled set-remapping requires explicit IOptionIndependenceOracle certification inside DocumentLibrary.Resolve.
        string result = string.Join('\n', indices.OrderBy(i => contents[i], StringComparer.Ordinal).Select(i => options[i]));
        return new(normalized, options.ToArray(), result, false, dep.Dependence, dep.Reason, missingContext) { Layout = layout };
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

internal interface IOptionIndependenceOracle
{
    bool IsCertifiedIndependent(LibraryQuestions.Question query, LibraryQuestions.Question candidate, string source);
}

internal sealed class DenyRawShuffleOracle : IOptionIndependenceOracle
{
    internal static readonly DenyRawShuffleOracle Instance = new();
    private DenyRawShuffleOracle() { }
    public bool IsCertifiedIndependent(LibraryQuestions.Question query, LibraryQuestions.Question candidate, string source) => false;
}
