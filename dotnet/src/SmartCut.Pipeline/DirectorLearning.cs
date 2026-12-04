using SmartCut.Core;

namespace SmartCut.Pipeline;

/// <summary>
/// autopilot's learning around the director: which partition a task's memories live in, the
/// bounded hints compiled from validated memories (the learned audio guard), the debrief, the
/// candidate lessons recorded after an approved review, and the reward or penalty the final
/// rendered-output review gives them.
/// </summary>
public static class DirectorLearning
{
    private static List<Dictionary<string, object?>> Maps(object? value) => PyObj.Items(value).OfType<Dictionary<string, object?>>().ToList();

    private static string S(Dictionary<string, object?> row, string key) =>
        row.GetValueOrDefault(key) is { } v && PyObj.Truthy(v) ? PyObj.Str(v) : "";

    private static bool Serious(Dictionary<string, object?> row) =>
        PyObj.Truthy(row.GetValueOrDefault("veto")) || S(row, "severity") is "critical" or "major";

    /// <summary>memory_partition: (content type, project id = the source's grandparent folder or its stem).</summary>
    public static (string ContentType, string ProjectId) MemoryPartition(string mode, string source)
    {
        string contentType = mode == "gameplay" ? "game_recording" : "general_video";
        string parentDir = Path.GetDirectoryName(Path.GetDirectoryName(source) ?? "") ?? "";
        // ntpath.basename: a drive root such as D:\ has no name.
        string parent = Path.GetFileName(parentDir);
        return (contentType, parent.Length > 0 ? parent : Path.GetFileNameWithoutExtension(source));
    }

    /// <summary>compile_learning_guidance: the roles' memory ids and the learned audio guard (0.03–0.18 s).</summary>
    public static Dictionary<string, object?> CompileGuidance(IEnumerable<Dictionary<string, object?>> memories, DirectorMemoryStore? store)
    {
        double guard = 0.0;
        var roles = new Dictionary<string, object?>();
        var ids = new List<string>();
        foreach (Dictionary<string, object?> row in memories)
        {
            string memoryId = S(row, "memory_id");
            string role = row.GetValueOrDefault("role") is { } r && PyObj.Truthy(r) ? PyObj.Str(r) : "";
            var content = row.GetValueOrDefault("content") as Dictionary<string, object?> ?? [];
            if (memoryId.Length == 0 || row.GetValueOrDefault("lifecycle") as string is not ("validated" or "active"))
            {
                continue;
            }
            if (roles.GetValueOrDefault(role) is not List<object?> list)
            {
                list = [];
                roles[role] = list;
            }
            list.Add(memoryId);
            string policy = S(content, "policy");
            if (role == "boundary" && policy == "expand_only_then_relisten")
            {
                var guards = new List<double>();
                if (store is not null)
                {
                    try
                    {
                        foreach (Dictionary<string, object?> application in store.Applications(memoryId))
                        {
                            if (application.GetValueOrDefault("outcome") as string != "success")
                            {
                                continue;
                            }
                            object? value = (application.GetValueOrDefault("metadata") as Dictionary<string, object?>)?.GetValueOrDefault("audio_guard_sec");
                            if (value is not null)
                            {
                                guards.Add(PyObj.Float(value)!.Value);
                            }
                        }
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        guards = [];
                    }
                }
                guards.Sort();
                double learned = guards.Count > 0 ? guards[guards.Count / 2] : 0.06;
                guard = Py.Max(guard, Py.Max(0.03, Py.Min(0.18, learned)));
                ids.Add(memoryId);
            }
        }
        return new Dictionary<string, object?>
        {
            ["audio_guard_sec"] = guard,
            ["roles"] = roles,
            ["memory_ids"] = ids.Distinct().Order(StringComparer.Ordinal).Select(i => (object?)i).ToList(),
        };
    }

