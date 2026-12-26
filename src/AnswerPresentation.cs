using System.Text.RegularExpressions;
using System.Text;
using Markdig;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace OfflineAnswer;

[Flags]
internal enum AnswerStyle : byte { Normal = 0, Bold = 1, Italic = 2, Mono = 4, Hide = 8 }
internal sealed record AnswerRun(string Text, AnswerStyle Style);
internal sealed record AnswerBlock(string Text, bool Code, int Heading = 0, bool Bullet = false, AnswerRun[]? Runs = null);
internal sealed record AnswerPresentation(string Plain, IReadOnlyList<AnswerBlock> Blocks)
{
	private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder { PreciseSourceLocation = true }.Build();

	internal static AnswerPresentation Create(string raw, string question)
	{
		try
		{
			// Raw structured data and explicitly requested literal source are already copy-ready.
			string start = raw.TrimStart();
			if (start.StartsWith('{') || start.StartsWith('[') || start.StartsWith("---\n") ||
				start.StartsWith("---\r\n") || question.Contains("原样输出") || question.Contains("原样返回") ||
				Regex.IsMatch(question, @"(?<!不要|禁止|不用|无需|不)(?:输出|使用|返回|写成|生成|保留|用|以|as |in )\s*Markdown", RegexOptions.IgnoreCase) ||
				(question.Contains("YAML", StringComparison.OrdinalIgnoreCase) && !start.StartsWith("~~~") && !start.StartsWith("```")))
				return Literal(raw);
			var result = Format(NormalizeQuotedProse(raw.ReplaceLineEndings("\n")));
			return raw.Contains("\r\n") ? result with { Plain = result.Plain.ReplaceLineEndings("\r\n") } : result;
		}
		catch (Exception ex) when (ex is not OutOfMemoryException)
		{
			AppLog.Write($"排版失败，保留原文（{ex.GetType().Name}）。");
			return Literal(raw);
		}
	}

	private static string NormalizeQuotedProse(string text)
	{
		// Some chat exports escape every asterisk. Only unwrap paired markers in prose,
		// never globally unescape arbitrary backslashes, literals, or code.
		const string pair = @"\*\*";
		if (!text.Contains(pair) || text.Contains("```") || text.Contains("~~~")) return text;
		string[] lines = text.Split('\n');
		for (int i = 0; i < lines.Length; i++)
		{
			string line = lines[i];
			if (!line.Contains(pair) || line.StartsWith("    ") || line.StartsWith('\t') ||
				line.IndexOfAny(['`', '=', '$', '{', '}', '"', '\'']) >= 0 ||
				!Regex.IsMatch(line, @"[\u3400-\u9fff]")) continue;
			if (line.Replace(pair, "").Contains('\\') && !line.StartsWith(@"\* ")) continue;
			if (line.Split(pair).Length % 2 == 0) continue;
			lines[i] = (line.StartsWith(@"\* ") ? line[1..] : line).Replace(pair, "**");
		}
		return string.Join('\n', lines);
	}

	private static AnswerPresentation Literal(string text) => new(text, [new(text, false)]);

