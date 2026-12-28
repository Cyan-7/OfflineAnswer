using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace OfflineAnswer;

internal sealed partial class CourseAnswerBank
{
    private readonly Dictionary<string, string> answers = new(StringComparer.Ordinal);
    internal sealed record Entry(string Id, string Question, string Answer);

    internal CourseAnswerBank(string runtime)
    {
        string path = Path.Combine(runtime, "knowledge", "course-answers.json");
        if (!File.Exists(path))
            return;
        try
        {
            Entry[] entries = JsonSerializer.Deserialize<Entry[]>(File.ReadAllText(path), AppSettings.JsonOptions) ?? [];
            foreach (var group in entries.GroupBy(entry => Normalize(entry.Question)))
            {
                string[] options = group.Select(entry => entry.Answer).Distinct().ToArray();
                if (options.Length == 1)
                    answers[group.Key] = options[0];
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            AppLog.Failure("bank_read_failed", error);
        }
    }

    internal bool Available => answers.Count > 0;

    internal string? Find(string question) => answers.GetValueOrDefault(Normalize(question));

    private static string Normalize(string question)
    {
        // Keep case, punctuation, and indentation inside the original code.
        string normalized = question.ReplaceLineEndings("\n").Trim().Normalize(NormalizationForm.FormC);
        normalized = Heading().Replace(normalized, string.Empty, 1);
        normalized = Decoration().Replace(normalized, string.Empty);
        normalized = ChoiceLabel().Replace(normalized, "$1. ");
        return string.Join('\n', normalized.Split('\n').Where(line => !string.IsNullOrWhiteSpace(line)).Select(line => line.TrimEnd()));
    }

    [GeneratedRegex(@"^(?:\d+[.、][ \t]*)?(?:[（(]?(?:单选题|多选题)[）)]?[：:]?[ \t]*)?")]
    private static partial Regex Heading();

    [GeneratedRegex("(?m)^[ \t]*(?:\x60{3,}[^\\n]*|- 选项[：:])[ \t]*$")]
    private static partial Regex Decoration();

    [GeneratedRegex(@"(?m)^[ \t]*(?:-[ \t]+)?([A-Z])[.．、][ \t]*")]
    private static partial Regex ChoiceLabel();
}
