using System.Text;
using SmartCut.Core;
using SmartCut.Core.Editing;
using SmartCut.Core.Settings;
using SmartCut.Media;

namespace SmartCut.Pipeline;

/// <summary>
/// autopilot's renderer-stage reviews: the per-track audit before mixing, then on the actual
/// output the static delivery review, the seam check-up with its three-axis receipt and gate,
/// and the chapter check-up; a failed review is penalised in the long-term memory and, unless
/// director_strict is on, delivered as a degraded draft with the problems marked; after the
/// BGM is mixed in the final file is reviewed again; a passed delivery rewards the lessons.
/// </summary>
internal sealed class DeliveryReview(string home, string ffmpeg, EditOutcome edit, string taskId, Action<string> log, CancellationToken cancel)
{
    private readonly Dictionary<string, object?> _config = DirectorMemoryConfig.Load(home);
    private readonly List<Dictionary<string, object?>> _degraded = [];

    public List<Dictionary<string, object?>> TrackFindings { get; private set; } = [];

    public Dictionary<string, object?> Qc { get; private set; } = new() { ["status"] = "disabled", ["passed"] = null };

    public string? QcPath { get; private set; }

    public Dictionary<string, object?> Learning { get; private set; } = new()
    {
        ["status"] = "pending_final_review", ["rewarded"] = 0L, ["penalized"] = 0L,
    };

    private bool Enabled(string key) => PyObj.Truthy(_config.GetValueOrDefault(key, true));

    private void AddLog(string message)
    {
        (edit.Logs as List<string>)?.Add(message);
        log("   " + message);
    }

    private static string Cut(string text, int length) => text.Length > length ? text[..length] : text;

    private string PlanKey()
    {
        object? sha = edit.Plan.GetValueOrDefault("plan_sha256");
        string key = PyObj.Truthy(sha) ? PyObj.Str(sha) : taskId;
        return key[..Math.Min(16, key.Length)];
    }

    private List<object?> Words() => edit.Index.Words().Select(w => (object?)new Dictionary<string, object?>
    {
        ["id"] = w.Id, ["start"] = w.Start, ["end"] = w.End, ["text"] = w.Text, ["probability"] = w.Confidence, ["source_track"] = w.Track,
    }).ToList();

