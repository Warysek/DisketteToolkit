using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using AtariFloppy.Core;
using AtariFloppy.Core.Analysis;
using AtariFloppy.Core.App;
using AtariFloppy.Core.Drives;
using AtariFloppy.Core.Drives.Diag;
using AtariFloppy.Core.Drives.Fdraw;
using AtariFloppy.Core.Drives.Gw;
using AtariFloppy.Core.Drives.Windows;
using AtariFloppy.Core.Formats;
using AtariFloppy.Core.Fs;
using AtariFloppy.Core.Fs.Amiga;
using AtariFloppy.Core.I18n;
using AtariFloppy.Gui.Dialogs;

namespace AtariFloppy.Gui;

/// <summary>Co úloha potřebuje od okna: výpis, dotazy, průběh, zrušení.</summary>
internal interface IJobHost
{
    void Log(string text, LogKind kind = LogKind.Info);
    /// <summary>Dotaz Ano/Ne — volá se z vlákna úlohy, okno ho zobrazí ve svém vlákně.</summary>
    bool Confirm(string text, bool danger = false);
    /// <summary>Zeptá se, kam uložit soubor (null = uživatel zrušil).</summary>
    string? AskSavePath(string title, string suggestedPath);
    void Progress(int done, int total, string text);
    /// <summary>Okénko s velkým číslem (živé otáčky); value = null okénko zavře. grade 0 = dobře, 1 = seřídit, 2 = špatně.</summary>
    void Gauge(string? value, string detail = "", int grade = 0);
    /// <summary>Otevře okno s histogramem toku (soubor .scp).</summary>
    void ShowHistogram(string scpPath, int cyl, int head);
    /// <summary>Shows the result of comparing a disk or image with an image (firstImage = the image the sector viewer opens).</summary>
    void ShowComparison(ImageComparison comparison, DiskImage firstImage);
    CancellationToken Token { get; }
    DeviceFactory Factory { get; }
    AppSettings Settings { get; }
}

internal enum LogKind { Info, Dim, Ok, Warn, Error, Title }

/// <summary>
/// Operace s disketou pro okno — stejná logika jako příkazová řádka (bezpečnostní kontroly, zálohy),
/// jen místo výpisu do konzole mluví přes <see cref="IJobHost"/>. Běží ve vlákně na pozadí.
/// </summary>
internal sealed class Jobs
{
    private readonly IJobHost _h;
    public Jobs(IJobHost host) => _h = host;

    private void Title(string t) => _h.Log(t, LogKind.Title);
    private void Info(string t) => _h.Log(t);
    private void Dim(string t) => _h.Log(t, LogKind.Dim);
    private void Ok(string t) => _h.Log(t, LogKind.Ok);
    private void Warn(string t) => _h.Log(t, LogKind.Warn);
    private void Err(string t) => _h.Log(t, LogKind.Error);
    private CancellationToken Ct => _h.Token;
    private ProgressHandler P => _h.Progress;

    // ================================================================ čtení

    /// <summary>Záloha diskety do obrazu; vrátí, kam se opravdu uložila (neúplná záloha dostane jiný název).</summary>
    /// <param name="autoExtension">Příponu vybrat podle přečtené diskety (rychlá záloha: .st / .adf / .img).</param>
    public string ReadDisk(DetectedDrive d, string output, SideMode sides, bool autoExtension = false)
    {
        if (WriteProtectTip.TakeOnce() is string tip) Dim(tip);
        if (d.Kind == DriveKind.Greaseweazle) return GwRead(d, output, autoExtension);
        Title(Tr.F("Záloha diskety z {0} do {1}", d.Id, Path.GetFileName(output)));
        using var dev = _h.Factory.OpenForRead(d, write: false);
        var result = new OperationResult();
        var img = DiskOperations.ReadDisk(dev, sides, result, P, Ct);
        if (autoExtension) output = Path.ChangeExtension(output, Backups.Extension(img));
        Report(result);
        RecordRead(d, img, result.BadSectors.Count, result.BadSectors.Count(b => b.Side == 0), result.BadSectors.Count(b => b.Side == 1),
                   !result.BadSectors.Any(b => b.Track == 0 && b.Side == 0 && b.Sector == 1));
        var rec = new BackupRecord
        {
            Drive = DriveText(d),
            Method = (dev is FdrawDevice f ? Tr.F("fdrawcmd.sys, řadič {0}", f.Controller) : Tr.T("ovladač Windows"))
                     + Tr.F(", až {0} pokusy na stopu i na sektor", DiskOperations.Retries),
            Format = img.Geometry.ToString(),
        };
        rec.Missing.AddRange(result.BadSectors.Select(b => b.ToString()));
        var unreadable = BadSector.ToLbas(result.BadSectors, img.Geometry);
        return SaveBackup(output, rec, p => ImageFile.Save(img, p, unreadable), img.Geometry.ToString());
    }

    /// <summary>Rychlá záloha: bez ptaní do složky záloh, název z mechaniky a času, přípona podle diskety.</summary>
    public string QuickBackup(DetectedDrive d) =>
        ReadDisk(d, Backups.SuggestPath(null, Backups.DriveTag(d), _h.Settings.BackupFolder), SideMode.Auto, autoExtension: true);

    private static string DriveText(DetectedDrive d) => $"{d.Id} — {d.Name} ({d.KindText})";

    /// <summary>Uloží zálohu se záznamem a součty (<see cref="Backups.Finish"/>) a vypíše, jak dopadla.</summary>
    private string SaveBackup(string output, BackupRecord rec, Action<string> save, string what)
    {
        var s = Backups.Finish(output, rec, save);
        if (rec.Complete) Ok(Tr.F("Uloženo: {0} ({1})", s.Path, what));
        else Warn(Tr.F("Záloha je NEÚPLNÁ: {0} sektorů se nepřečetlo a na jejich místě v obrazu nejsou původní data. Proto je uložená pod názvem s „{1}“: {2}",
                       rec.Missing.Count, Backups.IncompleteTag, s.Path));
        Dim("MD5 " + s.Sums.Md5);
        Dim("SHA-1 " + s.Sums.Sha1);
        Dim("SHA-256 " + s.Sums.Sha256);
        if (s.LogPath != null) Dim(Tr.F("Záznam o záloze: {0}", Path.GetFileName(s.LogPath)));
        else Warn(Tr.F("Záznam o záloze ({0}) se nepodařilo uložit.", Path.GetFileName(BackupRecord.LogPath(s.Path))));
        return s.Path;
    }

    /// <summary>
    /// Hromadná záloha: disketu po disketě do číslovaných souborů (hra-001.st, hra-002.st…). Po každé se zeptá
    /// na další; stejnou disketu dvakrát po sobě (nevyměněnou) neuloží.
    /// </summary>
    public void BatchRead(DetectedDrive d, string firstPath)
    {
        string path = Backups.FirstBatchPath(firstPath);
        string? lastHash = null;
        int saved = 0;
        while (true)
        {
            Ct.ThrowIfCancellationRequested();
            try
            {
                string file = ReadDisk(d, path, SideMode.Auto);
                string? hash = DeviceFactory.IsFlux(file) ? null : Sha256(file);
                if (hash != null && hash == lastHash)
                {
                    File.Delete(file);
                    File.Delete(BackupRecord.LogPath(file));
                    Warn(Tr.F("Disketa je stejná jako předchozí — nejspíš nebyla vyměněná. Soubor {0} jsem proto smazal.", Path.GetFileName(file)));
                }
                else
                {
                    lastHash = hash;
                    saved++;
                    path = Backups.NextBatchPath(path);
                }
            }
            catch (Exception e) when (e is OperationException || e is SectorIOException)
            {
                Err(e.Message);
            }
            if (!_h.Confirm(Tr.F("Uloženo disket: {0}. Vlož další disketu a klikni na Ano — uloží se jako {1}.\n\nNe = konec hromadné zálohy.", saved, Path.GetFileName(path))))
                break;
        }
        Ok(Tr.F("Hromadná záloha skončila. Uložených disket: {0}, složka {1}.", saved, Path.GetDirectoryName(Path.GetFullPath(path))));
    }

    /// <summary>
    /// Záchrana vadné diskety: přečte ji do obrazu, chybějící sektory zkouší znovu (až „tries“×) a stav uloží
    /// vedle obrazu. Další spuštění se stejným souborem — klidně v jiné mechanice — čte jen chybějící sektory.
    /// </summary>
    private static string OtherDiskMessage => Tr.T("V mechanice je jiná disketa, než jakou obraz zachraňuje (boot sektor nesouhlasí). Vlož původní disketu, nebo zachraňuj do nového souboru.");

