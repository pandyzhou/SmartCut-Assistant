namespace SmartCut.Bridge;

/// <summary>What the bridge hands to the app: the panel's one-shot commands and the full smart edit.</summary>
public interface IBridgeWorker
{
    /// <summary>A one-shot command; the HTTP status and payload to answer with.</summary>
    (int Status, object? Payload) Run(string command, string input = "");

    /// <summary>The full smart edit, reporting each message (log, progress, result or error) as it arrives.</summary>
    void RunSmartEdit(Action<Dictionary<string, object?>> onMessage);
}
