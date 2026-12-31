using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using AtariFloppy.Core.Analysis;
using AtariFloppy.Core.Drives.Fdraw;
using AtariFloppy.Core.I18n;

namespace AtariFloppy.Core.Drives.Gw;

/// <summary>Formát diskety tak, jak mu rozumí gw (--format), případně s vlastní definicí (--diskdefs).</summary>
public sealed class GwFormat
{
    public string Name { get; init; } = "";
    /// <summary>Obsah vlastního souboru diskdefs; null = vestavěný formát gw.</summary>
    public string? DiskDefs { get; init; }
    public DiskGeometry Geometry { get; init; } = DiskGeometry.Dd720;
    /// <summary>Přípona dočasného obrazu, který gw zapíše/přečte (holá data v pořadí sektorů).</summary>
    public string ImageExt { get; init; } = ".img";
    public string Description { get; init; } = "";

    public override string ToString() => DiskDefs != null ? Tr.F("{0} (vlastní definice formátu)", Description) : Description.Length > 0 ? $"{Description} (gw: {Name})" : Name;

    /// <summary>
    /// IBM MFM formát (PC, Atari, MSX …) pro libovolnou geometrii: vestavěný, když existuje, jinak vlastní definice.
    /// <paramref name="measuredKbps"/> = rychlost záznamu změřená na disketě (rozpoznání formátu); bez ní se hustota
    /// odhadne z velikosti stopy — to sedí na běžné formáty, ale HD disketa jde naformátovat i na málo sektorů.
    /// </summary>
    public static GwFormat ForGeometry(DiskGeometry g, string? preferredName = null, int? measuredKbps = null)
    {
        bool hd = measuredKbps is int k ? k >= 450 : g.IsHighDensity;
        string? named = preferredName ?? (g.BytesPerSector != 512 || hd != g.IsHighDensity ? null : (g.Tracks, g.Sides, g.SectorsPerTrack) switch
        {
            (80, 2, 9) => "atarist.720",
            (80, 1, 9) => "atarist.360",
            (80, 2, 10) => "atarist.800",
            (80, 1, 10) => "atarist.400",
            (80, 2, 11) => "atarist.880",
            (80, 1, 11) => "atarist.440",
            (80, 2, 18) => "ibm.1440",
            (80, 2, 21) => "ibm.dmf",
            (80, 2, 36) => "ibm.2880",
            _ => null,
        });
        if (named != null) return new GwFormat { Name = named, Geometry = g, Description = g.ToString() };

        int size = g.BytesPerSector switch { 128 => 128, 256 => 256, 1024 => 1024, _ => 512 };
        int rate = hd ? 500 : (g.SectorsPerTrack >= 11 && size == 512 ? 261 : 250);
        var sb = new StringBuilder();
        sb.AppendLine("disk afloppy");
        sb.AppendLine($"    cyls = {g.Tracks}");
        sb.AppendLine($"    heads = {g.Sides}");
        sb.AppendLine("    tracks * ibm.mfm");
        sb.AppendLine($"        secs = {g.SectorsPerTrack}");
        sb.AppendLine($"        bps = {size}");
        sb.AppendLine($"        gap3 = {FdrawDevice.Gap3(g)}");
        sb.AppendLine($"        rate = {rate}");
        if (g.SectorsPerTrack >= 10 && size == 512 && !hd) sb.AppendLine("        iam = no");
        sb.AppendLine("    end");
        sb.AppendLine("end");
        return new GwFormat { Name = "afloppy", DiskDefs = sb.ToString(), Geometry = g, Description = g.ToString() };
    }

    public static GwFormat Amiga(bool hd) => new()
    {
        Name = hd ? "amiga.amigados_hd" : "amiga.amigados", ImageExt = ".adf",
        Geometry = new DiskGeometry(80, 2, hd ? 22 : 11), Description = hd ? "Amiga 1,76 MB" : "Amiga 880 KB",
    };

    public static GwFormat Mac(bool twoSided) => new()
    {
        Name = twoSided ? "mac.800" : "mac.400", Geometry = new DiskGeometry(80, twoSided ? 2 : 1, 10),
        Description = twoSided ? "Mac 800 KB (GCR)" : "Mac 400 KB (GCR)",
    };

    /// <summary>
    /// Mac GCR disks have more sectors on the outer tracks (12 to 8, by 16 cylinders); their geometry holds only the average.
    /// </summary>
    public bool HasZones => Name is "mac.400" or "mac.800";

    /// <summary>All sectors in the order gw stores them in the image.</summary>
    public IEnumerable<(int cyl, int head, int sector, long lba)> Sectors()
    {
        long lba = 0;
        for (int cyl = 0; cyl < Geometry.Tracks; cyl++)
        {
            int sectorsPerTrack = HasZones ? 12 - cyl / 16 : Geometry.SectorsPerTrack;
            for (int head = 0; head < Geometry.Sides; head++)
            {
                for (int sector = 0; sector < sectorsPerTrack; sector++)
                {
                    yield return (cyl, head, sector, lba++);
                }
            }
        }
    }

    public static GwFormat Commodore1581() => new()
    {
        Name = "commodore.1581", ImageExt = ".d81", Geometry = new DiskGeometry(80, 2, 10), Description = "Commodore 1581",
    };

    /// <summary>gw formát pro profil (formát pro určitý počítač).</summary>
    public static GwFormat? ForProfile(FormatProfile p) => p.Id switch
    {
        "amiga" or "amiga-ofs" => Amiga(false),
        "amiga-hd" => Amiga(true),
        "mac-800" => Mac(true),
        "mac-400" => Mac(false),
        "c1581" => Commodore1581(),
        "acorn" => new GwFormat { Name = "acorn.adfs.800", Geometry = p.Geometry, Description = "Acorn ADFS 800 KB" },
        "akai-800" => new GwFormat { Name = "akai.800", Geometry = p.Geometry, Description = "Akai 800 KB" },
        "akai-1600" => new GwFormat { Name = "akai.1600", Geometry = p.Geometry, Description = "Akai 1,6 MB" },
        "pc98" => new GwFormat { Name = "pc98.2hd", Geometry = p.Geometry, Description = "PC-98 1,23 MB" },
        "pc" or "amiga-crossdos" or "pcw" or "ql" or "minix" or "ext2-dd" => ForGeometry(p.Geometry, "ibm.720"),
        "pc-hd" or "mac-hfs" or "minix-hd" or "ext2" or "atari-hd" => ForGeometry(p.Geometry, "ibm.1440"),
        "msx" => ForGeometry(p.Geometry, "msx.2dd"),
        "msx-ss" => ForGeometry(p.Geometry, "msx.1dd"),
        "apple2-800" => null,
        _ => p.Need == HardwareNeed.Flux ? null : ForGeometry(p.Geometry),
    };

