using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.RegularExpressions;

namespace SmartCut.Core;

/// <summary>
/// The Python built-ins the original SmartCut code depends on, reproduced so the
/// port computes the same numbers, text and hashes: round(), float repr,
/// two-argument min()/max(), str.strip()/splitlines(), and float()/int() on text.
/// </summary>
public static partial class Py
{
    /// <summary>Python <c>min(a, b)</c>: the first argument unless the second is smaller (NaN never is).</summary>
    public static double Min(double a, double b) => b < a ? b : a;

    /// <summary>Python <c>max(a, b)</c>: the first argument unless the second is larger (NaN never is).</summary>
    public static double Max(double a, double b) => b > a ? b : a;

    /// <summary>
    /// Python <c>round(x, ndigits)</c> for ndigits ≥ 0: the exact binary value rounded
    /// half to even at that decimal place, read back as the nearest double.
    /// </summary>
    public static double Round(double x, int ndigits)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(ndigits);
        if (!double.IsFinite(x) || x == 0)
        {
            return x;
        }
        long bits = BitConverter.DoubleToInt64Bits(x);
        bool negative = bits < 0;
        int exponent = (int)((bits >> 52) & 0x7FF);
        long fraction = bits & 0xF_FFFF_FFFF_FFFFL;
        BigInteger mantissa = exponent == 0 ? fraction : fraction | (1L << 52);
        int binaryExponent = exponent == 0 ? -1074 : exponent - 1075;
        if (binaryExponent >= 0)
        {
            return x; // a whole number: nothing after the point to round
        }
        BigInteger scaled = mantissa * BigInteger.Pow(10, ndigits);
        BigInteger denominator = BigInteger.One << -binaryExponent;
        BigInteger quotient = BigInteger.DivRem(scaled, denominator, out BigInteger remainder);
        int half = (remainder * 2).CompareTo(denominator);
        if (half > 0 || (half == 0 && !quotient.IsEven))
        {
            quotient += 1;
        }
        if (quotient.IsZero)
        {
            return negative ? double.NegativeZero : 0.0;
        }
        string digits = quotient.ToString(CultureInfo.InvariantCulture);
        string text = ndigits == 0 ? digits
            : digits.Length > ndigits ? digits[..^ndigits] + "." + digits[^ndigits..]
            : "0." + new string('0', ndigits - digits.Length) + digits;
        double rounded = double.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture);
        return negative ? -rounded : rounded;
    }

    /// <summary>
    /// Python 3.12+ <c>sum()</c> of floats: Neumaier's compensated summation, starting from the
    /// int 0 (so a first -0.0 counts as 0.0). An empty sequence gives 0.
    /// </summary>
    public static double Sum(IEnumerable<double> values)
    {
        using IEnumerator<double> items = values.GetEnumerator();
        if (!items.MoveNext())
        {
            return 0.0;
        }
        double result = 0.0 + items.Current;
        double compensation = 0.0;
        while (items.MoveNext())
        {
            double x = items.Current;
            double t = result + x;
            if (Math.Abs(result) >= Math.Abs(x))
            {
                compensation += (result - t) + x;
            }
            else
            {
                compensation += (x - t) + result;
            }
            result = t;
        }
        if (compensation != 0 && double.IsFinite(compensation))
        {
            result += compensation;
        }
        return result;
    }

    /// <summary>Python <c>"%.Nf" % x</c>: fixed notation, the exact value rounded half to even.</summary>
    public static string FormatFixed(double x, int digits)
    {
        if (double.IsNaN(x))
        {
            return "nan";
        }
        if (double.IsInfinity(x))
        {
            return x > 0 ? "inf" : "-inf";
        }
        return Round(x, digits).ToString("F" + digits.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Python <c>format(x, "g")</c> (also <c>f"{x:g}"</c>): the exact value rounded half to even
    /// to six significant digits, trailing zeros dropped, exponent notation below 1e-4 or from 1e6.
    /// </summary>
    public static string FormatG(double x)
    {
        const int Precision = 6;
        if (double.IsNaN(x))
        {
            return "nan";
        }
        if (double.IsInfinity(x))
        {
            return x > 0 ? "inf" : "-inf";
        }
        if (x == 0)
        {
            return double.IsNegative(x) ? "-0" : "0";
        }
        long bits = BitConverter.DoubleToInt64Bits(x);
        int biased = (int)((bits >> 52) & 0x7FF);
        long fraction = bits & 0xF_FFFF_FFFF_FFFFL;
        BigInteger numerator = biased == 0 ? fraction : fraction | (1L << 52);
        int binaryExponent = biased == 0 ? -1074 : biased - 1075;
        BigInteger denominator = BigInteger.One;
        if (binaryExponent >= 0)
        {
            numerator <<= binaryExponent;
        }
        else
        {
            denominator <<= -binaryExponent;
        }

        // |x| = numerator / denominator exactly; find e with 10^e <= |x| < 10^(e+1).
        int e = (int)Math.Floor(Math.Log10(Math.Abs(x)));
        while (Compare(numerator, denominator, e) < 0)
        {
            e--;
        }
        while (Compare(numerator, denominator, e + 1) >= 0)
        {
            e++;
        }

        int scale = Precision - 1 - e;
        BigInteger top = scale >= 0 ? numerator * BigInteger.Pow(10, scale) : numerator;
        BigInteger bottom = scale >= 0 ? denominator : denominator * BigInteger.Pow(10, -scale);
        BigInteger quotient = BigInteger.DivRem(top, bottom, out BigInteger remainder);
        int half = (remainder * 2).CompareTo(bottom);
        if (half > 0 || (half == 0 && !quotient.IsEven))
        {
            quotient += 1;
        }
        if (quotient == BigInteger.Pow(10, Precision))
        {
            quotient /= 10;
            e++;
        }
        string digits = quotient.ToString(CultureInfo.InvariantCulture).TrimEnd('0');

        var sb = new StringBuilder();
        if (x < 0)
        {
            sb.Append('-');
        }
        if (e < -4 || e >= Precision)
        {
            sb.Append(digits[0]);
            if (digits.Length > 1)
            {
                sb.Append('.').Append(digits, 1, digits.Length - 1);
            }
            sb.Append('e').Append(e < 0 ? '-' : '+')
              .Append(Math.Abs(e).ToString("00", CultureInfo.InvariantCulture));
        }
        else if (e < 0)
        {
            sb.Append("0.").Append('0', -e - 1).Append(digits);
        }
        else if (digits.Length <= e + 1)
        {
            sb.Append(digits).Append('0', e + 1 - digits.Length);
        }
        else
        {
            sb.Append(digits, 0, e + 1).Append('.').Append(digits, e + 1, digits.Length - e - 1);
        }
        return sb.ToString();

        // Sign of numerator/denominator - 10^power.
        static int Compare(BigInteger numerator, BigInteger denominator, int power) => power >= 0
            ? numerator.CompareTo(denominator * BigInteger.Pow(10, power))
            : (numerator * BigInteger.Pow(10, -power)).CompareTo(denominator);
    }

    /// <summary>Python float <c>x // y</c>: floor of the quotient, computed from fmod as CPython does.</summary>
    public static double FloorDiv(double x, double y) => DivMod(x, y).Quotient;

    /// <summary>Python float <c>x % y</c>: the remainder with the sign of y.</summary>
    public static double Mod(double x, double y) => DivMod(x, y).Remainder;

    private static (double Quotient, double Remainder) DivMod(double x, double y)
    {
        double mod = CFmod(x, y);
        double div = (x - mod) / y;
        if (mod != 0)
        {
            if ((y < 0) != (mod < 0))
            {
                mod += y;
                div -= 1.0;
            }
        }
        else
        {
            mod = Math.CopySign(0.0, y);
        }
        double floorDiv;
        if (div != 0)
        {
            floorDiv = Math.Floor(div);
            if (div - floorDiv > 0.5)
            {
                floorDiv += 1.0;
            }
        }
        else
        {
            floorDiv = Math.CopySign(0.0, x / y);
        }
        return (floorDiv, mod);
    }

    /// <summary>C fmod: the remainder with the sign of x (C#'s % on doubles).</summary>
    private static double CFmod(double x, double y) => x % y;

    /// <summary>Python <c>round(x)</c>: the nearest integer, halves to even.</summary>
    public static long RoundToInteger(double x) => checked((long)Math.Round(x, MidpointRounding.ToEven));

    /// <summary>Python <c>repr(x)</c> of a float: the shortest digits that read back as x, laid out as Python does.</summary>
    public static string Repr(double x)
    {
        if (double.IsNaN(x))
        {
            return "nan";
        }
        if (double.IsInfinity(x))
        {
            return x > 0 ? "inf" : "-inf";
        }
        return FormatFinite(x);
    }

    /// <summary>
    /// A finite double the way Python prints it: fixed notation while the decimal point
    /// falls within 16 digits and no more than 4 zeros follow it, exponent notation otherwise.
    /// </summary>
    internal static string FormatFinite(double x)
    {
        if (x == 0)
        {
            return double.IsNegative(x) ? "-0.0" : "0.0";
        }
        // .NET's "R" gives the same shortest round-trip digits as Python's repr;
        // only the layout differs, so take the digits and the point apart.
        string r = Math.Abs(x).ToString("R", CultureInfo.InvariantCulture);
        int e = r.IndexOfAny(['E', 'e']);
        string mantissa = e >= 0 ? r[..e] : r;
        int exponent = e >= 0
            ? int.Parse(r[(e + 1)..], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture)
            : 0;
        int dot = mantissa.IndexOf('.');
        string whole = dot >= 0 ? mantissa[..dot] : mantissa;
        string all = whole + (dot >= 0 ? mantissa[(dot + 1)..] : "");
        int point = whole.Length + exponent; // x = 0.<all> × 10^point
        int lead = 0;
        while (lead < all.Length && all[lead] == '0')
        {
            lead++;
        }
        string digits = all[lead..].TrimEnd('0');
        point -= lead;

        var sb = new StringBuilder();
        if (x < 0)
        {
            sb.Append('-');
        }
        if (point > -4 && point <= 16)
        {
            if (point <= 0)
            {
                sb.Append("0.").Append('0', -point).Append(digits);
            }
            else if (point >= digits.Length)
            {
                sb.Append(digits).Append('0', point - digits.Length).Append(".0");
            }
            else
            {
                sb.Append(digits, 0, point).Append('.').Append(digits, point, digits.Length - point);
            }
        }
        else
        {
            int shown = point - 1;
            sb.Append(digits[0]);
            if (digits.Length > 1)
            {
                sb.Append('.').Append(digits, 1, digits.Length - 1);
            }
            sb.Append('e').Append(shown < 0 ? '-' : '+')
              .Append(Math.Abs(shown).ToString("00", CultureInfo.InvariantCulture));
        }
        return sb.ToString();
    }

    /// <summary>Python <c>str.isspace()</c> for one character.</summary>
    public static bool IsSpace(char c) =>
        c is '\t' or '\n' or '\v' or '\f' or '\r' or ' '
        || (c >= 0x1C && c <= 0x1F)
        || c == 0x85 || c == 0xA0 || c == 0x1680
        || (c >= 0x2000 && c <= 0x200A)
        || c == 0x2028 || c == 0x2029 || c == 0x202F || c == 0x205F || c == 0x3000;

    /// <summary>Python <c>str.strip()</c> with no argument.</summary>
    public static string Strip(string s)
    {
        int start = 0;
        int end = s.Length;
        while (start < end && IsSpace(s[start]))
        {
            start++;
        }
        while (end > start && IsSpace(s[end - 1]))
        {
            end--;
        }
        return s[start..end];
    }

    /// <summary>Python <c>str.splitlines()</c>: every line break Python knows, no empty line after a final break.</summary>
    public static List<string> SplitLines(string s)
    {
        var lines = new List<string>();
        int start = 0;
        int i = 0;
        while (i < s.Length)
        {
            char c = s[i];
            if (!IsLineBreak(c))
            {
                i++;
                continue;
            }
            lines.Add(s[start..i]);
            i += c == '\r' && i + 1 < s.Length && s[i + 1] == '\n' ? 2 : 1;
            start = i;
        }
        if (start < s.Length)
        {
            lines.Add(s[start..]);
        }
        return lines;
    }

    private static bool IsLineBreak(char c) =>
        c is '\n' or '\r' or '\v' or '\f'
        || (c >= 0x1C && c <= 0x1E)
        || c == 0x85 || c == 0x2028 || c == 0x2029;

    /// <summary>
    /// Python <c>float(text)</c>: surrounding whitespace, a sign, underscores between
    /// digits, inf/infinity/nan in any case, and decimal digits of any script.
    /// False where Python raises ValueError.
    /// </summary>
    public static bool TryParseFloat(string text, out double value)
    {
        string s = StripAscii(AsciiDigitsAndSpaces(text));
        bool negative = s.StartsWith('-');
        string unsigned = s.Length > 0 && (s[0] == '+' || s[0] == '-') ? s[1..] : s;
        switch (unsigned.ToLowerInvariant())
        {
            case "inf" or "infinity":
                value = negative ? double.NegativeInfinity : double.PositiveInfinity;
                return true;
            case "nan":
                value = double.NaN;
                return true;
        }
        if (!FloatText().IsMatch(s))
        {
            value = 0;
            return false;
        }
        value = double.Parse(s.Replace("_", ""), NumberStyles.Float, CultureInfo.InvariantCulture);
        return true;
    }

    /// <summary>
    /// Python <c>int(text)</c> in base 10: surrounding whitespace, a sign, underscores
    /// between digits, decimal digits of any script. False where Python raises
    /// ValueError, and for values outside a long.
    /// </summary>
    public static bool TryParseInt(string text, out long value)
    {
        value = 0;
        string s = StripAscii(AsciiDigitsAndSpaces(text));
        if (!IntText().IsMatch(s))
        {
            return false;
        }
        long result = 0;
        try
        {
            foreach (char c in s)
            {
                if (c is >= '0' and <= '9')
                {
                    result = checked((result * 10) + (c - '0'));
                }
            }
        }
        catch (OverflowException)
        {
            return false;
        }
        value = s[0] == '-' ? -result : result;
        return true;
    }

    /// <summary>
    /// What Python does to text before float() and int() read it: decimal digits of any
    /// script become ASCII digits, other whitespace a space, any other character from
    /// DEL up '?' (which no number accepts).
    /// </summary>
    private static string AsciiDigitsAndSpaces(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (char c in text)
        {
            if (c < 127)
            {
                sb.Append(c);
            }
            else if (IsSpace(c))
            {
                sb.Append(' ');
            }
            else if (char.GetUnicodeCategory(c) == UnicodeCategory.DecimalDigitNumber)
            {
                sb.Append((char)('0' + (int)char.GetNumericValue(c)));
            }
            else
            {
                sb.Append('?');
            }
        }
        return sb.ToString();
    }

    /// <summary>Strips the ASCII whitespace float() and int() skip around a number: space and \t \n \v \f \r.</summary>
    private static string StripAscii(string s) => s.Trim(' ', '\t', '\n', '\v', '\f', '\r');

    [GeneratedRegex(@"\A[+-]?(?:(?:[0-9](?:_?[0-9])*)?\.[0-9](?:_?[0-9])*(?:[eE][+-]?[0-9](?:_?[0-9])*)?|[0-9](?:_?[0-9])*\.?(?:[eE][+-]?[0-9](?:_?[0-9])*)?)\z", RegexOptions.CultureInvariant)]
    private static partial Regex FloatText();

    [GeneratedRegex(@"\A[+-]?[0-9](?:_?[0-9])*\z", RegexOptions.CultureInvariant)]
    private static partial Regex IntText();
}
