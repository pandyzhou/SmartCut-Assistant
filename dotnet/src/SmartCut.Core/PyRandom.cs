using System.Security.Cryptography;
using System.Text;

namespace SmartCut.Core;

/// <summary>
/// Python's random.Random for what SmartCut uses of it: seeding with a string (version 2: the
/// UTF-8 bytes followed by their SHA-512, read as one big-endian integer) and choice(), on the
/// same Mersenne Twister, so a seed picks the same item in both.
/// </summary>
public sealed class PyRandom
{
    private const int N = 624;
    private const int M = 397;
    private readonly uint[] _mt = new uint[N];
    private int _index = N + 1;

    public PyRandom(string seed)
    {
        byte[] text = Encoding.UTF8.GetBytes(seed);
        byte[] bytes = [.. text, .. SHA512.HashData(text)];
        // The key is the integer's 32-bit words, least significant first, without leading zero words.
        var key = new List<uint>();
        for (int end = bytes.Length; end > 0; end -= 4)
        {
            uint word = 0;
            for (int i = Math.Max(0, end - 4); i < end; i++)
            {
                word = (word << 8) | bytes[i];
            }
            key.Add(word);
        }
        while (key.Count > 1 && key[^1] == 0)
        {
            key.RemoveAt(key.Count - 1);
        }
        InitByArray(key);
    }

    private void InitGenrand(uint s)
    {
        _mt[0] = s;
        for (int i = 1; i < N; i++)
        {
            _mt[i] = (uint)((1812433253u * (_mt[i - 1] ^ (_mt[i - 1] >> 30))) + (uint)i);
        }
        _index = N;
    }

    private void InitByArray(IReadOnlyList<uint> key)
    {
        InitGenrand(19650218u);
        int i = 1, j = 0;
        for (int k = Math.Max(N, key.Count); k > 0; k--)
        {
            _mt[i] = (uint)((_mt[i] ^ ((_mt[i - 1] ^ (_mt[i - 1] >> 30)) * 1664525u)) + key[j] + (uint)j);
            i++;
            j++;
            if (i >= N)
            {
                _mt[0] = _mt[N - 1];
                i = 1;
            }
            if (j >= key.Count)
            {
                j = 0;
            }
        }
        for (int k = N - 1; k > 0; k--)
        {
            _mt[i] = (uint)((_mt[i] ^ ((_mt[i - 1] ^ (_mt[i - 1] >> 30)) * 1566083941u)) - (uint)i);
            i++;
            if (i >= N)
            {
                _mt[0] = _mt[N - 1];
                i = 1;
            }
        }
        _mt[0] = 0x80000000u;
    }

    /// <summary>genrand_uint32.</summary>
    public uint NextUInt32()
    {
        if (_index >= N)
        {
            int kk;
            uint y;
            for (kk = 0; kk < N - M; kk++)
            {
                y = (_mt[kk] & 0x80000000u) | (_mt[kk + 1] & 0x7fffffffu);
                _mt[kk] = _mt[kk + M] ^ (y >> 1) ^ ((y & 1u) * 0x9908b0dfu);
            }
            for (; kk < N - 1; kk++)
            {
                y = (_mt[kk] & 0x80000000u) | (_mt[kk + 1] & 0x7fffffffu);
                _mt[kk] = _mt[kk + (M - N)] ^ (y >> 1) ^ ((y & 1u) * 0x9908b0dfu);
            }
            y = (_mt[N - 1] & 0x80000000u) | (_mt[0] & 0x7fffffffu);
            _mt[N - 1] = _mt[M - 1] ^ (y >> 1) ^ ((y & 1u) * 0x9908b0dfu);
            _index = 0;
        }
        uint value = _mt[_index++];
        value ^= value >> 11;
        value ^= (value << 7) & 0x9d2c5680u;
        value ^= (value << 15) & 0xefc60000u;
        value ^= value >> 18;
        return value;
    }

    /// <summary>getrandbits(k) for 1 ≤ k ≤ 32.</summary>
    private uint GetRandBits(int k) => NextUInt32() >> (32 - k);

    /// <summary>_randbelow: getrandbits(n.bit_length()) until it is below n.</summary>
    public int RandBelow(int n)
    {
        if (n <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(n));
        }
        int k = 32 - System.Numerics.BitOperations.LeadingZeroCount((uint)n);
        uint r = GetRandBits(k);
        while (r >= (uint)n)
        {
            r = GetRandBits(k);
        }
        return (int)r;
    }

    /// <summary>choice(seq).</summary>
    public T Choice<T>(IReadOnlyList<T> items) =>
        items.Count == 0 ? throw new IndexOutOfRangeException("Cannot choose from an empty sequence") : items[RandBelow(items.Count)];
}
