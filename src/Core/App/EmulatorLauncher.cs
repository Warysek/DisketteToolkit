using System;
using System.Diagnostics;
using System.IO;
using AtariFloppy.Core.Drives;
using AtariFloppy.Core.Formats;
using AtariFloppy.Core.Fs;
using AtariFloppy.Core.I18n;

namespace AtariFloppy.Core.App;

public enum EmulatorKind { Hatari, WinUae }

/// <summary>
/// Opens a disk image in an emulator as drive A: (Hatari for Atari ST, WinUAE for Amiga). The emulators read only
/// plain .st/.msa/.dim (Hatari) or .adf (WinUAE); anything else — or an image unpacked from a .zip — is first written
/// as a temporary copy in the program's temp folder.
/// </summary>
public static class EmulatorLauncher
{
    /// <summary>Which emulator suits the image; null = none (PC, Mac, … images).</summary>
    public static EmulatorKind? KindFor(LoadedImage loaded)
    {
        if (loaded.Image == null) return null;
        if (loaded.IsAmiga) return EmulatorKind.WinUae;
        var fs = FileSystemDetector.Detect(loaded.Image.Data);
        if (fs.Kind == FsKind.Amiga) return EmulatorKind.WinUae;
        if (loaded.Kind is ImageKind.St or ImageKind.Msa or ImageKind.Dim) return EmulatorKind.Hatari;
        return fs.Kind is FsKind.FatAtari or FsKind.FatHybrid or FsKind.OwnLoader ? EmulatorKind.Hatari : null;
    }

    /// <summary>Command-line arguments that insert the image into the first floppy drive; the path is quoted.</summary>
    public static string BuildArguments(EmulatorKind kind, string imagePath) => kind switch
    {
        EmulatorKind.Hatari => "--disk-a \"" + imagePath + "\"",
        _ => "-s floppy0=\"" + imagePath + "\"",
    };

    /// <summary>The file the emulator can open: the image itself, or a temporary copy when it cannot read the original.</summary>
    public static string PrepareImage(EmulatorKind kind, string path, DiskImage image)
    {
        string ext = Path.GetExtension(path).ToLowerInvariant();
        bool inTemp = path.StartsWith(ZipImages.TempRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        bool native = kind == EmulatorKind.Hatari ? ext is ".st" or ".msa" or ".dim" : ext == ".adf";
        if (native && !inTemp) return path;

        string folder = Path.Combine(ZipImages.TempRoot, Guid.NewGuid().ToString("N"));
        string copy = Path.Combine(folder, Path.GetFileNameWithoutExtension(path) + (kind == EmulatorKind.Hatari ? ".st" : ".adf"));
        ImageFile.Save(image, copy);
        return copy;
    }

    /// <summary>Starts the emulator (it keeps running after this program closes).</summary>
    public static void Start(EmulatorKind kind, string emulatorPath, string imagePath)
    {
        if (!File.Exists(emulatorPath)) throw new OperationException(Tr.F("Emulátor {0} nenalezen.", emulatorPath));
        try
        {
            Process.Start(new ProcessStartInfo(emulatorPath, BuildArguments(kind, imagePath))
            {
                UseShellExecute = false,
                WorkingDirectory = Path.GetDirectoryName(Path.GetFullPath(emulatorPath)) ?? "",
            });
        }
        catch (System.ComponentModel.Win32Exception e)
        {
            throw new OperationException(Tr.F("Emulátor se nepodařilo spustit: {0}", e.Message));
        }
    }
}