    /// <summary>gw formát pro obraz z disku — podle obsahu (Amiga) nebo geometrie.</summary>
    /// <param name="amiga">Obraz je z .adf / .dms — Amiga i bez AmigaDOS (hra s vlastním zavaděčem), ne Atari s 11 sektory.</param>
    public static GwFormat ForImage(DiskImage img, bool amiga = false)
    {
        var g = img.Geometry;
        if (amiga || Fs.FileSystemDetector.Detect(img.Data).Kind == Fs.FsKind.Amiga) return Amiga(g.SectorsPerTrack >= 22);
        return ForGeometry(g);
    }
}

/// <summary>When <see cref="GwSession.Read"/> goes back to the sectors it could not read at first.</summary>
public enum GwRetry
{
    /// <summary>Unless nothing at all was read, which usually means a wrong format.</summary>
    WhenSomethingWasRead,
    /// <summary>Even when nothing was read: the user asked for a rescue.</summary>
    Always,
    /// <summary>Only when at least half of the disk was read. For a disk that is going to be erased anyway, where many
    /// minutes of retries bring little.</summary>
    WhenMostWasRead,
}

public sealed class GwProbe
{
    public GwFormat? Format { get; init; }
    public string Summary { get; init; } = "";
}

/// <summary>Práce s disketou přes Greaseweazle: čtení, zápis, formát, mazání, rozpoznání formátu.</summary>
public sealed class GwSession
{
    private readonly GwTool _tool;
    public string? Device { get; }
    /// <summary>Mechanika na sběrnici: A/B (PC kabel s překřížením) nebo 0–3 (Shugart).</summary>
    public string Drive { get; }
    public int Retries { get; set; } = 3;

    public GwSession(GwTool tool, string? device, string drive = "A")
    {
        _tool = tool;
        Device = device;
        Drive = drive;
    }

    private List<string> Common()
    {
        var a = new List<string>();
        if (Device != null) { a.Add("--device"); a.Add(Device); }
        a.Add("--drive"); a.Add(Drive);
        return a;
    }

    /// <param name="returnOnVerifyFailure">A track that cannot be verified ends gw, but the output is returned instead of an error.</param>
    private GwOutput Run(string action, IEnumerable<string> args, int totalTracks, ProgressHandler? progress, string verb, CancellationToken ct,
                         TrackPhase? phase = null, CellState doneState = CellState.Read, bool returnOnVerifyFailure = false)
    {
        var output = new GwOutput();
        var seen = new HashSet<(int, int)>();
        var all = new List<string> { action };
        all.AddRange(args);
        int verifyFailed = 0;
        var observer = TrackActivity.Current;   // výstup gw se čte v jiném vlákně
        int code = _tool.Run(all, line =>
        {
            var t = output.Feed(line);
            if (phase != null && observer != null) ShowLine(observer, output, t, phase.Value, doneState, ref verifyFailed);
            if (t != null && progress != null)
            {
                seen.Add(t.Value);
                progress(Math.Min(seen.Count, totalTracks), totalTracks, Tr.F("{0} stopu {1}, stranu {2}", verb, t.Value.cyl, t.Value.head));
            }
        }, ct);
        if (returnOnVerifyFailure && output.VerifyFailed.Count > 0)
        {
            return output;
        }
        if (code != 0 || output.Fatal != null)
        {
            string reason = output.Fatal ?? output.Lines.LastOrDefault(l => l.Trim().Length > 0) ?? Tr.F("gw skončil s kódem {0}", code);
            // gw announces a track before it writes it, so the first one may not have been touched yet
            bool firstTrackOnly = output.Written.Count == 1 && output.VerifyRetries.Count == 0;
            bool diskChanged = output.Written.Count > 0 && !(firstTrackOnly && StopsBeforeWriting(reason.ToLowerInvariant()));
            throw new OperationException("Greaseweazle: " + Explain(reason) + (diskChanged ? Tr.T(" Zápis už začal, takže disketa je zčásti přepsaná a její původní obsah není celý.") : ""));
        }
        return output;
    }

    /// <summary>Průběžné kreslení mapy podle výpisu gw (po stopách; sektory doplní až souhrn na konci).</summary>
    private static void ShowLine(ITrackObserver o, GwOutput output, (int cyl, int head)? t, TrackPhase phase, CellState doneState, ref int verifyFailed)
    {
        while (verifyFailed < output.VerifyFailed.Count)
        {
            var (c, h) = output.VerifyFailed[verifyFailed++];
            o.Track(c, h, CellState.WriteFailed);
        }
        if (t == null) return;
        var (cyl, head) = t.Value;
        o.Head(cyl, head, phase);
        if (output.GaveUp.Contains((cyl, head))) { o.Track(cyl, head, CellState.Bad); return; }
        if (phase == TrackPhase.Reading)
        {
            var r = output.Reads.LastOrDefault();
            if (r == null || r.Cyl != cyl || r.Head != head) return;
            if (r.Total > 0 && r.Found == r.Total) o.Track(cyl, head, r.IsRetry ? CellState.Weak : doneState);
            else if (r.Total == 0) o.Track(cyl, head, doneState);   // tok bez dekódování
        }
        else
        {
            o.Track(cyl, head, output.VerifyRetries.Contains((cyl, head)) ? CellState.Weak : doneState);
        }
    }

    /// <summary>
    /// gw did not find the Greaseweazle, could not open its port, or lost it during the work (the second group are
    /// errors of the pySerial library that gw uses); expects a lower-case message.
    /// </summary>
    private static bool IsDeviceMissing(string message) =>
        message.Contains("cannot find the greaseweazle") || message.Contains("could not auto-probe") ||
        message.Contains("no greaseweazle") || message.Contains("could not open") ||
        message.Contains("clearcommerror failed") || message.Contains("readfile failed") ||
        message.Contains("writefile failed") || message.Contains("getoverlappedresult failed");

    /// <summary>Expects a lower-case message.</summary>
    private static bool IsWriteProtected(string message) => message.Contains("write protect");

