using AtariFloppy.Core.I18n;

namespace AtariFloppy.Core.App;

/// <summary>One-line reminder to write-protect a valuable disk before it is read; shown once per program run.</summary>
public static class WriteProtectTip
{
    private static readonly object Lock = new();
    private static bool _shown;

    /// <summary>The tip text the first time it is asked for, null afterwards.</summary>
    public static string? TakeOnce()
    {
        lock (Lock)
        {
            if (_shown) return null;
            _shown = true;
        }
        return Tr.T("Tip: u cenné diskety před zálohou zapni ochranu proti zápisu — Windows pak na ni nic nezapíše. U 3,5\" diskety posuň jezdec tak, aby okénko bylo OTEVŘENÉ.");
    }

    /// <summary>Lets the tip show again (for tests).</summary>
    public static void Reset()
    {
        lock (Lock) _shown = false;
    }
}
