using System.Globalization;
using System.Security.Cryptography;

namespace ImageArchiver.Core;

/// <summary>
/// Reported once while scanning (total not yet known) and then after every file.
/// <see cref="DetailPath"/> is the file the detail line is about, relative to the source.
/// </summary>
public sealed record SourceProgress(
    bool Scanning, int Processed, int Total, string Summary, string? Detail = null, bool IsFailure = false,
    string? DetailPath = null);

public sealed record SourceFailure(string Path, string Reason);

/// <summary>Files with the same photo. The first is the one an archive run would store.</summary>
public sealed record DuplicateGroup(IReadOnlyList<string> Files);

public sealed record DuplicateReport(
    IReadOnlyList<DuplicateGroup> Groups, int FilesScanned, IReadOnlyList<SourceFailure> Failures, bool Cancelled)
{
    public int DuplicateCount => Groups.Sum(g => g.Files.Count - 1);
}

public sealed record DateUpdateResult(int Updated, int Unchanged, IReadOnlyList<SourceFailure> Failures, bool Cancelled);

/// <summary>A photo file whose contents are something else, such as a PNG or a video named .jpg.</summary>
public sealed record WrongExtension(string Path, ContentKind Kind)
{
    public string NewExtension => FileContent.Extension(Kind)!;
}

public sealed record ExtensionReport(
    IReadOnlyList<WrongExtension> Files, int FilesScanned, IReadOnlyList<SourceFailure> Failures, bool Cancelled);

/// <summary>A photo file that is empty, unrecognizable or an incomplete JPEG.</summary>
public sealed record InvalidFile(string Path, string Reason);

public sealed record InvalidReport(
    IReadOnlyList<InvalidFile> Files, int FilesScanned, int WrongExtensions, IReadOnlyList<SourceFailure> Failures, bool Cancelled);

/// <summary>How a repair or a removal of files found earlier went.</summary>
public sealed record FileChangeResult(int Changed, IReadOnlyList<SourceFailure> Failures, bool Cancelled);

/// <summary>Operations on the source directory alone, with no archive involved.</summary>
public static class SourceTools
{
    /// <summary>A difference this small can be the filesystem's own rounding (FAT/exFAT).</summary>
    private static readonly TimeSpan DateTolerance = TimeSpan.FromSeconds(2);

    /// <summary>
    /// A dry run: reports which files an archive run with suppressed duplicates would leave out,
    /// by the same rules and in the same order. Nothing is written anywhere.
    /// </summary>
    public static DuplicateReport FindDuplicates(
        string sourceDirectory, IProgress<SourceProgress>? progress = null, CancellationToken cancellation = default)
    {
        var source = ResolveSource(sourceDirectory);
        var failures = new List<SourceFailure>();
        var index = new ArchiveIndex();
        var groups = new List<List<string>>();
        var groupOf = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var duplicates = 0;
        string Summary() => $"{duplicates} duplicates, {failures.Count} failed";

        progress?.Report(new SourceProgress(true, 0, 0, Summary()));
        var files = ScanInto(source, failures, cancellation);
        if (cancellation.IsCancellationRequested)
            return Report(0, true);

        var processed = 0;
        progress?.Report(new SourceProgress(false, 0, files.Count, Summary()));
        foreach (var file in files)
        {
            if (cancellation.IsCancellationRequested)
                return Report(processed, true);

            var relative = Path.GetRelativePath(source, file);
            string? detail = null;
            var failed = false;
            try
            {
                var data = File.ReadAllBytes(file);
                var metadata = ImageMetadata.Read(data);
                Archiver.ReadSidecar(file, metadata, []);

                var sha = Convert.ToHexStringLower(SHA256.HashData(data));
                var identity = new ContentIdentity(sha, data.Length);
                var origin = ContentIdentity.Parse(metadata["origin_sha256"], metadata["origin_size"]);
                var found = origin is null ? index.Find(identity) : index.Find(identity).Concat(index.Find(origin));

                if (found.FirstOrDefault() is { } kept)
                {
                    groupOf[kept.TargetPath].Add(relative);
                    duplicates++;
                    detail = $"duplicate {relative} (same as {kept.TargetPath})";
                }
                else
                {
                    index.Add(new ArchiveEntry(relative, sha, data.Length, relative, null, origin));
                    List<string> group = [relative];
                    groupOf[relative] = group;
                    groups.Add(group);
                }
            }
            catch (Exception ex)
            {
                failures.Add(new SourceFailure(relative, ex.Message));
                detail = $"error     {relative}: {ex.Message}";
                failed = true;
            }
            processed++;
            progress?.Report(new SourceProgress(false, processed, files.Count, Summary(), detail, failed, detail is null ? null : relative));
        }
        return Report(processed, false);

        DuplicateReport Report(int scanned, bool cancelled) => new(
            groups.Where(g => g.Count > 1).Select(g => new DuplicateGroup(g)).ToList(), scanned, failures, cancelled);
    }

