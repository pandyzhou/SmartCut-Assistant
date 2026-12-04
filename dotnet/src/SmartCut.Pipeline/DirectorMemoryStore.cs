using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using SmartCut.Core;
using SmartCut.Core.Settings;

namespace SmartCut.Pipeline;

/// <summary>A memory operation Python rejects with ValueError (bad token, id, confidence, policy, lifecycle move).</summary>
public sealed class MemoryValueError(string message) : ArgumentException(message);

/// <summary>Python's PermissionError: an automatic promotion without a passed, learning-eligible review.</summary>
public sealed class MemoryPermissionError(string message) : UnauthorizedAccessException(message);

/// <summary>Python's KeyError: a memory or relation end that does not exist.</summary>
public sealed class MemoryKeyError(string message) : KeyNotFoundException(message);

/// <summary>
/// director_memory_store: the persistent, partitioned long-term memory of the editing roles in
/// 导演记忆/long_term/director_memory.sqlite — evidence-backed lessons with a lifecycle
/// (candidate → validated → active, or deprecated / rejected), their sources, rewards and
/// penalties from final-output reviews, and relations. Same schema and file as Python's.
/// </summary>
public sealed class DirectorMemoryStore : IDisposable
{
    public static readonly string[] Lifecycles = ["candidate", "validated", "active", "deprecated", "rejected"];
    private static readonly string[] Scopes = ["global", "game", "project"];
    private static readonly string[] Roles = ["analyst", "writer", "editor", "boundary", "director", "renderer"];
    private static readonly string[] SharingPolicies = ["none", "facts_only", "validated", "all"];
    private static readonly string[] PromotionPolicies = ["manual", "validated_only", "automatic"];
    private static readonly Regex TokenRe = new("^[a-z0-9][a-z0-9_.-]{0,63}$", RegexOptions.CultureInvariant);
    private static readonly Regex IdRe = new("^[A-Za-z0-9_.-]{1,128}$", RegexOptions.CultureInvariant);
    private static readonly Regex ShaRe = new("^[0-9a-f]{64}$", RegexOptions.CultureInvariant);

    private const string Schema = """
        CREATE TABLE IF NOT EXISTS metadata (
            key TEXT PRIMARY KEY,
            value TEXT NOT NULL
        );
        CREATE TABLE IF NOT EXISTS memories (
            memory_id TEXT PRIMARY KEY,
            dedupe_key TEXT NOT NULL UNIQUE,
            mode TEXT NOT NULL,
            content_type TEXT NOT NULL,
            role TEXT NOT NULL,
            category TEXT NOT NULL,
            lifecycle TEXT NOT NULL,
            scope_type TEXT NOT NULL,
            scope_key TEXT NOT NULL DEFAULT '',
            partition_key TEXT NOT NULL,
            summary TEXT NOT NULL,
            content_json TEXT NOT NULL,
            evidence_refs_json TEXT NOT NULL,
            source_task_id TEXT,
            source_plan_sha256 TEXT,
            confidence REAL NOT NULL,
            observation_count INTEGER NOT NULL DEFAULT 1,
            validation_count INTEGER NOT NULL DEFAULT 0,
            success_count INTEGER NOT NULL DEFAULT 0,
            failure_count INTEGER NOT NULL DEFAULT 0,
            created_at TEXT NOT NULL,
            updated_at TEXT NOT NULL,
            activated_at TEXT,
            deprecated_at TEXT,
            CHECK (lifecycle IN ('candidate','validated','active','deprecated','rejected')),
            CHECK (scope_type IN ('global','game','project')),
            CHECK (confidence >= 0.0 AND confidence <= 1.0),
            CHECK (observation_count >= 1),
            CHECK (validation_count >= 0),
            CHECK (success_count >= 0),
            CHECK (failure_count >= 0)
        );
        CREATE TABLE IF NOT EXISTS memory_sources (
            source_id TEXT PRIMARY KEY,
            memory_id TEXT NOT NULL,
            source_task_id TEXT,
            source_plan_sha256 TEXT,
            evidence_refs_json TEXT NOT NULL,
            confidence REAL NOT NULL,
            passed INTEGER,
            auto_learning_eligible INTEGER NOT NULL DEFAULT 0,
            created_at TEXT NOT NULL,
            FOREIGN KEY (memory_id) REFERENCES memories(memory_id) ON DELETE CASCADE,
            CHECK (confidence >= 0.0 AND confidence <= 1.0)
        );
        CREATE TABLE IF NOT EXISTS memory_relations (
            source_memory_id TEXT NOT NULL,
            target_memory_id TEXT NOT NULL,
            relation_type TEXT NOT NULL,
            weight REAL NOT NULL DEFAULT 1.0,
            metadata_json TEXT NOT NULL DEFAULT '{}',
            created_at TEXT NOT NULL,
            updated_at TEXT NOT NULL,
            PRIMARY KEY (source_memory_id, target_memory_id, relation_type),
            FOREIGN KEY (source_memory_id) REFERENCES memories(memory_id) ON DELETE CASCADE,
            FOREIGN KEY (target_memory_id) REFERENCES memories(memory_id) ON DELETE CASCADE,
            CHECK (source_memory_id <> target_memory_id),
            CHECK (weight >= 0.0 AND weight <= 1.0)
        );
        CREATE TABLE IF NOT EXISTS memory_applications (
            application_id TEXT PRIMARY KEY,
            memory_id TEXT NOT NULL,
            source_task_id TEXT NOT NULL,
            source_plan_sha256 TEXT,
            outcome TEXT NOT NULL,
            evidence_refs_json TEXT NOT NULL,
            metadata_json TEXT NOT NULL DEFAULT '{}',
            confidence REAL NOT NULL,
            created_at TEXT NOT NULL,
            updated_at TEXT NOT NULL,
            UNIQUE(memory_id, source_task_id),
            FOREIGN KEY (memory_id) REFERENCES memories(memory_id) ON DELETE CASCADE,
            CHECK (outcome IN ('success','failure')),
            CHECK (confidence >= 0.0 AND confidence <= 1.0)
        );
        CREATE INDEX IF NOT EXISTS idx_memory_partition
            ON memories(mode, content_type, role, lifecycle);
        CREATE INDEX IF NOT EXISTS idx_memory_scope
            ON memories(scope_type, scope_key, lifecycle);
        CREATE INDEX IF NOT EXISTS idx_memory_category
            ON memories(category, lifecycle, updated_at);
        CREATE INDEX IF NOT EXISTS idx_memory_sources_memory
            ON memory_sources(memory_id, created_at);
        CREATE INDEX IF NOT EXISTS idx_memory_relations_target
            ON memory_relations(target_memory_id, relation_type);
        CREATE INDEX IF NOT EXISTS idx_memory_applications_memory
            ON memory_applications(memory_id, created_at);
        """;

