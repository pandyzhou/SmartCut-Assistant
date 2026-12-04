using System.Security.Cryptography;
using System.Text;

namespace SmartCut.Core.Editing;

/// <summary>
/// director_issue_ledger: one entry per real problem across repeated scoped reviews. An issue's
/// identity is its explicit key, else its cut anchor (track, kind, side), else its sentences,
/// never the finding id or wording. A scope closes an issue only after a complete review that
/// covered it and no longer reports it; an issue shared by scopes stays open until each closes it.
/// Entries and the snapshot are the dicts Python stores.
/// </summary>
public sealed class DirectorIssueLedger
{
    public const string Schema = "director_issue_ledger_v1";
    public const int Version = 1;
    private const string Open = "open";

    private static readonly Dictionary<string, int> Rank = new() { ["info"] = 0, ["minor"] = 1, ["major"] = 2, ["critical"] = 3 };

    private readonly Dictionary<string, Dictionary<string, object?>> _entries = [];
    private Dictionary<string, object?> _scopes = [];
    private long _sequence;
    private object? _revision;

    public DirectorIssueLedger(Dictionary<string, object?>? snapshot = null)
    {
        if (snapshot is null)
        {
            return;
        }
        if (snapshot.GetValueOrDefault("schema") as string != Schema)
        {
            throw new InvalidDataException("unsupported director issue ledger schema");
        }
        foreach (Dictionary<string, object?> row in PyObj.Items(snapshot.GetValueOrDefault("entries")).OfType<Dictionary<string, object?>>())
        {
            _entries[PyObj.Str(row["issue_id"])] = (Dictionary<string, object?>)Copy(row)!;
        }
        _scopes = Copy(snapshot.GetValueOrDefault("scopes")) as Dictionary<string, object?> ?? [];
        _sequence = (long)(PyObj.Float(snapshot.GetValueOrDefault("sequence")) ?? 0);
        _revision = snapshot.GetValueOrDefault("revision");
    }

    /// <summary>copy.deepcopy for JSON-shaped values.</summary>
    public static object? Copy(object? value) => value switch
    {
        Dictionary<string, object?> map => map.ToDictionary(p => p.Key, p => (object?)Copy(p.Value)),
        List<object?> list => list.Select(v => (object?)Copy(v)).ToList(),
        _ => value,
    };

    private static string Json(object? value) => PyJson.DumpsCanonical(value);

    private static List<object?> Values(object? value) => value switch
    {
        null => [],
        string or long or int or double => [value],
        List<object?> list => list.ToList(),
        _ => [value],
    };

    private static string S(object? value) => PyObj.Str(value);

    private static string Side(Dictionary<string, object?> finding)
    {
        object? raw = PyObj.Truthy(finding.GetValueOrDefault("side")) ? finding["side"] : finding.GetValueOrDefault("review_kind");
        string side = PyObj.Truthy(raw) ? S(raw) : "";
        if (side is "start" or "cut_start" or "in" or "head")
        {
            return "start";
        }
        if (side is "end" or "cut_end" or "out" or "tail")
        {
            return "end";
        }
        string kind = PyObj.Truthy(finding.GetValueOrDefault("type")) ? S(finding["type"]) : "";
        string action = PyObj.Truthy(finding.GetValueOrDefault("action")) ? S(finding["action"]) : "";
        if (kind == "speech_cut_start" || action == "expand_start")
        {
            return "start";
        }
        if (kind is "speech_cut_end" or "important_audio_tail" || action == "expand_end")
        {
            return "end";
        }
        return side;
    }

    private static string Track(Dictionary<string, object?> finding)
    {
        foreach (string field in new[] { "track_id", "source_track", "track" })
        {
            if (finding.GetValueOrDefault(field) is { } value)
            {
                return S(value);
            }
        }
        IEnumerable<string> tracks = PyObj.Items(finding.GetValueOrDefault("evidence_refs")).Select(S)
            .Where(r => r.StartsWith("audio:", StringComparison.Ordinal)).Select(r => r[6..]);
        return string.Join(",", tracks.Distinct().Order(StringComparer.Ordinal));
    }

