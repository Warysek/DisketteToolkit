using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using AtariFloppy.Core;
using AtariFloppy.Core.Analysis;
using AtariFloppy.Core.App;
using AtariFloppy.Core.Drives.Diag;
using AtariFloppy.Core.Drives;
using AtariFloppy.Core.Formats;
using AtariFloppy.Core.Fs;
using AtariFloppy.Core.I18n;

namespace AtariFloppy.Tests;

internal static class Tests
{
    private static int _pass, _fail, _skip;
    private static string _tmp = "";

    private static int Main(string[] args)
    {
        _tmp = args.Length > 0 ? args[0] : Path.Combine(Path.GetTempPath(), "afloppy-tests");
        if (Directory.Exists(_tmp)) Directory.Delete(_tmp, true);
        Directory.CreateDirectory(_tmp);

        foreach (var m in typeof(Tests).GetMethods(System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)
                                        .Where(m => m.Name.StartsWith("T_")))
        {
            try { m.Invoke(null, null); _pass++; Console.WriteLine("  ok    " + m.Name); }
            // DTK_TESTS_STRICT=1 (GitHub): chybějící nástroj je chyba, ať se kontrola tiše nevypne
            catch (System.Reflection.TargetInvocationException e) when (e.InnerException is SkipException && Environment.GetEnvironmentVariable("DTK_TESTS_STRICT") != "1")
            {
                _skip++;
                Console.WriteLine("  skip  " + m.Name + ": " + e.InnerException.Message);
            }
            catch (System.Reflection.TargetInvocationException e)
            {
                _fail++;
                Console.WriteLine("  FAIL  " + m.Name + ": " + e.InnerException?.Message);
                Console.WriteLine(e.InnerException?.StackTrace?.Split('\n').FirstOrDefault());
            }
        }
        Console.WriteLine($"\n{_pass} ok, {_fail} selhalo" + (_skip > 0 ? $", {_skip} přeskočeno (chybí nástroj)" : ""));
        return _fail == 0 ? 0 : 1;
    }

    // ------------------------------------------------------------------ pomocné

    /// <summary>Test nejde spustit (chybí linuxový nástroj, na kterém se ověřuje) — není to chyba programu.</summary>
    private sealed class SkipException : Exception { public SkipException(string m) : base(m) { } }
    private static void Skip(string why) => throw new SkipException(why);

