# Diskette Toolkit — notes for Claude

Windows tool for reading, writing, formatting and testing floppies and disk images (Atari ST first, plus PC, MSX,
Mac, Amiga, PCW, MINIX, ext2). Formerly "AtariFloppy" — namespaces, Core/Tests assembly names and resource
LogicalNames still use `AtariFloppy.*` on purpose; don't rename them.

## Language
English is the project's main language on GitHub: README.md, commit messages, issues, release notes.
The program UI follows the Windows language (Czech/Slovak → Czech, otherwise English). Czech users get
`NAVOD.txt` (full guide) and `Mechaniky-CZ.png` in the ZIP; `README.txt` and `Drives-EN.png` are English. `LISEZ-MOI.txt` is the French guide by Frederic (github.com/fsagez), who is also translating the UI
(`fr.lang`, pending); when README.txt changes, tell Wary that the French guide may need the same change.

## Owner
Wary (HoroPC) does not program. He decides WHAT, Claude writes all code. Talk to him in Czech, about behaviour he
can see in the program, with exact click paths. He tests on real hardware: Sony USB-FDU (USB drive), an old PC with
an internal drive + fdrawcmd.sys, and a Greaseweazle.

## Layout
- `src/Core` — all logic, compiled into both exes (drives, formats, file systems, boot disks, i18n, tool setup)
  - `Drives/` Windows (USB/internal), `Fdraw/` (fdrawcmd.sys IOCTLs), `Gw/` (runs gw.exe and parses its output)
  - `App/DeviceFactory.cs` picks Windows / fdrawcmd / Greaseweazle; `App/Repair.cs` repair planning and backups
  - `Analysis/TrackActivity.cs` + `SectorMapModel.cs` feed the live sector map
  - `I18n/en.lang` — English translations; key = the Czech text (`cz = en`, ` \= ` escapes " = ")
- `src/Gui` — WinForms window `DisketteToolkit.exe` (`MainForm`, `Jobs.cs` = all operations, `Dialogs/`)
- `src/Cli` — command line `dtk.exe` (Czech strings, not translated yet)
- `tests/Tests.cs` — own test runner (methods `T_*` run by reflection), simulated devices, `tests/data`
- `third_party/freedos` — GPL boot sector source; `tools/i18n_*.py` — translation helpers
- `dist/` — release ZIPs (gitignored); `tools/package.sh` builds `dist/DisketteToolkit-<version>.zip`
- `tools/capabilities.py` — renders `docs/drives-en.png` / `drives-cs.png` (drive capability table); update its
  rows when features change
- `docs/tests.html` — tester checklist (CZ/EN, saves a filled-in copy), goes into the ZIP as `Testy-Tests.html`;
  update its NEW block (and VERSION) for every release with new features
- `NAVOD.txt` (Czech guide, has the per-version changelog) and `README.txt` (English) go into the ZIP

## Build & check (Linux sandbox)
- `dotnet build src/Gui/Gui.csproj -c Release` (also `src/Cli/Cli.csproj`, `tests/Tests.csproj`); Mono reference
  assemblies via `FrameworkPathOverride` in `Directory.Build.props`
- Tests: `mono tests/bin/Release/net48/AtariFloppy.Tests.exe` — all must pass
- Translations: `python3 tools/i18n_check.py src/Core/I18n/en.lang src/Core src/Gui` — must report 0 missing.
  Every new `Tr.T`/`Tr.F` text needs a line in `en.lang`.
- GUI screenshots: Xvfb + `mono DisketteToolkit.exe --demo --screenshot <scenario>` (scenarios only run in demo mode)
- Version: only `<Version>` in `Directory.Build.props` (read via `AppPaths.Version`)
- Real floppy hardware cannot be tested here — always say what was verified in simulation and what Wary must test.

## Git workflow
- Never push to `main` directly. For every change: new branch `claude/<short-topic>` from `origin/main`, commit,
  push the branch and open a pull request against `main` (English title and description: what changed, what was
  verified, what Wary should test on real hardware).
