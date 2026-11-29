using System.Text;

namespace SmartCut.Core.Asr;

/// <summary>
/// The deterministic glossary corrections index_video applies after recognition, in its order:
/// index.fix_names (conf/asr_terms.txt), termbase's explicit aliases from conf/terms.txt, the
/// same aliases again through terms.correct_segments when a full term dictionary exists, and
/// proofread's canonical spellings. Only user-maintained "right|wrong,wrong" rules ever
/// rewrite text; full dictionaries are hints, never write authority. Times are untouched.
/// </summary>
public static class TermRules
{
    /// <summary>proofread.DEFAULT_TERMS: the glossary template written when conf/terms.txt is missing.</summary>
    public static readonly string DefaultTerms = string.Join("\n",
    [
        "# 字幕术语表",
        "# 每行：正确写法|错误写法1,错误写法2,...",
        "# 只写正确写法也行（模型会结合上下文判断），但把常见错误列出来效果最好。",
        "# 改完保存即可，不用重启程序。",
        "",
        "水槽无战事|水超乌战士,水槽乌战事,水草无战事,水槽无战士,水槽 吴战士,水槽 战士",
        "子枫|子凤",
        "六氟化铀|六伏化油,六幅化油",
        "富硅岩燃料|韩服硅岩燃料,含氟硅岩燃料,含氟硅岩油燃料,含福归盐油燃料,含福归盐油",
        "液态富硅岩燃料|液态领兵燃料,液态含浮燃料",
        "六氟化硅岩|六伏化硅岩,六伏化硅盐",
        "氟化氢|六伏化氢,六幅化氢",
        "氢氟酸|氢伏酸,氢浮酸",
        "硅岩锭|硅岩定,硅盐定",
        "氧化铀|氧化油",
        "超限算枢|超线算书,超线算数,超线算术,超限算术",
        "量子灌注液|量子关注页,量子关注液",
        "星辉魔法|精灰魔法,星灰魔法,星辉魔发",
        "辐照器|辅照器,浮照器,付照器",
        "下界合金|轻金石,下届合金",
        "氟酸|浮酸,伏酸",
        "硅岩|归岩,龟岩,硅盐",
        "戴斯|带丝,待死",
        "机械动力|机械东西,机械动力学",
        "通用机械|通用机械学,通机械",
        "应用能源|应用能源2,AE2,应用能原",
        "沉浸工程|沉浸攻城,沉浸工程学",
        "格雷科技|格蕾科技,格雷科记",
        "硫酸|流酸,硫算",
        "氧化|养化",
        "冷凝|冷盈",
        "已达研究上限|以达研究上线",
        "闪电装备室|闪电装备是",
        "盈能福鲁伊克斯水晶|银能 弗里克斯水晶,银能弗里克斯水晶",
        "福鲁伊克斯水晶|弗里克斯水晶",
        "高纯福鲁伊克斯水晶|高层弗里克斯水晶",
        "量子锭|量子定",
        "就差青金石了|下清津时了",
        "青金石|氢金石",
        "星辉锭|星辉钉,星辉定",
        "无限量子计算机多线程处理器|限量子计算机多线程处理器",
        "石英|时音",
        "猛猛涨|蒙蒙涨",
        "液态反物质|液态反复制",
        "",
    ]);

    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public static string TermsPath(string home) => Path.Combine(home, "conf", "terms.txt");

    /// <summary>proofread.ensure_terms: writes the template when conf/terms.txt does not exist yet.</summary>
    public static string EnsureTerms(string home)
    {
        string path = TermsPath(home);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (!File.Exists(path))
        {
            // Python writes it in text mode, so on Windows every line ends with CR LF.
            File.WriteAllText(path, DefaultTerms.Replace("\n", "\r\n"), new UTF8Encoding(false));
        }
        return path;
    }

    /// <summary>A file read the way Python's open(encoding="utf-8") reads it: a byte-order mark stays as U+FEFF.</summary>
    private static string ReadKeepingBom(string path)
    {
        byte[] bytes = File.ReadAllBytes(path);
        return StrictUtf8.GetString(bytes);
    }

    /// <summary>Text-mode line iteration: \n, \r\n and \r end a line.</summary>
    private static IEnumerable<string> TextLines(string text) =>
        text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n') is var lines && lines.Length > 0 && lines[^1].Length == 0
            ? lines[..^1]
            : text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');

