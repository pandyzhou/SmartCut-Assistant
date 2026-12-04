using System.Text;
using System.Text.RegularExpressions;
using SmartCut.Core;
using SmartCut.Core.Asr;

namespace SmartCut.Llm;

/// <summary>One glossary row: the right spelling, the wrong spellings ASR produces, and its category (the kb file or 自定义).</summary>
public sealed record KbEntry(string Right, IReadOnlyList<string> Wrongs, string Category);

/// <summary>
/// proofread's correction pass: the glossary rules first (conf/terms.txt aliases), then the
/// model corrects batches with read-only context and the per-batch relevant glossary rows,
/// and only corrections that keep the line (same length, speakers, numbers, punctuation) and
/// are glossary substitutions or same-sound one-for-one character fixes are accepted.
/// </summary>
public static partial class Proofreader
{
    public const string PromptHead = """
        你是 Minecraft 科技整合包视频的字幕校对员。

        【术语表】左边是正确写法，右边是语音识别可能出现的错误写法：
        {0}

        【规则】
        1. 把句子里命中术语表的错误写法替换成正确写法。
        2. 结合只读上下文，只改有依据的同音错字；拿不准时保留原文。
        3. 除了改错字，一个字都不要动：不加标点、不改语序、不补全、不删减。
           不删语气词、不删重复字和句尾字，不扩写，不概括，不新增省略号。
           人称、说话人、数字和单位保持原样；专名只能按明确术语表修正。
           普通错字只能一字换一字，而且替换前后读音必须相同；不要改近义词。
        4. 如果某句没错，就原样输出。
        5. 输出格式：每行「编号. 改正后的句子」，编号与输入一一对应，不要任何解释。

        【输入】
        {1}

        【输出】

        """;

    /// <summary>The system prompt Python's Server.complete sends an AI API instead of a raw completion.</summary>
    public const string CompletionSystem = "按输入合同直接续写结果，不要解释或添加前后缀。";

    private static int Len(string text) => PyText.Length(text);

    private static List<string> Wrongs(string text) =>
        text.Replace("，", ",").Split(',').Select(w => Py.Strip(w)).Where(w => w.Length > 0).ToList();

    /// <summary>load_kb: kb/*.txt (sorted), one category per file, "right|wrong,wrong" or a bare right spelling.</summary>
    public static List<KbEntry> LoadKb(string home)
    {
        var entries = new List<KbEntry>();
        string dir = Path.Combine(home, "kb");
        if (!Directory.Exists(dir))
        {
            return entries;
        }
        foreach (string file in Directory.GetFiles(dir).Where(f => f.EndsWith(".txt", StringComparison.Ordinal)).OrderBy(f => Path.GetFileName(f), StringComparer.Ordinal))
        {
            string category = Path.GetFileNameWithoutExtension(file);
            foreach (string raw in File.ReadAllLines(file, Encoding.UTF8))
            {
                string line = Py.Strip(raw);
                if (line.Length == 0 || line.StartsWith('#'))
                {
                    continue;
                }
                string right;
                List<string> wrongs;
                int bar = line.IndexOf('|');
                if (bar >= 0)
                {
                    right = line[..bar];
                    wrongs = Wrongs(line[(bar + 1)..]);
                }
                else
                {
                    right = line;
                    wrongs = [];
                }
                right = Py.Strip(right);
                if (right.Length > 0)
                {
                    entries.Add(new KbEntry(right, wrongs, category));
                }
            }
        }
        return entries;
    }

