using SmartCut.Core;
using SmartCut.Core.Premiere;

namespace SmartCut.Bridge;

/// <summary>
/// The panel's full smart edit (start_smart_edit / _smart_edit_snapshot /
/// claim_smart_edit_result in sync_server.py): the Premiere timeline is frozen by its
/// fingerprint, the edit runs in Python, and the plan is handed over only if the timeline
/// is still the one it was planned on.
/// </summary>
public sealed class SmartEditJob(Func<PrSequence?> loadSequence, IPythonWorker worker, Action<string>? log = null)
{
    private const int MaxLogs = 240;
    private readonly object _lock = new();
    private string _status = "idle";
    private string _message = "";
    private List<string> _logs = [];
    private Dictionary<string, object?> _progress = new();
    private object? _result;
    private string _error = "";
    private string _fingerprint = "";
    private double _startedAt;

    /// <summary>start_smart_edit: freezes the sequence and starts the edit; the snapshot, or why it can't start.</summary>
    public Dictionary<string, object?> Start()
    {
        PrSequence? sequence = loadSequence();
        if (sequence is null)
        {
            return Refusal("还没有 PR 序列数据，先读取当前序列");
        }
        string fingerprint;
        try
        {
            fingerprint = PrWorkflow.SequenceFingerprint(sequence);
        }
        catch (Exception ex)
        {
            return Refusal($"无法冻结 PR 时间轴：{ex.Message}");
        }
        lock (_lock)
        {
            if (_status == "running")
            {
                return Refusal("完整智能剪辑正在运行，请等待");
            }
            _status = "running";
            _message = "冻结 PR 时间轴，准备素材分析";
            _logs = [];
            _progress = new Dictionary<string, object?>();
            _result = null;
            _error = "";
            _fingerprint = fingerprint;
            _startedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
        }
        var thread = new Thread(Run) { IsBackground = true, Name = "pr-smart-edit" };
        thread.Start();
        return Snapshot();
    }

    private void Run()
    {
        bool done = false;
        try
        {
            worker.RunSmartEdit(message =>
            {
                if (done)
                {
                    return;
                }
                if (message.TryGetValue("log", out object? line))
                {
                    // bridge_worker.py already wrote this line to the bridge log.
                    AddLog(PyObj.Str(line), writeLog: false);
                }
                else if (message.TryGetValue("progress", out object? progress))
                {
                    lock (_lock)
                    {
                        _progress = progress is Dictionary<string, object?> map ? new Dictionary<string, object?>(map) : new Dictionary<string, object?>();
                    }
                }
                else if (message.TryGetValue("result", out object? result))
                {
                    done = true;
                    Succeed(result);
                }
                else if (message.TryGetValue("error", out object? error))
                {
                    done = true;
                    Fail(PyObj.Str(error));
                }
            });
            if (!done)
            {
                Fail("Python 子进程没有给出结果");
            }
        }
        catch (Exception ex)
        {
            if (!done)
            {
                Fail(ex.Message);
            }
        }
    }

    private void AddLog(string text, bool writeLog = true)
    {
        if (writeLog)
        {
            log?.Invoke("SMART_EDIT " + text);
        }
        lock (_lock)
        {
            _logs.Add(text);
            if (_logs.Count > MaxLogs)
            {
                _logs.RemoveRange(0, _logs.Count - MaxLogs);
            }
            _message = text;
        }
    }

    private void Succeed(object? result)
    {
        var map = result as Dictionary<string, object?> ?? new Dictionary<string, object?>();
        long count = PyObj.Float(PyObj.Get(map, "count")) is double c ? (long)c : 0;
        double shorten = PyObj.Float(PyObj.Get(map, "expected_shorten")) ?? 0.0;
        lock (_lock)
        {
            _status = "ready";
            _message = $"导演定稿完成：{count} 个删除区间，预计缩短 {Py.FormatFixed(shorten, 2)} 秒";
            _result = result;
        }
    }

    private void Fail(string error)
    {
        AddLog($"完整智能剪辑失败：{error}");
        lock (_lock)
        {
            _status = "failed";
            _error = error;
            _message = $"完整智能剪辑失败：{error}";
        }
    }

    /// <summary>_smart_edit_snapshot: status, logs and progress, with the result itself or a summary of it.</summary>
    public Dictionary<string, object?> Snapshot(bool includeResult = false)
    {
        lock (_lock)
        {
            var payload = new Dictionary<string, object?>
            {
                ["ok"] = true,
                ["status"] = _status,
                ["message"] = _message,
                ["logs"] = _logs.Select(l => (object?)l).ToList(),
                ["log_count"] = (long)_logs.Count,
                ["progress"] = new Dictionary<string, object?>(_progress),
                ["error"] = _error,
                ["started_at"] = _startedAt,
            };
            if (includeResult)
            {
                payload["result"] = _result;
            }
            else if (_result is Dictionary<string, object?> result)
            {
                payload["summary"] = new Dictionary<string, object?>
                {
                    ["count"] = result.TryGetValue("count", out object? count) ? count : 0L,
                    ["expected_shorten"] = result.TryGetValue("expected_shorten", out object? shorten) ? shorten : 0.0,
                    ["director_passed"] = PyObj.Get(result, "director_passed"),
                    ["task_id"] = PyObj.Get(result, "task_id"),
                };
            }
            return payload;
        }
    }

    /// <summary>claim_smart_edit_result: the ready plan, only if Premiere still shows the frozen timeline.</summary>
    public Dictionary<string, object?> Claim()
    {
        Dictionary<string, object?> snapshot = Snapshot(includeResult: true);
        if (!Equals(snapshot["status"], "ready"))
        {
            return new Dictionary<string, object?>
            {
                ["ok"] = false,
                ["error"] = "完整智能剪辑尚未生成可执行方案",
                ["status"] = snapshot["status"],
            };
        }
        PrSequence? sequence = loadSequence();
        if (sequence is null)
        {
            return Refusal("无法重新读取当前 PR 序列");
        }
        string current = PrWorkflow.SequenceFingerprint(sequence);
        string expected;
        lock (_lock)
        {
            expected = _fingerprint;
        }
        if (current != expected)
        {
            return new Dictionary<string, object?>
            {
                ["ok"] = false,
                ["error"] = "规划期间 PR 时间轴已经变化；旧方案已拒绝执行，请重新智能剪辑",
                ["stale"] = true,
            };
        }
        return new Dictionary<string, object?> { ["ok"] = true, ["result"] = snapshot["result"] };
    }

    private static Dictionary<string, object?> Refusal(string error) => new() { ["ok"] = false, ["error"] = error };
}
