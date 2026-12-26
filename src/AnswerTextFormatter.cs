using System.Text.RegularExpressions;

namespace OfflineAnswer;

// Pure, unit-testable formatting & classification helpers for AnswerWindow.
internal static class AnswerTextFormatter
{
	private static readonly Regex FencedBlockRegex = new(
		@"(?ms)^```[^\r\n]*\r?\n(.*?)\r?\n```[ \t]*\r?$",
		RegexOptions.Compiled);

	// Matches single-choice (A-H), multi-choice (AC, A、C, A, B), or True/False answers only.
	private static readonly Regex ShortChoiceRegex = new(
		@"^[A-H](?:\s*[,，、/]\s*[A-H]|[A-H]){0,7}$",
		RegexOptions.Compiled);

	private static readonly HashSet<string> TrueFalseAnswers = new(StringComparer.OrdinalIgnoreCase)
	{
		"正确", "错误", "对", "错", "√", "×", "true", "false", "t", "f"
	};

	// Strict start patterns that reliably indicate the start of unfenced code (never match prose like "int 表示整型").
	private static readonly Regex StrongCodeStartRegex = new(
		@"^[ \t]*(?:#include\b|using\s+namespace\s+\w+|package\s+main\b|from\s+[\w.]+\s+import\s+\w+|import\s+[\w.{}, ]+;?$|def\s+\w+\s*\(.*?\)\s*:|function\s+\w+\s*\(.*?\)\s*\{|class\s+\w+(?:\s*[:(<{])|public\s+(?:static\s+)?class\s+\w+)",
		RegexOptions.Compiled);

	// Typed function signature (C/C++/Java/C#/Go/Rust): requires return type + name + parens + opening brace.
	private static readonly Regex FuncSignatureRegex = new(
		@"^[ \t]*(?:(?:public|private|protected|static|inline|const|virtual|async|fn|func)\s+)*(?:unsigned\s+|signed\s+|long\s+)?[A-Za-z_][\w<>*&\s]*\s+[A-Za-z_]\w*\s*\([^()]*\)\s*(?:const\s*)?\{\s*$",
		RegexOptions.Compiled);

	private static readonly Regex SingleLineCodeStmtRegex = new(
		@"^[ \t]*(?:return\b.*;|for\s*\(.*\)|while\s*\(.*\)|if\s*\(.*\)|else\b.*|\}|\};|print\s*\(.*\)|printf\s*\(.*\)|console\.log\s*\(.*\)|[\w.*&\[\]]+\s*=\s*[^=].*;)",
		RegexOptions.Compiled);

	internal static bool IsShortObjectiveAnswer(string? text)
	{
		if (string.IsNullOrWhiteSpace(text)) return false;
		string trimmed = text.Trim();
		if (trimmed.Contains('\n') || trimmed.Contains('\r')) return false;
		if (TrueFalseAnswers.Contains(trimmed)) return true;
		return ShortChoiceRegex.IsMatch(trimmed);
	}

	internal static IReadOnlyList<(string Text, bool IsCode)> SegmentAnswerText(string text)
	{
		var segments = new List<(string Text, bool IsCode)>();
		if (string.IsNullOrEmpty(text)) return segments;

		int start = 0;
		foreach (Match match in FencedBlockRegex.Matches(text))
		{
			if (match.Index > start)
				AddUnfencedSegments(segments, text[start..match.Index].Trim('\r', '\n'));
			segments.Add((match.Groups[1].Value, true));
			start = match.Index + match.Length;
		}
		if (start < text.Length)
			AddUnfencedSegments(segments, text[start..].Trim('\r', '\n'));
		return segments;
	}

	private static void AddUnfencedSegments(List<(string Text, bool IsCode)> segments, string region)
	{
		if (string.IsNullOrWhiteSpace(region)) return;

		string[] lines = region.Replace("\r\n", "\n").Split('\n');
		int i = 0;
		var prose = new List<string>();

		void FlushProse()
		{
			while (prose.Count > 0 && string.IsNullOrWhiteSpace(prose[^1])) prose.RemoveAt(prose.Count - 1);
			while (prose.Count > 0 && string.IsNullOrWhiteSpace(prose[0])) prose.RemoveAt(0);
			if (prose.Count > 0)
			{
				segments.Add((string.Join("\n", prose), false));
				prose.Clear();
			}
		}

		while (i < lines.Length)
		{
			if (TryConsumeCodeBlock(lines, i, out int endExclusive))
			{
				FlushProse();
				int trimEnd = endExclusive;
				while (trimEnd > i && string.IsNullOrWhiteSpace(lines[trimEnd - 1])) trimEnd--;
				if (trimEnd > i)
					segments.Add((string.Join("\n", lines[i..trimEnd]), true));
				i = endExclusive;
			}
			else
			{
				prose.Add(lines[i]);
				i++;
			}
		}
		FlushProse();
	}

	internal static bool TryConsumeCodeBlock(string[] lines, int start, out int endExclusive)
	{
		endExclusive = start;
		string line = lines[start];
		if (string.IsNullOrWhiteSpace(line)) return false;

		bool funcStart = FuncSignatureRegex.IsMatch(line);
		bool strongStart = StrongCodeStartRegex.IsMatch(line);
		if (!funcStart && !strongStart) return false;

		// Brace-delimited block: track depth until balanced closing brace.
		if (line.Contains('{'))
		{
			int depth = BraceDelta(line);
			int idx = start + 1;
			while (idx < lines.Length && depth > 0)
			{
				depth += BraceDelta(lines[idx]);
				idx++;
			}
			// Require at least 2 lines or semicolon/body evidence for standalone match.
			if (idx - start >= 2 || line.Contains(';'))
			{
				endExclusive = idx;
				return true;
			}
			return false;
		}

		// Python / header / non-brace block: consume following indented or code-like lines.
		int j = start + 1;
		int codeLines = 1;
		while (j < lines.Length)
		{
			string cur = lines[j];
			if (string.IsNullOrWhiteSpace(cur))
			{
				// Allow blank line inside block only if next non-empty line is still code/indented.
				int peek = j + 1;
				while (peek < lines.Length && string.IsNullOrWhiteSpace(lines[peek])) peek++;
				if (peek < lines.Length && (IsIndented(lines[peek]) || StrongCodeStartRegex.IsMatch(lines[peek]) || FuncSignatureRegex.IsMatch(lines[peek])))
				{
					j = peek;
					continue;
				}
				break;
			}
			if (IsIndented(cur) || StrongCodeStartRegex.IsMatch(cur) || FuncSignatureRegex.IsMatch(cur) || SingleLineCodeStmtRegex.IsMatch(cur) || cur.TrimEnd().EndsWith(';'))
			{
				codeLines++;
				j++;
				continue;
			}
			break;
		}

		// Guard against matching a lone prose line containing a keyword.
		if (codeLines == 1 && !line.TrimEnd().EndsWith(';') && !line.TrimStart().StartsWith("#include", StringComparison.Ordinal))
			return false;

		endExclusive = j;
		return true;
	}

	private static bool IsIndented(string line) =>
		line.StartsWith("  ", StringComparison.Ordinal) || line.StartsWith('\t');

	private static int BraceDelta(string line)
	{
		int delta = 0;
		foreach (char ch in line)
		{
			if (ch == '{') delta++;
			else if (ch == '}') delta--;
		}
		return delta;
	}
}