    private static void Assert(bool cond, string msg) { if (!cond) throw new Exception(msg); }
    private static void Eq<T>(T expected, T actual, string what)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual)) throw new Exception($"{what}: čekal jsem {expected}, je {actual}");
    }

    private static string Sh(string exe, string args, out int code)
    {
        Process p;
        try
        {
            p = Process.Start(new ProcessStartInfo(exe, args)
            {
                RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
            })!;
        }
        catch (System.ComponentModel.Win32Exception) { throw new SkipException("chybí program " + exe); }
        string o = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
        p.WaitForExit();
        code = p.ExitCode;
        return o;
    }

    /// <summary>Místní web server pro testy stahování (python3, na Windows python).</summary>
    private static Process HttpServer(int port, string dir)
    {
        foreach (var exe in new[] { "python3", "python" })
        {
            Process p;
            try
            {
                p = Process.Start(new ProcessStartInfo(exe, $"-m http.server {port} --bind 127.0.0.1")
                { WorkingDirectory = dir, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true })!;
            }
            catch (System.ComponentModel.Win32Exception) { continue; }
            // počkat, až server poslouchá (na Windows startuje python pomaleji)
            for (int i = 0; i < 50 && !p.HasExited; i++)
            {
                try { using var c = new System.Net.Sockets.TcpClient("127.0.0.1", port); return p; }
                catch (System.Net.Sockets.SocketException) { System.Threading.Thread.Sleep(100); }
            }
            if (!p.HasExited) return p;
            // skončil hned: na Windows je „python3“ často jen odkaz na Microsoft Store
        }
        throw new SkipException("chybí python3");
    }

    private static DiskImage RandomImage(DiskGeometry g, int seed)
    {
        var img = new DiskImage(g);
        new Random(seed).NextBytes(img.Data);
        return img;
    }

    private static string Path_(string name) => Path.Combine(_tmp, name);

    // ------------------------------------------------------------------ formáty

    private static void T_Geometry_Basics()
    {
        Eq(737280L, DiskGeometry.Dd720.SizeBytes, "720K velikost");
        Eq(1474560L, DiskGeometry.Hd1440.SizeBytes, "1.44M velikost");
        Eq(9L, DiskGeometry.Dd720.Lba(0, 1), "LBA stopa 0 strana 1");
        Eq(18L, DiskGeometry.Dd720.Lba(1, 0), "LBA stopa 1 strana 0");
        Eq((79, 1, 8), DiskGeometry.Dd720.Chs(DiskGeometry.Dd720.Lba(79, 1, 8)), "Chs je opak Lba");
        Assert(DiskGeometry.TryParse("82x2x10", out var g) && g.TotalSectors == 1640, "parse 82x2x10");
        Assert(!DiskGeometry.TryParse("80x3x9", out _), "3 strany neplatné");
    }

    private static void T_St_GuessGeometry_FromSize()
    {
        (long size, string expect)[] cases =
        {
            (737280, "80x2x9"), (368640, "80x1x9"), (819200, "80x2x10"), (901120, "80x2x11"),
            (1474560, "80x2x18"), (829440, "81x2x10"), (839680, "82x2x10"), (746496, "81x2x9"),
        };
        foreach (var (size, expect) in cases)
        {
            var g = StFormat.GuessGeometry(new byte[size]); // bez BPB → podle velikosti
            Eq(expect, g?.Short, $"velikost {size}");
        }
    }

    private static void T_St_GuessGeometry_PrefersBootSector()
    {
        // 80×1×9 a 40×2×9 mají stejnou velikost — rozhodne boot sektor.
        var img = DiskFormatter.CreateBlank(new DiskGeometry(80, 1, 9), FormatStyle.Atari, null, new Random(1));
        var g = StFormat.GuessGeometry(img.Data);
        Eq("80x1x9", g?.Short, "SS podle BPB");
    }

    private static void T_Msa_RoundTrip_RandomAndRuns()
    {
        foreach (var geom in new[] { DiskGeometry.Dd720, new DiskGeometry(82, 2, 10), DiskGeometry.Ss360, new DiskGeometry(80, 2, 11) })
        {
            var img = RandomImage(geom, 42);
            // přidáme běhy, samotné E5, běhy E5 a prázdné stopy
            for (int i = 0; i < 3000; i++) img.Data[i] = 0;
            for (int i = 3000; i < 3100; i++) img.Data[i] = 0xE5;
            img.Data[4000] = 0xE5; img.Data[4002] = 0xE5; img.Data[4003] = 0xE5;
            Array.Clear(img.Data, geom.TrackSize * 5, geom.TrackSize * 3);
            var packed = MsaFormat.Save(img);
            var back = MsaFormat.Load(packed);
            Eq(geom, back.Geometry, "MSA geometrie");
            Assert(back.Data.SequenceEqual(img.Data), $"MSA data {geom.Short}");
        }
    }

    private static void T_Msa_CompatibleWithHatari()
    {
        // Náš MSA → hmsa (Hatari) → ST musí dát stejná data, a naopak.
        var img = DiskFormatter.CreateBlank(DiskGeometry.Dd720, FormatStyle.Atari, "HATARI", new Random(7));
        var rnd = new Random(5);
        for (int i = 20000; i < 60000; i++) img.Data[i] = (byte)(rnd.Next(4) == 0 ? 0xE5 : rnd.Next(3));
        // hmsa si výstupní jméno odvodí sám (x.msa → x.st), proto každý směr ve vlastní složce
        string d1 = Path_("hmsa1"), d2 = Path_("hmsa2");
        Directory.CreateDirectory(d1); Directory.CreateDirectory(d2);
        string msa = Path.Combine(d1, "ours.msa");
        File.WriteAllBytes(msa, MsaFormat.Save(img));
        Sh("hmsa", $"\"{msa}\"", out int code);
        _ = code; // hmsa vrací 1 i při úspěchu, rozhoduje obsah výsledku
        Assert(File.ReadAllBytes(Path.Combine(d1, "ours.st")).SequenceEqual(img.Data), "Hatari rozbalil náš MSA jinak");

        string st2 = Path.Combine(d2, "hat.st");
        File.WriteAllBytes(st2, img.Data);
        Sh("hmsa", $"\"{st2}\"", out code);

        var back = MsaFormat.Load(File.ReadAllBytes(Path.Combine(d2, "hat.msa")));
        Assert(back.Data.SequenceEqual(img.Data), "Hatari MSA jsme rozbalili jinak");
    }

    private static void T_Msa_RejectsTruncated()
    {
        var packed = MsaFormat.Save(RandomImage(DiskGeometry.Dd720, 1));
        var cut = packed.Take(packed.Length - 100).ToArray();
        try { MsaFormat.Load(cut); throw new Exception("useknutý MSA prošel"); }
        catch (FormatException) { }
    }

    private static void T_Dim_RoundTrip()
    {
        var img = DiskFormatter.CreateBlank(new DiskGeometry(80, 2, 10), FormatStyle.Atari, null, new Random(2));
        var dim = DimFormat.Save(img);
        Eq(32 + 819200, dim.Length, "DIM délka");
        var back = DimFormat.Load(dim);
        Eq("80x2x10", back.Geometry.Short, "DIM geometrie");
        Assert(back.Data.SequenceEqual(img.Data), "DIM data");
    }

    // ------------------------------------------------------------------ ImageDisk (.IMD)

    private static void ThrowsInvalidData(Action action, string what)
    {
        try { action(); }
        catch (InvalidDataException) { return; }
        throw new Exception(what + ": expected InvalidDataException");
    }

    /// <summary>Two tracks written by hand: maps, interleave, all record types, 4 sectors of 512 B each.</summary>
    private static byte[] SyntheticImd()
    {
        var ms = new MemoryStream();
        void Bytes(params int[] values) { foreach (int v in values) ms.WriteByte((byte)v); }
        void Full(int record, int seed)
        {
            ms.WriteByte((byte)record);
            for (int i = 0; i < 512; i++) ms.WriteByte((byte)((i + seed) % 251));
        }
        var header = System.Text.Encoding.ASCII.GetBytes("IMD 1.18: 02/03/2020 10:20:30\r\nTest disk\r\nsecond line\r\n");
        ms.Write(header, 0, header.Length);
        Bytes(0x1A);
        // cylinder 0, head 0, MFM 250 kbps, ids 3 1 2 4, with cylinder map and head map
        Bytes(5, 0, 0x80 | 0x40 | 0, 4, 2, 3, 1, 2, 4, 7, 7, 7, 7, 0, 0, 0, 0);
        Full(1, 1);          // id 3 normal
        Bytes(2, 0xE5);      // id 1 compressed
        Full(3, 2);          // id 2 deleted mark
        Bytes(0);            // id 4 unavailable
        // cylinder 0, head 1, ids 1 2 3 4
        Bytes(5, 0, 1, 4, 2, 1, 2, 3, 4);
        Full(5, 3);          // id 1 data error
        Bytes(8, 0x11);      // id 2 compressed, deleted + data error
        Bytes(2, 0);         // id 3 compressed zeros
        Full(1, 4);          // id 4 normal
        return ms.ToArray();
    }

    private static void T_Imd_ParseWriteIdentical()
    {
        var file = SyntheticImd();
        var imd = ImdFormat.Parse(file);
        Eq(2, imd.Tracks.Count, "IMD tracks");
        Assert(imd.Text.StartsWith("IMD 1.18: 02/03/2020 10:20:30\r\n"), "IMD header line");
        Eq("Test disk\r\nsecond line\r\n", imd.Comment, "IMD comment");
        var first = imd.Tracks[0];
        Assert(first.SectorIds.SequenceEqual(new byte[] { 3, 1, 2, 4 }), "IMD numbering map");
        Assert(first.CylinderMap!.SequenceEqual(new byte[] { 7, 7, 7, 7 }), "IMD cylinder map");
        Assert(first.HeadMap!.SequenceEqual(new byte[] { 0, 0, 0, 0 }), "IMD head map");
        Eq(ImdSectorStatus.DeletedMark, first.Sectors[2].Status, "IMD deleted mark");
        Eq(ImdSectorStatus.Unavailable, first.Sectors[3].Status, "IMD unavailable");
        Assert(first.Sectors[1].Data.Length == 512 && first.Sectors[1].Data.All(b => b == 0xE5), "IMD compressed record");
        var second = imd.Tracks[1];
        Assert(second.CylinderMap == null && second.HeadMap == null, "IMD without maps");
        Eq(ImdSectorStatus.DataError, second.Sectors[0].Status, "IMD data error");
        Eq(ImdSectorStatus.DeletedDataError, second.Sectors[1].Status, "IMD deleted data error");
        Assert(ImdFormat.Write(imd).SequenceEqual(file), "IMD parse + write must be byte-identical");
    }

    private static void T_Imd_LoadMarksSectors()
    {
        Eq(ImageKind.Imd, ImageFile.Detect("x.bin", SyntheticImd()), "IMD detect by magic");
        var r = ImdFormat.Load(SyntheticImd());
        Eq("1x2x4", r.Image.Geometry.Short, "IMD geometry");
        Eq("Test disk\nsecond line", r.Text, "IMD comment text");
        Assert(r.Problems.Select(p => p.Lba).SequenceEqual(new long[] { 1, 3, 4, 5 }), "IMD problem LBAs");
        Eq(ImdSectorStatus.Unavailable, r.Problems[1].Status, "IMD problem status");
        Assert(r.Image.Data.Skip(0).Take(512).All(b => b == 0xE5), "IMD: id 1 lands at LBA 0");
        Assert(r.Image.Data.Skip(3 * 512).Take(512).All(b => b == 0), "IMD: unavailable sector is zeros");
        Eq(1, r.Warnings.Count, "IMD warning about not normal sectors");
    }

    private static void T_Imd_RoundTripDiskImage()
    {
        foreach (var geometry in new[] { DiskGeometry.Dd720, DiskGeometry.Hd1440 })
        {
            var img = DiskFormatter.CreateBlank(geometry, FormatStyle.Pc, null, new Random(5));
            var imd = ImdFormat.Parse(ImdFormat.Save(img));
            Eq(geometry.IsHighDensity ? 3 : 5, imd.Tracks[0].Mode, "IMD mode " + geometry.Short);
            var back = ImdFormat.Load(ImdFormat.Save(img));
            Eq(geometry, back.Image.Geometry, "IMD geometry " + geometry.Short);
            Assert(back.Image.Data.SequenceEqual(img.Data), "IMD data " + geometry.Short);
            Assert(back.Warnings.Count == 0 && back.Problems.Count == 0, "IMD plain image has no warnings");
        }
        // sectors a rescue could not read stay unavailable instead of zeros
        var damaged = DiskFormatter.CreateBlank(DiskGeometry.Dd720, FormatStyle.Pc, null, new Random(6));
        var loaded = ImdFormat.Load(ImdFormat.Save(damaged, new HashSet<long> { 5, 100 }, "rescued"));
        Assert(loaded.Problems.Select(p => p.Lba).SequenceEqual(new long[] { 5, 100 }), "IMD unavailable LBAs");
        Eq("rescued", loaded.Text, "IMD saved comment");
    }

    private static void T_Imd_MixedLayoutWarns()
    {
        var img = DiskFormatter.CreateBlank(DiskGeometry.Dd720, FormatStyle.Pc, null, new Random(7));
        var imd = ImdFormat.FromDiskImage(img, null, null, new DateTime(2020, 3, 2, 10, 20, 30));
        Assert(imd.Text.StartsWith("IMD 1.18: 02/03/2020 10:20:30\r\n"), "IMD created header");
        ImdSector[] Sectors(int count, int size) =>
            Enumerable.Range(0, count).Select(i => new ImdSector(ImdSectorStatus.Normal, new byte[size])).ToArray();
        imd.Tracks.Add(new ImdTrack { Mode = 5, Cylinder = 80, Head = 0, SectorSize = 512, SectorIds = new byte[] { 1, 2, 3 }, Sectors = Sectors(3, 512) });
        imd.Tracks.Add(new ImdTrack { Mode = 2, Cylinder = 80, Head = 1, SectorSize = 128, SectorIds = new byte[] { 1, 2 }, Sectors = Sectors(2, 128) });
        var r = ImdFormat.Load(ImdFormat.Write(imd));
        Eq(DiskGeometry.Dd720, r.Image.Geometry, "mixed IMD keeps the common layout");
        Assert(r.Image.Data.SequenceEqual(img.Data), "mixed IMD data");
        Eq(1, r.Warnings.Count, "mixed IMD warning");
        Assert(r.Warnings[0].Contains("80.0") && r.Warnings[0].Contains("80.1"), "warning names the odd tracks");
    }

    private static void T_Imd_AbsentTracksStayUnavailable()
    {
        var img = DiskFormatter.CreateBlank(DiskGeometry.Dd720, FormatStyle.Pc, null, new Random(8));
        var imd = ImdFormat.FromDiskImage(img, null, null, DateTime.Now);
        imd.Tracks.RemoveAt(imd.Tracks.Count - 1);   // cylinder 79, head 1
        var r = ImdFormat.Load(ImdFormat.Write(imd));
        Eq(9, r.Problems.Count, "absent track sectors are problems");
        Assert(r.Problems.All(p => p.Status == ImdSectorStatus.Unavailable), "absent track sectors are unavailable");
        var again = ImdFormat.Load(ImdFormat.Save(r.Image, r.Problems.Select(p => p.Lba).ToHashSet()));
        Eq(9, again.Problems.Count, "re-saved IMD keeps them unavailable");
    }

    private static void T_Imd_RejectsMemoryBomb()
    {
        // 40 tracks of 255 compressed 8 KB sectors: a ~30 KB file that would expand to 80 MB
        var ms = new MemoryStream();
        var header = System.Text.Encoding.ASCII.GetBytes("IMD 1.18\r\n\u001A");
        ms.Write(header, 0, header.Length);
        for (int cylinder = 0; cylinder < 40; cylinder++)
        {
            ms.Write(new byte[] { 5, (byte)cylinder, 0, 255, 6 }, 0, 5);
            for (int id = 1; id <= 255; id++) ms.WriteByte((byte)id);
            for (int id = 1; id <= 255; id++) { ms.WriteByte(2); ms.WriteByte(0); }
        }
        Assert(ms.Length < 40000, "bomb file is small");
        ThrowsInvalidData(() => ImdFormat.Parse(ms.ToArray()), "memory bomb");
    }

    private static void T_Imd_RejectsBadFiles()
    {
        var file = SyntheticImd();
        ThrowsInvalidData(() => ImdFormat.Parse(file.Take(file.Length - 10).ToArray()), "truncated data");
        ThrowsInvalidData(() => ImdFormat.Parse(file.Take(file.Length - 515).ToArray()), "truncated track");
        ThrowsInvalidData(() => ImdFormat.Parse(System.Text.Encoding.ASCII.GetBytes("IMD 1.18: no end of comment")), "no 0x1A");
        ThrowsInvalidData(() => ImdFormat.Parse(System.Text.Encoding.ASCII.GetBytes("not an imd file\u001A")), "no magic");
        var badMode = (byte[])file.Clone();
        badMode[Array.IndexOf(badMode, (byte)0x1A) + 1] = 9;
        ThrowsInvalidData(() => ImdFormat.Parse(badMode), "mode 9");
        var garbage = new byte[2000];
        new Random(1).NextBytes(garbage);
        System.Text.Encoding.ASCII.GetBytes("IMD 1.18\u001A").CopyTo(garbage, 0);
        try { ImdFormat.Parse(garbage); } catch (InvalidDataException) { }
        ThrowsInvalidData(() => ImdFormat.Load(System.Text.Encoding.ASCII.GetBytes("IMD 1.18\r\n\u001A")), "no tracks");
        // 1000 kbps (ED) has no IMD mode
        bool refused = false;
        try { ImdFormat.Save(new DiskImage(new DiskGeometry(80, 2, 36))); }
        catch (NotSupportedException) { refused = true; }
        Assert(refused, "ED image must be refused");
    }

    private static void T_ImageFile_DetectForeignFormats()
    {
        Eq(ImageKind.Stx, ImageFile.Detect("x.bin", System.Text.Encoding.ASCII.GetBytes("RSY\0abcd")), "STX");
        Eq(ImageKind.Ipf, ImageFile.Detect("x.bin", System.Text.Encoding.ASCII.GetBytes("CAPS1234")), "IPF");
        Eq(ImageKind.Scp, ImageFile.Detect("x.scp", System.Text.Encoding.ASCII.GetBytes("SCPxxxx")), "SCP");
        Eq(ImageKind.Hfe, ImageFile.Detect("x.hfe", System.Text.Encoding.ASCII.GetBytes("HXCPICFE")), "HFE");
        string p = Path_("game.stx");
        File.WriteAllBytes(p, System.Text.Encoding.ASCII.GetBytes("RSY\0" + new string('x', 100)));
        var l = ImageFile.Load(p);
        Assert(l.Image == null && l.NotLoadedReason != null, "STX zatím jen rozpoznat");
        Eq(Verdict.NotWritable, ImageAnalysis.AssessForStandardDrive(l).Verdict, "STX verdikt");
    }

    // ------------------------------------------------------------------ boot sektor a FAT

    private static void T_Boot_Checksum()
    {
        var b = new byte[512];
        new Random(4).NextBytes(b);
        BootSector.MakeExecutable(b);
        Assert(new BootSector(b).IsExecutable, "MakeExecutable");
        BootSector.EnsureNotExecutable(b);
        Assert(!new BootSector(b).IsExecutable, "EnsureNotExecutable");
    }

    private static void T_Blank_AllStyles_ValidForMtools()
    {
        foreach (FormatStyle style in Enum.GetValues(typeof(FormatStyle)))
            foreach (var g in new[] { DiskGeometry.Dd720, DiskGeometry.Hd1440, new DiskGeometry(80, 2, 10), DiskGeometry.Ss360 })
            {
                var img = DiskFormatter.CreateBlank(g, style, "TEST", new Random(11));
                var bs = img.BootSector;
                Assert(bs.BpbLooksValid, $"{style} {g.Short} BPB");
                Assert(!bs.IsExecutable, $"{style} {g.Short} nesmí být spustitelný");
                Eq(g.TotalSectors, bs.TotalSectors, "celkem sektorů");
                if (style == FormatStyle.Atari && !g.IsHighDensity) Eq(5, bs.SectorsPerFat, "Atari SPF");
                if (style != FormatStyle.Atari) Assert(bs.WindowsLikelyReadable, $"{style} má být čitelný pro Windows");

                string f = Path_($"blank_{style}_{g.Short}.st");
                File.WriteAllBytes(f, img.Data);
                string o = Sh("mdir", $"-i \"{f}\" ::", out int code);
                Eq(0, code, $"mdir {style} {g.Short}: {o}");
                var v = Fat12Volume.TryOpen(img.Data, out _)!;
                Eq("TEST", v.GetVolumeLabel(), "jmenovka");
                Eq(0, v.UsedClusters, "prázdný disk");
            }
    }

    private static void T_Hybrid_HasUniqueAtariSerial()
    {
        var a = DiskFormatter.CreateBlank(DiskGeometry.Dd720, FormatStyle.Hybrid, null, new Random(1));
        var b = DiskFormatter.CreateBlank(DiskGeometry.Dd720, FormatStyle.Hybrid, null, new Random(2));
        Assert(a.BootSector.AtariSerial != b.BootSector.AtariSerial, "sériová čísla se musí lišit");
        Eq(0xEB, (int)a.Data[0], "PC skok");
    }

    private static void T_Fat_ReadsFilesWrittenByMtools()
    {
        var img = DiskFormatter.CreateBlank(DiskGeometry.Dd720, FormatStyle.Atari, null, new Random(12));
        string st = Path_("files.st");
        File.WriteAllBytes(st, img.Data);

        var rnd = new Random(8);
        var big = new byte[150_000]; rnd.NextBytes(big);
        var small = System.Text.Encoding.ASCII.GetBytes("Ahoj Atari!\r\n");
        File.WriteAllBytes(Path_("BIG.PRG"), big);
        File.WriteAllBytes(Path_("README.TXT"), small);
        Sh("mmd", $"-i \"{st}\" ::AUTO", out int c0); Eq(0, c0, "mmd");
        Sh("mcopy", $"-i \"{st}\" \"{Path_("BIG.PRG")}\" ::AUTO/BIG.PRG", out int c1); Eq(0, c1, "mcopy big");
        Sh("mcopy", $"-i \"{st}\" \"{Path_("README.TXT")}\" ::README.TXT", out int c2); Eq(0, c2, "mcopy small");

        var loaded = ImageFile.Load(st);
        var v = Fat12Volume.TryOpen(loaded.Image!.Data, out _)!;
        var all = v.ListAll();
        var bigE = all.Single(e => e.Path == "AUTO\\BIG.PRG");
        var smallE = all.Single(e => e.Path == "README.TXT");
        Assert(all.Any(e => e.Path == "AUTO" && e.IsDirectory), "adresář AUTO");
        Assert(v.ReadFile(bigE).SequenceEqual(big), "obsah BIG.PRG");
        Assert(v.ReadFile(smallE).SequenceEqual(small), "obsah README.TXT");
        Assert(v.UsedClusters >= 150_000 / 1024, "obsazené clustery");
    }

    private static void T_Assessment()
    {
        var ok = new LoadedImage { Kind = ImageKind.St, Image = DiskFormatter.CreateBlank(DiskGeometry.Dd720, FormatStyle.Atari) };
        Eq(Verdict.Writable, ImageAnalysis.AssessForStandardDrive(ok).Verdict, "720 zelená");
        var ten = new LoadedImage { Kind = ImageKind.Msa, Image = DiskFormatter.CreateBlank(new DiskGeometry(80, 2, 10), FormatStyle.Atari) };
        Eq(Verdict.ContentOnly, ImageAnalysis.AssessForStandardDrive(ten).Verdict, "10 sektorů s FAT žlutá");
        var raw10 = new LoadedImage { Kind = ImageKind.Msa, Image = RandomImage(new DiskGeometry(80, 2, 10), 3) };
        Eq(Verdict.NotWritable, ImageAnalysis.AssessForStandardDrive(raw10).Verdict, "10 sektorů bez FAT červená");
        var extra = new LoadedImage { Kind = ImageKind.St, Image = DiskFormatter.CreateBlank(new DiskGeometry(82, 2, 9), FormatStyle.Atari) };
        Assert(ImageAnalysis.AssessForStandardDrive(extra).Verdict != Verdict.Writable, "82 stop není zelená");
    }

    // ------------------------------------------------------------------ operace s mechanikou (simulace)

    private static void T_Read_Standard720()
    {
        var src = DiskFormatter.CreateBlank(DiskGeometry.Dd720, FormatStyle.Pc, null, new Random(1));
        for (int i = 20 * 512; i < src.Data.Length; i++) src.Data[i] = (byte)(i * 7);
        var dev = new MemoryDevice(src);
        var r = new OperationResult();
        var img = DiskOperations.ReadDisk(dev, SideMode.Auto, r);
        Eq("80x2x9", img.Geometry.Short, "geometrie");
        Assert(img.Data.SequenceEqual(src.Data), "data");
        Assert(r.Success, "bez chyb");
    }

    private static void T_Read_SingleSidedByBpb()
    {
        var ss = DiskFormatter.CreateBlank(DiskGeometry.Ss360, FormatStyle.Atari, null, new Random(1));
        for (int i = 10 * 512; i < ss.Data.Length; i++) ss.Data[i] = (byte)(i * 3);
        // Na fyzické DS disketě leží SS data jen na straně 0.
        var dev = new MemoryDevice { Formatted = DiskGeometry.Dd720 };
        for (int t = 0; t < 80; t++)
            Buffer.BlockCopy(ss.Data, (int)ss.Geometry.Offset(t, 0), dev.Disk, (int)DiskGeometry.Dd720.Offset(t, 0), 9 * 512);
        var r = new OperationResult();
        var img = DiskOperations.ReadDisk(dev, SideMode.Auto, r);
        Eq("80x1x9", img.Geometry.Short, "SS geometrie");
        Assert(img.Data.SequenceEqual(ss.Data), "SS data");
    }

    private static void T_Read_BadAndFlakySectors()
    {
        var src = RandomImage(DiskGeometry.Dd720, 5);
        var dev = new MemoryDevice(src);
        long bad = DiskGeometry.Dd720.Lba(10, 1, 4);   // stopa 10, strana 1, sektor 5
        dev.UnreadableSectors.Add(bad);
        dev.FlakySectors[DiskGeometry.Dd720.Lba(20, 0, 0)] = 2; // napoprvé celá stopa selže, pak se přečte
        var r = new OperationResult();
        var img = DiskOperations.ReadDisk(dev, SideMode.Double, r);
        Eq(1, r.BadSectors.Count, "počet vadných");
        Eq(new BadSector(10, 1, 5, SectorErrors.Explain(new SectorIOException("CRC chyba", 23))), r.BadSectors[0], "vadný sektor");
        Assert(img.Data.Skip((int)bad * 512).Take(512).All(b => b == 0), "vadný sektor vynulovaný");
        // všechno ostatní sedí
        var expect = (byte[])src.Data.Clone();
        Array.Clear(expect, (int)bad * 512, 512);
        Assert(img.Data.SequenceEqual(expect), "zbytek dat");
    }

    private static void T_Read_WarnsOnTenSectorBpb()
    {
        var ten = DiskFormatter.CreateBlank(new DiskGeometry(80, 2, 10), FormatStyle.Atari, null, new Random(1));
        var dev = new MemoryDevice { Formatted = DiskGeometry.Dd720 };
        Buffer.BlockCopy(ten.Data, 0, dev.Disk, 0, 512);
        var r = new OperationResult();
        DiskOperations.ReadDisk(dev, SideMode.Auto, r);
        Assert(r.Warnings.Any(w => w.Contains("10 sektorů")), "varování o 10 sektorech");
    }

    private static void T_Read_Unformatted()
    {
        var dev = new MemoryDevice();
        try { DiskOperations.ReadDisk(dev, SideMode.Auto, new OperationResult()); throw new Exception("prošlo"); }
        catch (OperationException e) { Assert(e.Message.Contains("nerozpoznala"), e.Message); }
    }

    private static void T_Write_WithFormatAndVerify()
    {
        var src = RandomImage(DiskGeometry.Dd720, 6);
        var dev = new MemoryDevice(); // nenaformátovaná
        var r = new OperationResult();
        DiskOperations.WriteImage(dev, src, format: true, verify: true, r);
        Eq(80, dev.FormatCalls, "formát 80 stop");
        Assert(r.Success, "bez chyb");
        Assert(dev.Disk.Take(src.Data.Length).SequenceEqual(src.Data), "zapsaná data");
        Assert(!dev.Locked, "odemčeno");
    }

    private static void T_Write_SingleSidedOntoDoubleSided()
    {
        var ss = DiskFormatter.CreateBlank(DiskGeometry.Ss360, FormatStyle.Atari, null, new Random(1));
        for (int i = 10 * 512; i < ss.Data.Length; i++) ss.Data[i] = (byte)(i * 5);
        var dev = new MemoryDevice(DiskFormatter.CreateBlank(DiskGeometry.Dd720, FormatStyle.Pc));
        var r = new OperationResult();
        DiskOperations.WriteImage(dev, ss, false, true, r);
        Assert(r.Success, "bez chyb");
        // a zpětné přečtení dá stejný SS image
        var back = DiskOperations.ReadDisk(dev, SideMode.Auto, new OperationResult());
        Eq("80x1x9", back.Geometry.Short, "SS zpět");
        Assert(back.Data.SequenceEqual(ss.Data), "SS data zpět");
    }

    private static void T_Write_VerifyDetectsCorruption()
    {
        var src = RandomImage(DiskGeometry.Dd720, 7);
        var dev = new MemoryDevice(DiskFormatter.CreateBlank(DiskGeometry.Dd720, FormatStyle.Pc));
        dev.SilentlyCorrupt.Add(DiskGeometry.Dd720.Lba(33, 0, 2));
        var r = new OperationResult();
        DiskOperations.WriteImage(dev, src, false, true, r);
        Eq(1, r.VerifyErrors.Count, "chyby kontroly");
        Eq(33, r.VerifyErrors[0].Track, "stopa");
        Eq(3, r.VerifyErrors[0].Sector, "sektor");
    }

    private static void T_Write_RejectsWrongMediaAndFormats()
    {
        var src = RandomImage(DiskGeometry.Dd720, 8);
        var hdDisk = new MemoryDevice(DiskFormatter.CreateBlank(DiskGeometry.Hd1440, FormatStyle.Pc));
        try { DiskOperations.WriteImage(hdDisk, src, false, false, new OperationResult()); throw new Exception("prošlo"); }
        catch (OperationException e) { Assert(e.Message.Contains("9 sektorů") && e.Message.Contains("18"), e.Message); }

        var tenSector = RandomImage(new DiskGeometry(80, 2, 10), 9);
        try { DiskOperations.WriteImage(new MemoryDevice(), tenSector, true, false, new OperationResult()); throw new Exception("prošlo"); }
        catch (OperationException e) { Assert(e.Message.Contains("neumí"), e.Message); }

        var prot = new MemoryDevice(DiskFormatter.CreateBlank(DiskGeometry.Dd720, FormatStyle.Pc)) { WriteProtected = true };
        try { DiskOperations.WriteImage(prot, src, false, false, new OperationResult()); throw new Exception("prošlo"); }
        catch (OperationException e) { Assert(e.Message.Contains("chráněná"), e.Message); }
        Assert(!prot.Locked, "po chybě odemčeno");
    }

    private static void T_Format_MarksBadClusters()
    {
        var dev = new MemoryDevice();
        long bad = DiskGeometry.Dd720.Lba(40, 1, 3);
        dev.UnreadableSectors.Add(bad);
        var r = new OperationResult();
        DiskOperations.Format(dev, DiskGeometry.Dd720, FormatStyle.Hybrid, "HOROPC", quick: false, verify: true, r);
        Eq(1, r.BadSectors.Count, "nalezený vadný sektor");

        var disk = dev.Disk.Take((int)DiskGeometry.Dd720.SizeBytes).ToArray();
        dev.UnreadableSectors.Clear();
        var v = Fat12Volume.TryOpen(disk, out _)!;
        var layout = DiskFormatter.ComputeLayout(DiskGeometry.Dd720, FormatStyle.Hybrid);
        int cluster = (int)((bad - layout.SystemSectors) / layout.SectorsPerCluster) + 2;
        Eq(0xFF7, v.NextCluster(cluster), "cluster označen jako vadný");
        Eq("HOROPC", v.GetVolumeLabel(), "jmenovka");

        string f = Path_("formatted.st");
        File.WriteAllBytes(f, disk);
        string o = Sh("mdir", $"-i \"{f}\" ::", out int code);
        Eq(0, code, "mdir: " + o);
        string info = Sh("minfo", $"-i \"{f}\" ::", out _);
        Assert(o.Contains("HOROPC"), "mtools vidí jmenovku");
        _ = info;
    }

    private static void T_Format_QuickNeedsFormattedDisk()
    {
        try { DiskOperations.Format(new MemoryDevice(), DiskGeometry.Dd720, FormatStyle.Atari, null, true, false, new OperationResult()); throw new Exception("prošlo"); }
        catch (OperationException e) { Assert(e.Message.Contains("Rychlý"), e.Message); }

        var dev = new MemoryDevice(RandomImage(DiskGeometry.Dd720, 1));
        DiskOperations.Format(dev, DiskGeometry.Dd720, FormatStyle.Atari, null, true, false, new OperationResult());
        Eq(0, dev.FormatCalls, "rychlý formát bez nízkoúrovňového");
        Assert(Fat12Volume.TryOpen(dev.Disk.Take(737280).ToArray(), out _)!.ListAll().Count == 0, "prázdný adresář");
    }

    private static void T_NoDisk()
    {
        var dev = new MemoryDevice(RandomImage(DiskGeometry.Dd720, 1)) { Present = false };
        try { DiskOperations.ReadDisk(dev, SideMode.Auto, new OperationResult()); throw new Exception("prošlo"); }
        catch (OperationException e) { Assert(e.Message.Contains("není disketa"), e.Message); }
    }


    // ------------------------------------------------------------------ test povrchu

    private static void T_Surface_ReadOnly_MapsWeakAndBad()
    {
        var src = RandomImage(DiskGeometry.Dd720, 21);
        var dev = new MemoryDevice(src);
        long bad = DiskGeometry.Dd720.Lba(5, 0, 2), weak = DiskGeometry.Dd720.Lba(60, 1, 8);
        dev.UnreadableSectors.Add(bad);
        dev.FlakySectors[weak] = 2; // celá stopa selže, sektor sám napoprvé taky, pak projde
        var r = SurfaceTest.Run(dev, WriteTestMode.None);
        Eq(SectorStatus.Bad, r.Map[bad], "vadný");
        Eq(SectorStatus.Weak, r.Map[weak], "slabý");
        Eq(1, r.Map.Count(SectorStatus.Bad), "počet vadných");
        var expect = (byte[])src.Data.Clone();
        Array.Clear(expect, (int)bad * 512, 512);
        Assert(r.Contents.Data.SequenceEqual(expect), "obsah");
        Eq(0, dev.FormatCalls, "nic nezapsáno");
    }

    private static void T_Surface_PreserveData_RestoresContent()
    {
        var src = RandomImage(DiskGeometry.Dd720, 22);
        var dev = new MemoryDevice(src);
        long corrupt = DiskGeometry.Dd720.Lba(30, 1, 4);
        long unreadable = DiskGeometry.Dd720.Lba(70, 0, 0);
        dev.SilentlyCorrupt.Add(corrupt);
        dev.UnreadableSectors.Add(unreadable);
        bool backupCalled = false;
        var r = SurfaceTest.Run(dev, WriteTestMode.PreserveData, beforeWrite: res => { backupCalled = true; Assert(res.Contents.Data.Length == 737280, "záloha"); });
        Assert(backupCalled, "záloha před zápisem");
        Eq(SectorStatus.WriteFailed, r.Map[corrupt], "zápis selhal");
        Assert(r.RestoreFailures.Contains(corrupt), "hlášené neobnovení");
        Eq(1, r.TracksSkippedForWrite, "stopa s nečitelným sektorem vynechána");
        // všechno kromě poškozeného sektoru je zpět beze změny
        for (long l = 0; l < 1440; l++)
        {
            if (l == corrupt) continue;
            for (int k = 0; k < 512; k++)
                if (dev.Disk[l * 512 + k] != src.Data[l * 512 + k]) throw new Exception($"sektor {l} se změnil");
        }
        Assert(!dev.Locked, "odemčeno");
    }

    private static void T_Surface_Destructive()
    {
        var dev = new MemoryDevice(RandomImage(DiskGeometry.Dd720, 23));
        var r = SurfaceTest.Run(dev, WriteTestMode.Destructive);
        Eq(1440, r.Map.Count(SectorStatus.Ok), "vše OK");
        var fresh = DiskOperations.BuildFilesystem(DiskGeometry.Dd720, FormatStyle.Hybrid, null, r.Map.Problems, out _);
        Assert(fresh.BootSector.BpbLooksValid, "nový FS");
    }

    // ------------------------------------------------------------------ kontrola a oprava FAT

    private static string MakeFatImage(string name, FormatStyle style, out byte[] big, out byte[] small)
    {
        var img = DiskFormatter.CreateBlank(DiskGeometry.Dd720, style, "TEST", new Random(31));
        string st = Path_(name);
        File.WriteAllBytes(st, img.Data);
        var rnd = new Random(32);
        big = new byte[60_000]; rnd.NextBytes(big);
        small = new byte[1500]; rnd.NextBytes(small);
        File.WriteAllBytes(Path_("A.BIN"), big);
        File.WriteAllBytes(Path_("B.BIN"), small);
        Sh("mmd", $"-i \"{st}\" ::GAMES", out int c0); Eq(0, c0, "mmd");
        Sh("mcopy", $"-i \"{st}\" \"{Path_("A.BIN")}\" ::GAMES/A.BIN", out int c1); Eq(0, c1, "mcopy A");
        Sh("mcopy", $"-i \"{st}\" \"{Path_("B.BIN")}\" ::B.BIN", out int c2); Eq(0, c2, "mcopy B");
        return st;
    }

    private static bool FsckClean(byte[] disk, string name, out string output)
    {
        string f = Path_(name);
        File.WriteAllBytes(f, disk);
        output = Sh("fsck.fat", $"-n \"{f}\"", out int code);
        return code == 0;
    }

    private static void T_Fat_CleanDiskHasNoProblems()
    {
        foreach (FormatStyle style in Enum.GetValues(typeof(FormatStyle)))
        {
            string st = MakeFatImage($"clean_{style}.st", style, out _, out _);
            var rep = FatDoctor.Check(File.ReadAllBytes(st));
            Assert(rep.IsFat, "FAT");
            Assert(!rep.HasProblems, $"{style}: " + string.Join(" | ", rep.Issues.Select(i => i.Message)));
            Eq(2, rep.Files, "souborů");
            Eq(1, rep.Directories, "adresářů");
        }
    }

    private static void T_Fat_ForeignDataBehindDosBootIsLeftAlone()
    {
        // jako Smart Boot Manager: DOS boot sektor s platným BPB, ale v kořenovém adresáři vlastní data
        var img = DiskFormatter.CreateBlank(DiskGeometry.Hd1440, FormatStyle.Pc).Data;
        var bs = new BootSector(img);
        int root = (bs.ReservedSectors + bs.FatCount * bs.SectorsPerFat) * 512;
        var rnd = new Random(3);
        for (int i = root; i < root + 32 * 24; i++) img[i] = (byte)rnd.Next(1, 256);
        var rep = FatDoctor.Check(img);
        Assert(!rep.IsFat && !rep.HasRepairable, "cizí data se neopravují: " + string.Join(" | ", rep.Issues.Select(i => i.Message)));
    }

    private static void T_Fat_RepairsTypicalDamage()
    {
        string st = MakeFatImage("damaged.st", FormatStyle.Pc, out byte[] big, out byte[] small);
        var d = File.ReadAllBytes(st);
        var bs = new BootSector(d);
        int fat1 = bs.ReservedSectors * 512, fat2 = fat1 + bs.SectorsPerFat * 512;
        var v = Fat12Volume.TryOpen(d, out _)!;
        var a = v.ListAll().Single(e => e.Path == "GAMES\\A.BIN");
        var b = v.ListAll().Single(e => e.Path == "B.BIN");
        var aChain = new List<int>(); for (int c = a.FirstCluster; c < 0xFF8; c = FatTable.Get(d, fat1, c)) aChain.Add(c);
        var bChain = new List<int>(); for (int c = b.FirstCluster; c < 0xFF8; c = FatTable.Get(d, fat1, c)) bChain.Add(c);

        // 1) ztracený řetězec 3 clusterů
        FatTable.Set(d, fat1, 300, 301); FatTable.Set(d, fat1, 301, 302); FatTable.Set(d, fat1, 302, 0xFFF);
        // 2) B.BIN pokračuje do clusteru souboru A (cross-link) — B má 1500 B = 2 clustery, přidáme 3.
        FatTable.Set(d, fat1, bChain[bChain.Count - 1], aChain[10]);
        // 3) FAT2 zůstane původní → kopie se liší
        // 4) velikost A.BIN zvětšená nad řetězec
        int aEntry = FindEntry(d, "A       BIN");
        BitConverter.GetBytes(200_000).CopyTo(d, aEntry + 28);

        Assert(!FsckClean(d, "damaged_before.st", out _), "fsck.fat má chyby vidět");
        var rep = FatDoctor.Check(d);
        Assert(rep.Issues.Any(i => i.Message.Contains("Ztracené")), "ztracené clustery");
        Assert(rep.Issues.Any(i => i.Message.StartsWith("B.BIN: řetězec má")), "B.BIN přerostlý řetězec");
        Assert(!rep.Issues.Any(i => i.Message.Contains("cross-link")), "přesah za konec souboru není cross-link");
        Assert(rep.Issues.Any(i => i.Message.Contains("Kopie FAT")), "rozdílné FAT");
        Assert(rep.Issues.Any(i => i.Message.Contains("A.BIN") && i.Message.Contains("200000")), "velikost");

        var fixedDisk = (byte[])d.Clone();
        var done = FatDoctor.Repair(fixedDisk);
        Assert(done.Actions.Count > 0, "akce");
        var after = FatDoctor.Check(fixedDisk);
        Assert(!after.HasRepairable, "po opravě: " + string.Join(" | ", after.Issues.Select(i => i.Message)));
        Assert(FsckClean(fixedDisk, "damaged_after.st", out string fsck), "fsck.fat po opravě: " + fsck);

        // A.BIN má původní data (začátek 60 000 B), B.BIN taky; ztracená data jsou ve FILE0000.CHK
        var v2 = Fat12Volume.TryOpen(fixedDisk, out _)!;
        var all = v2.ListAll();
        var a2 = all.Single(e => e.Path == "GAMES\\A.BIN");
        Assert(v2.ReadFile(a2).Take(big.Length).SequenceEqual(big), "data A.BIN");
        var b2 = all.Single(e => e.Path == "B.BIN");
        Assert(v2.ReadFile(b2).Take(small.Length).SequenceEqual(small), "data B.BIN");
        Assert(all.Any(e => e.Name == "FILE0000.CHK"), "FILE0000.CHK");
        var changed = FatDoctor.ChangedSectors(d, fixedDisk);
        Assert(changed.Count > 0 && changed.Count < 40, $"změněných sektorů {changed.Count}");
    }


    private static void T_Fat_RepairFuzz()
    {
        // Náhodně poškozená FAT: oprava nesmí nic rozbít — po ní musí být čisto (fsck.fat) a druhá oprava nic nemění.
        string st = MakeFatImage("fuzz_base.st", FormatStyle.Pc, out _, out _);
        var baseDisk = File.ReadAllBytes(st);
        // pár dalších souborů, ať je co kazit
        for (int i = 0; i < 6; i++)
        {
            var data = new byte[3000 + i * 7000]; new Random(100 + i).NextBytes(data);
            File.WriteAllBytes(Path_($"F{i}.DAT"), data);
            File.WriteAllBytes(st, baseDisk);
            Sh("mcopy", $"-i \"{st}\" \"{Path_($"F{i}.DAT")}\" ::F{i}.DAT", out _);
            baseDisk = File.ReadAllBytes(st);
        }
        var bs = new BootSector(baseDisk);
        int fat1 = bs.ReservedSectors * 512;
        var used = Enumerable.Range(2, 700).Where(c => FatTable.Get(baseDisk, fat1, c) != 0).ToList();
        var rnd = new Random(7);
        int strong = 0;
        for (int iter = 0; iter < 150; iter++)
        {
            var d = (byte[])baseDisk.Clone();
            int hits = rnd.Next(1, 6);
            for (int h = 0; h < hits; h++)
            {
                int c = rnd.Next(4) == 0 ? rnd.Next(2, 700) : used[rnd.Next(used.Count)];
                int[] vals = { 0, 0xFFF, rnd.Next(2, 700), used[rnd.Next(used.Count)], 0xFF3, 1 };
                FatTable.Set(d, fat1, c, vals[rnd.Next(vals.Length)]);
            }
            if (rnd.Next(3) == 0) FatTable.Set(d, fat1 + bs.SectorsPerFat * 512, used[rnd.Next(used.Count)], 0);

            var fx = (byte[])d.Clone();
            FatDoctor.Repair(fx);
            var after = FatDoctor.Check(fx);
            Assert(!after.HasRepairable, $"iterace {iter}: po opravě zbývá: " + string.Join(" | ", after.Issues.Where(i => i.Repairable).Select(i => i.Message)));
            var again = (byte[])fx.Clone();
            FatDoctor.Repair(again);
            Assert(FatDoctor.ChangedSectors(fx, again).Count == 0, $"iterace {iter}: druhá oprava ještě něco měnila");
            if (after.Count(IssueSeverity.Error) == 0)
            {
                Assert(FsckClean(fx, "fuzz.st", out string o), $"iterace {iter}: fsck.fat: " + o);
                strong++;
            }
        }
        Assert(strong > 100, $"jen {strong} iterací ověřeno fsck");
    }


    private static void T_Fat_RealCrossLinkIsCloned()
    {
        string st = MakeFatImage("xlink.st", FormatStyle.Pc, out byte[] big, out _);
        var d = File.ReadAllBytes(st);
        var bs = new BootSector(d);
        int fat1 = bs.ReservedSectors * 512;
        var a = Fat12Volume.TryOpen(d, out _)!.ListAll().Single(e => e.Path == "GAMES\\A.BIN");
        var aChain = new List<int>(); for (int c = a.FirstCluster; c < 0xFF8; c = FatTable.Get(d, fat1, c)) aChain.Add(c);
        // B.BIN (1500 B = 2 clustery) začne uprostřed A → oba soubory potřebují tytéž clustery
        int bEntry = FindEntry(d, "B       BIN");
        int oldB = d[bEntry + 26] | (d[bEntry + 27] << 8);
        d[bEntry + 26] = (byte)aChain[40]; d[bEntry + 27] = (byte)(aChain[40] >> 8);
        int oldNext = FatTable.Get(d, fat1, oldB); FatTable.Set(d, fat1, oldB, 0); FatTable.Set(d, fat1, oldNext, 0);
        Buffer.BlockCopy(d, fat1, d, fat1 + bs.SectorsPerFat * 512, bs.SectorsPerFat * 512);

        var rep = FatDoctor.Check(d);
        Assert(rep.Issues.Any(i => i.Message.Contains("cross-link") && i.Repairable), "cross-link: " + string.Join(" | ", rep.Issues.Select(i => i.Message)));
        var fx = (byte[])d.Clone();
        FatDoctor.Repair(fx);
        Assert(!FatDoctor.Check(fx).HasRepairable, "po opravě čisto");
        Assert(FsckClean(fx, "xlink_after.st", out string o), "fsck: " + o);
        var v = Fat12Volume.TryOpen(fx, out _)!;
        var all = v.ListAll();
        Assert(v.ReadFile(all.Single(e => e.Path == "GAMES\\A.BIN")).SequenceEqual(big), "A.BIN nedotčený");
        var b = all.Single(e => e.Path == "B.BIN");
        var a2 = all.Single(e => e.Path == "GAMES\\A.BIN");
        var bs2 = new BootSector(fx); int f1 = bs2.ReservedSectors * 512;
        var ca = new HashSet<int>(); for (int c = a2.FirstCluster; c < 0xFF8; c = FatTable.Get(fx, f1, c)) ca.Add(c);
        for (int c = b.FirstCluster; c < 0xFF8; c = FatTable.Get(fx, f1, c)) Assert(!ca.Contains(c), "soubory už nesdílí clustery");
        Assert(v.ReadFile(b).SequenceEqual(big.Skip(40 * 1024).Take(1500)), "B.BIN má zkopírovaná data");
    }


    private static int FindEntry(byte[] d, string name83)
    {
        var target = System.Text.Encoding.ASCII.GetBytes(name83);
        for (int o = 0; o + 32 <= d.Length; o += 32)
            if (target.Select((b, i) => d[o + i] == b).All(x => x)) return o;
        throw new Exception("záznam nenalezen: " + name83);
    }

    private static void T_Fat_BrokenFatHeaderRepaired()
    {
        string st = MakeFatImage("hdr.st", FormatStyle.Pc, out _, out _);
        var d = File.ReadAllBytes(st);
        int fat1 = new BootSector(d).ReservedSectors * 512;
        int spf = new BootSector(d).SectorsPerFat;
        d[fat1] = 0; d[fat1 + 1] = 0; d[fat1 + 2] = 0;
        Buffer.BlockCopy(d, fat1, d, fat1 + spf * 512, spf * 512);
        Assert(FatDoctor.Check(d).Issues.Any(i => i.Repairable && i.Message.Contains("Začátek FAT")), "poškozená hlavička FAT");
        var fx = (byte[])d.Clone();
        FatDoctor.Repair(fx);
        Assert(FsckClean(fx, "hdr_after.st", out string o), "fsck: " + o);
    }

    private static void T_Fat_LoopAndInvalidLink()
    {
        string st = MakeFatImage("loop.st", FormatStyle.Hybrid, out _, out _);
        var d = File.ReadAllBytes(st);
        var bs = new BootSector(d);
        int fat1 = bs.ReservedSectors * 512;
        var a = Fat12Volume.TryOpen(d, out _)!.ListAll().Single(e => e.Path == "GAMES\\A.BIN");
        var chain = new List<int>(); for (int c = a.FirstCluster; c < 0xFF8; c = FatTable.Get(d, fat1, c)) chain.Add(c);
        FatTable.Set(d, fat1, chain[20], chain[5]);     // smyčka
        // FAT2 sjednotit, ať testujeme jen smyčku
        Buffer.BlockCopy(d, fat1, d, fat1 + bs.SectorsPerFat * 512, bs.SectorsPerFat * 512);
        var rep = FatDoctor.Check(d);
        Assert(rep.Issues.Any(i => i.Message.Contains("smyčku")), "smyčka nalezena");
        var fx = (byte[])d.Clone();
        FatDoctor.Repair(fx);
        Assert(!FatDoctor.Check(fx).HasRepairable, "po opravě čisto");
        Assert(FsckClean(fx, "loop_after.st", out string o), "fsck: " + o);
    }

    private static void T_Fat_SurfaceMappingToFiles()
    {
        string st = MakeFatImage("surf.st", FormatStyle.Pc, out _, out _);
        var d = File.ReadAllBytes(st);
        var bs = new BootSector(d);
        var layout = DiskFormatter.ComputeLayout(DiskGeometry.Dd720, FormatStyle.Pc);
        var a = Fat12Volume.TryOpen(d, out _)!.ListAll().Single(e => e.Path == "GAMES\\A.BIN");
        var map = new SurfaceMap(DiskGeometry.Dd720);
        for (long l = 0; l < 1440; l++) map[l] = SectorStatus.Ok;
        long inFile = layout.SystemSectors + (a.FirstCluster - 2) * 2 + 3;
        long inFree = 1400;
        map[inFile] = SectorStatus.Bad;
        map[inFree] = SectorStatus.Weak;
        var rep = FatDoctor.Check(d, map);
        Assert(rep.DamagedFiles.ContainsKey("GAMES\\A.BIN"), "poškozený soubor");
        Assert(rep.Issues.Any(i => i.Repairable && i.Message.Contains("volném místě")), "vadné ve volném místě");
        Assert(!rep.SystemAreaDamaged, "systém OK");

        var fx = (byte[])d.Clone();
        FatDoctor.Repair(fx, map);
        int cluster = (int)((inFree - layout.SystemSectors) / 2) + 2;
        Eq(0xFF7, FatTable.Get(fx, bs.ReservedSectors * 512, cluster), "cluster označen vadný");

        map[3] = SectorStatus.Bad; // FAT
        Assert(FatDoctor.Check(d, map).SystemAreaDamaged, "poškozená systémová oblast");
    }

    // ------------------------------------------------------------------ rozpoznání systémů

    private static void T_Detect_FileSystems()
    {
        Eq(FsKind.FatHybrid, FileSystemDetector.Detect(DiskFormatter.CreateBlank(DiskGeometry.Dd720, FormatStyle.Hybrid).Data).Kind, "hybrid");
        Eq(FsKind.FatAtari, FileSystemDetector.Detect(DiskFormatter.CreateBlank(DiskGeometry.Dd720, FormatStyle.Atari).Data).Kind, "atari");

        // DOS disks from the 90s without the 55 AA signature (OEM "Jumbo"); a DD disk with the same jump may be an Atari one
        static byte[] WithoutSignature(DiskGeometry g)
        {
            var disk = DiskFormatter.CreateBlank(g, FormatStyle.Pc).Data;
            new byte[] { 0xEB, 0x1C, 0x90 }.CopyTo(disk, 0);
            System.Text.Encoding.ASCII.GetBytes("Jumbo   ").CopyTo(disk, 3);
            Array.Clear(disk, 0x26, 512 - 0x26);
            return disk;
        }
        var jumbo = WithoutSignature(DiskGeometry.Hd1440);
        Eq(FsKind.FatPc, FileSystemDetector.Detect(jumbo).Kind, "PC disk without signature");
        Assert(!new BootSector(jumbo).HasAtariSerial, "spaces are not an Atari serial number");
        Eq(FsKind.FatAtari, FileSystemDetector.Detect(WithoutSignature(DiskGeometry.Dd720)).Kind, "DD disk without signature");

        // "empty" only when everything was read
        var zeros = new byte[DiskGeometry.Dd720.SizeBytes];
        Eq(FsKind.Empty, FileSystemDetector.Detect(zeros, new HashSet<long>()).Kind, "everything read, nothing there");
        Eq(FsKind.Unknown, FileSystemDetector.Detect(zeros, new HashSet<long> { 5 }).Kind, "unread sectors: contents unknown");
        Assert(FileSystemDetector.Detect(zeros).Name.Contains("nepřečtená"), "plain image: may not have been read at all");
        Eq(FsKind.FatPc, FileSystemDetector.Detect(DiskFormatter.CreateBlank(DiskGeometry.Hd1440, FormatStyle.Pc).Data).Kind, "pc");
        Eq(FsKind.Empty, FileSystemDetector.Detect(new byte[737280]).Kind, "prázdná");

        var msx = DiskFormatter.CreateBlank(DiskGeometry.Dd720, FormatStyle.Pc).Data;
        msx[0] = 0xEB; msx[1] = 0xFE; msx[2] = 0x90;
        Eq(FsKind.FatMsx, FileSystemDetector.Detect(msx).Kind, "msx");

        // HFS přes hfsutils
        string hfs = Path_("mac.img");
        File.WriteAllBytes(hfs, new byte[1474560]);
        Sh("hformat", $"-l \"Muj Mac\" \"{hfs}\"", out int hc);
        var mac = FileSystemDetector.Detect(File.ReadAllBytes(hfs));
        Eq(FsKind.MacHfs, mac.Kind, "hfs");
        Assert(mac.Details != null && mac.Details.Contains("Muj Mac"), "jméno HFS: " + mac.Details);

        string mx = Path_("minix.img");
        File.WriteAllBytes(mx, new byte[737280]);
        Sh("mkfs.minix", $"\"{mx}\"", out _);
        Eq(FsKind.Minix, FileSystemDetector.Detect(File.ReadAllBytes(mx)).Kind, "minix");

        string e2 = Path_("ext2.img");
        File.WriteAllBytes(e2, new byte[1474560]);
        Sh("mke2fs", $"-q -F -t ext2 -L ZACHRANA \"{e2}\"", out _);
        var ext = FileSystemDetector.Detect(File.ReadAllBytes(e2));
        Eq(FsKind.Ext2, ext.Kind, "ext2");
        Assert(ext.Details!.Contains("ZACHRANA"), "jméno ext2");

        var adf = new byte[901120];
        adf[0] = (byte)'D'; adf[1] = (byte)'O'; adf[2] = (byte)'S'; adf[3] = 1;
        adf[880 * 512 + 432] = 9; System.Text.Encoding.ASCII.GetBytes("Workbench").CopyTo(adf, 880 * 512 + 433);
        var am = FileSystemDetector.Detect(adf);
        Eq(FsKind.Amiga, am.Kind, "amiga");
        Assert(am.Name.Contains("FFS") && am.Details!.Contains("Workbench"), "amiga detail");
        string adfPath = Path_("wb.adf");
        File.WriteAllBytes(adfPath, adf);
        var l = ImageFile.Load(adfPath);
        Eq("80x2x11", l.Image!.Geometry.Short, "ADF geometrie");
        Eq(Verdict.NotWritable, ImageAnalysis.AssessForStandardDrive(l).Verdict, "ADF nejde na USB");

        var ql = new byte[737280];
        System.Text.Encoding.ASCII.GetBytes("QL5ADATA      ").CopyTo(ql, 0);
        Eq(FsKind.SinclairQl, FileSystemDetector.Detect(ql).Kind, "QL");
    }

    private static void T_Format_640K()
    {
        var dev = new MemoryDevice();
        DiskOperations.Format(dev, DiskGeometry.Dd640, FormatStyle.Pc, null, false, true, new OperationResult());
        var disk = dev.Disk.Take((int)DiskGeometry.Dd640.SizeBytes).ToArray();
        Eq(0xFB, (int)new BootSector(disk).MediaDescriptor, "média 640K");
        Assert(FsckClean(disk, "f640.img", out string o), "fsck 640K: " + o);
    }

    private static void T_Catalog_HasDescriptions()
    {
        Assert(FormatCatalog.All.Count >= 15, "katalog");
        Assert(FormatCatalog.All.All(f => f.UsedFor.Length > 10), "popisy");
    }


    // ------------------------------------------------------------------ tvorba cizích souborových systémů

    private static byte[] MaskHfsDates(byte[] d)
    {
        var c = (byte[])d.Clone();
        foreach (int mdb in new[] { 1024, (c.Length / 512 - 2) * 512 })
            for (int k = 2; k < 10; k++) c[mdb + k] = 0;
        // data složky v katalogu: najdeme záznam typu 1 v listu katalogu
        int ct = (4 + 22) * 512 + 512;
        int keyLen = c[ct + 14];
        int rec = ct + 14 + 1 + keyLen;
        for (int k = 10; k < 18; k++) c[rec + k] = 0;
        return c;
    }

    private static void T_Hfs_MatchesHformatAndMounts()
    {
        foreach (string name in new[] { "Untitled", "Muj Mac 1" })
        {
            string refImg = Path_("hfs_ref.img");
            File.WriteAllBytes(refImg, new byte[1474560]);
            Sh("hformat", $"-l \"{name}\" \"{refImg}\"", out _);
            var ours = AtariFloppy.Core.Fs.Builders.HfsBuilder.Create(DiskGeometry.Hd1440, name);
            var a = MaskHfsDates(File.ReadAllBytes(refImg));
            var b = MaskHfsDates(ours.Data);
            for (int i = 0; i < a.Length; i++)
                if (a[i] != b[i]) throw new Exception($"„{name}“: liší se bajt {i} (sektor {i / 512}, offset {i % 512}): hformat {a[i]:X2}, my {b[i]:X2}");

            string img = Path_("hfs_ours.img");
            File.WriteAllBytes(img, ours.Data);
            string o = Sh("hmount", $"\"{img}\"", out int c1);
            Eq(0, c1, "hmount: " + o);
            File.WriteAllText(Path_("readme.txt"), "Ahoj Macu");
            o = Sh("hcopy", $"\"{Path_("readme.txt")}\" :", out int c2);
            Eq(0, c2, "hcopy: " + o);
            o = Sh("hls", "", out _);
            Sh("humount", "", out _);
            Assert(o.Contains("readme"), "hls: " + o);
        }
        Eq(FsKind.MacHfs, FileSystemDetector.Detect(AtariFloppy.Core.Fs.Builders.HfsBuilder.Create(DiskGeometry.Hd1440, "X").Data).Kind, "rozpoznání");
    }


    private static void T_Minix_ValidForFsck()
    {
        foreach (var g in new[] { DiskGeometry.Dd720, DiskGeometry.Hd1440 })
        {
            var img = AtariFloppy.Core.Fs.Builders.MinixBuilder.Create(g, bigEndian: false);
            string f = Path_($"minix_{g.Short}.img");
            File.WriteAllBytes(f, img.Data);
            string o = Sh("fsck.minix", $"-fs \"{f}\"", out int code);
            Eq(0, code, "fsck.minix: " + o);
            Eq(FsKind.Minix, FileSystemDetector.Detect(img.Data).Kind, "rozpoznání");

            // Atari varianta = stejná struktura, jen všechna 16/32bitová čísla a slova bitmap prohozená
            var be = AtariFloppy.Core.Fs.Builders.MinixBuilder.Create(g, bigEndian: true, now: DateTime.Now).Data;
            var le = AtariFloppy.Core.Fs.Builders.MinixBuilder.Create(g, bigEndian: false, now: DateTime.Now).Data;
            var sw = (byte[])be.Clone();
            int imapB = sw[1024 + 4] << 8 | sw[1024 + 5], zmapB = sw[1024 + 6] << 8 | sw[1024 + 7];
            int firstData = sw[1024 + 8] << 8 | sw[1024 + 9];
            int[] sb16 = { 0, 2, 4, 6, 8, 10, 16, 18 };
            foreach (int k in sb16) Swap(sw, 1024 + k, 2);
            Swap(sw, 1024 + 12, 4);
            for (int w = 2048; w < (2 + imapB + zmapB) * 1024; w += 2) Swap(sw, w, 2);    // bitmapy po slovech
            int ino = (2 + imapB + zmapB) * 1024;
            Swap(sw, ino, 2); Swap(sw, ino + 2, 2); Swap(sw, ino + 4, 4); Swap(sw, ino + 8, 4);
            for (int z = 0; z < 9; z++) Swap(sw, ino + 14 + z * 2, 2);
            Swap(sw, firstData * 1024, 2); Swap(sw, firstData * 1024 + 16, 2);
            // časová značka se může lišit o sekundu
            for (int k = 8; k < 12; k++) { sw[ino + k] = 0; le[ino + k] = 0; }
            Assert(sw.SequenceEqual(le), "Atari varianta není přesné zrcadlo PC varianty");
            Eq(FsKind.Minix, FileSystemDetector.Detect(be).Kind, "rozpoznání BE");
        }
    }

    private static void Swap(byte[] b, int o, int n) => Array.Reverse(b, o, n);

    private static void T_Ext2_ValidForE2fsck()
    {
        foreach (var g in new[] { DiskGeometry.Hd1440, DiskGeometry.Dd720 })
        {
            var img = AtariFloppy.Core.Fs.Builders.Ext2Builder.Create(g, "ZACHRANA");
            string f = Path_($"ext2_{g.Short}.img");
            File.WriteAllBytes(f, img.Data);
            string o = Sh("e2fsck", $"-fn \"{f}\"", out int code);
            Eq(0, code, "e2fsck: " + o);
            var det = FileSystemDetector.Detect(img.Data);
            Eq(FsKind.Ext2, det.Kind, "rozpoznání");
            Assert(det.Details!.Contains("ZACHRANA"), "jméno");
        }
    }

    private static void T_Cpm_PcwWithCpmtools()
    {
        var img = AtariFloppy.Core.Fs.Builders.CpmBuilder.CreatePcw720();
        string f = Path_("pcw.img");
        File.WriteAllBytes(f, img.Data);
        File.WriteAllText(Path_("dopis.txt"), "Ahoj z PCW\r\n");
        string o = Sh("cpmcp", $"-f cf2dd \"{f}\" \"{Path_("dopis.txt")}\" 0:DOPIS.TXT", out int c1);
        Eq(0, c1, "cpmcp: " + o);
        o = Sh("cpmls", $"-f cf2dd \"{f}\"", out int c2);
        Eq(0, c2, "cpmls: " + o);
        Assert(o.ToLowerInvariant().Contains("dopis.txt"), "cpmls: " + o);
        o = Sh("fsck.cpm", $"-f cf2dd -n \"{f}\"", out int c3);
        Eq(0, c3, "fsck.cpm: " + o);
        Eq(FsKind.CpmAmstrad, FileSystemDetector.Detect(img.Data).Kind, "rozpoznání");
    }

    private static void T_Msx_BootSector()
    {
        foreach (var g in new[] { DiskGeometry.Dd720, DiskGeometry.Ss360 })
        {
            var img = DiskFormatter.CreateBlank(g, FormatStyle.Msx, null);
            Eq(FsKind.FatMsx, FileSystemDetector.Detect(img.Data).Kind, "MSX " + g.Short);
            Eq(g.Sides == 2 ? 0xF9 : 0xF8, (int)img.Data[512], "médium ve FAT");
            Eq(0xC9, (int)img.Data[0x1E], "Z80 RET");
            string f = Path_($"msx_{g.Short}.dsk");
            File.WriteAllBytes(f, img.Data);
            Assert(FsckClean(img.Data, $"msx_{g.Short}.img", out string o), "fsck.fat: " + o);
            Assert(!FatDoctor.Check(img.Data).HasProblems, "FatDoctor");
        }
    }


    private static void T_Profiles_EvaluateByDriveAndMedia()
    {
        var usb = new DetectedDrive { Kind = DriveKind.Usb, Letter = "A", Supports720 = true, Supports1440 = true, Media = InsertedMedia.DD, MediaState = MediaState.Ready };
        usb.ComputeFeatures();
        ProfileStatus S(string id, DetectedDrive d) => FormatProfiles.Evaluate(FormatProfiles.Find(id)!, d, d.Media).Status;
        Eq(ProfileStatus.Ready, S("atari", usb), "atari na DD");
        Eq(ProfileStatus.Ready, S("msx", usb), "msx na DD");
        Eq(ProfileStatus.WrongMedia, S("mac-hfs", usb), "HFS potřebuje HD");
        Eq(ProfileStatus.Unsupported, S("amiga", usb), "Amiga na USB");
        Eq(ProfileStatus.Unsupported, S("atari-800", usb), "10 sektorů na USB");
        Eq(ProfileStatus.Planned, S("ql", usb), "QL zatím neumíme");
        usb.Media = InsertedMedia.HD;
        Eq(ProfileStatus.Ready, S("mac-hfs", usb), "HFS na HD");
        Eq(ProfileStatus.WrongMedia, S("atari", usb), "720 na HD bez pásky");
        usb.Media = InsertedMedia.None;
        Eq(ProfileStatus.NoDisk, S("pc", usb), "bez diskety");

        var intern = new DetectedDrive { Kind = DriveKind.Internal, Letter = "A", Supports720 = true, Supports1440 = true, Media = InsertedMedia.DD };
        intern.ComputeFeatures();
        Eq(ProfileStatus.NeedsDriver, S("atari-800", intern), "interní bez fdrawcmd");
        var gwNoTool = new DetectedDrive { Kind = DriveKind.Greaseweazle, Port = "COM3" };
        gwNoTool.ComputeFeatures();
        Eq(ProfileStatus.NeedsDriver, S("amiga", gwNoTool), "GW bez gw.exe");
        var gw = new DetectedDrive { Kind = DriveKind.Greaseweazle, Port = "COM3", GwToolPath = "gw.exe" };
        gw.ComputeFeatures();
        Eq(ProfileStatus.Ready, S("amiga", gw), "Amiga přes GW");
        Eq(ProfileStatus.Ready, S("atari-820", gw), "Atari 820 KB přes GW");
        Eq(ProfileStatus.Planned, S("c1581", gw), "C1581: prázdný formát zatím neumím");
        Eq(ProfileStatus.Unsupported, S("pc-ed", gw), "ED potřebuje ED mechaniku");
        var fd = new DetectedDrive { Kind = DriveKind.Internal, Letter = "A", FdrawcmdInstalled = true, Supports720 = true, Supports1440 = true, Media = InsertedMedia.DD };
        fd.ComputeFeatures();
        Eq(ProfileStatus.Ready, S("atari-820", fd), "Atari 820 KB přes fdrawcmd");
        Eq(ProfileStatus.Unsupported, S("amiga", fd), "Amiga přes fdrawcmd ne");

        Eq(InsertedMedia.DD, MediaSupport.Density(new[] { 14, 5 }), "DD čidlo");
        Eq(InsertedMedia.HD, MediaSupport.Density(new[] { 17, 2 }), "HD čidlo");
        Eq(InsertedMedia.Unknown, MediaSupport.Density(new[] { 2, 5 }), "nejisté");
    }

    private static void T_Profiles_FormatEveryStandardProfileOnSimulatedDrive()
    {
        foreach (var p in FormatProfiles.All.Where(p => p.Build != null && p.Need == HardwareNeed.Standard))
        {
            var dev = new MemoryDevice();
            var result = new OperationResult();
            if (p.FatStyle != null && p.Geometry.Sides == 2)
                DiskOperations.Format(dev, p.Geometry, p.FatStyle.Value, "TEST", false, true, result);
            else
                DiskOperations.WriteImage(dev, p.Build!("TEST"), format: true, verify: true, result);
            Assert(result.Success, p.Id + ": chyby při formátu");

            // záloha zpět do image a rozpoznání systému
            var back = DiskOperations.ReadDisk(dev, SideMode.Auto, new OperationResult());
            var kind = FileSystemDetector.Detect(back.Data).Kind;
            Assert(kind != FsKind.Unknown && kind != FsKind.Empty, $"{p.Id}: po formátu nerozpoznáno ({kind})");
            var surface = SurfaceTest.Run(dev, WriteTestMode.None);
            Eq(0, surface.Map.Problems.Count(), p.Id + ": test povrchu");
            if (p.Geometry.Sides == 1) Eq(1, back.Geometry.Sides, p.Id + ": jednostranná záloha");
        }
    }


    private static void T_Amiga_AdfWithXdftool()
    {
        foreach (var (type, g, tag) in new[] {
            (AtariFloppy.Core.Fs.Amiga.AmigaFsType.Ffs, new DiskGeometry(80, 2, 11), "ffs"),
            (AtariFloppy.Core.Fs.Amiga.AmigaFsType.Ofs, new DiskGeometry(80, 2, 11), "ofs"),
            (AtariFloppy.Core.Fs.Amiga.AmigaFsType.Ffs, new DiskGeometry(80, 2, 22), "hd") })
        {
            var img = AtariFloppy.Core.Fs.Amiga.AmigaDos.CreateBlank(g, type, "Moje Hry");
            string f = Path_($"amiga_{tag}.adf");
            File.WriteAllBytes(f, img.Data);
            string o = Sh("xdftool", $"\"{f}\" list", out int c0);
            Eq(0, c0, "xdftool list: " + o);
            Assert(o.Contains("Moje Hry"), "jméno svazku: " + o);
            o = Sh("xdftool", $"\"{f}\" validate", out int cv);
            Assert(!o.ToLowerInvariant().Contains("error"), "xdftool validate: " + o);

            // soubory nahrané xdftoolem musí jít vypsat a přečíst naším kódem
            var data = new byte[70_000]; new Random(tag.Length).NextBytes(data);
            File.WriteAllBytes(Path_("hra.bin"), data);
            File.WriteAllText(Path_("ctime.txt"), "Ahoj Amigo");
            Sh("xdftool", $"\"{f}\" makedir C", out _);
            o = Sh("xdftool", $"\"{f}\" write \"{Path_("hra.bin")}\" C/Hra", out int c1); Eq(0, c1, "xdftool write: " + o);
            o = Sh("xdftool", $"\"{f}\" write \"{Path_("ctime.txt")}\" ReadMe", out int c2); Eq(0, c2, "xdftool write 2: " + o);

            var bytes = File.ReadAllBytes(f);
            var det = FileSystemDetector.Detect(bytes);
            Eq(FsKind.Amiga, det.Kind, "rozpoznání");
            var vol = AtariFloppy.Core.Fs.Amiga.AmigaDos.TryOpen(bytes)!;
            Assert(vol != null, "otevření svazku");
            var all = vol.ListAll();
            var hra = all.Single(e => e.Path == "C/Hra");
            Eq(70_000L, hra.Size, "velikost");
            Assert(vol.ReadFile(hra).SequenceEqual(data), $"{tag}: obsah C/Hra");
            Assert(vol.ReadFile(all.Single(e => e.Path == "ReadMe")).SequenceEqual(System.Text.Encoding.ASCII.GetBytes("Ahoj Amigo")), "ReadMe");
            Assert(all.Single(e => e.Path == "C").IsDirectory, "adresář C");
        }
    }

    private static void T_Mac800_MatchesHformat()
    {
        var g = new DiskGeometry(80, 2, 10);
        string refImg = Path_("mac800_ref.dsk");
        File.WriteAllBytes(refImg, new byte[819200]);
        Sh("hformat", $"-l \"Untitled\" \"{refImg}\"", out _);
        var ours = AtariFloppy.Core.Fs.Builders.HfsBuilder.Create(g, "Untitled");
        var a = File.ReadAllBytes(refImg);
        // porovnat bez časových razítek
        var ms = new[] { 1024, (a.Length / 512 - 2) * 512 };
        foreach (var d in new[] { a, ours.Data })
            foreach (int m in ms) for (int k = 2; k < 10; k++) d[m + k] = 0;
        int diffs = 0, first = -1;
        for (int i = 0; i < a.Length; i++) if (a[i] != ours.Data[i]) { diffs++; if (first < 0) first = i; }
        // katalogová data složky mají taky datum — ta tolerujeme (max 8 bajtů)
        Assert(diffs <= 8, $"800K HFS se liší v {diffs} bajtech, první {first} (sektor {first / 512})");
        string img = Path_("mac800_ours.dsk");
        File.WriteAllBytes(img, ours.Data);
        Eq(0, (Sh("hmount", $"\"{img}\"", out int c) == null ? 1 : c), "hmount 800K");
        Sh("humount", "", out _);
    }


    // ------------------------------------------------------------------ fdrawcmd (simulovaný řadič)

    private static void T_Fdraw_DetectsAtariExtendedFormats()
    {
        foreach (var g in new[] { new DiskGeometry(82, 2, 10), new DiskGeometry(80, 2, 11), DiskGeometry.Dd720, new DiskGeometry(83, 2, 9), DiskGeometry.Ss360 })
        {
            var img = DiskFormatter.CreateBlank(g, FormatStyle.Atari, "HRA", new Random(1));
            for (int i = 20000; i < img.Data.Length; i++) img.Data[i] = (byte)(i * 13);
            var dev = new AtariFloppy.Core.Drives.Fdraw.FdrawDevice(FakeFdc.WithImage(img), "A: (fdraw)");
            Eq(MediaState.Ready, dev.MediaState, "stav " + g.Short);
            Eq(g, dev.MediaGeometry, "rozpoznaná geometrie " + g.Short);

            var r = new OperationResult();
            var back = DiskOperations.ReadDisk(dev, SideMode.Auto, r);
            Assert(r.Success && r.Warnings.Count == 0, g.Short + ": " + string.Join(" | ", r.Warnings));
            Eq(g, back.Geometry, "geometrie zálohy");
            Assert(back.Data.SequenceEqual(img.Data), "data " + g.Short);
        }
    }

    private static void T_Fdraw_RecalibrateFromBeyondTrack79()
    {
        // Recalibrate udělá jen 79 kroků: z 83. stopy musí jít povel dvakrát (datasheet SMSC 37C78, Intel 82077).
        var img = DiskFormatter.CreateBlank(new DiskGeometry(84, 2, 9), FormatStyle.Atari, "HRA", new Random(4));
        var fdc = FakeFdc.WithImage(img);
        var dev = new AtariFloppy.Core.Drives.Fdraw.FdrawDevice(fdc, "A:");
        Eq(84, dev.MediaGeometry!.Tracks, "84 stop rozpoznáno");
        Eq(0, fdc.Cyl, "po rozpoznání je hlava na stopě 0");
        dev.MoveHead(83);
        dev.MoveHead(0);
        Eq(0, fdc.Cyl, "servisní návrat z 83. stopy");
        var back = DiskOperations.ReadDisk(dev, SideMode.Auto, new OperationResult());
        Assert(back.Data.SequenceEqual(img.Data), "data 84 stop");
    }

    private static void T_Fdraw_HdDmfAndAcorn()
    {
        var dmf = DiskFormatter.CreateBlank(new DiskGeometry(80, 2, 21), FormatStyle.Pc, null, new Random(2));
        var dev = new AtariFloppy.Core.Drives.Fdraw.FdrawDevice(FakeFdc.WithImage(dmf, AtariFloppy.Core.Drives.Fdraw.DataRate.R500K), "A:");
        Eq("80x2x21", dev.MediaGeometry!.Short, "DMF");
        Eq(AtariFloppy.Core.Drives.Fdraw.DataRate.R500K, dev.Rate, "HD rychlost");

        var acorn = new DiskImage(new DiskGeometry(80, 2, 5, 1024));
        new Random(3).NextBytes(acorn.Data);
        var dev2 = new AtariFloppy.Core.Drives.Fdraw.FdrawDevice(FakeFdc.WithImage(acorn, firstId: 0), "A:");
        Eq(1024, dev2.MediaGeometry!.BytesPerSector, "1024 B sektory");
        Eq(0, dev2.FirstSectorId, "Acorn čísluje od 0");
        var back = DiskOperations.ReadDisk(dev2, SideMode.Auto, new OperationResult());
        Assert(back.Data.SequenceEqual(acorn.Data), "Acorn data");
    }

    private static void T_Fdraw_WriteAndFormatExtended()
    {
        var fdc = new FakeFdc { DiskPresent = true };
        var dev = new AtariFloppy.Core.Drives.Fdraw.FdrawDevice(fdc, "A:");
        Eq(MediaState.Unrecognized, dev.MediaState, "prázdná disketa");

        var img = DiskFormatter.CreateBlank(new DiskGeometry(82, 2, 10), FormatStyle.Atari, "DEMO", new Random(4));
        for (int i = 30000; i < img.Data.Length; i++) img.Data[i] = (byte)(i * 7);
        var r = new OperationResult();
        DiskOperations.WriteImage(dev, img, format: true, verify: true, r);
        Assert(r.Success, "zápis 820 KB");
        Eq(164, fdc.FormatLog.Count, "82 stop × 2 strany naformátováno");
        Assert(fdc.FormatLog.All(f => f.gap == 30 && f.count == 10), "gap3 30 pro 10 sektorů");

        dev.RefreshMedia();
        Eq("82x2x10", dev.MediaGeometry!.Short, "po zápisu");
        var back = DiskOperations.ReadDisk(dev, SideMode.Auto, new OperationResult());
        Assert(back.Data.SequenceEqual(img.Data), "data po zápisu");

        // formát profilem Atari 900 KB (11 sektorů) — řadič to umí / neumí
        var fdc2 = new FakeFdc();
        var dev3 = new AtariFloppy.Core.Drives.Fdraw.FdrawDevice(fdc2, "A:");
        DiskOperations.Format(dev3, new DiskGeometry(80, 2, 11), FormatStyle.Atari, null, false, true, new OperationResult());
        Assert(fdc2.FormatLog.All(f => f.gap == 3), "gap3 3 pro 11 sektorů");
        var fdc3 = new FakeFdc { Supports11Sectors = false };
        var dev4 = new AtariFloppy.Core.Drives.Fdraw.FdrawDevice(fdc3, "A:");
        try { DiskOperations.Format(dev4, new DiskGeometry(80, 2, 11), FormatStyle.Atari, null, false, false, new OperationResult()); throw new Exception("prošlo"); }
        catch (OperationException e) { Assert(e.Message.Contains("první stopě"), e.Message); }
    }

    private static void T_Fdraw_BadSectorsAndLimits()
    {
        var img = DiskFormatter.CreateBlank(new DiskGeometry(80, 2, 10), FormatStyle.Atari, null, new Random(5));
        var fdc = FakeFdc.WithImage(img);
        fdc.Tracks[(40, 1)][3].CrcError = true;
        var dev = new AtariFloppy.Core.Drives.Fdraw.FdrawDevice(fdc, "A:", stepRateMs: 3);
        Eq(3, fdc.StepRateMs, "step rate");
        var map = SurfaceTest.Run(dev, WriteTestMode.None).Map;
        Eq(SectorStatus.Bad, map.Get(40, 1, 3), "CRC chyba = vadný sektor");
        Eq(1, map.Count(SectorStatus.Bad), "jen jeden");

        Assert(dev.SupportsGeometry(new DiskGeometry(84, 2, 10)), "84 stop OK");
        Assert(!dev.SupportsGeometry(new DiskGeometry(85, 2, 9)), "85 stop ne");
        Assert(!dev.SupportsGeometry(new DiskGeometry(80, 2, 12)), "12 sektorů DD ne");
        Assert(dev.SupportsGeometry(new DiskGeometry(80, 2, 21)), "DMF ano");

        var none = new FakeFdc { DiskPresent = false };
        Eq(MediaState.NoDisk, new AtariFloppy.Core.Drives.Fdraw.FdrawDevice(none, "A:").MediaState, "bez diskety");
    }


    // ------------------------------------------------------------------ Greaseweazle (simulovaný přes gw convert)

    private static void T_Diag_RpmStats()
    {
        var st = new AtariFloppy.Core.Drives.Diag.RpmStats();
        foreach (var ms in new[] { 199.8, 200.0, 200.2, 50.0 }) st.Add(ms);   // 50 ms = nesmysl, zahodí se
        Eq(3, st.Count, "počet otáček");
        Assert(Math.Abs(st.Rpm - 300.0) < 0.01, "průměr 300");
        Eq(300, st.Target, "cíl");
        Assert(st.Wobble > 0.25 && st.Wobble < 0.35, "kolísání ±0,3");
        Eq(AtariFloppy.Core.Drives.Diag.RpmStats.Grade.Good, st.SpeedGrade, "rychlost OK");
        var slow = new AtariFloppy.Core.Drives.Diag.RpmStats();
        slow.Add(60000.0 / 294);
        Eq(AtariFloppy.Core.Drives.Diag.RpmStats.Grade.OutOfSpec, slow.SpeedGrade, "294 je mimo normu");
        var hd = new AtariFloppy.Core.Drives.Diag.RpmStats();
        hd.Add(60000.0 / 359);
        Eq(360, hd.Target, "5,25\" HD cíl 360");
        Eq(AtariFloppy.Core.Drives.Diag.RpmStats.Grade.Good, hd.SpeedGrade, "359 OK");
        var live = new AtariFloppy.Core.Drives.Diag.RpmStats(window: 2);
        foreach (var ms in new[] { 210.0, 200.0, 200.0 }) live.Add(ms);
        Assert(Math.Abs(live.Rpm - 300) < 0.01, "živé měření bere jen poslední otáčky");
    }

    private static void T_Diag_TrackLayout()
    {
        AtariFloppy.Core.Drives.Fdraw.SectorId Id(int c, int h, int r, int n = 2) => new((byte)c, (byte)h, (byte)r, (byte)n);
        var std = new TrackLayout(3, 1, 200_000, Enumerable.Range(1, 9).Select(r => ((int?)(r * 20000), Id(3, 1, r))).ToList(), 9);
        Assert(std.IsStandard, "běžná stopa: " + string.Join("; ", std.Problems));
        Assert(std.Describe().Contains("1 2 3 4 5 6 7 8 9"), "pořadí ve výpisu");
        var odd = new TrackLayout(79, 0, null, new List<(int?, AtariFloppy.Core.Drives.Fdraw.SectorId)>
            { (null, Id(79, 0, 1)), (null, Id(79, 0, 2)), (null, Id(79, 0, 2)), (null, Id(66, 0, 4, 3)) }, 9);
        Assert(!odd.IsStandard, "ochrana");
        Assert(odd.Problems.Any(p => p.Contains("2×")), "duplicitní sektor");
        Assert(odd.Problems.Any(p => p.Contains("66")), "cizí stopa v hlavičce");
        Assert(odd.Problems.Any(p => p.Contains("3")), "chybí sektor 3");
        var empty = new TrackLayout(5, 0, null, new List<(int?, AtariFloppy.Core.Drives.Fdraw.SectorId)>(), 9);
        Assert(!empty.IsStandard && empty.Describe().Contains("MFM"), "prázdná stopa");
        var spare = new TrackLayout(4, 0, null, new[] { 1, 2, 0xF0, 3 }.Select(r => ((int?)null, Id(4, 0, r))).ToList(), 3);
        Assert(spare.IsStandard && spare.Describe().Contains("F0*"), "sektor navíc z opravného formátu není chyba");
    }

    private static void T_Diag_FdrawSensorsAndTrackRead()
    {
        var img = FormatProfiles.Find("atari")!.Build!("DIAG");
        var fdc = FakeFdc.WithImage(img);
        fdc.WriteProtected = true;
        using var diag = new AtariFloppy.Core.Drives.Diag.FdrawDiag(new AtariFloppy.Core.Drives.Fdraw.FdrawDevice(fdc, "B:"));
        var s = diag.Sensors(default);
        Eq(true, s.Track0AtZero, "stopa 0 na stopě 0");
        Eq(false, s.Track0Elsewhere, "stopa 0 mimo");
        Eq(true, s.WriteProtected, "ochrana");
        Eq(true, s.IndexSeen, "index");
        fdc.Track0SensorStuck = true;
        Eq(true, diag.Sensors(default).Track0Elsewhere, "zaseknuté čidlo stopy 0");

        var st = new AtariFloppy.Core.Drives.Diag.RpmStats();
        diag.MeasureRpm(5, st.Add, default);
        Eq(5, st.Count, "5 otáček");
        Assert(Math.Abs(st.Rpm - 300.75) < 0.1, "otáčky z doby otáčky");
        Assert(!fdc.MotorOn, "motor po měření vypnutý");

        diag.PrepareTrackRead(default);
        fdc.Tracks[(22, 0)][5].CrcError = true;
        var pass = diag.ReadTrack(22, 0, default);
        Eq(8, pass.Found, "8 z 9");
        Eq(6, pass.FailedSectors.Single(), "vadný sektor 6");
        Eq(0, fdc.Cyl - 22, "hlava na stopě 22");

        var layout = diag.Layout(0, 0, 9);
        Assert(layout.IsStandard && layout.TrackTimeUs == 199_500 && layout.Sectors[0].Us == 3000, "časovaný sken");
        diag.Clean(80, 1, _ => { }, default);
        Eq(0, fdc.Cyl, "po čištění hlava na stopě 0");
    }

    private static void T_Diag_ErrorReasons()
    {
        Assert(SectorErrors.Explain(new SectorIOException("x", 23)).Contains("CRC"), "CRC");
        Assert(SectorErrors.Explain(new SectorIOException("x", 27)).Contains("hlavičk"), "sektor nenalezen");
        Eq("jiná chyba", SectorErrors.Explain(new SectorIOException("jiná chyba", 0)), "neznámý kód = původní text");
        var img = FormatProfiles.Find("atari")!.Build!("REASON");
        var fdc = FakeFdc.WithImage(img);
        fdc.Tracks[(5, 1)][3].CrcError = true;
        var dev = new AtariFloppy.Core.Drives.Fdraw.FdrawDevice(fdc, "B:");
        var model = new SectorMapModel();
        SurfaceTestResult r;
        using (TrackActivity.Attach(model)) r = SurfaceTest.Run(dev, WriteTestMode.None);
        long lba = img.Geometry.Lba(5, 1, 3);
        Eq(SectorStatus.Bad, r.Map[lba], "vadný sektor");
        Assert(r.Map.Reasons[lba].Contains("CRC"), "důvod v mapě testu: " + r.Map.Reasons[lba]);
        Assert((model.ReasonFor(5, 1, 3) ?? "").Contains("CRC"), "důvod v živé mapě");
        Eq(null, model.ReasonFor(5, 1, 2), "dobrý sektor bez důvodu");
    }

    private static void T_Diag_ScpHistogram()
    {
        var rnd = new Random(1);
        double G() => Math.Sqrt(-2 * Math.Log(1 - rnd.NextDouble())) * Math.Cos(2 * Math.PI * rnd.NextDouble());
        double[] Rev(double jitter, double[] cells) { var l = new List<double>(); double sum = 0; while (sum < 200_000) { double v = cells[rnd.Next(cells.Length)] + jitter * G(); l.Add(v); sum += v; } return l.ToArray(); }
        var dd = new[] { 4.0, 6.0, 8.0 };
        var tracks = new Dictionary<(int, int), List<double[]>>
        {
            [(0, 0)] = new() { Rev(0.06, dd), Rev(0.06, dd) },
            [(22, 1)] = new() { Rev(0.4, dd), Rev(0.4, dd) },
            [(3, 0)] = new() { Rev(0.05, new[] { 2.0, 3.0, 4.0 }), Rev(0.05, new[] { 2.0, 3.0, 4.0 }) },
        };
        var scp = AtariFloppy.Core.Formats.ScpFile.Parse(AtariFloppy.Core.Formats.ScpFile.Build(tracks, 2));
        Assert(scp.HasTrack(22, 1) && !scp.HasTrack(22, 0), "stopy v souboru");
        Eq(2, scp.RevolutionMs(0, 0).Count, "2 otáčky");
        Assert(Math.Abs(scp.RevolutionMs(0, 0)[0] - 200) < 1, "doba otáčky 200 ms");
        var good = FluxHistogram.Build(scp.FluxUs(0, 0));
        Eq(3, good.Peaks.Count, "3 špičky DD: " + string.Join(",", good.Peaks));
        Assert(Math.Abs(good.Peaks[0] - 4) < 0.15 && Math.Abs(good.Peaks[2] - 8) < 0.15, "špičky 4 a 8 µs");
        Eq(FluxHistogram.Quality.Sharp, good.Grade, "zdravá stopa");
        Assert(good.Encoding.Contains("DD"), "DD zápis");
        var bad = FluxHistogram.Build(scp.FluxUs(22, 1));
        Assert(bad.Grade is FluxHistogram.Quality.Blurred or FluxHistogram.Quality.Fair, "rozmazaná stopa: " + bad.SpreadNs);
        Assert(bad.SpreadNs > good.SpreadNs * 2, "rozptyl větší");
        Assert(FluxHistogram.Build(scp.FluxUs(3, 0)).Encoding.Contains("HD"), "HD zápis");
        Eq(FluxHistogram.Quality.Empty, FluxHistogram.Build(new List<double>()).Grade, "prázdná stopa");
        // skutečná poškozená HD stopa (Greaseweazle, stopa 7/1): špičky 1,9 / 2,9 / 3,8 a falešná 4,6 — pořád MFM HD
        var damaged = FluxHistogram.Build(Rev(0.08, new[] { 1.9, 1.9, 1.9, 2.9, 3.8, 4.6 }));
        Assert(damaged.Encoding.Contains("HD") && damaged.Encoding.StartsWith("MFM"), "poškozená HD stopa: " + damaged.Encoding);
        Assert(FluxHistogram.Build(Rev(0.05, new[] { 2.0, 4.0, 6.0 })).Encoding.Contains("GCR"), "GCR 1:2:3");
    }

    private static void T_Diag_MediaChecks()
    {
        Assert(!MediaChecks.IsDeteriorating(new[] { 0, 1, 0, 1, 0, 1 }), "kolísání není rozpad");
        Assert(MediaChecks.IsDeteriorating(new[] { 0, 0, 1, 2, 3, 4 }), "chyb přibývá = rozpad");
        Assert(!MediaChecks.IsDeteriorating(new[] { 0, 1, 3 }), "málo čtení");
        Assert(!MediaChecks.IsDeteriorating(new[] { 5, 5, 5, 5, 5 }), "stále stejně vadná není rozpad");
        Eq('A', MediaChecks.Grade(1440, 0, 0).grade, "A");
        Eq('B', MediaChecks.Grade(1440, 3, 0).grade, "B");
        Eq('C', MediaChecks.Grade(1440, 40, 0).grade, "C slabé");
        Eq('C', MediaChecks.Grade(1440, 0, 1).grade, "C vadné");
    }

    private static void T_Diag_ReadHistory()
    {
        string file = Path.Combine(_tmp, "history.csv");
        if (File.Exists(file)) File.Delete(file);
        var h = new ReadHistory(file);
        var t = DateTime.Now;
        // stejná disketa: v A: chyby, v B: bez chyb → problém v A:
        h.Add(new ReadRecord(t, "B:", "DISK1", 1440, 0, 0, 0));
        var cur = new ReadRecord(t.AddMinutes(1), "A:", "DISK1", 1440, 6, 0, 6);
        h.Add(cur);
        var m = h.Analyze(cur);
        Assert(m.Any(x => x.warn && x.text.Contains("B:")), "problém je v této mechanice");
        Assert(m.Any(x => x.text.Contains("strany 1") || x.text.Contains("straně 1")), "chyby jen na straně 1");
        // opakovaně horší strana 1 a skoro každá disketa vadná
        for (int i = 2; i <= 5; i++) h.Add(new ReadRecord(t.AddMinutes(i), "A:", "DISK" + i, 1440, 9, 1, 8));
        var last = new ReadRecord(t.AddMinutes(9), "A:", "DISK9", 1440, 7, 0, 7);
        h.Add(last);
        m = h.Analyze(last);
        Assert(m.Any(x => x.warn && x.text.Contains("horní hlava")), "horší strana 1 = horní hlava");
        Assert(m.Any(x => x.warn && x.text.Contains("Skoro každá")), "vadná mechanika");
        var reload = new ReadHistory(file);
        Eq(h.Records.Count, reload.Records.Count, "historie se uloží a načte");
        Eq("", ReadHistory.DiskKey(new byte[512]), "prázdný boot sektor nemá otisk");
        Eq(16, ReadHistory.DiskKey(new byte[] { 1, 2, 3 }).Length, "otisk 8 bajtů");
    }

    private static void T_Diag_StepCheck()
    {
        var img = FormatProfiles.Find("atari")!.Build!("STEP");
        var fdc = FakeFdc.WithImage(img);
        using var diag = new AtariFloppy.Core.Drives.Diag.FdrawDiag(new AtariFloppy.Core.Drives.Fdraw.FdrawDevice(fdc, "B:"));
        diag.PrepareTrackRead(default);
        Assert(diag.StepCheck(40, 0, false, default).ok && diag.StepCheck(40, 0, true, default).ok, "zdravá mechanika");
        fdc.LosesStepsOutward = true;
        Assert(diag.StepCheck(40, 0, false, default).ok, "zvenku v pořádku");
        var (ok, detail) = diag.StepCheck(40, 0, true, default);
        Assert(!ok && detail.Contains("41"), "zevnitř ztratí krok: " + detail);
    }

    private static void T_Gw_ExplainErrors()
    {
        string v = AtariFloppy.Core.Drives.Gw.GwSession.Explain("Failed to verify Track 0.0");
        Assert(v.Contains("povrch") && !v.Contains("indexový puls"), "chyba ověření není chybějící index: " + v);
        string noDisk = AtariFloppy.Core.Drives.Gw.GwSession.Explain("Command Failed: GetFluxStatus: No Index");
        Assert(noDisk.Contains("není vložená disketa") && !noDisk.Contains("písmeno"), "No Index: " + noDisk);
        string wrongDrive = AtariFloppy.Core.Drives.Gw.GwSession.Explain("Command Failed: Seek: Track 0 not found");
        Assert(wrongDrive.Contains("písmeno") && !wrongDrive.Contains("vložená"), "Track 0 not found: " + wrongDrive);
        Assert(AtariFloppy.Core.Drives.Gw.GwSession.Explain("Command Failed: GetFluxStatus: Flux Underflow").Contains("USB"), "Flux Underflow");
        Assert(AtariFloppy.Core.Drives.Gw.GwSession.Explain("Track0 signal absent after seek to cylinder 0").Contains("stopu 0"), "Track0 signal absent");
        Assert(AtariFloppy.Core.Drives.Gw.GwSession.Explain("Cannot find the Greaseweazle device").Contains("není připojený"), "gw 1.23 without a device");
    }

    /// <summary>A gw program that fails at once with the given fatal error, whatever it is asked to do.</summary>
    private static AtariFloppy.Core.Drives.Gw.GwTool FailingGw(string fatalError)
    {
        bool windows = Environment.OSVersion.Platform == PlatformID.Win32NT;
        string script = Path_(windows ? "failing-gw.cmd" : "failing-gw.sh");
        File.WriteAllText(script, windows
            ? $"@echo ** FATAL ERROR:\r\n@echo {fatalError}\r\n@exit /b 1\r\n"
            : $"#!/bin/sh\necho '** FATAL ERROR:'\necho '{fatalError}'\nexit 1\n");
        if (!windows)
        {
            Sh("chmod", $"+x \"{script}\"", out _);
        }
        return AtariFloppy.Core.Drives.Gw.GwTool.Find(script) ?? throw new Exception("failing gw script not found");
    }

    private static void T_Gw_ProbeReportsHardwareErrors()
    {
        // No format can be read without the device or a disk: say so instead of "format not recognised".
        var hardwareErrors = new[]
        {
            (fatal: "Cannot find the Greaseweazle device", expected: "není připojený"),
            (fatal: "ClearCommError failed (PermissionError(13, 'Access is denied.', None, 5))", expected: "není připojený"),
            (fatal: "Command Failed: GetFluxStatus: No Index", expected: "není vložená disketa"),
            (fatal: "Command Failed: Seek: Track 0 not found", expected: "písmeno mechaniky"),
        };
        foreach (var (fatal, expected) in hardwareErrors)
        {
            var tool = FailingGw(fatal);
            int runs = 0;
            tool.OnCommand = _ => runs++;
            string message = "";
            try { new AtariFloppy.Core.Drives.Gw.GwSession(tool, null).Probe(); }
            catch (OperationException e) { message = e.Message; }
            Assert(message.Contains(expected), $"{fatal}: {message}");
            Eq(1, runs, "other formats are not tried: " + fatal);
        }

        // An error of one format only (here an unknown one) still means that no format was recognised.
        var probe = new AtariFloppy.Core.Drives.Gw.GwSession(FailingGw("Unknown format"), null).Probe();
        Assert(probe.Format == null && probe.Summary.Length > 0, "format error: " + probe.Summary);
    }

    /// <summary>
    /// A gw program with prepared answers: when its arguments contain the given text, it prints the lines and ends
    /// with an error if they contain a fatal one. The first matching answer wins; anything else succeeds silently.
    /// </summary>
    private static AtariFloppy.Core.Drives.Gw.GwTool ScriptedGw(params (string arguments, string[] lines)[] answers) =>
        ScriptedGwWithImages(answers.Select(a => (a.arguments, a.lines, (byte[]?)null)).ToArray());

    /// <summary>Like ScriptedGw, but an answer with an image also saves it to the file named by the last argument.</summary>
    private static AtariFloppy.Core.Drives.Gw.GwTool ScriptedGwWithImages(params (string arguments, string[] lines, byte[]? image)[] answers)
    {
        bool windows = Environment.OSVersion.Platform == PlatformID.Win32NT;
        var script = new System.Text.StringBuilder(windows
            ? "@echo off\r\nfor %%a in (%*) do set last=%%~a\r\n"
            : "#!/bin/sh\nfor last; do :; done\n");
        for (int i = 0; i < answers.Length; i++)
        {
            var (arguments, lines, image) = answers[i];
            string save = "";
            if (image != null)
            {
                string source = Path_($"scripted-gw-{i}.img");
                File.WriteAllBytes(source, image);
                save = windows ? $"copy /y \"{source}\" \"%last%\" >nul & " : $"cp \"{source}\" \"$last\"; ";
            }
            string output = Path_($"scripted-gw-{i}.txt");
            File.WriteAllLines(output, lines);
            int exitCode = lines.Contains("** FATAL ERROR:") ? 1 : 0;
            script.Append(windows
                ? $"echo %* | findstr /C:\"{arguments}\" >nul && ({save}type \"{output}\" & exit /b {exitCode})\r\n"
                : $"case \"$*\" in *\"{arguments}\"*) {save}cat \"{output}\"; exit {exitCode};; esac\n");
        }
        script.Append(windows ? "exit /b 0\r\n" : "exit 0\n");
        string path = Path_(windows ? "scripted-gw.cmd" : "scripted-gw.sh");
        File.WriteAllText(path, script.ToString());
        if (!windows)
        {
            Sh("chmod", $"+x \"{path}\"", out _);
        }
        return AtariFloppy.Core.Drives.Gw.GwTool.Find(path) ?? throw new Exception("scripted gw not found");
    }

    private static string[] WrittenTracks(IEnumerable<(int cyl, int head)> tracks) =>
        tracks.Select(t => $"T{t.cyl}.{t.head}: Writing Track (Bitcells)").ToArray();

    private static void T_Gw_WriteTestGoesOnAfterBadTrack()
    {
        // 80 tracks, 2 sides; tracks 0.0 and 5.1 are bad, 7.0 needs a second write
        var allTracks = Enumerable.Range(0, 80).SelectMany(c => new[] { (cyl: c, head: 0), (cyl: c, head: 1) }).ToList();
        string[] Failure(int cyl, int head) => new[] { "** FATAL ERROR:", $"Failed to verify Track {cyl}.{head}" };
        var tool = ScriptedGw(
            ("c=0-79", WrittenTracks(new[] { (0, 0) }).Concat(Failure(0, 0)).ToArray()),
            ("c=0:h=1", WrittenTracks(new[] { (0, 1) })),
            ("c=1-79", WrittenTracks(allTracks.Where(t => t.cyl >= 1 && (t.cyl < 5 || t.cyl == 5))).Concat(Failure(5, 1)).ToArray()),
            ("c=6-79", WrittenTracks(allTracks.Where(t => t.cyl >= 6)).Append("T7.0: Writing Track (Verify Failure: Retry #1)").ToArray()));
        var format = AtariFloppy.Core.Drives.Gw.GwFormat.ForGeometry(DiskGeometry.Dd720);
        var image = DiskFormatter.CreateBlank(DiskGeometry.Dd720, FormatStyle.Atari);
        var liveMap = new SectorMapModel();
        AtariFloppy.Core.Drives.Gw.GwWriteTest test;
        using (TrackActivity.Attach(liveMap)) test = new AtariFloppy.Core.Drives.Gw.GwSession(tool, null).WriteTest(image, format);
        Assert(test.Failed.SetEquals(new[] { (0, 0), (5, 1) }), "failed tracks: " + string.Join(" | ", test.Problems()));
        Assert(test.Weak.SetEquals(new[] { (7, 0) }), "repeated track");
        Assert(test.CoversWholeDisk, "whole disk tested");
        Eq('C', test.Grade?.grade, "grade");
        var map = test.BuildMap();
        Eq(SectorStatus.WriteFailed, map.Get(5, 1, 0), "map: failed");
        Eq(SectorStatus.Weak, map.Get(7, 0, 8), "map: repeated");
        Eq(SectorStatus.Ok, map.Get(79, 1, 0), "map: good");
        Eq(18, liveMap.Count(CellState.WriteFailed), "live map keeps both failed tracks");

        // every track fails: stop early and say that the rest was not tested
        var hopeless = ScriptedGw(allTracks.SelectMany(t => new[]
        {
            ($"c={t.cyl}-79", Failure(t.cyl, 0)),
            ($"c={t.cyl}:h=1", Failure(t.cyl, 1)),
        }).Distinct().Take(80).ToArray());
        var stopped = new AtariFloppy.Core.Drives.Gw.GwSession(hopeless, null).WriteTest(image, format);
        Eq(AtariFloppy.Core.Drives.Gw.GwSession.MaxFailedTracks, stopped.Failed.Count, "stops after the limit");
        Assert(!stopped.CoversWholeDisk && stopped.Problems().Any(p => p.Contains("není vyzkoušený")), "says that it is not complete");

        // gw ends without an error but writes nothing: no grade
        var silent = new AtariFloppy.Core.Drives.Gw.GwSession(ScriptedGw(), null).WriteTest(image, format);
        Assert(silent.Grade == null && silent.Problems().Single().Contains("není úplný"), "nothing written, no grade");

        // an error other than a failed verify still ends the test
        bool reported = false;
        try { new AtariFloppy.Core.Drives.Gw.GwSession(ScriptedGw(("write", new[] { "** FATAL ERROR:", "Disk is Write Protected" })), null).WriteTest(image, format); }
        catch (OperationException e) { reported = e.Message.Contains("proti zápisu"); }
        Assert(reported, "write protection is reported");
    }

    /// <summary>The map gw prints after a read: '.' = read, 'X' = missing.</summary>
    private static string[] ReadSummary(IReadOnlyList<int> cylinders, int sectorsPerTrack, params (int cyl, int head, int sector)[] missing) =>
        ReadSummary(cylinders, _ => sectorsPerTrack, missing);

    private static string[] ReadSummary(IReadOnlyList<int> cylinders, Func<int, int> sectorsPerTrack, params (int cyl, int head, int sector)[] missing)
    {
        char Mark(int cyl, int head, int sector) => sector >= sectorsPerTrack(cyl) ? ' ' : missing.Contains((cyl, head, sector)) ? 'X' : '.';
        string tens = string.Concat(cylinders.Select((c, i) => i > 0 && cylinders[i - 1] / 10 == c / 10 ? " " : (c / 10).ToString()));
        var lines = new List<string> { "Cyl-> " + tens, "H. S: " + string.Concat(cylinders.Select(c => c % 10)) };
        foreach (int head in new[] { 0, 1 })
        {
            for (int sector = 0; sector < cylinders.Max(sectorsPerTrack); sector++)
            {
                lines.Add($"{head}.{sector,2}: " + string.Concat(cylinders.Select(c => Mark(c, head, sector))));
            }
        }
        return lines.ToArray();
    }

    private static void T_Gw_SecondPassMarksOnlyWeakSectors()
    {
        var geometry = DiskGeometry.Dd720;
        var format = AtariFloppy.Core.Drives.Gw.GwFormat.ForGeometry(geometry);
        var wholeDisk = Enumerable.Range(0, 80).ToList();
        byte[] Filled(byte value) => Enumerable.Repeat(value, (int)geometry.SizeBytes).ToArray();
        AtariFloppy.Core.Drives.Gw.GwSession.ReadResult Read(out List<string> commands, AtariFloppy.Core.Drives.Gw.GwRetry retry, params (string, string[], byte[]?)[] answers)
        {
            var tool = ScriptedGwWithImages(answers);
            var run = new List<string>();
            tool.OnCommand = run.Add;
            commands = run;
            return new AtariFloppy.Core.Drives.Gw.GwSession(tool, null).Read(format, retry: retry);
        }
        const AtariFloppy.Core.Drives.Gw.GwRetry normal = AtariFloppy.Core.Drives.Gw.GwRetry.WhenSomethingWasRead;
        var missingAtFirst = new[] { (3, 1, 4), (3, 1, 5), (40, 0, 0), (79, 1, 8) };
        var firstPass = ("--retries 0", ReadSummary(wholeDisk, 9, missingAtFirst), Filled(0x11));

        // the second pass finds three of the four missing sectors and does not find a good one of the first pass
        var secondPass = ("--retries 3", ReadSummary(new[] { 3, 40, 79 }, 9, (79, 1, 8), (3, 0, 0)), Filled(0x22));
        var result = Read(out var commands, normal, firstPass, secondPass);
        Eq(2, commands.Count, "two passes");
        Assert(commands[1].Contains("c=3,40,79"), "only cylinders with missing sectors: " + commands[1]);
        Eq(3, result.Map.Count(SectorStatus.Weak), "weak = found by the second pass");
        Eq(1, result.Map.Count(SectorStatus.Bad), "still missing");
        Eq(SectorStatus.Weak, result.Map.Get(3, 1, 4), "found by the second pass");
        Eq(SectorStatus.Ok, result.Map.Get(3, 1, 3), "its neighbour was good at first");
        Eq(SectorStatus.Ok, result.Map.Get(3, 0, 0), "a sector of the first pass is not lost");
        byte Content(int cyl, int head, int sector) => result.Image.Data[geometry.Lba(cyl, head, sector) * 512];
        Eq((byte)0x22, Content(3, 1, 4), "data of the second pass");
        Eq((byte)0x11, Content(3, 1, 3), "data of the first pass");
        Eq((byte)0x11, Content(3, 0, 0), "good data are not overwritten");

        // a failed second pass keeps the first result
        var failed = Read(out _, normal, firstPass, ("--retries 3", new[] { "** FATAL ERROR:", "No Index" }, null));
        Eq(4, failed.Map.Count(SectorStatus.Bad), "first result is kept");
        Assert(failed.Warnings.Single().Contains("No Index"), "the failure is reported");

        // nothing read at all: probably a wrong format, retries would only take minutes
        var everything = wholeDisk.SelectMany(c => Enumerable.Range(0, 18).Select(i => (c, i / 9, i % 9))).ToArray();
        var nothing = Read(out commands, normal, ("--retries 0", ReadSummary(wholeDisk, 9, everything), Filled(0)));
        Eq(1, commands.Count, "no second pass");
        Assert(nothing.Warnings.Single().Contains("jiný formát"), "explains what to try");

        // a rescue tries again even then
        Read(out commands, AtariFloppy.Core.Drives.Gw.GwRetry.Always, ("--retries 0", ReadSummary(wholeDisk, 9, everything), Filled(0)),
             ("--retries 3", ReadSummary(wholeDisk, 9), Filled(0)));
        Eq(2, commands.Count, "a rescue always tries again");

        // most of the disk unreadable: skipped only when the disk is going to be erased
        var mostly = ("--retries 0", ReadSummary(wholeDisk, 9, everything.Take(1000).ToArray()), Filled(0));
        Read(out commands, AtariFloppy.Core.Drives.Gw.GwRetry.WhenMostWasRead, mostly);
        Eq(1, commands.Count, "skipped before an erasing test");
        Read(out commands, normal, mostly, ("--retries 3", ReadSummary(Enumerable.Range(0, 56).ToList(), 9), Filled(0)));
        Eq(2, commands.Count, "a backup always tries again");
    }

    private static void T_Gw_MacZonesInMapAndSecondPass()
    {
        // 12 sectors per track on the outer cylinders, 8 on the inner ones; cylinder 40 starts at sector 896 of the image
        var format = AtariFloppy.Core.Drives.Gw.GwFormat.Mac(twoSided: true);
        byte[] Filled(byte value) => Enumerable.Repeat(value, (int)format.Geometry.SizeBytes).ToArray();
        static int SectorsPerTrack(int cyl) => 12 - cyl / 16;
        var wholeDisk = Enumerable.Range(0, 80).ToList();

        var healthy = new AtariFloppy.Core.Drives.Gw.GwSession(ScriptedGwWithImages(
            ("--retries 0", ReadSummary(wholeDisk, SectorsPerTrack), Filled(0x11))), null).Read(format);
        Eq(1600, healthy.Map.Count(SectorStatus.Ok), "a healthy disk has no missing sectors");

        var tool = ScriptedGwWithImages(
            ("--retries 0", ReadSummary(wholeDisk, SectorsPerTrack, (40, 1, 2), (79, 0, 7)), Filled(0x11)),
            ("c=40,79", ReadSummary(new[] { 40, 79 }, SectorsPerTrack, (79, 0, 7)), Filled(0x22)));
        var repaired = new AtariFloppy.Core.Drives.Gw.GwSession(tool, null).Read(format);
        const int foundLba = 896 + 10 + 2;
        Eq(SectorStatus.Weak, repaired.Map[foundLba], "sector found by the second pass");
        Assert(Enumerable.Range(0, 1600).All(lba => repaired.Image.Data[lba * 512] == (lba == foundLba ? 0x22 : 0x11)), "only that sector is replaced");
        Assert(repaired.Warnings.Single().Contains("79.0"), "the real track of the missing sector is named");
    }

    private static void T_Gw_AnsweringDriveLetters()
    {
        string[] noDrive = { "** FATAL ERROR:", "Command Failed: Seek: Track 0 not found" };
        List<string> Answering(AtariFloppy.Core.Drives.Gw.GwTool tool) => AtariFloppy.Core.Drives.Gw.GwSession.AnsweringDrives(tool, null, new[] { "A", "B" });
        Eq("B", string.Join(",", Answering(ScriptedGw(("--drive A", noDrive)))), "only B answers");
        Eq("", string.Join(",", Answering(ScriptedGw(("seek", noDrive)))), "no drive");
        bool reported = false;
        try { Answering(ScriptedGw(("seek", new[] { "** FATAL ERROR:", "Cannot find the Greaseweazle device" }))); }
        catch (OperationException) { reported = true; }
        Assert(reported, "a missing Greaseweazle is not a missing drive");
    }

    private static void T_Gw_ErrorSaysDiskIsPartlyOverwritten()
    {
        var format = AtariFloppy.Core.Drives.Gw.GwFormat.ForGeometry(DiskGeometry.Dd720);
        var image = DiskFormatter.CreateBlank(DiskGeometry.Dd720, FormatStyle.Atari);
        string Failure(params string[] lines)
        {
            try { new AtariFloppy.Core.Drives.Gw.GwSession(ScriptedGw(("write", lines)), null).Write(image, format, verify: true); }
            catch (OperationException e) { return e.Message; }
            return "";
        }
        const string warning = "zčásti přepsaná";
        Assert(Failure("T0.0: Writing Track (Bitcells)", "** FATAL ERROR:", "Failed to verify Track 0.0").Contains(warning), "a track was written");
        Assert(!Failure("** FATAL ERROR:", "Command Failed: Seek: Track 0 not found").Contains(warning), "nothing was written");
        Assert(!Failure("T0.0: Writing Track (Bitcells)", "** FATAL ERROR:", "Command Failed: WriteFlux: No Index").Contains(warning), "no disk inserted");
        Assert(Failure("T0.0: Writing Track (Bitcells)", "T0.0: Writing Track (Verify Failure: Retry #1)", "** FATAL ERROR:", "Command Failed: WriteFlux: No Index").Contains(warning), "the first track was already written once");
        Assert(!Failure("T0.0: Writing Track (Bitcells)", "** FATAL ERROR:", "Command Failed: WriteFlux: Disk is Write Protected").Contains(warning), "a protected disk is unchanged");
    }

    private static void T_Gw_SectorsPerTrack()
    {
        static AtariFloppy.Core.Drives.Gw.GwSession.ImdTrack Track(params int[] ids) => new(new List<int>(), new Dictionary<int, byte[]>(), 500, ids.ToList());
        static int Count(int headers, Dictionary<(int, int), AtariFloppy.Core.Drives.Gw.GwSession.ImdTrack>? scan, byte[]? boot) =>
            AtariFloppy.Core.Drives.Gw.GwSession.SectorsPerTrack(headers, scan, 2, 512, boot);
        var all18 = Enumerable.Range(1, 18).ToArray();
        byte[] boot18 = DiskFormatter.CreateBlank(DiskGeometry.Hd1440, FormatStyle.Pc).Data.Take(512).ToArray();
        byte[] boot9 = DiskFormatter.CreateBlank(DiskGeometry.Dd720, FormatStyle.Pc).Data.Take(512).ToArray();

        Eq(18, Count(26, new() { [(0, 0)] = Track(all18.Concat(all18.Take(8)).ToArray()) }, null), "sectors seen twice are counted once");
        Eq(18, Count(17, new() { [(0, 0)] = Track(all18.Take(17).ToArray()), [(39, 0)] = Track(all18) }, boot18), "a missing header is added by the boot sector");
        Eq(17, Count(17, new() { [(0, 0)] = Track(all18.Take(17).ToArray()) }, boot18), "nothing is added when the last sector was seen nowhere");
        Eq(10, Count(10, new() { [(0, 0)] = Track(Enumerable.Range(1, 10).ToArray()) }, boot9), "sectors beyond the boot sector are kept");
        Eq(9, Count(9, null, boot18), "without the scan file the count from gw stays");
        Eq(18, Count(17, new() { [(0, 0)] = Track(all18.Take(17).ToArray()), [(39, 0)] = Track(all18) }, null), "no boot sector: another track shows the missing header");
        Eq(9, Count(9, new() { [(0, 0)] = Track(Enumerable.Range(1, 9).ToArray()), [(80, 0)] = Track(all18) }, null), "leftovers past track 79 do not count");
    }

    private static void T_Gw_ProbeWithUnevenRotation()
    {
        // The second revolution starts elsewhere, so gw reports every sector twice (seen on a real 1.44 MB disk).
        var img = DiskFormatter.CreateBlank(DiskGeometry.Hd1440, FormatStyle.Pc, null, new Random(5));
        string steady = Path_("steady.scp"), uneven = Path_("uneven.scp");
        ToFlux(img, AtariFloppy.Core.Drives.Gw.GwFormat.ForGeometry(DiskGeometry.Hd1440), steady);
        var flux = ScpFile.Load(steady);
        var tracks = new Dictionary<(int, int), List<double[]>>();
        foreach (int c in new[] { 0, 39, 79 })   // the tracks the detection reads
        {
            for (int h = 0; h < 2; h++)
            {
                var allRevolutions = flux.FluxUs(c, h);
                double[] revolution = allRevolutions.Take(allRevolutions.Count / flux.Revolutions).ToArray();
                int shift = revolution.Length / 10;
                tracks[(c, h)] = new() { revolution, revolution.Skip(shift).Concat(revolution.Take(shift)).ToArray() };
            }
        }
        File.WriteAllBytes(uneven, ScpFile.Build(tracks, 2));
        var probe = FakeGw(uneven).Probe();
        Eq(DiskGeometry.Hd1440, probe.Format?.Geometry, "format: " + probe.Summary);
    }

    private static void T_Gw_ImdTracks()
    {
        // stopa 79 normálně, „stopa 80“ s hlavičkami stopy 79 (hlava dál nedojela) → mapa válců
        var ms = new MemoryStream();
        var hdr = System.Text.Encoding.ASCII.GetBytes("IMD 1.18: test\r\n"); ms.Write(hdr, 0, hdr.Length); ms.WriteByte(0x1A);
        void Track(int cyl, int[]? cmap)
        {
            ms.WriteByte(5); ms.WriteByte((byte)cyl); ms.WriteByte((byte)(cmap != null ? 0x80 : 0)); ms.WriteByte(2); ms.WriteByte(2);
            ms.WriteByte(1); ms.WriteByte(2);
            if (cmap != null) foreach (int c in cmap) ms.WriteByte((byte)c);
            ms.WriteByte(1); ms.Write(new byte[512], 0, 512);      // celý sektor
            ms.WriteByte(2); ms.WriteByte(0xE5);                   // komprimovaný sektor
        }
        Track(79, null);
        Track(80, new[] { 79, 79 });
        string f = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(f, ms.ToArray());
            var imd = AtariFloppy.Core.Drives.Gw.GwSession.ImdTracks(f)!;
            Assert(imd[(79, 0)].CylinderIds.SequenceEqual(new[] { 79, 79 }), "stopa 79");
            Assert(imd[(80, 0)].CylinderIds.SequenceEqual(new[] { 79, 79 }), "stopa 80 má hlavičky stopy 79");
            Eq(512, imd[(79, 0)].Sectors[1].Length, "celý sektor");
            Assert(imd[(79, 0)].Sectors[2].All(x => x == 0xE5), "komprimovaný sektor");
            // PC 1,44 MB s pozůstatkem 81. stopy: BPB říká 2880 sektorů → 80 stop; Atari 82 stop zůstane
            var pc = DiskFormatter.CreateBlank(DiskGeometry.Hd1440, FormatStyle.Pc).Data.Take(512).ToArray();
            Eq(80, AtariFloppy.Core.Drives.Gw.GwSession.TracksOfFileSystem(81, 2, 18, 512, pc), "81 → 80 podle FAT");
            var at = DiskFormatter.CreateBlank(new DiskGeometry(82, 2, 10), FormatStyle.Atari).Data.Take(512).ToArray();
            Eq(82, AtariFloppy.Core.Drives.Gw.GwSession.TracksOfFileSystem(82, 2, 10, 512, at), "Atari 82 stop zůstane");
            Eq(81, AtariFloppy.Core.Drives.Gw.GwSession.TracksOfFileSystem(81, 2, 18, 512, new byte[512]), "bez BPB beze změny");
            // stopa 79 nečitelná → probe vidí jen stopu 39; BPB 720 KB říká 80 stop, ne 40
            var dd = DiskFormatter.CreateBlank(DiskGeometry.Dd720, FormatStyle.Atari).Data.Take(512).ToArray();
            Eq(80, AtariFloppy.Core.Drives.Gw.GwSession.TracksOfFileSystem(40, 2, 9, 512, dd), "40 → 80 podle FAT");
            Eq(40, AtariFloppy.Core.Drives.Gw.GwSession.TracksOfFileSystem(40, 2, 9, 512, new byte[512]), "40 bez BPB zůstane");
        }
        finally { File.Delete(f); }
    }

    private static void T_Flux_MfmDecodeAndRescue()
    {
        // malá „disketa“ 3 stopy × 2 strany × 9 sektorů DD, zakódovaná do toku MFM s chvěním
        var g = new DiskGeometry(3, 2, 9);
        var rnd = new Random(7);
        byte[] Data(int c, int h, int r) { var d = new byte[512]; for (int i = 0; i < 512; i++) d[i] = (byte)(c * 31 + h * 7 + r * 13 + i); return d; }
        double[] Track(int c, int h, bool corrupt) =>
            MfmEncoder.Encode(Enumerable.Range(1, 9).Select(r => (c, h, r, Data(c, h, r))), 2.0, corrupt).Select(x => x + (rnd.NextDouble() - 0.5) * 0.3).ToArray();
        string dir = Path.Combine(Path.GetTempPath(), "dtk-flux-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            // soubor A: stopa 1 strana 1 má ve všech otáčkách vadná data; soubor B (jiná mechanika) ji má dobře, ale chybí mu stopa 2
            var a = new Dictionary<(int, int), List<double[]>>();
            var b = new Dictionary<(int, int), List<double[]>>();
            for (int c = 0; c < 3; c++)
                for (int h = 0; h < 2; h++)
                {
                    bool bad = c == 1 && h == 1;
                    a[(c, h)] = new() { Track(c, h, bad), Track(c, h, bad) };
                    if (c != 2) b[(c, h)] = new() { Track(c, h, false), Track(c, h, false) };
                }
            string pa = Path.Combine(dir, "a.scp"), pb = Path.Combine(dir, "b.scp");
            File.WriteAllBytes(pa, ScpFile.Build(a, 2));
            File.WriteAllBytes(pb, ScpFile.Build(b, 2));

            var dec = MfmDecoder.Decode(ScpFile.Load(pa).FluxUs(0, 0), 2.0, 0.05, 0);
            Eq(18, dec.Count(s => s.Ok), "dvě otáčky × 9 sektorů s platným CRC");
            Assert(dec.First(s => s.Sector == 5).Data.SequenceEqual(Data(0, 0, 5)), "obsah sektoru");
            Assert(MfmDecoder.Decode(ScpFile.Load(pa).FluxUs(1, 1), 2.0, 0.05, 0).All(s => !s.Ok), "poškozená data mají špatné CRC");

            var one = FluxRescue.Run(new[] { pa });
            Eq(g, one.Geometry, "formát z toku");
            Eq(9, one.MissingLbas().Count(), "z jednoho souboru chybí stopa 1/1");
            Assert(one.Missing.Count == 9 && one.Missing.Values.All(k => k == MissingKind.Weak), "vadná data = slabé sektory");
            Assert(!one.Advice(1).hopeless, "slabé sektory: další čtení má smysl");
            var lost = new FluxRescueResult();
            lost.Missing[(9, 0, 1)] = MissingKind.NoSignal;
            Assert(lost.Advice(1).hopeless, "bez záznamu = beznadějné");
            lost.Missing[(8, 1, 1)] = MissingKind.Unreadable;
            Assert(!lost.Advice(1).hopeless && lost.Advice(2).hopeless, "nečitelný: s jednou mechanikou zkusit další, po dvou už ne");
            Assert(FluxRescue.DropoutShare(new[] { 2.0, 3.0, 40.0, 4.0 }, 1.0) > 0.5 && FluxRescue.DropoutShare(new[] { 2.0, 3.0, 4.0 }, 1.0) == 0, "místa bez záznamu");
            var both = FluxRescue.Run(new[] { pa, pb });
            Eq(0, both.MissingLbas().Count(), "dva soubory se doplní");
            Eq(9, both.FromFile[1], "druhý soubor dodal jen chybějící");
            var img = new DiskImage(g);
            both.FillImage(img);
            Assert(img.Data.Skip((int)g.Offset(1, 1, 3)).Take(512).SequenceEqual(Data(1, 1, 4)), "sektor z druhého souboru v obrazu");
        }
        finally { Directory.Delete(dir, true); }
    }

    private static void T_Fat12_HoldsData()
    {
        // 1,44 MB PC: boot 1 + 2×9 FAT + 14 sektorů adresáře → data od sektoru 33, cluster = 1 sektor
        var d = DiskFormatter.CreateBlank(DiskGeometry.Hd1440, FormatStyle.Pc).Data;
        static void SetFat(byte[] disk, int cluster, int value)
        {
            int o = 512 + cluster * 3 / 2;
            if ((cluster & 1) != 0) { disk[o] = (byte)(disk[o] & 0x0F | (value << 4) & 0xF0); disk[o + 1] = (byte)(value >> 4); }
            else { disk[o] = (byte)value; disk[o + 1] = (byte)(disk[o + 1] & 0xF0 | (value >> 8) & 0x0F); }
        }
        SetFat(d, 10, 0xFF7);   // vadný cluster
        SetFat(d, 11, 0xFFF);   // konec souboru = obsazený
        var v = Fat12Volume.TryOpen(d, out _)!;
        Assert(v.HoldsData(0), "boot sektor nese data");
        Assert(v.HoldsData(20), "kořenový adresář nese data");
        Assert(!v.HoldsData(33 + 8), "cluster 10 je označený jako vadný");
        Assert(v.HoldsData(33 + 9), "cluster 11 patří souboru");
        Assert(!v.HoldsData(33 + 10), "cluster 12 je volný");
        Assert(!v.HoldsData(2879), "poslední sektor je volný");
    }

    private static void T_Rescue_SameDisk()
    {
        var a = DiskFormatter.CreateBlank(DiskGeometry.Dd720, FormatStyle.Atari, "HRA A");
        var b = DiskFormatter.CreateBlank(DiskGeometry.Dd720, FormatStyle.Atari, "HRA B");
        b.Data[8] ^= 1;   // jiné sériové číslo = jiná disketa stejného formátu
        var st = new RescueState(a.Geometry);
        byte[] Boot(DiskImage i) => i.Data.Take(512).ToArray();
        Assert(Rescue.SameDisk(a, st, Boot(a)), "stejná disketa");
        Assert(!Rescue.SameDisk(a, st, Boot(b)), "jiná disketa");
        Assert(Rescue.SameDisk(a, st, null), "boot sektor z diskety nejde přečíst → nejde poznat");
        st.Missing.Add(0);
        Assert(Rescue.SameDisk(a, st, Boot(b)), "boot sektor v obrazu chybí → nejde poznat");
    }

    private static void T_ImageFile_SaveReplaces()
    {
        string f = Path_("prepis.st");
        ImageFile.Save(RandomImage(DiskGeometry.Dd720, 1), f);
        var second = RandomImage(DiskGeometry.Dd720, 2);
        ImageFile.Save(second, f);
        Assert(File.ReadAllBytes(f).SequenceEqual(second.Data), "nový obsah");
        Assert(!File.Exists(f + ".tmp"), "bez dočasného souboru");
    }

    private static void T_Rescue_VoteAndRetry()
    {
        // hlasování: 9 kopií, každá s jinými 6 pokaženými bity → původní obsah
        var rnd = new Random(3);
        var orig = new byte[512]; rnd.NextBytes(orig);
        var copies = Enumerable.Range(0, 9).Select(_ => { var c = (byte[])orig.Clone(); for (int i = 0; i < 6; i++) c[rnd.Next(512)] ^= (byte)(1 << rnd.Next(8)); return c; }).ToList();
        var (voted, uncertain) = MediaChecks.Vote(copies);
        Assert(voted.SequenceEqual(orig), "hlasování vrátí původní data");
        Eq(0, uncertain, "žádné nejisté bity");

        // fdrawcmd: trvale vadný sektor se poskládá hlasováním, ostatní data zůstanou
        var img = FormatProfiles.Find("atari")!.Build!("RESCUE");
        new Random(9).NextBytes(img.Data);
        var fdc = FakeFdc.WithImage(img);
        fdc.Tracks[(5, 0)][2].CrcError = true;
        var dev = new AtariFloppy.Core.Drives.Fdraw.FdrawDevice(fdc, "B:");
        var result = new OperationResult();
        var read = DiskOperations.ReadDisk(dev, SideMode.Auto, result);
        long lba = img.Geometry.Lba(5, 0, 2);
        var st = new RescueState(read.Geometry);
        foreach (var bsec in result.BadSectors) st.Missing.Add(read.Geometry.Lba(bsec.Track, bsec.Side, bsec.Sector - 1));
        Eq(1, st.Missing.Count, "jeden chybějící sektor");
        var rr = Rescue.RetryMissing(dev, read, st, 15, vote: true);
        Eq(1, rr.NewlyVoted, "poskládán hlasováním");
        Assert(st.Voted.Contains(lba) && st.Missing.Contains(lba), "poskládaný zůstává mezi chybějícími");
        Assert(read.Data.Skip((int)lba * 512).Take(512).SequenceEqual(img.Data.Skip((int)lba * 512).Take(512)), "poskládaná data = původní");

        // bez hlasování: sektor, který se napodruhé přečte, se doplní
        var mem = new MemoryDevice(RandomImage(DiskGeometry.Dd720, 4));
        long flaky = DiskGeometry.Dd720.Lba(12, 1, 6);
        mem.FlakySectors[flaky] = 9;
        var r2 = new OperationResult();
        var img2 = DiskOperations.ReadDisk(mem, SideMode.Double, r2);
        var st2 = new RescueState(img2.Geometry);
        foreach (var bsec in r2.BadSectors) st2.Missing.Add(img2.Geometry.Lba(bsec.Track, bsec.Side, bsec.Sector - 1));
        Assert(st2.Missing.Contains(flaky), "napoprvé nepřečtený");
        var rr2 = Rescue.RetryMissing(mem, img2, st2, 10, vote: false);
        Eq(1, rr2.Recovered, "doplněn opakovaným čtením");
        Eq(0, st2.Missing.Count, "nic nechybí");

        // stav se uloží a načte
        string path = Path.Combine(_tmp, "zachrana.st");
        st.History.Add("test");
        st.Save(path);
        var back = RescueState.Load(path, read.Geometry)!;
        Assert(back.Missing.SetEquals(st.Missing) && back.Voted.SetEquals(st.Voted) && back.History.Contains("test"), "stav záchrany");
    }

    private static void T_Diag_GwParsers()
    {
        Eq(200.123, AtariFloppy.Core.Drives.Gw.GwSession.ParsePeriodMs("Rate: 299.815 rpm ; Period: 200.123 ms") ?? 0, "gw rpm");
        Eq(null, AtariFloppy.Core.Drives.Gw.GwSession.ParsePeriodMs("FASTEST:  Rate"), "bez čísla");
        Eq(false, AtariFloppy.Core.Drives.Gw.GwSession.ParsePin("Pin 26 is Low (0v)"), "pin nízko");
        Eq(true, AtariFloppy.Core.Drives.Gw.GwSession.ParsePin("Pin 28 is High (5v)"), "pin vysoko");
        Eq(null, AtariFloppy.Core.Drives.Gw.GwSession.ParsePin("Command Failed: Bad Pin"), "nečitelný pin");
        var o = new AtariFloppy.Core.Drives.Gw.GwOutput();
        foreach (var l in new[] { "T5.0: IBM MFM (7/9 sectors) from Raw Flux (100000 flux in 200.00ms)", "Cyl-> 0", "H. S: 5",
                                  "0. 0: .", "0. 1: .", "0. 2: X", "0. 3: .", "0. 4: .", "0. 5: X", "0. 6: .", "0. 7: .", "0. 8: .", "Found 7 sectors of 9 (77%)" })
            o.Feed(l);
        Eq("2,5", string.Join(",", AtariFloppy.Core.Drives.Gw.GwSession.MissingSectors(o, 5, 0)), "chybějící sektory ze souhrnu");
    }

    private static void T_Gw_OutputParser()
    {
        var o = new AtariFloppy.Core.Drives.Gw.GwOutput();
        foreach (var l in new[] {
            "Reading c=0-1:h=0-1 revs=2",
            "T0.0: IBM MFM (9/9 sectors) from Raw Flux (100000 flux in 200.00ms)",
            "T0.1: IBM MFM (8/9 sectors) from Raw Flux (100000 flux in 200.00ms)",
            "T0.1: IBM MFM (9/9 sectors) from Raw Flux (100000 flux in 200.00ms) (Retry #0.1)",
            "T1.0: IBM MFM (7/9 sectors) from Raw Flux (100000 flux in 200.00ms)",
            "T1.0: Giving up: 2 sectors missing",
            "T1.1: IBM MFM (9/9 sectors) from Raw Flux (100000 flux in 200.00ms)",
            "Cyl-> 0 ", "H. S: 01",
            "0. 0: ..", "0. 1: ..", "0. 2: .X", "0. 3: .X", "0. 4: ..", "0. 5: ..", "0. 6: ..", "0. 7: ..", "0. 8: ..",
            "1. 0: ..", "1. 1: ..", "1. 2: ..", "1. 3: ..", "1. 4: ..", "1. 5: ..", "1. 6: ..", "1. 7: ..", "1. 8: ..",
            "Found 34 sectors of 36 (94%)" })
            o.Feed(l);
        Eq(34, o.FoundSectors ?? -1, "nalezeno");
        Assert(o.GaveUp.Contains((1, 0)), "vzdal stopu 1.0");
        var map = o.BuildMap(AtariFloppy.Core.Drives.Gw.GwFormat.ForGeometry(new DiskGeometry(2, 2, 9)));
        Eq(SectorStatus.Bad, map.Get(1, 0, 2), "X = vadný");
        Eq(SectorStatus.Ok, map.Get(0, 0, 5), "OK");
        Eq(2, map.Count(SectorStatus.Bad), "2 vadné");

        var raw = new AtariFloppy.Core.Drives.Gw.GwOutput();
        Eq((12, 1), raw.Feed("T12.1: Raw Flux (100000 flux in 600.00ms)") ?? (-1, -1), "průběh zálohy toku");

        var f = new AtariFloppy.Core.Drives.Gw.GwOutput();
        f.Feed("** FATAL ERROR:"); f.Feed("No Index Pulse Detected");
        Eq("No Index Pulse Detected", f.Fatal, "fatální chyba");
        var w = new AtariFloppy.Core.Drives.Gw.GwOutput();
        w.Feed("T5.1: Writing Track (Verify Failure: Retry #1)");
        w.Feed("Command Failed: Failed to verify Track 5.1");
        Assert(w.VerifyRetries.Contains((5, 1)) && w.Fatal != null, "selhání ověření");
        Assert(w.VerifyFailed.SequenceEqual(new[] { (5, 1) }), "failed track is known");
    }

    private static AtariFloppy.Core.Drives.Gw.GwSession FakeGw(string diskFile)
    {
        // fake-gw.py se spouští přímo přes #! — to jde jen na Linuxu
        if (Environment.OSVersion.Platform == PlatformID.Win32NT) Skip("fake-gw.py jen na Linuxu");
        Environment.SetEnvironmentVariable("AFLOPPY_FAKE_DISK", diskFile);
        string script = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "..", "..", "fake-gw.py");
        var tool = AtariFloppy.Core.Drives.Gw.GwTool.Find(Path.GetFullPath(script)) ?? throw new Exception("fake-gw.py nenalezen");
        return new AtariFloppy.Core.Drives.Gw.GwSession(tool, "COM9", "A");
    }

    private static void ToFlux(DiskImage img, AtariFloppy.Core.Drives.Gw.GwFormat f, string flux)
    {
        string raw = Path_("src" + f.ImageExt);
        File.WriteAllBytes(raw, img.Data);
        string args = f.DiskDefs != null ? $"--diskdefs \"{Path_("defs.cfg")}\" " : "";
        if (f.DiskDefs != null) File.WriteAllText(Path_("defs.cfg"), f.DiskDefs);
        if (File.Exists(flux)) File.Delete(flux);
        string o = Sh("gw", $"convert {args}--format {f.Name} \"{raw}\" \"{flux}\"", out int c);
        Eq(0, c, "gw convert: " + o);
    }

    private static void T_Gw_ProbeReadWriteAtariExtended()
    {
        var g = new DiskGeometry(82, 2, 10);
        var img = DiskFormatter.CreateBlank(g, FormatStyle.Atari, "DEMO", new Random(6));
        for (int i = 40000; i < img.Data.Length; i++) img.Data[i] = (byte)(i * 3);
        var fmt = AtariFloppy.Core.Drives.Gw.GwFormat.ForGeometry(g);
        Assert(fmt.DiskDefs != null && fmt.DiskDefs.Contains("cyls = 82") && fmt.DiskDefs.Contains("gap3 = 30"), "vlastní diskdef");
        string disk = Path_("atari82.hfe");
        ToFlux(img, fmt, disk);

        var gw = FakeGw(disk);
        var probe = gw.Probe();
        Assert(probe.Format != null, "rozpoznáno: " + probe.Summary);
        Eq(g, probe.Format!.Geometry, "geometrie z rozpoznání");

        int progressCalls = 0;
        var r = gw.Read(probe.Format, (d, t, _) => progressCalls++);
        Assert(r.Image.Data.SequenceEqual(img.Data), "přečtená data");
        Eq(g.TotalSectors, r.Map.Count(SectorStatus.Ok), "mapa: vše OK");
        Assert(progressCalls >= g.TrackCount, "průběh po stopách");

        // zápis jiného obsahu a zpětné čtení
        var img2 = DiskFormatter.CreateBlank(g, FormatStyle.Atari, "NOVA", new Random(7));
        for (int i = 50000; i < img2.Data.Length; i++) img2.Data[i] = (byte)(i * 5);
        var wmap = new SectorMapModel();
        AtariFloppy.Core.Drives.Gw.GwOutput w;
        using (TrackActivity.Attach(wmap)) w = gw.Write(img2, fmt, verify: true);
        Eq(g.TotalSectors, wmap.Count(CellState.Verified), "mapa po zápisu gw");
        Eq(g.TrackCount, w.Written.Count, "zapsané stopy");
        var r2 = gw.Read(fmt);
        Assert(r2.Image.Data.SequenceEqual(img2.Data), "data po zápisu");

        // pomalé USB: zápis se vůbec nezačne a disketa zůstane beze změny
        var before = File.ReadAllBytes(disk);
        Environment.SetEnvironmentVariable("AFLOPPY_FAKE_SLOW_USB", "1");
        try
        {
            bool refused = false;
            try { FakeGw(disk).Write(img, fmt, verify: true); }
            catch (OperationException e) { refused = e.Message.Contains("USB"); }
            Assert(refused, "pomalé USB: zápis odmítnut");
            Assert(File.ReadAllBytes(disk).SequenceEqual(before), "disketa beze změny");
        }
        finally { Environment.SetEnvironmentVariable("AFLOPPY_FAKE_SLOW_USB", null); }
    }

    private static void T_Gw_FluxBackupHfeBitrate()
    {
        // gw do .hfe nezapíše bez rychlosti záznamu — program ji zjistí ze stopy 0 (DD 250, HD 500 kbit/s)
        foreach (var (g, rate) in new[] { (DiskGeometry.Dd720, 250), (DiskGeometry.Hd1440, 500) })
        {
            string disk = Path_($"hfe-src-{rate}.scp"), outHfe = Path_($"hfe-out-{rate}.hfe");
            ToFlux(DiskFormatter.CreateBlank(g, FormatStyle.Pc, null, new Random(rate)), AtariFloppy.Core.Drives.Gw.GwFormat.ForGeometry(g), disk);
            if (File.Exists(outHfe)) File.Delete(outHfe);
            FakeGw(disk).ReadFlux(outHfe, 1, 80);
            var h = File.ReadAllBytes(outHfe);
            Eq("HXCPICFE", System.Text.Encoding.ASCII.GetString(h, 0, 8), "HFE hlavička");
            Eq(rate, BitConverter.ToUInt16(h, 12), "rychlost záznamu v HFE");
        }
        // HD disketa naformátovaná jen na 5 sektorů: hustota se bere ze změřené rychlosti, ne z počtu sektorů
        foreach (int kbps in new[] { 500, 250 })
        {
            var g5 = new DiskGeometry(80, 2, 5, 1024);
            var img5 = new DiskImage(g5, Enumerable.Range(0, (int)g5.SizeBytes).Select(i => (byte)(i * 7)).ToArray());
            string d5 = Path_($"five-{kbps}.scp");
            ToFlux(img5, AtariFloppy.Core.Drives.Gw.GwFormat.ForGeometry(g5, null, kbps), d5);
            var gw5 = FakeGw(d5);
            var p5 = gw5.Probe();
            Assert(p5.Format?.DiskDefs?.Contains($"rate = {kbps}") == true, $"rozpoznaná rychlost {kbps}: " + p5.Summary + "\n" + p5.Format?.DiskDefs);
            Assert(gw5.Read(p5.Format!).Image.Data.SequenceEqual(img5.Data), $"data 5 × 1024 B při {kbps}");
        }
        // u formátů v nabídce se odhad hustoty z velikosti stopy musí shodovat s hustotou uvedenou v profilu
        foreach (var pr in FormatProfiles.All.Where(x => x.Density != Density.ED))
            Eq(pr.Density == Density.HD, pr.Geometry.IsHighDensity, "hustota profilu " + pr.Id);
        // Akai 1,6 MB (10 × 1024 B) je HD
        Assert(new DiskGeometry(80, 2, 10, 1024).IsHighDensity && !new DiskGeometry(80, 2, 5, 1024).IsHighDensity && !DiskGeometry.Dd720.IsHighDensity, "hustota podle velikosti stopy");
        Eq("akai.1600", AtariFloppy.Core.Drives.Gw.GwFormat.ForProfile(FormatProfiles.All.First(p => p.Id == "akai-1600"))?.Name, "Akai profil → gw");
    }

    private static void T_Gw_MissingSectorsAndAmiga()
    {
        // disketa s 9 sektory, čtená jako 10sektorová → 10. sektor chybí na každé stopě
        var img9 = DiskFormatter.CreateBlank(DiskGeometry.Dd720, FormatStyle.Atari, null, new Random(8));
        string disk9 = Path_("atari9.hfe");
        ToFlux(img9, AtariFloppy.Core.Drives.Gw.GwFormat.ForGeometry(DiskGeometry.Dd720), disk9);
        var gw = FakeGw(disk9);
        var gmap = new SectorMapModel();
        AtariFloppy.Core.Drives.Gw.GwSession.ReadResult r;
        using (TrackActivity.Attach(gmap)) r = gw.Read(AtariFloppy.Core.Drives.Gw.GwFormat.ForGeometry(new DiskGeometry(80, 2, 10)));
        Eq(160, r.Map.Count(SectorStatus.Bad), "10. sektor chybí na 160 stopách");
        Eq(160, gmap.Count(CellState.Bad), "mapa: chybějící sektory");
        Eq(1440, gmap.Count(CellState.Read), "mapa: přečtené sektory");
        Eq(SectorStatus.Bad, r.Map.Get(33, 1, 9), "konkrétní chybějící sektor");
        Eq(SectorStatus.Ok, r.Map.Get(33, 1, 8), "9. sektor je");

        // Amiga
        var adf = AtariFloppy.Core.Fs.Amiga.AmigaDos.CreateBlank(new DiskGeometry(80, 2, 11), AtariFloppy.Core.Fs.Amiga.AmigaFsType.Ffs, "Hry");
        string diskA = Path_("amiga.scp");
        ToFlux(adf, AtariFloppy.Core.Drives.Gw.GwFormat.Amiga(false), diskA);
        var gwa = FakeGw(diskA);
        var p = gwa.Probe();
        Eq("amiga.amigados", p.Format?.Name, "Amiga rozpoznána: " + p.Summary);
        var ra = gwa.Read(p.Format!);
        Assert(ra.Image.Data.SequenceEqual(adf.Data), "Amiga data");
        Eq(FsKind.Amiga, FileSystemDetector.Detect(ra.Image.Data).Kind, "Amiga FS");

        // Mac: zones with a different number of sectors
        var macFormat = AtariFloppy.Core.Drives.Gw.GwFormat.Mac(twoSided: true);
        var mac = new DiskImage(macFormat.Geometry, Enumerable.Range(0, (int)macFormat.Geometry.SizeBytes).Select(i => (byte)(i / 512 + i)).ToArray());
        string diskMac = Path_("mac800.scp");
        ToFlux(mac, macFormat, diskMac);
        var macRead = FakeGw(diskMac).Read(macFormat);
        Assert(macRead.Image.Data.SequenceEqual(mac.Data), "Mac data");
        Eq(1600, macRead.Map.Count(SectorStatus.Ok), "a healthy Mac disk is complete");

        // chybová hláška bez diskety
        var none = FakeGw(Path_("neexistuje.hfe"));
        try { none.Read(AtariFloppy.Core.Drives.Gw.GwFormat.ForGeometry(DiskGeometry.Dd720)); throw new Exception("prošlo"); }
        catch (OperationException e) { Assert(e.Message.Contains("indexový puls") || e.Message.Contains("index"), e.Message); }
    }

    // ------------------------------------------------------------------ schopnosti mechanik

    private static void T_MediaSupport_IgnoresInsertedDisk()
    {
        // Sony USB-FDU s DD disketou vrací jen 640 KB + 720 KB, s HD jen 1,2 + 1,44 MB.
        var dd = new[] { 14, 5 };
        var hd = new[] { 17, 2 };
        Assert(MediaSupport.Supports720(dd) && MediaSupport.Supports1440(dd), "DD vložená → umí obojí");
        Assert(MediaSupport.Supports720(hd) && MediaSupport.Supports1440(hd), "HD vložená → umí obojí");
        Assert(MediaSupport.Supports1440(new int[0]), "prázdný seznam → předpoklad 3,5\"");
        Assert(!MediaSupport.Supports1440(new[] { 6, 9 }), "5,25\" 360 KB mechanika 1,44 neumí");
    }

    private static void T_Capabilities_PerKind()
    {
        var usb = new DetectedDrive { Kind = DriveKind.Usb, Letter = "A", Supports720 = true, Supports1440 = true };
        usb.ComputeFeatures();
        Eq(Availability.Maybe, usb.Get(Feature.Standard720), "USB 720 bez informací o disketě = neověřeno");
        Eq(Availability.Unsupported, usb.Get(Feature.ExtendedGeometry), "USB 10 sektorů");
        Eq(Availability.Unsupported, usb.Get(Feature.StepRate), "USB step rate");

        var intNo = new DetectedDrive { Kind = DriveKind.Internal, Letter = "A", Supports720 = true, Supports1440 = true };
        intNo.ComputeFeatures();
        Eq(Availability.NeedsDriver, intNo.Get(Feature.StepRate), "interní bez fdrawcmd");
        Eq(Availability.Unsupported, intNo.Get(Feature.FluxProtection), "interní weak bits");

        var intFd = new DetectedDrive { Kind = DriveKind.Internal, Letter = "A", FdrawcmdInstalled = true, Supports720 = true };
        intFd.ComputeFeatures();
        Eq(Availability.Available, intFd.Get(Feature.ExtendedGeometry), "interní s fdrawcmd: 10 sektorů");
        Eq(Availability.Available, intFd.Get(Feature.StepRate), "interní s fdrawcmd: step rate");
        Eq(Availability.Maybe, intFd.Get(Feature.ElevenSectors), "11 sektorů záleží na řadiči");

        var gw = new DetectedDrive { Kind = DriveKind.Greaseweazle, Port = "COM5" };
        gw.ComputeFeatures();
        Assert(gw.Features.Values.All(a => a == Availability.NeedsTool), "GW bez gw.exe");
        gw.GwToolPath = "gw.exe"; gw.ComputeFeatures();
        Eq(Availability.Available, gw.Get(Feature.FluxProtection), "GW s gw.exe umí tok");
        Assert(!gw.CanUseStandardAccess, "GW ne přes Windows API");
    }

    // ------------------------------------------------------------------ překlady

    private static void T_I18n_English()
    {
        try
        {
            Tr.SetLanguage("en");
            Tr.CollectMissing = true;
            Eq("en", Tr.Code, "kód jazyka");
            Assert(Tr.EmbeddedText("en") != null, "en.lang není zabudovaný");
            var ts = FormatProfiles.Find("atari")!;
            Assert(ts.UsedFor.StartsWith("Exactly like"), "profil nepřeložen: " + ts.UsedFor);
            foreach (var p in FormatProfiles.All) { _ = p.System + p.Name + p.UsedFor + p.WhyNotUsb + p.Note; }
            foreach (var f in FormatCatalog.All) { _ = f.System + f.Format + f.UsedFor + f.Note; }
            _ = DiskGeometry.Dd720.ToString();
            var cz = Tr.MissingKeys.Where(k => k.Any(c => "áčďéěíňóřšťúůýž".IndexOf(char.ToLowerInvariant(c)) >= 0)).ToList();
            Assert(cz.Count == 0, "chybí překlad: " + string.Join(" | ", cz));
            Eq("The disk is not ready: ", Tr.T("Disketa není připravená: "), "mezery na kraji");
            Assert(Tr.T("Sinclair QL (1984) s disketovým rozhraním (Trump Card, Miracle, Gold Card). QL5A = 720 KB, QL5B = 1,44 MB.").StartsWith("Sinclair QL (1984) with"), "escapované =");
            Eq("Track 5", Tr.F("Stopa {0}", 5).Replace("Stopa", "Track"), "F formát");
        }
        finally { Tr.CollectMissing = false; Tr.SetLanguage("cs"); }
        Eq("cs", Tr.Code, "zpět na češtinu");
    }

    // ------------------------------------------------------------------ živá mapa diskety

    private static void T_Map_ReadShowsBadSector()
    {
        var src = RandomImage(DiskGeometry.Dd720, 5);
        var dev = new MemoryDevice(src);
        dev.UnreadableSectors.Add(DiskGeometry.Dd720.Lba(10, 1, 4));
        var map = new SectorMapModel();
        using (TrackActivity.Attach(map)) DiskOperations.ReadDisk(dev, SideMode.Double, new OperationResult());
        Eq(CellState.Bad, map.Get(10, 1, 4), "vadný sektor v mapě");
        Eq(1439, map.Count(CellState.Read), "ostatní přečtené");
        Assert(!map.Running && map.HeadTrack == -1, "operace skončila");
        Assert(TrackActivity.Current == null, "pozorovatel odpojený");
    }

    private static void T_Map_WriteFormatVerify()
    {
        var src = RandomImage(DiskGeometry.Dd720, 6);
        var dev = new MemoryDevice();
        dev.SilentlyCorrupt.Add(DiskGeometry.Dd720.Lba(3, 0, 2));
        var map = new SectorMapModel();
        var phases = new List<TrackPhase>();
        var spy = new SpyObserver(map, phases);
        using (TrackActivity.Attach(spy)) DiskOperations.WriteImage(dev, src, format: true, verify: true, new OperationResult());
        Assert(phases.Contains(TrackPhase.Formatting) && phases.Contains(TrackPhase.Writing) && phases.Contains(TrackPhase.Verifying), "fáze");
        Eq(CellState.WriteFailed, map.Get(3, 0, 2), "nesouhlasící sektor");
        Eq(1439, map.Count(CellState.Verified), "ověřené");
    }

    private static void T_Map_SurfaceTestAndFormat()
    {
        var src = RandomImage(DiskGeometry.Dd720, 7);
        var dev = new MemoryDevice(src);
        dev.FlakySectors[DiskGeometry.Dd720.Lba(5, 1, 0)] = 2;
        var map = new SectorMapModel();
        using (TrackActivity.Attach(map)) SurfaceTest.Run(dev, WriteTestMode.None);
        Eq(CellState.Weak, map.Get(5, 1, 0), "slabý sektor");

        var dev2 = new MemoryDevice();
        var map2 = new SectorMapModel();
        using (TrackActivity.Attach(map2)) DiskOperations.Format(dev2, DiskGeometry.Dd720, FormatStyle.Atari, null, quick: false, verify: false, new OperationResult());
        Eq(CellState.Written, map2.Get(0, 0, 0), "boot sektor zapsán");
        Eq(CellState.Formatted, map2.Get(79, 1, 8), "poslední stopa naformátovaná");
    }

    private sealed class SpyObserver : ITrackObserver
    {
        private readonly ITrackObserver _inner; private readonly List<TrackPhase> _phases;
        public SpyObserver(ITrackObserver inner, List<TrackPhase> phases) { _inner = inner; _phases = phases; }
        public void Begin(DiskGeometry g, string title) => _inner.Begin(g, title);
        public void Head(int t, int s, TrackPhase p) { if (!_phases.Contains(p)) _phases.Add(p); _inner.Head(t, s, p); }
        public void Sector(int t, int s, int n, CellState st) => _inner.Sector(t, s, n, st);
        public void Track(int t, int s, CellState st) => _inner.Track(t, s, st);
        public void Reason(int t, int s, int n, string text) => _inner.Reason(t, s, n, text);
        public void End() => _inner.End();
    }

    // ------------------------------------------------------------------ stažení doplňků (místní „GitHub“)

    private static void T_Setup_GreaseweazleDownload()
    {
        string web = Path_("web");
        Directory.CreateDirectory(web);
        // balík jako z GitHubu: greaseweazle-1.23/gw.exe + CAPSImg.dll
        string pkg = Path_("pkg"), inner = Path.Combine(pkg, "greaseweazle-1.23");
        Directory.CreateDirectory(inner);
        File.WriteAllText(Path.Combine(inner, "gw.exe"), "fake gw");
        File.WriteAllText(Path.Combine(inner, "CAPSImg.dll"), "fake dll");
        foreach (var n in new[] { "greaseweazle-1.23-win64.zip", "greaseweazle-1.23-win32.zip" })
            System.IO.Compression.ZipFile.CreateFromDirectory(pkg, Path.Combine(web, n));
        File.WriteAllBytes(Path.Combine(web, "FdInstall.exe"), new byte[] { 0x4D, 0x5A, 1, 2, 3 });

        var srv = new TcpListenerPort();
        int port = srv.Port;
        var py = HttpServer(port, web);
        try
        {
            string baseUrl = $"http://127.0.0.1:{port}/";
            string json = "{\"tag_name\":\"v1.23\",\"name\":\"Greaseweazle Tools v1.23\",\"assets\":[" +
                          "{\"name\":\"greaseweazle-1.23.zip\",\"size\":100,\"browser_download_url\":\"" + baseUrl + "x.zip\"}," +
                          "{\"name\":\"greaseweazle-1.23-win32.zip\",\"size\":200,\"browser_download_url\":\"" + baseUrl + "greaseweazle-1.23-win32.zip\"}," +
                          "{\"name\":\"greaseweazle-1.23-win64.zip\",\"size\":300,\"browser_download_url\":\"" + baseUrl + "greaseweazle-1.23-win64.zip\",\"extra\":{\"a\":1}}]}";
            File.WriteAllText(Path.Combine(web, "latest.json"), json);
            for (int i = 0; i < 50; i++) { try { new System.Net.WebClient().DownloadString(baseUrl + "latest.json"); break; } catch { System.Threading.Thread.Sleep(100); } }

            var r64 = AtariFloppy.Core.App.GreaseweazleSetup.ParseRelease(json, true);
            Eq("greaseweazle-1.23-win64.zip", r64.AssetName, "win64 balík");
            Eq("1.23", r64.Version, "verze");
            Eq("greaseweazle-1.23-win32.zip", AtariFloppy.Core.App.GreaseweazleSetup.ParseRelease(json, false).AssetName, "win32 balík");
            Assert(AtariFloppy.Core.App.GreaseweazleSetup.CompareVersions("1.9", "1.23") < 0, "1.9 < 1.23");
            Assert(AtariFloppy.Core.App.GreaseweazleSetup.CompareVersions("1.23", "1.23") == 0, "rovnost");

            AtariFloppy.Core.App.GreaseweazleSetup.ApiUrl = baseUrl + "latest.json";
            var latest = AtariFloppy.Core.App.GreaseweazleSetup.GetLatest();
            string dir = Path_("install/greaseweazle");
            long seen = 0;
            string gw = AtariFloppy.Core.App.GreaseweazleSetup.Install(latest, (d, t) => seen = d, default, dir);
            Eq(Path.Combine(dir, "gw.exe"), gw, "cesta ke gw.exe");
            Assert(File.Exists(Path.Combine(dir, "CAPSImg.dll")), "CAPSImg.dll vedle gw.exe");
            Eq("1.23", AtariFloppy.Core.App.GreaseweazleSetup.VersionOf(gw), "zapsaná verze");
            Assert(seen > 0, "průběh stahování");
            // druhá instalace nahradí první
            File.WriteAllText(Path.Combine(dir, "stary.txt"), "x");
            AtariFloppy.Core.App.GreaseweazleSetup.Install(latest, null, default, dir);
            Assert(!File.Exists(Path.Combine(dir, "stary.txt")) && File.Exists(gw), "nahrazení");
            Assert(!Directory.Exists(dir + ".new") && !Directory.Exists(dir + ".old"), "úklid");

            AtariFloppy.Core.App.FdrawcmdSetup.DownloadUrl = baseUrl + "FdInstall.exe";
            string fd = AtariFloppy.Core.App.FdrawcmdSetup.Download();
            Eq(5L, new FileInfo(fd).Length, "FdInstall.exe staženo");
            Assert(AtariFloppy.Core.App.FdrawcmdSetup.Signer(fd) == null, "nepodepsaný soubor");

            AtariFloppy.Core.App.GreaseweazleSetup.ApiUrl = baseUrl + "neni.json";
            try { AtariFloppy.Core.App.GreaseweazleSetup.GetLatest(); throw new Exception("prošlo"); }
            catch (OperationException e) { Assert(e.Message.Contains("127.0.0.1"), e.Message); }
        }
        finally { try { py.Kill(); } catch { } }
    }

    private static void T_Setup_SignatureMustBeValid()
    {
        // jen na Windows (WinVerifyTrust); podepsaný soubor = mscorlib.dll z .NET Framework
        // na Linuxu není co ověřovat (to není chybějící nástroj, proto ne Skip — v CI by to bylo selhání)
        if (Environment.OSVersion.Platform != PlatformID.Win32NT) return;
        string signed = typeof(object).Assembly.Location;
        string? who = AtariFloppy.Core.App.FdrawcmdSetup.Signer(signed);
        Assert(who != null && who.Contains("Microsoft"), "platný podpis: " + who);
        // upravená kopie má pořád stejný certifikát, ale podpis už neplatí
        string f = Path.Combine(Path.GetTempPath(), "dtk-podpis-" + Guid.NewGuid().ToString("N") + ".dll");
        try
        {
            var bytes = File.ReadAllBytes(signed);
            bytes[bytes.Length / 3] ^= 0xFF;
            File.WriteAllBytes(f, bytes);
            Assert(AtariFloppy.Core.App.FdrawcmdSetup.Signer(f) == null, "upravený soubor");
        }
        finally { File.Delete(f); }
    }

    private sealed class TcpListenerPort
    {
        public int Port { get; }
        public TcpListenerPort()
        {
            var l = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
            l.Start();
            Port = ((System.Net.IPEndPoint)l.LocalEndpoint).Port;
            l.Stop();
        }
    }

    // ------------------------------------------------------------------ spouštěcí diskety

    private static string DataFile(string name) => Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "..", "..", "data", name));

    private static void T_Fat12Writer_FilesAndFolders()
    {
        var img = DiskFormatter.CreateBlank(DiskGeometry.Dd720, FormatStyle.Hybrid, "ZAPIS", new Random(3));
        var w = new Fat12Writer(img.Data);
        var big = new byte[100_000]; new Random(4).NextBytes(big);
        w.AddFile("VELKY.BIN", big);
        for (int i = 0; i < 40; i++) w.AddFile($"SLOZKA\\PODSLOZ\\SOUBOR{i:D2}.TXT", System.Text.Encoding.ASCII.GetBytes("obsah " + i));
        w.AddFile("dlouhé jméno.textovy", new byte[] { 1, 2, 3 });
        string f = Path_("zapis.img");
        File.WriteAllBytes(f, img.Data);
        string o = Sh("fsck.fat", $"-n \"{f}\"", out int code);
        Eq(0, code, "fsck.fat: " + o);
        var vol = Fat12Volume.TryOpen(img.Data, out _)!;
        var all = vol.ListAll();
        Assert(vol.ReadFile(all.First(e => e.Name == "VELKY.BIN")).SequenceEqual(big), "velký soubor");
        Eq(40, all.Count(e => e.Path.StartsWith("SLOZKA\\PODSLOZ\\SOUBOR")), "40 souborů v podsložce (víc clusterů adresáře)");
        Eq("obsah 39", System.Text.Encoding.ASCII.GetString(vol.ReadFile(all.First(e => e.Name == "SOUBOR39.TXT"))), "obsah");
        Assert(all.Any(e => e.Name == "DLOUHE_J.TEX"), "jméno 8.3: " + string.Join(",", all.Select(e => e.Name)));
        o = Sh("mtype", $"-i \"{f}\" ::/SLOZKA/PODSLOZ/SOUBOR07.TXT", out code);
        Eq("obsah 7", o.Trim(), "mtools čte soubor");
        try { w.AddFile("PLNA.BIN", new byte[800_000]); throw new Exception("prošlo"); }
        catch (OperationException e) { Assert(e.Message.Contains("místa"), e.Message); }
    }

    private static void T_SectorOwners_BootFatRootFileFree()
    {
        var img = DiskFormatter.CreateBlank(DiskGeometry.Dd720, FormatStyle.Pc, "OWNERS", new Random(31));
        var w = new Fat12Writer(img.Data);
        w.AddFile("SUB\\DATA.BIN", Bytes(3000, 5));   // 3000 B = 3 sectors, 2 clusters of 2 sectors
        w.AddFile("HIDDEN.TXT", Bytes(100, 6), null, 0x22);
        var vol = Fat12Volume.TryOpen(img.Data, out _)!;
        var owners = SectorOwnerMap.Build(img);
        Assert(owners.HasFileSystem, "FAT je poznaný");
        var bs = vol.BootSector;
        Eq(SectorKind.Boot, owners.KindOf(0), "boot");
        Eq(SectorKind.Fat, owners.KindOf(bs.ReservedSectors), "FAT");
        Eq(SectorKind.RootDirectory, owners.KindOf(vol.DataStartLba - 1), "kořenový adresář");
        long dataStart = vol.DataStartLba;
        var dataSectors = owners.SectorsOf("SUB\\DATA.BIN");
        Eq(vol.Chain(vol.ListAll().Single(e => e.Name == "DATA.BIN").FirstCluster, 3000).Count * vol.ClusterSize / 512, dataSectors.Count, "sektory souboru");
        Eq(SectorKind.File, owners.KindOf(dataSectors[0]), "soubor");
        Eq("SUB\\DATA.BIN", owners.PathOf(dataSectors[0]), "cesta souboru");
        Eq(SectorKind.Directory, owners.KindOf(owners.SectorsOf("SUB")[0]), "složka");
        long lastCluster = dataStart + (vol.ClusterCount - 1) * (vol.ClusterSize / 512);
        Eq(SectorKind.Free, owners.KindOf(lastCluster), "volné");
        Eq<string?>(null, owners.PathOf(lastCluster), "volné nemá vlastníka");
        Assert(vol.ListAll().Single(e => e.Name == "HIDDEN.TXT").IsHidden, "skrytý soubor");

        // image without a file system: no owners
        var raw = new DiskImage(DiskGeometry.Dd720);
        var rawOwners = SectorOwnerMap.Build(raw);
        Assert(!rawOwners.HasFileSystem && rawOwners.KindOf(100) == SectorKind.Unknown, "bez souborového systému");
    }

    private static void T_SectorOwners_NextSectorFollowsChain()
    {
        var img = DiskFormatter.CreateBlank(DiskGeometry.Dd720, FormatStyle.Pc, "CHAIN", new Random(32));
        var w = new Fat12Writer(img.Data);
        w.AddFile("A.BIN", Bytes(3000, 1));
        w.AddFile("B.BIN", Bytes(3000, 2));
        w.Delete("A.BIN");
        w.AddFile("C.BIN", Bytes(6000, 3));   // reuses the hole of A, then continues after B: a fragmented chain
        var owners = SectorOwnerMap.Build(img);
        var sectors = owners.SectorsOf("C.BIN");
        Eq(12, sectors.Count, "C.BIN má 12 sektorů");
        Assert(sectors.Zip(sectors.Skip(1), (a, b) => b != a + 1).Any(x => x), "řetězec je roztříštěný");
        for (int i = 0; i + 1 < sectors.Count; i++)
        {
            Eq(sectors[i + 1], owners.NextSectorOfFile(sectors[i]), "další sektor souboru " + i);
        }
        Eq(-1L, owners.NextSectorOfFile(sectors[sectors.Count - 1]), "poslední sektor nemá další");
        Eq(-1L, owners.NextSectorOfFile(0), "boot nemá další sektor souboru");
    }

    private static void T_SectorOwners_BadAndCrossLinked()
    {
        var img = DiskFormatter.CreateBlank(DiskGeometry.Dd720, FormatStyle.Pc, "CROSS", new Random(33));
        var w = new Fat12Writer(img.Data);
        w.AddFile("ONE.BIN", Bytes(2000, 1));
        w.AddFile("TWO.BIN", Bytes(2000, 2));
        var vol = Fat12Volume.TryOpen(img.Data, out _)!;
        var all = vol.ListAll();
        int oneFirst = all.Single(e => e.Name == "ONE.BIN").FirstCluster;
        int twoFirst = all.Single(e => e.Name == "TWO.BIN").FirstCluster;
        int fatOffset = vol.BootSector.ReservedSectors * 512;
        // TWO now continues into the second cluster of ONE
        int oneSecond = vol.NextCluster(oneFirst);
        FatTable.Set(img.Data, fatOffset, twoFirst, oneSecond);
        // a lonely cluster far away is marked bad, another is used with no file
        FatTable.Set(img.Data, fatOffset, 300, FatTable.BadCluster);
        FatTable.Set(img.Data, fatOffset, 301, FatTable.EndOfChain);

        var owners = SectorOwnerMap.Build(img);
        long shared = vol.ClusterSectors(oneSecond).First();
        Eq(SectorKind.CrossLinked, owners.KindOf(shared), "cluster dvou souborů");
        Assert(owners.PathOf(shared)!.Contains("ONE.BIN") && owners.PathOf(shared)!.Contains("TWO.BIN"), "oba soubory: " + owners.PathOf(shared));
        Eq(SectorKind.File, owners.KindOf(vol.ClusterSectors(oneFirst).First()), "první cluster ONE je jen jeho");
        Eq(SectorKind.Bad, owners.KindOf(vol.ClusterSectors(300).First()), "vadný cluster");
        Eq(SectorKind.Unclaimed, owners.KindOf(vol.ClusterSectors(301).First()), "využitý cluster bez souboru");
    }

    // ------------------------------------------------------------------ compare, verify against image, wrong format

    /// <summary>A PC image with two files: ONE.BIN (3000 B) and TWO.BIN (2000 B).</summary>
    private static DiskImage ImageWithTwoFiles()
    {
        var img = DiskFormatter.CreateBlank(DiskGeometry.Dd720, FormatStyle.Pc, "COMPARE", new Random(41));
        var writer = new Fat12Writer(img.Data);
        writer.AddFile("ONE.BIN", Bytes(3000, 1));
        writer.AddFile("TWO.BIN", Bytes(2000, 2));
        return img;
    }

    private static void T_Compare_IdenticalImages()
    {
        var a = ImageWithTwoFiles();
        var b = new DiskImage(a.Geometry, (byte[])a.Data.Clone());
        var result = ImageComparison.Compare("a.st", a, null, "b.st", b, null);
        Assert(result.IsIdentical, "shodné obrazy");
        Eq(0, result.Differences.Count, "žádný rozdíl");
        Eq(DiskGeometry.Dd720.TotalSectors, result.ComparedSectors, "porovnané sektory");
        Assert(result.SummaryLines()[0].Contains("shodné"), result.SummaryLines()[0]);
    }

    private static void T_Compare_DifferingFileSectorNamesOwner()
    {
        var a = ImageWithTwoFiles();
        var b = new DiskImage(a.Geometry, (byte[])a.Data.Clone());
        long changed = SectorOwnerMap.Build(a).SectorsOf("TWO.BIN")[1];
        b.Data[changed * 512 + 7] ^= 0x55;
        var result = ImageComparison.Compare("a.st", a, null, "b.st", b, null);
        Assert(!result.IsIdentical, "rozdíl se najde");
        Eq(1, result.Differences.Count, "jeden sektor");
        var difference = result.Differences[0];
        Eq(changed, difference.FirstLba, "LBA");
        Eq(SectorDifferenceKind.Differs, difference.Kind, "jiná data");
        Eq<string?>("TWO.BIN", difference.FirstOwner, "vlastník v A");
        Eq<string?>("TWO.BIN", difference.SecondOwner, "vlastník v B");
        Eq(DiskGeometry.Dd720.Chs(changed).sector + 1, difference.Sector, "číslo sektoru od 1");
        Eq("TWO.BIN", string.Join(",", result.AffectedFiles), "dotčené soubory");
    }

    private static void T_Compare_DifferentGeometriesUsesCommonRange()
    {
        var a = RandomImage(DiskGeometry.Dd720, 42);
        var b = new DiskImage(DiskGeometry.Ss360);
        for (int track = 0; track < 80; track++)
        {
            Buffer.BlockCopy(a.Data, (int)a.Geometry.Offset(track, 0), b.Data, (int)b.Geometry.Offset(track, 0), 9 * 512);
        }
        var same = ImageComparison.Compare("a.st", a, null, "b.st", b, null);
        Assert(same.GeometriesDiffer && !same.IsIdentical, "formáty se liší");
        Eq(0, same.Differences.Count, "společná část je shodná");
        Eq("80x1x9", same.CommonRange!.Short, "společný rozsah");
        Eq(DiskGeometry.Ss360.TotalSectors, same.ComparedSectors, "porovnané sektory");

        b.Data[b.Geometry.Offset(5, 0, 3) + 10] ^= 0xFF;
        var differs = ImageComparison.Compare("a.st", a, null, "b.st", b, null);
        Eq(1, differs.Differences.Count, "jeden rozdíl");
        var difference = differs.Differences[0];
        Eq((5, 0, 4), (difference.Track, difference.Side, difference.Sector), "stopa, strana, sektor");
        Eq(a.Geometry.Lba(5, 0, 3), difference.FirstLba, "LBA v A");
        Eq(b.Geometry.Lba(5, 0, 3), difference.SecondLba, "LBA v B");
        Assert(difference.FirstLba != difference.SecondLba, "LBA se v obou geometriích liší");
    }

    private static void T_Compare_ImdUnavailableSectorsAreNotDifferences()
    {
        var a = RandomImage(DiskGeometry.Dd720, 43);
        string path = Path.Combine(Path.GetTempPath(), "dtk-compare-" + Guid.NewGuid().ToString("N") + ".imd");
        try
        {
            ImageFile.Save(a, path, new HashSet<long> { 5, 100 });
            var loaded = ImageFile.Load(path);
            var plain = new LoadedImage { Kind = ImageKind.St, Image = a };
            var result = ImageComparison.Compare("a.st", plain, "b.imd", loaded);
            Eq(2, result.Differences.Count, "dva nedostupné sektory");
            Assert(result.Differences.All(d => d.Kind == SectorDifferenceKind.MissingInSecond), "chybí v druhém");
            Eq("5,100", string.Join(",", result.Differences.Select(d => d.FirstLba)), "které sektory");
            Assert(result.KindText(SectorDifferenceKind.MissingInSecond).Contains("b.imd"), result.KindText(SectorDifferenceKind.MissingInSecond));
            // the other way round the first side is the one without data
            var reverse = ImageComparison.Compare("b.imd", loaded, "a.st", plain);
            Assert(reverse.Differences.All(d => d.Kind == SectorDifferenceKind.MissingInFirst), "chybí v prvním");
            // two images that both lack the same sectors are identical
            var same = ImageComparison.Compare("b.imd", loaded, "c.imd", ImageFile.Load(path));
            Eq(0, same.Differences.Count, "chybí v obou = shoda");
        }
        finally { File.Delete(path); }
    }

    private static void T_Verify_ClassifiesSectorsAndLeavesDiskUntouched()
    {
        var image = RandomImage(DiskGeometry.Dd720, 44);
        var dev = new MemoryDevice(image);
        long noDataInImage = DiskGeometry.Dd720.Lba(3, 0, 1);
        long unreadable = DiskGeometry.Dd720.Lba(10, 1, 4);
        long differs = DiskGeometry.Dd720.Lba(20, 0, 2);
        dev.UnreadableSectors.Add(unreadable);
        dev.Disk[differs * 512 + 3] ^= 0xFF;
        var before = (byte[])dev.Disk.Clone();

        var result = DiskOperations.VerifyAgainstImage(dev, image, new HashSet<long> { noDataInImage }, "hra.imd");
        Assert(result.SecondIsDisk, "druhá strana je disketa");
        Eq(3, result.Differences.Count, "tři sektory");
        Eq(SectorDifferenceKind.MissingInFirst, result.Differences.Single(d => d.FirstLba == noDataInImage).Kind, "obraz nemá data");
        Eq(SectorDifferenceKind.MissingInSecond, result.Differences.Single(d => d.FirstLba == unreadable).Kind, "disketa nejde přečíst");
        Eq(SectorDifferenceKind.Differs, result.Differences.Single(d => d.FirstLba == differs).Kind, "jiná data");
        Assert(dev.Disk.SequenceEqual(before), "disketa se nezměnila");
        Assert(!dev.Locked, "bez výhradního zámku");

        var clean = DiskOperations.VerifyAgainstImage(new MemoryDevice(image), image, null, "hra.st");
        Assert(clean.IsIdentical, "shodná disketa");
    }

    private static void T_FormatMismatch_TenSectorBootSectorReadAsNine()
    {
        var ten = DiskFormatter.CreateBlank(new DiskGeometry(80, 2, 10), FormatStyle.Atari, null, new Random(1));
        var bootSector = new BootSector(ten.Data);
        var warning = FormatMismatch.Check(bootSector, DiskGeometry.Dd720);
        Assert(warning != null && warning.Contains("10 sektorů") && warning.Contains("800 KB") && warning.Contains("ztratila"), warning ?? "bez varování");
        Eq<string?>(null, FormatMismatch.Check(bootSector, new DiskGeometry(80, 2, 10)), "správný formát bez varování");

        var doubleSided = DiskFormatter.CreateBlank(DiskGeometry.Dd720, FormatStyle.Atari, null, new Random(2));
        var singleSidedRead = FormatMismatch.Check(new BootSector(doubleSided.Data), DiskGeometry.Ss360);
        Assert(singleSidedRead != null && singleSidedRead.Contains("dvě strany"), singleSidedRead ?? "bez varování");

        var extra = DiskFormatter.CreateBlank(new DiskGeometry(82, 2, 9), FormatStyle.Atari, null, new Random(3));
        var extraTracks = FormatMismatch.Check(new BootSector(extra.Data), DiskGeometry.Dd720);
        Assert(extraTracks != null && extraTracks.Contains("82 stop"), extraTracks ?? "bez varování");

        Eq<string?>(null, FormatMismatch.Check(new BootSector(new byte[512]), DiskGeometry.Dd720), "boot sektor bez BPB nic netvrdí");
    }

    private static void T_ImageSearch_TextHexAndStrings()
    {
        var img = new DiskImage(DiskGeometry.Dd720);
        var text = System.Text.Encoding.ASCII.GetBytes("Hello Disk");
        // the text starts 4 bytes before the end of sector 5, so it spans a sector boundary
        long at = 6 * 512 - 4;
        Buffer.BlockCopy(text, 0, img.Data, (int)at, text.Length);
        img.Data[100] = 0x4E; img.Data[101] = 0x71; img.Data[102] = 0x4E; img.Data[103] = 0x75;

        Eq(at, ImageSearch.Find(img.Data, ImageSearch.TextPattern("hello DISK")!, 0, ignoreCase: true), "text bez ohledu na velikost písmen");
        Eq(-1L, ImageSearch.Find(img.Data, ImageSearch.TextPattern("hello DISK")!, 0, ignoreCase: false), "přesná velikost písmen");
        Eq(-1L, ImageSearch.Find(img.Data, ImageSearch.TextPattern("Hello")!, at + 1, ignoreCase: true), "po posledním výskytu nic");
        Eq(100L, ImageSearch.Find(img.Data, ImageSearch.HexPattern("4E 71 4e75")!, 0, ignoreCase: false), "hex bajty");
        Eq(102L, ImageSearch.Find(img.Data, ImageSearch.HexPattern("0x4E,0x75")!, 101, ignoreCase: false), "hex od pozice");
        Assert(ImageSearch.HexPattern("4E 7") == null && ImageSearch.HexPattern("ZZ") == null && ImageSearch.HexPattern("") == null, "špatný hex");
        Assert(ImageSearch.TextPattern("") == null && ImageSearch.TextPattern("č") == null, "špatný text");

        var strings = ImageSearch.ReadableStrings(img.Data, 6);
        Eq(1, strings.Count, "jediný řetězec");
        Eq("Hello Disk", strings[0].Text, "text řetězce");
        Eq(at, strings[0].Offset, "pozice řetězce");
        Eq(0, ImageSearch.ReadableStrings(new byte[] { 65, 66, 67, 0, 68, 69, 70, 71 }, 6).Count, "krátké řetězce se nehlásí");
    }

    private static void T_Boot_FreeDos()
    {
        Environment.SetEnvironmentVariable("AFLOPPY_FREEDOS", Path_("fdcache"));
        Directory.CreateDirectory(Path_("fdcache"));
        File.Copy(DataFile("KERNEL.SYS"), Path_("fdcache/KERNEL.SYS"), true);
        File.Copy(DataFile("COMMAND.COM"), Path_("fdcache/COMMAND.COM"), true);
        try
        {
            foreach (var g in new[] { DiskGeometry.Hd1440, DiskGeometry.Dd720 })
            {
                var img = AtariFloppy.Core.Boot.BootDisks.Build(new AtariFloppy.Core.Boot.BootOptions { System = AtariFloppy.Core.Boot.BootSystem.FreeDos, Geometry = g, FreeDosTools = false });
                Eq(g, img.Geometry, "geometrie");
                Assert(img.Data[0] == 0xEB && img.Data[510] == 0x55 && img.Data[511] == 0xAA, "zaváděcí sektor");
                var boot = AtariFloppy.Core.Boot.BootDisks.FreeDosBootSector;
                Assert(img.Data.Skip(0x3E).Take(512 - 0x3E).SequenceEqual(boot.Skip(0x3E).Take(512 - 0x3E)), "kód zavaděče FreeDOS");
                Assert(FileSystemDetector.Detect(img.Data).Details!.Contains("FreeDOS"), "rozpoznáno jako FreeDOS");
                string f = Path_($"freedos{g.Short}.img");
                File.WriteAllBytes(f, img.Data);
                Eq(0, RunCode("fsck.fat", $"-n \"{f}\""), "fsck.fat");
                var vol = Fat12Volume.TryOpen(img.Data, out _)!;
                var kernel = vol.ListAll().First(e => e.Name == "KERNEL.SYS");
                Assert(vol.ReadFile(kernel).SequenceEqual(File.ReadAllBytes(DataFile("KERNEL.SYS"))), "KERNEL.SYS");
                Assert(kernel.IsSystem && kernel.IsHidden, "atributy KERNEL.SYS");
            }
        }
        finally { Environment.SetEnvironmentVariable("AFLOPPY_FREEDOS", null); }
    }

    private static int RunCode(string exe, string args) { Sh(exe, args, out int c); return c; }

    private static void T_Boot_FreeDosDownloadAndPick()
    {
        // balíky jako v repozitáři FreeDOS 1.3: kernel.zip (BIN/KERNL86.SYS, BIN/KERNL386.SYS), freecom.zip (BIN/COMMAND.COM)
        string web = Path_("fdweb");
        Directory.CreateDirectory(web);
        using (var z = System.IO.Compression.ZipFile.Open(Path.Combine(web, "kernel.zip"), System.IO.Compression.ZipArchiveMode.Create))
        {
            void Add(string name, byte[] data) { using var s = z.CreateEntry(name).Open(); s.Write(data, 0, data.Length); }
            Add("APPINFO/KERNEL.LSM", new byte[10]);
            Add("BIN/KERNL386.SYS", new byte[] { 3, 8, 6 });
            Add("BIN/KERNL86.SYS", File.ReadAllBytes(DataFile("KERNEL.SYS")));
            Add("SOURCE/KERNEL/BIN/KERNEL.SYS", new byte[] { 9 });
        }
        using (var z = System.IO.Compression.ZipFile.Open(Path.Combine(web, "freecom.zip"), System.IO.Compression.ZipArchiveMode.Create))
        {
            using (var s = z.CreateEntry("BIN/COMMAND.COM").Open()) { var d = File.ReadAllBytes(DataFile("COMMAND.COM")); s.Write(d, 0, d.Length); }
            using (var s = z.CreateEntry("SOURCE/FREECOM/COMMAND.COM").Open()) s.WriteByte(1);
        }
        // nástroje: format.zip a edit.zip existují, ostatní na „serveru“ chybí (disketa vznikne i tak)
        foreach (var (pkg, file) in new[] { ("format", "FORMAT.EXE"), ("edit", "EDIT.EXE") })
            using (var z = System.IO.Compression.ZipFile.Open(Path.Combine(web, pkg + ".zip"), System.IO.Compression.ZipArchiveMode.Create))
            {
                using (var s = z.CreateEntry("BIN/" + file).Open()) { var d = new byte[30000]; d[0] = (byte)'M'; d[1] = (byte)'Z'; s.Write(d, 0, d.Length); }
                using (var s = z.CreateEntry("SOURCE/" + file).Open()) s.WriteByte(1);
            }
        int port = new TcpListenerPort().Port;
        var py = HttpServer(port, web);
        var oldK = AtariFloppy.Core.Boot.FreeDosFiles.KernelUrls;
        var oldC = AtariFloppy.Core.Boot.FreeDosFiles.FreecomUrls;
        try
        {
            string b = $"http://127.0.0.1:{port}/";
            for (int i = 0; i < 50; i++) { try { new System.Net.WebClient().DownloadString(b); break; } catch { System.Threading.Thread.Sleep(100); } }
            AtariFloppy.Core.Boot.FreeDosFiles.KernelUrls = new[] { b + "neni.zip", b + "kernel.zip" };   // první adresa selže → záložní
            AtariFloppy.Core.Boot.FreeDosFiles.FreecomUrls = new[] { b + "freecom.zip" };
            Environment.SetEnvironmentVariable("AFLOPPY_FREEDOS", Path_("fddl"));
            Assert(!AtariFloppy.Core.Boot.FreeDosFiles.Cached, "prázdná cache");
            var (k, c, v) = AtariFloppy.Core.Boot.FreeDosFiles.Get(null, default);
            Assert(k.SequenceEqual(File.ReadAllBytes(DataFile("KERNEL.SYS"))), "vybrán KERNL86.SYS");
            Assert(c.SequenceEqual(File.ReadAllBytes(DataFile("COMMAND.COM"))), "vybrán BIN/COMMAND.COM");
            Eq("1.3", v, "verze");
            Assert(AtariFloppy.Core.Boot.FreeDosFiles.Cached && !File.Exists(Path_("fddl/kernel.zip")), "cache a úklid");

            AtariFloppy.Core.Boot.FreeDosFiles.BaseUrl = b;
            var tools = AtariFloppy.Core.Boot.FreeDosFiles.GetTools(null, default);
            Assert(tools.ContainsKey("FORMAT.EXE") && tools.ContainsKey("EDIT.EXE") && !tools.ContainsKey("SYS.COM") && tools.Count == 2, "nástroje: " + string.Join(",", tools.Keys));
            var img = AtariFloppy.Core.Boot.BootDisks.Build(new AtariFloppy.Core.Boot.BootOptions { System = AtariFloppy.Core.Boot.BootSystem.FreeDos, Geometry = DiskGeometry.Hd1440 });
            var files = Fat12Volume.TryOpen(img.Data, out _)!.ListAll();
            Assert(files.Any(f => f.Name == "FORMAT.EXE") && files.Any(f => f.Name == "EDIT.EXE"), "nástroje na disketě");
            string autoexec = System.Text.Encoding.ASCII.GetString(Fat12Volume.TryOpen(img.Data, out _)!.ReadFile(files.First(f => f.Name == "AUTOEXEC.BAT")));
            Assert(autoexec.Contains("EDIT") && autoexec.Contains("FORMAT"), autoexec);
            string fimg = Path_("fd-tools.img");
            File.WriteAllBytes(fimg, img.Data);
            Eq(0, RunCode("fsck.fat", $"-n \"{fimg}\""), "fsck.fat s nástroji");
        }
        finally
        {
            AtariFloppy.Core.Boot.FreeDosFiles.KernelUrls = oldK;
            AtariFloppy.Core.Boot.FreeDosFiles.BaseUrl = "https://www.ibiblio.org/pub/micro/pc-stuff/freedos/files/repositories/1.3/base/";
            AtariFloppy.Core.Boot.FreeDosFiles.FreecomUrls = oldC;
            Environment.SetEnvironmentVariable("AFLOPPY_FREEDOS", null);
            try { py.Kill(); } catch { }
        }
    }

    private static void T_Boot_MsDosFromDiskcopyDll()
    {
        foreach (var dll in new[] { "diskcopy-x86_64.dll", "diskcopy-i686.dll" })
        {
            var pe = File.ReadAllBytes(DataFile(dll));
            var res = AtariFloppy.Core.Boot.PeResources.Find(pe, "BINFILE", 1);
            Assert(res != null && res.Length == 300000, dll + ": prostředek BINFILE #1");
            Assert(AtariFloppy.Core.Boot.PeResources.Find(pe, "BINFILE", 2)!.Length == 3, "prostředek #2");
            Assert(AtariFloppy.Core.Boot.PeResources.Find(pe, "RCDATA", 1) == null, "jiný typ není");
            Assert(AtariFloppy.Core.Boot.PeResources.Find(pe, "BINFILE", 7) == null, "jiné číslo není");
            Environment.SetEnvironmentVariable("AFLOPPY_DISKCOPY", DataFile(dll));
            try
            {
                var img = AtariFloppy.Core.Boot.WindowsMsDos.Load();
                Eq(DiskGeometry.Hd1440, img.Geometry, "1,44 MB");
                Assert(Fat12Volume.TryOpen(img.Data, out _)!.ListAll().Any(e => e.Name == "IO.SYS"), "IO.SYS");
                Assert(AtariFloppy.Core.Boot.WindowsMsDos.IsAvailable(out _), "k dispozici");
            }
            finally { Environment.SetEnvironmentVariable("AFLOPPY_DISKCOPY", null); }
        }
        Assert(AtariFloppy.Core.Boot.PeResources.Find(new byte[100], "BINFILE", 1) == null, "nesmysl");
        Assert(!AtariFloppy.Core.Boot.WindowsMsDos.IsAvailable(out string why) && why.Length > 0, "na Linuxu diskcopy.dll není");
    }

    private static void T_Boot_AmigaInstall()
    {
        foreach (var (sys, ofs) in new[] { (AtariFloppy.Core.Boot.BootSystem.AmigaFfs, false), (AtariFloppy.Core.Boot.BootSystem.AmigaOfs, true) })
        {
            var img = AtariFloppy.Core.Boot.BootDisks.Build(new AtariFloppy.Core.Boot.BootOptions { System = sys, Label = "Boot" });
            Assert(AtariFloppy.Core.Fs.Amiga.AmigaDos.IsBootable(img.Data), "spustitelná");
            Assert(FileSystemDetector.Detect(img.Data).Details!.Contains("spustitelná"), "detektor");
            string f = Path_($"boot{(ofs ? "ofs" : "ffs")}.adf");
            File.WriteAllBytes(f, img.Data);
            string o = Sh("xdftool", $"\"{f}\" boot show", out _);
            Assert(o.Contains("valid") && !o.Contains("invalid") && !o.ToLowerInvariant().Contains("bad") , "xdftool: " + o);
            o = Sh("xdftool", $"\"{f}\" info", out int code);
            Eq(0, code, "xdftool info: " + o);
            Assert(AtariFloppy.Core.Fs.Amiga.AmigaDos.TryOpen(img.Data) != null, "souborový systém zůstal");
        }
        Assert(!AtariFloppy.Core.Fs.Amiga.AmigaDos.IsBootable(AtariFloppy.Core.Fs.Amiga.AmigaDos.CreateBlank(new DiskGeometry(80, 2, 11), AtariFloppy.Core.Fs.Amiga.AmigaFsType.Ffs, "x").Data), "prázdná není spustitelná");
    }

    private static void T_Boot_AtariAuto()
    {
        var prg = new byte[200];
        prg[0] = 0x60; prg[1] = 0x1A; prg[5] = 100;    // hlavička GEMDOS programu, 100 B kódu
        var img = AtariFloppy.Core.Boot.BootDisks.Build(new AtariFloppy.Core.Boot.BootOptions
        { System = AtariFloppy.Core.Boot.BootSystem.AtariAuto, Geometry = DiskGeometry.Dd720, AtariProgram = prg, AtariProgramName = "hra.prg" });
        string f = Path_("auto.st");
        File.WriteAllBytes(f, img.Data);
        string md = Sh("mdir", $"-i \"{f}\" ::/AUTO", out _);   // Atari boot sektor nemá rozšířený BPB — fsck.fat hlásí jen jmenovku
        Assert(md.Contains("HRA      PRG") || md.Contains("HRA  PRG") || md.Contains("HRA PRG"), "mtools: " + md);
        var e = Fat12Volume.TryOpen(img.Data, out _)!.ListAll();
        Assert(e.Any(x => x.Path == "AUTO" && x.IsDirectory) && e.Any(x => x.Path == "AUTO\\HRA.PRG" && x.Size == 200), "AUTO\\HRA.PRG");
        Eq(FsKind.FatAtari, FileSystemDetector.Detect(img.Data).Kind, "Atari disketa");
        try
        {
            AtariFloppy.Core.Boot.BootDisks.Build(new AtariFloppy.Core.Boot.BootOptions
            { System = AtariFloppy.Core.Boot.BootSystem.AtariAuto, Geometry = DiskGeometry.Dd720, AtariProgram = new byte[100], AtariProgramName = "x.prg" });
            throw new Exception("prošlo");
        }
        catch (OperationException ex) { Assert(ex.Message.Contains("601A"), ex.Message); }
    }

    // ------------------------------------------------------------------ USB a 720 KB

    private static DetectedDrive UsbDrive(MediaState state, DiskGeometry? fmt, bool reports720, params string[] media)
    {
        var d = new DetectedDrive
        {
            Kind = DriveKind.Usb, Letter = "A", Name = "test", Supports720 = true, Supports1440 = true,
            Reports720 = reports720, MediaTypes = media.ToList(),
        };
        d.MediaState = state;
        d.FormattedAs = fmt;
        d.Media = state == MediaState.NoDisk ? InsertedMedia.None : reports720 ? InsertedMedia.DD : InsertedMedia.Unknown;
        d.ComputeFeatures();
        return d;
    }

    private static void T_Usb720_Detection()
    {
        var read = UsbDrive(MediaState.Ready, DiskGeometry.Dd720, false, "3,5\" 1,44 MB");
        Eq(Availability.Available, read.Get(Feature.Standard720), "přečtená DD disketa");
        var offered = UsbDrive(MediaState.Unrecognized, null, true, "3,5\" 720 KB");
        Eq(Availability.Available, offered.Get(Feature.Standard720), "nabízí 720 KB");
        var none = UsbDrive(MediaState.NoDisk, null, false);
        Eq(Availability.Maybe, none.Get(Feature.Standard720), "bez diskety");
        Assert(!none.Likely720Missing, "bez diskety nesmí hlásit „nejspíš ne“");
        var bad = UsbDrive(MediaState.Unrecognized, null, false, "3,5\" 1,44 MB");
        Eq(Availability.Maybe, bad.Get(Feature.Standard720), "nečitelná disketa bez 720 KB");
        Assert(bad.Likely720Missing && bad.Note720!.Contains("nejspíš ne"), bad.Note720 ?? "");

        // formát Atari zůstane povolený, jen s varováním; „neověřeno“ bez varování
        var atari = FormatProfiles.Find("atari")!;
        var v = FormatProfiles.Evaluate(atari, bad, InsertedMedia.Unknown);
        Assert(v.Status == ProfileStatus.Ready && v.Reason.Contains("nejspíš neumí"), v.Status + " " + v.Reason);
        v = FormatProfiles.Evaluate(atari, UsbDrive(MediaState.Ready, DiskGeometry.Hd1440, false, "3,5\" 1,44 MB"), InsertedMedia.DD);
        Assert(v.Status == ProfileStatus.Ready && !v.Reason.Contains("nejspíš"), v.Status + " " + v.Reason);
    }

    // ------------------------------------------------------------------ opravný formát (posun sektorů)

    private static (FakeFdc fdc, OperationResult result) RepairFormat(DiskGeometry g, bool shift, params (int cyl, int head, int from, int to)[] defects)
    {
        var fdc = FakeFdc.WithImage(DiskFormatter.CreateBlank(g, FormatStyle.Atari),
                                    g.IsHighDensity ? AtariFloppy.Core.Drives.Fdraw.DataRate.R500K : AtariFloppy.Core.Drives.Fdraw.DataRate.R250K);
        foreach (var d in defects) fdc.Defects[(d.cyl, d.head)] = (d.from, d.to);
        var dev = new AtariFloppy.Core.Drives.Fdraw.FdrawDevice(fdc, "A: (fdraw)");
        var result = new OperationResult();
        DiskOperations.Format(dev, g, FormatStyle.Atari, null, quick: false, verify: true, result, shiftSectors: shift);
        return (fdc, result);
    }

    private static void T_RepairFormat_ShiftsAroundDefect()
    {
        var g = DiskGeometry.Dd720;
        // bez opravného formátu: vada zasáhne sektory → označí se ve FAT
        var (_, plain) = RepairFormat(g, false, (10, 0, 2000, 2200));
        Assert(plain.BadSectors.Count > 0, "bez posunu má být vadný sektor");

        // s opravným formátem: sektor navíc padne na vadu, disketa je bez chyb
        var (fdc, r) = RepairFormat(g, true, (10, 0, 2000, 2200), (0, 0, 2600, 2900));
        Eq(0, r.BadSectors.Count, "vadné sektory po opravném formátu");
        Assert(r.Notes.Any(n => n.Contains("Stopa 10, strana 0")), string.Join(" | ", r.Notes));
        Assert(r.Warnings.Any(w => w.Contains("experimentální")), "chybí varování");
        var t10 = fdc.Tracks[(10, 0)];
        Eq(10, t10.Count, "sektorů na opravené stopě");
        Assert(t10.Any(x => x.Id.Sector == AtariFloppy.Core.Drives.Fdraw.FdrawDevice.SpareSectorId && x.Damaged), "sektor navíc má ležet na vadě");
        Assert(t10.Where(x => x.Id.Sector != AtariFloppy.Core.Drives.Fdraw.FdrawDevice.SpareSectorId).All(x => !x.Damaged), "skutečné sektory mimo vadu");

        // stopa 0 se sektorem navíc: disketa se dál rozpozná jako 720 KB a dá se přečíst celá
        var dev = new AtariFloppy.Core.Drives.Fdraw.FdrawDevice(fdc, "A:");
        Eq(9, dev.MediaGeometry!.SectorsPerTrack, "rozpoznaná geometrie");
        var read = new OperationResult();
        var img = DiskOperations.ReadDisk(dev, SideMode.Auto, read);
        Eq(0, read.BadSectors.Count, "čtení opravené diskety");
        Eq(737280, img.Data.Length, "velikost obrazu");
    }

    private static void T_RepairFormat_FallsBackWhenDefectTooBig()
    {
        // vada přes víc než jeden sektor: posun nepomůže → běžný formát a označení ve FAT
        var (fdc, r) = RepairFormat(DiskGeometry.Dd720, true, (20, 1, 1000, 3500));
        Assert(r.BadSectors.Count > 0, "vadné sektory mají zůstat");
        Eq(9, fdc.Tracks[(20, 1)].Count, "stopa vrácená do běžného formátu");
        Assert(r.Warnings.Any(w => w.Contains("označil jsem")), string.Join(" | ", r.Warnings));

        // 10 sektorů (Atari 800 KB): na stopě není místo → poznámka a běžný formát
        var g10 = new DiskGeometry(80, 2, 10, 512);
        var (_, r10) = RepairFormat(g10, true);
        Assert(r10.Notes.Any(n => n.Contains("není místo")), string.Join(" | ", r10.Notes));
    }

    private static void T_RepairFormat_HighDensity()
    {
        var (_, r) = RepairFormat(DiskGeometry.Hd1440, true, (40, 1, 5150, 5400));
        Eq(0, r.BadSectors.Count, "HD: vadné sektory po opravném formátu");
    }

    // ------------------------------------------------------------------ hromadná záloha

    private static void T_BatchBackup_Naming()
    {
        string dir = Path.Combine(_tmp, "batch");
        Directory.CreateDirectory(dir);
        string P(string n) => Path.Combine(dir, n);
        Eq(P("hra-001.st"), AtariFloppy.Core.App.Backups.FirstBatchPath(P("hra.st")), "bez čísla → -001");
        Eq(P("disk07.msa"), AtariFloppy.Core.App.Backups.FirstBatchPath(P("disk07.msa")), "číslo zůstane");
        Eq(P("hra-002.st"), AtariFloppy.Core.App.Backups.NextBatchPath(P("hra-001.st")), "další");
        Eq(P("disk10.msa"), AtariFloppy.Core.App.Backups.NextBatchPath(P("disk09.msa")), "přetečení šířky");
        File.WriteAllText(P("hra-001.st"), "x");
        File.WriteAllText(P("hra-002.st"), "x");
        Eq(P("hra-003.st"), AtariFloppy.Core.App.Backups.FirstBatchPath(P("hra.st")), "existující se přeskočí");
        Eq(P("hra-003.st"), AtariFloppy.Core.App.Backups.NextBatchPath(P("hra-001.st")), "další volný");
    }

    // ------------------------------------------------------------------ záznam o záloze a neúplné zálohy

    private static void T_Backup_RecordAndIncomplete()
    {
        string dir = Path.Combine(_tmp, "record");
        Directory.CreateDirectory(dir);
        void Save(string p) => File.WriteAllText(p, "abc");

        string path = Path.Combine(dir, "disk.st");
        var rec = new AtariFloppy.Core.App.BackupRecord { Drive = "A: — test", Method = "sim", Format = "720 KB" };
        var s = AtariFloppy.Core.App.Backups.Finish(path, rec, Save);
        Eq(path, s.Path, "úplná záloha zůstane pod zvoleným názvem");
        Eq("900150983cd24fb0d6963f7d28e17f72", s.Sums.Md5, "MD5 souboru");
        Eq("a9993e364706816aba3e25717850c26c9cd0d89d", s.Sums.Sha1, "SHA-1 souboru");
        Eq("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad", s.Sums.Sha256, "SHA-256 souboru");
        Eq(path + ".log.txt", s.LogPath, "záznam leží vedle obrazu");
        string log = File.ReadAllText(s.LogPath!);
        Assert(log.Contains("disk.st") && log.Contains("A: — test") && log.Contains(s.Sums.Md5) && log.Contains(s.Sums.Sha256),
               "záznam obsahuje název obrazu, mechaniku a součty:\n" + log);

        var bad = new AtariFloppy.Core.App.BackupRecord { Drive = "A:", Method = "sim", Format = "720 KB" };
        bad.Missing.Add("stopa 3, strana 0, sektor 4: CRC");
        string game = Path.Combine(dir, "game.st");
        string tag = AtariFloppy.Core.App.Backups.IncompleteTag;
        var s2 = AtariFloppy.Core.App.Backups.Finish(game, bad, Save);
        Assert(!File.Exists(game), "neúplná záloha nesmí vzniknout pod běžným názvem");
        Eq(Path.Combine(dir, $"game ({tag}).st"), s2.Path, "neúplná záloha má v názvu značku");
        Assert(File.ReadAllText(s2.LogPath!).Contains("stopa 3, strana 0, sektor 4"), "záznam vypíše nepřečtené sektory");
        var s3 = AtariFloppy.Core.App.Backups.Finish(game, bad, Save);
        Eq(Path.Combine(dir, $"game ({tag} 2).st"), s3.Path, "druhá neúplná záloha nepřepíše první");

        // the automatic backup before a write test or a repair follows the same rule
        var image = DiskFormatter.CreateBlank(DiskGeometry.Dd720, FormatStyle.Atari);
        Assert(!AtariFloppy.Core.App.Backups.Save(image, "T1", new HashSet<long>(), dir).Contains(tag), "complete backup: normal name");
        Assert(AtariFloppy.Core.App.Backups.Save(image, "T2", new HashSet<long> { 7 }, dir).Contains($"({tag})"), "unread sector: marked name");
    }

    private static void MakeZip(string path, params (string name, byte[] data)[] entries)
    {
        if (File.Exists(path)) File.Delete(path);
        using var z = System.IO.Compression.ZipFile.Open(path, System.IO.Compression.ZipArchiveMode.Create);
        foreach (var (name, data) in entries)
        {
            using var s = z.CreateEntry(name).Open();
            s.Write(data, 0, data.Length);
        }
    }

    private static void T_Zip_ListAndExtract()
    {
        string dir = Path.Combine(_tmp, "zip");
        Directory.CreateDirectory(dir);
        var st = DiskFormatter.CreateBlank(DiskGeometry.Dd720, FormatStyle.Atari, "ZIP", new Random(3)).Data;
        string zip = Path.Combine(dir, "game.zip");
        MakeZip(zip, ("Game/disk1.st", st), ("Game/Disk2.MSA", new byte[] { 1, 2, 3 }), ("readme.txt", new byte[10]),
                ("__MACOSX/Game/._disk1.st", new byte[5]), ("Game/", new byte[0]), ("../../evil.st", new byte[] { 9 }));

        var names = ZipImages.List(zip);
        Eq("../../evil.st|Game/disk1.st|Game/Disk2.MSA", string.Join("|", names), "obrazy v archivu (bez textu, složek a smetí z macOS)");

        string file = ZipImages.Extract(zip, "Game/disk1.st");
        Eq("disk1.st", Path.GetFileName(file), "rozbalený obraz má původní název");
        Assert(file.StartsWith(ZipImages.TempRoot), "rozbaluje se do dočasné složky");
        Assert(File.ReadAllBytes(file).SequenceEqual(st), "obsah rozbaleného obrazu");
        Eq(DiskGeometry.Dd720, ImageFile.Load(file).Image?.Geometry, "rozbalený obraz jde otevřít");

        string evil = ZipImages.Extract(zip, "../../evil.st");
        Assert(Path.GetDirectoryName(Path.GetDirectoryName(evil)) == ZipImages.TempRoot, "„..\\“ v archivu nesmí vést ven z dočasné složky: " + evil);

        string big = Path.Combine(dir, "big.zip");
        MakeZip(big, ("huge.img", new byte[ZipImages.MaxEntryBytes + 512]));
        bool refused = false;
        try { ZipImages.Extract(big, "huge.img"); } catch (OperationException) { refused = true; }
        Assert(refused, "příliš velkou položku nerozbalí");

        string notZip = Path.Combine(dir, "fake.zip");
        File.WriteAllText(notZip, "tohle není zip");
        refused = false;
        try { ZipImages.List(notZip); } catch (OperationException) { refused = true; }
        Assert(refused, "poškozený archiv = srozumitelná chyba, ne pád");
    }

    private static void T_Gotek_GeometryAndNames()
    {
        Eq(DiskGeometry.Dd720, Gotek.FlashFloppyGeometry(737280, true), "720 KB .st");
        Eq(new DiskGeometry(80, 2, 10), Gotek.FlashFloppyGeometry(819200, true), "800 KB .st");
        Eq(DiskGeometry.Hd1440, Gotek.FlashFloppyGeometry(1474560, false), "1,44 MB .img");
        Eq(new DiskGeometry(80, 1, 9), Gotek.FlashFloppyGeometry(368640, true), "360 KB .st = Atari jednostranná");
        Eq(new DiskGeometry(40, 2, 9), Gotek.FlashFloppyGeometry(368640, false), "360 KB .img = PC 5,25\"");
        Eq(null, Gotek.FlashFloppyGeometry(12345, false), "neznámá velikost");

        Eq("Priserne zlutoucky kun_v2", Gotek.SafeName("Příšerně žluťoučký kůň.v2"), "bez diakritiky a teček");
        Eq("a_b_c", Gotek.SafeName("a/b:c"), "znaky, které FAT nesnese");
        Eq("disk", Gotek.SafeName("..."), "prázdný název");
        Eq(40, Gotek.SafeName(new string('x', 60)).Length, "nejvýš 40 znaků");
        Eq("nav-mode = indexed|interface = ibmpc", string.Join("|", Gotek.FfCfgLines(GotekMachine.Pc, true)), "FF.CFG pro PC");
        Eq(0, Gotek.FfCfgLines(GotekMachine.AtariSt, false).Count, "Atari ST nic nastavovat nemusí");
    }

    private static void T_Gotek_CopyToStick()
    {
        string src = Path.Combine(_tmp, "gotek-src"), root = Path.Combine(_tmp, "gotek-usb");
        Directory.CreateDirectory(src);
        Directory.CreateDirectory(root);
        File.WriteAllBytes(Path.Combine(root, "DSKA0000_old.st"), new byte[737280]);
        File.WriteAllBytes(Path.Combine(root, "DSKA0003_x.img"), new byte[737280]);
        Eq(4, Gotek.NextSlot(root), "nové obrazy jdou za ty, co už na flashce jsou");

        var atari = DiskFormatter.CreateBlank(DiskGeometry.Dd720, FormatStyle.Atari, "GOTEK", new Random(5));
        string msa = Path.Combine(src, "hra.msa");
        File.WriteAllBytes(msa, MsaFormat.Save(atari));
        string st10 = Path.Combine(src, "deset.st");
        File.WriteAllBytes(st10, DiskFormatter.CreateBlank(new DiskGeometry(80, 2, 10), FormatStyle.Atari, null, new Random(6)).Data);
        var ss = DiskFormatter.CreateBlank(new DiskGeometry(80, 1, 9), FormatStyle.Atari, null, new Random(7));
        string ssImg = Path.Combine(src, "jednostranna.img");
        File.WriteAllBytes(ssImg, ss.Data);
        string zip = Path.Combine(src, "kolekce.zip");
        MakeZip(zip, ("g1.st", atari.Data), ("g2.scp", new byte[] { 1, 2, 3 }));
        string hfe = Path.Combine(src, "x.hfe");
        File.WriteAllBytes(hfe, new byte[] { 7, 7, 7 });
        string adf = Path.Combine(src, "amiga.adf");
        File.WriteAllBytes(adf, new byte[901120]);

        var r = Gotek.Copy(root, new[] { msa, st10, ssImg, zip, hfe, adf }, GotekMachine.Pc, true);

        Assert(File.ReadAllBytes(Path.Combine(root, "DSKA0004_hra.st")).SequenceEqual(atari.Data), ".MSA převedeno na .ST se stejnými sektory");
        Assert(File.Exists(Path.Combine(root, "DSKA0005_deset.st")), "800 KB .st zkopírováno pod svým číslem");
        Assert(File.Exists(Path.Combine(root, "DSKA0006_jednostranna.dtk80x1x9.img")), "jednostranný .img dostane značku geometrie");
        Assert(File.Exists(Path.Combine(root, "DSKA0007_g1.st")), "obraz ze .zip");
        Assert(!Directory.GetFiles(root, "*g2*").Any(), ".scp z archivu se nekopíruje");
        Assert(r.Skipped.Any(s => s.Contains("g2.scp")), "o vynechaném .scp se uživatel dozví");
        Assert(File.ReadAllBytes(Path.Combine(root, "DSKA0008_x.hfe")).SequenceEqual(new byte[] { 7, 7, 7 }), ".hfe beze změny");
        Assert(File.Exists(Path.Combine(root, "DSKA0009_amiga.adf")), ".adf");
        Eq(6, r.Copied.Count, "zkopírováno obrazů");
        Assert(r.Copied[0].StartsWith("004  DSKA0004_hra.st") && r.Copied[0].Contains(".MSA"), "řádek o převodu: " + r.Copied[0]);

        string ffCfg = File.ReadAllText(Path.Combine(root, "FF.CFG"));
        Assert(ffCfg.Contains("nav-mode = indexed") && ffCfg.Contains("interface = ibmpc"), "FF.CFG pro PC s číselným displejem:\n" + ffCfg);
        string imgCfg = File.ReadAllText(Path.Combine(root, "IMG.CFG"));
        Assert(imgCfg.Contains("[dtk80x1x9::368640]") && imgCfg.Contains("cyls = 80") && imgCfg.Contains("heads = 1") && imgCfg.Contains("secs = 9"),
               "IMG.CFG popíše jednostrannou geometrii:\n" + imgCfg);
        Assert(!imgCfg.Contains("dtk80x2x10"), "800 KB .st FlashFloppy pozná sám, do IMG.CFG nepatří");

        string list = File.ReadAllText(r.SlotList!);
        Assert(list.Contains("000  DSKA0000_old.st") && list.Contains("003  DSKA0003_x.img") && list.Contains("009  DSKA0009_amiga.adf"),
               "seznam pozic obsahuje staré i nové obrazy:\n" + list);

        // druhé kopírování: FF.CFG se nepřepíše, jen upozorní
        File.WriteAllText(Path.Combine(root, "FF.CFG"), "# vlastní\r\n");
        var r2 = Gotek.Copy(root, new[] { msa }, GotekMachine.Pc, false);
        Eq("# vlastní\r\n", File.ReadAllText(Path.Combine(root, "FF.CFG")), "existující FF.CFG zůstane");
        Assert(r2.FfCfg == null && r2.Notes.Any(n => n.Contains("interface = ibmpc")), "upozornění, co do FF.CFG patří");
        Assert(File.Exists(Path.Combine(root, "DSKA0010_hra.st")), "další pozice");

        // složka FF\ na flashce: konfigurace patří do ní
        string root2 = Path.Combine(_tmp, "gotek-usb2");
        Directory.CreateDirectory(Path.Combine(root2, "FF"));
        Gotek.Copy(root2, new[] { ssImg }, GotekMachine.Msx, false);
        Assert(File.Exists(Path.Combine(root2, "FF", "FF.CFG")) && !File.Exists(Path.Combine(root2, "FF.CFG")), "FF.CFG ve složce FF");
        Assert(File.ReadAllText(Path.Combine(root2, "FF", "FF.CFG")).Contains("host = msx"), "FF.CFG pro MSX");
        Assert(!File.Exists(Path.Combine(root2, "FF", "IMG.CFG")), "MSX bere geometrii z boot sektoru — IMG.CFG netřeba");
        Assert(File.Exists(Path.Combine(root2, "DSKA0000_jednostranna.img")), "u MSX bez značky geometrie");

        string hd = Path.Combine(src, "amiga-hd.adf");
        File.WriteAllBytes(hd, new byte[80 * 2 * 22 * 512]);
        var r3 = Gotek.Copy(root2, new[] { hd }, GotekMachine.Amiga, false);
        Assert(r3.Notes.Any(n => n.Contains("interface = amiga")), "HD .adf: upozornění na nastavení Goteku");
        Assert(r.Notes.All(n => !n.Contains("interface = amiga")), "DD .adf upozornění nedostane");
    }

    private static byte[] Bytes(int n, int seed) { var b = new byte[n]; new Random(seed).NextBytes(b); return b; }

    private static void T_FatEdit_DeleteAndUndelete()
    {
        var img = DiskFormatter.CreateBlank(DiskGeometry.Dd720, FormatStyle.Atari, "EDIT", new Random(21));
        var d = img.Data;
        long free0 = Fat12Volume.TryOpen(d, out _)!.FreeBytes;
        var hello = Bytes(3000, 1);
        var game = Bytes(5000, 2);
        var w = new Fat12Writer(d);
        w.AddFile("HELLO.TXT", hello);
        w.AddFile("AUTO\\GAME.PRG", game);
        Assert(w.Exists("hello.txt") && w.Exists("AUTO\\GAME.PRG") && w.Exists("AUTO"), "soubory jsou na disketě");

        w.Delete("HELLO.TXT");
        var v = Fat12Volume.TryOpen(d, out _)!;
        Assert(!w.Exists("HELLO.TXT") && v.ListAll().All(e => e.Path != "HELLO.TXT"), "smazaný soubor ve výpisu není");
        Eq(0, FatDoctor.Check(d).Issues.Count(i => i.Severity != IssueSeverity.Info), "po smazání je FAT v pořádku");
        var del =v.ListDeleted().Single(e => e.Path == "_ELLO.TXT");
        Assert(del.Recoverable && del.Contiguous, "smazaný soubor jde obnovit");
        Assert(v.ReadClusters(del.Clusters!, del.Size).SequenceEqual(hello), "obnovená data sedí");

        w.Delete("AUTO");
        v = Fat12Volume.TryOpen(d, out _)!;
        Eq(free0, v.FreeBytes, "po smazání všeho je volno jako na začátku");
        var deleted = v.ListDeleted();
        Assert(deleted.Any(e => e.Path == "_UTO" && e.IsDirectory), "smazaná složka: " + string.Join(", ", deleted.Select(e => e.Path)));
        var g = deleted.Single(e => e.Path == "_UTO\\_AME.PRG");   // soubory ve složce se mažou taky
        Assert(g.Recoverable && v.ReadClusters(g.Clusters!, g.Size).SequenceEqual(game), "soubor ze smazané složky jde obnovit");

        // nový soubor (v jiné složce, ať nezabere i položku adresáře) přepíše data smazaného → ten už obnovit nejde
        var d2 = DiskFormatter.CreateBlank(DiskGeometry.Dd720, FormatStyle.Pc, "LOST", new Random(26)).Data;
        var w2 = new Fat12Writer(d2);
        w2.CreateDirectory("DIR");
        w2.AddFile("APPLE.BIN", Bytes(3000, 11));
        w2.Delete("APPLE.BIN");
        w2.AddFile("DIR\\C.BIN", Bytes(5000, 12));
        Assert(!Fat12Volume.TryOpen(d2, out _)!.ListDeleted().Single(e => e.Path == "_PPLE.BIN").Recoverable, "přepsaný smazaný soubor se nabízí jako ztracený");
    }

    private static void T_ImageEdit_PlanSaveAndBackup()
    {
        string dir = Path.Combine(_tmp, "edit");
        string src = Path.Combine(dir, "src");
        Directory.CreateDirectory(Path.Combine(src, "moje slozka"));
        File.WriteAllBytes(Path.Combine(src, "dlouhynazev1.txt"), Bytes(100, 4));
        File.WriteAllBytes(Path.Combine(src, "dlouhynazev2.txt"), Bytes(200, 5));
        File.WriteAllBytes(Path.Combine(src, "moje slozka", "readme.md"), Bytes(50, 6));

        var plan = ImageEdit.Plan(new[] { Path.Combine(src, "dlouhynazev1.txt"), Path.Combine(src, "dlouhynazev2.txt"), Path.Combine(src, "moje slozka") }, null);
        Eq("DLOUHYNA.TXT|DLOUHY~2.TXT|MOJE_SLO|MOJE_SLO\\README.MD", string.Join("|", plan.Select(i => i.Target)), "jména 8.3 bez kolizí");

        string msa = Path.Combine(dir, "hra.msa");
        var blank = DiskFormatter.CreateBlank(DiskGeometry.Dd720, FormatStyle.Atari, "EDIT", new Random(22));
        File.WriteAllBytes(msa, MsaFormat.Save(blank));
        var original = File.ReadAllBytes(msa);
        var img = ImageFile.Load(msa).Image!;

        var (after, backup) = ImageEdit.Apply(msa, img, w => ImageEdit.AddFiles(w, plan, false));
        Eq(ImageEdit.BackupPath(msa), backup, "před první změnou vznikne kopie");
        Assert(File.ReadAllBytes(backup!).SequenceEqual(original), "kopie = původní obraz");
        var reloaded = Fat12Volume.TryOpen(ImageFile.Load(msa).Image!.Data, out _)!;
        var readme = reloaded.ListAll().Single(e => e.Path == "MOJE_SLO\\README.MD");
        Assert(reloaded.ReadFile(readme).SequenceEqual(File.ReadAllBytes(Path.Combine(src, "moje slozka", "readme.md"))), "soubor je v uloženém .msa");

        // stejný soubor znovu: bez nahrazení se přeskočí, s nahrazením se přepíše
        File.WriteAllBytes(Path.Combine(src, "dlouhynazev1.txt"), Bytes(300, 7));
        var again = ImageEdit.Plan(new[] { Path.Combine(src, "dlouhynazev1.txt") }, "MOJE_SLO");
        Eq("MOJE_SLO\\DLOUHYNA.TXT", again[0].Target, "do vybrané složky");
        var again2 = ImageEdit.Plan(new[] { Path.Combine(src, "dlouhynazev1.txt") }, null);
        Eq("DLOUHYNA.TXT", string.Join("|", ImageEdit.Existing(after, again2)), "co už v obrazu je");
        var (keep, b2) = ImageEdit.Apply(msa, after, w => ImageEdit.AddFiles(w, again2, false));
        Eq(null, b2, "kopie původního obrazu se nepřepíše");
        Eq(100L, Fat12Volume.TryOpen(keep.Data, out _)!.ListAll().Single(e => e.Path == "DLOUHYNA.TXT").Size, "bez nahrazení zůstane starý soubor");
        var (repl, _) = ImageEdit.Apply(msa, keep, w => ImageEdit.AddFiles(w, again2, true));
        Eq(300L, Fat12Volume.TryOpen(repl.Data, out _)!.ListAll().Single(e => e.Path == "DLOUHYNA.TXT").Size, "nahrazený soubor");

        // když se nevejde, obraz zůstane beze změny
        string huge = Path.Combine(src, "huge.bin");
        File.WriteAllBytes(huge, new byte[800_000]);
        var before = File.ReadAllBytes(msa);
        bool refused = false;
        try { ImageEdit.Apply(msa, repl, w => ImageEdit.AddFiles(w, ImageEdit.Plan(new[] { huge }, null), false)); }
        catch (OperationException) { refused = true; }
        Assert(refused && File.ReadAllBytes(msa).SequenceEqual(before), "soubor větší než volné místo: chyba, obraz beze změny");
        Assert(!ImageEdit.CanSave("x.scp") && ImageEdit.CanSave("x.ST"), "do kterých formátů jde ukládat");
    }

    /// <summary>Puts the long name (one entry, up to 13 characters) and the raw 8.3 name into the root directory of an image.</summary>
    private static void SetRootNames(DiskImage image, string currentName, byte[] shortName, string? longName)
    {
        var boot = new BootSector(image.Data);
        int root = (boot.ReservedSectors + boot.FatCount * boot.SectorsPerFat) * 512;
        byte[] wanted = System.Text.Encoding.ASCII.GetBytes(currentName);
        int entry = Enumerable.Range(0, boot.RootEntries).Select(i => root + i * 32).First(o => image.Data.Skip(o).Take(11).SequenceEqual(wanted));
        Buffer.BlockCopy(shortName, 0, image.Data, entry, 11);
        if (longName == null) return;

        // the entries from this one on move by one place to make room
        Buffer.BlockCopy(image.Data, entry, image.Data, entry + 32, root + boot.RootEntries * 32 - entry - 32);
        Array.Clear(image.Data, entry, 32);
        image.Data[entry] = 0x41;
        image.Data[entry + 11] = 0x0F;
        image.Data[entry + 13] = shortName.Aggregate((byte)0, (sum, c) => (byte)((sum >> 1 | sum << 7) + c));   // rotate right, then add
        int[] offsets = { 1, 3, 5, 7, 9, 14, 16, 18, 20, 22, 24, 28, 30 };
        for (int i = 0; i < offsets.Length; i++)
        {
            int character = i < longName.Length ? longName[i] : i == longName.Length ? 0 : 0xFFFF;
            image.Data[entry + offsets[i]] = (byte)character;
            image.Data[entry + offsets[i] + 1] = (byte)(character >> 8);
        }
    }

    private static void T_Fat12_LongAndAccentedNames()
    {
        static byte[] Raw(string name) => name.Select(c => (byte)c).ToArray();
        var img = DiskFormatter.CreateBlank(DiskGeometry.Dd720, FormatStyle.Pc, null, new Random(24));
        var writer = new Fat12Writer(img.Data);
        foreach (var (name, content) in new[] { ("A.ZIP", 1), ("B.TXT", 2), ("C.TXT", 3), ("D.TXT", 4), ("E.TXT", 5) })
        {
            writer.AddFile(name, new[] { (byte)content });
        }
        SetRootNames(img, "A       ZIP", Raw("Z\u00B5LOHA~1ZIP"), "Záloha 98.zip");   // 0xB5 = Á in CP852
        SetRootNames(img, "B       TXT", Raw("\u00B5       TXT"), null);              // two accented names that look the same
        SetRootNames(img, "C       TXT", Raw("\u0090       TXT"), null);
        SetRootNames(img, "D       TXT", Raw("D       TXT"), "..\\evil.txt");
        SetRootNames(img, "E       TXT", Raw("E       TXT"), "old name.txt");
        SetRootNames(img, "E       TXT", Raw("NEW     TXT"), null);                    // renamed in DOS: the long name stayed behind

        var entries = Fat12Volume.TryOpen(img.Data, out _)!.ListAll();
        Eq("Z_LOHA~1.ZIP=Záloha 98.zip|_.TXT=_.TXT|_.TXT=_.TXT|D.TXT=D.TXT|NEW.TXT=NEW.TXT",
           string.Join("|", entries.Select(e => e.Path + "=" + e.LongPath)), "short and long names");
        Assert(entries[0].HasLongName && !entries[1].HasLongName, "which files have a long name");

        string folder = Path.Combine(_tmp, "long-names");
        Eq(5, Extractor.Extract(img, folder), "extracted files");
        byte Content(string name) => File.ReadAllBytes(Path.Combine(folder, name)).Single();
        Eq((byte)1, Content("Záloha 98.zip"), "accents survive");
        Eq((byte)2, Content("_.TXT"), "first of two equal names");
        Eq((byte)3, Content("_ (2).TXT"), "the second one does not overwrite the first");
        Eq((byte)5, Content("NEW.TXT"), "the current name wins over a leftover");
        string deepFolder = Path.Combine(_tmp, new string('d', Math.Max(1, 231 - Path.GetFullPath(_tmp).Length)));
        Eq(5, Extractor.Extract(img, deepFolder), "extracted into a very deep folder");
        Assert(File.Exists(Path.Combine(deepFolder, "Z_LOHA~1.ZIP")), "the short name is used when the path would be too long");

        string rescued = Path.Combine(_tmp, "long-names-rescued");
        FileRescue.SaveAll(img, rescued, null);
        Assert(File.Exists(Path.Combine(rescued, "Záloha 98.zip")), "file rescue uses the long name too");
    }

    private static void T_FileRescue_SavesReadableAndDeleted()
    {
        var img = DiskFormatter.CreateBlank(DiskGeometry.Dd720, FormatStyle.Pc, "RESCUE", new Random(23));
        var w = new Fat12Writer(img.Data);
        var ok = Bytes(4000, 8);
        var hit = Bytes(4000, 9);
        var gone = Bytes(1500, 10);
        w.AddFile("OK.BIN", ok);
        w.AddFile("DOCS\\HIT.BIN", hit);
        w.AddFile("GONE.TXT", gone);
        w.Delete("GONE.TXT");
        var v = Fat12Volume.TryOpen(img.Data, out _)!;
        var hitEntry = v.ListAll().Single(e => e.Path == "DOCS\\HIT.BIN");
        long badLba = v.ClusterSectors(v.Chain(hitEntry.FirstCluster, hitEntry.Size)[1]).First();

        string folder = Path.Combine(_tmp, "rescued");
        var r = FileRescue.SaveAll(img, folder, new HashSet<long> { badLba });
        Eq(2, r.Saved, "uložené soubory");
        Assert(File.ReadAllBytes(Path.Combine(folder, "OK.BIN")).SequenceEqual(ok), "nepoškozený soubor");
        Assert(File.Exists(Path.Combine(folder, "DOCS", "HIT.BIN")), "poškozený soubor se uloží taky");
        Assert(r.Damaged.Count == 1 && r.Damaged[0].Contains("HIT.BIN"), "poškozený soubor je v seznamu: " + string.Join(" | ", r.Damaged));
        string deleted = Path.Combine(folder, Tr.T("_smazane"), "_ONE.TXT");
        Assert(File.Exists(deleted) && File.ReadAllBytes(deleted).SequenceEqual(gone), "smazaný soubor obnovený do zvláštní složky");
        Assert(!r.SystemAreaDamaged, "systémová oblast v pořádku");
        string report = File.ReadAllText(r.ReportPath!);
        Assert(report.Contains("HIT.BIN") && report.Contains("_ONE.TXT"), "záznam o záchraně:\n" + report);

        var r2 = FileRescue.SaveAll(img, Path.Combine(_tmp, "rescued2"), new HashSet<long> { 1 });
        Assert(r2.SystemAreaDamaged, "nečitelná FAT se v záznamu ohlásí");
    }

    private static void T_Emulator_ArgumentsAndTempCopy()
    {
        Eq("--disk-a \"C:\\my games\\a.st\"", EmulatorLauncher.BuildArguments(EmulatorKind.Hatari, "C:\\my games\\a.st"), "Hatari: disk A, path with spaces quoted");
        Eq("-s floppy0=\"C:\\my games\\a.adf\"", EmulatorLauncher.BuildArguments(EmulatorKind.WinUae, "C:\\my games\\a.adf"), "WinUAE: floppy0, path with spaces quoted");

        string dir = Path.Combine(_tmp, "emulator");
        Directory.CreateDirectory(dir);
        var atari = DiskFormatter.CreateBlank(DiskGeometry.Dd720, FormatStyle.Atari, "EMU", new Random(31));
        string st = Path.Combine(dir, "game.st");
        ImageFile.Save(atari, st);
        Eq(EmulatorKind.Hatari, EmulatorLauncher.KindFor(ImageFile.Load(st)), "Atari image goes to Hatari");
        Eq(st, EmulatorLauncher.PrepareImage(EmulatorKind.Hatari, st, atari), ".st next to the user's files is passed as it is");

        var pc = DiskFormatter.CreateBlank(DiskGeometry.Dd720, FormatStyle.Pc, "PC", new Random(32));
        string pcImage = Path.Combine(dir, "pc.img");
        ImageFile.Save(pc, pcImage);
        Eq(null, EmulatorLauncher.KindFor(ImageFile.Load(pcImage)), "PC image has no emulator");

        string adf = Path.Combine(dir, "amiga.adf");
        ImageFile.Save(new DiskImage(new DiskGeometry(80, 2, 11), null), adf);
        Eq(EmulatorKind.WinUae, EmulatorLauncher.KindFor(ImageFile.Load(adf)), ".adf goes to WinUAE");

        // .imd (not readable by Hatari) and an image unpacked from a .zip get a temporary copy
        string imd = Path.Combine(dir, "game.imd");
        ImageFile.Save(atari, imd);
        string copy = EmulatorLauncher.PrepareImage(EmulatorKind.Hatari, imd, ImageFile.Load(imd).Image!);
        Assert(copy.StartsWith(ZipImages.TempRoot) && copy.EndsWith(".st"), "imd: temporary .st copy " + copy);
        Assert(File.ReadAllBytes(copy).SequenceEqual(atari.Data), "the copy has the same sectors");

        string zip = Path.Combine(dir, "pack.zip");
        MakeZip(zip, ("disk.st", atari.Data));
        string unpacked = ZipImages.Extract(zip, "disk.st");
        string zipCopy = EmulatorLauncher.PrepareImage(EmulatorKind.Hatari, unpacked, ImageFile.Load(unpacked).Image!);
        Assert(zipCopy != unpacked && zipCopy.StartsWith(ZipImages.TempRoot) && File.Exists(zipCopy), "zip: own temporary copy");
    }

    private static void T_FolderConvert_MsaAndImd()
    {
        string source = Path.Combine(_tmp, "convert", "games");
        string output = Path.Combine(_tmp, "convert", "out");
        Directory.CreateDirectory(Path.Combine(source, "sub"));
        var one = DiskFormatter.CreateBlank(DiskGeometry.Dd720, FormatStyle.Atari, "ONE", new Random(33));
        var two = DiskFormatter.CreateBlank(DiskGeometry.Dd720, FormatStyle.Atari, "TWO", new Random(34));
        var three = DiskFormatter.CreateBlank(DiskGeometry.Dd720, FormatStyle.Pc, "THREE", new Random(35));
        File.WriteAllBytes(Path.Combine(source, "one.st"), one.Data);
        File.WriteAllBytes(Path.Combine(source, "sub", "two.msa"), MsaFormat.Save(two));
        MakeZip(Path.Combine(source, "pack.zip"), ("three.st", three.Data));
        File.WriteAllBytes(Path.Combine(source, "protected.scp"), new byte[100]);   // flux: cannot be converted

        var results = new List<ConvertResult>();
        FolderConvert.Run(source, output, ".msa", results.Add);
        Eq(3, results.Count(r => r.Status == ConvertStatus.Ok), "three images converted: " + string.Join(" | ", results.Select(r => r.Status + " " + r.Message)));
        Eq(1, results.Count(r => r.Status == ConvertStatus.Skipped), "the flux file is skipped, not an error");
        Assert(MsaFormat.Load(File.ReadAllBytes(Path.Combine(output, "one.msa"))).Data.SequenceEqual(one.Data), "plain image converted");
        Assert(File.Exists(Path.Combine(output, "sub", "two.msa")), "relative path kept");
        Assert(MsaFormat.Load(File.ReadAllBytes(Path.Combine(output, "pack", "three.msa"))).Data.SequenceEqual(three.Data), "image from the zip is in a folder named after the zip");

        // a second run never overwrites
        byte[] firstRun = File.ReadAllBytes(Path.Combine(output, "one.msa"));
        FolderConvert.Run(source, output, ".msa", _ => { });
        Assert(File.Exists(Path.Combine(output, "one (2).msa")) && File.Exists(Path.Combine(output, "pack", "three (2).msa")), "existing files get \" (2)\"");
        Assert(File.ReadAllBytes(Path.Combine(output, "one.msa")).SequenceEqual(firstRun), "the first result is untouched");

        // the output folder inside the source is not converted again
        FolderConvert.Run(source, Path.Combine(source, "converted"), ".st", _ => { });
        var inside = FolderConvert.Run(source, Path.Combine(source, "converted"), ".st", _ => { });
        Eq(3, inside.Count(r => r.Status == ConvertStatus.Ok), "output folder inside the source is skipped while walking");

        // .imd keeps unavailable sectors
        string imdSource = Path.Combine(_tmp, "convert", "imd-source");
        Directory.CreateDirectory(imdSource);
        File.WriteAllBytes(Path.Combine(imdSource, "bad.imd"), ImdFormat.Save(one, new HashSet<long> { 5 }));
        FolderConvert.Run(imdSource, Path.Combine(_tmp, "convert", "imd-out"), ".imd", _ => { });
        var kept = ImageFile.Load(Path.Combine(_tmp, "convert", "imd-out", "bad.imd"));
        Assert(kept.UnavailableLbas != null && kept.UnavailableLbas.Contains(5), "unavailable sector survives imd -> imd");

        // a geometry the target cannot hold is skipped
        string edSource = Path.Combine(_tmp, "convert", "ed-source");
        Directory.CreateDirectory(edSource);
        File.WriteAllBytes(Path.Combine(edSource, "ed.img"), new byte[80 * 2 * 36 * 512]);
        var ed = new List<ConvertResult>();
        FolderConvert.Run(edSource, Path.Combine(_tmp, "convert", "ed-out"), ".imd", ed.Add);
        Eq(1, ed.Count, "one image");
        Assert(ed[0].Status != ConvertStatus.Ok && !File.Exists(Path.Combine(_tmp, "convert", "ed-out", "ed.imd")), "2.88 MB does not go to .imd: " + ed[0].Status + " " + ed[0].Message);

        Eq(Path.Combine(_tmp, "convert", "converted"), FolderConvert.DefaultOutput(source), "default output folder is next to the source");
    }

    private static void T_Undelete_InPlace()
    {
        var img = DiskFormatter.CreateBlank(DiskGeometry.Dd720, FormatStyle.Atari, "UNDEL", new Random(36));
        var w = new Fat12Writer(img.Data);
        var hello = Bytes(3000, 11);
        w.AddFile("HELLO.BIN", hello);
        w.AddFile("DIR\\NESTED.BIN", Bytes(1500, 12));
        w.AddFile("KEEP.BIN", Bytes(2000, 13));
        byte[] before = (byte[])img.Data.Clone();

        // delete and restore: the whole image is byte for byte what it was
        w.Delete("HELLO.BIN");
        var deleted = Fat12Volume.TryOpen(img.Data, out _)!.ListDeleted().Single(d => d.Path == "_ELLO.BIN");
        new Fat12Writer(img.Data).Undelete(deleted.Path, deleted.FirstCluster, 'h');
        Assert(img.Data.SequenceEqual(before), "restored image is identical to the original (directory, both FAT copies, data)");
        var restored = Fat12Volume.TryOpen(img.Data, out _)!;
        Assert(restored.ReadFile(restored.ListAll().Single(e => e.Path == "HELLO.BIN")).SequenceEqual(hello), "file content");

        // a file in a folder
        w.Delete("DIR\\NESTED.BIN");
        var nested = Fat12Volume.TryOpen(img.Data, out _)!.ListDeleted().Single(d => d.Path == "DIR\\_ESTED.BIN");
        new Fat12Writer(img.Data).Undelete(nested.Path, nested.FirstCluster, 'N');
        Assert(img.Data.SequenceEqual(before), "restored file inside a folder");

        // a cluster that was reused: refused, image unchanged
        w.Delete("HELLO.BIN");
        deleted = Fat12Volume.TryOpen(img.Data, out _)!.ListDeleted().Single(d => d.Path == "_ELLO.BIN");
        new Fat12Writer(img.Data).AddFile("NEW.BIN", Bytes(2000, 14));   // takes the first freed cluster
        byte[] afterReuse = (byte[])img.Data.Clone();
        bool refused = false;
        try { new Fat12Writer(img.Data).Undelete(deleted.Path, deleted.FirstCluster, 'H'); }
        catch (OperationException) { refused = true; }
        Assert(refused && img.Data.SequenceEqual(afterReuse), "reused cluster: refused and nothing changed");

        // saved through ImageEdit: backup copy of the original is made first
        string path = Path.Combine(_tmp, "undelete.st");
        var fresh = DiskFormatter.CreateBlank(DiskGeometry.Dd720, FormatStyle.Atari, "UNDEL", new Random(37));
        new Fat12Writer(fresh.Data).AddFile("GAME.PRG", Bytes(2500, 15));
        byte[] original = (byte[])fresh.Data.Clone();
        new Fat12Writer(fresh.Data).Delete("GAME.PRG");
        ImageFile.Save(fresh, path);
        var loaded = ImageFile.Load(path).Image!;
        var gone = Fat12Volume.TryOpen(loaded.Data, out _)!.ListDeleted().Single();
        var (after, backup) = ImageEdit.Apply(path, loaded, writer => writer.Undelete(gone.Path, gone.FirstCluster, 'G'));
        Assert(backup != null && File.Exists(backup), "backup of the image before the change");
        Assert(ImageFile.Load(path).Image!.Data.SequenceEqual(original) && after.Data.SequenceEqual(original), "saved image has the file back");
    }

    private static void T_WriteProtectTip_OnlyOnce()
    {
        WriteProtectTip.Reset();
        string? first = WriteProtectTip.TakeOnce();
        Assert(first != null && first.StartsWith("Tip"), "first call returns the tip");
        Eq(null, WriteProtectTip.TakeOnce(), "second call: nothing");
        WriteProtectTip.Reset();
    }

    private static void T_FolderConvert_SafeOutputFolders()
    {
        string root = Path.Combine(_tmp, "convert-safe");
        string source = Path.Combine(root, "src");
        string output = Path.Combine(root, "out");
        Directory.CreateDirectory(source);
        var disk = DiskFormatter.CreateBlank(DiskGeometry.Dd720, FormatStyle.Atari, "SAFE", new Random(38));
        File.WriteAllBytes(Path.Combine(source, "a.st"), disk.Data);
        MakeZip(Path.Combine(source, "evil.zip"), ("../evil.st", disk.Data), ("C:/evil.st", disk.Data), ("ok/fine.st", disk.Data));

        var results = new List<ConvertResult>();
        FolderConvert.Run(source, output, ".msa", results.Add);
        Eq(2, results.Count(r => r.Status == ConvertStatus.Ok), "a.st and the harmless zip entry: " + string.Join(" | ", results.Select(r => r.Status + " " + r.Message)));
        Eq(2, results.Count(r => r.Status == ConvertStatus.Skipped), "the two dangerous entries are skipped");
        Assert(File.Exists(Path.Combine(output, "evil", "ok", "fine.msa")), "harmless entry converted");
        Assert(!File.Exists(Path.Combine(root, "evil.msa")) && !File.Exists(Path.Combine(output, "evil.msa")) && !File.Exists(Path.Combine(output, "C", "evil.msa")), "nothing written outside the zip's folder");
        Eq(1, Directory.GetFiles(root, "*.msa", SearchOption.AllDirectories).Count(f => Path.GetFileName(f) != "fine.msa"), "only a.msa besides fine.msa");

        // output == source is refused
        bool refused = false;
        try { FolderConvert.Run(source, source, ".msa", _ => { }); }
        catch (OperationException) { refused = true; }
        Assert(refused, "output folder equal to the source is refused");

        // output = parent of the source works
        var inParent = new List<ConvertResult>();
        FolderConvert.Run(source, root, ".st", inParent.Add);
        Assert(inParent.Count(r => r.Status == ConvertStatus.Ok) >= 2 && File.Exists(Path.Combine(root, "a.st")), "output in the parent folder converts the images");

        // output inside the source: its files are not converted again
        string inside = Path.Combine(source, "converted");
        FolderConvert.Run(source, inside, ".st", _ => { });
        var again = new List<ConvertResult>();
        FolderConvert.Run(source, inside, ".st", again.Add);
        Eq(2, again.Count(r => r.Status == ConvertStatus.Ok), "files in the output folder inside the source are left out");
    }

    private static void T_FolderCheck_FindsProblems()
    {
        string dir = Path.Combine(_tmp, "folder-check");
        Directory.CreateDirectory(Path.Combine(dir, "sub"));
        var good = DiskFormatter.CreateBlank(DiskGeometry.Dd720, FormatStyle.Atari, "GOOD", new Random(24));
        File.WriteAllBytes(Path.Combine(dir, "good.st"), good.Data);
        var broken = DiskFormatter.CreateBlank(DiskGeometry.Dd720, FormatStyle.Pc, "BAD", new Random(25)).Data;
        FatTable.Set(broken, new BootSector(broken).ReservedSectors * 512, 300, 0xFFF);   // ztracený cluster
        File.WriteAllBytes(Path.Combine(dir, "sub", "broken.img"), broken);
        File.WriteAllBytes(Path.Combine(dir, "junk.st"), new byte[1000]);
        File.WriteAllText(Path.Combine(dir, "notes.txt"), "není obraz");
        MakeZip(Path.Combine(dir, "pack.zip"), ("a.st", good.Data));

        var files = FolderCheck.FindImages(dir);
        Eq(4, files.Count, "obrazy ve složce i podsložce (bez .txt)");
        var results = files.SelectMany(f => FolderCheck.Check(f, dir)).ToList();
        Eq(ImageCheckStatus.Ok, results.Single(r => r.Name == "good.st").Status, "dobrý obraz");
        var b = results.Single(r => r.Name == Path.Combine("sub", "broken.img"));
        Assert(b.Status == ImageCheckStatus.Problems && b.Details.Count > 0, "poškozená FAT: " + b.Summary);
        Eq(ImageCheckStatus.Unreadable, results.Single(r => r.Name == "junk.st").Status, "nesmysl místo obrazu");
        Eq(ImageCheckStatus.Ok, results.Single(r => r.Name == "pack.zip → a.st").Status, "obraz v .zip");
    }

    private static void T_ForumReport_HidesPersonalData()
    {
        var usb = new DetectedDrive { Kind = DriveKind.Usb, Letter = "A", Name = "TEAC FD-05PUB", Details = "firmware 3000", Media = InsertedMedia.HD };
        usb.ComputeFeatures();
        var fd = new DetectedDrive { Kind = DriveKind.Internal, Letter = "B", Name = "Floppy", FdrawcmdInstalled = true };
        var gw = new DetectedDrive { Kind = DriveKind.Greaseweazle, Port = "COM3", Name = "Greaseweazle", GwToolPath = @"C:\gw\gw.exe" };
        var hw = new ForumReport.HardwareInfo();
        hw.Controllers["B:"] = "Intel 82077AA, 250K/300K/500K/1M";
        hw.Gw["COM3"] = new List<string> { "Host Tools: 1.21", "  Firmware: 1.6", "  Serial:   GW1234567890", "" };
        string log = string.Join("\n", Enumerable.Range(1, 60).Select(i => "line " + i))
                     + "\nSaved C:\\Users\\Jan.Novak\\Documents\\game.st\nPC JANUV-PC, user jan.novak, jan.novak@example.cz\n\n";
        string r = ForumReport.Anonymize(ForumReport.Build(new[] { usb, fd, gw }, hw, "✓ OK", log, "Windows 11 Pro 24H2, build 26100"),
                                         @"C:\Users\Jan.Novak", "jan.novak", "JANUV-PC");
        var lines = r.Split('\n').Select(l => l.TrimEnd('\r')).ToList();
        Assert(lines[0].StartsWith("Diskette Toolkit "), "první řádek: " + lines[0]);
        Assert(r.Contains("TEAC FD-05PUB") && r.Contains("Intel 82077AA") && r.Contains("gw: Firmware: 1.6") && r.Contains("gw: Host Tools: 1.21") && r.Contains("✓ OK"),
               "mechaniky, řadič, gw a výsledek:\n" + r);
        Assert(!r.Contains("GW1234567890"), "sériové číslo Greaseweazle do zprávy nepatří");
        Assert(r.Contains(@"Saved %USERPROFILE%\Documents\game.st"), "domovská složka → %USERPROFILE%:\n" + r);
        Assert(!r.ToLowerInvariant().Contains("novak") && !r.Contains("JANUV"), "jméno uživatele a počítače:\n" + r);
        Assert(r.Contains("PC %COMPUTERNAME%, user %USERNAME%, <e-mail>"), "zástupná slova:\n" + r);
        Assert(lines.Contains("line 23") && !lines.Contains("line 22"), "jen posledních 40 řádků výpisu");
    }

    // ------------------------------------------------------------------ DMS (Amiga)

    /// <summary>CRC-16/ARC jako v xDMS (nezávisle na kódu programu).</summary>
    private static int Crc16Arc(byte[] d, int offset, int count)
    {
        int crc = 0;
        for (int i = offset; i < offset + count; i++)
        {
            crc ^= d[i];
            for (int k = 0; k < 8; k++) crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xA001 : crc >> 1;
        }
        return crc;
    }

    private static void Be16(byte[] b, int o, int v) { b[o] = (byte)(v >> 8); b[o + 1] = (byte)v; }

    /// <summary>Stopa DMS: bez komprese, nebo jen RLE (0x90 počet hodnota). breakData = poškodit data až po spočtení CRC.</summary>
    private static byte[] DmsTrack(int number, byte[] data, bool rle, bool breakData = false)
    {
        var p = new List<byte>();
        if (!rle) p.AddRange(data);
        else
            for (int i = 0; i < data.Length;)
            {
                int n = 1;
                while (i + n < data.Length && data[i + n] == data[i] && n < 0xFFFF) n++;
                if (n >= 4)
                {
                    if (n < 255) p.AddRange(new byte[] { 0x90, (byte)n, data[i] });
                    else p.AddRange(new byte[] { 0x90, 0xFF, data[i], (byte)(n >> 8), (byte)n });
                    i += n;
                }
                else
                {
                    if (data[i] == 0x90) p.AddRange(new byte[] { 0x90, 0 });
                    else p.Add(data[i]);
                    i++;
                }
            }
        var packed = p.ToArray();
        var h = new byte[20];
        h[0] = (byte)'T'; h[1] = (byte)'R';
        Be16(h, 2, number); Be16(h, 6, packed.Length); Be16(h, 8, packed.Length); Be16(h, 10, data.Length);
        h[13] = (byte)(rle ? 1 : 0);
        Be16(h, 14, data.Sum(x => x) & 0xFFFF);
        Be16(h, 16, Crc16Arc(packed, 0, packed.Length));
        Be16(h, 18, Crc16Arc(h, 0, 18));
        if (breakData) packed[packed.Length / 2] ^= 0xFF;
        return h.Concat(packed).ToArray();
    }

    private static byte[] DmsFile(int info, IEnumerable<byte[]> tracks)
    {
        var h = new byte[56];
        h[0] = (byte)'D'; h[1] = (byte)'M'; h[2] = (byte)'S'; h[3] = (byte)'!';
        Be16(h, 10, info); Be16(h, 18, 79); Be16(h, 50, 1); Be16(h, 52, 1);
        Be16(h, 54, Crc16Arc(h, 4, 50));
        return h.Concat(tracks.SelectMany(t => t)).ToArray();
    }

    private static void T_Dms_SyntheticArchive()
    {
        var disk = Bytes(901120, 38);
        Array.Clear(disk, 5000, 3000);                 // dlouhá řada nul (RLE s 16bitovým počtem)
        for (int i = 20000; i < 20010; i++) disk[i] = 0x90;
        disk[30000] = 0x90;                            // osamělý znak 0x90
        byte[] Cyl(int c) => disk.Skip(c * 11264).Take(11264).ToArray();
        string path = Path.Combine(_tmp, "synt.dms");

        var tracks = new List<byte[]> { DmsTrack(0xFFFF, System.Text.Encoding.ASCII.GetBytes("\u001b[1mHello\u001b[0m Amiga\r\n\r\n"), false) };
        for (int c = 0; c < 80; c++) tracks.Add(DmsTrack(c, Cyl(c), rle: c % 2 == 0));
        tracks.Add(DmsTrack(80, System.Text.Encoding.ASCII.GetBytes("FILE_ID.DIZ text\n"), true));
        File.WriteAllBytes(path, DmsFile(0x0108, tracks));
        var l = ImageFile.Load(path);
        Eq(ImageKind.Dms, l.Kind, "typ souboru");
        Assert(l.Image != null && l.Image.Data.SequenceEqual(disk), "rozbalený obraz = původní disketa: " + l.NotLoadedReason);
        Eq(new DiskGeometry(80, 2, 11), l.Image!.Geometry, "geometrie ADF");
        Eq(0, l.Warnings.Count, "bez varování: " + string.Join(" | ", l.Warnings));
        Eq("Hello Amiga\n\nFILE_ID.DIZ text", l.Text, "banner bez barev a FILE_ID.DIZ");
        Eq("amiga.amigados", AtariFloppy.Core.Drives.Gw.GwFormat.ForImage(l.Image, l.IsAmiga).Name, "zápis přes Greaseweazle jako Amiga i bez AmigaDOS");

        // poškozená stopa 5, useknutý soubor uprostřed stopy 70
        var bad = Enumerable.Range(0, 70).Select(c => DmsTrack(c, Cyl(c), c % 2 == 0, breakData: c == 5)).ToList();
        bad.Add(DmsTrack(70, Cyl(70), false).Take(40).ToArray());
        File.WriteAllBytes(path, DmsFile(0, bad));
        l = ImageFile.Load(path);
        Assert(l.Image != null, "poškozený archiv se načte: " + l.NotLoadedReason);
        Eq(3, l.Warnings.Count, "vadná stopa, useknutý soubor, chybějící stopy: " + string.Join(" | ", l.Warnings));
        Assert(l.Warnings[0].Contains("5") && l.Warnings[2].Contains("70–79"), "čísla stop ve varování: " + string.Join(" | ", l.Warnings));
        Assert(l.Image!.Data.Skip(5 * 11264).Take(11264).All(b => b == 0), "vadná stopa = nuly");
        Assert(l.Image.Data.Skip(6 * 11264).Take(11264).SequenceEqual(Cyl(6)), "stopa za vadnou je v pořádku");
        Eq(ImageCheckStatus.Problems, FolderCheck.CheckImage(path, "synt.dms").Status, "kontrola složky hlásí neúplný obraz");

        File.WriteAllBytes(path, DmsFile(2, new[] { DmsTrack(0, Cyl(0), false) }));
        l = ImageFile.Load(path);
        Assert(l.Image == null && l.NotLoadedReason != null, "archiv s heslem se nenačte, ale řekne proč");
    }

    /// <summary>
    /// Skutečné archivy (volně šiřitelné hry z IF Archive, komprese HEAVY1 a HEAVY2) proti výsledku xDMS.
    /// Složka se vzorky v proměnné DTK_DMS_SAMPLES; na GitHubu je stáhne build.yml.
    /// </summary>
    private static void T_Dms_RealSamples()
    {
        string? dir = Environment.GetEnvironmentVariable("DTK_DMS_SAMPLES");
        if (dir == null || !Directory.Exists(dir)) Skip("chybí vzorky DMS (proměnná DTK_DMS_SAMPLES)");
        foreach (var (file, sha) in new[]
                 {
                     ("GoldenFleece.dms", "53a971729fa34e42708a94ceb79a6ce76ab311e5f2aec060135b4b287891b505"),
                     ("Gory_Story.dms", "67261c08ea5e4deb17c2e33fdd09c6a947480c193b0a24a2dc4dcf8a8b0bc803"),
                 })
        {
            var l = ImageFile.Load(Path.Combine(dir!, file));
            Assert(l.Image != null, file + ": " + l.NotLoadedReason);
            Eq(0, l.Warnings.Count, file + " bez varování: " + string.Join(" | ", l.Warnings));
            using var sha256 = System.Security.Cryptography.SHA256.Create();
            Eq(sha, BitConverter.ToString(sha256.ComputeHash(l.Image!.Data)).Replace("-", "").ToLowerInvariant(), file + " = výsledek xDMS");
        }
    }
}