    /// <summary>
    /// The head never reached track 0: wrong drive letter, no power or a bad cable; expects a lower-case message.
    /// Matches the exact firmware texts (Ack in gw usb.py), because "Failed to verify Track 0.0" is a different error.
    /// </summary>
    private static bool IsTrackZeroMissing(string message) =>
        message.Contains("track 0 not found") || message.Contains("track0 signal absent");

    /// <summary>The drive sees no turning disk, usually because none is inserted; expects a lower-case message.</summary>
    private static bool IsIndexMissing(string message) => message.Contains("no index");

    /// <summary>Errors that come before the first write to the disk; expects a lower-case message.</summary>
    private static bool StopsBeforeWriting(string message) =>
        IsWriteProtected(message) || IsIndexMissing(message) || IsTrackZeroMissing(message);

    /// <summary>
    /// The error concerns only the format being tried, so another format may still work. Without the device
    /// or a ready drive no format can be read.
    /// </summary>
    private static bool IsFormatError(OperationException error)
    {
        string message = error.Message.ToLowerInvariant();
        return !IsDeviceMissing(message) && !IsTrackZeroMissing(message) && !IsIndexMissing(message);
    }

    public static string Explain(string msg)
    {
        string m = msg.ToLowerInvariant();
        if (IsDeviceMissing(m))
            return msg + Tr.T(" — Greaseweazle není připojený, nebo ho používá jiný program.");
        if (IsTrackZeroMissing(m))
            return msg + Tr.T(" — mechanika nenašla stopu 0. Nejčastěji je zvolené špatné písmeno mechaniky (zkus A místo B nebo naopak), nemá napájení, nebo je špatně zapojený plochý kabel.");
        if (IsIndexMissing(m))
            return msg + Tr.T(" — mechanika nevidí otáčení diskety (indexový puls). Nejčastěji není vložená disketa, nebo není zasunutá až na doraz. Jinak se netočí motor nebo je vadné čidlo.");
        if (m.Contains("failed to verify"))
            return msg + Tr.T(" — zapsaná stopa se po zpětném přečtení neshodovala ani po opakování: disketa má na tomhle místě slabý nebo poškozený povrch.");
        if (IsWriteProtected(m)) return Tr.T("Disketa je chráněná proti zápisu. Vyndej ji a v rohu diskety najdi malý posuvný jezdec se čtvercovým okénkem: posuň ho tak, aby okénko bylo ZAKRYTÉ (otevřené okénko = ochrana zapnutá). U 5,25\" diskety odlep nálepku z výřezu na boku. Pak disketu vlož znovu.");
        // firmware hlásí, že mu PC při zápisu nestihlo poslat data (vyprázdněný buffer) — gw to už samo zkoušel znovu
        if (m.Contains("flux underflow"))
            return msg + Tr.T(" — počítač nestihl Greaseweazle posílat data pro zápis přes USB. Zapoj ho přímo do portu v počítači (ne přes rozbočovač nebo přední panel), zkus kratší kabel a zavři programy, které zatěžují počítač. Propustnost ověří Diagnostika mechaniky → Test propustnosti USB.");
        return msg;
    }

    private static string TempDir()
    {
        string d = Path.Combine(Path.GetTempPath(), "afloppy-gw-" + Guid.NewGuid().ToString("N").Substring(0, 8));
        Directory.CreateDirectory(d);
        return d;
    }

    private static List<string> FormatArgs(GwFormat f, string dir)
    {
        var a = new List<string>();
        if (f.DiskDefs != null)
        {
            string defs = Path.Combine(dir, "afloppy.cfg");
            File.WriteAllText(defs, f.DiskDefs);
            a.Add("--diskdefs"); a.Add(defs);
        }
        a.Add("--format"); a.Add(f.Name);
        return a;
    }

    // ------------------------------------------------------------------ informace

    public List<string> Info(CancellationToken ct = default)
    {
        var lines = new List<string>();
        var args = new List<string> { "info" };
        if (Device != null) { args.Add("--device"); args.Add(Device); }
        _tool.Run(args, lines.Add, ct);
        return lines;
    }

    /// <summary>Rychlost krokování hlavy (µs) — ukládá se v Greaseweazle do jeho resetu.</summary>
    public void SetStepDelay(int microseconds, CancellationToken ct = default)
    {
        var a = new List<string> { "--step", microseconds.ToString() };
        if (Device != null) { a.Add("--device"); a.Add(Device); }
        Run("delays", a, 1, null, "", ct);
    }

    // ------------------------------------------------------------------ rozpoznání

