Diskette Toolkit 0.11.1
======================

Read, write, format and test floppy disks and disk images for the Atari ST and many
other 3.5" systems (PC, MSX, Mac, Amiga, Amstrad PCW, MINIX, Linux, ...) on
Windows 10 / 11 (7 SP1 and 8.1 with .NET Framework 4.8 installed). Inspired by the
Atari program FastCopy. No installation needed — only .NET Framework 4.8, which is
part of Windows 10 and 11.

Project page, downloads and bug reports: https://github.com/Warysek/DisketteToolkit
Questions, ideas and test results: https://github.com/Warysek/DisketteToolkit/discussions
Support development (voluntary donation): https://ko-fi.com/wary

Files in the ZIP:
  DisketteToolkit.exe        window (GUI), English or Czech — switch in the top right corner
  dtk.exe                    command line (Czech only for now)
  README.txt                 this file (English)
  NAVOD.txt                  full guide in Czech
  LISEZ-MOI.txt              guide in French (thanks to Frederic, github.com/fsagez)
  Drives-EN.png              which drive can do what (Mechaniky-CZ.png = the same in Czech)
  Testy-Tests.html           test checklist for testers — open in a browser, fill in, save
  licence/                   GNU GPL v3 and the FreeDOS boot sector licence

Start: unzip everything (including DisketteToolkit.exe.config), double-click
DisketteToolkit.exe and allow administrator rights (needed for direct drive access).
Try it without hardware:  DisketteToolkit.exe --demo   (simulated drives)

Supported drives
  USB floppy drive       standard PC formats only (640 KB, 720 KB, 1.44 MB)
  Internal drive + fdrawcmd.sys (simonowen.com/fdrawcmd)
                         also Atari 800-900 KB (10/11 sectors, up to 84 tracks),
                         DMF, 128-1024 byte sectors, step rate
  Greaseweazle (gw.exe from github.com/keirf/greaseweazle/releases, put it into
  a "greaseweazle" folder next to the program)
                         everything incl. Amiga, Mac GCR, flux backups (.scp/.hfe)
                         and writing IPF/SCP/HFE with copy protection

Add-ons are downloaded by the program itself (internet needed):
  Greaseweazle: select it as the drive → "Download Greaseweazle Host Tools"
    (latest gw.exe from GitHub incl. CAPSImg.dll, into the program folder),
    later Settings → Greaseweazle → update gw.exe or the device firmware.
  Internal drive: "Install the fdrawcmd.sys driver" downloads the author's signed
    FdInstall.exe from simonowen.com, checks the signature and runs it.
    The driver dates from 2010; Windows 11 Memory integrity may block it.
  Command line: dtk install gw | dtk firmware GW | dtk install fdrawcmd