    /// <summary>track_audit before rendering: each selected track on its own, from the source's shared PCM.</summary>
    public void AuditTracks(IReadOnlyList<Interval> spans)
    {
        if (!Enabled("track_audit_enabled"))
        {
            return;
        }
        try
        {
            var selected = edit.SelectedTracks.ToHashSet();
            var kinds = new Dictionary<string, object?>();
            foreach (var (key, value) in edit.Index.TrackKinds ?? [])
            {
                string digits = key.TrimStart('-');
                if (digits.Length > 0 && digits.All(char.IsAsciiDigit) && int.TryParse(key, out int track) && selected.Contains(track))
                {
                    kinds[key] = value;
                }
            }
            if (kinds.Count == 0)
            {
                return;
            }
            log($"   逐轨审核：{kinds.Count} 条轨各自检查（合成前）…");
            List<int> tracks = kinds.Keys.Select(int.Parse).ToList();
            using var audio = new AudioEvidence(edit.Source, tracks, ffmpeg, cancel: cancel);
            TrackFindings = TrackAudit.Audit(kinds, spans.Select(s => (s.Start, s.End)).ToList(),
                track => (audio.ReviewSamples(track, 0.0, audio.Duration(track)), AudioEvidence.SampleRate));
            Dictionary<string, object?> summary = TrackAudit.Summarize(TrackFindings);
            foreach (var (name, count) in ((Dictionary<string, object?>)summary["by_track"]!).OrderBy(p => p.Key, StringComparer.Ordinal))
            {
                AddLog($"     {name}：{count} 个问题");
            }
            if ((long)summary["critical"]! > 0)
            {
                string kindsText = string.Join("、", ((Dictionary<string, object?>)summary["by_kind"]!).Select(p => $"{p.Key}×{p.Value}"));
                log($"   逐轨审核：{summary["critical"]} 个严重问题（{kindsText}）");
            }
            else
            {
                log($"   逐轨审核：{summary["count"]} 个问题，无阻断项");
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            AddLog("   逐轨审核跳过：" + Cut(ex.Message, 80));
        }
    }

    private Dictionary<string, object?> ReviewFile(RenderResult result, bool afterBgm)
    {
        object? legacy = result.Timeline.Select(r => (object?)new List<object?> { r.OutputStart, r.SourceStart, r.Duration }).ToList();
        Dictionary<string, object?> sequence = result.SequenceTimeline.ToPython();
        double expected = result.SequenceTimeline.Duration;
        string dir = Path.Combine(edit.IndexDir, "rendered_output_qc", PlanKey());
        int maxNodes = (int)(PyObj.Float(_config.GetValueOrDefault("rendered_review_max_nodes")) ?? 12);
        return RenderedReview.Review(result.Output, legacy, sequence, Words(), PyObj.Items(edit.Index.Data.GetValueOrDefault("segments")),
            result.ChapterRanges, expected != 0 ? expected : null,
            afterBgm ? [0] : edit.SelectedTracks, afterBgm || edit.Index.AudioStreams.Count > 0,
            afterBgm ? Path.Combine(dir, "post_bgm") : dir, maxNodes, ffmpeg, cancel);
    }

    private Dictionary<string, object?> Previous() => new()
    {
        ["director_multimodal_audit"] = edit.Index.Data.GetValueOrDefault("director_multimodal_audit"),
        ["plan_sha256"] = edit.Plan.GetValueOrDefault("plan_sha256"),
        ["plan"] = edit.Plan,
    };

    private Dictionary<string, object?> Reinforce(Dictionary<string, object?> report, bool success)
    {
        if (!Enabled("enabled"))
        {
            return new Dictionary<string, object?> { ["status"] = "skipped", ["rewarded"] = 0L, ["penalized"] = 0L, ["reason"] = "no_candidates_or_store" };
        }
        using DirectorMemoryStore store = DirectorMemoryStore.Open(_config, home);
        return DirectorLearning.Reinforce(store, Previous(), report, success, taskId);
    }

    private void Write()
    {
        if (QcPath is null)
        {
            return;
        }
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(QcPath)!);
            string temp = QcPath + ".tmp";
            File.WriteAllText(temp, PyJson.DumpsIndented(Qc, 2), new UTF8Encoding(false));
            File.Move(temp, QcPath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log("   成片复审报告写盘失败：" + Cut(ex.Message, 80));
        }
    }