    /// <summary>build_director_debrief: the verified repair work and the lessons it may teach.</summary>
    public static Dictionary<string, object?> BuildDebrief(Dictionary<string, object?> multimodal, IEnumerable<object?> modifications,
        Dictionary<string, object?>? progressState)
    {
        List<Dictionary<string, object?>> findings = Maps(multimodal.GetValueOrDefault("findings"));
        var mods = modifications.OfType<Dictionary<string, object?>>().ToList();
        var serious = findings.Where(Serious).ToList();
        var audioChanges = mods.Where(r => r.GetValueOrDefault("source") as string == "audio_director").ToList();
        var textChanges = mods.Where(r => r.GetValueOrDefault("source") as string == "text_director").ToList();
        var transitionChanges = mods.Where(r => r.GetValueOrDefault("source") as string == "multimodal_director"
            && r.GetValueOrDefault("action") as string is "apply_transition" or "audio_crossfade" or "transition_guard").ToList();
        var state = progressState ?? [];
        long total = Math.Max(PyObj.Truthy(state.GetValueOrDefault("total")) ? Convert.ToInt64(PyObj.Float(state["total"])) : 0, serious.Count);
        long resolvedRaw = PyObj.Truthy(state.GetValueOrDefault("resolved")) ? Convert.ToInt64(PyObj.Float(state["resolved"])) : 0;
        long resolved = Math.Max(0, Math.Min(total, resolvedRaw));
        var lessons = new List<object?>();
        if (audioChanges.Count > 0 && !findings.Any(r => S(r, "modality") == "audio" && Serious(r)))
        {
            var actions = audioChanges.SelectMany(r => Maps(r.GetValueOrDefault("changes")))
                .Select(c => c.GetValueOrDefault("action")).Where(PyObj.Truthy).Select(PyObj.Str).Distinct().Order(StringComparer.Ordinal);
            lessons.Add(new Dictionary<string, object?>
            {
                ["role"] = "boundary", ["result"] = "candidate", ["rule"] = "只向外扩展问题切口，并在每轮后复听",
                ["evidence"] = "最终听觉审核无否决", ["actions"] = actions.Select(a => (object?)a).ToList(),
            });
        }
        if (textChanges.Count > 0 && !findings.Any(r => S(r, "modality") == "text" && S(r, "type") is "abrupt_start" or "abrupt_end"
                                                       && S(r, "severity") is "critical" or "major"))
        {
            lessons.Add(new Dictionary<string, object?>
            {
                ["role"] = "editor", ["result"] = "candidate", ["rule"] = "同一接缝成组补回上下文，再重新审稿和复听",
                ["evidence"] = "最终没有重大文字断句",
                ["added"] = (long)textChanges.Sum(r => PyObj.Items(r.GetValueOrDefault("added")).Count),
                ["dropped"] = (long)textChanges.Sum(r => PyObj.Items(r.GetValueOrDefault("dropped")).Count),
            });
        }
        if (transitionChanges.Count > 0)
        {
            lessons.Add(new Dictionary<string, object?>
            {
                ["role"] = "renderer", ["result"] = "task_only", ["rule"] = "持续游戏声和普通画面跳变交由转场处理",
                ["evidence"] = "仅保留为当前任务指令，不自动推广",
            });
        }
        return new Dictionary<string, object?>
        {
            ["schema"] = "director_debrief_v1",
            ["outcome"] = PyObj.Truthy(multimodal.GetValueOrDefault("passed")) ? "passed" : "needs_rework",
            ["score"] = (multimodal.GetValueOrDefault("scores") as Dictionary<string, object?>)?.GetValueOrDefault("final"),
            ["issues_discovered"] = total,
            ["issues_resolved"] = resolved,
            ["remaining_serious"] = (long)serious.Count,
            ["repair_rounds"] = new Dictionary<string, object?>
            {
                ["text"] = (long)textChanges.Count, ["audio"] = (long)audioChanges.Count, ["transition"] = (long)transitionChanges.Count,
            },
            ["lessons"] = lessons,
            ["promotion_policy"] = "导演通过后只形成候选；最终成片复审奖励或惩罚，至少两个独立任务成功才晋升可复用经验",
        };
    }