    public void RescueDisk(DetectedDrive d, string path, int tries, bool vote)
    {
        if (DeviceFactory.IsFlux(path)) throw new OperationException(Tr.T("Záchrana ukládá obraz sektorů (.st, .msa, .img, .adf) — ne tok."));
        Title(Tr.F("Záchrana vadné diskety z {0} do {1}", d.Id, Path.GetFileName(path)));
        DiskImage? img = null;
        RescueState? st = null;
        if (File.Exists(path) && File.Exists(RescueState.SidecarPath(path)))
        {
            img = ImageFile.Load(path).Image ?? throw new OperationException(Tr.T("Obraz nejde načíst."));
            st = RescueState.Load(path, img.Geometry)!;
            Info(Tr.F("Pokračuji v záchraně: chybí ještě {0} sektorů, z toho poskládaných hlasováním {1}.", st.Missing.Count, st.Voted.Count));
            if (st.Missing.Count == 0) { Ok(Tr.T("Všechny sektory už jsou přečtené.")); return; }
        }
        else if (File.Exists(path))
            Warn(Tr.T("Soubor už existuje, ale není to rozpracovaná záchrana — přepíšu ho."));

        int recovered = 0, stillCrc = 0;
        try
        {
            if (d.Kind == DriveKind.Greaseweazle)
            {
                var gw = _h.Factory.OpenGw(d, Ct);
                var fmt = img != null ? GwFormat.ForImage(img) : GwProbe(gw, null);
                gw.Retries = Math.Max(3, Math.Min(tries, 30));
                var r = gw.Read(fmt, P, Ct);
                if (img == null)
                {
                    img = r.Image;
                    st = new RescueState(img.Geometry);
                    for (long l = 0; l < img.Geometry.TotalSectors; l++)
                        if (r.Map[l] is not (SectorStatus.Ok or SectorStatus.Weak)) st.Missing.Add(l);
                }
                else
                {
                    if (!Equals(r.Image.Geometry, img.Geometry)) throw new OperationException(Tr.F("Disketa má jiný formát ({0}) než rozpracovaný obraz ({1}).", r.Image.Geometry, img.Geometry));
                    var boot = r.Map[0] is SectorStatus.Ok or SectorStatus.Weak ? r.Image.Data.Take(img.Geometry.BytesPerSector).ToArray() : null;
                    if (!Rescue.SameDisk(img, st!, boot)) throw new OperationException(OtherDiskMessage);
                    foreach (long l in st!.Missing.ToList())
                        if (r.Map[l] is SectorStatus.Ok or SectorStatus.Weak)
                        {
                            Buffer.BlockCopy(r.Image.Data, (int)(l * img.Geometry.BytesPerSector), img.Data, (int)(l * img.Geometry.BytesPerSector), img.Geometry.BytesPerSector);
                            st.Missing.Remove(l);
                            st.Voted.Remove(l);
                            recovered++;
                        }
                }
                if (vote) Dim(Tr.T("Skládání z vadných čtení přes Greaseweazle zatím není — jen opakované čtení (gw zkouší každou stopu znovu)."));
                LogGwRpm(gw);
            }
            else
            {
                using var dev = _h.Factory.OpenForRead(d, write: false);
                if (img == null)
                {
                    var result = new OperationResult();
                    img = DiskOperations.ReadDisk(dev, SideMode.Auto, result, P, Ct);
                    st = new RescueState(img.Geometry);
                    foreach (var b in result.BadSectors) st.Missing.Add(img.Geometry.Lba(b.Track, b.Side, b.Sector - 1));
                    Report(result);
                }
                else
                {
                    dev.RefreshMedia();
                    var mg = dev.MediaGeometry;
                    if (mg == null || mg.SectorsPerTrack != img.Geometry.SectorsPerTrack || mg.BytesPerSector != img.Geometry.BytesPerSector)
                        throw new OperationException(Tr.F("Disketa v mechanice má jiný formát ({0}) než rozpracovaný obraz ({1}).", mg?.ToString() ?? Tr.T("nerozpoznaný"), img.Geometry));
                    byte[]? boot = null;
                    try { boot = dev.ReadSectors(0, 1); } catch (SectorIOException) { }
                    if (!Rescue.SameDisk(img, st!, boot)) throw new OperationException(OtherDiskMessage);
                }
                if (st!.Missing.Count > 0)
                {
                    Info(Tr.F("Zkouším {0} chybějících sektorů znovu, každý až {1}×.", st.Missing.Count, tries));
                    Rescue.ShowState(st, Tr.T("Záchrana vadné diskety"));
                    try
                    {
                        var rr = Rescue.RetryMissing(dev, img, st, tries, vote, P, Ct);
                        recovered += rr.Recovered;
                        stillCrc = rr.StillCrc;
                        if (rr.VoteUnavailable) Dim(Tr.T("Skládání z vadných čtení umí jen interní mechanika s fdrawcmd.sys — tady jen opakované čtení."));
                        if (rr.NewlyVoted > 0) Warn(Tr.F("Poskládáno hlasováním z vadných čtení: {0} sektorů, nejistých bitů celkem {1}.", rr.NewlyVoted, rr.UncertainBits));
                        else if (vote && !rr.VoteUnavailable && st.Missing.Count > 0)
                            Dim(Tr.T("Z vadných čtení se nic poskládat nedalo — ovladač při chybě nejspíš data nevrací (neověřeno, pošli prosím výpis)."));
                    }
                    finally { TrackActivity.End(); }
                }
            }
        }
        finally
        {
            if (img != null && st != null)
            {
                ImageFile.Save(img, path, st.Missing);
                st.History.Add(Tr.F("{0:yyyy-MM-dd HH:mm} {1} ({2}): doplněno {3}, chybí {4}, poskládáno {5}", DateTime.Now, d.Id, d.Name, recovered, st.Missing.Count, st.Voted.Count));
                if (st.Missing.Count == 0) File.Delete(RescueState.SidecarPath(path));
                else st.Save(path);
            }
        }
        // do historie čtení záchranu nezapisujeme: chybějící sektory jsou součet přes všechny mechaniky
        if (recovered > 0) Ok(Tr.F("Doplněno sektorů: {0}.", recovered));
        if (st!.Missing.Count == 0) { Ok(Tr.F("Celá disketa je zachráněná: {0}", path)); return; }
        Warn(Tr.F("Chybí ještě {0} sektorů (z {1}). Obraz je uložený: {2}", st.Missing.Count, img!.Geometry.TotalSectors, path));
        if (st.Voted.Count > 0) Warn(Tr.F("{0} z nich je v obrazu poskládaných hlasováním — nejpravděpodobnější obsah, ale neověřený.", st.Voted.Count));
        // má smysl další mechanika? — podle druhu chyby (CRC = data tam jsou) a podle toho, jestli pokus něco přidal
        if (d.Kind == DriveKind.Greaseweazle)
            Info(Tr.T("Jestli pomůže další mechanika, nejlíp řekne tok: ulož disketu jako .scp, otevři ho přes Otevřít obraz… a klikni na Záchrana sektorů…"));
        else
        {
            if (stillCrc > 0) Info(Tr.F("{0} sektorů se čte s chybou kontrolního součtu — data tam jsou, jen slabá; další pokusy nebo jiná mechanika je může přečíst.", stillCrc));
            if (st.Missing.Count > stillCrc) Info(Tr.F("{0} sektorů mechanika vůbec nenašla (chybí nebo je poškozená hlavička) — šance je menší.", st.Missing.Count - stillCrc));
        }
        if (recovered == 0 && st.History.Count >= 2 && stillCrc == 0)
            Warn(Tr.T("Tenhle pokus nepřidal ani jeden sektor. Pokud nepomohla ani předchozí mechanika, je disketa v těchto místech nejspíš nezachranitelná."));
        else
            Info(Tr.T("Vlož disketu do jiné mechaniky (nebo vyčisti hlavu) a spusť Záchranu znovu se stejným souborem — přečtou se jen chybějící sektory."));
    }

    /// <summary>
    /// Záchrana sektorů z uložených toků (.scp): převod vlastním dekodérem, sektory z více souborů (mechanik)
    /// se doplňují. Výsledek je obraz + seznam chybějících sektorů, takže Záchrana vadné diskety může
    /// pokračovat s disketou v mechanice. Když obraz už je rozpracovaná záchrana, doplní jen chybějící.
    /// </summary>
    public void RescueFromFlux(IList<string> scpFiles, string path)
    {
        if (DeviceFactory.IsFlux(path)) throw new OperationException(Tr.T("Záchrana ukládá obraz sektorů (.st, .msa, .img, .adf) — ne tok."));
        Title(Tr.F("Záchrana sektorů z toku do {0}", Path.GetFileName(path)));
        foreach (var f in scpFiles) Dim(f);
        DiskImage? img = null;
        RescueState? st = null;
        if (File.Exists(path) && File.Exists(RescueState.SidecarPath(path)))
        {
            img = ImageFile.Load(path).Image ?? throw new OperationException(Tr.T("Obraz nejde načíst."));
            st = RescueState.Load(path, img.Geometry)!;
            Info(Tr.F("Pokračuji v záchraně: chybí ještě {0} sektorů, z toho poskládaných hlasováním {1}.", st.Missing.Count, st.Voted.Count));
            if (st.Missing.Count == 0) { Ok(Tr.T("Všechny sektory už jsou přečtené.")); return; }
        }
        else if (File.Exists(path))
            Warn(Tr.T("Soubor už existuje, ale není to rozpracovaná záchrana — přepíšu ho."));

        FluxRescueResult r;
        try { r = FluxRescue.Run(scpFiles, img?.Geometry, P, Ct); }
        finally { TrackActivity.End(); }

        int recovered;
        if (img == null)
        {
            img = new DiskImage(r.Geometry);
            recovered = r.FillImage(img);
            st = new RescueState(img.Geometry);
            foreach (long l in r.MissingLbas()) st.Missing.Add(l);
            Info(Tr.F("Formát podle sektorů v toku: {0}", r.Geometry));
        }
        else
        {
            recovered = r.FillImage(img, st!.Missing);
            var missing = new HashSet<long>(r.MissingLbas());
            foreach (long l in st!.Missing.ToList())
                if (!missing.Contains(l)) { st.Missing.Remove(l); st.Voted.Remove(l); }
        }
        for (int i = 0; i < scpFiles.Count; i++)
        {
            int n = r.FromFile[i] + r.Sectors.Values.Count(v => v.file == i && v.variant > 0);
            Info(i == 0 ? Tr.F("{0}: {1} sektorů", Path.GetFileName(scpFiles[i]), n)
                        : Tr.F("{0}: navíc {1} sektorů, které v předchozích souborech nebyly", Path.GetFileName(scpFiles[i]), n));
        }
        if (r.FromVariants > 0) Info(Tr.F("Z toho {0} sektorů přibylo až s jiným nastavením převodu toku.", r.FromVariants));

        ImageFile.Save(img, path, st!.Missing);
        st.History.Add(Tr.F("{0:yyyy-MM-dd HH:mm} z toku ({1}): doplněno {2}, chybí {3}", DateTime.Now, string.Join(", ", scpFiles.Select(Path.GetFileName)), recovered, st.Missing.Count));
        if (st.Missing.Count == 0) File.Delete(RescueState.SidecarPath(path));
        else st.Save(path);

        if (st.Missing.Count == 0) { Ok(Tr.F("Celá disketa je zachráněná: {0}", path)); return; }
        Warn(Tr.F("Chybí ještě {0} sektorů (z {1}). Obraz je uložený: {2}", st.Missing.Count, img.Geometry.TotalSectors, path));
        // rada jen k sektorům, které pořád chybí (u pokračující záchrany mohly ostatní přijít dřív)
        foreach (var key in r.Missing.Keys.ToList())
            if (key.c >= img.Geometry.Tracks || key.h >= img.Geometry.Sides || !st.Missing.Contains(img.Geometry.Lba(key.c, key.h, key.r - 1)))
                r.Missing.Remove(key);
        var (advice, _) = r.Advice(scpFiles.Count);
        foreach (var (warn, text) in advice) if (warn) Warn(text); else Info(text);
    }