    private readonly SqliteConnection _conn;
    private readonly Dictionary<string, object?> _config;
    private readonly Func<string> _now;
    private readonly object _lock = new();
    private int _depth;
    private bool _closed;

    public string Root { get; }
    public string DbPath { get; }

    /// <param name="root">The memory folder (导演记忆); the database lives in its long_term subfolder.</param>
    public DirectorMemoryStore(string root, Dictionary<string, object?> config, Func<string>? now = null)
    {
        _config = config;
        _now = now ?? (() => DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture));
        Root = Path.Combine(Path.GetFullPath(root), "long_term");
        DbPath = Path.Combine(Root, "director_memory.sqlite");
        Directory.CreateDirectory(Root);
        Directory.CreateDirectory(Path.Combine(Root, "backups"));
        _conn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = DbPath, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false, DefaultTimeout = 30,
        }.ToString());
        _conn.Open();
        Exec("PRAGMA foreign_keys=ON");
        Exec("PRAGMA journal_mode=WAL");
        Exec("PRAGMA synchronous=NORMAL");
        Exec("PRAGMA busy_timeout=30000");
        Exec(Schema);
        Transaction(() => Exec("INSERT OR REPLACE INTO metadata(key,value) VALUES('schema_version','2')"));
    }

    /// <summary>open_store: the store under the configured memory folder.</summary>
    public static DirectorMemoryStore Open(Dictionary<string, object?> config, string home) =>
        new(DirectorMemoryConfig.ResolveRoot(config, home), config);

    // ------------------------------------------------------------------ helpers

    private int Exec(string sql, params object?[] args)
    {
        using SqliteCommand command = Command(sql, args);
        return command.ExecuteNonQuery();
    }

    private SqliteCommand Command(string sql, object?[] args)
    {
        // The statements use Python's "?" placeholders (none sit inside a literal); bind them by name.
        var text = new StringBuilder(sql.Length + 16);
        int index = 0;
        foreach (char ch in sql)
        {
            if (ch == '?')
            {
                text.Append("$p").Append(++index);
            }
            else
            {
                text.Append(ch);
            }
        }
        if (index != args.Length)
        {
            throw new ArgumentException($"SQL 参数个数不符：{index}/{args.Length}");
        }
        SqliteCommand command = _conn.CreateCommand();
        command.CommandText = text.ToString();
        for (int i = 0; i < args.Length; i++)
        {
            command.Parameters.AddWithValue("$p" + (i + 1), args[i] ?? DBNull.Value);
        }
        return command;
    }

    private List<Dictionary<string, object?>> Rows(string sql, params object?[] args)
    {
        using SqliteCommand command = Command(sql, args);
        using SqliteDataReader reader = command.ExecuteReader();
        var rows = new List<Dictionary<string, object?>>();
        while (reader.Read())
        {
            var row = new Dictionary<string, object?>();
            for (int i = 0; i < reader.FieldCount; i++)
            {
                object value = reader.GetValue(i);
                row[reader.GetName(i)] = value is DBNull ? null : value;
            }
            rows.Add(row);
        }
        return rows;
    }

    private Dictionary<string, object?>? Row(string sql, params object?[] args) => Rows(sql, args).FirstOrDefault();

    /// <summary>The raw rows of a table in a fixed order (for tests and diagnostics).</summary>
    public List<Dictionary<string, object?>> Table(string table, string order)
    {
        lock (_lock)
        {
            return Rows($"SELECT * FROM {table} ORDER BY {order}");
        }
    }

    private void EnsureOpen()
    {
        if (_closed)
        {
            throw new InvalidOperationException("导演长期记忆库已关闭");
        }
    }

    /// <summary>The nested, rollback-safe transaction every compound change runs in.</summary>
    public void Transaction(Action body) => Transaction(() =>
    {
        body();
        return 0;
    });

    public T Transaction<T>(Func<T> body)
    {
        lock (_lock)
        {
            EnsureOpen();
            bool outer = _depth == 0;
            if (outer)
            {
                Exec("BEGIN IMMEDIATE");
            }
            _depth++;
            T result;
            try
            {
                result = body();
            }
            catch
            {
                _depth--;
                if (outer)
                {
                    Exec("ROLLBACK");
                }
                throw;
            }
            _depth--;
            if (outer)
            {
                Exec("COMMIT");
            }
            return result;
        }
    }

    public void Flush()
    {
        lock (_lock)
        {
            EnsureOpen();
            Exec("PRAGMA wal_checkpoint(PASSIVE)");
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_closed)
            {
                return;
            }
            try
            {
                Exec("PRAGMA wal_checkpoint(PASSIVE)");
            }
            finally
            {
                _conn.Dispose();
                _closed = true;
            }
        }
    }

    private static string Json(object? value) => PyJson.DumpsCanonical(value);

    private static object? Decode(object? value, object? fallback)
    {
        if (value is not string text || text.Length == 0)
        {
            return fallback;
        }
        try
        {
            using JsonDocument doc = JsonDocument.Parse(text);
            return PyObj.FromJson(doc.RootElement);
        }
        catch (JsonException)
        {
            return fallback;
        }
    }

    private static string PyStrip(string text) => text.Trim();

    private static string Token(string? value, string label)
    {
        string text = PyStrip(value ?? "").ToLowerInvariant();
        if (!TokenRe.IsMatch(text) || text.EndsWith('\n'))
        {
            throw new MemoryValueError($"非法{label}：{value}");
        }
        return text;
    }

    private static string? OptionalId(string? value, string label)
    {
        if (string.IsNullOrEmpty(value))
        {
            return null;
        }
        string text = PyStrip(value);
        if (!IdRe.IsMatch(text) || text.EndsWith('\n'))
        {
            throw new MemoryValueError($"非法{label}：{value}");
        }
        return text;
    }

    private static string? PlanSha(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return null;
        }
        string text = PyStrip(value).ToLowerInvariant();
        if (!ShaRe.IsMatch(text) || text.EndsWith('\n'))
        {
            throw new MemoryValueError("计划 SHA-256 必须是 64 位十六进制");
        }
        return text;
    }

    private static double Confidence(double value)
    {
        if (!(value >= 0.0 && value <= 1.0))
        {
            throw new MemoryValueError("记忆置信度必须在 0~1 之间");
        }
        return value;
    }

    private static List<string> Refs(IEnumerable<string?>? values) =>
        (values ?? []).Select(v => PyStrip(v ?? "")).Where(v => v.Length > 0).Distinct().Order(StringComparer.Ordinal).ToList();

    private static List<object?> Boxed(IEnumerable<string> values) => values.Select(v => (object?)v).ToList();

    private static Dictionary<string, object?>? MemoryRow(Dictionary<string, object?>? row)
    {
        if (row is null)
        {
            return null;
        }
        var data = new Dictionary<string, object?>(row);
        data["content"] = Decode(data["content_json"], new Dictionary<string, object?>());
        data.Remove("content_json");
        data["evidence_refs"] = Decode(data["evidence_refs_json"], new List<object?>());
        data.Remove("evidence_refs_json");
        return data;
    }

    private static string Partition(string mode, string contentType, string role, string lifecycle) => $"{mode}/{contentType}/{role}/{lifecycle}";

    private static string Sha256(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    private static (string Dedupe, string Id) Identity(string mode, string contentType, string role, string category, string scopeType,
        string scopeKey, string summary, object? content)
    {
        string canonical = Json(new Dictionary<string, object?>
        {
            ["mode"] = mode, ["content_type"] = contentType, ["role"] = role, ["category"] = category,
            ["scope_type"] = scopeType, ["scope_key"] = scopeKey,
            ["summary"] = string.Join(' ', summary.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)),
            ["content"] = content,
        });
        string digest = Sha256(canonical);
        return (digest, "MEM-" + digest[..24]);
    }

    private static string Lifecycle(bool? passed, bool eligible, string? promotionPolicy)
    {
        string policy = PyStrip(string.IsNullOrEmpty(promotionPolicy) ? "validated_only" : promotionPolicy).ToLowerInvariant();
        if (!PromotionPolicies.Contains(policy))
        {
            throw new MemoryValueError("未知晋升策略：" + promotionPolicy);
        }
        if (!(passed == true && eligible))
        {
            return "candidate";
        }
        return policy switch
        {
            "automatic" => "active",
            "validated_only" => "validated",
            _ => "candidate",
        };
    }

    private string ConfigPolicy() => _config.GetValueOrDefault("candidate_promotion") is string s && s.Length > 0 ? s : "validated_only";

    // ------------------------------------------------------------------ operations

    /// <summary>record_observation: insert or merge one evidence-backed observation; returns the memory id.</summary>
    public string RecordObservation(string? mode, string? contentType, string? role, string? category, string? summary, object? content,
        double confidence, IEnumerable<string?>? evidenceRefs = null, string? sourceTaskId = null, string? sourcePlanSha256 = null,
        string? scopeType = "global", string? scopeKey = "", bool? passed = null, bool autoLearningEligible = false,
        string? promotionPolicy = null, IEnumerable<string>? relationIds = null)
    {
        mode = Token(mode, "模式");
        contentType = Token(contentType, "内容类型");
        role = Token(role, "岗位");
        if (!Roles.Contains(role))
        {
            throw new MemoryValueError("未知岗位：" + role);
        }
        category = Token(category, "记忆类别");
        scopeType = Token(scopeType, "作用域");
        if (!Scopes.Contains(scopeType))
        {
            throw new MemoryValueError("未知作用域：" + scopeType);
        }
        scopeKey = PyStrip(scopeKey ?? "");
        if (scopeType != "global" && scopeKey.Length == 0)
        {
            throw new MemoryValueError("游戏或项目作用域必须提供 scope_key");
        }
        if (scopeType == "global")
        {
            scopeKey = "";
        }
        summary = PyStrip(summary ?? "");
        if (summary.Length == 0)
        {
            throw new MemoryValueError("记忆摘要不能为空");
        }
        object? contentValue = Decode(Json(content), null);
        confidence = Confidence(confidence);
        List<string> refs = Refs(evidenceRefs);
        sourceTaskId = OptionalId(sourceTaskId, "来源任务 ID");
        sourcePlanSha256 = PlanSha(sourcePlanSha256);
        string policy = !string.IsNullOrEmpty(promotionPolicy) ? promotionPolicy : ConfigPolicy();
        string lifecycle = Lifecycle(passed, autoLearningEligible, policy);
        var (dedupe, memoryId) = Identity(mode, contentType, role, category, scopeType, scopeKey, summary, contentValue);
        string now = _now();
        string sourceKey = Json(new Dictionary<string, object?>
        {
            ["memory_id"] = memoryId, ["task"] = sourceTaskId, ["plan"] = sourcePlanSha256, ["refs"] = Boxed(refs),
            ["confidence"] = confidence, ["passed"] = passed, ["eligible"] = autoLearningEligible,
        });
        string sourceId = "SRC-" + Sha256(sourceKey)[..24];
        List<string> relations = relationIds?.ToList() ?? [];
        return Transaction(() =>
        {
            if (Row("SELECT 1 FROM memory_sources WHERE source_id=?", sourceId) is not null)
            {
                return memoryId;
            }
            Dictionary<string, object?>? existing = Row("SELECT * FROM memories WHERE dedupe_key=?", dedupe);
            long validation = passed is null ? 0 : 1, success = passed == true ? 1 : 0, failure = passed == false ? 1 : 0;
            string id = memoryId;
            if (existing is null)
            {
                Exec("INSERT INTO memories(memory_id,dedupe_key,mode,content_type,role,category,"
                     + "lifecycle,scope_type,scope_key,partition_key,summary,content_json,"
                     + "evidence_refs_json,source_task_id,source_plan_sha256,confidence,"
                     + "observation_count,validation_count,success_count,failure_count,"
                     + "created_at,updated_at,activated_at) "
                     + "VALUES(?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?)",
                    memoryId, dedupe, mode, contentType, role, category, lifecycle, scopeType, scopeKey,
                    Partition(mode, contentType, role, lifecycle), summary, Json(contentValue), Json(Boxed(refs)), sourceTaskId,
                    sourcePlanSha256, confidence, 1L, validation, success, failure, now, now, lifecycle == "active" ? now : null);
            }
            else
            {
                id = (string)existing["memory_id"]!;
                long count = (long)existing["observation_count"]!;
                long observations = count + 1;
                double merged = (((double)existing["confidence"]! * count) + confidence) / observations;
                var previousRefs = PyObj.Items(Decode(existing["evidence_refs_json"], new List<object?>())).Select(v => (string?)PyObj.Str(v));
                List<string> mergedRefs = Refs(previousRefs.Concat(refs));
                string current = (string)existing["lifecycle"]!;
                var rank = new Dictionary<string, int> { ["candidate"] = 0, ["validated"] = 1, ["active"] = 2, ["deprecated"] = -1, ["rejected"] = -2 };
                string mergedLifecycle = current is "deprecated" or "rejected" ? current
                    : rank[lifecycle] > rank[current] ? lifecycle : current;
                Exec("UPDATE memories SET lifecycle=?,partition_key=?,evidence_refs_json=?,"
                     + "source_task_id=?,source_plan_sha256=?,confidence=?,observation_count=?,"
                     + "validation_count=validation_count+?,success_count=success_count+?,"
                     + "failure_count=failure_count+?,updated_at=?,"
                     + "activated_at=COALESCE(activated_at,?) WHERE memory_id=?",
                    mergedLifecycle, Partition(mode, contentType, role, mergedLifecycle), Json(Boxed(mergedRefs)),
                    sourceTaskId ?? existing["source_task_id"], sourcePlanSha256 ?? existing["source_plan_sha256"], merged, observations,
                    validation, success, failure, now, mergedLifecycle == "active" ? now : null, id);
            }
            Exec("INSERT INTO memory_sources(source_id,memory_id,source_task_id,"
                 + "source_plan_sha256,evidence_refs_json,confidence,passed,"
                 + "auto_learning_eligible,created_at) VALUES(?,?,?,?,?,?,?,?,?)",
                sourceId, id, sourceTaskId, sourcePlanSha256, Json(Boxed(refs)), confidence,
                passed is null ? null : passed.Value ? 1L : 0L, autoLearningEligible ? 1L : 0L, now);
            foreach (string target in relations)
            {
                AddRelation(id, target, "supports", confidence);
            }
            return id;
        });
    }

    public Dictionary<string, object?>? Get(string? memoryId)
    {
        memoryId = OptionalId(memoryId, "记忆 ID");
        lock (_lock)
        {
            EnsureOpen();
            return MemoryRow(Row("SELECT * FROM memories WHERE memory_id=?", memoryId));
        }
    }

    public List<Dictionary<string, object?>> Sources(string? memoryId)
    {
        memoryId = OptionalId(memoryId, "记忆 ID");
        lock (_lock)
        {
            return Rows("SELECT * FROM memory_sources WHERE memory_id=? ORDER BY created_at,source_id", memoryId).Select(row =>
            {
                row["evidence_refs"] = Decode(row["evidence_refs_json"], new List<object?>());
                row.Remove("evidence_refs_json");
                return row;
            }).ToList();
        }
    }

    private string ReinforcedLifecycle(string current, long successCount, long failureCount)
    {
        long total = Math.Max(0, successCount) + Math.Max(0, failureCount);
        double rate = total > 0 ? (double)successCount / total : 0.0;
        if (current is "deprecated" or "rejected")
        {
            return current;
        }
        if (failureCount >= 2 && rate < 0.5)
        {
            return current == "candidate" ? "rejected" : "deprecated";
        }
        if (current == "active")
        {
            return current;
        }
        string policy = PyStrip(ConfigPolicy()).ToLowerInvariant();
        if (policy == "manual")
        {
            return current;
        }
        int activeSuccesses = policy == "automatic" ? 2 : 3;
        int validatedSuccesses = policy == "automatic" ? 1 : 2;
        if (successCount >= activeSuccesses && rate >= 0.8)
        {
            return "active";
        }
        if (successCount >= validatedSuccesses && rate >= 0.75)
        {
            return "validated";
        }
        return current;
    }

    /// <summary>reinforce: one final-output reward or penalty per memory and task (replays idempotent).</summary>
    public List<Dictionary<string, object?>> Reinforce(IEnumerable<string?>? memoryIds, string? sourceTaskId, bool success,
        string? sourcePlanSha256 = null, IEnumerable<string?>? evidenceRefs = null, Dictionary<string, object?>? metadata = null,
        double confidence = 1.0)
    {
        sourceTaskId = OptionalId(sourceTaskId, "来源任务 ID") ?? throw new MemoryValueError("强化学习必须提供来源任务 ID");
        sourcePlanSha256 = PlanSha(sourcePlanSha256);
        List<string> refs = Refs(evidenceRefs);
        var metadataValue = (Dictionary<string, object?>)Decode(Json(metadata ?? new Dictionary<string, object?>()), null)!;
        confidence = Confidence(confidence);
        string outcome = success ? "success" : "failure";
        var ids = new List<string>();
        foreach (string? value in memoryIds ?? [])
        {
            string? id = OptionalId(value, "记忆 ID");
            if (id is not null && !ids.Contains(id))
            {
                ids.Add(id);
            }
        }
        if (ids.Count == 0)
        {
            return [];
        }
        string now = _now();
        Transaction(() =>
        {
            foreach (string memoryId in ids)
            {
                Dictionary<string, object?>? row = Row("SELECT * FROM memories WHERE memory_id=?", memoryId);
                if (row is null)
                {
                    continue;
                }
                string applicationId = "APP-" + Sha256(memoryId + "|" + sourceTaskId)[..24];
                Dictionary<string, object?>? prior = Row("SELECT * FROM memory_applications WHERE memory_id=? AND source_task_id=?", memoryId, sourceTaskId);
                if (prior is not null && (string)prior["outcome"]! == outcome)
                {
                    var priorRefs = PyObj.Items(Decode(prior["evidence_refs_json"], new List<object?>())).Select(v => (string?)PyObj.Str(v));
                    var mergedMetadata = Decode(prior["metadata_json"], new Dictionary<string, object?>()) as Dictionary<string, object?> ?? [];
                    foreach (var (key, value) in metadataValue)
                    {
                        mergedMetadata[key] = value;
                    }
                    Exec("UPDATE memory_applications SET source_plan_sha256=COALESCE(?,source_plan_sha256),"
                         + "evidence_refs_json=?,metadata_json=?,confidence=?,updated_at=? WHERE application_id=?",
                        sourcePlanSha256, Json(Boxed(Refs(priorRefs.Concat(refs)))), Json(mergedMetadata), confidence, now, prior["application_id"]);
                    continue;
                }
                long successCount = (long)row["success_count"]!, failureCount = (long)row["failure_count"]!;
                if (prior is null)
                {
                    if (success)
                    {
                        successCount++;
                    }
                    else
                    {
                        failureCount++;
                    }
                    Exec("INSERT INTO memory_applications(application_id,memory_id,source_task_id,"
                         + "source_plan_sha256,outcome,evidence_refs_json,metadata_json,confidence,"
                         + "created_at,updated_at) VALUES(?,?,?,?,?,?,?,?,?,?)",
                        applicationId, memoryId, sourceTaskId, sourcePlanSha256, outcome, Json(Boxed(refs)), Json(metadataValue), confidence, now, now);
                }
                else
                {
                    if ((string)prior["outcome"]! == "success")
                    {
                        successCount = Math.Max(0, successCount - 1);
                    }
                    else
                    {
                        failureCount = Math.Max(0, failureCount - 1);
                    }
                    if (success)
                    {
                        successCount++;
                    }
                    else
                    {
                        failureCount++;
                    }
                    Exec("UPDATE memory_applications SET source_plan_sha256=?,outcome=?,"
                         + "evidence_refs_json=?,metadata_json=?,confidence=?,updated_at=? WHERE application_id=?",
                        sourcePlanSha256, outcome, Json(Boxed(refs)), Json(metadataValue), confidence, now, prior["application_id"]);
                }
                string lifecycle = ReinforcedLifecycle((string)row["lifecycle"]!, successCount, failureCount);
                double old = (double)row["confidence"]!;
                double learned = success ? old + (0.08 * confidence * (1.0 - old)) : old * (1.0 - (0.25 * confidence));
                learned = Math.Max(0.0, Math.Min(1.0, learned));
                Exec("UPDATE memories SET lifecycle=?,partition_key=?,confidence=?,"
                     + "validation_count=validation_count+1,success_count=?,failure_count=?,"
                     + "updated_at=?,activated_at=CASE WHEN ?='active' THEN "
                     + "COALESCE(activated_at,?) ELSE activated_at END,"
                     + "deprecated_at=CASE WHEN ?='deprecated' THEN ? ELSE deprecated_at END "
                     + "WHERE memory_id=?",
                    lifecycle, Partition((string)row["mode"]!, (string)row["content_type"]!, (string)row["role"]!, lifecycle),
                    learned, successCount, failureCount, now, lifecycle, now, lifecycle, now, memoryId);
            }
        });
        return ids.Select(Get).Where(r => r is not null).Select(r => r!).ToList();
    }

    public List<Dictionary<string, object?>> Applications(string? memoryId)
    {
        memoryId = OptionalId(memoryId, "记忆 ID");
        lock (_lock)
        {
            EnsureOpen();
            return Rows("SELECT * FROM memory_applications WHERE memory_id=? ORDER BY created_at,application_id", memoryId).Select(row =>
            {
                row["evidence_refs"] = Decode(row["evidence_refs_json"], new List<object?>());
                row.Remove("evidence_refs_json");
                row["metadata"] = Decode(row["metadata_json"], new Dictionary<string, object?>());
                row.Remove("metadata_json");
                return row;
            }).ToList();
        }
    }

    /// <summary>transition_lifecycle: a manual or evidence-backed lifecycle move.</summary>
    public Dictionary<string, object?>? TransitionLifecycle(string? memoryId, string? lifecycle, bool manual = false, bool passed = false,
        bool autoLearningEligible = false)
    {
        memoryId = OptionalId(memoryId, "记忆 ID");
        lifecycle = Token(lifecycle, "生命周期");
        if (!Lifecycles.Contains(lifecycle))
        {
            throw new MemoryValueError("未知生命周期：" + lifecycle);
        }
        Transaction(() =>
        {
            Dictionary<string, object?> row = Row("SELECT * FROM memories WHERE memory_id=?", memoryId) ?? throw new MemoryKeyError("记忆不存在：" + memoryId);
            string current = (string)row["lifecycle"]!;
            var allowed = new Dictionary<string, string[]>
            {
                ["candidate"] = ["validated", "rejected"],
                ["validated"] = ["active", "deprecated", "rejected"],
                ["active"] = ["deprecated", "rejected"],
                ["deprecated"] = ["validated", "rejected"],
                ["rejected"] = [],
            };
            if (lifecycle != current && !allowed[current].Contains(lifecycle))
            {
                throw new MemoryValueError($"不允许的记忆状态迁移：{current} -> {lifecycle}");
            }
            if (!manual && lifecycle is "validated" or "active" && !(passed && autoLearningEligible))
            {
                throw new MemoryPermissionError("自动晋升要求审片通过且允许自动学习");
            }
            string now = _now();
            Exec("UPDATE memories SET lifecycle=?,partition_key=?,updated_at=?,"
                 + "activated_at=CASE WHEN ?='active' THEN COALESCE(activated_at,?) ELSE activated_at END,"
                 + "deprecated_at=CASE WHEN ?='deprecated' THEN ? ELSE deprecated_at END WHERE memory_id=?",
                lifecycle, Partition((string)row["mode"]!, (string)row["content_type"]!, (string)row["role"]!, lifecycle),
                now, lifecycle, now, lifecycle, now, memoryId);
        });
        return Get(memoryId);
    }

    /// <summary>add_relation: link two existing memories (upsert).</summary>
    public void AddRelation(string? sourceMemoryId, string? targetMemoryId, string? relationType, double weight = 1.0,
        Dictionary<string, object?>? metadata = null, bool bidirectional = false)
    {
        sourceMemoryId = OptionalId(sourceMemoryId, "源记忆 ID");
        targetMemoryId = OptionalId(targetMemoryId, "目标记忆 ID");
        relationType = Token(relationType, "关系类型");
        weight = Confidence(weight);
        if (sourceMemoryId == targetMemoryId)
        {
            throw new MemoryValueError("记忆不能关联自身");
        }
        string now = _now();
        string meta = Json(metadata ?? new Dictionary<string, object?>());
        const string Upsert = "INSERT INTO memory_relations(source_memory_id,target_memory_id,relation_type,"
            + "weight,metadata_json,created_at,updated_at) VALUES(?,?,?,?,?,?,?) "
            + "ON CONFLICT(source_memory_id,target_memory_id,relation_type) DO UPDATE SET "
            + "weight=excluded.weight,metadata_json=excluded.metadata_json,updated_at=excluded.updated_at";
        Transaction(() =>
        {
            if (Rows("SELECT memory_id FROM memories WHERE memory_id IN (?,?)", sourceMemoryId, targetMemoryId).Count != 2)
            {
                throw new MemoryKeyError("关系两端的记忆必须先存在");
            }
            Exec(Upsert, sourceMemoryId, targetMemoryId, relationType, weight, meta, now, now);
            if (bidirectional)
            {
                Exec(Upsert, targetMemoryId, sourceMemoryId, relationType, weight, meta, now, now);
            }
        });
    }

    public List<Dictionary<string, object?>> Related(string? memoryId, string? relationType = null, bool incoming = true, bool outgoing = true)
    {
        memoryId = OptionalId(memoryId, "记忆 ID");
        relationType = relationType is null ? null : Token(relationType, "关系类型");
        var clauses = new List<string>();
        var args = new List<object?>();
        if (outgoing)
        {
            clauses.Add("r.source_memory_id=?");
            args.Add(memoryId);
        }
        if (incoming)
        {
            clauses.Add("r.target_memory_id=?");
            args.Add(memoryId);
        }
        if (clauses.Count == 0)
        {
            return [];
        }
        string sql = "SELECT r.* FROM memory_relations r WHERE (" + string.Join(" OR ", clauses) + ")";
        if (!string.IsNullOrEmpty(relationType))
        {
            sql += " AND r.relation_type=?";
            args.Add(relationType);
        }
        sql += " ORDER BY r.relation_type,r.source_memory_id,r.target_memory_id";
        List<Dictionary<string, object?>> rows;
        lock (_lock)
        {
            rows = Rows(sql, args.ToArray());
        }
        foreach (Dictionary<string, object?> item in rows)
        {
            item["metadata"] = Decode(item["metadata_json"], new Dictionary<string, object?>());
            item.Remove("metadata_json");
            string other = (string)item["source_memory_id"]! == memoryId ? (string)item["target_memory_id"]! : (string)item["source_memory_id"]!;
            item["memory"] = Get(other);
        }
        return rows;
    }

    /// <summary>query: the current partition plus the shared memory the sharing policy allows.</summary>
    public List<Dictionary<string, object?>> Query(string? mode, string? contentType, string? role = null, IEnumerable<string>? categories = null,
        IEnumerable<string>? lifecycles = null, string? projectId = null, string? gameId = null, string? crossModeSharing = null, long limit = 100)
    {
        mode = Token(mode, "模式");
        contentType = Token(contentType, "内容类型");
        role = role is null ? null : Token(role, "岗位");
        List<string> cats = (categories ?? []).Select(c => Token(c, "记忆类别")).ToList();
        List<string> lives = (lifecycles ?? ["active"]).Select(l => Token(l, "生命周期")).ToList();
        if (lives.Count == 0 || lives.Any(l => !Lifecycles.Contains(l)))
        {
            throw new MemoryValueError("查询生命周期无效");
        }
        string sharingText = !string.IsNullOrEmpty(crossModeSharing) ? crossModeSharing
            : _config.GetValueOrDefault("cross_mode_sharing") is string s && s.Length > 0 ? s : "facts_only";
        string sharing = PyStrip(sharingText).ToLowerInvariant();
        if (!SharingPolicies.Contains(sharing))
        {
            throw new MemoryValueError("未知跨模式共享策略：" + sharing);
        }
        var scopeClauses = new List<string> { "scope_type='global'" };
        var scopeArgs = new List<object?>();
        if (!string.IsNullOrEmpty(gameId))
        {
            scopeClauses.Add("(scope_type='game' AND scope_key=?)");
            scopeArgs.Add(gameId);
        }
        if (!string.IsNullOrEmpty(projectId))
        {
            scopeClauses.Add("(scope_type='project' AND scope_key=?)");
            scopeArgs.Add(projectId);
        }
        string sql = $"SELECT * FROM memories WHERE content_type=? AND lifecycle IN ({string.Join(",", lives.Select(_ => "?"))}) AND ({string.Join(" OR ", scopeClauses)})";
        var args = new List<object?> { contentType };
        args.AddRange(lives);
        args.AddRange(scopeArgs);
        if (!string.IsNullOrEmpty(role))
        {
            sql += " AND role=?";
            args.Add(role);
        }
        if (cats.Count > 0)
        {
            sql += $" AND category IN ({string.Join(",", cats.Select(_ => "?"))})";
            args.AddRange(cats);
        }
        sql += sharing switch
        {
            "none" => " AND mode=?",
            "facts_only" => " AND (mode=? OR (category IN ('fact','hard_rule') AND lifecycle IN ('validated','active')))",
            "validated" => " AND (mode=? OR (category NOT IN ('style','style_habit','editing_habit') AND lifecycle IN ('validated','active')))",
            _ => " AND (mode=? OR category NOT IN ('style','style_habit','editing_habit'))",
        };
        args.Add(mode);
        sql += " ORDER BY CASE lifecycle WHEN 'active' THEN 0 WHEN 'validated' THEN 1 ELSE 2 END, confidence DESC, updated_at DESC LIMIT ?";
        args.Add(Math.Max(1, Math.Min(1000, limit)));
        lock (_lock)
        {
            return Rows(sql, args.ToArray()).Select(r => MemoryRow(r)!).ToList();
        }
    }
}
