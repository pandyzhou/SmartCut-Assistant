namespace SmartCut.Llm;

/// <summary>
/// One conversation turn with a language model: a remote API (<see cref="ApiClient"/>) or the
/// local llama-server (<see cref="LlamaServer"/>). The two are never mixed: when the user picked
/// an API, a remote failure is reported, not answered by a local model.
/// </summary>
public interface IChatModel
{
    /// <summary>What the log calls this model, e.g. "AI API：deepseek / editor / deepseek-chat".</summary>
    string Describe { get; }

    /// <summary>"ai-api" or "local-llm", as the edit plan records it (reviewed_by).</summary>
    string ReviewedBy { get; }

    /// <summary>The model's answer to <paramref name="user"/> under <paramref name="system"/>.</summary>
    string Chat(string system, string user, int maxTokens = 400, double temperature = 0.3, CancellationToken cancel = default);
}

/// <summary>A remote model failure, safe to show: it never contains the key or other credentials (llm_gateway.APIRequestError).</summary>
public sealed class ApiRequestException(string message) : Exception(message);