Boot disks ("Boot disk..." button, or dtk boot ...):
  FreeDOS (downloaded once from the official FreeDOS 1.3 repository, GPL),
  MS-DOS taken from your own Windows (diskcopy.dll, like the old "Create an MS-DOS
  startup disk"), Amiga bootblock ("install", KS 1.3 and 2.0+), Atari ST disk that
  autostarts a program from the AUTO folder, and RawWrite of ready-made images.
  The FreeDOS boot sector is assembled from FreeDOS boot.asm (GPL, see third_party).

Batch backup ("Batch backup..." button): back up a box of disks one after another into
numbered images (disk-001.st, disk-002.st, ...); a disk that wasn't swapped is detected.
Quick backup ("Quick backup" button): no save dialog, the disk goes straight into the
backup folder (Settings) with a name from the drive and the time.
Every backup gets a record next to the image (disk.st.log.txt): date, drive, how it was
read, format, sectors that could not be read, and MD5 / SHA-1 / SHA-256 checksums. A backup
with unreadable sectors is saved as "disk (INCOMPLETE).st", never under the normal name.
Drag an image file from Explorer onto the window to open it.
Images inside a .zip (as games are usually downloaded) open directly in Open image...,
Check and repair image, Convert format... and Write image to disk; when the archive holds
several disks, the program asks which one.
Amiga .DMS archives (Disk Masher) open like .adf: Open image..., Convert format... to .ADF,
Write image to disk (Greaseweazle only) and Gotek USB stick (converted to .ADF). A damaged
archive loads with a warning listing the missing tracks; password-protected DMS is not supported.

Gotek USB stick ("Gotek USB stick..." button, FlashFloppy firmware): copies images to a USB
stick as DSKA0000_name.st, DSKA0001_... (the number is the slot on the Gotek display, new
images go after the ones already there), converts .MSA and .DIM to .ST and .DMS to .ADF,
writes FF.CFG for PC (interface = ibmpc), MSX (host = msx) or a 3-digit display
(nav-mode = indexed), describes odd geometries in IMG.CFG and saves slot-list.txt with all
slots on the stick.

Editing images (FAT12 - Atari, PC, MSX; .st, .msa, .dim, .img): in the Open image... window
use "Add files..." or drag files and folders from Explorer; "Delete" removes the selected
files. Before the first change a copy of the original is saved as "name (before edit).st".
Deleted files are listed in grey. "Rescue files..." saves everything readable, including
deleted files that were not overwritten yet, into a new folder with a _rescue.txt report.
Files get their long name when the disk has one (Windows disks), otherwise the 8.3 name.
"Check a folder of images..." checks every image in a folder (subfolders and .zip files too)
and lists the ones with problems.

ImageDisk (.IMD): open (also inside a .zip), with the comment under "Text in the archive" and
a warning for sectors that are not normal. Save any image, backup or rescue as .imd (choose
ImageDisk in "Save as type"); unreadable sectors are stored as "unavailable", not as zeros.
Write image to disk also takes .imd (a PC controller cannot write data errors, so such sectors
are written as normal ones; the log says so). The IMD format is by Dave Dunfield, the author of
ImageDisk - dunfield.classiccmp.org - thank you. The code in this program is our own.

Look inside a disk ("Sectors..." button in the Open image... window; not for .scp): a hex and
text viewer with search over the whole image including free space, "Next sector of the file",
a sector map (hover = which file owns the sector, selected file in yellow) and the readable text
in the image. Hidden and system files are marked in the Note column.

Compare and check: "Compare with..." lists the sectors that differ between two images and the
files they belong to (command line: dtk compare a b). "Verify against image..." (below
Write image to disk) reads the disk and compares it with an image; it writes nothing. When the
boot sector disagrees with the format being read (e.g. an Atari 10-sector disk read as 9
sectors) the program names the likely right format and warns that data would be lost.

Atari helpers: Settings -> Emulators takes the paths to Hatari (Atari ST) and WinUAE (Amiga);
then "Run in emulator" in the image window starts the image in drive A:. "Convert a folder of
images..." converts all images in a folder (subfolders and .zip too) to .st, .msa, .dim or .imd
and never overwrites (command line: dtk convert-folder). "Restore in image..." brings back a
deleted file in a FAT image (you give the lost first letter; the clusters must still be free;
a copy of the image is made first). A tip about write-protecting a valuable disk appears in the
log once per run.

Not verified on real hardware yet: writing .imd to a disk, "Verify against image...", the
wrong-format warning on a real disk. "Run in emulator" was tested only up to the arguments given
to Hatari / WinUAE.

"Report for forum" button: copies a short plain-text summary to the clipboard - program and
Windows version, the drives found (controller type and data rates for an internal drive with
fdrawcmd.sys; gw version, model and firmware for a Greaseweazle), the last result and the last
40 lines of the log - ready to paste into a forum, a Facebook group or GitHub Discussions.
The home folder shows as %USERPROFILE%, user and computer names are replaced; nothing is sent.

Drive diagnostics ("Drive diagnostics..." button; internal drive with fdrawcmd.sys or
Greaseweazle, not USB drives): speed (rpm) with wobble and a live gauge for adjusting
the speed trimmer, sensor check (track 0, write protect, disk, index), head to track 0 /
last track / sweep, head cleaning with a cleaning disk, repeated read of one track
(dirty head vs. damaged disk, stops when a disk is falling apart), track layout listing
(fdrawcmd.sys only), warm-up test, step accuracy test, flux histogram and USB bandwidth
test (Greaseweazle only), and a note, last speed and last cleaning date per drive.
Rescue a bad disk ("Rescue a bad disk..."): retries every unreadable sector, saves the list
of missing sectors next to the image and, when run again with the same file in another drive,
reads only the missing ones; experimental bit voting from bad reads (fdrawcmd.sys only).
Rescue sectors from flux (Greaseweazle): open a saved .scp with "Open image..." and click
"Rescue sectors...". The program decodes the flux itself (no disk needed), takes every sector
with a valid checksum from any revolution, retries damaged tracks with other decoder settings
and combines flux files of the same disk from several drives (PC, Atari ST, MSX: MFM, 512 bytes).
At the end it says whether another drive can still help: weak sectors (data present, bad checksum),
unreadable sectors with signal, and places where the magnetic recording is gone (unrecoverable).
Hover a red or yellow cell in the sector map to see why the sector failed. A read history
tells a faulty drive from a faulty disk, and a write test gives the disk a grade (A/B/C).

The program detects the drive and the inserted disk (DD/HD, formatted or not) and
shows for every operation and every format whether it is possible and why not.

The disk map works like in FastCopy: columns are tracks, rows are sectors, side 0
on top, side 1 below; during an operation every sector is coloured
(green read, purple formatted, blue written, teal verified, yellow weak,
red unreadable, pink write failed) and a white frame shows the head position.

File system repair (FAT12: Atari, PC, MSX) only changes FAT and directory entries,
never file data, saves a backup first, writes only changed sectors and verifies
each. On disks with a damaged system area it refuses and recommends repairing an
image instead (repairs of images always go into a copy).

Add a language: Settings -> "Create a template for a new language", translate the
text after " = " and save it as xx.lang in the "lang" folder next to the program.

Status: tested against real tools on Linux (mtools, dosfstools, hatari hmsa,
hfsutils, e2fsprogs, cpmtools, amitools, the real Greaseweazle gw program with
simulated disks) and a simulated floppy controller. Feedback from real hardware
is very welcome.

Licence: GNU GPL v3 (licence/LICENSE-GPL-3.0.txt). Free software; the source code is freely available.