    /// <summary>
    /// Sets each source file's created and modified dates to its smallest detected date. The
    /// file contents aren't touched, but the previous dates are gone afterwards.
    /// </summary>
    public static DateUpdateResult UpdateSourceDates(
        string sourceDirectory, IProgress<SourceProgress>? progress = null, CancellationToken cancellation = default)
    {
        var source = ResolveSource(sourceDirectory);
        var failures = new List<SourceFailure>();
        int updated = 0, unchanged = 0;
        string Summary() => $"{updated} updated, {unchanged} unchanged, {failures.Count} failed";

        progress?.Report(new SourceProgress(true, 0, 0, Summary()));
        var files = ScanInto(source, failures, cancellation);
        if (cancellation.IsCancellationRequested)
            return new DateUpdateResult(0, 0, failures, true);

        var processed = 0;
        progress?.Report(new SourceProgress(false, 0, files.Count, Summary()));
        foreach (var file in files)
        {
            if (cancellation.IsCancellationRequested)
                return new DateUpdateResult(updated, unchanged, failures, true);

            var relative = Path.GetRelativePath(source, file);
            string? detail = null;
            var failed = false;
            try
            {
                var info = new FileInfo(file);
                DateTime created = info.CreationTime, modified = info.LastWriteTime;
                var metadata = ImageMetadata.Read(File.ReadAllBytes(file));
                var date = PhotoDate.Resolve(metadata.Dates, created, modified, DateTime.Now);

                if ((created - date.Value).Duration() < DateTolerance && (modified - date.Value).Duration() < DateTolerance)
                {
                    unchanged++;
                }
                else
                {
                    File.SetCreationTime(file, date.Value);
                    File.SetLastWriteTime(file, date.Value);
                    updated++;
                    detail = $"updated   {relative}: created {Text(created)}, modified {Text(modified)} -> {Text(date.Value)} ({date.Source})";
                }
            }
            catch (Exception ex)
            {
                failures.Add(new SourceFailure(relative, ex.Message));
                detail = $"error     {relative}: {ex.Message}";
                failed = true;
            }
            processed++;
            progress?.Report(new SourceProgress(false, processed, files.Count, Summary(), detail, failed, detail is null ? null : relative));
        }
        return new DateUpdateResult(updated, unchanged, failures, false);
    }

    /// <summary>
    /// A dry run: finds photo files whose contents don't match their extension, for example a
    /// PNG screenshot or an MP4 video named .jpg. Nothing is changed.
    /// </summary>
    public static ExtensionReport FindWrongExtensions(
        string sourceDirectory, IProgress<SourceProgress>? progress = null, CancellationToken cancellation = default)
    {
        var found = new List<WrongExtension>();
        var (scanned, failures, cancelled) = ForEachPhoto(sourceDirectory, progress, cancellation,
            () => $"{found.Count} with the wrong extension",
            (file, relative) =>
            {
                var kind = FileContent.Detect(file);
                if (FileContent.Extension(kind) is null || FileContent.ExtensionFits(file, kind))
                    return null;
                found.Add(new WrongExtension(relative, kind));
                return $"wrong     {relative}: is {kind}, should be {FileContent.Extension(kind)}";
            });
        return new ExtensionReport(found, scanned, failures, cancelled);
    }

    /// <summary>
    /// Renames the files a <see cref="FindWrongExtensions"/> run found to their right extension,
    /// along with an XMP sidecar next to them. A name that is taken gets _1, _2 and so on.
    /// </summary>
    public static FileChangeResult RepairExtensions(
        string sourceDirectory, IReadOnlyList<WrongExtension> files,
        IProgress<SourceProgress>? progress = null, CancellationToken cancellation = default)
    {
        var source = ResolveSource(sourceDirectory);
        return ForEachFound(files, f => f.Path, progress, cancellation, "renamed", file =>
        {
            var relative = file.Path;
            var path = Path.Combine(source, relative);
            // The contents may have changed since the dry run, so check again.
            if (FileContent.Detect(path) != file.Kind)
                throw new IOException("its contents changed since it was found");
            var target = FreeName(Path.ChangeExtension(path, file.NewExtension));
            File.Move(path, target);
            if (File.Exists(path + ".xmp") && !File.Exists(target + ".xmp"))
                File.Move(path + ".xmp", target + ".xmp");
            return ($"renamed   {relative} -> {Path.GetFileName(target)}", Path.GetRelativePath(source, target));
        });
    }

    /// <summary>
    /// A dry run: finds photo files that can't be photos. They are empty, have contents that
    /// aren't a known image or video, or are JPEGs cut off before the end of their image data.
    /// Files that are only misnamed don't count, but are counted in
    /// <see cref="InvalidReport.WrongExtensions"/>. Nothing is changed.
    /// </summary>
    public static InvalidReport FindInvalidFiles(
        string sourceDirectory, IProgress<SourceProgress>? progress = null, CancellationToken cancellation = default)
    {
        var found = new List<InvalidFile>();
        var wrong = 0;
        var (scanned, failures, cancelled) = ForEachPhoto(sourceDirectory, progress, cancellation,
            () => $"{found.Count} invalid",
            (file, relative) =>
            {
                var kind = FileContent.Detect(file);
                var reason = kind switch
                {
                    ContentKind.Empty => "empty file",
                    ContentKind.Unknown => "not an image or video",
                    ContentKind.Jpeg => FileContent.JpegProblem(File.ReadAllBytes(file)),
                    _ => null,
                };
                if (reason is null)
                {
                    if (!FileContent.ExtensionFits(file, kind))
                        wrong++;
                    return null;
                }
                found.Add(new InvalidFile(relative, reason));
                return $"invalid   {relative}: {reason}";
            });
        return new InvalidReport(found, scanned, wrong, failures, cancelled);
    }