    /// <summary>record_director_learning: candidate lessons from an approved, learning-eligible review (one atomic batch).</summary>
    public static List<string> RecordLearning(DirectorMemoryStore? store, Dictionary<string, object?> config, Dictionary<string, object?> multimodal,
        Dictionary<string, object?> plan, IEnumerable<object?> modifications, string mode, string source, string taskId, string level, Action<string> log)
    {
        if (!PyObj.Truthy(config.GetValueOrDefault("auto_learn", true)) || multimodal.GetValueOrDefault("passed") is not true
            || multimodal.GetValueOrDefault("auto_learning_eligible") is not true || store is null)
        {
            return [];
        }
        var mods = modifications.OfType<Dictionary<string, object?>>().ToList();
        var (contentType, projectId) = MemoryPartition(mode, source);
        var scores = multimodal.GetValueOrDefault("scores") as Dictionary<string, object?> ?? [];
        double Score(string key, double fallback) => PyObj.Truthy(scores.GetValueOrDefault(key)) ? PyObj.Float(scores[key])!.Value : fallback;
        double confidence = Py.Max(0.0, Py.Min(1.0, Py.Min(Score("text", 100.0), Score("audio", 0.0)) / 100.0));
        List<Dictionary<string, object?>> findings = Maps(multimodal.GetValueOrDefault("findings"));
        var refs = new List<string>();
        refs.AddRange(findings.Where(r => PyObj.Truthy(r.GetValueOrDefault("id"))).Select(r => "finding:" + PyObj.Str(r["id"])));
        refs.AddRange(Maps(multimodal.GetValueOrDefault("review_windows")).Where(r => PyObj.Truthy(r.GetValueOrDefault("id"))).Select(r => "review:" + PyObj.Str(r["id"])));
        refs.AddRange(mods.Where(r => r.GetValueOrDefault("source") as string == "audio_director")
            .SelectMany(r => Maps(r.GetValueOrDefault("changes"))).Where(c => PyObj.Truthy(c.GetValueOrDefault("finding_id")))
            .Select(c => "repaired:" + PyObj.Str(c["finding_id"])));
        List<string> sortedRefs = refs.Distinct().Order(StringComparer.Ordinal).ToList();
        string? planSha = PyObj.Truthy(plan.GetValueOrDefault("plan_sha256")) ? PyObj.Str(plan["plan_sha256"]) : null;
        try
        {
            List<string> ids = store.Transaction(() =>
            {
                var result = new List<string>();
                string directorId = store.RecordObservation(mode, contentType, "director", "fact", "多模态导演通过的证据组合",
                    new Dictionary<string, object?> { ["policy"] = "text_audio_equal_visual_secondary" }, confidence, sortedRefs, taskId, planSha,
                    "project", projectId, null, false, "manual");
                result.Add(directorId);
                var relationMeta = new Dictionary<string, object?> { ["task_id"] = taskId, ["level"] = level };
                bool audioRounds = mods.Any(r => r.GetValueOrDefault("source") as string == "audio_director");
                bool unresolvedAudio = findings.Any(r => S(r, "modality") == "audio" && Serious(r));
                if (audioRounds && !unresolvedAudio)
                {
                    string boundaryId = store.RecordObservation(mode, contentType, "boundary", "boundary_rule", "真实音频扩边后通过导演复审",
                        new Dictionary<string, object?> { ["policy"] = "expand_only_then_relisten" }, confidence, sortedRefs, taskId, planSha,
                        "project", projectId, null, false, "manual");
                    result.Add(boundaryId);
                    if (boundaryId != directorId)
                    {
                        store.AddRelation(directorId, boundaryId, "confirms", confidence, relationMeta);
                    }
                }
                bool textRounds = mods.Any(r => r.GetValueOrDefault("source") as string == "text_director"
                    && (PyObj.Truthy(r.GetValueOrDefault("added")) || PyObj.Truthy(r.GetValueOrDefault("dropped"))));
                bool unresolvedText = findings.Any(r => S(r, "modality") == "text" && S(r, "type") is "abrupt_start" or "abrupt_end"
                                                        && S(r, "severity") is "critical" or "major");
                if (textRounds && !unresolvedText)
                {
                    string editorId = store.RecordObservation(mode, contentType, "editor", "continuity_rule", "成组修复文字接缝后通过视听复审",
                        new Dictionary<string, object?> { ["policy"] = "group_same_seam_then_recheck_audio" }, confidence, sortedRefs, taskId, planSha,
                        "project", projectId, null, false, "manual");
                    result.Add(editorId);
                    if (editorId != directorId)
                    {
                        store.AddRelation(directorId, editorId, "confirms", confidence, relationMeta);
                    }
                }
                return result;
            });
            store.Flush();
            return ids;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log("   导演长期记忆写入失败，本次成果不受影响：" + (ex.Message.Length > 120 ? ex.Message[..120] : ex.Message));
            return [];
        }
    }

    /// <summary>_learning_audio_guard: a quarter of the median audio repair distance, 0.03–0.18 s (0.06 without repairs).</summary>
    public static double LearningAudioGuard(Dictionary<string, object?>? plan)
    {
        var deltas = new List<double>();
        foreach (Dictionary<string, object?> row in Maps(plan?.GetValueOrDefault("director_modifications")))
        {
            if (row.GetValueOrDefault("source") as string != "audio_director")
            {
                continue;
            }
            foreach (Dictionary<string, object?> change in Maps(row.GetValueOrDefault("changes")))
            {
                if (PyObj.Float(change.GetValueOrDefault("after")) is double after && PyObj.Float(change.GetValueOrDefault("before")) is double before
                    && change.ContainsKey("after") && change.ContainsKey("before"))
                {
                    deltas.Add(Math.Abs(after - before));
                }
            }
        }
        if (deltas.Count == 0)
        {
            return 0.06;
        }
        deltas.Sort();
        return Py.Round(Py.Max(0.03, Py.Min(0.18, deltas[deltas.Count / 2] * 0.25)), 4);
    }

