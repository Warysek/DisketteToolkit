using System;
using System.Collections.Generic;
using System.Text;
using AtariFloppy.Core.I18n;

namespace AtariFloppy.Core.Fs;

/// <summary>
/// Smazaný soubor nebo složka. Clusters = odhad, kde data ležela (jako UnErase: od prvního clusteru volné clustery
/// za sebou); null = první cluster už zabral jiný soubor, data jsou pryč. Contiguous = clustery šly přímo za sebou
/// (soubor je nejspíš celý); jinak mohl být roztříštěný a obnovený obsah nemusí sedět.
/// </summary>
public sealed record DeletedEntry(string Path, bool IsDirectory, long Size, DateTime? Modified, int FirstCluster, List<int>? Clusters)
{
    public bool Recoverable => Clusters != null;
    public bool Contiguous => Clusters == null || Clusters.Count == 0 || Clusters[Clusters.Count - 1] - Clusters[0] + 1 == Clusters.Count;
}

public sealed record FatEntry(
    string Path,
    string Name,
    bool IsDirectory,
    long Size,
    DateTime? Modified,
    int FirstCluster,
    byte Attributes)
{
    /// <summary>Path made of the long names (VFAT) where the disk has them; otherwise the same as Path.</summary>
    public string LongPath { get; init; } = Path;
    /// <summary>The last part of LongPath. A damaged disk can have characters in it that Path.GetFileName refuses.</summary>
    public string LongName => LongPath.Substring(LongPath.LastIndexOf('\\') + 1);
    /// <summary>The disk stores a longer or accented name than the 8.3 one.</summary>
    public bool HasLongName => !LongName.Equals(Name, StringComparison.OrdinalIgnoreCase);
    public bool IsHidden => (Attributes & 0x02) != 0;
    public bool IsSystem => (Attributes & 0x04) != 0;
    public bool IsReadOnly => (Attributes & 0x01) != 0;
}

/// <summary>Čtení souborového systému FAT12 uvnitř image (Atari TOS i MS-DOS).</summary>
public sealed class Fat12Volume
{
    private readonly byte[] _disk;
    private readonly BootSector _bs;
    private readonly int _fatOffset;
    private readonly int _rootOffset;
    private readonly int _dataOffset;
    private readonly int _clusterSize;
    private readonly int _clusterCount;

    public BootSector BootSector => _bs;
    /// <summary>První sektor datové oblasti; sektory před ním jsou boot, FAT a kořenový adresář.</summary>
    public long DataStartLba => _dataOffset / 512;
    public int ClusterSize => _clusterSize;
    public int ClusterCount => _clusterCount;

    private Fat12Volume(byte[] disk, BootSector bs)
    {
        _disk = disk;
        _bs = bs;
        _fatOffset = bs.ReservedSectors * 512;
        _rootOffset = (bs.ReservedSectors + bs.FatCount * bs.SectorsPerFat) * 512;
        _dataOffset = _rootOffset + bs.RootEntries * 32;
        _clusterSize = bs.SectorsPerCluster * 512;
        int totalBytes = Math.Min(bs.TotalSectors * 512, disk.Length);
        _clusterCount = Math.Max(0, (totalBytes - _dataOffset) / _clusterSize);
    }

    public static Fat12Volume? TryOpen(byte[] disk, out string? error)
    {
        error = null;
        if (disk.Length < 512) { error = Tr.T("Obraz je příliš malý."); return null; }
        var bs = new BootSector(disk);
        if (!bs.BpbLooksValid)
        {
            error = Tr.T("Boot sektor neobsahuje platné údaje o souborovém systému (disketa může být chráněná, nestandardní nebo nenaformátovaná).");
            return null;
        }
        var v = new Fat12Volume(disk, bs);
        if (v._dataOffset >= disk.Length) { error = Tr.T("Souborový systém přesahuje velikost obrazu."); return null; }
        return v;
    }

    /// <summary>Další cluster v řetězci (12bitová FAT). ≥ 0xFF8 = konec souboru.</summary>
    public int NextCluster(int cluster)
    {
        int o = _fatOffset + cluster * 3 / 2;
        if (o + 1 >= _disk.Length) return 0xFFF;
        int v = _disk[o] | (_disk[o + 1] << 8);
        return (cluster & 1) != 0 ? v >> 4 : v & 0xFFF;
    }

    public bool IsClusterUsed(int cluster) => NextCluster(cluster) != 0;

    /// <summary>
    /// Může sektor nést data? Systémová oblast (boot, FAT, adresář) ano; v datové oblasti jen cluster,
    /// který není volný ani označený jako vadný.
    /// </summary>
    public bool HoldsData(long lba)
    {
        long o = lba * 512;
        if (o < _dataOffset) return true;
        long c = (o - _dataOffset) / _clusterSize;
        return c < _clusterCount && NextCluster((int)c + 2) is not (0 or 0xFF7);
    }