    private static string Sha256(string file)
    {
        using var sha = System.Security.Cryptography.SHA256.Create();
        using var f = File.OpenRead(file);
        return BitConverter.ToString(sha.ComputeHash(f));
    }

    private string GwRead(DetectedDrive d, string output, bool autoExtension)
    {
        var gw = _h.Factory.OpenGw(d, Ct);
        Title(Tr.F("Čtení diskety přes {0} do {1}", d.Name, Path.GetFileName(output)));
        string method = Tr.F("Greaseweazle (gw.exe: {0})", d.GwToolPath ?? "gw");
        if (DeviceFactory.IsFlux(output))
        {
            int tracks = _h.Settings.Drive.FluxTracks ?? 82, revs = _h.Settings.Drive.Revs;
            Info(Tr.F("Záloha jako magnetický tok, {0} stop, {1} otáčky na stopu — uchová i kopírovací ochrany.", tracks, revs));
            string full = Path.GetFullPath(output);
            DateTime? before = File.Exists(full) ? File.GetLastWriteTimeUtc(full) : null;
            try { gw.ReadFlux(full, revs, tracks, P, Ct); }
            catch
            {
                // přerušené čtení: rozpracovaný soubor nesmí zůstat pod běžným názvem
                if (File.Exists(full) && File.GetLastWriteTimeUtc(full) != before)
                {
                    string inc = Backups.IncompletePath(full);
                    File.Move(full, inc);
                    Warn(Tr.F("Čtení toku se nedokončilo — rozpracovaný soubor jsem přejmenoval na {0}.", Path.GetFileName(inc)));
                }
                throw;
            }
            var frec = new BackupRecord { Drive = DriveText(d), Method = method, Format = Tr.F("magnetický tok, {0} stop, {1} otáčky na stopu", tracks, revs) };
            string saved = SaveBackup(full, frec, _ => { }, Tr.F("{0} KB", new FileInfo(full).Length / 1024));
            LogGwRpm(gw);
            return saved;
        }
        var fmt = GwProbe(gw, null);
        var r = gw.Read(fmt, P, Ct);
        ShowSurface(r.Map, r.Warnings);
        if (FormatMismatch.Check(r.Image.BootSector, r.Image.Geometry) is { } mismatch) Warn(mismatch);
        LogGwRpm(gw);
        RecordRead(d, r.Image, r.Map);
        if (autoExtension) output = Path.ChangeExtension(output, Backups.Extension(r.Image));
        var rec = new BackupRecord { Drive = DriveText(d), Method = method + Tr.F(", až {0} pokusy na stopu", gw.Retries), Format = fmt.ToString() };
        for (long l = 0; l < r.Map.Geometry.TotalSectors; l++)
        {
            if (r.Map[l] is SectorStatus.Ok or SectorStatus.Weak) continue;
            var (t, s, n) = r.Map.Chs(l);
            rec.Missing.Add(Tr.F("stopa {0}, strana {1}, sektor {2}: {3}", t, s, n,
                                 r.Map.Reasons.TryGetValue(l, out var why) ? why : Tr.T("Greaseweazle nepotvrdil, že se přečetl")));
        }
        int weak = r.Map.Count(SectorStatus.Weak);
        if (weak > 0) rec.Notes.Add(Tr.F("{0} sektorů se přečetlo až na opakovaný pokus — disketa tam slábne.", weak));
        var unreadable = r.Map.UnreadableLbas();   // map and image come from the same format geometry
        return SaveBackup(output, rec, p => ImageFile.Save(r.Image, p, unreadable), fmt.ToString());
    }

    private GwFormat GwProbe(GwSession gw, FormatProfile? profile)
    {
        if (profile != null)
            return GwFormat.ForProfile(profile) ?? throw new OperationException(Tr.F("{0}: tento formát přes Greaseweazle zatím nepodporuji.", profile.Title));
        _h.Progress(0, 1, Tr.T("Rozpoznávám formát diskety…"));
        var probe = gw.Probe(P, Ct);
        _h.Log(Tr.F("Rozpoznaný formát: {0}", probe.Summary), probe.Format != null ? LogKind.Info : LogKind.Warn);
        return probe.Format ?? throw new OperationException(Tr.T("Formát diskety se nepodařilo rozpoznat. Zkus zálohu jako magnetický tok (.scp)."));
    }

    // ================================================================ zápis

    public void WriteImage(DetectedDrive d, string path, bool format, bool verify)
    {
        if (d.Kind == DriveKind.Greaseweazle) { GwWrite(d, path, verify); return; }
        var loaded = ImageFile.Load(path);
        var img = loaded.Image ?? throw new OperationException(loaded.NotLoadedReason ?? Tr.T("Obraz nejde načíst."));
        Title(Tr.F("Zápis {0} na {1}", Path.GetFileName(path), d.Id));
        LoadWarnings(loaded);
        if (loaded.IsAmiga)
            throw new OperationException(Tr.T("Amiga disketu umí zapsat jen Greaseweazle — PC ani USB mechanika neumí celostopý zápis Amigy. Ulož ji jako obraz .ADF (Gotek, emulátor)."));
        WriteImageData(d, img, format, verify);
    }

    /// <summary>Zápis obrazu z paměti (hotový obraz nebo vytvořená spouštěcí disketa).</summary>
    private bool WriteImageData(DetectedDrive d, DiskImage img, bool format, bool verify)
    {
        Info(Tr.F("Obraz: {0}", img.Geometry));
        if (d.Kind == DriveKind.Greaseweazle)
        {
            var gw = _h.Factory.OpenGw(d, Ct);
            var fmt = GwFormat.ForImage(img);
            Info(Tr.F("Formát zápisu: {0}", fmt));
            var w = gw.Write(img, fmt, verify, P, Ct);
            Ok(Tr.F("Zapsáno stop: {0}", w.Written.Count) + (verify ? Tr.T(", ověřeno.") : "."));
            return true;
        }
        if (FileSystemDetector.Detect(img.Data).Kind == FsKind.Amiga)
            throw new OperationException(Tr.T("Amiga disketu umí zapsat jen Greaseweazle — PC ani USB mechanika neumí celostopý zápis Amigy. Ulož ji jako obraz .ADF (Gotek, emulátor)."));
        using var dev = _h.Factory.OpenForGeometry(d, img.Geometry);
        if (dev is FdrawDevice && !format && dev.MediaGeometry != img.Geometry)
        {
            Dim(Tr.T("Disketa má jiný formát než obraz — naformátuji ji na formát obrazu."));
            format = true;
        }
        var result = new OperationResult();
        DiskOperations.WriteImage(dev, img, format, verify, result, P, Ct);
        Report(result);
        if (result.Success) Ok(verify ? Tr.T("Zápis dokončen, kontrola v pořádku.") : Tr.T("Zápis dokončen."));
        else Err(Tr.T("Zápis dokončen s chybami — disketa nejspíš není v pořádku."));
        return result.Success;
    }

    /// <summary>Obraz se načetl jen zčásti (poškozený DMS…) — patří do výpisu.</summary>
    private void LoadWarnings(LoadedImage loaded)
    {
        foreach (var w in loaded.Warnings) Warn(w);
        if (loaded.DefectiveSectors > 0)
            Warn(Tr.F("Disketa (PC řadič) neumí zapsat chybu dat ani smazanou značku: {0} nenormálních sektorů se zapíše jako normální — nečitelné s nulami, ostatní s daty z obrazu.", loaded.DefectiveSectors));
    }

    private void GwWrite(DetectedDrive d, string path, bool verify)
    {
        var gw = _h.Factory.OpenGw(d, Ct);
        Title(Tr.F("Zápis {0} přes {1}", Path.GetFileName(path), d.Name));
        if (DeviceFactory.IsFlux(path))
        {
            var o = gw.WriteFile(path, null, verify, 168, P, Ct);
            Ok(Tr.F("Zapsáno stop: {0}", o.Written.Count));
            return;
        }
        var loaded = ImageFile.Load(path);
        var img = loaded.Image ?? throw new OperationException(loaded.NotLoadedReason ?? Tr.T("Obraz nejde načíst."));
        LoadWarnings(loaded);
        var fmt = GwFormat.ForImage(img, loaded.IsAmiga);
        Info(Tr.F("Formát zápisu: {0}", fmt));
        var w = gw.Write(img, fmt, verify, P, Ct);
        Ok(Tr.F("Zapsáno stop: {0}", w.Written.Count) + (verify ? Tr.T(", ověřeno.") : "."));
        if (w.VerifyRetries.Count > 0) Warn(Tr.F("U {0} stop bylo potřeba zápis opakovat — disketa slábne.", w.VerifyRetries.Count));
    }

    // ================================================================ ověření proti obrazu

    /// <summary>Reads the disk (never writes) and compares it sector by sector with an image.</summary>
    public void VerifyDiskAgainstImage(DetectedDrive d, string path)
    {
        var loaded = ImageFile.Load(path);
        var img = loaded.Image ?? throw new OperationException(loaded.NotLoadedReason ?? Tr.T("Obraz nejde načíst."));
        string name = Path.GetFileName(path);
        Title(Tr.F("Ověření diskety v {0} proti obrazu {1}", d.Id, name));
        Info(Tr.F("Obraz: {0}", img.Geometry));
        ImageComparison comparison;
        if (d.Kind == DriveKind.Greaseweazle)
        {
            var gw = _h.Factory.OpenGw(d, Ct);
            var fmt = GwFormat.ForImage(img, loaded.IsAmiga);
            Info(Tr.F("Formát čtení: {0}", fmt));
            var read = gw.Read(fmt, P, Ct);
            foreach (string warning in read.Warnings) Warn(warning);
            comparison = ImageComparison.Compare(name, img, loaded.UnavailableLbas, Tr.T("disketa"), read.Image, read.Map.UnreadableLbas(), secondIsDisk: true);
        }
        else
        {
            using var dev = _h.Factory.OpenForRead(d, write: false);
            comparison = DiskOperations.VerifyAgainstImage(dev, img, loaded.UnavailableLbas, name, P, Ct);
        }
        ReportComparison(comparison);
        _h.ShowComparison(comparison, img);
    }

