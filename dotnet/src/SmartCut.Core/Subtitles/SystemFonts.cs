using System.Buffers.Binary;
using System.Text;

namespace SmartCut.Core.Subtitles;

/// <summary>One installed font: the label shown to people, the family name ASS uses, and whether it has Chinese glyphs.</summary>
public sealed record SystemFont(string Label, string Family, string Path, bool Cjk, string Stem);

/// <summary>
/// subtitles.list_fonts / default_font / font_exists: the fonts in Windows' and the user's font
/// folders, named from their OpenType name table (Chinese and English family names), with CJK
/// coverage read from the cmap ("中" present); a burn-in whose style font is missing falls back
/// to a regular-weight sans-serif CJK font so captions never turn into boxes.
/// </summary>
public static class SystemFonts
{
    private static readonly Dictionary<string, (string? Zh, string? En, bool Cjk)> Cache = new(StringComparer.OrdinalIgnoreCase);

    private static ushort U16(ReadOnlySpan<byte> b, int at) => BinaryPrimitives.ReadUInt16BigEndian(b[at..]);

    private static uint U32(ReadOnlySpan<byte> b, int at) => BinaryPrimitives.ReadUInt32BigEndian(b[at..]);

    private static byte[] ReadAt(FileStream stream, long offset, int count)
    {
        stream.Seek(offset, SeekOrigin.Begin);
        var buffer = new byte[count];
        int read = stream.ReadAtLeast(buffer, count, throwOnEndOfStream: false);
        return buffer[..read];
    }

    /// <summary>The table directory of the first face: (head bytes, base offset).</summary>
    private static (byte[] Head, int Base)? Directory(FileStream stream, int extra)
    {
        byte[] head = ReadAt(stream, 0, 65536);
        if (head.Length < 12)
        {
            return null;
        }
        int baseOffset = 0;
        if (head.AsSpan(0, 4).SequenceEqual("ttcf"u8))
        {
            if (U32(head, 8) < 1)
            {
                return null;
            }
            baseOffset = (int)U32(head, 12);
            if (baseOffset + 12 > head.Length)
            {
                head = ReadAt(stream, 0, baseOffset + extra);
            }
        }
        return (head, baseOffset);
    }

    private static uint? TableOffset(byte[] head, int baseOffset, string tag, out uint length)
    {
        length = 0;
        int count = U16(head, baseOffset + 4);
        for (int i = 0; i < Math.Min(count, 200); i++)
        {
            int rec = baseOffset + 12 + (i * 16);
            if (rec + 16 > head.Length)
            {
                break;
            }
            if (Encoding.ASCII.GetString(head, rec, 4) == tag)
            {
                length = U32(head, rec + 12);
                return U32(head, rec + 8);
            }
        }
        return null;
    }

    /// <summary>_read_name_table: (Chinese family name, English family name).</summary>
    public static (string? Zh, string? En) ReadNames(string path)
    {
        try
        {
            using FileStream stream = File.OpenRead(path);
            if (Directory(stream, 4096) is not { } dir)
            {
                return (null, null);
            }
            var (head, baseOffset) = dir;
            if (TableOffset(head, baseOffset, "name", out uint nameLength) is not uint nameOffset)
            {
                return (null, null);
            }
            byte[] data = ReadAt(stream, nameOffset, nameLength > 0 ? (int)nameLength : 262144);
            if (data.Length < 6)
            {
                return (null, null);
            }
            int count = U16(data, 2), strings = U16(data, 4);
            string? zh = null, en = null;
            for (int i = 0; i < Math.Min(count, 400); i++)
            {
                int r = 6 + (i * 12);
                if (r + 12 > data.Length)
                {
                    break;
                }
                int pid = U16(data, r), lang = U16(data, r + 4), nid = U16(data, r + 6), length = U16(data, r + 8), off = U16(data, r + 10);
                if (nid != 1)
                {
                    continue;
                }
                int start = strings + off;
                if (start >= data.Length || length == 0)
                {
                    continue;
                }
                byte[] raw = data[start..Math.Min(data.Length, start + length)];
                string text = pid == 3 ? Encoding.BigEndianUnicode.GetString(raw) : Encoding.Latin1.GetString(raw);
                // Python strips "\\x00 " — a backslash, 'x', '0' and spaces — then whitespace.
                text = text.Trim('\\', 'x', '0', ' ').Trim();
                if (text.Length == 0)
                {
                    continue;
                }
                if (lang is 0x0804 or 0x0404 or 0x0C04 && zh is null)
                {
                    zh = text;
                }
                else if (lang == 0x0409 && en is null)
                {
                    en = text;
                }
            }
            return (zh, en);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or IndexOutOfRangeException)
        {
            return (null, null);
        }
    }

