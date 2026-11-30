using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using SmartCut.Core;

namespace SmartCut.Llm;

/// <summary>An answer that breaks its output contract; the message goes back to the model in the repair turn.</summary>
public sealed class ContractException(string message) : Exception(message);

/// <summary>
/// ai_api_contracts: the remote-only output contracts. Each caller is recognised from its
/// prompts (<see cref="Detect"/>), the API gets a role prompt plus the contract instead of
/// the local prompt's own instructions, and <see cref="Validate"/> checks the answer and
/// returns its normal form.
/// </summary>
public static partial class ApiContracts
{
    public const string Schema = "smartcut-api-contracts-v4";

    public const string Policy = "先按绝对时间、逐轨声音和画面证据理解素材，再判断文字。"
        + "保留比例表示有效内容的保留量，百分比越低剪得越多；长时间无台词的等待"
        + "不计入有效内容，禁止为凑时长保留空场。删除与主题无关、重复、跑题、"
        + "无信息的试错和纯等待；保留目标、关键过程、结果及必要过渡，不截断因果链。"
        + "无台词不等于静音，只有明确的关键画面或声音证据才可保留无台词事件。";

    public static readonly IReadOnlyDictionary<string, string> Prompts = new Dictionary<string, string>
    {
        ["writer_read"] = "概括当前批素材。严格输出三行：\n摘要：不超过25字的概括\n"
            + "重要度：1到5的整数\n关键：最多3个当前批已有的U事件ID，以逗号分隔；"
            + "没有关键事件写无。禁止用秒数或本批之外的ID。",
        ["writer_plan"] = "把输入的B段落组织为4到8个连贯章节（输入很少时可更少，最多10章）。"
            + "一章一行：章节编号|开始B段ID|结束B段ID|标题|取舍建议。"
            + "建议只能是全部保留、只留关键、可以大幅删减。B边界必须存在于输入，"
            + "章节按输入时间顺序且不能重叠。最后一行写主线：不超过40字的总结。"
            + "禁止用秒数代替B段ID，不输出Markdown或解释。",
        ["editor_events"] = "仅输出JSON对象：{\"delete_events\":[],\"delete_ranges\":[],"
            + "\"reason\":\"一句话理由\"}。delete_events是U/G事件ID数组，"
            + "delete_ranges是[起始事件ID,终止事件ID]的数组。只允许当前批可写ID，"
            + "前后只读ID不可删除。禁止填写秒数；无删除决定时两个数组都为空。"
            + "safe只是候选余量，不是已经认证的声音边界；不切断词句或重叠发音。",
        ["editor_ranges"] = "输出单个JSON对象：{\"delete_ranges\":[[起点秒,终点秒]],"
            + "\"reason\":\"一句话理由\"}。只能使用输入所示的时间坐标，"
            + "起点终点必须为数值且终点大于起点。不要删第一句。无删除时数组为空。",
        ["editor_step"] = "判断当前PR序列下一步该删的区间，使用输入的当前时间轴秒数。"
            + "输出JSON：{\"delete_ranges\":[[起点秒,终点秒]],\"reason\":\"理由\"}；"
            + "确已完成时输出{\"done\":true,\"reason\":\"完成理由\"}。"
            + "禁止越出当前序列范围，不删开头第一句，不输出键盘操作或Markdown。",
        ["semantic"] = "逐条标注，输入每个编号必须且只能输出一次，格式：编号|类型|段落。"
            + "类型仅speech/laugh/noise/filler，段落仅P或-。物品名、机器名、数字、"
            + "专业词及短句均为speech；filler只限单个语气字；不能凭缺少上下文判噪声。",
        ["proofread"] = "只校正错字和同音词，参考输入术语表；不补写、不改语序、不删句、"
            + "不增标点、不删语气词/重复字/句尾字，不新增省略号，不概括。"
            + "人称、说话人、数字和单位保持原样。每行输出编号. 改正后的句子，编号与待校对输入一一对应，"
            + "只读上下文不得输出。无错原样返回，不输出解释。",
        ["proofread_pipe"] = "只校正转写错字，保留原意、行数、顺序和编号，不补写、删减或改写。"
            + "不删语气词、重复字或句尾字，不新增省略号或总结；人称、说话人、数字不变。"
            + "逐行输出编号|修正后的文字，编号必须与待校对输入一一对应，"
            + "可能不是从1开始。只读上下文不能输出，不加解释或Markdown。",
        ["subtitle_groups"] = "仅输出JSON：{\"groups\":[[1,2],[3]],\"reason\":\"理由\"}。"
            + "每组最多3个连续输入编号，按原顺序分组，每条输入恰好出现一次；"
            + "只合并完整话题，不改写文字，合并字幕不超过20字；时间由程序计算。",
        ["subtitle_fixed"] = "仅输出JSON：{\"fixed\":[\"第1行修正后\",\"第2行修正后\"]}。"
            + "数组长度和输入行数完全一致，顺序不变。只校正同音错字、专有名词、"
            + "禁止删除口头禅/重复字/句尾字，禁止新增省略号、概括、扩写，"
            + "禁止改变人称、说话人、数字、标点，禁止合并、拆行或改动时间。",
        ["director_keep"] = "只输出要保留的已有行号，一行一个数字，不带标点或说明。"
            + "必须维护目标、过程、结果的因果和首段自我介绍。"
            + "当前批完全无有效内容时只输出NONE，不得编造行号。",
        ["director_review"] = "复查已选句是否连贯。无需调整时只输出OK；否则一行一个"
            + "ADD 编号或DROP 编号。编号必须来自输入，禁止解释。",
        ["continuity"] = "判断删除中间内容后前后文是否能听懂。通=话题指代接得上；"
            + "勉强=观众可自行补上少量信息；断=话题突跳或结论缺依据。"
            + "不要把口语省略一律判断。严格输出三行：\n结果：通或勉强或断\n"
            + "理由：20字以内\n缺口：缺失的信息；没有写无。",
        ["intro"] = "识别开场问候、自我介绍及本集目标，只输出对应输入编号，一行一个。"
            + "恰好位于开头的普通解说不算开场；没有开场只输出0。",
        ["boundary"] = "检查剪去中间内容后的语义接缝。能独立听懂只输出OK；"
            + "需向右补留句子输出EXTEND 1到4；被删部分为必要前提输出BACK 1到4。"
            + "仅输出一行，不解释。",
        ["retake"] = "比较A、B是否同一批物品/操作/开场重录，且A未讲完或跑偏而B更完整。"
            + "仅输出JSON：{\"same\":true或false,\"a_abandoned\":true或false,\"why\":\"理由\"}。",
        ["sentence_judge"] = "依据完整性、上下文依赖、节奏、主线相关、口水五条逐句判定。"
            + "只输出JSON数组，每项{\"i\":输入编号,\"keep\":true或false,"
            + "\"rule\":\"1/2/3/4/5/none之一\",\"why\":\"理由\"}。"
            + "每个输入编号按顺序恰好输出一次；保留关键前提，删除重复跑题。",
        ["stage_labels"] = "逐句标记阶段，只输出JSON数组，每项{\"i\":输入编号,\"s\":\"标签\"}。"
            + "标签仅hook/goal/progress/result/tease/other。保持输入编号，可能从0开始，"
            + "每句恰好一次，不得遗漏或增加。",
        ["story_flow"] = "按时间拆成连贯的开场、目标、过程、结果、预告段，只输出JSON数组。"
            + "每项{\"start\":起点秒,\"end\":终点秒,\"type\":\"阶段标签\",\"summary\":\"具体概括\"}。"
            + "标签仅hook/goal/progress/result/tease；按输入时间顺序且首尾衔接，不虚构时间。",
        ["legacy_delete"] = "根据提供的时间轴或转写证据决定删除，不能编造声音、文字或画面。"
            + "仅输出JSON：{\"delete\":[[起点秒,终点秒]],\"reason\":\"一句话理由\"}。"
            + "起止必须是输入坐标内的数值，终点大于起点，没有删除时delete为空。",
        ["chapter_summary"] = "只给出这段内容的具体一句话摘要，不超过25字，不加评价、前后缀或解释。",
    };