    /// <summary>Zjistí, jak je vložená disketa naformátovaná: IBM MFM (PC/Atari/MSX…), Amiga, nebo Mac GCR.</summary>
    /// <exception cref="OperationException">The Greaseweazle is not connected or the drive is not ready.</exception>
    public GwProbe Probe(ProgressHandler? progress = null, CancellationToken ct = default)
    {
        string dir = TempDir();
        try
        {
            progress?.Invoke(0, 3, Tr.T("Zkouším formát PC / Atari / MSX (MFM)"));
            const string probeDefs = "disk probe\n    cyls = 84\n    heads = 2\n    tracks * ibm.scan\n    end\nend\n";
            File.WriteAllText(Path.Combine(dir, "probe.cfg"), probeDefs);
            var args = Common();
            args.AddRange(new[] { "--diskdefs", Path.Combine(dir, "probe.cfg"), "--format", "probe", "--tracks", "c=0,39,79-83", "--retries", "1",
                                  Path.Combine(dir, "probe.imd") });
            GwOutput? ibm = null;
            try { ibm = Run("read", args, 1, null, "", ct); }
            catch (OperationException e) when (IsFormatError(e)) { }
            if (ibm != null)
            {
                var final = ibm.FinalReads();
                if (final.TryGetValue((0, 0), out var t0) && t0.Found > 0)
                {
                    int heads = final.TryGetValue((0, 1), out var t01) && t01.Found > 0 ? 2 : 1;
                    // stopa za 79 se počítá, jen když její sektory mají v hlavičce opravdu tohle číslo stopy —
                    // jinak hlava dál nedojela nebo čte přeslech ze stopy 79 (disketa pak vyšla jako 81 stop)
                    var imd = ImdTracks(Path.Combine(dir, "probe.imd"));
                    int maxCyl = final.Where(kv => kv.Value.Found > 0)
                                      .Where(kv => kv.Key.cyl < 80 || imd == null || imd.TryGetValue(kv.Key, out var t) && t.CylinderIds.Count > 0 && t.CylinderIds.All(x => x == kv.Key.cyl))
                                      .Max(kv => kv.Key.cyl);
                    int tracks = maxCyl >= 79 ? maxCyl + 1 : maxCyl >= 39 ? 40 : 80;
                    int bps = ImdSectorSize(Path.Combine(dir, "probe.imd")) ?? 512;
                    // stopy za 79, které už nepatří souborovému systému (FAT podle boot sektoru), jsou zbytek
                    // dřívějšího formátu — PC disketa 1,44 MB tak vycházela jako 81 stop
                    string note = "";
                    byte[]? boot = imd != null && imd.TryGetValue((0, 0), out var t00) && t00.Sectors.TryGetValue(1, out var b0) ? b0 : null;
                    int spt = SectorsPerTrack(Math.Max(t0.Total, t0.Found), imd, heads, bps, boot);
                    int fsTracks = TracksOfFileSystem(tracks, heads, spt, bps, boot);
                    if (fsTracks < tracks)
                    {
                        note = fsTracks == tracks - 1
                            ? Tr.F(" — stopa {0} je za koncem souborového systému, do obrazu ji nedávám", fsTracks)
                            : Tr.F(" — stopy {0}–{1} jsou za koncem souborového systému, do obrazu je nedávám", fsTracks, tracks - 1);
                        tracks = fsTracks;
                    }
                    else if (fsTracks > tracks)
                    {
                        // stopa 79 nešla přečíst — bez boot sektoru by záloha měla jen 40 stop
                        note = Tr.F(" — POZOR: stopa 79 nejde přečíst, počet stop ({0}) beru ze souborového systému", fsTracks);
                        tracks = fsTracks;
                    }
                    // sektory jen na stopě 0 (zkouší se i 39 a 79+): disketa je smazaná nebo zápis skončil na začátku
                    if (!final.Any(kv => kv.Key.cyl > 0 && kv.Value.Found > 0))
                        note += Tr.T(" — POZOR: sektory jsou jen na stopě 0, zbytek diskety je prázdný (smazaná nebo nedopsaná disketa). Naformátuj ji, nebo na ni zapiš obraz.");
                    var g = new DiskGeometry(tracks, heads, spt, bps);
                    // hustotu bere z rychlosti, kterou gw na stopě 0 skutečně našel, ne z počtu sektorů
                    int? kbps = imd != null && imd.TryGetValue((0, 0), out var r00) ? r00.RateKbps : null;
                    if (kbps is int k && (k >= 450) != g.IsHighDensity)
                        note += k >= 450 ? Tr.T(" — HD záznam (500 kbit/s) s málo sektory") : Tr.T(" — DD záznam (250 kbit/s)");
                    return new GwProbe { Format = GwFormat.ForGeometry(g, null, kbps), Summary = $"MFM (PC / Atari / MSX …): {g}" + note };
                }
            }

            progress?.Invoke(1, 3, Tr.T("Zkouším formát Amiga"));
            var am = Common();
            am.AddRange(new[] { "--format", "amiga.amigados", "--tracks", "c=0", "--retries", "1", Path.Combine(dir, "probe.adf") });
            try
            {
                var a = Run("read", am, 1, null, "", ct).FinalReads();
                if (a.TryGetValue((0, 0), out var r) && r.Found > 0)
                    return new GwProbe { Format = GwFormat.Amiga(false), Summary = "Amiga 880 KB (AmigaDOS)" };
            }
            catch (OperationException e) when (IsFormatError(e)) { }
            var amh = Common();
            amh.AddRange(new[] { "--format", "amiga.amigados_hd", "--tracks", "c=0", "--retries", "1", Path.Combine(dir, "probehd.adf") });
            try
            {
                var a = Run("read", amh, 1, null, "", ct).FinalReads();
                if (a.TryGetValue((0, 0), out var r) && r.Found > 0)
                    return new GwProbe { Format = GwFormat.Amiga(true), Summary = "Amiga 1,76 MB (AmigaDOS HD)" };
            }
            catch (OperationException e) when (IsFormatError(e)) { }

            progress?.Invoke(2, 3, Tr.T("Zkouším formát Mac (GCR)"));
            var mac = Common();
            mac.AddRange(new[] { "--format", "mac.800", "--tracks", "c=0", "--retries", "1", Path.Combine(dir, "probe.img") });
            try
            {
                var m = Run("read", mac, 1, null, "", ct).FinalReads();
                if (m.TryGetValue((0, 0), out var r) && r.Found > 0)
                {
                    bool two = m.TryGetValue((0, 1), out var r1) && r1.Found > 0;
                    return new GwProbe { Format = GwFormat.Mac(two), Summary = two ? "Mac 800 KB (GCR)" : "Mac 400 KB (GCR)" };
                }
            }
            catch (OperationException e) when (IsFormatError(e)) { }

            return new GwProbe { Summary = Tr.T("Formát se nepodařilo rozpoznat (nenaformátovaná disketa, chráněná hra, nebo formát, který neznám). Zkus zálohu jako tok (.scp).") };
        }
        finally { TryDelete(dir); }
    }

    /// <summary>
    /// Sectors per track of the probed disk. gw's scan counts sector headers, and when the rotation is uneven the
    /// same sector shows up at two places of two revolutions (an 18-sector disk was reported as 26), so count the
    /// different sector numbers instead. When track 0 has unreadable headers, the boot sector gives the number,
    /// but only if a sector with that number was really seen on one of the probed tracks. Without a boot sector
    /// the other probed tracks help.
    /// </summary>
    /// <param name="headersFound">Number of headers reported by gw; used only when the scan file is not readable.</param>
    public static int SectorsPerTrack(int headersFound, IReadOnlyDictionary<(int cyl, int head), ImdTrack>? scan, int heads, int bps, byte[]? boot)
    {
        if (scan == null || !scan.TryGetValue((0, 0), out var firstTrack) || firstTrack.SectorIds.Count == 0)
        {
            return headersFound;
        }
        int measured = firstTrack.SectorIds.Distinct().Count();
        var bootSector = boot != null && boot.Length >= 512 ? new Fs.BootSector(boot) : null;
        bool describesThisDisk = bootSector is { BpbLooksValid: true } && bootSector.BytesPerSector == bps && bootSector.Heads == heads;
        if (bootSector == null || !describesThisDisk)
        {
            return MostSectorsOfSimilarTracks(firstTrack, scan);
        }
        bool lastSectorSeen = scan.Values.Any(track => track.SectorIds.Contains(bootSector.SectorsPerTrack));
        return lastSectorSeen ? Math.Max(measured, bootSector.SectorsPerTrack) : measured;
    }