    private void ReportComparison(ImageComparison comparison)
    {
        var lines = comparison.SummaryLines();
        if (comparison.IsIdentical)
        {
            Ok(lines[0]);
        }
        else
        {
            foreach (string line in lines) Warn(line);
        }
        foreach (var difference in comparison.Differences.Take(30)) Err("   " + comparison.Describe(difference));
        if (comparison.Differences.Count > 30) Dim(Tr.F("… a dalších {0} sektorů (všechny jsou v okně s výsledkem).", comparison.Differences.Count - 30));
        if (comparison.AffectedFiles.Count > 0) Warn(Tr.F("Dotčené soubory ({0}): {1}", comparison.AffectedFiles.Count, string.Join(", ", comparison.AffectedFiles)));
    }

    // ================================================================ spouštěcí disketa

    /// <summary>Vytvoří spouštěcí disketu; uloží ji jako obraz, nebo rovnou zapíše na disketu.</summary>
    public void MakeBootDisk(AtariFloppy.Core.Boot.BootOptions o, DetectedDrive? d, string? savePath, bool verify)
    {
        Title(Tr.T("Spouštěcí disketa") + " — " + AtariFloppy.Core.Boot.BootDisks.Describe(o.System));
        if (o.System == AtariFloppy.Core.Boot.BootSystem.FreeDos && !AtariFloppy.Core.Boot.FreeDosFiles.Cached)
        {
            Info(Tr.T("Stahuji FreeDOS z oficiálního repozitáře (jen poprvé, pak se použije uložená kopie)…"));
            _h.Progress(0, 0, Tr.T("Stahuji FreeDOS…"));
        }
        var img = AtariFloppy.Core.Boot.BootDisks.Build(o, DownloadProgress, Ct);
        var fs = FileSystemDetector.Detect(img.Data);
        Info(fs.Name + (fs.Details != null ? " — " + fs.Details : ""));
        if (savePath != null)
        {
            ImageFile.Save(img, savePath);
            Ok(Tr.F("Uloženo: {0} ({1})", savePath, img.Geometry));
        }
        if (d != null)
        {
            if (WriteImageData(d, img, format: d.Kind != DriveKind.Greaseweazle, verify)) Ok(Tr.T("Spouštěcí disketa je hotová."));
            else Err(Tr.T("Disketa má vadná místa — spouštěcí disketu zapiš raději na jinou."));
        }
    }

    // ================================================================ formát

    public void Format(DetectedDrive d, FormatProfile p, bool quick, string? label, bool verify, bool shiftSectors = false)
    {
        var verdict = FormatProfiles.Evaluate(p, d, d.Kind == DriveKind.Greaseweazle ? InsertedMedia.Unknown : d.Media);
        if (!verdict.IsReady) throw new OperationException($"{p.Title}: {verdict.Reason}");
        Title(Tr.F("Formátování {0} — {1}", d.Id, p.Title));

        if (d.Kind == DriveKind.Greaseweazle)
        {
            var gw = _h.Factory.OpenGw(d, Ct);
            var blankGw = p.Build!(p.SupportsLabel ? label : null);
            gw.Write(blankGw, GwFormat.ForProfile(p)!, verify, P, Ct);
            Ok(Tr.F("Hotovo — disketa je naformátovaná jako {0}.", p.Title));
            return;
        }

        bool fatDs = p.FatStyle != null && p.Geometry.Sides == 2;
        if (quick && !fatDs) throw new OperationException(Tr.T("Rychlý formát umím jen u oboustranných FAT disket (Atari, PC, MSX)."));
        using var dev = _h.Factory.OpenForGeometry(d, p.Geometry);
        var result = new OperationResult();
        if (fatDs)
        {
            if (shiftSectors) Warn(Tr.T("Opravný formát (experimentální): vadná místa zkusím obejít sektorem navíc."));
            DiskOperations.Format(dev, p.Geometry, p.FatStyle!.Value, label, quick, verify || shiftSectors, result, P, Ct, shiftSectors);
        }
        else
            DiskOperations.WriteImage(dev, p.Build!(p.SupportsLabel ? label : null), format: true, verify: verify, result, P, Ct);
        Report(result);
        if (result.Success) Ok(Tr.F("Hotovo — disketa je naformátovaná jako {0}.", p.Title));
        else Err(Tr.T("Formátování skončilo s chybami — disketa má vadná místa."));
    }

    public void Erase(DetectedDrive d)
    {
        var gw = _h.Factory.OpenGw(d, Ct);
        int tracks = _h.Settings.Drive.FluxTracks ?? 82;
        Title(Tr.F("Mazání diskety přes {0}", d.Name));
        gw.Erase(tracks, P, Ct);
        Ok(Tr.T("Disketa je smazaná (bez formátu — před použitím ji naformátuj)."));
    }

    // ================================================================ diagnostika mechaniky

    public void Diagnose(DetectedDrive d, DiagRequest r)
    {
        using var diag = _h.Factory.OpenDiag(d, Ct);
        Title(Tr.F("Diagnostika mechaniky {0}", diag.Name));
        switch (r.Action)
        {
            case DiagAction.Rpm:
                {
                    var st = new RpmStats();
                    P(0, 10, Tr.T("Měřím otáčky"));
                    diag.MeasureRpm(10, ms => { st.Add(ms); P(st.Count, 10, Tr.F("Měřím otáčky: {0:0.0} ot./min", 60000 / ms)); }, Ct);
                    ReportRpm(d, st);
                    break;
                }
            case DiagAction.RpmLive:
                {
                    var recent = new RpmStats(window: 10);
                    Info(Tr.T("Živé měření běží — zastavíš ho v okénku s otáčkami nebo tlačítkem Přerušit."));
                    try
                    {
                        diag.MeasureRpm(0, ms =>
                        {
                            recent.Add(ms);
                            if (recent.Count == 0) return;
                            int grade = Math.Max((int)recent.SpeedGrade, (int)recent.WobbleGrade);
                            _h.Gauge(recent.Rpm.ToString("0.0"),
                                     Tr.F("cíl {0}, kolísání ±{1:0.00}", recent.Target, recent.Wobble) + "\n" + recent.SpeedVerdict + "\n" + recent.WobbleVerdict, grade);
                            P(0, 0, Tr.F("Otáčky: {0:0.0} ot./min", recent.Rpm));
                        }, Ct);
                    }
                    catch (OperationCanceledException) { }
                    finally { _h.Gauge(null); }
                    Info(Tr.T("Měření zastaveno. Poslední stav (10 otáček):"));
                    ReportRpm(d, recent);
                    break;
                }
            case DiagAction.WarmUp:
                WarmUp(d, diag, r.Minutes);
                break;
            case DiagAction.Sensors:
                ReportSensors(diag.Sensors(Ct));
                break;
            case DiagAction.StepTest:
                StepTest(diag);
                break;
            case DiagAction.Histogram:
                {
                    P(0, 0, Tr.F("Čtu tok stopy {0}, strany {1}", r.Cyl, r.Head));
                    string scp = diag.ReadTrackFlux(r.Cyl, r.Head, Ct);
                    var file = AtariFloppy.Core.Formats.ScpFile.Load(scp);
                    var h = FluxHistogram.Build(file.FluxUs(r.Cyl, r.Head));
                    Info(Tr.F("Stopa {0}, strana {1}: {2}", r.Cyl, r.Head, h.Encoding));
                    string verdict = h.Verdict + (h.Peaks.Count > 0 ? Tr.F(" (rozptyl {0:0} ns)", h.SpreadNs) : "");
                    if (h.Grade == FluxHistogram.Quality.Sharp) Ok(verdict); else Warn(verdict);
                    if (h.Peaks.Count > 0) Dim(Tr.T("Špičky: ") + string.Join(", ", h.Peaks.Select(p => p.ToString("0.0") + " µs")));
                    _h.ShowHistogram(scp, r.Cyl, r.Head);
                    break;
                }
            case DiagAction.Bandwidth:
                {
                    P(0, 0, Tr.T("Měřím propustnost USB"));
                    var lines = diag.Bandwidth(Ct);
                    foreach (var l in lines) Dim(l);
                    if (lines.Any(l => l.Contains("WARNING") || l.Contains("ERROR")))
                        Warn(Tr.T("USB nestíhá nebo přenáší data s chybami — zkus jiný port (přímo v počítači, ne přes rozbočovač) a kratší nebo kvalitnější kabel. Když nepomůže ani jiný kabel a port: u některých stolních PC s deskou AMD (AM5 — B650, X670, X870) USB řadič posílá data do pomalých USB zařízení jen zlomkem rychlosti; zápis pak jde jen z jiného počítače nebo přes přídavnou USB kartu do PCIe."));
                    else Ok(Tr.T("Propustnost USB stačí pro čtení i zápis toku."));
                    break;
                }
            case DiagAction.HeadZero:
                diag.Seek(0, Ct);
                Ok(Tr.T("Hlava je na stopě 0."));
                break;
            case DiagAction.HeadLast:
                diag.Seek(79, Ct);
                Ok(Tr.T("Hlava je na stopě 79."));
                break;
            case DiagAction.Sweep:
                for (int i = 0; i < 10; i++)
                {
                    P(i, 10, Tr.F("Projíždím dráhu: {0}/10", i + 1));
                    diag.Seek(79, Ct);
                    diag.Seek(0, Ct);
                }
                Ok(Tr.T("Hlava projela celou dráhu 10× a stojí na stopě 0."));
                break;
            case DiagAction.Clean:
                diag.Clean(80, r.Passes, p => P(p, r.Passes, Tr.F("Čistím hlavu: průchod {0}/{1}", p + 1, r.Passes)), Ct);
                _h.Settings.SetProfile(d.Id, "cleaned", DateTime.Now.ToString("yyyy-MM-dd"));
                _h.Settings.Save();
                Ok(Tr.T("Čištění hotové. Vyndej čisticí disketu a nech hlavu pár minut oschnout."));
                break;
            case DiagAction.TrackRead:
                RepeatTrackRead(diag, r);
                break;
            case DiagAction.Layout:
                Layout(diag);
                break;
        }
    }