    /// <summary>
    /// index.fix_names: conf/asr_terms.txt rules "right|wrong,wrong wrong", longest wrong first,
    /// plain replacement, no guessing. Unreadable or missing file: nothing changes.
    /// </summary>
    public static (List<(double Start, double End, string Text)> Segments, int Count) FixNames(string home,
        IReadOnlyList<(double Start, double End, string Text)> segments)
    {
        string path = Path.Combine(home, "conf", "asr_terms.txt");
        var same = segments.ToList();
        if (!File.Exists(path))
        {
            return (same, 0);
        }
        string text;
        try
        {
            text = ReadKeepingBom(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DecoderFallbackException)
        {
            return (same, 0);
        }
        var rules = new List<(string Bad, string Good)>();
        foreach (string raw in Py.SplitLines(text))
        {
            string line = Py.Strip(raw);
            if (line.Length == 0 || line.StartsWith('#') || !line.Contains('|'))
            {
                continue;
            }
            string[] halves = line.Split('|', 2);
            string good = Py.Strip(halves[0]);
            foreach (string piece in SplitOn(halves[1], c => c == ',' || c == '，' || Py.IsSpace(c)))
            {
                string bad = Py.Strip(piece);
                if (good.Length > 0 && bad.Length > 0 && bad != good)
                {
                    rules.Add((bad, good));
                }
            }
        }
        if (rules.Count == 0)
        {
            return (same, 0);
        }
        rules = rules.OrderByDescending(rule => PyText.Length(rule.Bad)).ToList();
        int count = 0;
        var fixedSegments = new List<(double Start, double End, string Text)>();
        foreach ((double start, double end, string sentence) in segments)
        {
            string fixedText = sentence;
            foreach ((string bad, string good) in rules)
            {
                if (fixedText.Contains(bad, StringComparison.Ordinal))
                {
                    count += CountOccurrences(fixedText, bad);
                    fixedText = fixedText.Replace(bad, good, StringComparison.Ordinal);
                }
            }
            fixedSegments.Add((start, end, fixedText));
        }
        return (fixedSegments, count);
    }

    /// <summary>
    /// load_explicit_aliases (termbase and terms share it): "canonical|alias,alias" lines; an alias
    /// claimed by two different canonical spellings is ambiguous and dropped. File order is kept.
    /// </summary>
    public static List<KeyValuePair<string, string>> LoadExplicitAliases(string path)
    {
        string text;
        try
        {
            text = ReadKeepingBom(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
        var order = new List<string>();
        var targets = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (string raw in TextLines(text))
        {
            string line = Py.Strip(raw);
            if (line.Length == 0 || line.StartsWith('#') || !line.Contains('|'))
            {
                continue;
            }
            string[] halves = line.Split('|', 2);
            string canonical = Py.Strip(halves[0]);
            if (canonical.Length == 0)
            {
                continue;
            }
            foreach (string piece in halves[1].Replace('，', ',').Split(','))
            {
                string alias = Py.Strip(piece);
                if (alias.Length > 0 && alias != canonical)
                {
                    if (!targets.TryGetValue(alias, out HashSet<string>? set))
                    {
                        targets[alias] = set = new HashSet<string>(StringComparer.Ordinal);
                        order.Add(alias);
                    }
                    set.Add(canonical);
                }
            }
        }
        return order.Where(alias => targets[alias].Count == 1)
            .Select(alias => new KeyValuePair<string, string>(alias, targets[alias].First()))
            .ToList();
    }

    /// <summary>apply_explicit_aliases: longest alias first, every occurrence replaced, each counted.</summary>
    public static (string Text, List<(string Wrong, string Right)> Fixes) ApplyExplicitAliases(string? text,
        IReadOnlyList<KeyValuePair<string, string>> aliases)
    {
        string result = text ?? "";
        var fixes = new List<(string Wrong, string Right)>();
        foreach ((string wrong, string right) in aliases.OrderByDescending(pair => PyText.Length(pair.Key)))
        {
            if (result.Contains(wrong, StringComparison.Ordinal))
            {
                int count = CountOccurrences(result, wrong);
                result = result.Replace(wrong, right, StringComparison.Ordinal);
                fixes.AddRange(Enumerable.Repeat((wrong, right), count));
            }
        }
        return (result, fixes);
    }

    /// <summary>
    /// terms.load()["terms"] is non-empty: kb/术语_全量.txt or conf/asr_terms.txt (the first that
    /// exists) holds a line of 2–10 characters. Only then does index_video run terms.correct_segments.
    /// </summary>
    public static bool HasTermDictionary(string home)
    {
        foreach (string path in new[] { Path.Combine(home, "kb", "术语_全量.txt"), Path.Combine(home, "conf", "asr_terms.txt") })
        {
            if (!File.Exists(path))
            {
                continue;
            }
            string text;
            try
            {
                text = Encoding.UTF8.GetString(File.ReadAllBytes(path)); // errors="replace"
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return false;
            }
            foreach (string raw in TextLines(text))
            {
                string term = Py.Strip(raw);
                if (term.Length == 0 || term.StartsWith('#'))
                {
                    continue;
                }
                int eq = term.IndexOf('=');
                if (eq >= 0)
                {
                    term = Py.Strip(term[(eq + 1)..]);
                }
                if (PyText.Length(term) is >= 2 and <= 10)
                {
                    return true;
                }
            }
            return false;
        }
        return false;
    }

    /// <summary>proofread.load_terms: [(right, [wrong…])] and the "right ← wrong、wrong" table shown to models.</summary>
    public static (List<(string Right, List<string> Wrongs)> Pairs, string Table) LoadTerms(string home)
    {
        string text = ReadKeepingBom(EnsureTerms(home));
        var pairs = new List<(string Right, List<string> Wrongs)>();
        foreach (string raw in TextLines(text))
        {
            string line = Py.Strip(raw);
            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }
            string right;
            List<string> wrongs;
            if (line.Contains('|'))
            {
                string[] halves = line.Split('|', 2);
                right = Py.Strip(halves[0]);
                wrongs = halves[1].Replace('，', ',').Split(',').Where(w => Py.Strip(w).Length > 0).Select(Py.Strip).ToList();
            }
            else
            {
                right = line;
                wrongs = [];
            }
            if (right.Length > 0)
            {
                pairs.Add((right, wrongs));
            }
        }
        string table = string.Join("\n", pairs.Select(p => p.Wrongs.Count > 0 ? $"{p.Right} ← {string.Join("、", p.Wrongs)}" : p.Right));
        return (pairs, table);
    }

    /// <summary>
    /// proofread.known_pairs_from_table: (wrong, right) from explicit rows only, each right
    /// spelling also paired with itself so a correct name is never partly rewritten.
    /// </summary>
    public static List<(string Wrong, string Right)> KnownPairsFromTable(string table)
    {
        var entries = new List<(string Right, List<string> Wrongs)>();
        foreach (string raw in Py.SplitLines(table))
        {
            string line = Py.Strip(raw);
            if (line.Length == 0 || line.StartsWith('#') || line.StartsWith('【') || line.StartsWith('（'))
            {
                continue;
            }
            int sep = line.IndexOfAny(['←', '|']);
            if (sep >= 0)
            {
                int left = sep;
                while (left > 0 && Py.IsSpace(line[left - 1]))
                {
                    left--;
                }
                int right = sep + 1;
                while (right < line.Length && Py.IsSpace(line[right]))
                {
                    right++;
                }
                entries.Add((line[..left], SplitOn(line[right..], c => c is ',' or '，' or '、').ToList()));
            }
            else if (IsPlainTerm(line))
            {
                entries.Add((line, []));
            }
        }
        var pairs = new List<(string Wrong, string Right)>();
        foreach ((string rawRight, List<string> wrongs) in entries)
        {
            string right = Py.Strip(rawRight);
            if (right.Length == 0)
            {
                continue;
            }
            pairs.Add((right, right));
            foreach (string rawWrong in wrongs)
            {
                string wrong = Py.Strip(rawWrong);
                if (wrong.Length > 0)
                {
                    pairs.Add((wrong, right));
                }
            }
        }
        return pairs.Distinct().ToList();
    }

    // re.fullmatch(r"[\w一-鿿 -]{2,40}", line) with Python's \w.
    private static bool IsPlainTerm(string line)
    {
        int count = 0;
        foreach (Rune rune in line.EnumerateRunes())
        {
            int c = rune.Value;
            if (!(PyText.IsAlnum(c) || c == '_' || (c >= 0x4E00 && c <= 0x9FFF) || c == ' ' || c == '-'))
            {
                return false;
            }
            count++;
        }
        return count is >= 2 and <= 40;
    }

    /// <summary>
    /// proofread._canonical_terms: one left-to-right pass; at each position the longest listed
    /// spelling (wrong or right) is replaced by its canonical form. Ambiguous wrongs are skipped.
    /// </summary>
    public static string CanonicalTerms(string text, IReadOnlyList<(string Wrong, string Right)> pairs)
    {
        var choices = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var order = new List<string>();
        foreach ((string wrong, string right) in pairs)
        {
            if (wrong.Length == 0 || right.Length == 0)
            {
                continue;
            }
            if (!choices.TryGetValue(wrong, out HashSet<string>? set))
            {
                choices[wrong] = set = new HashSet<string>(StringComparer.Ordinal);
                order.Add(wrong);
            }
            set.Add(right);
        }
        List<KeyValuePair<string, string>> mapping = order.Where(w => choices[w].Count == 1)
            .Select(w => new KeyValuePair<string, string>(w, choices[w].First()))
            .OrderByDescending(pair => PyText.Length(pair.Key))
            .ToList();
        if (mapping.Count == 0)
        {
            return text;
        }
        var sb = new StringBuilder();
        int i = 0;
        while (i < text.Length)
        {
            KeyValuePair<string, string>? hit = null;
            foreach (KeyValuePair<string, string> pair in mapping)
            {
                if (string.CompareOrdinal(text, i, pair.Key, 0, pair.Key.Length) == 0 && i + pair.Key.Length <= text.Length)
                {
                    hit = pair;
                    break;
                }
            }
            if (hit is { } found)
            {
                sb.Append(found.Value);
                i += found.Key.Length;
            }
            else
            {
                sb.Append(text[i]);
                i++;
            }
        }
        return sb.ToString();
    }

    /// <summary>
    /// The whole correction block of index_video, applied to the recognised sentences. Each
    /// stage that fails (an unreadable glossary) is skipped, as Python skips it.
    /// </summary>
    public static List<(double Start, double End, string Text)> Apply(string home, IReadOnlyList<(double Start, double End, string Text)> segments,
        Action<string>? log = null)
    {
        log ??= _ => { };
        List<(double Start, double End, string Text)> current = segments.ToList();
        (List<(double Start, double End, string Text)> named, int nameFixes) = FixNames(home, current);
        if (nameFixes > 0)
        {
            current = named;
            log($"人名/系列名纠正 {nameFixes} 处");
        }
        try
        {
            List<KeyValuePair<string, string>> aliases = LoadExplicitAliases(TermsPath(home));
            int total = 0;
            var next = new List<(double Start, double End, string Text)>();
            foreach ((double start, double end, string text) in current)
            {
                (string fixedText, List<(string, string)> fixes) = ApplyExplicitAliases(text, aliases);
                total += fixes.Count;
                next.Add((start, end, fixedText));
            }
            log($"  术语纠错：仅应用 conf/terms.txt 明确别名，纠正 {total} 处");
            if (total > 0)
            {
                current = next;
            }
        }
        catch (DecoderFallbackException ex)
        {
            log($"词库纠错跳过：{ex.Message}");
        }
        try
        {
            if (HasTermDictionary(home))
            {
                var next = new List<(double Start, double End, string Text)>();
                foreach ((double start, double end, string text) in current)
                {
                    string fixedText = text;
                    if (text.Length > 0)
                    {
                        (string corrected, List<(string, string)> fixes) = ApplyExplicitAliases(text, LoadExplicitAliases(TermsPath(home)));
                        if (fixes.Count > 0)
                        {
                            fixedText = corrected;
                        }
                    }
                    next.Add((start, end, fixedText));
                }
                current = next;
            }
        }
        catch (DecoderFallbackException ex)
        {
            log($"拼音纠错跳过：{ex.Message}");
        }
        try
        {
            if (!current.Any(segment => Py.Strip(segment.Text).Length > 0))
            {
                return current; // Python only opens (and creates) the glossary when there is text to check
            }
            (_, string table) = LoadTerms(home);
            List<(string Wrong, string Right)> known = KnownPairsFromTable(table);
            int changes = 0;
            var next = new List<(double Start, double End, string Text)>();
            foreach ((double start, double end, string text) in current)
            {
                string stripped = Py.Strip(text);
                string fixedText = stripped.Length > 0 ? CanonicalTerms(stripped, known) : stripped;
                if (stripped.Length > 0 && fixedText != stripped)
                {
                    changes++;
                    next.Add((start, end, fixedText));
                }
                else
                {
                    next.Add((start, end, text));
                }
            }
            current = next;
            log(changes > 0 ? $"术语规则校对：采用 {changes} 处明确修正" : "术语规则校对：没有发现明确错写");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DecoderFallbackException)
        {
            log($"术语规则校对跳过：{ex.Message}");
        }
        return current;
    }

    private static IEnumerable<string> SplitOn(string text, Func<char, bool> separator)
    {
        // re.split(r"[...]+"): runs of separators split; empty pieces at the ends are kept, as re.split keeps them.
        var piece = new StringBuilder();
        bool inRun = false;
        foreach (char c in text)
        {
            if (separator(c))
            {
                if (!inRun)
                {
                    yield return piece.ToString();
                    piece.Clear();
                }
                inRun = true;
            }
            else
            {
                inRun = false;
                piece.Append(c);
            }
        }
        yield return piece.ToString();
    }

    private static int CountOccurrences(string text, string part)
    {
        int count = 0;
        int at = 0;
        while ((at = text.IndexOf(part, at, StringComparison.Ordinal)) >= 0)
        {
            count++;
            at += part.Length;
        }
        return count;
    }
}