    /// <summary>block_failed_rendered_review: penalise, save, then stop (strict) or deliver degraded with the problems marked.</summary>
    private void Block(string message, string phase)
    {
        var report = new Dictionary<string, object?>(Qc) { ["status"] = "needs_rework", ["delivery_blocked"] = true, ["failure_phase"] = phase };
        Dictionary<string, object?> reinforcement;
        try
        {
            reinforcement = Reinforce(report, false);
            if (reinforcement.GetValueOrDefault("penalized") is long penalized && penalized > 0)
            {
                log($"   导演学习：最终成片复审失败，已对 {penalized} 条相关经验记录负反馈");
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            reinforcement = new Dictionary<string, object?>
            {
                ["status"] = "error", ["rewarded"] = 0L, ["penalized"] = 0L, ["reason"] = $"{ex.GetType().Name}: {Cut(ex.Message, 160)}",
            };
            log("   导演学习负反馈保存失败（仍阻断交付）：" + Cut(ex.Message, 120));
        }
        report["learning_reinforcement"] = reinforcement;
        Qc = report;
        Write();
        if (DirectorRun.StrictMode(home))
        {
            throw new DirectorReviewFailed($"{message}，失败报告已原子保存：{QcPath}");
        }
        report["delivery_blocked"] = false;
        report["degraded_delivered"] = true;
        _degraded.Add(new Dictionary<string, object?>
        {
            ["phase"] = phase, ["message"] = message, ["score"] = PyObj.Float(report.GetValueOrDefault("score")) ?? 0.0,
            ["veto"] = report.GetValueOrDefault("veto_count") ?? 0L, ["major"] = report.GetValueOrDefault("major_issues") ?? 0L, ["report"] = QcPath,
        });
        Write();
        log($"   成片复审未通过（{message}）：按降级照常出片，问题已标记在报告");
    }

    /// <summary>The reviews of the rendered file before the BGM goes in.</summary>
    public void Review(RenderResult result)
    {
        var qc = new Dictionary<string, object?> { ["status"] = "disabled", ["passed"] = null };
        if (!Enabled("rendered_review_enabled"))
        {
            qc["track_findings"] = TrackFindings.Select(f => (object?)f).ToList();
            Qc = qc;
            return;
        }
        log("   交付复审：实际复听输出音轨并检查最终画面接缝…");
        qc = ReviewFile(result, afterBgm: false);
        qc["track_findings"] = TrackFindings.Select(f => (object?)f).ToList();
        qc["status"] = qc["passed"] is true ? "passed" : "needs_rework";
        if (Enabled("seam_review_enabled"))
        {
            log("   接缝体检：逐处比对声音与画面连续性…");
            try
            {
                List<double> smooth = result.SeamKinds.Where(s => s.Kind == "smooth").Select(s => s.At).ToList();
                List<Dictionary<string, object?>> seams = RenderedReview.ScoreSeams(result.Output, result.Timeline, smooth, ffmpeg, cancel);
                double gate = PyObj.Truthy(_config.GetValueOrDefault("seam_review_gate")) ? PyObj.Float(_config["seam_review_gate"]) ?? 0.45 : 0.45;
                Dictionary<string, object?> summary = SeamContinuity.Summarize(seams, gate);
                qc["seams"] = summary;
                try
                {
                    var points = seams.Select(r => PyObj.Float(r.GetValueOrDefault("at")) ?? 0.0).ToList();
                    Dictionary<string, object?> receipt = RenderedReview.CoordsReceipt(result.Output, points, ffmpeg, home,
                        new Dictionary<string, object?> { ["source"] = edit.Index.Data.GetValueOrDefault("source"), ["spans"] = (long)edit.Spans.Count }, cancel);
                    string receiptPath = RenderedReview.WriteReceipt(receipt, Path.Combine(edit.IndexDir, "coords_report.json"));
                    Dictionary<string, object?> verdict = CoordsReport.Verdict(receipt, CoordsReport.Limits(home));
                    var sum = (Dictionary<string, object?>)receipt["summary"]!;
                    var rel = (Dictionary<string, object?>)sum["relative"]!;
                    qc["coords"] = sum;
                    qc["coords_gate"] = verdict;
                    qc["coords_report"] = receiptPath;
                    log($"   三轴回执：{sum["total"]} 处接缝，绿 {sum["green"]} / 黄 {sum["yellow"]} / 红 {sum["red"]}"
                        + $"（严格超限 {Py.FormatFixed((PyObj.Float(sum["over_ratio"]) ?? 0) * 100, 0)}%；相对超标 {Py.FormatFixed((PyObj.Float(rel["over_ratio"]) ?? 0) * 100, 0)}%，"
                        + $"P90 {Py.FormatFixed(PyObj.Float(rel["p90_db"]) ?? 0, 1)}dB；P0 {sum["p0"]} 处）");
                    if (verdict["passed"] is not true)
                    {
                        log($"   Q3 交付闸：不过（{(PyObj.Truthy(verdict["reason"]) ? verdict["reason"] : "超标")}）");
                    }
                    else
                    {
                        var limits = (Dictionary<string, object?>)verdict["limits"]!;
                        log($"   Q3 交付闸：通过（相对超标上限 {Py.FormatFixed((PyObj.Float(limits["relative_over"]) ?? 0) * 100, 0)}%，P0 上限 {limits["p0"]}）");
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    qc["coords_gate"] = new Dictionary<string, object?> { ["passed"] = false, ["reason"] = "回执生成失败：" + Cut(ex.Message, 80) };
                    AddLog("   三轴回执失败（按不通过处理）：" + Cut(ex.Message, 100));
                }
                if ((long)summary["count"]! > 0)
                {
                    var worst = PyObj.Items(summary["worst"]).OfType<Dictionary<string, object?>>().ToList();
                    if ((long)summary["bad"]! > 0)
                    {
                        string tail = worst.Count > 0 ? $"，最低 {Py.FormatFixed(PyObj.Float(worst[0]["total"]) ?? 0, 2)} 分 @ {Py.FormatFixed(PyObj.Float(worst[0]["at"]) ?? 0, 1)} 秒" : "";
                        log($"   接缝体检：{summary["bad"]} 处偏卡（阈值 {Py.FormatFixed(gate, 2)}）{tail}");
                        foreach (Dictionary<string, object?> row in worst.Take(5))
                        {
                            if ((PyObj.Float(row["total"]) ?? 0) >= gate)
                            {
                                continue;
                            }
                            var detail = row.GetValueOrDefault("audio_detail") as Dictionary<string, object?> ?? [];
                            bool natural = detail.GetValueOrDefault("natural_pause") is not false;
                            log($"     卡 {Py.FormatFixed(PyObj.Float(row["at"]) ?? 0, 1)} 秒：声音 {Py.FormatFixed(PyObj.Float(row["audio"]) ?? 0, 2)} / 画面 {Py.FormatFixed(PyObj.Float(row["visual"]) ?? 0, 2)}（{(natural ? "自然停顿" : "人声收尾但背景声断开")}）");
                        }
                    }
                    else
                    {
                        log($"   接缝体检：{summary["count"]} 处全部顺畅");
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log("   接缝体检失败（不影响交付）：" + Cut(ex.Message, 120));
            }
        }
        if (Enabled("paragraph_review_enabled"))
        {
            try
            {
                var sections = PyObj.Items((edit.Index.Data.GetValueOrDefault("script") as Dictionary<string, object?>)?.GetValueOrDefault("sections"));
                Dictionary<string, object?> para = ParagraphQc.Summarize(sections, edit.Spans);
                qc["paragraphs"] = para;
                var rows = PyObj.Items(para["chapters"]).OfType<Dictionary<string, object?>>().ToList();
                if (rows.Count > 0)
                {
                    log($"   段落体检：{rows.Count} 章，保留 {Py.FormatFixed(rows.Min(r => (double)r["ratio"]!) * 100, 0)}%~{Py.FormatFixed(rows.Max(r => (double)r["ratio"]!) * 100, 0)}%");
                }
                foreach (Dictionary<string, object?> row in PyObj.Items(para["thin"]).OfType<Dictionary<string, object?>>())
                {
                    log($"     第{row["index"]}章「{row["title"]}」只留了 {Py.FormatFixed((double)row["ratio"]! * 100, 0)}%，可能讲不完");
                }
                foreach (Dictionary<string, object?> row in PyObj.Items(para["vanished"]).OfType<Dictionary<string, object?>>())
                {
                    log($"     整章消失：第{row["index"]}章「{row["title"]}」");
                }
                foreach (Dictionary<string, object?> row in PyObj.Items(para["jumps"]).OfType<Dictionary<string, object?>>())
                {
                    log($"     第{row["index"]}章「{row["title"]}」章内最大跳跃 {Py.FormatFixed((double)row["biggest"]!, 0)} 秒");
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log("   段落体检失败（不影响交付）：" + Cut(ex.Message, 120));
            }
        }
        Qc = qc;
        QcPath = Path.Combine(edit.IndexDir, "rendered_output_qc", PlanKey(), "rendered_output_qc.json");
        Write();
        var coordsGate = qc.GetValueOrDefault("coords_gate") as Dictionary<string, object?> ?? [];
        bool coordsOk = coordsGate.GetValueOrDefault("passed", true) is not false;
        if (qc["passed"] is not true || !coordsOk)
        {
            string why = qc["passed"] is not true
                ? $"静态复审未通过（得分 {Py.FormatFixed(PyObj.Float(qc.GetValueOrDefault("score")) ?? 0, 1)}，否决 {qc.GetValueOrDefault("veto_count") ?? 0L}，重大问题 {qc.GetValueOrDefault("major_issues") ?? 0L}）"
                : $"三轴交付闸未通过（{(PyObj.Truthy(coordsGate.GetValueOrDefault("reason")) ? coordsGate["reason"] : "超限率高")}）";
            Block("实际成片复审未通过：" + why, "pre_bgm");
        }
        else
        {
            log($"   交付复审：通过 {Py.FormatFixed(PyObj.Float(qc.GetValueOrDefault("score")) ?? 0, 1)} 分（听觉、视觉和词级时间线证据齐全）");
        }
    }

    private static Dictionary<string, object?> Bgm(BgmResult bgm) => new()
    {
        ["track"] = bgm.Track, ["start"] = bgm.Start, ["length"] = bgm.Length, ["level_db"] = bgm.LevelDb,
    };

    /// <summary>After the BGM is mixed into the file in place: review the final mixed track again.</summary>
    public void ReviewAfterBgm(RenderResult result, BgmResult bgm)
    {
        Qc["bgm"] = Bgm(bgm);
        if (!Enabled("rendered_review_enabled"))
        {
            return;
        }
        Dictionary<string, object?> pre = Qc;
        Dictionary<string, object?> post = ReviewFile(result, afterBgm: true);
        post["status"] = post["passed"] is true ? "passed" : "needs_rework";
        post["bgm"] = Bgm(bgm);
        post["pre_bgm"] = new Dictionary<string, object?>
        {
            ["passed"] = pre.GetValueOrDefault("passed"), ["score"] = pre.GetValueOrDefault("score"), ["sequence_revision"] = pre.GetValueOrDefault("sequence_revision"),
        };
        Qc = post;
        if (post["passed"] is not true)
        {
            Block($"BGM 混音后的最终成片复审未通过（得分 {Py.FormatFixed(PyObj.Float(post.GetValueOrDefault("score")) ?? 0, 1)}，否决 {post.GetValueOrDefault("veto_count") ?? 0L}）", "post_bgm");
        }
        else
        {
            log($"   加 BGM 后复审：最终混合音轨通过 {Py.FormatFixed(PyObj.Float(post.GetValueOrDefault("score")) ?? 0, 1)} 分");
        }
    }

    /// <summary>Save the final report; a passed, undegraded delivery rewards the lessons behind it.</summary>
    public void Finish()
    {
        Write();
        if (Qc.GetValueOrDefault("status") as string == "disabled")
        {
            return;
        }
        if (Qc.GetValueOrDefault("passed") is true && _degraded.Count == 0)
        {
            try
            {
                Learning = Reinforce(Qc, true);
                if (Learning.GetValueOrDefault("rewarded") is long rewarded && rewarded > 0)
                {
                    log($"   导演学习：成片验证通过，奖励 {rewarded} 条经验；重复成功后才会晋升");
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log("   导演学习奖励保存失败（不影响已通过成片）：" + Cut(ex.Message, 120));
            }
        }
        else
        {
            Learning = Qc.GetValueOrDefault("learning_reinforcement") as Dictionary<string, object?> ?? new Dictionary<string, object?>
            {
                ["status"] = "skipped", ["rewarded"] = 0L, ["penalized"] = 0L, ["reason"] = "review_not_passed",
            };
        }
    }
}