    /// <summary>
    /// Removes the files a <see cref="FindInvalidFiles"/> run found, by calling
    /// <paramref name="remove"/> with each full path, so the caller decides how (the WPF app
    /// sends them to the Recycle Bin).
    /// </summary>
    public static FileChangeResult RemoveInvalidFiles(
        string sourceDirectory, IReadOnlyList<InvalidFile> files, Action<string> remove,
        IProgress<SourceProgress>? progress = null, CancellationToken cancellation = default)
    {
        var source = ResolveSource(sourceDirectory);
        return ForEachFound(files, f => f.Path, progress, cancellation, "removed", file =>
        {
            remove(Path.Combine(source, file.Path));
            return ($"removed   {file.Path}", file.Path);
        });
    }

    private static (int Scanned, List<SourceFailure> Failures, bool Cancelled) ForEachPhoto(
        string sourceDirectory, IProgress<SourceProgress>? progress, CancellationToken cancellation,
        Func<string> found, Func<string, string, string?> check)
    {
        var source = ResolveSource(sourceDirectory);
        var failures = new List<SourceFailure>();
        string Summary() => $"{found()}, {failures.Count} failed";

        progress?.Report(new SourceProgress(true, 0, 0, Summary()));
        var files = ScanInto(source, failures, cancellation);
        if (cancellation.IsCancellationRequested)
            return (0, failures, true);

        var processed = 0;
        progress?.Report(new SourceProgress(false, 0, files.Count, Summary()));
        foreach (var file in files)
        {
            if (cancellation.IsCancellationRequested)
                return (processed, failures, true);
            var relative = Path.GetRelativePath(source, file);
            string? detail;
            var failed = false;
            try
            {
                detail = check(file, relative);
            }
            catch (Exception ex)
            {
                failures.Add(new SourceFailure(relative, ex.Message));
                detail = $"error     {relative}: {ex.Message}";
                failed = true;
            }
            processed++;
            progress?.Report(new SourceProgress(false, processed, files.Count, Summary(), detail, failed, detail is null ? null : relative));
        }
        return (processed, failures, false);
    }

    private static FileChangeResult ForEachFound<T>(
        IReadOnlyList<T> files, Func<T, string> pathOf, IProgress<SourceProgress>? progress,
        CancellationToken cancellation, string verb, Func<T, (string Detail, string Path)> change)
    {
        var failures = new List<SourceFailure>();
        var changed = 0;
        string Summary() => $"{changed} {verb}, {failures.Count} failed";
        for (var i = 0; i < files.Count; i++)
        {
            if (cancellation.IsCancellationRequested)
                return new FileChangeResult(changed, failures, true);
            var relative = pathOf(files[i]);
            string detail;
            var failed = false;
            try
            {
                (detail, relative) = change(files[i]);
                changed++;
            }
            catch (Exception ex)
            {
                failures.Add(new SourceFailure(relative, ex.Message));
                detail = $"error     {relative}: {ex.Message}";
                failed = true;
            }
            progress?.Report(new SourceProgress(false, i + 1, files.Count, Summary(), detail, failed, relative));
        }
        return new FileChangeResult(changed, failures, false);
    }

    /// <summary>The path itself if it's free, otherwise name_1.ext, name_2.ext and so on.</summary>
    private static string FreeName(string path)
    {
        if (!File.Exists(path) && !Directory.Exists(path))
            return path;
        var directory = Path.GetDirectoryName(path)!;
        var name = Path.GetFileNameWithoutExtension(path);
        var extension = Path.GetExtension(path);
        for (var n = 1; ; n++)
        {
            var candidate = Path.Combine(directory, $"{name}_{n}{extension}");
            if (!File.Exists(candidate) && !Directory.Exists(candidate))
                return candidate;
        }
    }

    private static string ResolveSource(string sourceDirectory)
    {
        var source = Path.TrimEndingDirectorySeparator(Path.GetFullPath(sourceDirectory));
        return Directory.Exists(source) ? source : throw new ArchiveException($"Source directory does not exist: {source}");
    }

    private static List<string> ScanInto(string source, List<SourceFailure> failures, CancellationToken cancellation)
    {
        var (files, scanFailures) = SourceScanner.Scan(source, null, cancellation);
        failures.AddRange(scanFailures.Select(f => new SourceFailure(Path.GetRelativePath(source, f.Path), f.Reason)));
        return files;
    }

    private static string Text(DateTime date) => date.ToString(Catalog.DateFormat, CultureInfo.InvariantCulture);
}
