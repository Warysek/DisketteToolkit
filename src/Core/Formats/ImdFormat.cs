using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using AtariFloppy.Core.I18n;

namespace AtariFloppy.Core.Formats;

/// <summary>How a sector was read (the record type in the IMD file).</summary>
public enum ImdSectorStatus
{
    /// <summary>The sector could not be read — the file holds no data for it.</summary>
    Unavailable = 0,
    Normal = 1,
    /// <summary>Read with a "deleted data" address mark.</summary>
    DeletedMark = 2,
    /// <summary>Read with a data (CRC) error.</summary>
    DataError = 3,
    DeletedDataError = 4,
}

public sealed class ImdSector
{
    public ImdSectorStatus Status { get; }

    /// <summary>The whole sector (compressed records are expanded); empty when the sector is unavailable.</summary>
    public byte[] Data { get; }

    public ImdSector(ImdSectorStatus status, byte[] data)
    {
        Status = status;
        Data = data;
    }
}

public sealed class ImdTrack
{
    /// <summary>Recording mode 0-5: 0-2 = FM at 500/300/250 kbps, 3-5 = MFM at 500/300/250 kbps.</summary>
    public int Mode { get; init; }
    public int Cylinder { get; init; }
    public int Head { get; init; }
    /// <summary>Sector size in bytes (128 to 8192).</summary>
    public int SectorSize { get; init; }
    /// <summary>Sector numbers (the "sector numbering map") in the order the sectors lie on the track.</summary>
    public byte[] SectorIds { get; init; } = Array.Empty<byte>();
    /// <summary>Cylinder numbers written in the sector headers; null = same as <see cref="Cylinder"/>.</summary>
    public byte[]? CylinderMap { get; init; }
    /// <summary>Head numbers written in the sector headers; null = same as <see cref="Head"/>.</summary>
    public byte[]? HeadMap { get; init; }
    /// <summary>One entry per sector, in the order of <see cref="SectorIds"/>.</summary>
    public ImdSector[] Sectors { get; init; } = Array.Empty<ImdSector>();

    public int RateKbps => (Mode % 3) switch { 0 => 500, 1 => 300, _ => 250 };
}

/// <summary>An ImageDisk file held in memory without losing anything the format can describe.</summary>
public sealed class ImdFile
{
    /// <summary>Everything before the 0x1A byte: the header line, its line break and the comment (Latin-1).</summary>
    public string Text { get; init; } = "";
    public List<ImdTrack> Tracks { get; } = new();

    /// <summary>The free text after the header line.</summary>
    public string Comment
    {
        get
        {
            int end = Text.IndexOfAny(LineBreaks);
            if (end < 0) return "";
            int start = Text[end] == '\r' && end + 1 < Text.Length && Text[end + 1] == '\n' ? end + 2 : end + 1;
            return Text.Substring(start);
        }
    }

    private static readonly char[] LineBreaks = { '\r', '\n' };
}

/// <summary>
/// ImageDisk (.IMD, Dave Dunfield) — sector image that keeps the track layout, sector numbering and read status.
/// Layout: header line "IMD v.vv: dd/mm/yyyy hh:mm:ss", comment, byte 0x1A, then per track: mode, cylinder, head
/// (bit 7 = cylinder map follows, bit 6 = head map follows), sector count, size code (128 &lt;&lt; n), sector numbering
/// map, optional cylinder and head maps, and one data record per sector (0 = unavailable, odd = full data,
/// even = one fill byte; 1/2 normal, 3/4 deleted mark, 5/6 data error, 7/8 deleted mark with data error).
/// </summary>
public static class ImdFormat
{
    private const byte EndOfComment = 0x1A;
    private const int MaxSizeCode = 6;
    private const int HeadMapFlag = 0x40, CylinderMapFlag = 0x80;
    private const int MaxCylinders = 86;
    private const long MaxImageBytes = 64L * 1024 * 1024;
    /// <summary>More than this per track needs 1000 kbps (ED), which IMD has no mode for.</summary>
    private const int MaxTrackBytes = 16 * 1024;
    private const int ModeMfm500 = 3, ModeMfm250 = 5;

