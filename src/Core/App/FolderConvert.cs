using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using AtariFloppy.Core.Drives;
using AtariFloppy.Core.Formats;
using AtariFloppy.Core.I18n;

namespace AtariFloppy.Core.App;

public enum ConvertStatus { Ok, Skipped, Failed }

/// <summary>Outcome for one image. Name = path relative to the source folder ("games\x.zip → disk1.st").</summary>
public sealed record ConvertResult(string Name, ConvertStatus Status, string Message);

/// <summary>
/// Converts every image in a folder (subfolders and images inside .zip too) to one target format, keeping the
/// relative paths. An image from <c>games\pack.zip</c> goes to <c>games\pack\&lt;path in the archive&gt;</c>. Existing
/// files are never overwritten — the new file gets " (2)", " (3)" … in its name.
/// </summary>
public static class FolderConvert
{
    public static readonly string[] TargetExtensions = { ".st", ".msa", ".dim", ".imd" };

    /// <summary>Where converted images go when the user does not choose: a "converted" folder next to the source folder.</summary>
    public static string DefaultOutput(string source)
    {
        string full = Path.GetFullPath(source).TrimEnd('\\', '/');
        string? parent = Path.GetDirectoryName(full);
        return Path.Combine(parent ?? full, "converted");
    }

    /// <param name="report">Called for every image as soon as it is done.</param>
    /// <param name="progress">Called before each file: files done, files total, file name.</param>
    public static List<ConvertResult> Run(string source, string output, string extension, Action<ConvertResult> report,
                                          Action<int, int, string>? progress = null, CancellationToken cancel = default)
    {
        extension = extension.ToLowerInvariant();
        if (!TargetExtensions.Contains(extension))
            throw new OperationException(Tr.F("Do formátu {0} převádět neumím (jen {1}).", extension, string.Join(", ", TargetExtensions)));
        string outputFull = Path.GetFullPath(output).TrimEnd('\\', '/');
        string root = Path.GetFullPath(source).TrimEnd('\\', '/');
        if (outputFull.Equals(root, StringComparison.OrdinalIgnoreCase))
            throw new OperationException(Tr.T("Cílová složka musí být jiná než zdrojová."));

        // only an output folder inside the source can hold files the walker would find again
        bool outputInsideSource = outputFull.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        var files = FolderCheck.FindImages(root)
            .Where(f => !outputInsideSource || !Path.GetFullPath(f).StartsWith(outputFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)).ToList();

        var results = new List<ConvertResult>();
        for (int i = 0; i < files.Count; i++)
        {
            cancel.ThrowIfCancellationRequested();
            progress?.Invoke(i, files.Count, Path.GetFileName(files[i]));
            foreach (var result in ConvertFile(files[i], root, outputFull, extension, cancel))
            {
                results.Add(result);
                report(result);
            }
        }
        progress?.Invoke(files.Count, files.Count, "");
        return results;
    }

