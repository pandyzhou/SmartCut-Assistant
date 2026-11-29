namespace SmartCut.Bridge;

/// <summary>
/// A worker whose full smart edit runs somewhere else (the C# rule workflow) while every
/// other unported command still goes to the inner worker (bridge_worker.py).
/// </summary>
public sealed class SmartEditOverride(IPythonWorker inner, Action<Action<Dictionary<string, object?>>> smartEdit) : IPythonWorker
{
    public (int Status, object? Payload) Run(string command, string input = "") => inner.Run(command, input);

    public void RunSmartEdit(Action<Dictionary<string, object?>> onMessage) => smartEdit(onMessage);
}