    private static string Kind(Dictionary<string, object?> finding)
    {
        object? raw = PyObj.Truthy(finding.GetValueOrDefault("issue_type")) ? finding["issue_type"] : finding.GetValueOrDefault("type");
        string kind = PyObj.Truthy(raw) ? S(raw) : "unknown";
        return kind is "speech_cut_start" or "speech_cut_end" or "unconfirmed_boundary_activity" ? "speech_boundary" : kind;
    }

    private static bool Blocking(Dictionary<string, object?> finding) =>
        PyObj.Truthy(finding.GetValueOrDefault("veto")) || finding.GetValueOrDefault("severity") as string is "major" or "critical";

    private static List<object?> Identity(Dictionary<string, object?> finding)
    {
        object? explicitKey = finding.GetValueOrDefault("issue_key");
        if (explicitKey is not null && !(explicitKey is string { Length: 0 }))
        {
            return ["explicit", explicitKey];
        }
        string modality = PyObj.Truthy(finding.GetValueOrDefault("modality")) ? S(finding["modality"]) : "";
        object? anchor = finding.GetValueOrDefault("anchor_key");
        if (anchor is not null && !(anchor is string { Length: 0 }))
        {
            return ["anchor", modality, anchor, Track(finding), Kind(finding), Side(finding)];
        }
        // sorted(set(...), key=str): distinct by value, ordered by str().
        List<object?> indices = Values(finding.GetValueOrDefault("indices")).DistinctBy(Json).OrderBy(S, StringComparer.Ordinal).ToList();
        List<object?> events = Values(finding.GetValueOrDefault("event_ids")).Select(S).Distinct().Order(StringComparer.Ordinal).Select(v => (object?)v).ToList();
        List<object?> refs = PyObj.Items(finding.GetValueOrDefault("evidence_refs")).Select(S)
            .Where(r => !(r.StartsWith("text_issue:", StringComparison.Ordinal) || r.StartsWith("review:", StringComparison.Ordinal)
                          || r.StartsWith("source_timeline:", StringComparison.Ordinal) || r.StartsWith("timeline:", StringComparison.Ordinal)))
            .Distinct().Order(StringComparer.Ordinal).Select(r => (object?)r).ToList();
        if (modality == "text" || indices.Count > 0 || events.Count > 0)
        {
            object? action = finding.GetValueOrDefault("action");
            return ["text", Kind(finding), PyObj.Truthy(action) ? S(action) : "", indices, events,
                indices.Count > 0 || events.Count > 0 ? new List<object?>() : refs];
        }
        return ["evidence", modality, Kind(finding), Track(finding), Side(finding), refs, finding.GetValueOrDefault("source_interval")];
    }

