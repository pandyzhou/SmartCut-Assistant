using System.Text;

namespace SmartCut.Core.Subtitles;

/// <summary>A caption: start and end seconds and its text.</summary>
public sealed record Caption(double Start, double End, string Text);

/// <summary>
/// Caption text from subtitles.py: ellipsis clean-up, one-meaning semantic chunks, line
/// wrapping and balanced pages. Lengths and positions count code points, as Python does.
/// </summary>
public static class CaptionText
{
    private const string PunctuationChars = "。！？!?；;，,、：:";
    private const string SentenceEndChars = "。！？!?；;";
    private const string PrefixContinuationChars = "把给对向跟和与在从到用是的让叫请";

    /// <summary>Single-character interjections that never form a caption on their own.</summary>
    public static readonly IReadOnlySet<string> Fillers = new HashSet<string> { "嗯", "呃", "啊", "哦", "唉", "诶", "哎", "额" };

    private static readonly string[] Starters =
    [
        "但是", "不过", "可是", "然后", "所以", "而且", "另外", "接着", "结果",
        "其实", "反正", "如果", "因为", "这样的话", "那么", "现在", "后续",
        "我们", "你们", "他们", "它们", "这个", "那个", "这里", "那里", "这边",
        "那边", "上面", "下面", "左边", "右边", "物品", "材料", "行", "好",
    ];

    private static readonly HashSet<string> PronounStarters =
    [
        "我们", "你们", "他们", "它们", "这个", "那个", "这里", "那里", "这边",
        "那边", "上面", "下面", "左边", "右边", "物品", "材料",
    ];

    private static bool IsPunctuation(string ch) => ch.Length > 0 && PunctuationChars.Contains(ch, StringComparison.Ordinal);

    private static bool IsSentenceEnd(string ch) => ch.Length > 0 && SentenceEndChars.Contains(ch, StringComparison.Ordinal);

    private static bool IsCjk(string ch)
    {
        int[] points = PyText.CodePoints(ch);
        return points.Length == 1 && (points[0] is >= 0x3400 and <= 0x9FFF or >= 0xF900 and <= 0xFAFF);
    }

    /// <summary>
    /// clean_caption_text: removes ASR/model ellipses (…, ⋯, three or more . or 。) without
    /// dropping caption text, joining the two sides sensibly, and tidies spaces line by line.
    /// </summary>
    public static string Clean(string? text)
    {
        string source = text ?? "";
        List<string> lines = Py.SplitLines(source);
        if (lines.Count == 0)
        {
            lines = [source];
        }
        var cleaned = new List<string>();
        foreach (string sourceLine in lines)
        {
            string line = sourceLine;
            while (true)
            {
                (int Start, int End)? match = FindEllipsis(line);
                if (match is null)
                {
                    break;
                }
                string left = PyText.RStrip(line[..match.Value.Start]);
                string right = PyText.LStrip(line[match.Value.End..]);
                string previous = left.Length > 0 ? PyText.Last(left) : "";
                string following = right.Length > 0 ? PyText.First(right) : "";
                string joiner = "";
                if (left.Length > 0 && right.Length > 0)
                {
                    if (IsPunctuation(previous) && IsPunctuation(following))
                    {
                        if (IsSentenceEnd(following))
                        {
                            left = PyText.RStrip(left[..^1]);
                        }
                        else
                        {
                            right = PyText.LStrip(right[1..]);
                        }
                    }
                    else if (IsPunctuation(following) || IsPunctuation(previous))
                    {
                        joiner = "";
                    }
                    else if (IsCjk(previous) && IsCjk(following))
                    {
                        joiner = "，";
                    }
                    else
                    {
                        joiner = " ";
                    }
                }
                line = left + joiner + right;
            }
            line = Py.Strip(CollapseRuns(line, " \t", " "));
            if (line.Length > 0)
            {
                cleaned.Add(line);
            }
        }
        return string.Join("\n", cleaned);
    }

