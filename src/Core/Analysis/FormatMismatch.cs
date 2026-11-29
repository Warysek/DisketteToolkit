using AtariFloppy.Core.Fs;
using AtariFloppy.Core.I18n;

namespace AtariFloppy.Core.Analysis;

/// <summary>
/// Wrong-format check: the boot sector (BPB) of a disk describes a different layout than the one the disk is
/// being read with, so the read would silently drop data (e.g. sector 10 of every track of an 800 KB Atari disk
/// read as 720 KB).
/// </summary>
public static class FormatMismatch
{
    /// <summary>The geometry the boot sector describes, or null when its BPB is not valid.</summary>
    public static DiskGeometry? FromBootSector(BootSector bootSector)
    {
        if (!bootSector.BpbLooksValid)
        {
            return null;
        }
        int sectorsPerCylinder = bootSector.SectorsPerTrack * bootSector.Heads;
        int tracks = bootSector.TotalSectors % sectorsPerCylinder == 0 ? bootSector.TotalSectors / sectorsPerCylinder : 80;
        return new DiskGeometry(tracks, bootSector.Heads, bootSector.SectorsPerTrack, bootSector.BytesPerSector);
    }

    /// <summary>A plain warning when the boot sector says the disk is bigger than <paramref name="readAs"/>; null when it fits.</summary>
    public static string? Check(BootSector bootSector, DiskGeometry readAs)
    {
        if (FromBootSector(bootSector) is not { } described)
        {
            return null;
        }
        if (described.SectorsPerTrack != readAs.SectorsPerTrack)
        {
            return Tr.F("Boot sektor udává {0} sektorů na stopu, čteme {1}. Disketa je nejspíš naformátovaná jako {2} — v obrazu by chyběly sektory navíc na každé stopě a data by se ztratila. Zvol formát {2} (takovou disketu přečte jen interní mechanika s fdrawcmd.sys nebo Greaseweazle).",
                        described.SectorsPerTrack, readAs.SectorsPerTrack, described);
        }
        if (described.Sides > readAs.Sides)
        {
            return Tr.F("Boot sektor udává dvě strany, čteme jen jednu. Disketa je nejspíš {0} — obsah druhé strany by se ztratil. Čti obě strany.", described);
        }
        if (described.TotalSectors > readAs.TotalSectors)
        {
            return Tr.F("Boot sektor udává {0} sektorů, ale čteme jen {1} stop. Disketa je nejspíš {2} — stopy navíc by v obrazu chyběly a data by se ztratila.",
                        described.TotalSectors, readAs.Tracks, described);
        }
        return null;
    }
}
