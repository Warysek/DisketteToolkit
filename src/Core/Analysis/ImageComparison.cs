using System;
using System.Collections.Generic;
using System.Linq;
using AtariFloppy.Core.Drives;
using AtariFloppy.Core.Formats;
using AtariFloppy.Core.I18n;

namespace AtariFloppy.Core.Analysis;

public enum SectorDifferenceKind
{
    /// <summary>Both sides have data for the sector, but the bytes differ.</summary>
    Differs,
    /// <summary>The first image has no data for the sector (.imd "unavailable").</summary>
    MissingInFirst,
    /// <summary>The second image has no data for the sector (.imd "unavailable", or the disk could not read it).</summary>
    MissingInSecond,
    MissingInBoth,
}

/// <param name="Sector">1-based sector number on the track, as shown everywhere in the program.</param>
/// <param name="FirstLba">LBA of the sector in the first image; the two LBAs differ when the geometries differ.</param>
/// <param name="FirstOwner">Who owns the sector in the first image (file path, "FAT", "free space"...); null = unknown.</param>
public sealed record SectorDifference(int Track, int Side, int Sector, long FirstLba, long SecondLba,
                                      SectorDifferenceKind Kind, string? FirstOwner, string? SecondOwner);

/// <summary>
/// Sector-by-sector comparison of two disk images, or of an image with a disk that was read back
/// (<see cref="SecondIsDisk"/>). Images with different geometries are compared over the part both contain,
/// matched by track, side and sector number.
/// </summary>
public sealed class ImageComparison
{
    public string FirstName { get; }
    public string SecondName { get; }
    public DiskGeometry FirstGeometry { get; }
    public DiskGeometry SecondGeometry { get; }
    /// <summary>The second side is a disk read back from a drive (affects the wording only).</summary>
    public bool SecondIsDisk { get; }
    /// <summary>The range present in both images (tracks, sides and sectors both have); null when sector sizes differ.</summary>
    public DiskGeometry? CommonRange { get; }
    public int ComparedSectors { get; }
    public IReadOnlyList<SectorDifference> Differences { get; }
    /// <summary>Files (from either image) that own at least one differing sector, sorted.</summary>
    public IReadOnlyList<string> AffectedFiles { get; }

    public bool GeometriesDiffer => FirstGeometry != SecondGeometry;
    public bool IsIdentical => Differences.Count == 0 && !GeometriesDiffer;

    private ImageComparison(string firstName, string secondName, DiskGeometry firstGeometry, DiskGeometry secondGeometry,
                            bool secondIsDisk, DiskGeometry? commonRange, int comparedSectors,
                            IReadOnlyList<SectorDifference> differences, IReadOnlyList<string> affectedFiles)
    {
        FirstName = firstName;
        SecondName = secondName;
        FirstGeometry = firstGeometry;
        SecondGeometry = secondGeometry;
        SecondIsDisk = secondIsDisk;
        CommonRange = commonRange;
        ComparedSectors = comparedSectors;
        Differences = differences;
        AffectedFiles = affectedFiles;
    }

    /// <param name="firstMissing">LBAs the first image has no data for (null = none).</param>
    /// <param name="secondMissing">LBAs the second image has no data for, or the disk could not read (null = none).</param>
    public static ImageComparison Compare(string firstName, DiskImage first, ISet<long>? firstMissing,
                                          string secondName, DiskImage second, ISet<long>? secondMissing,
                                          bool secondIsDisk = false)
    {
        var firstGeometry = first.Geometry;
        var secondGeometry = second.Geometry;
        bool sameSectorSize = firstGeometry.BytesPerSector == secondGeometry.BytesPerSector;
        DiskGeometry? common = sameSectorSize
            ? new DiskGeometry(Math.Min(firstGeometry.Tracks, secondGeometry.Tracks), Math.Min(firstGeometry.Sides, secondGeometry.Sides),
                               Math.Min(firstGeometry.SectorsPerTrack, secondGeometry.SectorsPerTrack), firstGeometry.BytesPerSector)
            : null;

        var raw = new List<(int track, int side, int sector, long firstLba, long secondLba, SectorDifferenceKind kind)>();
        if (common != null)
        {
            int size = common.BytesPerSector;
            for (int track = 0; track < common.Tracks; track++)
            {
                for (int side = 0; side < common.Sides; side++)
                {
                    for (int sector = 0; sector < common.SectorsPerTrack; sector++)
                    {
                        long firstLba = firstGeometry.Lba(track, side, sector);
                        long secondLba = secondGeometry.Lba(track, side, sector);
                        bool missingFirst = firstMissing != null && firstMissing.Contains(firstLba);
                        bool missingSecond = secondMissing != null && secondMissing.Contains(secondLba);
                        // Two images that both lack a sector agree on it; a disk that cannot read a sector the
                        // image lacks is still worth reporting, because the disk itself has a problem there.
                        SectorDifferenceKind? kind =
                            missingFirst && missingSecond ? (secondIsDisk ? SectorDifferenceKind.MissingInBoth : null)
                            : missingFirst ? SectorDifferenceKind.MissingInFirst
                            : missingSecond ? SectorDifferenceKind.MissingInSecond
                            : !SameBytes(first.Data, firstLba * size, second.Data, secondLba * size, size) ? SectorDifferenceKind.Differs
                            : null;
                        if (kind != null)
                        {
                            raw.Add((track, side, sector + 1, firstLba, secondLba, kind.Value));
                        }
                    }
                }
            }
        }

        var differences = new List<SectorDifference>();
        var affected = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        if (raw.Count > 0)
        {
            var firstOwners = SectorOwnerMap.Build(first);
            var secondOwners = SectorOwnerMap.Build(second);
            foreach (var item in raw)
            {
                differences.Add(new SectorDifference(item.track, item.side, item.sector, item.firstLba, item.secondLba, item.kind,
                                                     OwnerText(firstOwners, item.firstLba), OwnerText(secondOwners, item.secondLba)));
                AddFile(affected, firstOwners, item.firstLba);
                AddFile(affected, secondOwners, item.secondLba);
            }
        }
        int compared = common?.TotalSectors ?? 0;
        return new ImageComparison(firstName, secondName, firstGeometry, secondGeometry, secondIsDisk, common, compared,
                                   differences, affected.ToList());
    }