    /// <summary>_covers_cjk: whether the cmap maps U+4E2D (中).</summary>
    public static bool CoversCjk(string path)
    {
        try
        {
            using FileStream stream = File.OpenRead(path);
            if (Directory(stream, 8192) is not { } dir)
            {
                return false;
            }
            var (head, baseOffset) = dir;
            if (TableOffset(head, baseOffset, "cmap", out _) is not uint cmapOffset)
            {
                return false;
            }
            byte[] data = ReadAt(stream, cmapOffset, 262144);
            if (data.Length < 4)
            {
                return false;
            }
            const uint Target = 0x4E2D;
            int tables = U16(data, 2);
            for (int i = 0; i < Math.Min(tables, 32); i++)
            {
                int rec = 4 + (i * 8);
                if (rec + 8 > data.Length)
                {
                    break;
                }
                int pid = U16(data, rec), eid = U16(data, rec + 2);
                int off = (int)U32(data, rec + 4);
                if (!(pid == 3 && eid is 1 or 10 or 0 || pid == 0 && eid is 3 or 4))
                {
                    continue;
                }
                if (off < 0 || off + 4 > data.Length)
                {
                    continue;
                }
                ReadOnlySpan<byte> sub = data.AsSpan(off, Math.Min(262144, data.Length - off));
                int format = U16(sub, 0);
                if (format == 4)
                {
                    int segX2 = U16(sub, 6);
                    int startsOffset = 16 + segX2;
                    for (int k = 0; k < segX2 / 2; k++)
                    {
                        if (startsOffset + (2 * k) + 2 > sub.Length || 14 + (2 * k) + 2 > sub.Length)
                        {
                            break;
                        }
                        uint end = U16(sub, 14 + (2 * k)), start = U16(sub, startsOffset + (2 * k));
                        if (start <= Target && Target <= end)
                        {
                            return true;
                        }
                    }
                }
                else if (format == 12)
                {
                    uint groups = U32(sub, 12);
                    for (int k = 0; k < Math.Min(groups, 5000); k++)
                    {
                        int g = 16 + (k * 12);
                        if (g + 12 > sub.Length)
                        {
                            break;
                        }
                        if (U32(sub, g) <= Target && Target <= U32(sub, g + 4))
                        {
                            return true;
                        }
                    }
                }
            }
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or IndexOutOfRangeException)
        {
            return false;
        }
    }

    /// <summary>list_fonts(detail=True): CJK fonts first, then the preferred families, one entry per family.</summary>
    public static List<SystemFont> List()
    {
        var files = new List<string>();
        string windows = Environment.GetFolderPath(Environment.SpecialFolder.Fonts);
        foreach (string folder in new[] { windows, System.IO.Path.Combine(Environment.GetEnvironmentVariable("LOCALAPPDATA") ?? "", "Microsoft", "Windows", "Fonts") })
        {
            if (folder.Length > 0 && System.IO.Directory.Exists(folder))
            {
                files.AddRange(System.IO.Directory.GetFiles(folder));
            }
        }
        var fonts = new List<SystemFont>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string file in files)
        {
            string ext = System.IO.Path.GetExtension(file).ToLowerInvariant();
            if (ext is not (".ttf" or ".otf" or ".ttc") || !seen.Add(System.IO.Path.GetFileName(file)))
            {
                continue;
            }
            if (!Cache.TryGetValue(file, out var info))
            {
                var (zh, en) = ReadNames(file);
                info = (zh, en, CoversCjk(file));
                Cache[file] = info;
            }
            string stem = System.IO.Path.GetFileNameWithoutExtension(file);
            string family = info.En ?? stem;
            string label = info.Zh ?? info.En ?? stem;
            if (info.Zh is not null && info.En is not null && info.Zh != info.En)
            {
                label = $"{info.Zh}（{info.En}）";
            }
            fonts.Add(new SystemFont(label, family, file, info.Cjk, stem));
        }
        string[] prefer = ["思源", "Source Han", "微软雅黑", "Microsoft YaHei", "Noto", "Alibaba", "HarmonyOS", "MiSans", "OPPO", "方正", "汉仪", "黑体", "宋体"];
        var ordered = fonts.OrderBy(f => f.Cjk ? 0 : 1)
            .ThenBy(f => prefer.Any(p => f.Label.Contains(p, StringComparison.OrdinalIgnoreCase)) ? 0 : 1)
            .ThenBy(f => f.Label, StringComparer.Ordinal).ToList();
        var unique = new List<SystemFont>();
        var families = new HashSet<string>();
        foreach (SystemFont font in ordered)
        {
            if (families.Add(font.Family))
            {
                unique.Add(font);
            }
        }
        return unique;
    }

    public static bool Exists(string family) => List().Any(f => f.Family == family);

    /// <summary>default_font: a regular-weight sans-serif font with Chinese glyphs ("" when none).</summary>
    public static string Default()
    {
        var good = List().Where(f => f.Cjk).ToList();
        if (good.Count == 0)
        {
            return "";
        }
        string[] sans = ["sans", "hei", "yahei", "雅黑", "黑体", "misans", "harmony", "alibaba", "deng", "等线"];
        string[] serif = ["serif", "song", "宋", "明体", "楷", "仿宋"];
        string[] heavy = ["black", "heavy", "bold", "thin", "light", "semi", "extra", "demi", "ultra"];
        int Score(SystemFont f)
        {
            string blob = (f.Label + " " + f.Family).ToLowerInvariant();
            int s = 0;
            if (sans.Any(k => blob.Contains(k, StringComparison.Ordinal)))
            {
                s += 6;
            }
            if (serif.Any(k => blob.Contains(k, StringComparison.Ordinal)))
            {
                s -= 5;
            }
            bool isHeavy = heavy.Any(k => blob.Contains(k, StringComparison.Ordinal));
            s += isHeavy ? -4 : 3;
            if (PyText.Length(f.Family) <= 18)
            {
                s += 1;
            }
            return -s;
        }
        return good.OrderBy(Score).First().Family;
    }
}
