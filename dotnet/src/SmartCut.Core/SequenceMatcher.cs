namespace SmartCut.Core;

/// <summary>One edit step between two sequences, as difflib's get_opcodes reports it.</summary>
public readonly record struct Opcode(string Tag, int I1, int I2, int J1, int J2);

/// <summary>
/// difflib.SequenceMatcher with no junk function and autojunk off (the way the original code
/// uses it), on sequences of ints such as code points. Same matching blocks and opcodes as Python.
/// </summary>
public sealed class SequenceMatcher
{
    private readonly int[] _a;
    private readonly int[] _b;
    private readonly Dictionary<int, List<int>> _b2j = new();

    public SequenceMatcher(int[] a, int[] b)
    {
        _a = a;
        _b = b;
        for (int j = 0; j < b.Length; j++)
        {
            if (!_b2j.TryGetValue(b[j], out List<int>? indices))
            {
                indices = new List<int>();
                _b2j[b[j]] = indices;
            }
            indices.Add(j);
        }
    }

    /// <summary>find_longest_match: the longest common block within a[alo:ahi] and b[blo:bhi], earliest in a, then in b.</summary>
    public (int I, int J, int Size) FindLongestMatch(int alo, int ahi, int blo, int bhi)
    {
        int besti = alo;
        int bestj = blo;
        int bestsize = 0;
        var j2len = new Dictionary<int, int>();
        for (int i = alo; i < ahi; i++)
        {
            var newj2len = new Dictionary<int, int>();
            if (_b2j.TryGetValue(_a[i], out List<int>? indices))
            {
                foreach (int j in indices)
                {
                    if (j < blo)
                    {
                        continue;
                    }
                    if (j >= bhi)
                    {
                        break;
                    }
                    int k = (j2len.TryGetValue(j - 1, out int previous) ? previous : 0) + 1;
                    newj2len[j] = k;
                    if (k > bestsize)
                    {
                        besti = i - k + 1;
                        bestj = j - k + 1;
                        bestsize = k;
                    }
                }
            }
            j2len = newj2len;
        }
        // Without junk the extension loops only matter in theory; kept for fidelity.
        while (besti > alo && bestj > blo && _a[besti - 1] == _b[bestj - 1])
        {
            besti--;
            bestj--;
            bestsize++;
        }
        while (besti + bestsize < ahi && bestj + bestsize < bhi && _a[besti + bestsize] == _b[bestj + bestsize])
        {
            bestsize++;
        }
        return (besti, bestj, bestsize);
    }

    /// <summary>get_matching_blocks: non-adjacent matching blocks, ending with (len(a), len(b), 0).</summary>
    public List<(int I, int J, int Size)> GetMatchingBlocks()
    {
        int la = _a.Length;
        int lb = _b.Length;
        var queue = new List<(int Alo, int Ahi, int Blo, int Bhi)> { (0, la, 0, lb) };
        var blocks = new List<(int I, int J, int Size)>();
        while (queue.Count > 0)
        {
            var (alo, ahi, blo, bhi) = queue[^1];
            queue.RemoveAt(queue.Count - 1);
            var (i, j, k) = FindLongestMatch(alo, ahi, blo, bhi);
            if (k > 0)
            {
                blocks.Add((i, j, k));
                if (alo < i && blo < j)
                {
                    queue.Add((alo, i, blo, j));
                }
                if (i + k < ahi && j + k < bhi)
                {
                    queue.Add((i + k, ahi, j + k, bhi));
                }
            }
        }
        blocks = blocks.OrderBy(m => m.I).ThenBy(m => m.J).ThenBy(m => m.Size).ToList();
        var nonAdjacent = new List<(int I, int J, int Size)>();
        int i1 = 0;
        int j1 = 0;
        int k1 = 0;
        foreach (var (i2, j2, k2) in blocks)
        {
            if (i1 + k1 == i2 && j1 + k1 == j2)
            {
                k1 += k2;
            }
            else
            {
                if (k1 > 0)
                {
                    nonAdjacent.Add((i1, j1, k1));
                }
                (i1, j1, k1) = (i2, j2, k2);
            }
        }
        if (k1 > 0)
        {
            nonAdjacent.Add((i1, j1, k1));
        }
        nonAdjacent.Add((la, lb, 0));
        return nonAdjacent;
    }

    /// <summary>get_opcodes: replace, delete, insert and equal steps turning a into b.</summary>
    public List<Opcode> GetOpcodes()
    {
        int i = 0;
        int j = 0;
        var answer = new List<Opcode>();
        foreach (var (ai, bj, size) in GetMatchingBlocks())
        {
            string tag = "";
            if (i < ai && j < bj)
            {
                tag = "replace";
            }
            else if (i < ai)
            {
                tag = "delete";
            }
            else if (j < bj)
            {
                tag = "insert";
            }
            if (tag.Length > 0)
            {
                answer.Add(new Opcode(tag, i, ai, j, bj));
            }
            i = ai + size;
            j = bj + size;
            if (size > 0)
            {
                answer.Add(new Opcode("equal", ai, i, bj, j));
            }
        }
        return answer;
    }
}