    /// <summary>Test zahřátí: otáčky po několik minut, průměr každou půlminutu, na konci posun mezi začátkem a koncem.</summary>
    private void WarmUp(DetectedDrive d, IDriveDiag diag, int minutes)
    {
        Info(Tr.F("Test zahřátí: {0} minut. Zastavit jde kdykoli tlačítkem Přerušit nebo v okénku s otáčkami.", minutes));
        var buckets = new List<double>();
        var bucket = new RpmStats();
        var recent = new RpmStats(window: 10);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var limit = TimeSpan.FromMinutes(minutes);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        try
        {
            diag.MeasureRpm(0, ms =>
            {
                bucket.Add(ms);
                recent.Add(ms);
                if (watch.Elapsed.TotalSeconds >= (buckets.Count + 1) * 30 && bucket.Count > 0)
                {
                    buckets.Add(bucket.Rpm);
                    Dim(Tr.F("{0,2}:{1:00}  {2:0.00} ot./min", buckets.Count / 2, buckets.Count % 2 * 30, bucket.Rpm));
                    bucket = new RpmStats();
                }
                if (recent.Count > 0)
                    _h.Gauge(recent.Rpm.ToString("0.0"), Tr.F("test zahřátí: {0:mm\\:ss} z {1}:00", watch.Elapsed, minutes), Math.Max((int)recent.SpeedGrade, (int)recent.WobbleGrade));
                P((int)watch.Elapsed.TotalSeconds, minutes * 60, Tr.F("Test zahřátí: {0:0.0} ot./min", recent.Rpm));
                if (watch.Elapsed >= limit) stop.Cancel();
            }, stop.Token);
        }
        catch (OperationCanceledException) when (!Ct.IsCancellationRequested || buckets.Count >= 2) { }
        finally { _h.Gauge(null); }
        if (buckets.Count < 2) { Warn(Tr.T("Měření bylo moc krátké — na vyhodnocení je potřeba aspoň minuta.")); return; }
        double drift = buckets[buckets.Count - 1] - buckets[0];
        Info(Tr.F("Začátek {0:0.00}, konec {1:0.00} ot./min, změna {2:+0.00;-0.00;0.00}.", buckets[0], buckets[buckets.Count - 1], drift));
        if (Math.Abs(drift) <= 0.5) Ok(Tr.T("Otáčky se se zahřátím nemění — řemínek i motor v pořádku."));
        else if (Math.Abs(drift) <= 1.5) Warn(Tr.T("Otáčky se se zahřátím mírně mění — sleduj to; řemínek může začínat prokluzovat."));
        else Warn(Tr.T("Otáčky se se zahřátím výrazně mění — uvolněný řemínek, slábnoucí motor nebo ložisko. Seřizuj až zahřátou mechaniku."));
        _h.Settings.SetProfile(d.Id, "rpm", Tr.F("{0:0.0} ot./min po zahřátí ({1:yyyy-MM-dd})", buckets[buckets.Count - 1], DateTime.Now));
        _h.Settings.Save();
    }

    /// <summary>Test přesnosti krokování: stopy 10, 40, 70 zvenku i zevnitř.</summary>
    private void StepTest(IDriveDiag diag)
    {
        P(0, 6, Tr.T("Zjišťuji formát diskety"));
        Info(Tr.T("Disketa: ") + diag.PrepareTrackRead(Ct));
        var (tracks, _) = diag.LayoutSize;
        int failOut = 0, failIn = 0, n = 0;
        foreach (int cyl in new[] { 10, 40, 70 }.Where(c => c < tracks))
            foreach (bool inside in new[] { false, true })
            {
                Ct.ThrowIfCancellationRequested();
                P(n++, 6, Tr.F("Stopa {0} {1}", cyl, inside ? Tr.T("zevnitř") : Tr.T("zvenku")));
                var (ok, detail) = diag.StepCheck(cyl, 0, inside, Ct);
                string line = Tr.F("Stopa {0}, příjezd {1}: {2}", cyl, inside ? Tr.T("zevnitř (od stopy 79)") : Tr.T("zvenku (od stopy 0)"), detail);
                if (ok) Dim(line); else { Warn(line); if (inside) failIn++; else failOut++; }
            }
        if (failOut + failIn == 0) Ok(Tr.T("Krokování je přesné z obou směrů."));
        else if (failOut > 0 && failIn > 0) Warn(Tr.T("Stopy nesedí z obou směrů — spíš špatně seřízená hlava, poškozená disketa nebo jiný formát než na začátku diskety."));
        else Warn(Tr.F("Stopy nesedí jen při příjezdu {0} — krokový motor ztrácí kroky nebo má hlava vůli. Vyčisti a promaž vodítka hlavy a zkus to znovu.",
                       failIn > 0 ? Tr.T("zevnitř") : Tr.T("zvenku")));
        if (diag is GwDiag) Dim(Tr.T("U Greaseweazle zatím neověřeno, jestli gw jede na stopu z předchozí polohy hlavy — výsledek ber orientačně."));
    }

    private void ReportRpm(DetectedDrive d, RpmStats st)
    {
        if (st.Count == 0) { Warn(Tr.T("Otáčky se nepodařilo změřit.")); return; }
        Info(st.Summary);
        void Say(RpmStats.Grade g, string text) { if (g == RpmStats.Grade.Good) Ok(text); else Warn(text); }
        Say(st.SpeedGrade, st.SpeedVerdict);
        Say(st.WobbleGrade, st.WobbleVerdict);
        _h.Settings.SetProfile(d.Id, "rpm", Tr.F("{0:0.0} ot./min, kolísání ±{1:0.00} ({2:yyyy-MM-dd})", st.Rpm, st.Wobble, DateTime.Now));
        _h.Settings.Save();
    }

    private void ReportSensors(SensorReport s)
    {
        void Line(string what, bool? value, string good, string bad, bool expected)
        {
            if (value == null) Warn(what + ": " + Tr.T("nezjištěno"));
            else if (value == expected) Ok(what + ": " + good);
            else Warn(what + ": " + bad);
        }
        Line(Tr.T("Čidlo stopy 0 (hlava na stopě 0)"), s.Track0AtZero, Tr.T("hlásí stopu 0 — v pořádku"), Tr.T("NEHLÁSÍ stopu 0 — vadné čidlo, kabel, nebo hlava nedojela"), true);
        Line(Tr.T("Čidlo stopy 0 (hlava na stopě 10)"), s.Track0Elsewhere, Tr.T("nehlásí stopu 0 — v pořádku"), Tr.T("hlásí stopu 0, i když hlava stojí jinde — vadné nebo přestavené čidlo"), false);
        if (s.WriteProtected == null) Warn(Tr.T("Ochrana proti zápisu: nezjištěno"));
        else Info(Tr.T("Ochrana proti zápisu: ") + (s.WriteProtected.Value ? Tr.T("ZAPNUTÁ (okénko otevřené)") : Tr.T("vypnutá (okénko zavřené)")) +
                  Tr.T(" — přepni okénko a spusť kontrolu znovu; výsledek se musí změnit."));
        if (s.DiskPresent == null) Warn(Tr.T("Vložená disketa: nezjištěno"));
        else Info(Tr.T("Vložená disketa: ") + (s.DiskPresent.Value ? Tr.T("ano") : Tr.T("ne")));
        Line(Tr.T("Index čidlo"), s.IndexSeen, Tr.T("dává pulsy — v pořádku"), Tr.T("bez pulsů — je vložená disketa? Jinak vadné čidlo indexu nebo motor netočí"), true);
        foreach (var n in s.Notes) Dim(n);
    }

    private void RepeatTrackRead(IDriveDiag diag, DiagRequest r)
    {
        P(0, r.Reads, Tr.T("Zjišťuji formát diskety"));
        Info(Tr.T("Disketa: ") + diag.PrepareTrackRead(Ct));
        Info(Tr.F("Čtu stopu {0}, stranu {1} — {2}×", r.Cyl, r.Head, r.Reads));
        var failCount = new Dictionary<int, int>();
        var failsPerPass = new List<int>();
        int complete = 0, total = 0, reads = r.Reads;
        for (int i = 0; i < reads; i++)
        {
            Ct.ThrowIfCancellationRequested();
            P(i, r.Reads, Tr.F("Čtení {0}/{1}", i + 1, r.Reads));
            var pass = diag.ReadTrack(r.Cyl, r.Head, Ct);
            total = pass.Total;
            if (pass.Found == pass.Total) complete++;
            foreach (int s in pass.FailedSectors) failCount[s] = failCount.TryGetValue(s, out int n) ? n + 1 : 1;
            string text = Tr.F("Čtení {0,2}: {1}/{2} sektorů", i + 1, pass.Found, pass.Total) +
                          (pass.FailedSectors.Count > 0 ? Tr.F(" — chybí {0}", string.Join(", ", pass.FailedSectors)) : "");
            if (pass.Found == pass.Total) Dim(text); else Warn(text);
            failsPerPass.Add(pass.Total - pass.Found);
            if (MediaChecks.IsDeteriorating(failsPerPass))
            {
                Err(Tr.T("POZOR: chyb s každým čtením přibývá — magnetická vrstva se nejspíš odlupuje (stará nebo plesnivá disketa). Čtení jsem zastavil, aby se nezničila disketa ani hlava."));
                Warn(Tr.T("Vyndej disketu, prohlédni ji proti světlu (skvrny, kroužky, prach) a vyčisti hlavu. Data z takové diskety zachraňuj jen jedním čtením, ideálně jako tok přes Greaseweazle."));
                reads = i + 1;
                break;
            }
        }
        Info(Tr.F("Celá stopa se přečetla {0}× z {1}.", complete, reads));
        if (complete == reads) { Ok(Tr.T("Stopa se čte spolehlivě.")); return; }
        if (failCount.Count > 0)
            Info(Tr.T("Chyby podle sektorů: ") + string.Join(", ", failCount.OrderBy(k => k.Key).Select(k => Tr.F("{0} ({1}×)", k.Key, k.Value))));
        int failedPasses = reads - complete;
        bool fixedPlace = failCount.Count > 0 && failCount.Values.All(v => v >= failedPasses * 0.8);
        if (complete == 0 && fixedPlace)
            Warn(Tr.T("Chyby jsou pořád na stejném místě — nejspíš poškozený povrch diskety. Zkus jinou disketu; když bude čistá, mechanika je v pořádku."));
        else if (fixedPlace)
            Warn(Tr.T("Chyby se drží na stejných sektorech, ale někdy se přečtou — slábnoucí místo na disketě. Zálohuj ji co nejdřív."));
        else
            Warn(Tr.T("Chyby skáčou po různých sektorech — nejspíš špinavá hlava, nebo problém mechaniky (otáčky, seřízení). Zkus hlavu vyčistit a změřit otáčky."));
        Dim(Tr.T("Hodnocení je orientační — porovnej s jinou disketou."));
    }

