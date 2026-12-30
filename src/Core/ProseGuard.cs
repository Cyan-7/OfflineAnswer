namespace OfflineAnswer.Core;

// Exact periodic suffixes across arbitrary frame boundaries. Keep structured spans out
// of the prose history, but resume checking after the closing delimiter.
internal sealed class ProseGuard
{
    private const int Window = 512;
    private readonly char[] history = new char[Window];
    private readonly int[] prefix = new int[Window];
    // A short leading array can also be a list label. Wait for the rest of the
    // line before choosing, even if the closing bracket ends a stream frame.
    private readonly char[] label = new char[Window / 4];
    private int labelLength;
    private int count, indent, markers, depth;
    private char fence, marker;
    private bool lineStart = true, skipLine, quoted, escaped;

    internal bool Append(string text)
    {
        foreach (char c in text)
        {
            if (labelLength > 0 && depth == 0)
            {
                if (c == '\n') count = 0;
                else if (char.IsWhiteSpace(c)) continue;
                else
                {
                    foreach (char part in label.AsSpan(0, labelLength))
                        if (Record(part)) return true;
                }
                labelLength = 0;
            }
            if (c == '\n')
            {
                lineStart = true;
                skipLine = false;
                indent = markers = 0;
            }
            else if (lineStart)
            {
                if (markers == 0 && c is ' ' or '\t') { indent++; continue; }
                if (c is '`' or '~' && (markers == 0 || marker == c))
                {
                    marker = c;
                    if (++markers == 3)
                    {
                        if (fence == c) fence = default;
                        else if (fence == default) fence = c;
                        skipLine = true;
                        count = 0;
                    }
                    continue;
                }
                lineStart = false;
                if (fence == default && !skipLine && depth == 0)
                {
                    skipLine = c == '|' || indent >= 4;
                    if (skipLine) { count = 0; continue; }
                    if (c == '[')
                    {
                        depth = 1;
                        label[labelLength++] = c;
                        continue;
                    }
                    if (c == '{') { depth = 1; count = 0; continue; }
                }
            }
            if (skipLine || fence != default) continue;
            if (depth != 0)
            {
                if (labelLength > 0)
                {
                    if (labelLength == label.Length || c is '\n' or '[' or '{')
                    {
                        labelLength = 0;
                        count = 0;
                    }
                    else label[labelLength++] = c;
                }
                if (escaped) escaped = false;
                else if (quoted && c == '\\') escaped = true;
                else if (c == '"') quoted = !quoted;
                else if (!quoted && c is '[' or '{') depth++;
                else if (!quoted && c is ']' or '}') depth--;
                continue;
            }
            if (Record(c)) return true;
        }
        return false;
    }

    private bool Record(char c)
    {
        history[count++ % Window] = c;
        return count >= Window && count % 32 == 0 && Periodic();
    }

    private bool Periodic()
    {
        // Prefix function gives the shortest period, even for a partial final copy.
        char At(int index) => history[(count + index) % Window];
        for (int i = 1; i < Window; i++)
        {
            int j = prefix[i - 1];
            while (j > 0 && At(i) != At(j)) j = prefix[j - 1];
            prefix[i] = At(i) == At(j) ? j + 1 : j;
        }
        return Window - prefix[^1] <= Window / 4;
    }
}