    /// <summary>_memory_matches_render_failure: whether a failed final review can be blamed on this memory's role.</summary>
    public static bool MatchesRenderFailure(Dictionary<string, object?>? memory, IEnumerable<Dictionary<string, object?>> findings)
    {
        string role = memory is null ? "" : S(memory, "role");
        var rows = findings.ToList();
        var modalities = rows.Select(r => S(r, "modality")).ToHashSet();
        var types = rows.Select(r => S(r, "type")).ToHashSet();
        return role switch
        {
            "director" => true,
            "boundary" => modalities.Contains("audio") && types.Any(k => k.Contains("boundary") || k.Contains("word") || k.Contains("hot_audio")),
            "editor" => modalities.Contains("text") || types.Any(k => k.Contains("timeline")),
            "renderer" => modalities.Contains("visual") || modalities.Contains("container") || types.Any(k => k.Contains("transition") || k.Contains("level_jump")),
            _ => false,
        };
    }

    /// <summary>reinforce_director_learning: reward (or penalise, when attributable) the lessons behind this delivery.</summary>
    public static Dictionary<string, object?> Reinforce(DirectorMemoryStore? store, Dictionary<string, object?> previous,
        Dictionary<string, object?>? renderedQc, bool success, string taskId)
    {
        var audit = previous.GetValueOrDefault("director_multimodal_audit") as Dictionary<string, object?> ?? [];
        object? candidatesValue = PyObj.Truthy(audit.GetValueOrDefault("learning_candidate_ids")) ? audit["learning_candidate_ids"] : audit.GetValueOrDefault("long_term_memory_ids");
        var memoryIds = new List<string>();
        foreach (object? id in PyObj.Items(candidatesValue).Concat(PyObj.Items(audit.GetValueOrDefault("applied_memory_ids"))))
        {
            string text = PyObj.Str(id);
            if (!memoryIds.Contains(text))
            {
                memoryIds.Add(text);
            }
        }
        if (memoryIds.Count == 0 || store is null)
        {
            return Skipped("no_candidates_or_store");
        }
        List<Dictionary<string, object?>> findings = Maps(renderedQc?.GetValueOrDefault("findings"));
        if (!success)
        {
            memoryIds = memoryIds.Where(id =>
            {
                Dictionary<string, object?>? memory;
                try
                {
                    memory = store.Get(id);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    memory = null;
                }
                return MatchesRenderFailure(memory, findings);
            }).ToList();
        }
        if (memoryIds.Count == 0)
        {
            return Skipped("failure_not_attributable");
        }
        var refs = findings.Where(r => PyObj.Truthy(r.GetValueOrDefault("id"))).Select(r => (string?)("render:" + PyObj.Str(r["id"]))).ToList();
        double score = PyObj.Truthy(renderedQc?.GetValueOrDefault("score")) ? PyObj.Float(renderedQc!["score"])!.Value : 0.0;
        double confidence = success ? Py.Max(0.5, Py.Min(1.0, score / 100.0)) : 1.0;
        string? planSha = PyObj.Truthy(previous.GetValueOrDefault("plan_sha256")) ? PyObj.Str(previous["plan_sha256"]) : null;
        var metadata = new Dictionary<string, object?>
        {
            ["rendered_score"] = score,
            ["finding_types"] = findings.Where(r => PyObj.Truthy(r.GetValueOrDefault("type"))).Select(r => PyObj.Str(r["type"])).Distinct()
                .Order(StringComparer.Ordinal).Select(t => (object?)t).ToList(),
            ["audio_guard_sec"] = LearningAudioGuard(previous.GetValueOrDefault("plan") as Dictionary<string, object?> ?? []),
        };
        List<Dictionary<string, object?>> rows = store.Reinforce(memoryIds, taskId, success, planSha, refs, metadata, confidence);
        store.Flush();
        var lifecycles = new Dictionary<string, object?>();
        foreach (Dictionary<string, object?> row in rows)
        {
            string lifecycle = row.GetValueOrDefault("lifecycle") is { } l && PyObj.Truthy(l) ? PyObj.Str(l) : "unknown";
            lifecycles[lifecycle] = (lifecycles.GetValueOrDefault(lifecycle) is long n ? n : 0L) + 1;
        }
        return new Dictionary<string, object?>
        {
            ["status"] = success ? "rewarded" : "penalized",
            ["rewarded"] = success ? (long)memoryIds.Count : 0L,
            ["penalized"] = success ? 0L : (long)memoryIds.Count,
            ["memory_ids"] = memoryIds.Select(i => (object?)i).ToList(),
            ["lifecycles"] = lifecycles,
        };

        static Dictionary<string, object?> Skipped(string reason) => new()
        {
            ["status"] = "skipped", ["rewarded"] = 0L, ["penalized"] = 0L, ["reason"] = reason,
        };
    }
}