    /// <summary>CONTRACT_ROLES: which role prompt each contract travels with.</summary>
    public static readonly IReadOnlyDictionary<string, string> Roles = new Dictionary<string, string>
    {
        ["writer_read"] = "writer", ["writer_plan"] = "writer", ["story_flow"] = "writer",
        ["editor_events"] = "editor", ["editor_ranges"] = "editor", ["editor_step"] = "editor", ["legacy_delete"] = "editor",
        ["semantic"] = "analyst", ["proofread"] = "analyst", ["proofread_pipe"] = "analyst", ["subtitle_groups"] = "analyst",
        ["subtitle_fixed"] = "analyst", ["stage_labels"] = "analyst", ["chapter_summary"] = "analyst",
        ["director_keep"] = "director", ["director_review"] = "director", ["continuity"] = "director", ["intro"] = "director",
        ["boundary"] = "director", ["retake"] = "director", ["sentence_judge"] = "director",
    };

    /// <summary>detect: the contract of a known caller, from its prompts; "" for none.</summary>
    public static string Detect(string? system, string? user)
    {
        string s = system ?? "", u = user ?? "";
        bool S(string x) => s.Contains(x, StringComparison.Ordinal);
        bool U(string x) => u.Contains(x, StringComparison.Ordinal);
        if (S("delete_events"))
        {
            return "editor_events";
        }
        if (S("delete_ranges"))
        {
            return S("\"done\"") ? "editor_step" : "editor_ranges";
        }
        if (S("\"groups\""))
        {
            return "subtitle_groups";
        }
        if (S("\"fixed\""))
        {
            return "subtitle_fixed";
        }
        if (S("\"keep\"") && S("JSON 数组"))
        {
            return "sentence_judge";
        }
        if (U("\"a_abandoned\""))
        {
            return "retake";
        }
        if (U("\"s\": \"标签\""))
        {
            return "stage_labels";
        }
        if (U("\"summary\"") && U("成片结构段"))
        {
            return "story_flow";
        }
        if (S("\"delete\"") && S("JSON"))
        {
            return "legacy_delete";
        }
        if (S("一句话摘要") && S("25 字"))
        {
            return "chapter_summary";
        }
        if (U("摘要：") && U("重要度：") && U("关键："))
        {
            return "writer_read";
        }
        if (U("时间轴段摘要：") && U("开始段B"))
        {
            return "writer_plan";
        }
        if (U("编号|类型|段落"))
        {
            return "semantic";
        }
        if (U("改正后的句子") && U("【输入】"))
        {
            return "proofread";
        }
        if (U("编号|修正后的文字") && U("待校对（只输出这些编号）"))
        {
            return "proofread_pipe";
        }
        if (S("缺口：") && S("结果："))
        {
            return "continuity";
        }
        if (U("EXTEND") && U("BACK"))
        {
            return "boundary";
        }
        if (S("自我介绍") && S("只输出编号"))
        {
            return "intro";
        }
        if (U("ADD") && U("DROP"))
        {
            return "director_review";
        }
        if (U("只输出编号") || U("只输出行号"))
        {
            return "director_keep";
        }
        return "";
    }