    private void Layout(IDriveDiag diag)
    {
        if (!diag.CanLayout) throw new OperationException(Tr.T("Výpis rozložení stopy zatím umí jen interní mechanika s fdrawcmd.sys."));
        int expected = 0;
        try { Info(Tr.T("Disketa: ") + diag.PrepareTrackRead(Ct)); }
        catch (OperationException e) { Warn(e.Message + Tr.T(" — vypíšu aspoň to, co na stopách najdu.")); }
        var (tracks, sides) = diag.LayoutSize;
        Dim(Tr.T("Stopa.strana: počet × velikost, pořadí sektorů na stopě, poloha prvního sektoru za indexem"));
        int odd = 0;
        for (int c = 0; c < tracks; c++)
            for (int h = 0; h < sides; h++)
            {
                Ct.ThrowIfCancellationRequested();
                P(c * sides + h, tracks * sides, Tr.F("Stopa {0}, strana {1}", c, h));
                var t = diag.Layout(c, h, expected);
                if (expected == 0 && t.IsStandard) expected = t.Sectors.Count;
                if (t.IsStandard) Dim(t.Describe());
                else { Warn(t.Describe()); odd++; }
            }
        if (odd == 0) Ok(Tr.T("Všechny stopy mají běžné rozložení."));
        else Warn(Tr.F("Nestandardních stop: {0}. Může jít o ochranu proti kopírování nebo poškození — takovou disketu zálohuj jako magnetický tok (.scp) přes Greaseweazle.", odd));
    }

    // ================================================================ test a kontrola

    /// <summary>Záloha obsahu diskety — jednou, do zvoleného souboru (když ho uživatel nezadal předem, zeptá se).</summary>
    private sealed class BackupState
    {
        public string? Path;
        public bool Saved;
    }