- **Claude squash-merges its own PRs** (Wary's instruction 2026-11-11; before that he merged them himself):
  `gh pr merge N --squash --subject "<PR title> (#N)" --body-file <PR body + Co-authored-by: Claude … trailer>`.
  gh runs under Wary's account, so the commit on `main` is authored by him and Claude is co-author through the
  trailer. Merge only when the build and tests pass (locally, and on CI once it has finished; never merge a red PR).
  Stacked PRs: merge in order; before the next one, merge `origin/main` into its branch with a normal merge and check
  the result equals the branch (git can duplicate moved code when resolving). Then tell Wary in Czech what was merged
  and what he should test on real hardware. Releases (tag, ZIP, Latest) stay his.
- Never rewrite authorship or history yourself (no force-push, no rebase of pushed branches).
- **Claude signs its work in this project.** Wary's global rule (2026-11-20) forbids any AI signature in all his
  projects; for Diskette Toolkit only he allowed it again (2026-11-21, "jen pro diskette toolkit dovoluji aby ses
  podepisoval"). This exception wins over the global rule and over an empty `attribution` setting. So: end every
  commit message with `Co-Authored-By: Claude <model> <noreply@anthropic.com>`, every PR description with
  `🤖 Generated with [Claude Code](https://claude.com/claude-code)`, and every squash body with the
  `Co-authored-by` trailer. Only #40 (554eee1) went out unsigned, in the one day between the two rules.
- Never add `Claude-Session:` lines or claude.ai session links — the owner does not want them public.
- The GitHub connection in Claude sessions may **append a "Generated by Claude Code" footer with the session link
  when a PR is created**. Right after creating a PR, check the body for `session_`; if it is there, PATCH the body
  with the same text without the session link and check again.
- Release ZIP: `sh tools/package.sh`, send it to Wary; he publishes GitHub releases himself (tag `vX.Y.Z`, labelled
  **Latest**; pre-release only for test builds once a stable version exists).

## Backlog (agreed with Wary, not started)
Ideas taken from Ferriteweazle (github.com/hobbo91/Ferriteweazle) — do them after first real-hardware feedback
with Greaseweazle:
1. **Second pass over failed tracks** — DONE in 0.11.1 (`GwSession.Read`): the first pass reads without retries, the
   second one only cylinders with missing sectors, with retries; the difference tells the weak sectors.
2. **Better Greaseweazle format detection** — read cylinder 0 (both sides) with every gw codec, keep formats
   that find all sectors and rank them by how well sector positions match; today `GwSession.Probe` only tries
   PC/Atari MFM, Amiga and Mac.
3. **Show the `gw …` command** that is run (in the log), optionally with extra user arguments.

From Greaseweazle-EasyRead (github.com/eetume2/Greaseweazle-EasyRead):
4. **One-click quick backup** — no save dialog: straight into the backup folder (`AppSettings.BackupFolder`)
   with an automatic name (like `Backups.SuggestPath`: drive, date, time) and auto-detected format.
5. **Flux first, image second (Greaseweazle)** — read the disk once as flux (.scp), then decode the image from
   that file (`gw convert`); keeps an archival flux copy, less disk wear, and a failed format detection can be
   retried from the file without touching the disk. Do it together with item 2.

Instead of a virtual floppy drive (DiskFlashback already mounts images as drives via Dokany — point users there):
6. **Add and delete files in the image window** — drag files from Explorer into the image dialog (and a delete
   button), write them into .st / .msa / .img via `Fat12Writer` (already used for boot disks) and save the image;
   .adf later. Before any in-place change keep a backup copy of the image (idea from UnifiedFloppyTool).

Requested by users (Old Computer Club, Facebook):
7. **D64 (Commodore 1541) via Greaseweazle** — gw reads and writes D64 (GCR) and D71; add GwFormat + profile.
   Needs a 5.25" drive on the Greaseweazle.
8. **5.25" drives via Greaseweazle** (and internal drive with fdrawcmd.sys): 360 KB / 1.2 MB, 40-track disks in
   80-track drives (double step). Test on real hardware first. Notes (FDC sources, 2026-11-09): a DD disk in a
   360 rpm 1.2 MB drive needs 300 kbit/s — `FdrawDevice.FormatCylinder` always formats DD at 250 kbit/s, so 9
   sectors would not fit; tell the drive type by the revolution time (166 ms vs 200 ms, `IFdc.TrackTimeUs`).
   Ask for the C/H the scan found, not the physical cylinder (`WinFdc.RwParams`; the controller reports "wrong
   cylinder" otherwise). Recognise a 40-track disk read without double step (every other track empty) and say
   so instead of reporting half the disk as bad.
9. **D81 file listing** — 1581 images already read/write as raw images; add a CBM DOS directory reader so the
   image window shows the files (like FAT / AmigaDOS).
10. **SuperCard Pro hardware** — only if a tester with an SCP board is available (a user offered on Facebook);
    the program already handles .scp files, the board needs its own USB protocol. Deferred on purpose (insider
    note, 2026-11-08): the board is rare, its documentation contradicts itself, and other software writes .scp
    files that do not follow it (see 54).

From UnifiedFloppyTool and DiskImageTool (github.com/Axel051171/UnifiedFloppyTool, github.com/Digitoxin1/DiskImageTool):
11. **Open images inside .zip** — downloaded games usually come zipped; open/write the image without unpacking.
12. **Checksums + known-disk identification** — show MD5/SHA-1 of an image; match against TOSEC DAT files
    (Atari ST, Amiga, PC…) loaded by the user to name the disk and say whether it equals a verified dump.
13. **Check a whole folder of images** — FAT/structure check of many images at once, list the ones with problems.
14. **Investigate Windows changes to Atari disks** — verify whether Windows 10/11 still rewrites the boot sector
    (OEM name / serial) or directory entries on FAT12 floppies; if so, warn and offer to undo (an executable
    Atari boot sector has a checksum that such a change breaks). Verify first, then decide. The digipres.org
    Floppy Guide adds: Windows can create "System Volume Information" on a floppy, and USB drives reportedly
    ignore the write-protect tab (unverified) — after a backup check whether such a folder appeared.
From the "Copy That Floppy!" preservation guide, libdsk and fdformat-ng:
15. **Combine several reads into one image** — read a bad disk several times (other settings / another drive) and
    take the good sectors from each read; extends item 1. RIDE ("Apply patch") merges good tracks from several
    drives the same way and warns that the merge is not transactional — write the result into a new file.
16. **Archive log next to each backup** — a small .txt beside the image: date, drive, controller, settings,
    retries, bad sectors, checksums. Also (Code4Lib article 11986, digipres.org): write-protect tab state,
    checksum computed right after the read, keep an image with bad sectors and list where they are, optional
    per-sector status as CSV (like FluxEngine `--decoder.write_csv_to`).
17. **Head cleaning** — offer `gw clean` (Greaseweazle) with a cleaning disk; useful for drives after years in storage.
18. **Extended DSK (Amstrad CPC / PCW / ZX Spectrum +3)** — read/write the EDSK/CPCEMU `.dsk` format (header
    "MV - CPC" / "EXTENDED CPC DSK"; today `.dsk` is treated as a raw MSX image) and list CP/M files.
19. **Sector skew when formatting (fdrawcmd.sys)** — shift the sector order between tracks so reading is faster
    (like Atari Twister formats); low priority.

From the overnight research of old and modern floppy tools (report "Inspirace z disketových nástrojů", 2026-10).
Wary's direction: drives and disks are no longer made, so **diagnosing drives/disks and helping repair drives
comes first** (items 20–26), then understanding disks (27–33), then image work (34–40). Boot-sector virus
recognition was rejected (signature databases are dead, homebrew boot sectors are what matters today).
Drive diagnostics and repair help:
20. **Drive speed (RPM) test** — "Test drive" button with live RPM, min/max/wobble and a verdict (target 300/360,
    ±2–3 ok; wobble 0.1–0.3 = healthy belt) so the user can turn the speed trimmer while watching it
    (1541 Speed Test, DrawBridge, SAMdisk `rpm`). Greaseweazle: `gw rpm` (check `gw --help`) or index times in
    .scp; fdrawcmd.sys: timed scan track time (verify); USB drives: not possible. Also log RPM after each gw read.
21. **Dirty head or damaged disk?** — after repeated reads compare where errors were: moving errors = clean the
    head (offer item 17), errors always at the same place = damaged surface (nibtools / pagetable.com).
22. **Head service mode** — buttons "head to track 0 / last track / sweep" for cleaning and lubricating the rails;
    also a track-0 sensor, index, write-protect and disk-change sensor check (fdrawcmd / Greaseweazle).
23. **Drive profiles** — remember per drive: last track, measured RPM, double step, note ("head cleaned 10/2026")
    (Applesauce).
24. **Extra erase before write** for old disks (DrawBridge; Greaseweazle `gw erase`).
25. **Smart write** — write without formatting, format only tracks where the write fails (CopyQM SMART).
26. **Error reason in the sector map** — hover a red track: "sector missing", "data CRC", "no header",
    "verify failed", with a legend (X-Copy error codes).
Understanding and rescuing disks:
27. **Track layout listing** — per track: sector IDs (C/H/R/N), order, deleted marks, duplicates, gaps; warn
    "non-standard track, probably copy protection — back up as flux (.scp)"; Amiga "non-DOS disk" label instead
    of "bad disk"; text export/print (AnaDisk, ProCopy ANALYZE, SAMdisk scan, CPCDiskXP). fdrawcmd / Greaseweazle.
    Deleted marks: Read Data with SK=0 reads such a sector and then ends normally without reading on (SMSC
    FDC37C78 datasheet, table 22); `WinFdc.Read` now turns a short transfer into an error so the caller reads
    sector by sector. Next step: read them with READ DELETED DATA and report "deleted mark", not "bad".
28. **Weak-sector rebuild by statistics** — read a bad sector many times (up to hundreds), vote each byte/bit and
    check the CRC (SpinRite DynaStat). fdrawcmd returns sector data even with a CRC error; Greaseweazle can use
    many revolutions. Extends items 1 and 15. Large and uncertain — prototype first.
29. **Move a weak sector's data to a free cluster** and mark the old cluster bad in the FAT (AnaDisk Repair → Move)
    — only on an image or a copy, never in place on the original (lesson from Amiga Disk-Doctor).
30. **Flux histogram per track** — click a sector-map cell → timing histogram from the saved .scp ("sharp peaks =
    healthy track"), guess the encoding of an unknown disk; scatter plot later (KryoFlux, FluxEngine). Builds on 5.
31. **Compare two images / an image with a disk** — list differing sectors and the files they belong to (ImageDisk,
    Aaru, DirMaster); "check finished copies" mode reads only.
32. **Undelete and "save everything readable to a folder"** for FAT images (later Amiga OFS/FFS); always into a
    folder, never onto the original (Norton UnErase, AnaDisk, DiskSalv).
33. **Sector viewer (hex + text)** with search across the whole disk incl. free space and "next sector of this
    file"; editing later (AnaDisk, DirMaster, Disc Doctor). Plus **file map**: click a file → its sectors light up
    in the map; FAT map with free/used/bad/cross-linked clusters (Copy II Plus, DirMaster).
Copying and images:
34. **Gotek USB stick wizard** — pick the stick and target machine, copy images as `DSKA0000_name.ext`, write
    `FF.CFG` and `IMG.CFG` for odd geometries, print a slot list, warn about HxC mode (FlashFloppy wiki). No drive.
35. **Disk → disk copy and "more copies"** — read the master once, then "insert next blank disk" with a sound,
    new serial number per copy, optional refusal of a master that is not write-protected (CopyQM, FCopy Pro).
36. **Copy used sectors only** (FAT/bitmap) — faster writes and less wear; warn that backups then lack deleted
    files (Teledisk DOS Allocated, CopyQM QUICK).
37. **New image formats** — DiskCopy 4.2 (Mac, with data/tag checksum check), TR-DOS .trd/.scl (Spectrum/Beta
    clones), D88 container (PC-98/X68000, existing profile), MGT listing (existing SAM profile).
38. **DMS import (Amiga)** — open .dms as ADF, show the embedded text, warn on bad/password DMS. Extends item 11.
39. **2M / extra-capacity formats** — read existing 2M disks (up to 1886 KiB on HD) and possibly create them
    (fdrawcmd.sys); low priority, non-standard disks only readable with the 2M driver elsewhere.
40. Small extensions: create image from a folder and keep ADF comments/protection bits (item 6); several outputs
    from one flux read and replaying analysis from .scp (item 5); JSON metadata and directory export with MD5
    per file (items 12, 16); Applesauce-style sector source colouring (item 15).

From FluxForge (github.com/freemchr/fluxforge, MIT, Greaseweazle-only GUI, released 2026-10-14):
41. **Verify a disk against an image** — extends 31: read the disk, compare sector by sector, tell "differs" from
    "unreadable" and from "image has no data there"; one click after a write ("Verify against this image").
42. **Disk library** — every backup goes into a catalogue automatically: SHA-256, date, drive, result, plus the
    user's title, system, condition (good / worn / damaged), tags and notes; search; "check files" re-hashes images.
    Combine with 16 (archive log) and 12 (checksums).
43. **USB bandwidth test** (`gw bandwidth`) in drive diagnostics — tiny.
44. **Wrong-format warning** — when a disk holds sectors the chosen / detected format does not define (e.g. an
    Atari 10-sector disk read as 720 KB), say so and suggest the right format instead of silently dropping data.
45. **Never present an incomplete backup as finished** — a cancelled or failed read is saved with "(INCOMPLETE)"
    in the file name (or not kept), never under the normal name.

Own ideas (not seen in any researched tool), agreed with Wary 2026-10-16:
46. **"Disk is falling apart" alarm** — errors growing with every repeated read → stop at once (flaking / mouldy
    coating destroys disk and head). `MediaChecks.IsDeteriorating`.
47. **Warm-up test** — RPM for N minutes, half-minute averages, drift start→end (belt slipping only when warm).
48. **Step accuracy test** — tracks 10/40/70 approached from outside and from inside; ID cylinder must match.
49. **Side comparison** — repeatedly worse side across disks = dirty/worn head of that side (from read history).
50. **Drive × disk cross-check** — same disk bad in two drives = disk; almost every disk bad in one drive = drive
    (read history, `App/ReadHistory.cs`, history.csv next to settings; disk identity = boot sector hash).
51. **Disk grade A/B/C** after a write test (`MediaChecks.Grade`); later also from flux histogram spread.
52. **Repair format via Greaseweazle** (agreed with Wary 2026-10-17) — the fdrawcmd repair format adds a spare F0
    sector; gw cannot, but a custom diskdef can set `gap4a` / `gap1` per track (checked in gw `codec/ibm/ibm.py`),
    shifting all sectors so the bad spot falls into a gap. Locate the bad spot from flux (dropout position, see
    `FluxRescue.DropoutShare`) and compute the shift instead of trying blindly; write + verify per track. HD tracks
    have little slack (~500 B) — smaller gap3 needed; DD has more. Prototype and test on real disks first.

From an insider note on floppy controllers (Wary, 2026-11-08): KryoFlux streams are the archival mainstream,
.scp files from other tools often break the spec, Greaseweazle is the most widespread and open board, and timing
on internal drives with fdrawcmd.sys is guesswork, so that path stays for reading and diagnostics (no new
timing-sensitive writing tricks there). Applesauce (closed, needs an account) and Pauline (formats not settled)
are out of scope.
53. **Open KryoFlux stream sets** — a folder of `trackNN.S.raw` files (one per track and side) as a flux source
    for flux rescue, the histogram and conversion to an image. `gw convert` lists `.raw` (KryoFlux stream) among its
    formats, so the first step can be gw converting to .scp; an own reader later. Careful: index and flux blocks are
    interleaved in the stream in no fixed order, so the parser must place index marks by stream position.
    Aufit (see 84) reads KryoFlux streams too, which shows they are common for Atari; write the reader from the
    KryoFlux stream documentation, not from Aufit (no licence).
54. **Tolerant .scp reading** — accept .scp files that bend the spec (wrong header flags, odd track offsets, a
    revolution count that does not match the data, missing checksum) and report each oddity in the log as
    "non-standard file: …" instead of failing or silently reading garbage. Collect sample files from users first.
55. **Talk to Greaseweazle directly** (long term) — the USB serial protocol is open and simple, so the program
    could drive the board without gw.exe (no Python bundle, faster start, live progress). Only after the gw.exe
    path is proven on real hardware; keep gw.exe as the fallback.
56. **"Report for forum" button** (agreed with Wary 2026-11-08) — copies a plain-text summary to the clipboard:
    program version, Windows version, drives found, the controller type and data rates (`IFdc.Description`,
    e.g. "Intel 82077AA, rychlosti 250K/300K/500K/1M" — decides whether 11 sectors work), gw.exe version and
    firmware, the last job's outcome and the
    end of the log. Replace the user's home folder in paths with `%USERPROFILE%`; no e-mail, no PC name. Goal:
    testers send hardware feedback with one paste (Facebook, forums, GitHub Discussions).

From FDC programming sources and archivists' guides (read 2026-11-09: OSDev wiki "Floppy Disk Controller" via
archive.org, ardent-tool.com "Programming Floppy Disk Controllers", SMSC FDC37C78 datasheet, Code4Lib Journal
article 11986, iPRES 2024 guide "Reading obscure floppy disk formats", digipres.org "The Floppy Guide"). Most of
the register-level material is handled by fdrawcmd.sys. Facts worth keeping: Recalibrate issues at most 79–80
step pulses, so heads beyond track 79 need a second one (`FdrawDevice.Seek` does that since 2026-11-09); the OSDev
gap values for 21 sectors are swapped against Linux — `FdrawDevice.Gap3` follows Linux, do not "fix" it from OSDev.
57. **Rescue sectors with a damaged header via Read Track** — the controller's Read A Track reads every data field
    from the index on and keeps going over ID/data CRC errors (FDC37C78 datasheet), so it can return data of
    sectors that Read Data cannot find. fdrawcmd.sys has a read-track IOCTL. Add to "Rescue a bad disk";
    prototype and test on a real damaged disk first. Group 3.
58. **Gentle start for a suspicious disk** — digipres.org: test a few middle tracks first, tracks 0–1 hold the
    directory. Optional "careful" mode: read a middle track before touching track 0 and stop at once when errors
    grow (with 46). Group 3.
59. **Better "no index pulses" hint** — today: "is a disk inserted? otherwise faulty sensor or motor". Add the
    common causes from digipres.org: ribbon cable reversed (red stripe = pin 1; the drive LED then stays lit),
    and for Greaseweazle a charge-only USB cable (the drive looks dead). Tiny, group 1.
60. **Reference disks** — remember one or more known-good disks per user ("this is my test disk"); when such a
    disk reads worse than before, suggest cleaning the head. Several disks, because they wear too (iPRES guide).
    Extends 21 and 50.
61. **NAVOD chapter "Before reading an old disk"** — look at both sides through the window; mould or stains =
    do not insert (mould residue damages the head and later disks); stop at once when the drive squeals; clean
    the head after a suspicious disk; clean even a "working" second-hand drive; nudge the head before the first
    power-up; a blank disk in the drive for transport. Then README.txt and the French LISEZ-MOI.txt too.
    Also: an HD disk with the density hole taped over works as 2DD, but the data on it does not last (RIDE FAQ).

From more rescue and imaging sources (2026-11-09: Cohen's 27.pdf, all.net FloppyRecovery, ImageDisk, OmniFlop,
scarybeast blog, retrocomputing StackExchange 7844, Fluxfox; RecoveryWhiskers only its README — its author asks
that the project not be fed to LLMs, so do not read its code):
62. **IMD (ImageDisk) open / save** — public-domain format that keeps per-sector status (normal, deleted mark,
    data error, unavailable, compressed) and the cylinder/head maps of each track, so a damaged or protected
    disk survives as it is. DTK already parses IMD internally (`GwSession.ImdTracks`). TD0 (Teledisk) later.
    Extends 37. Asked for by a user on a forum after 0.10 (2026-11-10).
    ImageDisk source (2026-11-12): Dave Dunfield (DaveDDS), the author of ImageDisk, answered Wary on the forum
    that he has always made the source available and encourages others to use it for other preservation tools.
    Licence, read 2026-11-21 in the source archive (00README.TXT): the source is NOT open source and NOT GPL,
    personal use only; its ideas and algorithms may be used in our own software without restriction; the source
    or significant portions of it must NOT be distributed. The IMD file format specification is public domain.
    So: write DTK's own C# from the format description and the algorithms, never copy his code into the repo
    (DTK is GPL-3.0), never commit his files, and link to his site instead. The code is C for his own Micro-C/PC
    toolset plus assembly for direct hardware access; do not port the assembly. Credit him in the About window,
    README and the docs. Downloaded 2026-11-21 with Wary's permission, outside the repo, in
    `..\imagedisk\` (imd120 = program and IMD.TXT documentation, imd120-source = source incl. TESTFDC.C and
    TD0NOTES.TXT, testfdc). The programs are DOS .COM files that access the controller directly: do not run them.
    His site asks not to link below its main page (dunfield.classiccmp.org); the "Disks/Software Images" section
    has 600+ .IMD images of many systems (SD, DD, mixed density, odd sector sizes). The site says they are for
    backup/recovery only and that downloading means you hold a licence for the software on them, so ask Wary
    before downloading any. Never put them in the repo or in CI. Downloaded with Wary's OK (2026-11-21):
    `..\imagedisk\images-atarist\` (Atari ST TOS system disk and two language disks; MFM, 9 x 512 B, all
    sectors good: STTOS and STLANG1 single-sided 360 KB, STLANG2 double-sided 720 KB in MS-DOS format). Good
    for a first test of IMD open; no FM or mixed density in them. His IMDA (analyser) and IMDV (viewer) show an
    image's format; use their source as the reference to check DTK's results.
63. **Repair lost flux transitions guided by the CRC** — weak bits only lose transitions, never create new ones
    (Cohen): where a gap is too long, try inserting the missing transition and keep the variant whose CRC
    matches. False matches grow beyond 4–6 changes per sector (scarybeast), so allow only a few and mark the
    sector "unverified" in the log. Extends 28; experimental, group 11.
64. **Move the head away between rescue retries** — Cohen: track 0 and back between attempts, so the head
    settles anew. `Rescue.RetryMissing` retries in place today (default 30 tries, max 500). Small, group 3.
65. **Controller capability test** — like TESTFDC / OmniFlop test formats: which data rates, sector sizes
    (128 B), FM and Read Track this controller handles; show the result in Drive diagnostics. fdrawcmd.sys only.
    TESTFDC.C is in the ImageDisk source archive, which its author lets us use (see 62).
66. **"Send fingerprint" for an unknown format** — plain-text summary of geometry, sector IDs, sizes and
    encoding to the clipboard, plus a guess of machines that used such a geometry. Extends 56.
67. **Readable text from an unknown image** — list the ASCII strings (titles, copyright, names) even when no file
    system is recognised. Extends 33.
68. **Antivirus in the "drive in use" message** — en.lang line "is in use by another program (e.g. Explorer…)"
    names only Explorer; an antivirus scanning a freshly inserted disk does the same. Tiny, group 1.

From RIDE (Tomáš Nestorovič, nestorovic.eu/ride; public README, FAQ and changelog only — the author closed the
source because of AI programming bots and states that no AI is used in RIDE: never fetch or read RIDE code, old
versions included; if Wary contacts him, say openly that DTK is written by Claude) and his MDOS2PC:
69. **Mine a bad track until a goal is met** — read one track again and again until every sector is healthy or
    the user stops it, with a live sector map; meanwhile the user may press the disk gently or nudge it. RIDE
    calls it mining. Extends 1, 15 and 64; group 3.
70. **Track range dialog when the disk differs from its boot sector** — three choices: as the boot sector says
    (for emulators), up to the last used track (faster, enough for own data), everything incl. extra tracks
    (copy protection). Extends 44; group 6.
71. **Each error message says what follows from it** — e.g. "the backup continues, the sector is filled with
    zeros; file X will be damaged". With 26 and 45.
72. **Choice on a bad sector: Retry / Accept / Abort** — formats that cannot store an error (.st, .img) can only
    accept with filler bytes: say so and list the sector in the log (16, 45). RIDE dropped "Accept" for raw
    images for this reason.
73. **Full track analysis as an option** — hidden sectors, data in the gaps, unformatted areas, fuzzy areas.
    Slow on the internal drive (every track is scanned), so off by default. Extends 27.
74. **Archive flux raw** — save flux for archiving without jitter or other corrections; correct only when
    decoding (RIDE's KryoFlux stream advice). With 5 and 53.
75. **Internal drive extras (fdrawcmd.sys)** — "prefer relative head moves" (after an interrupted command the
    controller resets and recalibrates on absolute seeks), motor off, measuring drive latencies, real-time
    priority when the drive lags. Low priority, group 11.
76. **Flippy disks** — side B read from the other side runs in reverse, offset by 8 tracks, and needs a second
    index hole. Note only, group 11.
77. **MDOS 1.0 (Didaktik) disks** — RIDE and MDOS2PC say they are "normally unreadable on PC", without saying
    why. Find out with a real disk on Greaseweazle before planning (Czech/Slovak users). MDOS2PC also shows the
    format found in the boot sector (e.g. "16x10") for confirmation and lets the user override the track count
    (41 for a 40-track disk in an 80-track D80 drive). Extends 8 and 37.

From STIMAGE / ATARISTIMAGE (github.com/flindholm-lab/ATARISTIMAGE, MIT, Lazarus; Atari .st/.msa/.dim file
manager) and the same author's browser "Atari ST Floppy Image Toolkit GEM" (GPL-3.0), read 2026-11-11 (READMEs).
Write own code; credit the idea in README. Not taken: packer detection/depacking, Atari picture viewer, YM player,
ROM splitter, boot-sector virus scanner (rejected earlier).
78. **Repack files into a standard 720 KB disk** — many Atari images are 800/880 KB (10/11 sectors, 82 tracks)
    and USB drives cannot write them. When the files fit (≤ 711 clusters, ≤ 112 root entries), build a fresh
    720 KB image with the same files (`Fat12Writer`) and write that; offer it in *Write image to disk* on a USB
    drive, also for single-sided and HD images whose files fit. Refuse or warn when the disk is not "files only":
    executable boot sector (own loader), data outside FAT chains, copy protection. Group 8.
79. **Disk catalogue export** — per image: geometry, label, serial, boot sector state ($1234 checksum), used /
    free space, and every file with size, attributes, date and a checksum; as text, CSV, JSON and HTML. Works for
    one image and for a folder (with 13). Extends 40 and 42.
80. **Batch convert / extract** — for a whole folder (and .zip inside): convert .st ⇄ .msa ⇄ .dim, or extract
    each image's files into its own subfolder or .zip. Extends 13 (folder check already walks folders and zips).
81. **Run in an emulator** — button in the image window: open the image in Hatari (Atari) or WinUAE (Amiga)
    when the user has set the emulator's path; quick check that a backup really boots. Small.
82. **Undelete inside the image** — today *Rescue files…* recovers deleted files into a folder; also restore a
    deleted file in place: ask for the lost first letter, check the clusters are still free, rebuild the FAT
    chain, with the usual backup copy of the image first. Extends 6 and 32.
83. **Cluster map and hidden files** — STIMAGE shows a cluster map (hover = which file) and marks hidden files;
    take it as a model for the file map of 33, and show the hidden attribute in the image window's file list.

From Aufit (github.com/DrCoolzic/Aufit, "Atari Universal FD Image Tool", C# WPF, by DrCoolzic of info-coach.fr,
an expert on Atari copy protections and the Pasti .STX format), read 2026-11-11: README, Release.txt and the file
list only. The repository has NO licence (all rights reserved): never read or reuse its code, ideas only. It does
not drive hardware; it analyses .scp / KryoFlux .raw flux, detects protections and converts to .STX / .ST / .MSA,
also in batch (command line: -save_image, -protections, -disk_view). If Wary contacts the author, say openly that
DTK is written by Claude. Not taken: write splice detection, playing tracks as sound.
84. **Hand protected Atari disks over to Aufit** — after a Greaseweazle flux backup (.scp) of an Atari disk that
    looks protected, offer "Convert to .STX in Aufit" when the user has set Aufit's path (run it with the .scp),
    otherwise say that emulators need .STX and Aufit makes it. Own STX writing is out of scope. Small.
85. **Copy protection, not damage** — some games have weak bits on purpose (Dungeon Master, Chaos Strikes Back…):
    the data differ on every read. Rescue a bad disk and Rescue sectors from flux treat them as damage today. Tell
    a deliberate weak area from a damaged one (same spot on every revolution and every drive, typical sectors) and
    say "probably copy protection, not damage — keep the flux backup (.scp)" instead of retrying. Extends 27 and 28.
86. **Name the protection in the track layout** — from flux (.scp) or the fdrawcmd scan: long / short sectors
    (±4 %), sector without ID, data over the index, no-flux areas, invalid sync marks, hidden data in gaps,
    duplicate IDs; one plain sentence per track ("track 79: long sector — copy protection"). Extends 27 and 73.
87. **Unformatted track by entropy** — measure how random a track's content is (Shannon entropy) to tell a track
    that was never written from a damaged one; sharpens the rescue advice ("nothing was ever there" vs "signal
    gone", `FluxRescueResult.Advice`). Small.
88. **Whole-disk picture** — both sides drawn as circles (tracks, sectors, bad spots, protections), saved as an
    image for forums and archives. Cosmetic, low priority, group 11.

Next release 0.11 (chosen by Wary 2026-11-29: groups A + B + C of the "next version" options).
Hardware feedback on 0.9 diagnostics and 0.10 quick backup is still missing, so 0.11 is mostly work that can be
checked without a drive; reading bad disks (group 3) and Greaseweazle flux first (group 4) wait for 0.12.
One PR per step, in this order:
1. **A: ImageDisk** — 62: open .imd in the image window (files, checksums, per-sector status in the sector
   map), save any image or a read as .imd (bad / deleted sectors stay marked instead of zero-filled), write
   .imd to a disk (test on hardware). Credit Dave Dunfield (About window, README, NAVOD). TD0 (Teledisk) only if
   it stays small. Test with the Atari ST images in `..\imagedisk\images-atarist\` locally and with images
   DTK writes itself in CI (never his images in the repo).
2. **B1: Look inside a disk** — 33 sector viewer (hex + text) with search over the whole disk incl. free space,
   file map / cluster map (hover = which file, free / used / bad / cross-linked), 83 hidden files marked in the
   file list, 67 readable text from an unknown image.
3. **B2: Compare and check** — 31 compare two images (differing sectors and their files), 41 verify a disk
   against an image (one click after a write; test on hardware), 44 wrong-format warning.
4. **C: Atari helpers** — 81 run in an emulator (Hatari / WinUAE path in settings), 80 batch convert a folder
   (.st / .msa / .dim), 82 undelete a file inside the image (backup copy first), a "write-protect a valuable
   disk before a backup" tip (from the forum talk with Dave, 2026-11-12).
5. **Release prep** — version, NAVOD changelog, README, tests.html NEW block; the release itself is Wary's.
Status 2026-11-29: steps 1–4 done and squash-merged (PRs #43, #44, #45, #46); release prep PR in progress
(version 0.11.0, NAVOD / README.txt / README.md, tests.html NEW block; the 0.10 groups moved to the Whole program tab).

Next release 0.10 (chosen by Wary 2026-11-08: groups A + B + D of the "next version" options, plus 56).
One PR per step, in this order; no hardware risk except where noted:
1. **Backup with a record** — 4 one-click quick backup, 16 archive log next to each backup, 12 checksums
   (MD5 / SHA-1 / SHA-256 in the log and the image window; TOSEC matching later), 45 "(INCOMPLETE)" in the
   name of a cancelled or failed backup, 3 `gw …` command in the log. Quick backup reads a real disk: test on
   hardware.
2. **Images from the internet and Gotek** — 11 open images inside .zip, 38 DMS import (Amiga), 34 Gotek USB
   stick wizard (no drive needed).
3. **Editing images** — 6 add / delete files in the image window (FAT first via `Fat12Writer`, backup copy of
   the image before any change; .adf later), 32 undelete + "save everything readable to a folder" (FAT),
   13 check a whole folder of images.
4. **56 Report for forum** button.
Status 2026-11-10: steps 1–4 and 38 DMS done and squash-merged into main (PRs #28, #29, #30, #32, #33, release
PR #31), all in 0.10. DMS tests use two public-domain games from the IF Archive (CI downloads them).
Outside the code: GitHub Discussions enabled 2026-11-08; README / NAVOD link to it since 0.10.

Order of work (proposed to Wary 2026-10-13; groups = one release each, by importance x ease):
1. **Drive diagnostics** — 20 RPM, 22 head service + sensors, 17 head cleaning, 23 drive profiles.
   DONE in 0.9 (waiting for real-hardware feedback), plus first parts of 21 (repeated track read with a
   dirty-head / damaged-disk verdict) and 27 (track layout listing, fdrawcmd.sys only). Code: `Core/Drives/Diag`,
   `Analysis/TrackLayout.cs`, `Gui/Dialogs/DiagDialog.cs`. Not yet: layout via gw.
   Test build 2 of 0.9 added: 26 error reasons in the map (`Drives/SectorErrors.cs`), 30 flux histogram
   (`Formats/ScpFile.cs`, `Analysis/FluxHistogram.cs`, GW + .scp files), 43 USB bandwidth, RPM after each gw read,
   and own ideas 46–51, plus "Rescue a bad disk" (`App/Rescue.cs`, `Jobs.RescueDisk`): retries per missing sector,
   state in `<image>.rescue.txt`, continuing in another drive reads only missing sectors (= first version of 15),
   and experimental bit voting from bad reads (first version of 28, fdrawcmd only — `IFdc.ReadRaw`; whether
   fdrawcmd.sys returns data on a CRC error is NOT verified). Still open: revolution comparison, 28 via flux.
   Real .scp samples (Wary, GW V4.1, 2026-10-16; healthy HD disk + damaged HD disk, 5 revs): a Python prototype
   MFM decoder (simple PLL, sync 0x4489, CRC) decoded all 2880 sectors of the healthy disk in every revolution.
   Damaged disk: 86 sectors missing (tracks 7–9 both sides: coating/signal gone, up to 30 % of the track without
   flux; tracks 78–79 side 1); trying several PLL settings rescued 10 of them. Naive bit voting rescued NONE —
   after the first bit slip every later byte differs, so voting needs resync (MFM clock bits) per copy first.
   The fdrawcmd vote likely has the same problem. Histogram thresholds were recalibrated from these files.
   Test build 3: "Rescue sectors from flux" — own MFM decoder `Formats/MfmDecoder.cs` (nominal cell 1/2 µs,
   9 PLL variants for incomplete tracks) + `App/FluxRescue.cs` (several .scp files combined, geometry guessed
   from sector IDs, result = image + RescueState sidecar); GUI: image window of a .scp → "Záchrana sektorů…"
   (`Dialogs/FluxRescueDialog.cs`, `Jobs.RescueFromFlux`). On Wary's files: healthy 2880/2880; damaged NEC 2806,
   Samsung 2808, together 2808/2880; the two drives' overlapping sectors were byte-identical.
   Rescue advice ("can another drive help?"): flux rescue classifies each missing sector — Weak (data with bad
   CRC seen), HeaderOnly, Unreadable (track has signal), NoSignal (≥5 % of track time in gaps > 6 cells) —
   `FluxRescueResult.Advice`; drive rescue counts sectors whose last error was CRC (23). gw probe trims tracks
   beyond the FAT size from the boot sector (`GwSession.TracksOfFileSystem`; a 1.44 MB disk read as 81 tracks).
   Known limit: read history identifies a drive by its Id (COM port for Greaseweazle), so different drives on one
   Greaseweazle — and one drive on two PCs — are not told apart (items 49/50); needs a user-chosen drive name.
2. **Backup with a record** (small, no hardware risk) — 3 gw command, 4 quick backup, 16 archive log,
   12 checksums (TOSEC matching after), MD5 directory export from 40, 45 incomplete backups, 43 bandwidth test;
   42 disk library builds on it (maybe its own release).
3. **Reading bad disks** (after Greaseweazle feedback) — 1 second pass, 15 combine reads, 21 dirty head vs
   damaged disk, 26 error reasons in the map. Plus 52 repair format via Greaseweazle.
4. **Greaseweazle flux first** — 5 flux then image, 2 format detection, outputs/replay from 40,
   53 KryoFlux streams, 54 tolerant .scp. 55 direct Greaseweazle access much later.
5. **Gotek stick wizard** — 34.
6. **Understanding a disk** — 27 track layout (fdrawcmd scan already used), 33 file map + sector viewer,
   31 + 41 compare images / verify a disk against an image (move earlier if testers ask), 44 wrong-format warning.
7. **Editing images** — 6 add/delete files + image from folder, 11 zip, 13 folder check, 32 undelete,
   14 Windows changes investigation.
8. **Copying and writing** — 35 more copies, 36 used sectors only, 25 smart write, 24 extra erase.
9. **More platforms and formats** (when users ask / hardware available) — 9 D81 listing, 18 EDSK, 37 formats,
   7 D64, 8 5.25" drives (38 DMS done in 0.10).
10. **SuperCard Pro** — 10, in parallel whenever the tester (Winnipeg, evening messages) is ready.
11. **Experimental / low priority** — 30 flux histogram, 28 statistical rebuild, 29 move weak sector,
   19 skew, 39 2M.

Principle (shared with UFT): never show something as verified when it was not checked — say "not verified".

## Licence
GPL-3.0 (`LICENSE`). The embedded FreeDOS boot sector is GPL-2.0-or-later. FreeDOS kernel, gw.exe and fdrawcmd.sys
are downloaded at runtime, never bundled. MS-DOS comes only from the user's own `diskcopy.dll`.

## Coding guidelines
(after Andrej Karpathy's observations on LLM coding pitfalls — github.com/multica-ai/andrej-karpathy-skills, MIT)
Caution over speed; for trivial changes use judgment.

1. **Think before coding.** State assumptions. If a request can be read two ways, name both and pick one with a
   reason, or ask when a wrong guess is costly. Say what is unclear instead of guessing. Propose simpler approaches.
2. **Simplicity first.** Minimum code that solves the request. No speculative features, unrequested settings,
   single-use abstractions, or error handling for impossible cases.
3. **Surgical changes.** Touch only what the task needs; match existing style; don't refactor working neighbours.
   Remove only what your change made unused; mention other dead code instead of deleting it.
4. **Goal-driven execution.** Turn tasks into verifiable goals (reproduce a bug with a test, then fix it). For
   multi-step work, plan with a check per step and loop until checks pass. Report honestly what was verified.
