using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using SmartCut.Core;

namespace SmartCut.Llm;

/// <summary>
/// proofread's preservation rules for model corrections of a transcript (known_pairs_from_table,
/// correction_violation): a correction may fix same-length typos or apply an explicit glossary
/// substitution, but never change speakers, numbers, punctuation or length.
/// </summary>
public static partial class ProofreadRules
{
    /// <summary>proofread.BAD_MARK: markers of an explanation instead of a corrected line.</summary>
    public static readonly IReadOnlyList<string> BadMarks = ["抱歉", "无法", "我不能", "注意：", "说明：", "以下是"];

    /// <summary>known_pairs_from_entries: (right, wrongs) rows as (wrong, right) pairs, each right also as (right, right).</summary>
    public static List<(string Wrong, string Right)> KnownPairsFromEntries(IEnumerable<(string Right, IReadOnlyList<string> Wrongs)> entries)
    {
        var pairs = new List<(string, string)>();
        foreach (var (rawRight, wrongs) in entries)
        {
            string right = Py.Strip(rawRight ?? "");
            if (right.Length == 0)
            {
                continue;
            }
            pairs.Add((right, right));
            foreach (string rawWrong in wrongs)
            {
                string wrong = Py.Strip(rawWrong ?? "");
                if (wrong.Length > 0)
                {
                    pairs.Add((wrong, right));
                }
            }
        }
        return pairs.Distinct().ToList();
    }

    /// <summary>known_pairs_from_table: only explicit "right ← wrong1,wrong2" / "right|wrongs" rows and bare term lines.</summary>
    public static List<(string Wrong, string Right)> KnownPairsFromTable(string table)
    {
        var entries = new List<(string, IReadOnlyList<string>)>();
        foreach (string raw in Py.SplitLines(table ?? ""))
        {
            string line = Py.Strip(raw);
            if (line.Length == 0 || line.StartsWith('#') || line.StartsWith('【') || line.StartsWith('（'))
            {
                continue;
            }
            string[] parts = GlossarySplit().Split(line, 2);
            if (parts.Length == 2)
            {
                entries.Add((parts[0], WrongSplit().Split(parts[1])));
            }
            else if (BareTerm().IsMatch(line))
            {
                entries.Add((line, Array.Empty<string>()));
            }
        }
        return KnownPairsFromEntries(entries);
    }

    /// <summary>correction_violation: why <paramref name="corrected"/> is not a faithful correction of <paramref name="original"/>, or "".</summary>
    public static string CorrectionViolation(string original, string corrected, IReadOnlyList<(string Wrong, string Right)> knownPairs)
    {
        string old = original ?? "", now = corrected ?? "";
        if (old == now)
        {
            return "";
        }
        if (Py.Strip(now).Length == 0)
        {
            return "校对不得清空台词";
        }
        if (BadMarks.Any(marker => now.Contains(marker, StringComparison.Ordinal) && !old.Contains(marker, StringComparison.Ordinal)))
        {
            return "校对不得添加解释或总结";
        }
        if (SummaryPrefix().IsMatch(now) && !SummaryPrefix().IsMatch(old))
        {
            return "校对不得添加解释或总结";
        }
        if (!Findall(Ellipsis(), now).SequenceEqual(Findall(Ellipsis(), old)))
        {
            return "校对不得新增、删除或改造省略号";
        }
        string left = CanonicalTerms(old, knownPairs), right = CanonicalTerms(now, knownPairs);
        if (left == right)
        {
            return "";
        }
        if (!Pronouns(left, knownPairs).SequenceEqual(Pronouns(right, knownPairs)))
        {
            return "校对不得更换人称或说话人";
        }
        if (!Findall(Numbers(), left).SequenceEqual(Findall(Numbers(), right)))
        {
            return "校对不得改动数字";
        }
        Match a = SpeakerLabel().Match(left), b = SpeakerLabel().Match(right);
        if ((a.Success ? a.Groups[1].Value : null) != (b.Success ? b.Groups[1].Value : null))
        {
            return "校对不得更换说话人标签";
        }
        if (!Punctuation(left).SequenceEqual(Punctuation(right)))
        {
            return "校对不得增删或替换标点";
        }
        int[] l = PyText.CodePoints(left), r = PyText.CodePoints(right);
        int touched = 0;
        foreach (Opcode op in new SequenceMatcher(l, r).GetOpcodes())
        {
            if (op.Tag == "equal")
            {
                continue;
            }
            if (op.Tag != "replace" || op.I2 - op.I1 != op.J2 - op.J1)
            {
                return "校对不得增删原句内容，变长术语必须有明确词表";
            }
            touched += op.I2 - op.I1;
        }
        if (touched > Math.Max(1, Math.Min(4, (int)(l.Length * 0.3))))
        {
            return "校对改动过多，不能改写或概括原句";
        }
        return "";
    }

    /// <summary>_canonical_terms: every unambiguous glossary wrong form replaced by its right form, longest first.</summary>
    internal static string CanonicalTerms(string text, IReadOnlyList<(string Wrong, string Right)> pairs)
    {
        var choices = new Dictionary<string, List<string>>();
        var order = new List<string>();
        foreach (var (wrong, right) in pairs)
        {
            if (string.IsNullOrEmpty(wrong) || string.IsNullOrEmpty(right))
            {
                continue;
            }
            if (!choices.TryGetValue(wrong, out List<string>? rights))
            {
                rights = [];
                choices[wrong] = rights;
                order.Add(wrong);
            }
            if (!rights.Contains(right))
            {
                rights.Add(right);
            }
        }
        var mapping = new Dictionary<string, string>();
        var keys = new List<string>();
        foreach (string wrong in order)
        {
            if (choices[wrong].Count == 1)
            {
                mapping[wrong] = choices[wrong][0];
                keys.Add(wrong);
            }
        }
        if (mapping.Count == 0)
        {
            return text;
        }
        return LongestFirst(keys).Replace(text, m => mapping[m.Value]);
    }