    private string? EnsureBackup(DiskImage img, DetectedDrive d, BackupState b, string why)
    {
        if (b.Saved) return b.Path;
        b.Path ??= _h.AskSavePath(why, Backups.SuggestPath(img, Backups.DriveTag(d), _h.Settings.BackupFolder));
        if (b.Path == null) return null;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(b.Path))!);
        ImageFile.Save(img, b.Path);
        b.Saved = true;
        Ok(Tr.F("Záloha diskety uložena: {0}", b.Path));
        return b.Path;
    }

    /// <param name="backupPath">Kam uložit zálohu diskety (u zápisového testu povinné, u čtecího volitelné).</param>
    public void CheckDisk(DetectedDrive d, WriteTestMode mode, bool repair, string? backupPath)
    {
        if (d.Kind == DriveKind.Greaseweazle) { GwCheck(d, mode, repair, backupPath); return; }
        Title(Tr.F("Test povrchu a kontrola — {0}", d.Id));
        bool writable = mode != WriteTestMode.None || repair;
        var dev = _h.Factory.OpenForRead(d, write: writable);
        try
        {
            var backup = new BackupState { Path = backupPath };
            var r = SurfaceTest.Run(dev, mode, P, Ct, beforeWrite: res =>
            {
                if (EnsureBackup(res.Contents, d, backup, Tr.T("Kam uložit zálohu diskety před zápisovým testem")) == null)
                    throw new OperationCanceledException();
            });
            if (mode == WriteTestMode.None && backup.Path != null) EnsureBackup(r.Contents, d, backup, "");
            ShowSurface(r.Map, r.Warnings);
            RecordRead(d, r.Contents, r.Map);
            if (mode != WriteTestMode.None)
                ShowGrade(MediaChecks.Grade(r.Map.Geometry.TotalSectors, r.Map.Count(SectorStatus.Weak), r.Map.Count(SectorStatus.Bad) + r.Map.Count(SectorStatus.WriteFailed)));
            if (r.RestoreFailures.Count > 0) Err(Tr.F("Na {0} sektorů se nepodařilo vrátit původní data — jsou v záloze {1}.", r.RestoreFailures.Count, backup.Path));

            if (mode == WriteTestMode.Destructive)
            {
                var (fresh, style, marked, sys) = Repair.RebuildAfterDestructive(r);
                var result = new OperationResult();
                DiskOperations.WriteSectorList(dev, fresh.Data, Enumerable.Range(0, sys).Select(i => (long)i).ToList(), result, P, Ct);
                Report(result);
                if (!result.Success) { Err(Tr.T("Nový souborový systém se nepodařilo zapsat — disketa není použitelná, naformátuj ji znovu.")); return; }
                Ok(Tr.T("Disketa je znovu naformátovaná.") + (marked > 0 ? " " + Tr.F("Vadných clusterů označeno ve FAT: {0}.", marked) : ""));
                return;
            }
            CheckFileSystem(r.Contents, r.Map, repair, plan =>
            {
                if (EnsureBackup(r.Contents, d, backup, Tr.T("Kam uložit zálohu diskety před opravou")) == null)
                {
                    Warn(Tr.T("Bez zálohy opravu nezapíšu."));
                    return;
                }
                if (!_h.Confirm(Tr.T("Zapsat opravu na disketu?") + "\n\n" + string.Join("\n", plan.Actions.Take(12).Select(a => "• " + a)))) return;
                // oprava nabídnutá až po testu: mechanika je otevřená jen pro čtení — otevřít ji znovu pro zápis
                if (!writable) { dev.Dispose(); dev = _h.Factory.OpenForRead(d, write: true); writable = true; }
                var result = new OperationResult();
                DiskOperations.WriteSectorList(dev, plan.Repaired, plan.ChangedSectors, result, P, Ct);
                Report(result);
                if (!result.Success) { Err(Tr.F("Některé sektory se nepodařilo zapsat. Původní stav je v {0} — zapiš ho na jinou disketu.", backup.Path)); return; }
                var after = FatDoctor.Check(plan.Repaired, r.Map);
                if (!after.HasRepairable) Ok(Tr.T("Oprava zapsaná a ověřená. Souborový systém je v pořádku."));
                else Warn(Tr.T("Oprava zapsaná, ale kontrola pořád něco hlásí — spusť kontrolu znovu."));
            }, () => EnsureBackup(r.Contents, d, backup, Tr.T("Kam uložit obsah diskety (pro opravu obrazu)")));
        }
        finally { dev.Dispose(); }
    }

    private void GwCheck(DetectedDrive d, WriteTestMode mode, bool repair, string? backupPath)
    {
        var gw = _h.Factory.OpenGw(d, Ct);
        Title(Tr.F("Test povrchu a kontrola — {0}", d.Name));
        var fmt = GwProbe(gw, null);
        var r = gw.Read(fmt, P, Ct);
        var backup = new BackupState { Path = backupPath };
        if (backup.Path != null) EnsureBackup(r.Image, d, backup, "");
        ShowSurface(r.Map, r.Warnings);
        LogGwRpm(gw);
        RecordRead(d, r.Image, r.Map);
        // gw zapisuje vždy celou disketu — nečitelné sektory by přepsal nulami a zbytek dat v nich by byl pryč
        int unreadable = r.Map.Count(SectorStatus.Bad);

        if (mode == WriteTestMode.PreserveData && unreadable > 0)
            Err(Tr.F("Zápisový test neudělám: {0} sektorů nejde přečíst a Greaseweazle by je přepsal nulami. Zkus nejdřív Záchranu vadné diskety.", unreadable));
        else if (mode != WriteTestMode.None)
        {
            if (EnsureBackup(r.Image, d, backup, Tr.T("Kam uložit zálohu diskety před zápisovým testem")) == null) throw new OperationCanceledException();
            var content = mode == WriteTestMode.PreserveData ? r.Image : Repair.BlankLike(r.Image, fmt.Name.StartsWith("amiga"));
            try
            {
                var w = gw.Write(content, fmt, true, P, Ct);
                if (w.VerifyRetries.Count > 0) Warn(Tr.F("U {0} stop se zápis musel opakovat — slabá místa.", w.VerifyRetries.Count));
                else Ok(Tr.T("Všechny stopy zapsané a ověřené napoprvé."));
                ShowGrade(MediaChecks.Grade(fmt.Geometry.TrackCount, w.VerifyRetries.Count, 0));
            }
            catch (OperationException e)
            {
                Err(e.Message);
                ShowGrade(MediaChecks.Grade(fmt.Geometry.TrackCount, 0, 1));
                Err(Tr.F("Disketa má místa, kam nejde spolehlivě zapisovat. Původní obsah je v {0}.", backup.Path));
                return;
            }
            if (mode == WriteTestMode.Destructive) return;
        }

        CheckFileSystem(r.Image, r.Map, repair, plan =>
        {
            if (EnsureBackup(r.Image, d, backup, Tr.T("Kam uložit zálohu diskety před opravou")) == null)
            {
                Warn(Tr.T("Bez zálohy opravu nezapíšu."));
                return;
            }
            // gw přepíše celou disketu: nečitelné sektory dostanou nuly. Rozhodne uživatel — řekneme mu, jestli v nich mohla být data.
            string risk = "";
            if (unreadable > 0)
            {
                var vol = Fat12Volume.TryOpen(plan.Repaired, out _);
                int withData = Enumerable.Range(0, r.Map.Geometry.TotalSectors)
                    .Count(l => r.Map[l] == SectorStatus.Bad && (vol == null || vol.HoldsData(l)));
                risk = "\n\n" + Tr.F("POZOR: {0} sektorů nejde přečíst. Greaseweazle na jejich místo zapíše nuly.", unreadable) + "\n" +
                       (withData == 0
                           ? Tr.T("Všechny jsou ve volném místě a oprava je označí jako vadné — nic se tím neztratí.")
                           : Tr.F("{0} z nich patří souborům nebo systémové oblasti — jejich obsah bude navždy pryč a soubory, kterých se to týká, zůstanou poškozené.", withData));
                Warn(Tr.F("{0} nečitelných sektorů, z toho s daty {1} — oprava je přes Greaseweazle přepíše nulami.", unreadable, withData));
            }
            if (!_h.Confirm(Tr.T("Zapsat opravu na disketu? Greaseweazle přepíše celou disketu opraveným obsahem.") + risk, danger: unreadable > 0)) return;
            gw.Write(new DiskImage(r.Image.Geometry, plan.Repaired), fmt, true, P, Ct);
            Ok(Tr.T("Oprava zapsaná a ověřená."));
        }, () => EnsureBackup(r.Image, d, backup, Tr.T("Kam uložit obsah diskety (pro opravu obrazu)")));
    }

    /// <summary>Rozpozná souborový systém, u FAT12 zkontroluje a případně nabídne bezpečnou opravu.</summary>
    private void CheckFileSystem(DiskImage contents, SurfaceMap map, bool repair, Action<DiskRepairPlan> writeRepair, Func<string?> saveForImageRepair)
    {
        var fs = FileSystemDetector.Detect(contents.Data);
        Title(Tr.T("Souborový systém"));
        Info(fs.Name + (fs.Details != null ? " — " + fs.Details : ""));
        Dim(fs.UsedFor);
        if (fs.Kind == FsKind.Amiga && AmigaDos.TryOpen(contents.Data) is { } vol)
            Info(Tr.F("Souborů: {0}, volno {1} KB", vol.ListAll().Count(e => !e.IsDirectory), vol.FreeBlocks / 2));
        if (!fs.CanCheck)
        {
            Dim(Tr.T("Kontrolu souborového systému umím zatím jen u FAT12 (Atari, PC, MSX). Test povrchu výše platí pro každou disketu."));
            return;
        }
        var report = FatDoctor.Check(contents.Data, map);
        ShowReport(report);
        if (!report.HasRepairable) return;
        // oprava nebyla zaškrtnutá — nabídneme ji hned, z už přečteného obsahu (disketa se nečte znovu)
        if (!repair && !_h.Confirm(Tr.T("Souborový systém má chyby, které umím opravit (jsou ve výpisu). Opravit je teď?\n\nDisketu nebudu číst znovu. Před zápisem uložím zálohu a ukážu, co přesně se změní.")))
        {
            Dim(Tr.T("Opravit: spusť kontrolu znovu se zaškrtnutou opravou."));
            return;
        }

        Title(Tr.T("Oprava"));
        var plan = Repair.PlanDisk(contents, map, report);
        if (plan.Refusal != null)
        {
            Err(plan.Refusal);
            string? saved = saveForImageRepair();
            if (saved != null) Warn(Tr.F("Obsah diskety je uložený v {0} — oprav ho přes Obrazy → Kontrola obrazu a zapiš na jinou disketu.", saved));
            else Warn(Tr.T("Ulož si zálohu diskety (Záloha do obrazu), oprav ji přes Obrazy → Kontrola obrazu a zapiš na jinou disketu."));
            return;
        }
        if (plan.ChangedSectors.Count == 0) { Ok(Tr.T("Není co zapsat.")); return; }
        foreach (var a in plan.Actions) Info("• " + a);
        Dim(Tr.F("Změní se {0} sektorů (FAT a adresáře), data souborů zůstanou.", plan.ChangedSectors.Count));
        writeRepair(plan);
    }

    // ================================================================ obrazy

    /// <param name="outputFolder">Kam uložit opravenou kopii (obraz rozbalený ze .zip leží v dočasné složce); null = vedle obrazu.</param>
    public void CheckImage(string path, string? outputFolder = null)
    {
        var loaded = ImageFile.Load(path);
        Title(Tr.F("Kontrola obrazu: {0}", Path.GetFileName(path)));
        var img = loaded.Image ?? throw new OperationException(loaded.NotLoadedReason ?? Tr.T("Obraz nejde načíst."));
        LoadWarnings(loaded);
        Info(Tr.F("Geometrie: {0}", img.Geometry));
        var fs = FileSystemDetector.Detect(img.Data);
        Info(fs.Name + (fs.Details != null ? " — " + fs.Details : ""));
        if (!fs.CanCheck) { Dim(Tr.T("Kontrolu souborového systému umím zatím jen u FAT12 (Atari, PC, MSX).")); return; }
        var report = FatDoctor.Check(img.Data);
        ShowReport(report);
        if (!report.HasRepairable) return;
        if (!_h.Confirm(Tr.T("Obraz má opravitelné chyby. Uložit opravenou kopii? Původní soubor zůstane beze změny."))) return;

        var repaired = (byte[])img.Data.Clone();
        var done = FatDoctor.Repair(repaired);
        Title(Tr.T("Oprava"));
        foreach (var a in done.Actions) Info("• " + a);
        string output = Repair.RepairedImagePath(path, loaded.Kind);
        if (outputFolder != null) output = Path.Combine(outputFolder, Path.GetFileName(output));
        if (File.Exists(output) && !_h.Confirm(Tr.F("Soubor {0} už existuje. Přepsat?", output))) return;
        ImageFile.Save(new DiskImage(img.Geometry, repaired), output);
        var after = FatDoctor.Check(repaired);
        Ok(Tr.F("Opravený obraz: {0}", output) + (after.HasRepairable ? Tr.T(" (kontrola pořád něco hlásí)") : Tr.T(" — souborový systém je v pořádku.")));
        Dim(Tr.T("Původní soubor zůstal beze změny."));
    }

    /// <summary>Kontrola všech obrazů ve složce (i v podsložkách a v .zip) — seznam těch, které nejsou v pořádku.</summary>
    public void CheckFolder(string folder)
    {
        Title(Tr.F("Kontrola složky: {0}", folder));
        var files = FolderCheck.FindImages(folder);
        if (files.Count == 0) { Warn(Tr.T("Ve složce nejsou žádné obrazy disket.")); return; }
        int ok = 0, bad = 0, unreadable = 0, skipped = 0, done = 0;
        foreach (var f in files)
        {
            Ct.ThrowIfCancellationRequested();
            P(done++, files.Count, Path.GetFileName(f));
            foreach (var c in FolderCheck.Check(f, folder))
            {
                switch (c.Status)
                {
                    case ImageCheckStatus.Ok: ok++; Ok(c.Name + " — " + c.Summary); break;
                    case ImageCheckStatus.Problems:
                        bad++;
                        Warn(c.Name + " — " + c.Summary);
                        foreach (var d in c.Details.Take(5)) Dim("    " + d);
                        if (c.Details.Count > 5) Dim("    " + Tr.F("… a dalších {0}", c.Details.Count - 5));
                        break;
                    case ImageCheckStatus.Unreadable: unreadable++; Err(c.Name + " — " + c.Summary); break;
                    default: skipped++; Dim(c.Name + " — " + c.Summary); break;
                }
            }
        }
        P(files.Count, files.Count, "");
        Info(Tr.F("Zkontrolováno obrazů: {0} — v pořádku {1}, s problémy {2}, nejde načíst {3}, nezkontrolováno {4}.", ok + bad + unreadable + skipped, ok, bad, unreadable, skipped));
        if (bad > 0) Dim(Tr.T("Obraz s problémy oprav přes Kontrola a oprava obrazu — opravená kopie vznikne vedle něj, původní zůstane."));
    }

    /// <summary>Converts all images in a folder (and in .zip) to one format; logs OK / skipped / error per image and a summary.</summary>
    public void ConvertFolder(string source, string output, string extension)
    {
        Title(Tr.F("Převod složky: {0} → {1} ({2})", source, output, extension));
        var results = FolderConvert.Run(source, output, extension, r =>
        {
            switch (r.Status)
            {
                case ConvertStatus.Ok: Ok(r.Message); break;
                case ConvertStatus.Skipped: Warn(Tr.F("Přeskočeno: {0} — {1}", r.Name, r.Message)); break;
                default: Err(Tr.F("Chyba: {0} — {1}", r.Name, r.Message)); break;
            }
        }, (done, total, name) => P(done, total, name), Ct);
        if (results.Count == 0) { Warn(Tr.T("Ve složce nejsou žádné obrazy disket.")); return; }
        Info(Tr.F("Převedeno: {0}, přeskočeno: {1}, chyb: {2}. Výsledek je ve složce {3}",
                  results.Count(r => r.Status == ConvertStatus.Ok), results.Count(r => r.Status == ConvertStatus.Skipped),
                  results.Count(r => r.Status == ConvertStatus.Failed), output));
    }

    /// <summary>Obrazy na USB flashku pro Gotek (FlashFloppy) — viz <see cref="Gotek.Copy"/>.</summary>
    public void GotekCopy(string root, IList<string> files, GotekMachine machine, bool indexed)
    {
        Title(Tr.F("Flashka pro Gotek: {0}", root));
        try
        {
            if (Path.GetPathRoot(Path.GetFullPath(root)) is { } drive && new DriveInfo(drive).DriveFormat == "NTFS")
                Warn(Tr.T("Flashka je naformátovaná jako NTFS — Gotek ji nepřečte. Naformátuj ji ve Windows na FAT32."));
        }
        catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException) { }
        var r = Gotek.Copy(root, files, machine, indexed, P);
        foreach (var c in r.Copied) Ok(c);
        foreach (var s in r.Skipped) Warn(s);
        if (r.FfCfg != null) Dim(Tr.F("Nastavení Goteku: {0}", r.FfCfg));
        if (r.ImgCfg != null) Dim(Tr.F("Popis geometrií: {0}", r.ImgCfg));
        foreach (var n in r.Notes) Warn(n);
        Info(Tr.F("Zkopírováno obrazů: {0}. Seznam všech pozic je na flashce v {1} — můžeš si ho vytisknout.", r.Copied.Count, Path.GetFileName(r.SlotList)));
        Ok(Tr.T("Flashku před vytažením bezpečně odeber (ikona v oznamovací oblasti), ať se všechno zapíše."));
    }

    // ================================================================ doplňky (gw.exe, fdrawcmd.sys, firmware)

    private void DownloadProgress(long done, long total) =>
        _h.Progress((int)(done / 1024), (int)(total / 1024), Tr.F("Stahuji… {0:N0} KB", done / 1024));

    /// <summary>Stáhne nejnovější Greaseweazle Host Tools z GitHubu (nebo oznámí, že už jsou aktuální).</summary>
    public void InstallGw()
    {
        Title(Tr.T("Greaseweazle Host Tools (gw.exe)"));
        _h.Progress(0, 0, Tr.T("Zjišťuji nejnovější verzi na GitHubu…"));
        var latest = GreaseweazleSetup.GetLatest(Ct);
        Info(Tr.F("Nejnovější verze: {0} ({1}, {2:N0} KB)", latest.Version, latest.AssetName, latest.Size / 1024));
        var current = GwTool.Find(_h.Settings.Drive.GwPath);
        string? curVer = current != null ? GreaseweazleSetup.VersionOf(current.Path) : null;
        if (current != null)
            Info(Tr.F("Teď používám: {0} (verze {1})", current.Path, curVer ?? Tr.T("neznámá")));
        if (curVer != null && GreaseweazleSetup.CompareVersions(curVer, latest.Version) >= 0 &&
            !_h.Confirm(Tr.F("Verze {0} je nejnovější. Přesto stáhnout znovu?", curVer)))
        {
            Ok(Tr.T("Greaseweazle Host Tools jsou aktuální."));
            return;
        }
        string gw = GreaseweazleSetup.Install(latest, DownloadProgress, Ct);
        if (_h.Settings.Drive.GwPath != null && !string.Equals(_h.Settings.Drive.GwPath, gw, StringComparison.OrdinalIgnoreCase))
        {
            Dim(Tr.F("Ruční cestu ke gw.exe v nastavení ({0}) jsem zrušil — používám staženou verzi.", _h.Settings.Drive.GwPath));
            _h.Settings.Drive.GwPath = null;
            _h.Settings.Save();
        }
        Ok(Tr.F("Nainstalováno: {0} (verze {1}). Obsahuje i CAPSImg.dll pro zápis .IPF.", gw, latest.Version));
        Dim(Tr.T("Když je Greaseweazle připojený, doporučuji ještě aktualizovat jeho firmware (stejné tlačítko → Aktualizovat firmware)."));
    }

    /// <summary>Aktualizace firmwaru v Greaseweazle (gw update si firmware stáhne sám).</summary>
    public void UpdateGwFirmware(DetectedDrive d)
    {
        var gw = _h.Factory.OpenGw(d, Ct);
        Title(Tr.F("Firmware Greaseweazle — {0}", d.Name));
        _h.Progress(0, 0, Tr.T("Zjišťuji verzi firmwaru…"));
        string? fw = gw.FirmwareVersion(Ct);
        if (fw == null) throw new OperationException(Tr.T("Greaseweazle neodpovídá — je připojený k USB?"));
        Info(Tr.F("Firmware v zařízení: {0}", fw));
        if (!_h.Confirm(Tr.T("Aktualizovat firmware Greaseweazle na nejnovější verzi? Během aktualizace Greaseweazle neodpojuj.")))
            return;
        _h.Progress(0, 0, Tr.T("Aktualizuji firmware… (neodpojuj Greaseweazle)"));
        bool failed = false;
        int code = gw.UpdateFirmware(line =>
        {
            if (line.Trim().Length == 0) return;
            bool err = line.Contains("ERROR") || line.Contains("FATAL") || line.StartsWith("Command Failed");
            failed |= err;
            _h.Log(line.Trim(), err ? LogKind.Error : LogKind.Dim);
        }, Ct);
        if (code != 0 || failed)
        {
            Err(Tr.T("Aktualizace firmwaru se nepovedla. Starší Greaseweazle F1 potřebuje při aktualizaci propojku (jumper) na pinech „DFU“ — viz návod na github.com/keirf/greaseweazle/wiki."));
            return;
        }
        string? after = gw.FirmwareVersion(Ct);
        Ok(Tr.F("Firmware Greaseweazle: {0}", after ?? "?"));
    }

    /// <summary>Stáhne oficiální instalátor fdrawcmd.sys ze simonowen.com, ověří podpis a spustí ho.</summary>
    public void InstallFdrawcmd()
    {
        Title(Tr.T("Ovladač fdrawcmd.sys"));
        string? ver = null;
        bool installed = false;
        try { installed = FdrawCmd.IsInstalled(out ver); } catch { }
        if (installed && !_h.Confirm(Tr.F("fdrawcmd.sys je už nainstalovaný (verze {0}). Přesto instalovat znovu?", ver)))
            return;
        _h.Progress(0, 0, Tr.T("Stahuji FdInstall.exe ze simonowen.com…"));
        string exe = FdrawcmdSetup.Download(DownloadProgress, Ct);
        string? signer = FdrawcmdSetup.Signer(exe);
        if (signer == null)
        {
            Warn(Tr.T("Instalátor není digitálně podepsaný (nebo podpis nejde ověřit)."));
            if (!_h.Confirm(Tr.T("Instalátor stažený ze simonowen.com není digitálně podepsaný. Přesto ho spustit?"), danger: true)) return;
        }
        else if (signer.IndexOf("Simon Owen", StringComparison.OrdinalIgnoreCase) < 0)
            throw new OperationException(Tr.F("Instalátor je podepsaný někým jiným než autorem ({0}) — z bezpečnostních důvodů ho nespustím.", signer));
        else Dim(Tr.F("Podpis instalátoru: {0}", signer));

        if (!_h.Confirm(Tr.T("Spustím instalátor fdrawcmd.sys. Otevře se jeho okno — potvrď instalaci (Install) a pak ho zavři. Pokračovat?")))
            return;
        _h.Progress(0, 0, Tr.T("Čekám na dokončení instalátoru…"));
        FdrawcmdSetup.RunInstaller(exe, Ct);

        installed = false;
        try { installed = FdrawCmd.IsInstalled(out ver); } catch { }
        if (installed) Ok(Tr.F("fdrawcmd.sys je nainstalovaný a běží (verze {0}).", ver));
        else
        {
            Warn(Tr.T("Ovladač zatím neodpovídá. Zkus restartovat počítač."));
            Warn(Tr.T("Když to nepomůže: ovladač je z roku 2010 a Windows 11 ho může blokovat funkcí Integrita paměti. Start → Zabezpečení Windows → Zabezpečení zařízení → Podrobnosti izolace jádra → Integrita paměti: Vypnuto, pak restart."));
        }
    }

    // ================================================================ historie čtení a známka diskety

    private string HistoryPath => Path.Combine(Path.GetDirectoryName(AppSettings.FilePath)!, _h.Factory.Simulator != null ? "history-demo.csv" : "history.csv");

    private void RecordRead(DetectedDrive d, DiskImage img, SurfaceMap m)
    {
        int s0 = 0, s1 = 0;
        foreach (long l in m.Problems) { if (m.Chs(l).side == 0) s0++; else s1++; }
        RecordRead(d, img, s0 + s1, s0, s1, m[0] is SectorStatus.Ok or SectorStatus.Weak);
    }

    /// <summary>Zapíše čtení do historie a vypíše, co z ní plyne (strana, mechanika, nebo disketa).</summary>
    private void RecordRead(DetectedDrive d, DiskImage img, int problems, int side0, int side1, bool bootOk)
    {
        try
        {
            var hist = new ReadHistory(HistoryPath);
            var boot = bootOk ? img.Data.Take(img.Geometry.BytesPerSector).ToArray() : null;
            var rec = new ReadRecord(DateTime.Now, d.Id, ReadHistory.DiskKey(boot), img.Geometry.TotalSectors, problems, side0, side1);
            hist.Add(rec);
            foreach (var (warn, text) in hist.Analyze(rec))
                if (warn) Warn(text); else Dim(text);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private void ShowGrade((char grade, string text) g)
    {
        string line = Tr.T("Známka diskety: ") + g.text;
        if (g.grade == 'A') Ok(line); else if (g.grade == 'B') Warn(line); else Err(line);
    }

    /// <summary>Po čtení přes Greaseweazle změří otáčky (3 otáčky) a zapíše je do výpisu.</summary>
    private void LogGwRpm(GwSession gw)
    {
        try
        {
            var st = new RpmStats();
            gw.Rpm(3, st.Add, Ct);
            if (st.Count > 0) Dim(Tr.F("Otáčky mechaniky (změřeno po čtení): {0:0.0} ot./min", st.Rpm));
        }
        catch (OperationException) { }
    }

    // ================================================================ výpisy

    private void Report(OperationResult r)
    {
        foreach (var n in r.Notes) Dim("• " + n);
        foreach (var w in r.Warnings) Warn(w);
        if (r.BadSectors.Count > 0)
        {
            Err(Tr.F("Vadné sektory ({0}):", r.BadSectors.Count));
            foreach (var b in r.BadSectors.Take(30)) Err("   " + b);
            if (r.BadSectors.Count > 30) Err(Tr.F("   … a dalších {0}", r.BadSectors.Count - 30));
        }
        if (r.VerifyErrors.Count > 0)
        {
            Err(Tr.F("Kontrola po zápisu našla chyby ({0}):", r.VerifyErrors.Count));
            foreach (var b in r.VerifyErrors.Take(30)) Err("   " + b);
        }
    }

    private void ShowSurface(SurfaceMap m, System.Collections.Generic.IEnumerable<string> warnings)
    {
        int ok = m.Count(SectorStatus.Ok), weak = m.Count(SectorStatus.Weak), bad = m.Count(SectorStatus.Bad), wf = m.Count(SectorStatus.WriteFailed);
        _h.Log(Tr.F("Sektorů {0}: v pořádku {1}, slabých {2}, nečitelných {3}", m.Geometry.TotalSectors, ok, weak, bad) + (wf > 0 ? Tr.F(", selhal zápis {0}", wf) : ""),
               bad + wf > 0 ? LogKind.Error : weak > 0 ? LogKind.Warn : LogKind.Ok);
        foreach (long l in m.Problems.Take(20))
        {
            var (t, s, n) = m.Chs(l);
            Dim("   " + Tr.F("Stopa {0}, strana {1}, sektor {2}: {3}", t, s, n, Theme.CellName(TrackActivity.FromSurface(m[l]))) +
                (m.Reasons.TryGetValue(l, out var why) ? " — " + why : ""));
        }
        foreach (var w in warnings) Warn(w);
        if (bad + wf > 0) Err(Tr.T("Disketa má vadná místa — na důležitá data ji už nepoužívej."));
        else if (weak > 0) Warn(Tr.T("Disketa slábne — data z ní zkopíruj, na nová data ji raději nepoužívej."));
        else Ok(Tr.T("Povrch je v pořádku."));
    }

    private void ShowReport(FatCheckReport rep)
    {
        if (!rep.IsFat) { foreach (var i in rep.Issues) if (i.Severity == IssueSeverity.Error) Err(i.Message); else Warn(i.Message); return; }
        Info(Tr.F("Souborů {0}, adresářů {1}, obsazeno {2} KB, volno {3} KB", rep.Files, rep.Directories, rep.UsedBytes / 1024, rep.FreeBytes / 1024));
        if (rep.Issues.Count == 0) { Ok(Tr.T("Souborový systém je v pořádku.")); return; }
        foreach (var i in rep.Issues.OrderByDescending(i => i.Severity))
            _h.Log(i.Message + (i.Repairable ? "  [" + Tr.T("lze opravit") + "]" : ""),
                   i.Severity == IssueSeverity.Error ? LogKind.Error : i.Severity == IssueSeverity.Warning ? LogKind.Warn : LogKind.Dim);
    }
}