    /// <summary>validate: the normal form of a valid answer; <see cref="ContractException"/> with a credential-free reason otherwise.</summary>
    public static string Validate(string key, string? rawText, string? userText)
    {
        string raw = Py.Strip(rawText ?? ""), user = userText ?? "";
        var lines = Py.SplitLines(raw).Select(Py.Strip).Where(l => l.Length > 0).ToList();
        if (key is "sentence_judge" or "stage_labels" or "story_flow")
        {
            object? parsed;
            try
            {
                parsed = Loads(Fences().Replace(raw, ""));
            }
            catch (ContractException)
            {
                throw new ContractException("必须输出合法JSON数组");
            }
            Require(parsed is List<object?> list && list.All(i => i is Dictionary<string, object?>), "JSON必须是对象数组");
            var data = ((List<object?>)parsed!).Cast<Dictionary<string, object?>>().ToList();
            if (key == "story_flow")
            {
                double? previous = null;
                foreach (var item in data)
                {
                    object? a = item.GetValueOrDefault("start"), b = item.GetValueOrDefault("end");
                    bool ok = IsNumber(a) && IsNumber(b) && double.IsFinite(Num(a)) && double.IsFinite(Num(b))
                        && 0 <= Num(a) && Num(a) < Num(b)
                        && item.GetValueOrDefault("type") is "hook" or "goal" or "progress" or "result" or "tease"
                        && item.GetValueOrDefault("summary") is string;
                    Require(ok, "结构段字段或时间无效");
                    Require(previous is null || Math.Abs(Num(a) - previous.Value) < 0.05, "结构段必须按顺序首尾相接");
                    previous = Num(b);
                }
                Require(data.Count > 0, "结构段不能为空");
            }
            else
            {
                var expected = Numbers(Input(user, "台词："));
                Require(data.Count == expected.Count && data.Select((item, i) => PyEquals(item.GetValueOrDefault("i"), expected[i])).All(x => x),
                    "每个输入编号必须按顺序输出且只能输出一次");
                if (key == "sentence_judge")
                {
                    Require(data.All(item => item.GetValueOrDefault("keep") is bool
                        && item.GetValueOrDefault("rule") is "1" or "2" or "3" or "4" or "5" or "none"
                        && item.GetValueOrDefault("why") is string), "逐句审片字段无效");
                }
                else
                {
                    Require(data.All(item => item.GetValueOrDefault("s") is "hook" or "goal" or "progress" or "result" or "tease" or "other"),
                        "阶段标签无效");
                }
            }
            return PyJson.DumpsCompact(parsed);
        }
        if (key.StartsWith("editor_", StringComparison.Ordinal) || key.StartsWith("subtitle_", StringComparison.Ordinal) || key == "json")
        {
            Dictionary<string, object?> data = JsonObject(raw);
            if (key.StartsWith("editor_", StringComparison.Ordinal))
            {
                Require(data.GetValueOrDefault("reason") is string, "缺少字符串reason");
                if (key == "editor_step" && data.GetValueOrDefault("done") is true)
                {
                    Require(!PyObj.Truthy(data.GetValueOrDefault("delete_ranges")), "done与删除区间不能同时生效");
                }
                else if (key == "editor_events")
                {
                    Require(data.GetValueOrDefault("delete_events") is List<object?> && data.GetValueOrDefault("delete_ranges") is List<object?>,
                        "缺少事件删除数组delete_events/delete_ranges");
                    var ids = new List<object?>((List<object?>)data["delete_events"]!);
                    foreach (object? item in (List<object?>)data["delete_ranges"]!)
                    {
                        Require(item is List<object?> { Count: 2 }, "delete_ranges必须是两个事件ID组成的数组");
                        ids.AddRange((List<object?>)item!);
                    }
                    Match auth = WritableIds().Match(user);
                    string source = auth.Success ? auth.Groups[1].Value : user;
                    var allowed = EventIdLoose().Matches(source).Select(m => m.Value.ToUpperInvariant()).ToHashSet();
                    Require(ids.All(v => v is string s && EventIdStrict().IsMatch(s) && allowed.Contains(s)),
                        "删除结果包含未授权事件ID或自由秒数");
                }
                else
                {
                    Require(data.GetValueOrDefault("delete_ranges") is List<object?>, "缺少delete_ranges数组");
                    (double Low, double High)? bounds = null;
                    if (key == "editor_step")
                    {
                        Match total = SequenceTotal().Match(user);
                        if (total.Success)
                        {
                            bounds = (0.0, Float(total.Groups[1].Value));
                        }
                    }
                    else if (key == "editor_ranges")
                    {
                        var rows = BatchRows().Matches(user);
                        if (rows.Count > 0)
                        {
                            bounds = (rows.Min(m => Float(m.Groups[1].Value)), rows.Max(m => Float(m.Groups[2].Value)));
                        }
                    }
                    foreach (object? item in (List<object?>)data["delete_ranges"]!)
                    {
                        Require(item is List<object?> { Count: 2 } pair && pair.All(v => IsNumber(v) && double.IsFinite(Num(v)))
                            && 0 <= Num(pair[0]) && Num(pair[0]) < Num(pair[1]), "删除区间必须是有效的数值起止秒数");
                        var span = (List<object?>)item!;
                        Require(bounds is null || bounds.Value.Low - 0.01 <= Num(span[0]) && Num(span[0]) < Num(span[1]) && Num(span[1]) <= bounds.Value.High + 0.01,
                            "删除区间超出当前批或序列的时间范围");
                    }
                }
            }
            else if (key == "subtitle_groups")
            {
                object? groups = data.GetValueOrDefault("groups");
                Require(groups is List<object?> list && list.All(g => g is List<object?> { Count: >= 1 and <= 3 } group && group.All(v => v is long)),
                    "groups必须由最多3个编号组成");
                var flat = ((List<object?>)groups!).SelectMany(g => (List<object?>)g!).Select(v => (long)v!).ToList();
                Require(flat.SequenceEqual(Numbers(user)), "字幕分组必须按顺序完整覆盖输入且不能重复");
            }
            else if (key == "subtitle_fixed")
            {
                object? fixedValue = data.GetValueOrDefault("fixed");
                var expected = Numbers(user);
                Require(fixedValue is List<object?> list && list.All(v => v is string) && list.Count == expected.Count, "fixed数量必须和输入字幕一致");
                var numbered = new Dictionary<long, string>();
                foreach (string line in Py.SplitLines(user))
                {
                    Match match = FixedRow().Match(line);
                    if (!match.Success)
                    {
                        continue;
                    }
                    string body = match.Groups[2].Value;
                    if (Pipe().IsMatch(body))
                    {
                        body = Py.Strip(Pipe().Split(body)[^1]);
                    }
                    else
                    {
                        body = TimePrefix().Replace(body, "", 1);
                    }
                    numbered[Int(match.Groups[1].Value)] = body;
                }
                var original = expected.Select(n => numbered.TryGetValue(n, out string? text) ? text : null).ToList();
                Require(original.All(v => v is not null), "无法读取待校对的原字幕");
                PreserveRows(original!, ((List<object?>)fixedValue!).Cast<string>().ToList(), user);
            }
            return PyJson.DumpsCompact(data);
        }
        if (key == "legacy_delete")
        {
            Dictionary<string, object?> data = JsonObject(raw);
            // The legacy delete field stays: its parser does not read delete_ranges.
            var canonical = new Dictionary<string, object?>
            {
                ["delete_ranges"] = data.GetValueOrDefault("delete"),
                ["reason"] = data.GetValueOrDefault("reason"),
            };
            Validate("editor_ranges", PyJson.DumpsUnicode(canonical), user);
            return PyJson.DumpsCompact(data);
        }
        if (key == "retake")
        {
            Dictionary<string, object?> data = JsonObject(raw);
            Require(data.GetValueOrDefault("same") is bool && data.GetValueOrDefault("a_abandoned") is bool && data.GetValueOrDefault("why") is string,
                "重录裁决必须包含same/a_abandoned/why");
            return PyJson.DumpsCompact(data);
        }
        switch (key)
        {
            case "writer_read":
            {
                Require(lines.Count == 3 && Full(lines[0], "摘要[：:].+") && Full(lines[1], @"重要度[：:]\s*[1-5]") && Full(lines[2], "关键[：:].*"),
                    "通读结果必须为摘要/重要度/关键三行");
                string body = Py.Strip(Colon().Split(lines[2], 2)[^1]);
                var ids = UnitId().Matches(body).Select(m => m.Value).ToList();
                var allowed = UnitId().Matches(Input(user, "时间轴事件：")).Select(m => m.Value).ToHashSet();
                Require((body is "无" or "" || Full(body, @"U\d+(?:\s*[,，]\s*U\d+){0,2}"))
                    && ids.Count <= 3 && ids.Count == ids.Distinct().Count() && ids.All(allowed.Contains),
                    "关键必须是当前批最多3个U事件ID");
                break;
            }
            case "writer_plan":
            {
                Require(lines.Count > 0 && Full(lines[^1], "主线[：:].+"), "剧本缺少主线");
                var chunks = ChunkIds().Matches(Input(user, "时间轴段摘要：")).Select(m => m.Groups[1].Value).ToList();
                var positions = new Dictionary<string, int>();
                for (int i = 0; i < chunks.Count; i++)
                {
                    positions[chunks[i]] = i;
                }
                Require(lines.Count - 1 is >= 1 and <= 10, "章节数必须为1到10");
                int last = -1;
                for (int index = 1; index < lines.Count; index++)
                {
                    var parts = Pipe().Split(lines[index - 1]).Select(Py.Strip).ToList();
                    Require(parts.Count == 5 && parts[0] == index.ToString(CultureInfo.InvariantCulture) && parts[3].Length > 0
                        && positions.ContainsKey(parts[1]) && positions.ContainsKey(parts[2])
                        && parts[4] is "全部保留" or "只留关键" or "可以大幅删减",
                        "章节必须使用已有B段ID和规定的五列格式");
                    Require(last < positions[parts[1]] && positions[parts[1]] <= positions[parts[2]], "章节边界必须按顺序且不重叠");
                    last = positions[parts[2]];
                }
                break;
            }
            case "semantic" or "proofread" or "proofread_pipe":
            {
                string marker = key == "semantic" ? "台词：" : key == "proofread_pipe" ? "待校对（只输出这些编号）：" : "【待校对（只输出这些编号）】";
                string source = Input(user, marker);
                var expected = Numbers(source);
                string pattern = key == "semantic" ? @"(\d+)\s*[|｜]\s*(speech|laugh|noise|filler)\s*[|｜]\s*([P-])"
                    : key == "proofread_pipe" ? @"(\d+)\s*[|｜]\s*(.+)" : @"(\d+)\s*[.、:：]\s*(.+)";
                var matches = lines.Select(l => FullMatch(l, pattern)).ToList();
                Require(matches.All(m => m is not null) && matches.Select(m => Int(m!.Groups[1].Value)).SequenceEqual(expected) && expected.Count > 0,
                    "每个输入编号必须按顺序输出且只能输出一次");
                if (key != "semantic")
                {
                    string sourcePattern = key == "proofread_pipe" ? @"\s*(\d+)\s*[|｜]\s*(.+?)\s*" : @"\s*(\d+)\s*[.、:：]\s*(.+?)\s*";
                    var originals = new Dictionary<long, string>();
                    foreach (string line in Py.SplitLines(source))
                    {
                        if (FullMatch(line, sourcePattern) is { } m)
                        {
                            originals[Int(m.Groups[1].Value)] = m.Groups[2].Value;
                        }
                    }
                    Require(expected.All(originals.ContainsKey), "无法读取待校对的原字幕");
                    PreserveRows(expected.Select(n => originals[n]).ToList(), matches.Select(m => m!.Groups[2].Value).ToList(), user);
                }
                break;
            }
            case "director_keep" or "director_review":
            {
                var allowed = Numbers(user).ToHashSet();
                if (key == "director_keep" && raw == "NONE")
                {
                    return raw;
                }
                if (key == "director_review" && raw == "OK")
                {
                    return raw;
                }
                string pattern = key == "director_keep" ? @"(\d+)" : @"(?:ADD|DROP)\s+(\d+)";
                var matches = lines.Select(l => FullMatch(l, pattern)).ToList();
                Require(lines.Count > 0 && matches.All(m => m is not null) && matches.All(m => allowed.Contains(Int(m!.Groups[1].Value))),
                    "导演只能返回已有编号或规定的OK/NONE");
                break;
            }
            case "continuity":
                Require(lines.Count == 3 && Full(lines[0], @"结果[：:]\s*(通|勉强|断)") && Full(lines[1], "理由[：:].+") && Full(lines[2], "缺口[：:].+"),
                    "连贯审查必须为结果/理由/缺口三行");
                break;
            case "intro":
            {
                var allowed = Numbers(user).ToHashSet();
                Require(raw == "0" || lines.Count > 0 && lines.All(l => l.All(char.IsDigit) && allowed.Contains(Int(l))),
                    "片头识别只能输出已有编号或0");
                break;
            }
            case "boundary":
                Require(Full(raw, @"OK|(?:EXTEND|BACK)\s+[1-4]"), "接缝审片只能输出OK/EXTEND/BACK");
                break;
            case "chapter_summary":
                Require(lines.Count == 1 && PyText.Length(raw) <= 25, "章节摘要必须是25字内的一句话");
                break;
        }
        return raw;
    }

