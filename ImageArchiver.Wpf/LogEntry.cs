namespace ImageArchiver.Wpf;

/// <summary>
/// One line in the window's list, with the full paths of the files it is about, if any: the
/// source file, and for archive runs the copy in the archive.
/// </summary>
public sealed record LogEntry(string Text, string? Path = null, string? ArchivedPath = null)
{
    public static readonly LogEntry Blank = new("");

    public override string ToString() => Text;
}