    // Latin-1 maps every byte to one character, so the comment survives a read and write unchanged.
    private static readonly Encoding Latin1 = Encoding.GetEncoding(28591);

    public static bool IsImd(byte[] head) =>
        head.Length >= 4 && head[0] == 'I' && head[1] == 'M' && head[2] == 'D' && head[3] == ' ';

    public sealed record SectorProblem(long Lba, ImdSectorStatus Status);

    public sealed class Result
    {
        public DiskImage Image { get; init; } = null!;
        /// <summary>The comment from the file (null = none).</summary>
        public string? Text { get; init; }
        public List<string> Warnings { get; } = new();
        /// <summary>Sectors of <see cref="Image"/> whose status is not normal (they hold zeros when unavailable).</summary>
        public List<SectorProblem> Problems { get; init; } = new();
    }

    // ------------------------------------------------------------------ file <-> model

    /// <summary>Reads the file. A truncated or damaged file: InvalidDataException with a plain description.</summary>
    public static ImdFile Parse(byte[] file)
    {
        if (!IsImd(file)) throw new InvalidDataException(Tr.T("Soubor není obraz ImageDisk (.IMD)."));
        int end = Array.IndexOf(file, EndOfComment);
        if (end < 0) throw new InvalidDataException(Tr.T("Soubor IMD je useknutý: chybí konec komentáře (znak 0x1A)."));
        var imd = new ImdFile { Text = Latin1.GetString(file, 0, end) };

        int pos = end + 1;
        long expandedBytes = 0;
        while (pos < file.Length)
        {
            int trackStart = pos;
            try
            {
                imd.Tracks.Add(ReadTrack(file, ref pos, ref expandedBytes));
            }
            catch (IndexOutOfRangeException)
            {
                throw new InvalidDataException(Tr.F("Soubor IMD je useknutý: stopa č. {0} (od bajtu {1}) nekončí.", imd.Tracks.Count + 1, trackStart));
            }
        }
        return imd;
    }

    private static ImdTrack ReadTrack(byte[] file, ref int pos, ref long expandedBytes)
    {
        int mode = Take(file, ref pos), cylinder = Take(file, ref pos), headByte = Take(file, ref pos);
        int count = Take(file, ref pos), sizeCode = Take(file, ref pos);
        int head = headByte & ~(CylinderMapFlag | HeadMapFlag);
        if (mode > ModeMfm250 || head > 1)
            throw new InvalidDataException(Tr.F("Soubor IMD je poškozený: stopa {0} má neplatný režim nebo hlavu.", cylinder));
        if (sizeCode == 0xFF)
            throw new InvalidDataException(Tr.T("Soubor IMD má sektory různých velikostí na jedné stopě (rozšíření formátu) — to neumím."));
        if (sizeCode > MaxSizeCode)
            throw new InvalidDataException(Tr.F("Soubor IMD je poškozený: stopa {0} má neplatnou velikost sektoru.", cylinder));
        int size = 128 << sizeCode;

        byte[] ids = TakeBytes(file, ref pos, count);
        byte[]? cylinderMap = (headByte & CylinderMapFlag) != 0 ? TakeBytes(file, ref pos, count) : null;
        byte[]? headMap = (headByte & HeadMapFlag) != 0 ? TakeBytes(file, ref pos, count) : null;

        var sectors = new ImdSector[count];
        for (int i = 0; i < count; i++)
        {
            int record = Take(file, ref pos);
            if (record > 8) throw new InvalidDataException(Tr.F("Soubor IMD je poškozený: neznámý záznam sektoru {0} na stopě {1}.", record, cylinder));
            if (record == 0)
            {
                sectors[i] = new ImdSector(ImdSectorStatus.Unavailable, Array.Empty<byte>());
                continue;
            }
            // a 2-byte compressed record expands to a whole sector: cap the total so a crafted file cannot exhaust memory
            expandedBytes += size;
            if (expandedBytes > MaxImageBytes) throw new InvalidDataException(Tr.T("Soubor IMD je příliš velký na disketu."));
            var status = (ImdSectorStatus)((record + 1) / 2);
            byte[] data;
            if (record % 2 == 0)
            {
                data = new byte[size];
                byte fill = (byte)Take(file, ref pos);
                for (int x = 0; x < size; x++) data[x] = fill;
            }
            else
            {
                data = TakeBytes(file, ref pos, size);
            }
            sectors[i] = new ImdSector(status, data);
        }
        return new ImdTrack
        {
            Mode = mode, Cylinder = cylinder, Head = head, SectorSize = size,
            SectorIds = ids, CylinderMap = cylinderMap, HeadMap = headMap, Sectors = sectors,
        };
    }

