using System;
using System.Collections.Generic;
using AtariFloppy.Core.Fs;

namespace AtariFloppy.Core.Analysis;

/// <summary>What a sector of the image is used for.</summary>
public enum SectorKind
{
    /// <summary>No file system was recognised (or the sector lies outside it), so nobody owns the sector.</summary>
    Unknown,
    Boot,
    Fat,
    RootDirectory,
    File,
    /// <summary>A sub-directory (its entries are stored in clusters like file data).</summary>
    Directory,
    Free,
    /// <summary>Cluster marked bad in the FAT.</summary>
    Bad,
    /// <summary>Cluster claimed by two or more files or folders.</summary>
    CrossLinked,
    /// <summary>Cluster is in use according to the FAT, but no file or folder points to it.</summary>
    Unclaimed,
}

/// <summary>
/// Who owns every sector of an image: boot sector, FAT, root directory, a file, or nobody (free).
/// Built once from the FAT; for images without a FAT12 file system every sector is <see cref="SectorKind.Unknown"/>.
/// Sector numbers are LBAs (0 = first sector of the image).
/// </summary>
public sealed class SectorOwnerMap
{
    private readonly SectorKind[] _kinds;
    private readonly string?[] _paths;
    private readonly long[] _nextSectorOfFile;
    private readonly Dictionary<string, List<long>> _sectorsByPath = new(StringComparer.OrdinalIgnoreCase);

    public int SectorCount => _kinds.Length;
    public bool HasFileSystem { get; }

    private SectorOwnerMap(int sectorCount, bool hasFileSystem)
    {
        _kinds = new SectorKind[sectorCount];
        _paths = new string?[sectorCount];
        _nextSectorOfFile = new long[sectorCount];
        for (int i = 0; i < sectorCount; i++)
        {
            _nextSectorOfFile[i] = -1;
        }
        HasFileSystem = hasFileSystem;
    }

    public SectorKind KindOf(long lba) => _kinds[lba];

    /// <summary>Path of the file or folder owning the sector (several paths joined by ", " when cross-linked); null otherwise.</summary>
    public string? PathOf(long lba) => _paths[lba];

    /// <summary>The sector that follows this one in the same file (next sector of the cluster, then the next cluster); -1 at the end or when no file owns it.</summary>
    public long NextSectorOfFile(long lba) => _nextSectorOfFile[lba];

    /// <summary>All sectors a file or folder occupies, in file order (empty when the path is unknown).</summary>
    public IReadOnlyList<long> SectorsOf(string path) =>
        _sectorsByPath.TryGetValue(path, out var sectors) ? sectors : Array.Empty<long>();

    public static SectorOwnerMap Build(DiskImage image)
    {
        int sectorCount = image.Geometry.TotalSectors;
        if (Fat12Volume.TryOpen(image.Data, out _) is not { } volume)
        {
            return new SectorOwnerMap(sectorCount, false);
        }
        var map = new SectorOwnerMap(sectorCount, true);
        map.MarkSystemArea(volume);
        map.MarkClusters(volume);
        return map;
    }

    private void MarkSystemArea(Fat12Volume volume)
    {
        var bootSector = volume.BootSector;
        long fatStart = bootSector.ReservedSectors;
        long rootStart = fatStart + (long)bootSector.FatCount * bootSector.SectorsPerFat;
        for (long lba = 0; lba < Math.Min(volume.DataStartLba, SectorCount); lba++)
        {
            _kinds[lba] = lba < fatStart ? SectorKind.Boot : lba < rootStart ? SectorKind.Fat : SectorKind.RootDirectory;
        }
    }

    private void MarkClusters(Fat12Volume volume)
    {
        // which files claim which cluster (two claims = cross-linked)
        var claims = new Dictionary<int, List<string>>();
        var chains = new List<(string path, bool isDirectory, List<int> clusters)>();
        foreach (var entry in volume.ListAll())
        {
            // folders have no size, so ask for as many clusters as the chain has
            var clusters = volume.Chain(entry.FirstCluster, entry.IsDirectory ? 1L << 30 : entry.Size);
            chains.Add((entry.Path, entry.IsDirectory, clusters));
            foreach (int cluster in clusters)
            {
                if (!claims.TryGetValue(cluster, out var owners))
                {
                    claims[cluster] = owners = new List<string>();
                }
                owners.Add(entry.Path);
            }
        }

        for (int cluster = 2; cluster < volume.ClusterCount + 2; cluster++)
        {
            SectorKind kind;
            string? path = null;
            if (claims.TryGetValue(cluster, out var owners))
            {
                kind = owners.Count > 1 ? SectorKind.CrossLinked : SectorKind.File;
                path = string.Join(", ", owners);
            }
            else
            {
                int fatValue = volume.NextCluster(cluster);
                kind = fatValue == FatTable.Free ? SectorKind.Free : fatValue == FatTable.BadCluster ? SectorKind.Bad : SectorKind.Unclaimed;
            }
            foreach (long lba in volume.ClusterSectors(cluster))
            {
                if (lba >= SectorCount)
                {
                    continue;
                }
                _kinds[lba] = kind;
                _paths[lba] = path;
            }
        }

        // file order and "next sector" follow the cluster chain; a folder's own clusters are Directory sectors
        foreach (var (path, isDirectory, clusters) in chains)
        {
            var sectors = new List<long>();
            foreach (int cluster in clusters)
            {
                foreach (long lba in volume.ClusterSectors(cluster))
                {
                    if (lba < SectorCount)
                    {
                        sectors.Add(lba);
                    }
                }
            }
            _sectorsByPath[path] = sectors;
            for (int i = 0; i < sectors.Count; i++)
            {
                long lba = sectors[i];
                if (isDirectory && _kinds[lba] == SectorKind.File)
                {
                    _kinds[lba] = SectorKind.Directory;
                }
                if (_nextSectorOfFile[lba] < 0 && i + 1 < sectors.Count)
                {
                    _nextSectorOfFile[lba] = sectors[i + 1];
                }
            }
        }
    }
}