    /// <summary>Compares two loaded image files; an image that could not be loaded (flux, unknown format) cannot be compared.</summary>
    public static ImageComparison Compare(string firstName, LoadedImage first, string secondName, LoadedImage second)
    {
        var firstImage = first.Image ?? throw new OperationException(firstName + ": " + (first.NotLoadedReason ?? Tr.T("Obraz nejde načíst.")));
        var secondImage = second.Image ?? throw new OperationException(secondName + ": " + (second.NotLoadedReason ?? Tr.T("Obraz nejde načíst.")));
        return Compare(firstName, firstImage, first.UnavailableLbas, secondName, secondImage, second.UnavailableLbas);
    }

    private static bool SameBytes(byte[] first, long firstOffset, byte[] second, long secondOffset, int count)
    {
        for (int i = 0; i < count; i++)
        {
            if (first[firstOffset + i] != second[secondOffset + i])
            {
                return false;
            }
        }
        return true;
    }

    private static void AddFile(ISet<string> files, SectorOwnerMap owners, long lba)
    {
        if (owners.PathOf(lba) is { } path)
        {
            files.Add(path);
        }
    }

    /// <summary>Owner of a sector for display: the file path, else what the sector is used for; null when unknown.</summary>
    private static string? OwnerText(SectorOwnerMap owners, long lba)
    {
        if (owners.PathOf(lba) is { } path)
        {
            return path;
        }
        return owners.KindOf(lba) switch
        {
            SectorKind.Boot => Tr.T("boot sektor"),
            SectorKind.Fat => "FAT",
            SectorKind.RootDirectory => Tr.T("kořenový adresář"),
            SectorKind.Free => Tr.T("volné místo"),
            SectorKind.Bad => Tr.T("vadný cluster"),
            SectorKind.Unclaimed => Tr.T("cluster bez souboru"),
            _ => null,
        };
    }

    /// <summary>Short description of a difference kind for lists and summaries.</summary>
    public string KindText(SectorDifferenceKind kind) => kind switch
    {
        SectorDifferenceKind.Differs => Tr.T("jiná data"),
        SectorDifferenceKind.MissingInFirst => SecondIsDisk ? Tr.T("obraz tu nemá data") : Tr.F("chybí data v {0}", FirstName),
        SectorDifferenceKind.MissingInSecond => SecondIsDisk ? Tr.T("nejde přečíst na disketě") : Tr.F("chybí data v {0}", SecondName),
        _ => Tr.T("chybí data v obou"),
    };

    /// <summary>One line for a log or console: where the sector is, what is wrong with it and who owns it.</summary>
    public string Describe(SectorDifference difference)
    {
        string line = Tr.F("stopa {0}, strana {1}, sektor {2} (LBA {3}): {4}", difference.Track, difference.Side, difference.Sector,
                           difference.FirstLba, KindText(difference.Kind));
        string? owner = difference.FirstOwner ?? difference.SecondOwner;
        return owner != null ? line + " — " + owner : line;
    }

    /// <summary>The summary as plain lines: verdict, counts per kind, geometry note.</summary>
    public IReadOnlyList<string> SummaryLines()
    {
        var lines = new List<string>();
        if (IsIdentical)
        {
            lines.Add(SecondIsDisk ? Tr.F("Disketa odpovídá obrazu ({0} sektorů).", ComparedSectors)
                                   : Tr.F("Obrazy jsou shodné ({0} sektorů).", ComparedSectors));
            return lines;
        }
        if (GeometriesDiffer)
        {
            lines.Add(Tr.F("Formáty se liší: {0} má {1}, {2} má {3}.", FirstName, FirstGeometry, SecondName, SecondGeometry));
            lines.Add(CommonRange != null
                ? Tr.F("Porovnal jsem jen společnou část: {0}.", CommonRange)
                : Tr.T("Sektory mají různou velikost, nejde je porovnat."));
        }
        if (CommonRange != null)
        {
            lines.Add(Differences.Count == 0
                ? Tr.F("Ve společné části jsou všechny sektory shodné ({0}).", ComparedSectors)
                : Tr.F("Liší se {0} z {1} porovnaných sektorů.", Differences.Count, ComparedSectors));
        }
        foreach (var group in Differences.GroupBy(d => d.Kind).OrderBy(g => g.Key))
        {
            lines.Add("  " + KindText(group.Key) + ": " + group.Count());
        }
        return lines;
    }
}