    /// <summary>
    /// Without a usable boot sector, another probed track can show sectors whose headers are damaged on track 0. It
    /// has to be recorded at the same rate and contain everything track 0 has; tracks past 79 may be leftovers.
    /// </summary>
    private static int MostSectorsOfSimilarTracks(ImdTrack firstTrack, IReadOnlyDictionary<(int cyl, int head), ImdTrack> scan) =>
        scan.Where(entry => entry.Key.cyl < 80 && entry.Value.RateKbps == firstTrack.RateKbps)
            .Select(entry => entry.Value.SectorIds.Distinct().ToList())
            .Where(ids => firstTrack.SectorIds.All(ids.Contains))
            .Max(ids => ids.Count);

    /// <summary>
    /// Počet stop podle souborového systému (BPB v boot sektoru), když BPB sedí s formátem; jinak beze změny.
    /// Víc než 80 stop zkracuje jen na stopy za 79 — nikdy pod 80. 40 stop (stopa 79 nešla přečíst) prodlouží
    /// na 80–84, když to BPB říká.
    /// </summary>
    public static int TracksOfFileSystem(int tracks, int heads, int spt, int bps, byte[]? boot)
    {
        if ((tracks <= 80 && tracks != 40) || boot == null || boot.Length < 512) return tracks;
        var bs = new Fs.BootSector(boot);
        if (bs.BytesPerSector != bps || bs.SectorsPerTrack != spt || bs.Heads != heads || bs.TotalSectors <= 0 || bs.TotalSectors % (spt * heads) != 0)
            return tracks;
        int fs = bs.TotalSectors / (spt * heads);
        if (tracks == 40) return fs is >= 80 and <= 84 ? fs : tracks;
        return fs >= 80 && fs < tracks ? fs : tracks;
    }

    /// <summary>
    /// Stopa z IMD souboru: čísla stop z hlaviček sektorů, data sektorů podle čísla sektoru, rychlost záznamu a čísla
    /// sektorů ze všech hlaviček (i opakovaných a nečitelných).
    /// </summary>
    public sealed record ImdTrack(List<int> CylinderIds, Dictionary<int, byte[]> Sectors, int RateKbps, List<int> SectorIds);

    /// <summary>
    /// Stopy IMD souboru (ImageDisk), jak ho zapisuje gw: čísla válců z hlaviček sektorů (mapa válců), data
    /// nečitelných sektorů chybí, ostatní podle čísla sektoru; rychlost záznamu. Vadný soubor = null.
    /// </summary>
    public static Dictionary<(int cyl, int head), ImdTrack>? ImdTracks(string path)
    {
        var imd = ReadImd(path);
        if (imd == null) return null;
        var result = new Dictionary<(int, int), ImdTrack>();
        foreach (var track in imd.Tracks)
        {
            var cylinderIds = track.CylinderMap?.Select(c => (int)c).ToList() ?? Enumerable.Repeat(track.Cylinder, track.Sectors.Length).ToList();
            var sectors = new Dictionary<int, byte[]>();
            for (int i = 0; i < track.Sectors.Length; i++)
            {
                var status = track.Sectors[i].Status;
                bool intact = status is Formats.ImdSectorStatus.Normal or Formats.ImdSectorStatus.DeletedMark;
                // a sector read twice: a damaged copy must not replace the good one
                if (intact || status != Formats.ImdSectorStatus.Unavailable && !sectors.ContainsKey(track.SectorIds[i]))
                {
                    sectors[track.SectorIds[i]] = track.Sectors[i].Data;
                }
            }
            result[(track.Cylinder, track.Head)] = new ImdTrack(cylinderIds, sectors, track.RateKbps, track.SectorIds.Select(id => (int)id).ToList());
        }
        return result;
    }

    /// <summary>Velikost sektoru z prvního záznamu stopy v IMD souboru (ImageDisk).</summary>
    public static int? ImdSectorSize(string path) => ReadImd(path)?.Tracks.FirstOrDefault()?.SectorSize;

    private static Formats.ImdFile? ReadImd(string path)
    {
        if (!File.Exists(path)) return null;
        try { return Formats.ImdFormat.Parse(File.ReadAllBytes(path)); }
        catch (InvalidDataException) { return null; }
    }

    // ------------------------------------------------------------------ čtení

    public sealed class ReadResult
    {
        public DiskImage Image { get; init; } = null!;
        public SurfaceMap Map { get; init; } = null!;
        public List<string> Warnings { get; } = new();
    }

    /// <summary>
    /// Reads the disk in two passes: every track once, then only the cylinders with missing sectors, this time with
    /// retries. gw does not say which sectors a retry found, but the difference between the passes does. The second
    /// pass also comes later, which itself helps some old disks.
    /// </summary>
    public ReadResult Read(GwFormat f, ProgressHandler? progress = null, CancellationToken ct = default, GwRetry retry = GwRetry.WhenSomethingWasRead)
    {
        string dir = TempDir();
        try
        {
            TrackActivity.Begin(f.Geometry, Tr.T("Čtení diskety (Greaseweazle)"));
            var (output, bytes) = ReadPass(f, dir, 0, null, Tr.T("Čtu"), progress, ct);
            var result = new ReadResult { Image = new DiskImage(f.Geometry, bytes), Map = output.BuildMap(f) };
            ReadMissingAgain(result, f, dir, retry, progress, ct);
            if (f.HasZones) AddTracksOfMissingSectors(result, f);
            if (TrackActivity.Current != null)
                for (long l = 0; l < f.Geometry.TotalSectors; l++)
                {
                    var (c, h, n) = result.Map.Chs(l);
                    var st = TrackActivity.FromSurface(result.Map[l]);
                    if (st != CellState.Untouched) TrackActivity.Sector(c, h, n - 1, st);
                    if (result.Map.Reasons.TryGetValue(l, out var why)) TrackActivity.Reason(c, h, n - 1, why);
                }
            if (bytes.Length != f.Geometry.SizeBytes)
                result.Warnings.Add(Tr.F("gw vrátil {0} B, formát má {1} B.", bytes.Length, f.Geometry.SizeBytes));
            result.Warnings.AddRange(output.Warnings.Take(10));
            return result;
        }
        finally { TryDelete(dir); TrackActivity.End(); }
    }