    /// <summary>load_terms: conf/terms.txt (created from the template when missing) and the table text the model reads.</summary>
    public static (List<(string Right, List<string> Wrongs)> Pairs, string Table) LoadTerms(string home)
    {
        string path = TermRules.EnsureTerms(home);
        var pairs = new List<(string, List<string>)>();
        foreach (string raw in File.ReadAllLines(path, Encoding.UTF8))
        {
            string line = Py.Strip(raw);
            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }
            int bar = line.IndexOf('|');
            string right = bar >= 0 ? Py.Strip(line[..bar]) : line;
            List<string> wrongs = bar >= 0 ? Wrongs(line[(bar + 1)..]) : [];
            if (right.Length > 0)
            {
                pairs.Add((right, wrongs));
            }
        }
        string table = string.Join("\n", pairs.Select(p => p.Item2.Count > 0 ? $"{p.Item1} ← {string.Join("、", p.Item2)}" : p.Item1));
        return (pairs, table);
    }

    /// <summary>load_resources: (table, every wrong spelling, the kb rows plus the user's terms as 自定义).</summary>
    public static (string Table, HashSet<string> WrongSet, List<KbEntry> KbAll) LoadResources(string home)
    {
        var (pairs, table) = LoadTerms(home);
        List<KbEntry> kbAll = [.. LoadKb(home), .. pairs.Select(p => new KbEntry(p.Right, p.Wrongs, "自定义"))];
        return (table, kbAll.SelectMany(e => e.Wrongs).ToHashSet(), kbAll);
    }

    [GeneratedRegex("^[㐀-鿿豈-﫿]+$")]
    private static partial Regex PureCjk();

    [GeneratedRegex("[㐀-鿿豈-﫿]{2,}")]
    private static partial Regex CjkRun();

    /// <summary>
    /// _phonetic_candidates: glossary terms pronounced like transcript fragments of the same length
    /// with at least half the characters already right. Readings are the first per character
    /// (pypinyin's phrase table is not shipped), which matters only for which rows the prompt shows.
    /// </summary>
    private static List<KbEntry> PhoneticCandidates(IReadOnlyList<string> texts, IReadOnlyList<KbEntry> entries, int maxCandidates = 32)
    {
        var index = new Dictionary<string, List<KbEntry>>();
        foreach (KbEntry item in entries)
        {
            string right = Py.Strip(item.Right ?? "");
            int length = Len(right);
            if (length is < 2 or > 8 || !PureCjk().IsMatch(right))
            {
                continue;
            }
            List<string> readings = Pinyin.FirstReadings(right);
            if (readings.Count != length)
            {
                continue;
            }
            string key = length + "|" + string.Join(" ", readings);
            if (!index.TryGetValue(key, out List<KbEntry>? list))
            {
                index[key] = list = [];
            }
            list.Add(item);
        }
        var matches = new Dictionary<string, ((double, int, int) Score, KbEntry Item)>();
        var order = new List<string>();
        foreach (string text in texts)
        {
            foreach (Match run in CjkRun().Matches(text ?? ""))
            {
                int[] points = PyText.CodePoints(run.Value);
                for (int length = 2; length <= Math.Min(8, points.Length); length++)
                {
                    for (int offset = 0; offset + length <= points.Length; offset++)
                    {
                        string fragment = PyText.FromCodePoints(points.Skip(offset).Take(length));
                        string key = length + "|" + string.Join(" ", Pinyin.FirstReadings(fragment));
                        if (!index.TryGetValue(key, out List<KbEntry>? items))
                        {
                            continue;
                        }
                        foreach (KbEntry item in items)
                        {
                            if (item.Right == fragment)
                            {
                                continue;
                            }
                            int[] right = PyText.CodePoints(item.Right);
                            int same = Enumerable.Range(0, Math.Min(length, right.Length)).Count(i => points[offset + i] == right[i]);
                            if (same < Math.Max(1, (length + 1) / 2))
                            {
                                continue;
                            }
                            var score = (same / (double)length, same, length);
                            if (!matches.TryGetValue(item.Right, out var old))
                            {
                                matches[item.Right] = (score, item);
                                order.Add(item.Right);
                            }
                            else if (score.CompareTo(old.Score) > 0)
                            {
                                matches[item.Right] = (score, item);
                            }
                        }
                    }
                }
            }
        }
        return order.Select(k => matches[k]).OrderByDescending(m => m.Score).Take(Math.Max(1, maxCandidates)).Select(m => m.Item).ToList();
    }

    /// <summary>select_entries: the glossary rows this batch may need — literal hits, sound-alikes, then weak hits — up to maxChars.</summary>
    public static (List<KbEntry> Chosen, int Used) SelectEntries(IReadOnlyList<string> texts, IReadOnlyList<KbEntry> entries, int maxChars = 600)
    {
        string blob = string.Concat(texts);
        var strong = new List<KbEntry>();
        var weak = new List<KbEntry>();
        foreach (KbEntry entry in entries)
        {
            bool hit = entry.Wrongs.Any(w => w.Length > 0 && Len(w) >= 2 && blob.Contains(w, StringComparison.Ordinal))
                       || blob.Contains(entry.Right, StringComparison.Ordinal);
            if (hit)
            {
                strong.Add(entry);
                continue;
            }
            foreach (string w in entry.Wrongs)
            {
                if (Len(w) >= 2 && PyText.CodePoints(w).Count(ch => blob.Contains(char.ConvertFromUtf32(ch), StringComparison.Ordinal)) >= 2)
                {
                    weak.Add(entry);
                    break;
                }
            }
        }
        List<KbEntry> phonetic = PhoneticCandidates(texts, entries);
        var chosen = new List<KbEntry>();
        int used = 0;
        var seen = new HashSet<string>();
        foreach (KbEntry item in strong.Concat(phonetic).Concat(weak))
        {
            string key = item.Right + "\u0001" + string.Join("\u0002", item.Wrongs) + "\u0001" + item.Category;
            if (!seen.Add(key))
            {
                continue;
            }
            string line = item.Wrongs.Count > 0 ? $"{item.Right} ← {string.Join("、", item.Wrongs)}" : item.Right;
            if (used + Len(line) > maxChars)
            {
                break;
            }
            chosen.Add(item);
            used += Len(line) + 1;
        }
        return (chosen, used);
    }

    [GeneratedRegex("^[一-鿿]$")]
    private static partial Regex Han();

    /// <summary>accept_correction: trusted glossary changes always; bare same-sound character fixes only when allowed.</summary>
    public static bool AcceptCorrection(string original, string corrected, IReadOnlyList<(string Wrong, string Right)> pairs, bool allowHomophone = false)
    {
        original ??= "";
        corrected ??= "";
        if (original == corrected || ProofreadRules.CorrectionViolation(original, corrected, pairs).Length > 0)
        {
            return false;
        }
        string left = ProofreadRules.CanonicalTerms(original, pairs), right = ProofreadRules.CanonicalTerms(corrected, pairs);
        if (left == right)
        {
            return true;
        }
        if (!allowHomophone)
        {
            return false;
        }
        int[] a = PyText.CodePoints(left), b = PyText.CodePoints(right);
        foreach (var (tag, i1, i2, j1, j2) in new SequenceMatcher(a, b).GetOpcodes())
        {
            if (tag == "equal")
            {
                continue;
            }
            for (int k = 0; k < Math.Min(i2 - i1, j2 - j1); k++)
            {
                int before = a[i1 + k], after = b[j1 + k];
                if (before == after)
                {
                    continue;
                }
                if (!Han().IsMatch(char.ConvertFromUtf32(before)) || !Han().IsMatch(char.ConvertFromUtf32(after)))
                {
                    return false;
                }
                if (!Pinyin.Readings(before).Intersect(Pinyin.Readings(after)).Any())
                {
                    return false;
                }
            }
        }
        return true;
    }

    private static string ContextualInput(IReadOnlyList<(int Id, string Text)> items, IReadOnlyList<(int Id, string Text)> before, IReadOnlyList<(int Id, string Text)> after)
    {
        var chunks = new List<string>();
        if (before.Count > 0)
        {
            chunks.Add("【只读上文（不要输出）】\n" + string.Join("\n", before.Select(r => r.Text)));
        }
        chunks.Add("【待校对（只输出这些编号）】\n" + string.Join("\n", items.Select((r, i) => $"{i + 1}. {r.Text}")));
        if (after.Count > 0)
        {
            chunks.Add("【只读下文（不要输出）】\n" + string.Join("\n", after.Select(r => r.Text)));
        }
        return string.Join("\n\n", chunks);
    }

    private static string Head(string table, string body) => PromptHead.Replace("{0}", table).Replace("{1}", body);

    public static string BuildBatch(IReadOnlyList<(int Id, string Text)> items, string table, IReadOnlyList<(int Id, string Text)> before, IReadOnlyList<(int Id, string Text)> after) =>
        Head(table, ContextualInput(items, before, after));

    /// <summary>build_batch_kb: the prompt with only the glossary rows this batch hits, grouped by category.</summary>
    public static (string Prompt, int Hits, int Used) BuildBatchKb(IReadOnlyList<(int Id, string Text)> items, IReadOnlyList<KbEntry> kbAll,
        IReadOnlyList<(int Id, string Text)> before, IReadOnlyList<(int Id, string Text)> after)
    {
        var (chosen, used) = SelectEntries(before.Concat(items).Concat(after).Select(r => r.Text).ToList(), kbAll);
        string table;
        if (chosen.Count == 0)
        {
            table = "（本批没有命中术语表，只按上下文改明显错字）";
        }
        else
        {
            var byCat = new List<(string Cat, List<string> Lines)>();
            foreach (KbEntry entry in chosen)
            {
                int at = byCat.FindIndex(c => c.Cat == entry.Category);
                if (at < 0)
                {
                    byCat.Add((entry.Category, []));
                    at = byCat.Count - 1;
                }
                byCat[at].Lines.Add(entry.Wrongs.Count > 0 ? $"{entry.Right} ← {string.Join("、", entry.Wrongs)}" : entry.Right);
            }
            table = string.Join("\n", byCat.Select(c => $"【{c.Cat}】\n{string.Join("\n", c.Lines)}"));
        }
        return (Head(table, ContextualInput(items, before, after)), chosen.Count, used);
    }

    [GeneratedRegex(@"^\s*(\d+)\s*[.、,，:：]\s*(.+?)\s*$")]
    private static partial Regex NumberedLine();

    /// <summary>parse_batch: exactly n numbered lines in order, else null.</summary>
    public static List<string>? ParseBatch(string? raw, int n)
    {
        var output = new List<string>();
        foreach (string line in Py.SplitLines(raw ?? ""))
        {
            if (Py.Strip(line).Length == 0)
            {
                continue;
            }
            Match match = NumberedLine().Match(line);
            if (!match.Success)
            {
                return null;
            }
            long idx = 0;
            foreach (char ch in match.Groups[1].Value)
            {
                idx = (idx * 10) + (long)char.GetNumericValue(ch);
            }
            if (idx != output.Count + 1 || idx < 1 || idx > n)
            {
                return null;
            }
            output.Add(match.Groups[2].Value);
        }
        return output.Count == n ? output : null;
    }

    /// <summary>
    /// correct_texts: glossary rules, then batches through <paramref name="complete"/>(prompt, max tokens)
    /// with half-batch retries on a malformed answer. Returns (accepted changes incl. the rule
    /// changes, rejected suggestions), keyed by item id.
    /// </summary>
    public static (Dictionary<int, string> Changes, Dictionary<int, string> LowConfidence) CorrectTexts(IReadOnlyList<(int Id, string Text)> input, string table,
        Func<string, int, string> complete, int batch = 8, IReadOnlyList<KbEntry>? kbAll = null, int context = 4, bool allowContextHomophones = true,
        Action<string>? progress = null, Action<string>? log = null)
    {
        log ??= _ => { };
        var changes = new Dictionary<int, string>();
        var lowconf = new Dictionary<int, string>();
        var ruleChanges = new Dictionary<int, string>();
        int failed = 0, terms = 0, chars = 0, ruleHits = 0;
        context = Math.Max(0, Math.Min(8, context));
        List<(string Wrong, string Right)> knownPairs = ProofreadRules.KnownPairsFromTable(table);
        var items = new List<(int Id, string Text)>();
        foreach (var (id, text) in input)
        {
            string fixedText = ProofreadRules.CanonicalTerms(text, knownPairs);
            if (fixedText != text)
            {
                ruleHits++;
                ruleChanges[id] = fixedText;
            }
            items.Add((id, fixedText));
        }
        if (ruleHits > 0)
        {
            log($"  规则层先替换了 {ruleHits} 处已知错写法（{ruleChanges.Count} 条句子）");
        }
        int total = items.Count;
        string Prompt(List<(int Id, string Text)> chunk, int pos)
        {
            var before = items.Skip(Math.Max(0, pos - context)).Take(pos - Math.Max(0, pos - context)).ToList();
            var after = items.Skip(pos + chunk.Count).Take(context).ToList();
            if (kbAll is { Count: > 0 })
            {
                var (prompt, hits, used) = BuildBatchKb(chunk, kbAll, before, after);
                return prompt;
            }
            return BuildBatch(chunk, table, before, after);
        }
        for (int start = 0; start < total; start += batch)
        {
            var chunk = items.Skip(start).Take(batch).ToList();
            if (kbAll is { Count: > 0 })
            {
                var before = items.Skip(Math.Max(0, start - context)).Take(start - Math.Max(0, start - context)).ToList();
                var after = items.Skip(start + chunk.Count).Take(context).ToList();
                var (_, hits, used) = BuildBatchKb(chunk, kbAll, before, after);
                terms += hits;
                chars = Math.Max(chars, used);
            }
            string raw = complete(Prompt(chunk, start), Math.Min(1024, (120 * chunk.Count) + 120));
            List<string>? got = ParseBatch(raw, chunk.Count);
            if (got is null)
            {
                var retried = new List<string>();
                bool retryOk = chunk.Count > 1;
                int middle = Math.Max(1, chunk.Count / 2);
                for (int offset = 0; offset < chunk.Count; offset += middle)
                {
                    var part = chunk.Skip(offset).Take(middle).ToList();
                    string partRaw = complete(Prompt(part, start + offset), Math.Min(768, (120 * part.Count) + 120));
                    List<string>? partGot = ParseBatch(partRaw, part.Count);
                    if (partGot is null)
                    {
                        retryOk = false;
                        break;
                    }
                    retried.AddRange(partGot);
                }
                got = retryOk && retried.Count == chunk.Count ? retried : chunk.Select(c => c.Text).ToList();
                failed++;
            }
            for (int i = 0; i < chunk.Count; i++)
            {
                var (id, old) = chunk[i];
                string corrected = ProofreadRules.CanonicalTerms(Py.Strip(got[i] ?? ""), knownPairs);
                if (corrected == old)
                {
                    continue;
                }
                if (AcceptCorrection(old, corrected, knownPairs, allowContextHomophones))
                {
                    changes[id] = corrected;
                }
                else
                {
                    lowconf[id] = corrected;
                }
            }
            int done = Math.Min(start + batch, total);
            if (progress is not null)
            {
                int milestone = Math.Max(batch, batch * Math.Max(1, (total + batch - 1) / batch / 10));
                if (done == total || done == chunk.Count || done % milestone < batch)
                {
                    progress($"  字幕校对进度：{done}/{total} 句");
                }
            }
        }
        if (failed > 0)
        {
            log($"  （有 {failed} 批格式异常，已半批重试或保留原文）");
        }
        if (terms > 0)
        {
            log($"  （每批平均注入 {terms / Math.Max(1, (total + batch - 1) / batch)} 条术语，最多占 {chars} 字——不是把整本塞进去）");
        }
        var merged = new Dictionary<int, string>(ruleChanges);
        foreach (var (id, text) in changes)
        {
            merged[id] = text;
        }
        return (merged, lowconf);
    }

    /// <summary>
    /// subtitle_quality.correct_rows: the same conservative contextual pass over temporary ASR
    /// rows (batches of 16, four lines of context). A model failure leaves the text as it was.
    /// </summary>
    public static void CorrectRows(List<Dictionary<string, object?>> rows, string home, Func<IChatModel>? model, Action<string> log)
    {
        if (rows.Count == 0)
        {
            return;
        }
        var (table, _, kbAll) = LoadResources(home);
        IChatModel? chat = null;
        try
        {
            CorrectRows(rows, table, kbAll, model is null ? null : (prompt, tokens) =>
            {
                chat ??= model();
                return chat.Chat(CompletionSystem, prompt, tokens, 0.0);
            }, log);
        }
        finally
        {
            (chat as IDisposable)?.Dispose();
        }
    }

    /// <summary>correct_rows with the glossary given and the model as (prompt, max tokens) → completion (null: no model).</summary>
    public static void CorrectRows(List<Dictionary<string, object?>> rows, string table, IReadOnlyList<KbEntry> kbAll,
        Func<string, int, string>? complete, Action<string> log)
    {
        if (rows.Count == 0)
        {
            return;
        }
        var items = rows.Select((r, i) => (i, PyObj.Truthy(r.GetValueOrDefault("text")) ? PyObj.Str(r["text"]) : "")).ToList();
        var changes = new Dictionary<int, string>();
        try
        {
            if (complete is not null)
            {
                var (accepted, rejected) = CorrectTexts(items, table, complete, 16, kbAll, 4, true, log, log);
                changes = accepted;
                log($"  字幕校对：接受 {accepted.Count} 处，拒绝 {rejected.Count} 处有损/低置信建议");
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not ApiRequestException)
        {
            log("  本地字幕校对不可用，保留原文：" + ex.Message);
        }
        foreach (var (id, text) in changes)
        {
            rows[id]["text"] = text;
        }
    }
}
