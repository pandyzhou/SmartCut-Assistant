using System.Reflection;
using System.Text;

namespace SmartCut.Core.Subtitles;

/// <summary>
/// Simplified ↔ Traditional Chinese exactly as opencc-python-reimplemented 0.1.7 converts
/// (the converter the Python version uses for its caption tracks), with the same OpenCC
/// dictionaries embedded. Text is split at punctuation and whitespace; each piece takes
/// the longest dictionary match from the left, phrases before single characters, and each
/// character is converted at most once.
/// </summary>
public sealed class OpenCcConverter
{
    private static readonly Lazy<OpenCcConverter> S2TInstance = new(() => new OpenCcConverter("STPhrases.txt", "STCharacters.txt"));
    private static readonly Lazy<OpenCcConverter> T2SInstance = new(() => new OpenCcConverter("TSPhrases.txt", "TSCharacters.txt"));

    /// <summary>The sentence separators of OpenCC's PhraseExtract; no dictionary entry contains them.</summary>
    private static readonly HashSet<int> Separators = PyText.CodePoints(
        "-,.?!*　，。、；：？！…“”‘’『』「」﹁﹂—－（）《》〈〉～．／＼︒︑︔︓︿﹀︹︺︙︐［﹇］﹈︕︖︰︳︴︽︾︵︶｛︷｝︸﹃﹄【︻】︼").ToHashSet();

    private readonly List<Table> _group;

    private OpenCcConverter(params string[] files)
    {
        _group = files.Select(Load).ToList();
    }

    /// <summary>Simplified to Traditional (OpenCC s2t).</summary>
    public static OpenCcConverter S2T => S2TInstance.Value;

    /// <summary>Traditional to Simplified (OpenCC t2s).</summary>
    public static OpenCcConverter T2S => T2SInstance.Value;

    /// <summary>pr_subtitles.to_traditional.</summary>
    public static string ToTraditional(string? text) => S2T.Convert(text ?? "");

    /// <summary>pr_subtitles.to_simplified.</summary>
    public static string ToSimplified(string? text) => T2S.Convert(text ?? "");

    private sealed record Table(int MaxLength, int MinLength, Dictionary<string, string> Map);

    private static Table Load(string file)
    {
        string name = "SmartCut.Core.OpenCC." + file;
        using Stream stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"缺少嵌入的 OpenCC 词典：{name}");
        using var reader = new StreamReader(stream, new UTF8Encoding(false));
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        int maxLength = 1;
        int minLength = 1000;
        while (reader.ReadLine() is { } line)
        {
            string[] parts = Py.Strip(line).Split('\t');
            if (parts.Length != 2)
            {
                throw new InvalidDataException($"OpenCC 词典 {file} 有一行不是“键<Tab>值”：{line}");
            }
            map[parts[0]] = parts[1];
            int length = PyText.Length(parts[0]);
            maxLength = Math.Max(maxLength, length);
            minLength = Math.Min(minLength, length);
        }
        return new Table(maxLength, minLength, map);
    }

    /// <summary>OpenCC.convert.</summary>
    public string Convert(string text)
    {
        var output = new StringBuilder(text.Length);
        var piece = new List<int>();
        int[] points = PyText.CodePoints(text);
        void Flush()
        {
            output.Append(ConvertPiece(piece.ToArray()));
            piece.Clear();
        }
        int i = 0;
        while (i < points.Length)
        {
            if (PyText.IsSpace(points[i]))
            {
                Flush();
                int j = i;
                while (j < points.Length && PyText.IsSpace(points[j]))
                {
                    j++;
                }
                output.Append(PyText.FromCodePoints(points[i..j]));
                i = j;
                continue;
            }
            if (Separators.Contains(points[i]))
            {
                Flush();
                output.Append(char.ConvertFromUtf32(points[i]));
                i++;
                continue;
            }
            piece.Add(points[i]);
            i++;
        }
        Flush();
        return output.ToString();
    }

    private sealed class Node(int[] points, int? hint)
    {
        public int[] Points { get; } = points;

        public string? Value { get; set; }

        public int? Hint { get; set; } = hint;

        public Node? Left { get; set; }

        public Node? Right { get; set; }
    }

    /// <summary>OpenCC._convert for this converter's single dictionary group.</summary>
    private string ConvertPiece(int[] points)
    {
        var root = new Node(points, null);
        var working = new List<Node> { root };
        var unmatched = new List<Node>();
        foreach (Table table in _group)
        {
            while (working.Count > 0)
            {
                Node current = working[^1];
                working.RemoveAt(working.Count - 1);
                var match = FindMatch(current.Points, table, current.Hint);
                if (match is { } found)
                {
                    current.Value = found.Value;
                    current.Hint = null;
                    if (found.Left is not null)
                    {
                        current.Left = new Node(found.Left, found.Length);
                        working.Add(current.Left);
                    }
                    if (found.Right is not null)
                    {
                        current.Right = new Node(found.Right, found.Length);
                        working.Add(current.Right);
                    }
                }
                else
                {
                    unmatched.Add(current);
                    current.Hint = null;
                }
            }
            (working, unmatched) = (unmatched, working);
        }
        var output = new StringBuilder();
        AppendInOrder(root, output);
        return output.ToString();
    }

    private static void AppendInOrder(Node root, StringBuilder output)
    {
        var stack = new Stack<Node>();
        Node? current = root;
        while (true)
        {
            while (current is not null)
            {
                stack.Push(current);
                current = current.Left;
            }
            if (stack.Count == 0)
            {
                break;
            }
            current = stack.Pop();
            output.Append(current.Value ?? PyText.FromCodePoints(current.Points));
            current = current.Right;
        }
    }

    /// <summary>The longest dictionary match, leftmost among equals, and the text either side of it.</summary>
    private static (string Value, int[]? Left, int[]? Right, int Length)? FindMatch(int[] points, Table table, int? hint)
    {
        int n = points.Length;
        int length = Math.Min(n, table.MaxLength);
        if (hint is int h && h != 0)
        {
            length = Math.Min(length, h);
        }
        while (length >= table.MinLength)
        {
            for (int i = 0; i <= n - length; i++)
            {
                if (table.Map.TryGetValue(PyText.FromCodePoints(points.Skip(i).Take(length)), out string? value))
                {
                    int[]? left = i > 0 ? points[..i] : null;
                    int[]? right = i + length < n ? points[(i + length)..] : null;
                    string[] choices = value.Split(' ');
                    return (choices.Length > 1 ? choices[0] : value, left, right, length);
                }
            }
            length--;
        }
        return null;
    }
}