    /// <summary>_pronouns: the speaker words of a line in order (plural forms, then standalone single characters).</summary>
    internal static List<string> Pronouns(string text, IReadOnlyList<(string Wrong, string Right)> pairs)
    {
        var terms = new List<string>();
        foreach (var (_, right) in pairs)
        {
            if (PyText.Length(right) >= 3 && !terms.Contains(right))
            {
                terms.Add(right);
            }
        }
        foreach (string term in new[] { "其他", "其它", "吉他", "自我", "忘我", "无我" })
        {
            if (!terms.Contains(term))
            {
                terms.Add(term);
            }
        }
        text = LongestFirst(terms).Replace(text, "");
        int[] points = PyText.CodePoints(text);
        var found = new List<(int Position, string Token)>();
        int[] masked = (int[])points.Clone();
        foreach (Match m in PluralPronoun().Matches(text))
        {
            int start = CodePointIndex(text, m.Index), length = PyText.Length(m.Value);
            found.Add((start, m.Value));
            for (int i = start; i < start + length; i++)
            {
                masked[i] = '_';
            }
        }
        string[] grammarAfter = ["是", "要", "想", "会", "能", "的", "来", "去", "有", "没", "把",
            "被", "在", "就", "也", "都", "现在", "刚才", "这", "那", "不", "已经", "正在"];
        const string grammarBefore = "给叫让问找帮跟和对是看等向陪替";
        const string singles = "我你他她它咱俺您";
        for (int index = 0; index < masked.Length; index++)
        {
            if (masked[index] > 0xFFFF || !singles.Contains((char)masked[index]))
            {
                continue;
            }
            int before = index > 0 ? points[index - 1] : -1;
            string after = PyText.FromCodePoints(points.Skip(index + 1));
            bool standalone = index == 0
                || PyText.IsSpace(before)
                || before <= 0xFFFF && "，。！？、；：,.!?;:".Contains((char)before)
                || before <= 0xFFFF && grammarBefore.Contains((char)before)
                || grammarAfter.Any(word => after.StartsWith(word, StringComparison.Ordinal));
            if (standalone)
            {
                found.Add((index, char.ConvertFromUtf32(masked[index])));
            }
        }
        return found.OrderBy(f => f.Position).ThenBy(f => f.Token, PyText.CodePointOrder).Select(f => f.Token).ToList();
    }

    private static List<string> Punctuation(string text)
    {
        var result = new List<string>();
        foreach (Rune rune in text.EnumerateRunes())
        {
            UnicodeCategory category = Rune.GetUnicodeCategory(rune);
            if (category is UnicodeCategory.ConnectorPunctuation or UnicodeCategory.DashPunctuation or UnicodeCategory.OpenPunctuation
                or UnicodeCategory.ClosePunctuation or UnicodeCategory.InitialQuotePunctuation or UnicodeCategory.FinalQuotePunctuation
                or UnicodeCategory.OtherPunctuation or UnicodeCategory.MathSymbol or UnicodeCategory.CurrencySymbol
                or UnicodeCategory.ModifierSymbol or UnicodeCategory.OtherSymbol)
            {
                result.Add(rune.ToString());
            }
        }
        return result;
    }

    private static Regex LongestFirst(IEnumerable<string> words)
    {
        // sorted(key=len, reverse=True) is stable: equal lengths keep their order.
        var ordered = words.Select((w, i) => (w, i)).OrderByDescending(x => PyText.Length(x.w)).ThenBy(x => x.i).Select(x => Regex.Escape(x.w));
        return new Regex(string.Join("|", ordered), RegexOptions.CultureInvariant);
    }

    private static List<string> Findall(Regex regex, string text) => regex.Matches(text).Select(m => m.Value).ToList();

    private static int CodePointIndex(string text, int utf16Index) => PyText.Length(text[..utf16Index]);

    [GeneratedRegex(@"\s*←\s*|\s*\|\s*")]
    private static partial Regex GlossarySplit();

    [GeneratedRegex("[,，、]")]
    private static partial Regex WrongSplit();

    [GeneratedRegex(@"\A[\w一-鿿 -]{2,40}\z")]
    private static partial Regex BareTerm();

    [GeneratedRegex(@"\A\s*(?:总结|概括|摘要|修正后|校对后|改写后|本句意思)[：:]")]
    private static partial Regex SummaryPrefix();

    [GeneratedRegex(@"…+|⋯+|\.{3,}|。{3,}")]
    private static partial Regex Ellipsis();

    [GeneratedRegex(@"\d+(?:[.,]\d+)*(?:[%％])?|[零〇一二三四五六七八九十百千万亿两]+")]
    private static partial Regex Numbers();

    [GeneratedRegex(@"\A\s*([^\n：:]{1,20}[：:])")]
    private static partial Regex SpeakerLabel();

    [GeneratedRegex("我们|你们|他们|她们|它们|咱们|俺们|您们|我俩|你俩|他俩|她俩|它俩")]
    private static partial Regex PluralPronoun();
}