    /// <param name="cylinders">Null = the whole disk. gw always writes a whole image; tracks it did not read hold a filler.</param>
    private (GwOutput output, byte[] bytes) ReadPass(GwFormat f, string dir, int retries, IReadOnlyCollection<int>? cylinders, string verb,
                                                     ProgressHandler? progress, CancellationToken ct)
    {
        string file = Path.Combine(dir, (cylinders == null ? "disk" : "again") + f.ImageExt);
        var args = Common();
        args.AddRange(FormatArgs(f, dir));
        if (cylinders != null)
        {
            args.AddRange(new[] { "--tracks", "c=" + string.Join(",", cylinders) });
        }
        args.AddRange(new[] { "--retries", retries.ToString(), file });
        int tracks = (cylinders?.Count ?? f.Geometry.Tracks) * f.Geometry.Sides;
        var output = Run("read", args, tracks, progress, verb, ct, TrackPhase.Reading);
        if (!File.Exists(file)) throw new OperationException(Tr.T("Greaseweazle nevytvořil obraz diskety."));
        return (output, File.ReadAllBytes(file));
    }

    /// <summary>The second pass of <see cref="Read"/>: fills in the sectors it finds and marks them as weak.</summary>
    private void ReadMissingAgain(ReadResult result, GwFormat f, string dir, GwRetry retry, ProgressHandler? progress, CancellationToken ct)
    {
        var missing = result.Map.UnreadableLbas();
        long total = f.Geometry.TotalSectors;
        if (missing.Count == 0 || Retries == 0) return;
        if (missing.Count == total && retry != GwRetry.Always)
        {
            result.Warnings.Add(Tr.T("Nepřečetl se ani jeden sektor, opakované čtení jsem proto vynechal. Disketa má nejspíš jiný formát, než jakým ji čtu, nebo je smazaná či nenaformátovaná. Když na ní mají být data, zkus zálohu jako tok (.scp) nebo jinou mechaniku."));
            return;
        }
        if (retry == GwRetry.WhenMostWasRead && missing.Count > total / 2)
        {
            result.Warnings.Add(Tr.F("Napoprvé nešlo přečíst {0} z {1} sektorů. Disketa se má stejně smazat, opakované čtení jsem proto vynechal.", missing.Count, total));
            return;
        }

        var cylinders = f.Sectors().Where(s => missing.Contains(s.lba)).Select(s => s.cyl).Distinct().ToList();
        GwOutput output;
        byte[] bytes;
        try { (output, bytes) = ReadPass(f, dir, Retries, cylinders, Tr.T("Znovu čtu"), progress, ct); }
        catch (OperationException e)
        {
            result.Warnings.Add(Tr.F("Opakované čtení chybějících sektorů se nedokončilo, zůstává výsledek prvního čtení. {0}", e.Message));
            return;
        }
        var secondMap = output.BuildMap(f);
        var secondImage = new DiskImage(f.Geometry, bytes);
        int sectorSize = f.Geometry.BytesPerSector;
        foreach (long lba in missing.Where(lba => secondMap[lba] == SectorStatus.Ok))
        {
            Buffer.BlockCopy(secondImage.Data, (int)(lba * sectorSize), result.Image.Data, (int)(lba * sectorSize), sectorSize);
            result.Map[lba] = SectorStatus.Weak;
            result.Map.Reasons[lba] = Tr.T("napoprvé nešel přečíst, povedlo se to až při opakovaném čtení");
        }
    }

    /// <summary>The map has the same number of sectors on every track, so for a Mac disk it cannot show the right track.</summary>
    private static void AddTracksOfMissingSectors(ReadResult result, GwFormat f)
    {
        var missing = result.Map.UnreadableLbas();
        if (missing.Count == 0) return;
        var tracks = f.Sectors().Where(s => missing.Contains(s.lba)).Select(s => (s.cyl, s.head)).Distinct();
        result.Warnings.Add(Tr.F("Nečitelné sektory jsou na stopách (stopa.strana): {0}. Disketa Mac má na každé části jiný počet sektorů, čísla stop v mapě a v seznamu jsou proto jen přibližná.", GwWriteTest.TrackList(tracks)));
    }

    /// <summary>Záloha jako magnetický tok (.scp / .hfe / .raw) — uchová i kopírovací ochrany.</summary>
    public GwOutput ReadFlux(string outputPath, int revs, int tracks, ProgressHandler? progress = null, CancellationToken ct = default)
    {
        // HFE potřebuje znát rychlost záznamu (gw: „HFE: Requires bitrate to be specified“) — zjistí se ze stopy 0
        if (outputPath.EndsWith(".hfe", StringComparison.OrdinalIgnoreCase)) outputPath += "::bitrate=" + HfeBitrate(ct);
        var args = Common();
        args.AddRange(new[] { "--revs", revs.ToString(), "--tracks", $"c=0-{tracks - 1}", outputPath });
        TrackActivity.Begin(new DiskGeometry(tracks, 2, 1, 512), Tr.T("Čtení magnetického toku"));
        try { return Run("read", args, tracks * 2, progress, Tr.T("Čtu tok"), ct, TrackPhase.Reading); }
        finally { TrackActivity.End(); }
    }

    // ------------------------------------------------------------------ zápis

    private bool _writeBandwidthOk;

    /// <summary>
    /// Před zápisem změří propustnost USB (gw bandwidth). Když gw hlásí, že nestačí, nezapisuje se vůbec:
    /// zápis by se uprostřed stopy přerušil („Flux Underflow“) a stopu poškodil — stalo se na skutečné disketě.
    /// Měří se jednou za relaci.
    /// </summary>
    private void EnsureWriteBandwidth(CancellationToken ct)
    {
        if (_writeBandwidthOk) return;
        var lines = Bandwidth(ct);
        if (lines.Any(l => l.IndexOf("BELOW REQUIRED", StringComparison.OrdinalIgnoreCase) >= 0))
            throw new OperationException(Tr.T("Zápis jsem nezačal: USB mezi počítačem a Greaseweazle nestíhá (test propustnosti je pod minimem, které gw pro zápis potřebuje). Zápis by se uprostřed stopy přerušil a poškodil disketu. Zapoj Greaseweazle přímo do portu v počítači (zkus i USB 2.0), bez rozbočovače, krátkým kvalitním kabelem a zkus to znovu. Když nepomůže ani jiný kabel a port: u některých stolních PC s deskou AMD (AM5 — B650, X670, X870) USB řadič posílá data do pomalých USB zařízení jen zlomkem rychlosti; zápis pak jde jen z jiného počítače nebo přes přídavnou USB kartu do PCIe.")
                                         + "\n" + string.Join("\n", lines.Where(l => l.IndexOf("Bandwidth", StringComparison.OrdinalIgnoreCase) >= 0 || l.Contains("REQUIRED"))));
        _writeBandwidthOk = true;
    }

