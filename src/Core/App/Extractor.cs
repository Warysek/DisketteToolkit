using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using AtariFloppy.Core.Fs;
using AtariFloppy.Core.Fs.Amiga;
using AtariFloppy.Core.I18n;

namespace AtariFloppy.Core.App;

/// <summary>Rozbalení souborů z obrazu (FAT12 nebo AmigaDOS) do složky.</summary>
public static class Extractor
{
    /// <summary>Vrací počet rozbalených souborů.</summary>
    public static int Extract(DiskImage img, string folder)
    {
        var amiga = AmigaDos.TryOpen(img.Data);
        int files = 0;
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (amiga != null)
        {
            foreach (var e in amiga.ListAll())
            {
                string target = Path.Combine(folder, Path.Combine(e.Path.Split('/').Select(SafeName).ToArray()));
                if (e.IsDirectory) { Directory.CreateDirectory(target); continue; }
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                target = FreeName(target, used.Contains);
                used.Add(target);
                File.WriteAllBytes(target, amiga.ReadFile(e));
                if (e.Modified != null) File.SetLastWriteTime(target, e.Modified.Value);
                files++;
            }
            return files;
        }
        var fat = Fat12Volume.TryOpen(img.Data, out string? err) ?? throw new Drives.OperationException(err ?? Tr.T("Obraz nemá čitelný souborový systém."));
        foreach (var e in fat.ListAll())
        {
            string target = TargetPath(folder, e);
            if (e.IsDirectory) { Directory.CreateDirectory(target); continue; }
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            target = FreeName(target, used.Contains);
            used.Add(target);
            File.WriteAllBytes(target, fat.ReadFile(e));
            if (e.Modified != null) File.SetLastWriteTime(target, e.Modified.Value);
            files++;
        }
        return files;
    }

    /// <summary>Windows allows 259 characters in a path; the rest is left for " (2)" and similar.</summary>
    private const int MaxPathLength = 240;

    /// <summary>Where to save a file or folder of a FAT disk: under its long name, or the 8.3 one when the path would be too long.</summary>
    internal static string TargetPath(string folder, FatEntry entry)
    {
        string longTarget = TargetPath(folder, entry.LongPath);
        return Path.GetFullPath(longTarget).Length <= MaxPathLength ? longTarget : TargetPath(folder, entry.Path);
    }

    internal static string TargetPath(string folder, string fatPath) =>
        Path.Combine(folder, Path.Combine(fatPath.Split('\\').Select(SafeName).ToArray()));

    /// <summary>
    /// The path itself, or with " (2)", " (3)"… when it is taken. Two files of one disk can end up with the same
    /// name, because characters that cannot be shown or used in Windows become "_".
    /// </summary>
    internal static string FreeName(string path, Func<string, bool> isTaken)
    {
        string candidate = path;
        for (int n = 2; isTaken(candidate); n++)
        {
            candidate = Path.Combine(Path.GetDirectoryName(path)!, Path.GetFileNameWithoutExtension(path) + $" ({n})" + Path.GetExtension(path));
        }
        return candidate;
    }

    /// <summary>Jména z Amigy i poškozených FAT mohou obsahovat znaky, které Windows nedovolí.</summary>
    public static string SafeName(string n)
    {
        var sb = new StringBuilder();
        foreach (char c in n) sb.Append("<>:\"|?*\\/".IndexOf(c) >= 0 || c < 0x20 ? '_' : c);
        string r = sb.ToString().TrimEnd('.', ' ');
        return r.Length == 0 ? "_" : r;
    }
}