    private static int Take(byte[] file, ref int pos) => file[pos++];

    private static byte[] TakeBytes(byte[] file, ref int pos, int count)
    {
        if (pos + count > file.Length) throw new IndexOutOfRangeException();
        var bytes = new byte[count];
        Buffer.BlockCopy(file, pos, bytes, 0, count);
        pos += count;
        return bytes;
    }

    /// <summary>Writes the file; a sector whose bytes are all equal is stored as a compressed record, like ImageDisk does.</summary>
    public static byte[] Write(ImdFile imd)
    {
        var output = new MemoryStream();
        output.Write(Latin1.GetBytes(imd.Text), 0, imd.Text.Length);
        output.WriteByte(EndOfComment);
        foreach (var track in imd.Tracks)
        {
            int count = track.Sectors.Length;
            int sizeCode = Array.IndexOf(new[] { 128, 256, 512, 1024, 2048, 4096, 8192 }, track.SectorSize);
            int headByte = track.Head | (track.CylinderMap != null ? CylinderMapFlag : 0) | (track.HeadMap != null ? HeadMapFlag : 0);
            output.Write(new[] { (byte)track.Mode, (byte)track.Cylinder, (byte)headByte, (byte)count, (byte)sizeCode }, 0, 5);
            output.Write(track.SectorIds, 0, count);
            if (track.CylinderMap != null) output.Write(track.CylinderMap, 0, count);
            if (track.HeadMap != null) output.Write(track.HeadMap, 0, count);
            foreach (var sector in track.Sectors) WriteSector(output, sector);
        }
        return output.ToArray();
    }

    private static void WriteSector(Stream output, ImdSector sector)
    {
        if (sector.Status == ImdSectorStatus.Unavailable)
        {
            output.WriteByte(0);
            return;
        }
        int fullRecord = (int)sector.Status * 2 - 1;
        bool uniform = sector.Data.All(b => b == sector.Data[0]);
        if (uniform)
        {
            output.WriteByte((byte)(fullRecord + 1));
            output.WriteByte(sector.Data[0]);
        }
        else
        {
            output.WriteByte((byte)fullRecord);
            output.Write(sector.Data, 0, sector.Data.Length);
        }
    }

    // ------------------------------------------------------------------ model <-> DiskImage

    /// <summary>Opens an IMD file as a disk image; see <see cref="ToDiskImage"/>.</summary>
    public static Result Load(byte[] file) => ToDiskImage(Parse(file));

