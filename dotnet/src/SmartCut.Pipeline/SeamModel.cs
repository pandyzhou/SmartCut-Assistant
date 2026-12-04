using SmartCut.Core;
using SmartCut.Core.Editing;
using SmartCut.Core.Settings;
using SmartCut.Llm;

namespace SmartCut.Pipeline;

/// <summary>
/// The director's model for the seam picker, opened on first use and closed with the task:
/// the AI API under the director role when the user configured one, else the local
/// llama-server when it is installed; without either the model-judged pick is skipped (the
/// re-pick after silence removal still runs, without a model, as in Python).
/// </summary>
public sealed class SeamModel(string home, ApiSettings api, IChatModel? injected, Action<string> log, CancellationToken cancel) : IDisposable
{
    private IChatModel? _model = injected;
    private bool _opened = injected is not null;
    private string? _unavailable;
    private LlamaServer? _owned;

    private void Open()
    {
        if (_opened)
        {
            return;
        }
        _opened = true;
        try
        {
            if (api.Enabled)
            {
                _model = new ApiClient(api, Path.Combine(home, "logs", "ai-api.log"), "director");
                log($"  使用 AI API：{_model.Describe}");
                return;
            }
            string? missing = LlamaServer.Unavailable(home);
            if (missing is not null)
            {
                _unavailable = missing;
                return;
            }
            _owned = new LlamaServer(home);
            _model = _owned;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _unavailable = ex.Message;
        }
    }

    /// <summary>The seam picker settings for one finalisation, from conf/director_memory.json and conf/decision.json.</summary>
    public SeamOptions Options()
    {
        Dictionary<string, object?> config = DirectorMemoryConfig.Load(home);
        bool enabled = PyObj.Truthy(config.GetValueOrDefault("seam_pick_enabled", true));
        if (enabled)
        {
            Open();
        }
        IChatModel? model = _model;
        Func<string, string, string>? chat = model is null ? null : (system, user) => model.Chat(system, user, 120, cancel: cancel);
        return new SeamOptions(enabled, chat, _unavailable, SeamPicker.CandidateRank(home));
    }

    /// <summary>silence_trim_enabled in conf/director_memory.json (on unless switched off).</summary>
    public bool SilenceTrim => PyObj.Truthy(DirectorMemoryConfig.Load(home).GetValueOrDefault("silence_trim_enabled", true));

    public void Dispose() => _owned?.Dispose();
}