    private static List<ConvertResult> ConvertFile(string file, string root, string output, string extension, CancellationToken cancel)
    {
        string relative = file.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ? file.Substring(root.Length + 1) : Path.GetFileName(file);
        if (!ZipImages.IsZip(file))
        {
            try
            {
                return new List<ConvertResult> { ConvertOne(file, relative, Path.ChangeExtension(Path.Combine(output, relative), extension)) };
            }
            catch (Exception e) when (e is OperationException or IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or OverflowException)
            {
                return new List<ConvertResult> { new(relative, ConvertStatus.Failed, e.Message) };
            }
        }

        var results = new List<ConvertResult>();
        List<string> entries;
        try { entries = ZipImages.List(file); }
        catch (Exception e) when (e is OperationException or IOException or UnauthorizedAccessException)
        {
            return new List<ConvertResult> { new(relative, ConvertStatus.Failed, e.Message) };
        }
        string zipFolder = Path.Combine(output, Path.ChangeExtension(relative, null));
        foreach (var entry in entries)
        {
            cancel.ThrowIfCancellationRequested();
            string shown = relative + " → " + entry;
            string? temp = null;
            try
            {
                string? target = SafeTarget(zipFolder, output, entry, extension);
                if (target == null)
                {
                    results.Add(new ConvertResult(shown, ConvertStatus.Skipped, Tr.T("nebezpečná cesta v archivu (vede mimo cílovou složku)")));
                    continue;
                }
                temp = ZipImages.Extract(file, entry);
                results.Add(ConvertOne(temp, shown, target));
            }
            catch (Exception e) when (e is OperationException or IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or OverflowException)
            {
                results.Add(new ConvertResult(shown, ConvertStatus.Failed, e.Message));
            }
            finally
            {
                if (temp != null)
                {
                    try { Directory.Delete(Path.GetDirectoryName(temp)!, true); }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
            }
        }
        return results;
    }

    /// <summary>
    /// Target path for a zip entry inside <paramref name="zipFolder"/>; null when the entry name would lead outside the
    /// output folder (".." segments, rooted or drive-letter names).
    /// </summary>
    private static string? SafeTarget(string zipFolder, string output, string entry, string extension)
    {
        var parts = entry.Split('/', '\\');
        if (parts.Any(p => p == "." || p == ".." || p.Contains(":"))) return null;
        parts = parts.Where(p => p.Length > 0).ToArray();
        if (parts.Length == 0) return null;
        string target = Path.GetFullPath(Path.ChangeExtension(Path.Combine(zipFolder, Path.Combine(parts)), extension));
        return target.StartsWith(output + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ? target : null;
    }

    /// <summary>Loads one image and saves it as <paramref name="target"/> (renamed with " (n)" when that file exists).</summary>
    private static ConvertResult ConvertOne(string path, string name, string target)
    {
        LoadedImage loaded;
        try { loaded = ImageFile.Load(path); }
        catch (Exception e) when (e is IOException or FormatException or InvalidDataException or UnauthorizedAccessException or NotSupportedException)
        {
            return new ConvertResult(name, ConvertStatus.Failed, e.Message);
        }
        if (loaded.Image == null)
            return new ConvertResult(name, ConvertStatus.Skipped, ImageFile.Describe(loaded.Kind) + " — " + (loaded.NotLoadedReason ?? Tr.T("Obraz nejde načíst.")));

        string unique = UniquePath(target);
        string shownTarget = Path.GetFileName(unique);
        try
        {
            ImageFile.Save(loaded.Image, unique, loaded.UnavailableLbas);
        }
        catch (Exception e) when (e is NotSupportedException or ArgumentException or OverflowException)
        {
            return new ConvertResult(name, ConvertStatus.Skipped, Tr.F("{0} se do tohoto formátu uložit nedá: {1}", loaded.Image.Geometry, e.Message));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return new ConvertResult(name, ConvertStatus.Failed, e.Message);
        }

        string text = name + " → " + shownTarget;
        bool keepsUnavailable = Path.GetExtension(unique).Equals(".imd", StringComparison.OrdinalIgnoreCase);
        if (!keepsUnavailable && loaded.UnavailableLbas is { Count: > 0 })
            text += " " + Tr.F("(nečitelných sektorů: {0} — v novém obrazu jsou nuly)", loaded.UnavailableLbas.Count);
        return new ConvertResult(name, ConvertStatus.Ok, text);
    }

    private static string UniquePath(string path)
    {
        if (!File.Exists(path)) return path;
        string folder = Path.GetDirectoryName(path) ?? "", stem = Path.GetFileNameWithoutExtension(path), extension = Path.GetExtension(path);
        for (int n = 2; ; n++)
        {
            string candidate = Path.Combine(folder, $"{stem} ({n}){extension}");
            if (!File.Exists(candidate)) return candidate;
        }
    }
}