    /// <summary>json.loads as Python decodes it; <see cref="ContractException"/> where Python raises.</summary>
    internal static object? Loads(string text)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(text);
            return PyObj.FromJson(doc.RootElement);
        }
        catch (Exception ex) when (ex is JsonException or OverflowException or FormatException or ArgumentException)
        {
            throw new ContractException("必须输出单个合法JSON对象");
        }
    }

    /// <summary>_numbers: the leading numbers of numbered input lines ("3. …", "3|…").</summary>
    internal static List<long> Numbers(string text) => NumberedLine().Matches(text).Select(m => Int(m.Groups[1].Value)).ToList();

    private static Dictionary<string, object?> JsonObject(string raw)
    {
        object? value = Loads(Fences().Replace(Py.Strip(raw), ""));
        return value as Dictionary<string, object?> ?? throw new ContractException("JSON顶层必须是对象");
    }

    private static void PreserveRows(IReadOnlyList<string> oldRows, IReadOnlyList<string> newRows, string user)
    {
        Require(oldRows.Count == newRows.Count, "校对输出数量必须与输入一致");
        var rows = Py.SplitLines(user).Where(l => l.Contains('←'));
        var pairs = ProofreadRules.KnownPairsFromTable(string.Join("\n", rows));
        for (int i = 0; i < oldRows.Count; i++)
        {
            string problem = ProofreadRules.CorrectionViolation(oldRows[i], newRows[i], pairs);
            Require(problem.Length == 0, problem);
        }
    }

    private static string Input(string user, string marker)
    {
        int at = user.LastIndexOf(marker, StringComparison.Ordinal);
        return at < 0 ? user : user[(at + marker.Length)..];
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new ContractException(message);
        }
    }

    /// <summary>Python's int == int/float/bool comparison for a decoded JSON value.</summary>
    internal static bool PyEquals(object? value, long number) => value switch
    {
        long l => l == number,
        double d => d == number,
        bool b => (b ? 1 : 0) == number,
        _ => false,
    };

    private static bool IsNumber(object? value) => value is long or double;

    private static double Num(object? value) => value switch
    {
        long l => l,
        double d => d,
        _ => double.NaN,
    };

    private static long Int(string digits) => Py.TryParseInt(digits, out long value) ? value : throw new ContractException("编号无效");

    private static double Float(string digits) => Py.TryParseFloat(digits, out double value) ? value : throw new ContractException("数值无效");

    private static bool Full(string text, string pattern) => FullMatch(text, pattern) is not null;

    private static Match? FullMatch(string text, string pattern)
    {
        Match m = Regex.Match(text, @"\A(?:" + pattern + @")\z", RegexOptions.CultureInvariant);
        return m.Success ? m : null;
    }

    [GeneratedRegex(@"^```(?:json)?\s*|\s*```$", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex Fences();

    [GeneratedRegex(@"^\s*(\d+)\s*[.:：|｜]", RegexOptions.Multiline)]
    private static partial Regex NumberedLine();

    [GeneratedRegex(@"当前批可写事件[^\n]*只允许这些 ID[：:]([^】\n]*)")]
    private static partial Regex WritableIds();

    [GeneratedRegex(@"\b[UG]\d+\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex EventIdLoose();

    [GeneratedRegex(@"\A(?:[UG]\d+)\z")]
    private static partial Regex EventIdStrict();

    [GeneratedRegex(@"序列总长\s*(\d+(?:\.\d+)?)\s*秒")]
    private static partial Regex SequenceTotal();

    [GeneratedRegex(@"^\s*\d+\s+(\d+(?:\.\d+)?)~(\d+(?:\.\d+)?)", RegexOptions.Multiline)]
    private static partial Regex BatchRows();

    [GeneratedRegex(@"\A(?:\s*(\d+)\s*[.、:：|｜]\s*(.+?)\s*)\z")]
    private static partial Regex FixedRow();

    [GeneratedRegex("[|｜]")]
    private static partial Regex Pipe();

    [GeneratedRegex(@"^\s*\d+(?:\.\d+)?\s*[~～-]\s*\d+(?:\.\d+)?\s*")]
    private static partial Regex TimePrefix();

    [GeneratedRegex("[：:]")]
    private static partial Regex Colon();

    [GeneratedRegex(@"\bU\d+\b")]
    private static partial Regex UnitId();

    [GeneratedRegex(@"^\s*(B\d+)\s*/", RegexOptions.Multiline)]
    private static partial Regex ChunkIds();
}