    /// <summary>
    /// Builds the image from the tracks that share the most common layout (same sector count and size, sector numbers
    /// a contiguous range). Tracks that differ are left out and named in a warning; unavailable sectors are zeros.
    /// </summary>
    public static Result ToDiskImage(ImdFile imd)
    {
        var candidates = imd.Tracks.Where(IsRegularTrack).ToList();
        if (candidates.Count == 0) throw new InvalidDataException(Tr.T("Soubor IMD neobsahuje žádnou stopu s použitelným rozložením sektorů."));
        var common = candidates.GroupBy(t => (t.Sectors.Length, t.SectorSize)).OrderByDescending(g => g.Count()).First().Key;

        var used = new Dictionary<(int cylinder, int head), ImdTrack>();
        var skipped = new List<ImdTrack>();
        foreach (var track in imd.Tracks)
        {
            bool fits = IsRegularTrack(track) && (track.Sectors.Length, track.SectorSize) == common
                        && !used.ContainsKey((track.Cylinder, track.Head));
            if (fits) used[(track.Cylinder, track.Head)] = track;
            else skipped.Add(track);
        }

        var geometry = new DiskGeometry(used.Keys.Max(k => k.cylinder) + 1, used.Keys.Max(k => k.head) + 1, common.Item1, common.Item2);
        if (geometry.SizeBytes > MaxImageBytes) throw new InvalidDataException(Tr.T("Soubor IMD je příliš velký na disketu."));

        var data = new byte[geometry.SizeBytes];
        var problems = new List<SectorProblem>();
        foreach (var track in used.Values)
        {
            int firstId = track.SectorIds.Min();
            for (int i = 0; i < track.Sectors.Length; i++)
            {
                var sector = track.Sectors[i];
                int index = track.SectorIds[i] - firstId;
                long lba = geometry.Lba(track.Cylinder, track.Head, index);
                if (sector.Status != ImdSectorStatus.Normal) problems.Add(new SectorProblem(lba, sector.Status));
                if (sector.Status != ImdSectorStatus.Unavailable)
                    Buffer.BlockCopy(sector.Data, 0, data, (int)(lba * geometry.BytesPerSector), sector.Data.Length);
            }
        }
        // tracks absent from the file are zeros in the image; keep them marked so a re-save does not make them normal
        for (int cylinder = 0; cylinder < geometry.Tracks; cylinder++)
            for (int head = 0; head < geometry.Sides; head++)
                if (!used.ContainsKey((cylinder, head)))
                    for (int i = 0; i < geometry.SectorsPerTrack; i++)
                        problems.Add(new SectorProblem(geometry.Lba(cylinder, head, i), ImdSectorStatus.Unavailable));
        problems.Sort((a, b) => a.Lba.CompareTo(b.Lba));

        string comment = imd.Comment.TrimEnd().Replace("\r\n", "\n");
        var result = new Result
        {
            Image = new DiskImage(geometry, data),
            Text = comment.Length > 0 ? comment : null,
            Problems = problems,
        };
        AddWarnings(result, skipped, geometry.TrackCount - used.Count, common);
        return result;
    }

    /// <summary>A track whose sector numbers are a contiguous range (so each sector has a place in the image).</summary>
    private static bool IsRegularTrack(ImdTrack track)
    {
        if (track.Sectors.Length == 0 || track.Cylinder >= MaxCylinders) return false;
        return track.SectorIds.Distinct().Count() == track.SectorIds.Length
               && track.SectorIds.Max() - track.SectorIds.Min() + 1 == track.SectorIds.Length;
    }

    private static void AddWarnings(Result result, List<ImdTrack> skipped, int absentTracks, (int Count, int Size) common)
    {
        if (skipped.Count > 0)
        {
            string names = string.Join(", ", skipped.Take(10).Select(t => t.Cylinder + "." + t.Head)) + (skipped.Count > 10 ? ", …" : "");
            result.Warnings.Add(Tr.F("Stopy {0} (válec.strana) mají jiné rozložení než ostatní ({1} sektorů po {2} B), nebo se opakují — v obrazu nejsou.",
                                     names, common.Count, common.Size));
        }
        if (absentTracks > 0)
            result.Warnings.Add(Tr.F("V souboru IMD chybí {0} stop — v obrazu jsou místo nich nuly.", absentTracks));
        if (result.Problems.Count > 0)
        {
            string kinds = string.Join(", ", result.Problems.GroupBy(p => p.Status).OrderBy(g => g.Key).Select(g => g.Count() + "× " + Describe(g.Key)));
            string where = string.Join(", ", result.Problems.Take(12).Select(p => p.Lba.ToString())) + (result.Problems.Count > 12 ? ", …" : "");
            result.Warnings.Add(Tr.F("{0} sektorů v souboru IMD není normálních ({1}). Pořadová čísla sektorů (od 0): {2}", result.Problems.Count, kinds, where));
        }
    }