    public int UsedClusters
    {
        get
        {
            int n = 0;
            for (int c = 2; c < _clusterCount + 2; c++) if (IsClusterUsed(c)) n++;
            return n;
        }
    }

    public long FreeBytes => (long)(_clusterCount - UsedClusters) * _clusterSize;
    public long CapacityBytes => (long)_clusterCount * _clusterSize;

    public List<FatEntry> ListAll()
    {
        var result = new List<FatEntry>();
        var visited = new HashSet<int>();
        ReadDirectory(ReadRootDirectory(), "", "", result, visited, 0);
        return result;
    }

    public string? GetVolumeLabel()
    {
        var root = ReadRootDirectory();
        for (int i = 0; i + 32 <= root.Length; i += 32)
        {
            if (root[i] == 0) break;
            if (root[i] == 0xE5) continue;
            if ((root[i + 11] & 0x08) != 0 && root[i + 11] != 0x0F)
                return Encoding.ASCII.GetString(root, i, 11).TrimEnd();
        }
        return null;
    }

    private byte[] ReadRootDirectory()
    {
        int len = Math.Min(_bs.RootEntries * 32, _disk.Length - _rootOffset);
        var buf = new byte[Math.Max(0, len)];
        Buffer.BlockCopy(_disk, _rootOffset, buf, 0, buf.Length);
        return buf;
    }

    private void ReadDirectory(byte[] dir, string parent, string longParent, List<FatEntry> result, HashSet<int> visited, int depth)
    {
        if (depth > 16) return;
        var longName = new VfatLongName();
        for (int i = 0; i + 32 <= dir.Length; i += 32)
        {
            byte first = dir[i];
            if (first == 0x00) break;
            if (first == 0xE5) { longName.Clear(); continue; }
            byte attr = dir[i + 11];
            if (attr == 0x0F) { longName.Add(dir, i); continue; }
            string? fullName = longName.TakeFor(dir, i);
            if ((attr & 0x08) != 0) continue;      // jmenovka svazku
            string name = DecodeName(dir, i);
            if (name == "." || name == "..") continue;

            int cluster = dir[i + 26] | (dir[i + 27] << 8);
            long size = (uint)BitConverter.ToInt32(dir, i + 28);
            bool isDir = (attr & 0x10) != 0;
            string path = JoinPath(parent, name);
            string longPath = JoinPath(longParent, fullName ?? name);
            result.Add(new FatEntry(path, name, isDir, isDir ? 0 : size, DecodeDateTime(dir, i + 22), cluster, attr) { LongPath = longPath });

            if (isDir && cluster >= 2 && visited.Add(cluster))
                ReadDirectory(ReadChain(cluster, -1), path, longPath, result, visited, depth + 1);
        }
    }

    private static string JoinPath(string parent, string name) => parent.Length == 0 ? name : parent + "\\" + name;

    public byte[] ReadFile(FatEntry entry) => ReadChain(entry.FirstCluster, entry.Size);

    /// <summary>Clustery souboru podle FAT (nejvýš tolik, kolik velikost potřebuje; poškozený řetězec skončí dřív).</summary>
    public List<int> Chain(int cluster, long size)
    {
        var list = new List<int>();
        var seen = new HashSet<int>();
        long need = (size + _clusterSize - 1) / _clusterSize;
        while (cluster >= 2 && cluster < _clusterCount + 2 && list.Count < need && seen.Add(cluster))
        {
            list.Add(cluster);
            cluster = NextCluster(cluster);
        }
        return list;
    }

    /// <summary>Sektory (LBA) clusteru.</summary>
    public IEnumerable<long> ClusterSectors(int cluster)
    {
        long first = (_dataOffset + (long)(cluster - 2) * _clusterSize) / 512;
        for (int k = 0; k < _clusterSize / 512; k++) yield return first + k;
    }

    /// <summary>Data z daných clusterů, oříznutá na velikost.</summary>
    public byte[] ReadClusters(IList<int> clusters, long size)
    {
        var buf = new byte[Math.Max(0, Math.Min(size, (long)clusters.Count * _clusterSize))];
        for (int i = 0; i < clusters.Count; i++)
        {
            int off = _dataOffset + (clusters[i] - 2) * _clusterSize;
            int n = (int)Math.Min(_clusterSize, buf.Length - (long)i * _clusterSize);
            if (n <= 0 || off + n > _disk.Length) break;
            Buffer.BlockCopy(_disk, off, buf, i * _clusterSize, n);
        }
        return buf;
    }

    /// <summary>
    /// Smazané soubory a složky (první bajt jména 0xE5) v celém stromu, i obsah smazaných složek, dokud jejich
    /// první cluster nikdo nepřepsal. Smazanému jménu chybí první znak — nahradí ho „_“.
    /// </summary>
    public List<DeletedEntry> ListDeleted()
    {
        var result = new List<DeletedEntry>();
        ScanDeleted(ReadRootDirectory(), "", false, result, new HashSet<int>(), 0);
        return result;
    }

