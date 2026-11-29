using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace AtariFloppy.Core.Analysis;

/// <summary>A run of printable ASCII characters found in an image.</summary>
public sealed record TextHit(long Offset, string Text);

/// <summary>
/// Searching the raw bytes of an image: text (case-insensitive ASCII), hex bytes and readable strings.
/// The whole image is searched as one run of bytes, so a hit may span a sector boundary.
/// </summary>
public static class ImageSearch
{
    /// <summary>Text to search for as ASCII bytes; null when it is empty or has a non-ASCII character.</summary>
    public static byte[]? TextPattern(string text)
    {
        if (text.Length == 0)
        {
            return null;
        }
        var bytes = new byte[text.Length];
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] > 0x7F)
            {
                return null;
            }
            bytes[i] = (byte)text[i];
        }
        return bytes;
    }

    /// <summary>Hex bytes like "4E 71 4E75" (spaces optional, "0x" and commas allowed); null when invalid or empty.</summary>
    public static byte[]? HexPattern(string text)
    {
        var digits = new StringBuilder();
        foreach (string word in text.Split(new[] { ' ', ',', '\t', '-' }, StringSplitOptions.RemoveEmptyEntries))
        {
            digits.Append(word.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? word.Substring(2) : word);
        }
        if (digits.Length == 0 || digits.Length % 2 != 0)
        {
            return null;
        }
        var bytes = new byte[digits.Length / 2];
        for (int i = 0; i < bytes.Length; i++)
        {
            if (!byte.TryParse(digits.ToString(i * 2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out bytes[i]))
            {
                return null;
            }
        }
        return bytes;
    }

    /// <summary>Offset of the first match at or after <paramref name="startOffset"/>, or -1. Letters A-Z match either case when asked.</summary>
    public static long Find(byte[] data, byte[] pattern, long startOffset, bool ignoreCase)
    {
        if (pattern.Length == 0)
        {
            return -1;
        }
        for (long start = Math.Max(0, startOffset); start + pattern.Length <= data.Length; start++)
        {
            int matched = 0;
            while (matched < pattern.Length && SameByte(data[start + matched], pattern[matched], ignoreCase))
            {
                matched++;
            }
            if (matched == pattern.Length)
            {
                return start;
            }
        }
        return -1;
    }

    private static bool SameByte(byte a, byte b, bool ignoreCase) =>
        a == b || (ignoreCase && Upper(a) == Upper(b));

    private static int Upper(byte value) => value >= 'a' && value <= 'z' ? value - 32 : value;

    /// <summary>Most strings <see cref="ReadableStrings"/> returns by default; the rest of a very text-heavy image is cut off.</summary>
    public const int MaxStrings = 20000;

    /// <summary>Runs of at least <paramref name="minLength"/> printable ASCII characters (0x20-0x7E), at most <paramref name="maxCount"/> of them.</summary>
    public static List<TextHit> ReadableStrings(byte[] data, int minLength = 6, int maxCount = MaxStrings)
    {
        var hits = new List<TextHit>();
        int runStart = -1;
        for (int i = 0; i <= data.Length && hits.Count < maxCount; i++)
        {
            bool printable = i < data.Length && data[i] >= 0x20 && data[i] < 0x7F;
            if (printable)
            {
                if (runStart < 0)
                {
                    runStart = i;
                }
                continue;
            }
            if (runStart >= 0 && i - runStart >= minLength)
            {
                hits.Add(new TextHit(runStart, Encoding.ASCII.GetString(data, runStart, i - runStart)));
            }
            runStart = -1;
        }
        return hits;
    }
}