    public static string Describe(ImdSectorStatus status) => status switch
    {
        ImdSectorStatus.Unavailable => Tr.T("nečitelný"),
        ImdSectorStatus.DeletedMark => Tr.T("smazaná značka dat"),
        ImdSectorStatus.DataError => Tr.T("chyba dat"),
        ImdSectorStatus.DeletedDataError => Tr.T("smazaná značka a chyba dat"),
        _ => Tr.T("normální"),
    };

    /// <summary>
    /// Image to an IMD file: 500 kbps MFM for HD, 250 kbps MFM for DD, sectors numbered from 1 in order.
    /// <paramref name="unavailableLbas"/> are stored as unreadable (sectors a rescue could not read) instead of zeros.
    /// </summary>
    public static byte[] Save(DiskImage image, ISet<long>? unavailableLbas = null, string? comment = null) =>
        Write(FromDiskImage(image, unavailableLbas, comment, DateTime.Now));

    public static ImdFile FromDiskImage(DiskImage image, ISet<long>? unavailableLbas, string? comment, DateTime now)
    {
        var g = image.Geometry;
        if (g.TrackSize > MaxTrackBytes)
            throw new NotSupportedException(Tr.T("Formát IMD nemá režim 1000 kb/s (ED, 2,88 MB) — takový obraz do něj uložit nejde."));
        if (g.SectorsPerTrack > 255 || !new[] { 128, 256, 512, 1024, 2048, 4096, 8192 }.Contains(g.BytesPerSector))
            throw new NotSupportedException(Tr.F("Formát IMD neumí uložit {0} sektorů po {1} B na stopě.", g.SectorsPerTrack, g.BytesPerSector));

        string text = "IMD 1.18: " + now.ToString("dd/MM/yyyy HH:mm:ss", CultureInfo.InvariantCulture) + "\r\n"
                      + (comment ?? "").Replace((char)EndOfComment, ' ').Replace("\r\n", "\n").Replace("\n", "\r\n");
        var imd = new ImdFile { Text = text };
        byte[] ids = Enumerable.Range(1, g.SectorsPerTrack).Select(n => (byte)n).ToArray();
        for (int cylinder = 0; cylinder < g.Tracks; cylinder++)
        {
            for (int head = 0; head < g.Sides; head++)
            {
                var sectors = new ImdSector[g.SectorsPerTrack];
                for (int i = 0; i < sectors.Length; i++)
                {
                    long lba = g.Lba(cylinder, head, i);
                    if (unavailableLbas != null && unavailableLbas.Contains(lba))
                    {
                        sectors[i] = new ImdSector(ImdSectorStatus.Unavailable, Array.Empty<byte>());
                        continue;
                    }
                    var data = new byte[g.BytesPerSector];
                    Buffer.BlockCopy(image.Data, (int)(lba * g.BytesPerSector), data, 0, data.Length);
                    sectors[i] = new ImdSector(ImdSectorStatus.Normal, data);
                }
                imd.Tracks.Add(new ImdTrack
                {
                    Mode = g.IsHighDensity ? ModeMfm500 : ModeMfm250,
                    Cylinder = cylinder, Head = head, SectorSize = g.BytesPerSector, SectorIds = ids, Sectors = sectors,
                });
            }
        }
        return imd;
    }
}