    public GwOutput Write(DiskImage img, GwFormat f, bool verify, ProgressHandler? progress = null, CancellationToken ct = default)
    {
        EnsureWriteBandwidth(ct);
        string dir = TempDir();
        try
        {
            string tmp = Path.Combine(dir, "disk" + f.ImageExt);
            var data = new byte[f.Geometry.SizeBytes];
            Buffer.BlockCopy(img.Data, 0, data, 0, (int)Math.Min(data.Length, img.Data.Length));
            File.WriteAllBytes(tmp, data);
            var args = Common();
            args.AddRange(FormatArgs(f, dir));
            if (!verify) args.Add("--no-verify");
            args.Add(tmp);
            TrackActivity.Begin(f.Geometry, Tr.T("Zápis na disketu (Greaseweazle)"));
            return Run("write", args, f.Geometry.TrackCount, progress, Tr.T("Zapisuji"), ct, TrackPhase.Writing,
                       verify ? CellState.Verified : CellState.Written);
        }
        finally { TryDelete(dir); TrackActivity.End(); }
    }

    /// <summary>The write test gives up after this many failed tracks: the disk is unusable and every failure costs seconds.</summary>
    public const int MaxFailedTracks = 20;

    /// <summary>
    /// Writes the whole disk with verification and goes on after a bad track. gw itself ends at the first track it
    /// cannot verify, so it is started again from the next one.
    /// </summary>
    public GwWriteTest WriteTest(DiskImage img, GwFormat f, ProgressHandler? progress = null, CancellationToken ct = default)
    {
        EnsureWriteBandwidth(ct);
        string dir = TempDir();
        try
        {
            var g = f.Geometry;
            string tmp = Path.Combine(dir, "disk" + f.ImageExt);
            var data = new byte[g.SizeBytes];
            Buffer.BlockCopy(img.Data, 0, data, 0, Math.Min(data.Length, img.Data.Length));
            File.WriteAllBytes(tmp, data);
            var formatArgs = FormatArgs(f, dir);
            var result = new GwWriteTest(g);
            TrackActivity.Begin(g, Tr.T("Zápis na disketu (Greaseweazle)"));

            var next = (cyl: 0, head: 0);
            while (next.cyl < g.Tracks && result.Failed.Count < MaxFailedTracks)
            {
                // gw takes a range of whole cylinders, so the second side of a half-done one is written on its own
                bool secondSideOnly = next.head > 0;
                var args = Common();
                args.AddRange(formatArgs);
                args.AddRange(new[] { "--tracks", secondSideOnly ? $"c={next.cyl}:h={next.head}" : $"c={next.cyl}-{g.Tracks - 1}", tmp });
                int tracksBefore = next.cyl * g.Sides + next.head;
                ProgressHandler? wholeDiskProgress = progress == null ? null : (done, _, text) => progress(Math.Min(tracksBefore + done, g.TrackCount), g.TrackCount, text);
                var output = Run("write", args, g.TrackCount, wholeDiskProgress, Tr.T("Zapisuji"), ct, TrackPhase.Writing, CellState.Verified, returnOnVerifyFailure: true);
                result.Add(output);

                if (output.VerifyFailed.Count > 0)
                {
                    var (cyl, head) = output.VerifyFailed.Last();
                    next = head + 1 < g.Sides ? (cyl, head + 1) : (cyl + 1, 0);
                }
                else
                {
                    next = secondSideOnly ? (next.cyl + 1, 0) : (g.Tracks, 0);
                }
            }
            return result;
        }
        finally { TryDelete(dir); TrackActivity.End(); }
    }

    /// <summary>Zápis hotového souboru, kterému gw rozumí sám (.scp, .hfe, .ipf, .raw, .adf, .d81 …).</summary>
    public GwOutput WriteFile(string path, GwFormat? f, bool verify, int totalTracks, ProgressHandler? progress = null, CancellationToken ct = default)
    {
        EnsureWriteBandwidth(ct);
        string dir = TempDir();
        try
        {
            var args = Common();
            if (f != null) args.AddRange(FormatArgs(f, dir));
            if (!verify) args.Add("--no-verify");
            args.Add(Path.GetFullPath(path));
            var g = f?.Geometry ?? new DiskGeometry(Math.Max(1, totalTracks / 2), 2, 1, 512);
            TrackActivity.Begin(g, Tr.T("Zápis na disketu (Greaseweazle)"));
            return Run("write", args, totalTracks, progress, Tr.T("Zapisuji"), ct, TrackPhase.Writing,
                       verify ? CellState.Verified : CellState.Written);
        }
        finally { TryDelete(dir); TrackActivity.End(); }
    }

    /// <summary>Aktualizace firmwaru Greaseweazle (gw update stáhne nejnovější firmware z GitHubu).</summary>
    public int UpdateFirmware(Action<string> onLine, CancellationToken ct = default)
    {
        var args = new List<string> { "update" };
        if (Device != null) { args.Add("--device"); args.Add(Device); }
        return _tool.Run(args, onLine, ct);
    }

    /// <summary>Verze firmwaru z „gw info“ (null = zařízení nenalezeno).</summary>
    public string? FirmwareVersion(CancellationToken ct = default)
    {
        foreach (var l in Info(ct))
        {
            var m = System.Text.RegularExpressions.Regex.Match(l, @"^\s*Firmware:\s*(.+)$");
            if (m.Success) return m.Groups[1].Value.Trim();
        }
        return null;
    }

    public GwOutput Erase(int tracks, ProgressHandler? progress = null, CancellationToken ct = default)
    {
        var args = Common();
        args.AddRange(new[] { "--tracks", $"c=0-{tracks - 1}" });
        TrackActivity.Begin(new DiskGeometry(tracks, 2, 1, 512), Tr.T("Mazání diskety"));
        try { return Run("erase", args, tracks * 2, progress, Tr.T("Mažu"), ct, TrackPhase.Erasing, CellState.Formatted); }
        finally { TrackActivity.End(); }
    }

    // ------------------------------------------------------------------ diagnostika mechaniky

    private static readonly System.Text.RegularExpressions.Regex PeriodRx = new(@"Period:\s*([\d.]+)\s*ms");
    private static readonly System.Text.RegularExpressions.Regex PinRx = new(@"^Pin\s+\d+\s+is\s+(Low|High)");