    private void ScanDeleted(byte[] dir, string parent, bool insideDeleted, List<DeletedEntry> result, HashSet<int> visited, int depth)
    {
        if (depth > 16) return;
        for (int i = 0; i + 32 <= dir.Length; i += 32)
        {
            byte first = dir[i], attr = dir[i + 11];
            if (first == 0x00) break;
            if (attr == 0x0F || (attr & 0x08) != 0) continue;
            bool deleted = first == 0xE5 || insideDeleted;
            string name = DecodeName(dir, i);   // smazané jméno: 0xE5 se ukáže jako „_“
            if (first == 0xE5 && name.Trim('_', ' ', '.').Length == 0) continue;   // prázdná smazaná položka
            if (name == "." || name == "..") continue;
            int cluster = dir[i + 26] | (dir[i + 27] << 8);
            bool isDir = (attr & 0x10) != 0;
            long size = isDir ? 0 : (uint)BitConverter.ToInt32(dir, i + 28);
            string path = parent.Length == 0 ? name : parent + "\\" + name;

            if (!deleted)
            {
                if (isDir && cluster >= 2 && visited.Add(cluster))
                    ScanDeleted(ReadChain(cluster, -1), path, false, result, visited, depth + 1);
                continue;
            }
            if (isDir)
            {
                bool intact = cluster >= 2 && cluster < _clusterCount + 2 && !IsClusterUsed(cluster) && visited.Add(cluster);
                var block = intact ? ReadClusters(new[] { cluster }, _clusterSize) : Array.Empty<byte>();
                bool looksLikeDir = block.Length >= 64 && block[0] == '.' && block[1] == ' ' && block[32] == '.' && block[33] == '.';
                result.Add(new DeletedEntry(path, true, 0, DecodeDateTime(dir, i + 22), cluster, looksLikeDir ? new List<int> { cluster } : null));
                if (looksLikeDir) ScanDeleted(block, path, true, result, visited, depth + 1);
                continue;
            }
            result.Add(new DeletedEntry(path, false, size, DecodeDateTime(dir, i + 22), cluster, RecoverChain(cluster, size)));
        }
    }

    private List<int>? RecoverChain(int first, long size)
    {
        long need = (size + _clusterSize - 1) / _clusterSize;
        if (need == 0) return new List<int>();
        if (first < 2 || first >= _clusterCount + 2 || IsClusterUsed(first)) return null;
        var list = new List<int>();
        for (int c = first; c < _clusterCount + 2 && list.Count < need; c++)
            if (!IsClusterUsed(c)) list.Add(c);
        return list.Count == need ? list : null;
    }

    /// <summary>Přečte řetězec clusterů. maxBytes &lt; 0 = celý řetězec.</summary>
    private byte[] ReadChain(int cluster, long maxBytes)
    {
        var output = new List<byte>();
        var seen = new HashSet<int>();
        while (cluster >= 2 && cluster < 0xFF0 && seen.Add(cluster))
        {
            int off = _dataOffset + (cluster - 2) * _clusterSize;
            if (off + _clusterSize > _disk.Length) break;
            for (int k = 0; k < _clusterSize; k++) output.Add(_disk[off + k]);
            if (maxBytes >= 0 && output.Count >= maxBytes) break;
            cluster = NextCluster(cluster);
        }
        if (maxBytes >= 0 && output.Count > maxBytes) output.RemoveRange((int)maxBytes, output.Count - (int)maxBytes);
        return output.ToArray();
    }

    internal static string DecodeName(byte[] d, int i)
    {
        string baseName = Latin(d, i, 8).TrimEnd();
        string ext = Latin(d, i + 8, 3).TrimEnd();
        if (d[i] == 0x05) baseName = "å" + baseName.Substring(1);
        return ext.Length > 0 ? baseName + "." + ext : baseName;
    }

    private static string Latin(byte[] d, int o, int n)
    {
        var sb = new StringBuilder(n);
        for (int k = 0; k < n; k++)
        {
            byte c = d[o + k];
            sb.Append(c >= 0x20 && c < 0x7F ? (char)c : '_');
        }
        return sb.ToString();
    }

    private static DateTime? DecodeDateTime(byte[] d, int o)
    {
        int time = d[o] | (d[o + 1] << 8);
        int date = d[o + 2] | (d[o + 3] << 8);
        if (date == 0) return null;
        int y = 1980 + (date >> 9), m = (date >> 5) & 15, day = date & 31;
        int h = time >> 11, min = (time >> 5) & 63, s = (time & 31) * 2;
        try { return new DateTime(y, m, day, Math.Min(h, 23), Math.Min(min, 59), Math.Min(s, 59)); }
        catch { return null; }
    }
}