    /// <summary>The leftmost match of (?:…+|⋯+|\.{3,}|。{3,}), in UTF-16 positions.</summary>
    private static (int Start, int End)? FindEllipsis(string line)
    {
        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            bool unit = c is '…' or '⋯';
            if (!unit && c is not ('.' or '。'))
            {
                continue;
            }
            int j = i;
            while (j < line.Length && line[j] == c)
            {
                j++;
            }
            if (unit || j - i >= 3)
            {
                return (i, j);
            }
        }
        return null;
    }

    /// <summary>re.sub("[chars]+", replacement, s) for a set of ASCII characters.</summary>
    private static string CollapseRuns(string s, string chars, string replacement)
    {
        var sb = new StringBuilder(s.Length);
        bool inRun = false;
        foreach (char c in s)
        {
            if (chars.Contains(c))
            {
                if (!inRun)
                {
                    sb.Append(replacement);
                }
                inRun = true;
            }
            else
            {
                sb.Append(c);
                inRun = false;
            }
        }
        return sb.ToString();
    }

    /// <summary>
    /// _semantic_phrases: phrase-sized pieces and why each ended — "sentence" punctuation,
    /// "phrase" punctuation, a "pause" (ASR spaces mark audible pauses) or the "end".
    /// </summary>
    internal static List<(string Piece, string Kind)> SemanticPhrases(string? text)
    {
        string value = Py.Strip(CollapseRuns(Clean(text), "\t\r\n ", " "));
        var phrases = new List<(string Piece, string Kind)>();
        if (value.Length == 0)
        {
            return phrases;
        }
        var buffer = new StringBuilder();
        void Flush(string kind)
        {
            string piece = Py.Strip(buffer.ToString());
            buffer.Clear();
            if (piece.Length > 0)
            {
                phrases.Add((piece, kind));
            }
        }
        foreach (Rune rune in value.EnumerateRunes())
        {
            if (PyText.IsSpace(rune.Value))
            {
                Flush("pause");
                continue;
            }
            string ch = rune.ToString();
            buffer.Append(ch);
            if (IsSentenceEnd(ch))
            {
                Flush("sentence");
            }
            else if (IsPunctuation(ch))
            {
                Flush("phrase");
            }
        }
        Flush("end");
        return phrases;
    }

    /// <summary>
    /// _split_oversized_semantic_phrase: splits only a phrase longer than
    /// <paramref name="maxChars"/>, preferring a transition word near the target length and
    /// never leaving an orphan of under 4 characters when it can be avoided.
    /// </summary>
    internal static List<string> SplitOversizedPhrase(string? text, int targetChars, int maxChars)
    {
        string value = Py.Strip(text ?? "");
        var pieces = new List<string>();
        if (value.Length == 0)
        {
            return pieces;
        }
        targetChars = Math.Max(4, targetChars == 0 ? 15 : targetChars);
        maxChars = Math.Max(targetChars, maxChars == 0 ? 15 : maxChars);
        string rest = value;
        while (PyText.Length(PyText.Compact(rest)) > maxChars)
        {
            int[] compact = PyText.CodePoints(PyText.Compact(rest));
            int minimum = Math.Min(Math.Max(4, targetChars / 2), maxChars);
            var candidates = new List<int>();
            foreach (string marker in Starters)
            {
                int[] markerPoints = PyText.CodePoints(marker);
                int start = 0;
                while (true)
                {
                    int position = PyText.Find(compact, markerPoints, start);
                    if (position < 0)
                    {
                        break;
                    }
                    if (position > 0 && PronounStarters.Contains(marker)
                        && PrefixContinuationChars.Contains(char.ConvertFromUtf32(compact[position - 1]), StringComparison.Ordinal))
                    {
                        start = position + 1;
                        continue;
                    }
                    if (minimum <= position && position <= maxChars)
                    {
                        candidates.Add(position);
                    }
                    start = position + 1;
                }
            }
            int cut = candidates.Count > 0
                ? FirstMin(candidates, (x, y) => Math.Abs(x - targetChars) != Math.Abs(y - targetChars)
                    ? Math.Abs(x - targetChars) < Math.Abs(y - targetChars)
                    : -x < -y)
                : Math.Min(targetChars, maxChars);
            int tail = compact.Length - cut;
            if (tail > 0 && tail < 4 && compact.Length - 4 >= minimum)
            {
                cut = compact.Length - 4;
            }
            int restLength = PyText.Length(rest);
            if (cut <= 0 || cut >= restLength)
            {
                cut = Math.Min(maxChars, restLength - 1);
            }
            pieces.Add(Py.Strip(PyText.Slice(rest, 0, cut)));
            rest = Py.Strip(PyText.Slice(rest, cut));
        }
        if (rest.Length > 0)
        {
            pieces.Add(rest);
        }
        return pieces.Where(piece => piece.Length > 0).ToList();
    }

    /// <summary>_join_caption_phrases: joins pause-separated phrases, keeping a space between Latin words and around fillers.</summary>
    internal static string JoinPhrases(IEnumerable<string?> parts)
    {
        string output = "";
        foreach (string? part in parts)
        {
            string value = Py.Strip(part ?? "");
            if (value.Length == 0)
            {
                continue;
            }
            if (output.Length > 0 && IsAsciiAlnum(PyText.Last(output)) && IsAsciiAlnum(PyText.First(value)))
            {
                output += " ";
            }
            else if (output.Length > 0 && Fillers.Contains(value))
            {
                output += " ";
            }
            else if (output.Length > 0 && Fillers.Contains(PyText.Compact(output)))
            {
                output += " ";
            }
            output += value;
        }
        return output;
    }

    private static bool IsAsciiAlnum(string ch)
    {
        int[] points = PyText.CodePoints(ch);
        return points.Length == 1 && PyText.IsAsciiAlnum(points[0]);
    }

    /// <summary>
    /// semantic_caption_chunks: one ASR sentence as captions that each carry one main idea.
    /// Sentence punctuation always ends a caption; pauses and transition words are preferred
    /// breaks; short fragments join a neighbour. The chunks hold exactly the cleaned text's characters.
    /// </summary>
    public static List<string> SemanticChunks(string? text, int targetChars = 15, int maxChars = 15, int minChars = 6)
    {
        targetChars = Math.Max(4, targetChars == 0 ? 15 : targetChars);
        maxChars = Math.Max(targetChars, maxChars == 0 ? 15 : maxChars);
        minChars = Math.Max(2, Math.Min(minChars == 0 ? 6 : minChars, targetChars));
        var phrases = new List<(string Phrase, string Kind)>();
        foreach (var (phrase, kind) in SemanticPhrases(text))
        {
            List<string> split = SplitOversizedPhrase(phrase, targetChars, maxChars);
            for (int index = 0; index < split.Count; index++)
            {
                phrases.Add((split[index], index == split.Count - 1 ? kind : "hard_limit"));
            }
        }
        if (phrases.Count == 0)
        {
            return [];
        }

        var chunks = new List<string>();
        var current = new List<string>();
        int currentLength = 0;
        foreach (var (phrase, kind) in phrases)
        {
            string compact = PyText.Compact(phrase);
            int visible = PyText.Length(compact);
            if (visible == 0)
            {
                continue;
            }
            bool starter = Starters.Any(s => compact.StartsWith(s, StringComparison.Ordinal));
            bool filler = Fillers.Contains(compact);
            bool breakBefore = current.Count > 0 && !filler && currentLength >= minChars
                && (currentLength + visible > maxChars || starter || currentLength >= targetChars);
            if (breakBefore)
            {
                chunks.Add(JoinPhrases(current));
                current = [];
                currentLength = 0;
            }
            current.Add(phrase);
            currentLength += visible;
            if (kind is "sentence" or "hard_limit")
            {
                chunks.Add(JoinPhrases(current));
                current = [];
                currentLength = 0;
            }
        }
        if (current.Count > 0)
        {
            chunks.Add(JoinPhrases(current));
        }
        chunks = chunks.Where(chunk => chunk.Length > 0).ToList();
        string source = PyText.Compact(Clean(text));
        if (string.Concat(chunks.Select(chunk => PyText.Compact(chunk))) != source)
        {
            var whole = new List<string>();
            if (source.Length > 0)
            {
                whole.Add(Clean(text));
            }
            return whole;
        }
        return chunks;
    }

    /// <summary>_wrap: lines of at most <paramref name="maxChars"/>, broken after punctuation in the second half when possible; no text is dropped.</summary>
    internal static List<string> Wrap(string? text, int maxChars, int maxLines)
    {
        string value = Py.Strip(PyText.CollapseSpace(text ?? "", " "));
        var lines = new List<string>();
        if (value.Length == 0)
        {
            return lines;
        }
        maxChars = Math.Max(1, maxChars);
        int[] points = PyText.CodePoints(value);
        while (points.Length > maxChars)
        {
            int cut = maxChars;
            int lower = Math.Max(1, maxChars / 2);
            foreach (string marks in new[] { "。！？；.!?;", "，、：,: " })
            {
                int last = -1;
                for (int i = 0; i < maxChars; i++)
                {
                    if (i + 1 >= lower && marks.Contains(char.ConvertFromUtf32(points[i]), StringComparison.Ordinal))
                    {
                        last = i + 1;
                    }
                }
                if (last > 0)
                {
                    cut = last;
                    break;
                }
            }
            lines.Add(Py.Strip(PyText.FromCodePoints(points[..cut])));
            points = PyText.CodePoints(PyText.LStrip(PyText.FromCodePoints(points[cut..])));
        }
        if (points.Length > 0)
        {
            lines.Add(PyText.FromCodePoints(points));
        }
        return lines;
    }

    /// <summary>_balanced_pages: pages of even length within the page capacity, preferring punctuation breaks, without one-character orphans.</summary>
    internal static List<string> BalancedPages(string? text, int maxChars, int maxLines)
    {
        string value = Py.Strip(PyText.CollapseSpace(text ?? "", " "));
        var pages = new List<string>();
        if (value.Length == 0)
        {
            return pages;
        }
        int capacity = Math.Max(1, maxChars) * Math.Max(1, maxLines);
        int pageCount = Math.Max(1, (int)Math.Ceiling((double)PyText.Length(value) / capacity));
        int iterations = pageCount;
        string rest = value;
        for (int pageIndex = 0; pageIndex < iterations; pageIndex++)
        {
            int remainingPages = pageCount - pageIndex;
            string piece;
            if (remainingPages == 1)
            {
                piece = rest;
                rest = "";
            }
            else
            {
                int restLength = PyText.Length(rest);
                int ideal = (int)Math.Ceiling((double)restLength / remainingPages);
                int minimum = Math.Max(1, restLength - ((remainingPages - 1) * capacity));
                int maximum = Math.Min(capacity, restLength - (remainingPages - 1));
                int cut = Math.Max(minimum, Math.Min(maximum, ideal));
                int low = Math.Max(minimum, cut - Math.Max(2, (int)(capacity * 0.30)));
                int high = Math.Min(maximum, cut + Math.Max(2, (int)(capacity * 0.20)));
                int[] prefix = PyText.CodePoints(PyText.Slice(rest, null, high));
                var boundary = new List<int>();
                for (int index = 1; index <= prefix.Length; index++)
                {
                    if (index >= low && "。！？；.!?;，、：,: ".Contains(char.ConvertFromUtf32(prefix[index - 1]), StringComparison.Ordinal))
                    {
                        boundary.Add(index);
                    }
                }
                if (boundary.Count > 0)
                {
                    cut = FirstMin(boundary, (x, y) => Math.Abs(x - ideal) != Math.Abs(y - ideal)
                        ? Math.Abs(x - ideal) < Math.Abs(y - ideal)
                        : -x < -y);
                }
                piece = PyText.RStrip(PyText.Slice(rest, null, cut));
                rest = PyText.LStrip(PyText.Slice(rest, cut));
            }
            List<string> lines = Wrap(piece, maxChars, maxLines);
            if (lines.Count > maxLines)
            {
                string overflow = string.Concat(lines.Skip(maxLines));
                lines = lines.Take(maxLines).ToList();
                rest = overflow + (rest.Length > 0 ? " " + rest : "");
                pageCount += 1;
            }
            pages.Add(string.Join("\n", lines));
        }
        if (rest.Length > 0)
        {
            List<string> wrapped = Wrap(rest, maxChars, maxLines);
            for (int i = 0; i < wrapped.Count; i += maxLines)
            {
                pages.Add(string.Join("\n", wrapped.Skip(i).Take(maxLines)));
            }
        }
        return pages.Where(page => page.Length > 0).ToList();
    }

    /// <summary>The first element no other comes before, as Python's min() with a key keeps the first of equals.</summary>
    internal static T FirstMin<T>(List<T> items, Func<T, T, bool> before)
    {
        T best = items[0];
        for (int i = 1; i < items.Count; i++)
        {
            if (before(items[i], best))
            {
                best = items[i];
            }
        }
        return best;
    }
}
