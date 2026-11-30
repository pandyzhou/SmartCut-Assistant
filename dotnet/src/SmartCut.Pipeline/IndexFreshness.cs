using System.Text.Json;
using SmartCut.Core;
using SmartCut.Core.Asr;
using SmartCut.Media;

namespace SmartCut.Pipeline;

/// <summary>Whether an index can be reused for a source, and why (index.index_freshness's verdict).</summary>
public sealed record Freshness(bool Reusable, string Reason, bool Legacy = false);

/// <summary>
/// index.index_freshness for the C# workflow: the AI backend signature (when one is given), the
/// stored source path, the ASR profile signature and the sampled source identity must all
/// still match.
/// </summary>
public static class IndexFreshness
{
    public static Freshness Check(string indexJson, string source, string home, string? backendSignature = null)
    {
        Dictionary<string, object?> data;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(File.ReadAllBytes(indexJson));
            if (PyObj.FromJson(doc.RootElement) is not Dictionary<string, object?> map)
            {
                return new Freshness(false, "index_payload_invalid");
            }
            data = map;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return new Freshness(false, "index_unreadable");
        }
        object? storedSignature = data.TryGetValue("ai_backend_signature", out object? signatureValue) ? signatureValue : "local";
        if (backendSignature is not null && !(storedSignature is string signature && signature == backendSignature))
        {
            return new Freshness(false, "ai_backend_changed");
        }
        string sourcePath;
        try
        {
            sourcePath = MediaIdentity.NormalizedPath(source);
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
        {
            return new Freshness(false, "source_invalid");
        }
        if (!File.Exists(sourcePath))
        {
            return new Freshness(false, "source_missing");
        }
        string stored = PyObj.Str(data.GetValueOrDefault("source") ?? "");
        if (stored.Length == 0 || MediaIdentity.NormalizedPath(stored) != sourcePath)
        {
            return new Freshness(false, "source_path_mismatch");
        }
        string? asr = AsrStale(data, home);
        if (asr is not null)
        {
            return new Freshness(false, asr);
        }
        if (data.GetValueOrDefault("source_identity") is Dictionary<string, object?> saved)
        {
            bool ok = MediaIdentity.Matches(saved, MediaIdentity.SourceIdentity(sourcePath));
            return new Freshness(ok, ok ? "identity_match" : "source_identity_mismatch");
        }
        // Indexes older than source identities: the source must not be newer than the index file.
        long sourceTime = MediaIdentity.MtimeNs(sourcePath);
        long indexTime = MediaIdentity.MtimeNs(Path.GetFullPath(indexJson));
        bool fresh = sourceTime <= indexTime;
        return new Freshness(fresh, fresh ? "legacy_path_and_timestamp_match" : "legacy_source_newer_than_index", Legacy: true);
    }

    /// <summary>_asr_profile_freshness: why the transcript was made with other settings, or null.</summary>
    private static string? AsrStale(Dictionary<string, object?> data, string home)
    {
        if (data.GetValueOrDefault("asr_requested") is not true && !PyObj.Truthy(data.GetValueOrDefault("segments")))
        {
            return null;
        }
        if (data.GetValueOrDefault("asr_profile") is not Dictionary<string, object?> saved || !PyObj.Truthy(saved.GetValueOrDefault("signature")))
        {
            return "asr_profile_missing";
        }
        if (!EditPlanEquals(saved.GetValueOrDefault("version"), (long)AsrProfile.Version))
        {
            return "asr_profile_version_changed";
        }
        string modelSize = AsrHints.ConfiguredModel(home, Environment.GetEnvironmentVariable);
        object? current = AsrProfile.Compute(home, modelSize).GetValueOrDefault("signature");
        return PyObj.Str(saved["signature"]) == PyObj.Str(current) ? null : "asr_profile_changed";
    }

    private static bool EditPlanEquals(object? a, object? b) => SmartCut.Core.Editing.EditPlan.PyEquals(a, b);
}
