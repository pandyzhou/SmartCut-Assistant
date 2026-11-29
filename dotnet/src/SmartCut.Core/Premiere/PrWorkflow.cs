using System.Security.Cryptography;
using System.Text;

namespace SmartCut.Core.Premiere;

/// <summary>
/// Turns the source-time keep spans of an edit into commands on the current Premiere
/// timeline (pr_workflow.py). Premiere keeps owning the timeline; this only works out
/// what to delete from each clip and in which order.
/// </summary>
public static class PrWorkflow
{
    /// <summary>Shorter deletes are not worth a Premiere edit.</summary>
    public const double MinDeleteSeconds = 0.15;

    /// <summary>Shorter keeps are residue (often one frame) and would flash on the rebuilt timeline.</summary>
    public const double MinKeepSeconds = 0.10;

    /// <summary>Spans this close count as touching.</summary>
    public const double TimeTolerance = 0.04;

    /// <summary>Valid spans (end after start), sorted, touching ones merged.</summary>
    public static List<Interval> NormalizedSpans(IEnumerable<Interval> spans)
    {
        var sorted = spans
            .Where(s => !(s.End <= s.Start))
            .OrderBy(s => s.Start)
            .ThenBy(s => s.End)
            .ToList();
        var merged = new List<Interval>();
        foreach (var (a, b) in sorted)
        {
            if (merged.Count > 0 && a <= merged[^1].End + TimeTolerance)
            {
                merged[^1] = merged[^1] with { End = Py.Max(merged[^1].End, b) };
            }
            else
            {
                merged.Add(new Interval(a, b));
            }
        }
        return merged;
    }

    /// <summary>
    /// Keep spans safe to rebuild as Premiere clips: neighbours merged first, then spans
    /// too short to be a deliberate edit dropped. Deletes, the rebuild and subtitle
    /// remapping must all use this one set.
    /// </summary>
    public static List<Interval> CanonicalKeepSpans(IEnumerable<Interval> spans) =>
        NormalizedSpans(spans).Where(s => s.End - s.Start >= MinKeepSeconds).ToList();

    /// <summary>
    /// The timeline ranges to delete so that only the keep spans remain, never across an
    /// existing edit point, ordered back to front so earlier positions stay valid while
    /// the timeline shortens.
    /// </summary>
    public static List<PrDeleteRange> DeleteRangesFromKeep(IReadOnlyList<PrClip> videoClips, IEnumerable<Interval> keepSpans)
    {
        var keep = CanonicalKeepSpans(keepSpans);
        var deletes = new List<PrDeleteRange>();
        for (int clipNo = 0; clipNo < videoClips.Count; clipNo++)
        {
            PrClip clip = videoClips[clipNo];
            double sourceIn = clip.In;
            double sourceOut = clip.Out;
            double timelineStart = clip.Start;
            double timelineEnd = clip.End;

            var inside = new List<Interval>();
            foreach (var (a, b) in keep)
            {
                double lo = Py.Max(sourceIn, a);
                double hi = Py.Min(sourceOut, b);
                if (hi > lo + TimeTolerance)
                {
                    inside.Add(new Interval(lo, hi));
                }
            }

            double cursor = sourceIn;
            var gaps = new List<Interval>();
            foreach (var (a, b) in NormalizedSpans(inside))
            {
                if (a > cursor + MinDeleteSeconds)
                {
                    gaps.Add(new Interval(cursor, a));
                }
                cursor = Py.Max(cursor, b);
            }
            if (sourceOut > cursor + MinDeleteSeconds)
            {
                gaps.Add(new Interval(cursor, sourceOut));
            }

            foreach (var (a, b) in gaps)
            {
                double ta = timelineStart + (a - sourceIn);
                double tb = timelineStart + (b - sourceIn);
                ta = Py.Max(timelineStart, Py.Min(ta, timelineEnd));
                tb = Py.Max(timelineStart, Py.Min(tb, timelineEnd));
                if (tb > ta + MinDeleteSeconds)
                {
                    deletes.Add(new PrDeleteRange(Py.Round(ta, 3), Py.Round(tb, 3), Py.Round(tb - ta, 3), clipNo));
                }
            }
        }
        return deletes.OrderBy(r => -r.Start).ThenBy(r => -r.End).ToList();
    }

    /// <summary>
    /// Panel steps for each delete: a razor cut (Ctrl+K) at its start unless that is
    /// already an edit point, then a ripple trim (Q) at its end.
    /// </summary>
    public static List<PrOperation> OperationsForRanges(IEnumerable<PrDeleteRange> ranges, IReadOnlyList<PrClip> videoClips)
    {
        var ops = new List<PrOperation>();
        foreach (PrDeleteRange row in ranges)
        {
            PrClip clip = videoClips[row.Clip];
            if (row.Start > clip.Start + TimeTolerance)
            {
                ops.Add(new PrOperation("seek", T: Py.Round(row.Start, 3)));
                ops.Add(new PrOperation("key", K: "Ctrl+K"));
            }
            ops.Add(new PrOperation("seek", T: Py.Round(row.End, 3)));
            ops.Add(new PrOperation("key", K: "Q", Expected: row.Expected));
        }
        return ops;
    }

    /// <summary>
    /// A stable identity of the exact timeline an edit was planned on: SHA-256 of the same
    /// canonical JSON Python builds, so either side can check the other's result.
    /// Relative and empty paths resolve against <paramref name="cwd"/> (the current directory by default).
    /// </summary>
    public static string SequenceFingerprint(PrSequence? sequence, string? cwd = null)
    {
        IReadOnlyList<PrTrack> tracks = sequence?.Tracks ?? Array.Empty<PrTrack>();
        IReadOnlyList<PrClip> clips = sequence?.Clips ?? Array.Empty<PrClip>();
        var payload = new Dictionary<string, object?>
        {
            ["name"] = sequence?.Name ?? "",
            ["project_path"] = NtPath.NormCaseAbs(sequence?.ProjectPath, cwd),
            ["tracks"] = tracks.Select(t => new object?[] { t.Kind, t.Track, t.Muted }).ToList(),
            ["clips"] = clips.Select(c => new object?[]
            {
                c.Kind,
                c.Track,
                Py.Round(c.Start, 6),
                Py.Round(c.End, 6),
                Py.Round(c.In, 6),
                Py.Round(c.Out, 6),
                NtPath.NormCaseAbs(c.Path, cwd),
            }).ToList(),
        };
        byte[] raw = Encoding.UTF8.GetBytes(PyJson.Dumps(payload));
        return Convert.ToHexStringLower(SHA256.HashData(raw));
    }
}
