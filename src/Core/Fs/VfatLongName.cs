using System.Collections.Generic;
using System.Text;

namespace AtariFloppy.Core.Fs;

/// <summary>
/// Collects the long file name (VFAT) that Windows stores in extra directory entries before the 8.3 entry. The 8.3
/// name alone loses accented letters, because the disk does not say which code page they were written in.
/// </summary>
internal sealed class VfatLongName
{
    private const byte LastPartFlag = 0x40;
    private const int MaxParts = 20;

    /// <summary>Offsets of the UTF-16 characters inside one 32-byte entry.</summary>
    private static readonly int[] CharacterOffsets = { 1, 3, 5, 7, 9, 14, 16, 18, 20, 22, 24, 28, 30 };

    /// <summary>Parts in the order they are stored on the disk: the end of the name comes first.</summary>
    private readonly List<string> _parts = new();
    private int _nextPart;
    private byte _checksum;

    /// <summary>Takes one long-name entry (attribute 0x0F).</summary>
    public void Add(byte[] directory, int offset)
    {
        int part = directory[offset] & ~LastPartFlag;
        bool startsName = (directory[offset] & LastPartFlag) != 0;
        byte checksum = directory[offset + 13];
        bool continuesName = !startsName && part == _nextPart && checksum == _checksum;
        if (part is < 1 or > MaxParts || !startsName && !continuesName)
        {
            Clear();
            return;
        }
        if (startsName)
        {
            Clear();
            _checksum = checksum;
        }
        _parts.Add(ReadCharacters(directory, offset));
        _nextPart = part - 1;
    }

    /// <summary>
    /// The long name that belongs to the 8.3 entry, or null when there is none, it is incomplete, or it is left over
    /// from another file (DOS and TOS rename a file without touching its long name).
    /// </summary>
    public string? TakeFor(byte[] directory, int offset)
    {
        bool complete = _parts.Count > 0 && _nextPart == 0;
        bool sameFile = _checksum == ShortNameChecksum(directory, offset);
        _parts.Reverse();
        string name = string.Concat(_parts);
        Clear();
        bool usable = complete && sameFile && name.Length > 0 && name.IndexOfAny(new[] { '\\', '/' }) < 0;
        return usable ? name : null;
    }

    public void Clear()
    {
        _parts.Clear();
        _nextPart = 0;
    }

    private static string ReadCharacters(byte[] directory, int offset)
    {
        var text = new StringBuilder(CharacterOffsets.Length);
        foreach (int position in CharacterOffsets)
        {
            char character = (char)(directory[offset + position] | (directory[offset + position + 1] << 8));
            if (character == 0)
            {
                break;
            }
            text.Append(character);
        }
        return text.ToString();
    }

    /// <summary>Checksum of the 11 bytes of the 8.3 name, stored in every entry of its long name.</summary>
    private static byte ShortNameChecksum(byte[] directory, int offset)
    {
        byte sum = 0;
        for (int i = 0; i < 11; i++)
        {
            sum = (byte)(((sum & 1) << 7) + (sum >> 1) + directory[offset + i]);
        }
        return sum;
    }
}