    /// <summary>gw rpm --nr N: doba každé otáčky v ms (souhrn za „***“ se přeskočí).</summary>
    public void Rpm(int count, Action<double> onRevolutionMs, CancellationToken ct = default)
    {
        var args = new List<string> { "rpm" };
        args.AddRange(Common());
        args.AddRange(new[] { "--nr", count.ToString() });
        var output = new GwOutput();
        bool summary = false;
        int code = _tool.Run(args, line =>
        {
            output.Feed(line);
            if (line.StartsWith("***")) summary = true;
            if (!summary && ParsePeriodMs(line) is double ms) onRevolutionMs(ms);
        }, ct);
        if (code != 0 || output.Fatal != null)
            throw new OperationException("Greaseweazle: " + Explain(output.Fatal ?? output.Lines.LastOrDefault(l => l.Trim().Length > 0) ?? Tr.F("gw skončil s kódem {0}", code)));
    }

    public static double? ParsePeriodMs(string line)
    {
        var m = PeriodRx.Match(line);
        return m.Success && double.TryParse(m.Groups[1].Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double v) ? v : null;
    }

    /// <summary>Přesun hlavy na stopu (gw seek).</summary>
    public void Seek(int cyl, CancellationToken ct = default)
    {
        var a = Common();
        a.Add("--force");
        a.Add(cyl.ToString());
        Run("seek", a, 1, null, "", ct);
    }

    /// <summary>
    /// Which of the drive letters answer: moves the head to track 0, which fails when no drive is there or it has no power.
    /// </summary>
    /// <exception cref="OperationException">The Greaseweazle itself does not work.</exception>
    public static List<string> AnsweringDrives(GwTool tool, string? device, IEnumerable<string> letters, CancellationToken ct = default)
    {
        var answering = new List<string>();
        foreach (string letter in letters)
        {
            try
            {
                new GwSession(tool, device, letter).Seek(0, ct);
                answering.Add(letter);
            }
            catch (OperationException e) when (IsTrackZeroMissing(e.Message.ToLowerInvariant())) { }
        }
        return answering;
    }

    /// <summary>Úroveň vývodu rozhraní (gw pin get): true = vysoká (5 V), false = nízká, null = nejde přečíst.</summary>
    public bool? Pin(int pin, CancellationToken ct = default)
    {
        var args = new List<string> { "pin", "get" };
        args.AddRange(Common());
        args.Add(pin.ToString());
        bool? level = null;
        _tool.Run(args, line => level ??= ParsePin(line), ct);
        return level;
    }

    public static bool? ParsePin(string line)
    {
        var m = PinRx.Match(line.Trim());
        return m.Success ? m.Groups[1].Value == "High" : null;
    }

    /// <summary>Propustnost USB (gw bandwidth) — řádky výpisu.</summary>
    public List<string> Bandwidth(CancellationToken ct = default)
    {
        var args = new List<string> { "bandwidth" };
        if (Device != null) { args.Add("--device"); args.Add(Device); }
        var lines = new List<string>();
        var output = new GwOutput();
        int code = _tool.Run(args, l => { output.Feed(l); if (l.Trim().Length > 0) lines.Add(l.Trim()); }, ct);
        if (code != 0 || output.Fatal != null)
            throw new OperationException("Greaseweazle: " + Explain(output.Fatal ?? lines.LastOrDefault() ?? Tr.F("gw skončil s kódem {0}", code)));
        return lines;
    }

    /// <summary>Rychlost záznamu v kbit/s podle stopy 0: HD 500, DD 250 (délka bitové buňky z histogramu toku).</summary>
    private int HfeBitrate(CancellationToken ct)
    {
        string dir = TempDir();
        try
        {
            string scp = Path.Combine(dir, "t0.scp");
            ReadTrackFlux(scp, 0, 0, 1, ct);
            double? cell = App.FluxRescue.CellUs(Formats.ScpFile.Load(scp).FluxUs(0, 0));
            if (cell == null)
                throw new OperationException(Tr.T("Pro HFE potřebuji znát hustotu diskety, ale stopa 0 je prázdná nebo nečitelná. Ulož zálohu toku jako .scp — ta hustotu nepotřebuje."));
            return cell.Value < 1.5 ? 500 : 250;
        }
        finally { TryDelete(dir); }
    }

    /// <summary>Magnetický tok jedné stopy do souboru .scp (pro histogram).</summary>
    public void ReadTrackFlux(string outputPath, int cyl, int head, int revs, CancellationToken ct = default)
    {
        var args = Common();
        args.AddRange(new[] { "--revs", revs.ToString(), "--tracks", $"c={cyl}:h={head}", outputPath });
        Run("read", args, 1, null, "", ct);
    }

    /// <summary>Čištění hlavy čisticí disketou (gw clean).</summary>
    public void Clean(int cyls, int passes, CancellationToken ct = default)
    {
        var a = Common();
        a.AddRange(new[] { "--cyls", cyls.ToString(), "--passes", passes.ToString() });
        Run("clean", a, 1, null, "", ct);
    }

    /// <summary>Jedno čtení jedné stopy bez opakování: výsledek a čísla sektorů, které chyběly (podle souhrnu gw).</summary>
    public (GwTrackRead? read, List<int> failed) ReadOneTrack(GwFormat f, int cyl, int head, CancellationToken ct = default)
    {
        string dir = TempDir();
        try
        {
            var args = Common();
            args.AddRange(FormatArgs(f, dir));
            args.AddRange(new[] { "--tracks", $"c={cyl}:h={head}", "--retries", "0", Path.Combine(dir, "track" + f.ImageExt) });
            var output = Run("read", args, 1, null, "", ct);
            output.FinalReads().TryGetValue((cyl, head), out var read);
            return (read, MissingSectors(output, cyl, head));
        }
        finally { TryDelete(dir); }
    }

    /// <summary>Čísla sektorů označená v souhrnu gw jako chybějící ('X') pro danou stopu.</summary>
    public static List<int> MissingSectors(GwOutput o, int cyl, int head)
    {
        var list = new List<int>();
        int col = o.SummaryCyls.IndexOf(cyl);
        if (col < 0) return list;
        foreach (var kv in o.Summary.Where(k => k.Key.head == head).OrderBy(k => k.Key.sector))
            if (col < kv.Value.Length && kv.Value[col] == 'X') list.Add(kv.Key.sector);
        return list;
    }

    private static void TryDelete(string dir)
    {
        try { Directory.Delete(dir, true); } catch { }
    }
}
