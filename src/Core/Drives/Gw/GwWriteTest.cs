using System.Collections.Generic;
using System.Linq;
using AtariFloppy.Core.Analysis;
using AtariFloppy.Core.Drives.Diag;
using AtariFloppy.Core.I18n;

namespace AtariFloppy.Core.Drives.Gw;

/// <summary>Result of a write test through the Greaseweazle. gw reports whole tracks, not single sectors.</summary>
public sealed class GwWriteTest
{
    private readonly DiskGeometry _geometry;
    private readonly HashSet<(int cyl, int head)> _written = new();

    /// <summary>Tracks that did not verify even after repeated writes.</summary>
    public HashSet<(int cyl, int head)> Failed { get; } = new();
    /// <summary>Tracks that verified, but only after a repeated write.</summary>
    public HashSet<(int cyl, int head)> Weak { get; } = new();

    /// <summary>False when the test gave up early (see <see cref="GwSession.MaxFailedTracks"/>) or gw left tracks out.</summary>
    public bool CoversWholeDisk => _written.Count >= _geometry.TrackCount;

    /// <summary>Null when some tracks were not tested and none failed: such a disk cannot be graded.</summary>
    public (char grade, string text)? Grade =>
        CoversWholeDisk || Failed.Count > 0 ? MediaChecks.Grade(_geometry.TrackCount, Weak.Count, Failed.Count) : null;

    public GwWriteTest(DiskGeometry geometry)
    {
        _geometry = geometry;
    }

    public void Add(GwOutput output)
    {
        _written.UnionWith(output.Written);
        Failed.UnionWith(output.VerifyFailed);
        Weak.UnionWith(output.VerifyRetries);
        Weak.ExceptWith(Failed);
    }

    public SurfaceMap BuildMap()
    {
        var map = new SurfaceMap(_geometry);
        foreach (var (cyl, head) in _written.Where(t => t.cyl < _geometry.Tracks && t.head < _geometry.Sides))
        {
            var status = Failed.Contains((cyl, head)) ? SectorStatus.WriteFailed
                       : Weak.Contains((cyl, head)) ? SectorStatus.Weak
                       : SectorStatus.Ok;
            for (int sector = 0; sector < _geometry.SectorsPerTrack; sector++)
            {
                map[_geometry.Lba(cyl, head, sector)] = status;
            }
        }
        return map;
    }

    /// <summary>"0.1, 5.0, 12.1" (track.side).</summary>
    public static string TrackList(IEnumerable<(int cyl, int head)> tracks) =>
        string.Join(", ", tracks.OrderBy(t => t.cyl).ThenBy(t => t.head).Select(t => $"{t.cyl}.{t.head}"));

    /// <summary>Plain sentences for the log: what failed, what had to be repeated and whether the test is complete.</summary>
    public IEnumerable<string> Problems()
    {
        if (Failed.Count > 0) yield return Tr.F("Stopy, kam nejde spolehlivě zapsat ({0}): {1}", Failed.Count, TrackList(Failed));
        if (Weak.Count > 0) yield return Tr.F("Stopy, kde se zápis musel opakovat ({0}): {1}", Weak.Count, TrackList(Weak));
        if (CoversWholeDisk) yield break;
        yield return Failed.Count >= GwSession.MaxFailedTracks
            ? Tr.F("Test jsem ukončil po {0} vadných stopách — zbytek diskety není vyzkoušený.", Failed.Count)
            : Tr.F("Test není úplný: zapsalo se jen {0} z {1} stop.", _written.Count, _geometry.TrackCount);
    }
}