	private static AnswerPresentation Format(string source)
	{
		string[] lines = source.Split('\n');
		int[] offsets = new int[lines.Length];
		for (int i = 1; i < lines.Length; i++) offsets[i] = offsets[i - 1] + lines[i - 1].Length + 1;
		var styles = new AnswerStyle[source.Length];
		var code = new bool[lines.Length];
		var skip = new bool[lines.Length];
		var headings = new int[lines.Length];
		var bullets = new bool[lines.Length];
		void Mark(int start, int end, AnswerStyle style)
		{
			for (int i = start; i < end; i++) styles[i] |= style;
		}

		var doc = Markdown.Parse(source, Pipeline);
		foreach (var block in doc.Descendants<FencedCodeBlock>())
		{
			int last = Array.BinarySearch(offsets, block.Span.End);
			if (last < 0) last = ~last - 1;
			bool closed = block.ClosingFencedCharCount >= block.OpeningFencedCharCount && last > block.Line;
			for (int i = block.Line; i <= last; i++) code[i] = true;
			if (closed) skip[block.Line] = skip[last] = true;
		}
		for (int i = 0; i < lines.Length; i++)
		{
			if (code[i] || !AnswerTextFormatter.TryConsumeCodeBlock(lines, i, out int end)) continue;
			for (int j = i; j < end; j++) code[j] = true;
			i = end - 1;
		}

		foreach (var node in doc.Descendants())
		{
			int line = node.Line;
			if ((uint)line >= lines.Length || code[line]) continue;
			int a = node.Span.Start, b = node.Span.End + 1;
			if (a < 0 || b <= a || b > source.Length) continue;
			switch (node)
			{
				case HeadingBlock h when source[a] == '#' && h.Inline?.FirstChild != null:
					headings[line] = h.Level;
					Mark(a, h.Inline.FirstChild.Span.Start, AnswerStyle.Hide);
					int end = offsets[line] + lines[line].Length;
					if (b < end && source.AsSpan(b, end - b).Trim().Trim('#').IsEmpty)
						Mark(b, end, AnswerStyle.Hide);
					break;
				case ListItemBlock item when item.Parent is ListBlock { IsOrdered: false }:
					int p = a + 1;
					while (p < b && source[p] is ' ' or '\t') p++;
					// A bare dash or plus is ambiguous (YAML, arithmetic, diffs).
					if (p <= a + 1 || p >= b || source[p] == '\n' || char.IsDigit(source[p])) break;
					if (source[a] != '*' && !source.AsSpan(p).StartsWith("**")) break;
					bullets[line] = true;
					Mark(a, p, AnswerStyle.Hide);
					break;
				case EmphasisInline emphasis:
					int n = emphasis.DelimiterCount;
					if (b - a <= 2 * n || source.AsSpan(a, b - a).Contains('\n')) break;
					if (n == 1 && ((a > 0 && char.IsAsciiLetterOrDigit(source[a - 1])) ||
						(b < source.Length && char.IsAsciiLetterOrDigit(source[b])))) break;
					if (n == 1 && (lines[line].Contains('$') || lines[line].Contains('=') || lines[line].Contains('\\'))) break;
					if (n > 1 && a > 0 && char.IsAsciiLetterOrDigit(source[a - 1]) &&
						b < source.Length && char.IsAsciiLetterOrDigit(source[b])) break;
					Mark(a, a + n, AnswerStyle.Hide);
					Mark(b - n, b, AnswerStyle.Hide);
					Mark(a + n, b - n, n == 1 ? AnswerStyle.Italic : AnswerStyle.Bold);
					break;
				case CodeInline:
					int ticks = 0;
					while (a + ticks < b && source[a + ticks] == '`') ticks++;
					if (ticks == 0 || b - a <= 2 * ticks) break;
					Mark(a, a + ticks, AnswerStyle.Hide);
					Mark(b - ticks, b, AnswerStyle.Hide);
					Mark(a + ticks, b - ticks, AnswerStyle.Mono);
					break;
			}
		}

		var blocks = new List<AnswerBlock>();
		var plain = new List<string>();
		var runs = new List<AnswerRun>();
		var current = new StringBuilder();
		void Flush()
		{
			if (current.Length > 0) blocks.Add(new(current.ToString(), false, Runs: runs.ToArray()));
			current.Clear();
			runs.Clear();
		}
		for (int i = 0; i < lines.Length; i++)
		{
			if (skip[i]) { Flush(); continue; }
			if (code[i])
			{
				Flush();
				int first = i;
				while (i + 1 < lines.Length && code[i + 1] && !skip[i + 1]) i++;
				string body = string.Join("\n", lines, first, i - first + 1);
				plain.Add(body);
				blocks.Add(new(body, true));
				continue;
			}
			if (lines[i].Length == 0) { Flush(); plain.Add(""); continue; }
			bool separate = headings[i] != 0 || bullets[i];
			if (separate) Flush();
			if (current.Length > 0) { current.Append('\n'); runs.Add(new("\n", 0)); }
			int before = current.Length;
			int limit = offsets[i] + lines[i].Length;
			for (int j = offsets[i]; j < limit;)
			{
				int start = j;
				var style = styles[j++];
				while (j < limit && styles[j] == style) j++;
				if (style.HasFlag(AnswerStyle.Hide)) continue;
				string part = source[start..j];
				current.Append(part);
				runs.Add(new(part, style));
			}
			plain.Add(current.ToString(before, current.Length - before));
			if (separate)
			{
				blocks.Add(new(current.ToString(), false, headings[i], bullets[i], runs.ToArray()));
				current.Clear();
				runs.Clear();
			}
		}
		Flush();
		string text = string.Join("\n", plain);
		return string.IsNullOrWhiteSpace(text) ? Literal(source) : new(text, blocks);
	}
}