    /// <summary>issue_id_for: "issue_" and 20 hex digits of the identity's SHA-256.</summary>
    public static string IssueIdFor(Dictionary<string, object?> finding) =>
        "issue_" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Json(Identity(finding)))))[..20];

    private static bool Covered(Dictionary<string, object?> entry, object? coverage)
    {
        if (coverage is null || coverage is true || coverage is "all")
        {
            return true;
        }
        if (coverage is false)
        {
            return false;
        }
        if (coverage is Dictionary<string, object?> map)
        {
            if (map.GetValueOrDefault("all") is true)
            {
                return true;
            }
            if (Values(map.GetValueOrDefault("issue_ids")).Select(S).Contains(S(entry["issue_id"])))
            {
                return true;
            }
            if (Values(map.GetValueOrDefault("issue_keys")).Select(Json).Contains(Json(entry.GetValueOrDefault("explicit_issue_key"))))
            {
                return true;
            }
            if (Values(map.GetValueOrDefault("anchor_keys")).Select(Json).Contains(Json(entry.GetValueOrDefault("anchor_key"))))
            {
                return true;
            }
            object? anchorsValue = PyObj.Truthy(map.GetValueOrDefault("anchors")) ? map["anchors"] : new List<object?>();
            List<object?> anchors = anchorsValue is Dictionary<string, object?> single ? [single] : PyObj.Items(anchorsValue).ToList();
            foreach (object? anchor in anchors)
            {
                if (anchor is not Dictionary<string, object?> row)
                {
                    if (Json(anchor) == Json(entry.GetValueOrDefault("anchor_key")))
                    {
                        return true;
                    }
                    continue;
                }
                if (Json(row.GetValueOrDefault("anchor_key")) != Json(entry.GetValueOrDefault("anchor_key")))
                {
                    continue;
                }
                if (row.GetValueOrDefault("track_id") is { } track && S(track) != entry.GetValueOrDefault("track_id") as string)
                {
                    continue;
                }
                if (row.GetValueOrDefault("side") is not null && Side(row) != entry.GetValueOrDefault("side") as string)
                {
                    continue;
                }
                return true;
            }
            return false;
        }
        var keys = Values(coverage).Select(Json).ToHashSet();
        return new[] { entry["issue_id"], entry.GetValueOrDefault("explicit_issue_key"), entry.GetValueOrDefault("anchor_key") }
            .Where(v => v is not null).Any(v => keys.Contains(Json(v)));
    }

    private static Dictionary<string, object?> Scopes(Dictionary<string, object?> entry) => (Dictionary<string, object?>)entry["scopes"]!;

    private static void Sync(Dictionary<string, object?> entry)
    {
        List<Dictionary<string, object?>> states = Scopes(entry).Values.OfType<Dictionary<string, object?>>().ToList();
        if (states.Any(s => s["status"] as string == Open))
        {
            entry["status"] = Open;
            entry["resolution"] = null;
        }
        else
        {
            entry["status"] = "resolved";
            List<Dictionary<string, object?>> resolutions = states.Select(s => s.GetValueOrDefault("resolution")).OfType<Dictionary<string, object?>>()
                .Where(PyObj.Truthy).ToList();
            entry["resolution"] = resolutions.Count > 0
                ? Copy(resolutions.Aggregate((x, y) => Convert.ToInt64(y["sequence"]) > Convert.ToInt64(x["sequence"]) ? y : x))
                : null;
        }
    }

    private void Resolve(Dictionary<string, object?> entry, string scope, string revision, string outcome, Dictionary<string, object?>? finding = null)
    {
        var state = (Dictionary<string, object?>)Scopes(entry)[scope]!;
        if (state["status"] as string != Open)
        {
            return;
        }
        var resolution = new Dictionary<string, object?>
        {
            ["scope"] = scope, ["revision"] = revision, ["sequence"] = _sequence, ["basis"] = outcome,
        };
        if (finding is not null)
        {
            resolution["evidence"] = Copy(finding);
        }
        state["status"] = outcome == "non_blocking_evidence" ? "handled" : "resolved";
        state["resolution"] = resolution;
        state["last_review_revision"] = revision;
        entry["last_resolution"] = Copy(resolution);
        entry["last_review_revision"] = revision;
        Sync(entry);
    }

    private static (bool, int, double) RankOf(Dictionary<string, object?> row) =>
        (PyObj.Truthy(row.GetValueOrDefault("veto")), Rank.GetValueOrDefault(row.GetValueOrDefault("severity") as string ?? "", 0),
            PyObj.Truthy(row.GetValueOrDefault("confidence")) ? PyObj.Float(row["confidence"]) ?? 0.0 : 0.0);

    /// <summary>
    /// observe: record a scoped review of a timeline revision and return its findings, one per
    /// issue (the most serious), each with its issue_id. New minor findings do not become issues;
    /// existing issues close only after a complete review that covers them.
    /// </summary>
    public List<Dictionary<string, object?>> Observe(string scope, IEnumerable<Dictionary<string, object?>> findings, string revision,
        object? coverage = null, bool complete = true, bool allowRevisit = false)
    {
        if (string.IsNullOrEmpty(scope) || string.IsNullOrEmpty(revision))
        {
            throw new ArgumentException("scope and timeline revision are required");
        }
        var previous = _scopes.GetValueOrDefault(scope) as Dictionary<string, object?> ?? [];
        List<object?> seen = PyObj.Items(previous.GetValueOrDefault("seen_revisions")).ToList();
        if (!allowRevisit && seen.Contains(revision) && previous.GetValueOrDefault("revision") as string != revision)
        {
            return PyObj.Items(previous.GetValueOrDefault("findings")).OfType<Dictionary<string, object?>>().Select(f => (Dictionary<string, object?>)Copy(f)!).ToList();
        }
        _sequence++;
        _revision = revision;
        if (!seen.Contains(revision))
        {
            seen.Add(revision);
        }
        var selected = new Dictionary<string, Dictionary<string, object?>>();
        var order = new List<string>();
        foreach (Dictionary<string, object?> item in findings)
        {
            var row = (Dictionary<string, object?>)Copy(item)!;
            string issueId = IssueIdFor(row);
            row["issue_id"] = issueId;
            var rank = RankOf(row);
            if (!selected.TryGetValue(issueId, out var old))
            {
                selected[issueId] = row;
                order.Add(issueId);
            }
            else if (rank.CompareTo(RankOf(old)) > 0)
            {
                selected[issueId] = row;
            }
        }
        List<Dictionary<string, object?>> rows = order.Select(id => selected[id]).ToList();
        foreach (Dictionary<string, object?> row in rows)
        {
            string issueId = (string)row["issue_id"]!;
            _entries.TryGetValue(issueId, out var entry);
            if (entry is null && !Blocking(row))
            {
                continue;
            }
            if (entry is null)
            {
                entry = new Dictionary<string, object?>
                {
                    ["issue_id"] = issueId,
                    ["identity"] = Identity(row),
                    ["explicit_issue_key"] = Copy(row.GetValueOrDefault("issue_key")),
                    ["anchor_key"] = Copy(row.GetValueOrDefault("anchor_key")),
                    ["track_id"] = Track(row),
                    ["side"] = Side(row),
                    ["modality"] = PyObj.Truthy(row.GetValueOrDefault("modality")) ? S(row["modality"]) : "",
                    ["type"] = Kind(row),
                    ["scope"] = scope,
                    ["finding"] = Copy(row),
                    ["status"] = Open,
                    ["created_revision"] = revision,
                    ["created_sequence"] = _sequence,
                    ["seen_count"] = 0L,
                    ["reopened"] = 0L,
                    ["scopes"] = new Dictionary<string, object?>(),
                    ["resolution"] = null,
                    ["history"] = new List<object?>(),
                };
                _entries[issueId] = entry;
            }
            bool wasClosed = entry["status"] as string != Open;
            if (Scopes(entry).GetValueOrDefault(scope) is not Dictionary<string, object?> state)
            {
                state = new Dictionary<string, object?>
                {
                    ["status"] = Blocking(row) ? Open : "handled", ["resolution"] = null, ["finding"] = Copy(row),
                };
                Scopes(entry)[scope] = state;
            }
            entry["seen_count"] = Convert.ToInt64(entry["seen_count"]) + 1;
            entry["last_seen_revision"] = revision;
            entry["last_review_revision"] = revision;
            entry["last_finding"] = Copy(row);
            entry["finding"] = Copy(row);
            state["last_seen_revision"] = revision;
            state["last_review_revision"] = revision;
            if (Blocking(row))
            {
                state["status"] = Open;
                state["resolution"] = null;
                state["finding"] = Copy(row);
                if (wasClosed)
                {
                    entry["reopened"] = Convert.ToInt64(entry["reopened"]) + 1;
                }
                Sync(entry);
            }
            else if (complete && Covered(entry, coverage))
            {
                Resolve(entry, scope, revision, "non_blocking_evidence", row);
            }
            var history = (List<object?>)entry["history"]!;
            history.Add(new Dictionary<string, object?>
            {
                ["scope"] = scope,
                ["revision"] = revision,
                ["sequence"] = _sequence,
                ["severity"] = row.GetValueOrDefault("severity"),
                ["veto"] = PyObj.Truthy(row.GetValueOrDefault("veto")),
                ["finding_id"] = row.GetValueOrDefault("id"),
                ["status"] = state["status"],
            });
            entry["history"] = history.Skip(Math.Max(0, history.Count - 64)).ToList();
        }
        if (complete)
        {
            var present = selected.Keys.ToHashSet();
            foreach (var (issueId, entry) in _entries)
            {
                if (!present.Contains(issueId) && Scopes(entry).ContainsKey(scope) && Covered(entry, coverage))
                {
                    Resolve(entry, scope, revision, "covered_review_no_longer_reports_issue");
                }
            }
        }
        _scopes[scope] = new Dictionary<string, object?>
        {
            ["revision"] = revision,
            ["seen_revisions"] = seen,
            ["sequence"] = _sequence,
            ["complete"] = complete,
            ["coverage"] = Copy(coverage),
            ["findings"] = rows.Select(r => (object?)Copy(r)).ToList(),
        };
        return rows;
    }

    /// <summary>counts: issues in total, resolved, remaining and how often any reopened.</summary>
    public Dictionary<string, object?> Counts()
    {
        long remaining = _entries.Values.Count(e => e["status"] as string == Open);
        return new Dictionary<string, object?>
        {
            ["total"] = (long)_entries.Count,
            ["resolved"] = _entries.Count - remaining,
            ["remaining"] = remaining,
            ["reopened"] = _entries.Values.Sum(e => Convert.ToInt64(e.GetValueOrDefault("reopened") ?? 0L)),
        };
    }

    /// <summary>pending: every open issue (of one scope), as its most serious open finding.</summary>
    public List<Dictionary<string, object?>> Pending(string? scope = null)
    {
        var rows = new List<Dictionary<string, object?>>();
        foreach (Dictionary<string, object?> entry in _entries.Values)
        {
            var states = Scopes(entry).Where(p => p.Value is Dictionary<string, object?> s && s["status"] as string == Open
                                                  && (scope is null || p.Key == scope))
                .Select(p => (Name: p.Key, State: (Dictionary<string, object?>)p.Value!)).ToList();
            if (states.Count == 0)
            {
                continue;
            }
            (bool, int) Key(Dictionary<string, object?> s)
            {
                var f = (Dictionary<string, object?>)s["finding"]!;
                return (PyObj.Truthy(f.GetValueOrDefault("veto")), Rank.GetValueOrDefault(f.GetValueOrDefault("severity") as string ?? "", 0));
            }
            var best = states[0];
            foreach (var candidate in states.Skip(1))
            {
                if (Key(candidate.State).CompareTo(Key(best.State)) > 0)
                {
                    best = candidate;
                }
            }
            var row = (Dictionary<string, object?>)Copy(best.State["finding"])!;
            row["issue_id"] = entry["issue_id"];
            row["status"] = Open;
            row["scopes"] = states.Select(s => (object?)s.Name).ToList();
            row["reopened"] = entry["reopened"];
            rows.Add(row);
        }
        return rows;
    }

    /// <summary>snapshot: the whole ledger as Python stores it.</summary>
    public Dictionary<string, object?> Snapshot()
    {
        var snapshot = new Dictionary<string, object?>
        {
            ["schema"] = Schema, ["version"] = (long)Version, ["revision"] = _revision, ["sequence"] = _sequence,
        };
        foreach (var (key, value) in Counts())
        {
            snapshot[key] = value;
        }
        snapshot["scopes"] = Copy(_scopes);
        snapshot["entries"] = _entries.Values.Select(e => (object?)Copy(e)).ToList();
        return snapshot;
    }
}
