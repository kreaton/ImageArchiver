using ImageArchiver.Core;

namespace ImageArchiver.Tests;

public sealed class FileContentTests : IDisposable
{
    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, .. "IHDR"u8];
    private static readonly byte[] Mp4 = [0, 0, 0, 0x18, .. "ftypmp42"u8, 0, 0, 0, 0, .. "isom"u8];
    private static readonly byte[] Mov = [0, 0, 0, 0x14, .. "ftypqt  "u8, 0, 0, 0, 0];
    private static readonly byte[] Heic = [0, 0, 0, 0x18, .. "ftypheic"u8, 0, 0, 0, 0, .. "mif1"u8];

    private readonly string _root = Directory.CreateTempSubdirectory("imagearchiver-test").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string Add(string relative, byte[] data)
    {
        var path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, data);
        return path;
    }

    [Theory]
    [InlineData("png", ContentKind.Png)]
    [InlineData("mp4", ContentKind.Mp4)]
    [InlineData("mov", ContentKind.QuickTime)]
    [InlineData("heic", ContentKind.Heif)]
    [InlineData("jpeg", ContentKind.Jpeg)]
    [InlineData("empty", ContentKind.Empty)]
    [InlineData("junk", ContentKind.Unknown)]
    public void Detects_contents_by_signature(string sample, ContentKind expected)
    {
        byte[] data = sample switch
        {
            "png" => Png,
            "mp4" => Mp4,
            "mov" => Mov,
            "heic" => Heic,
            "jpeg" => new TestJpeg().ToBytes(),
            "empty" => [],
            _ => "hello world, not a photo"u8.ToArray(),
        };
        Assert.Equal(expected, FileContent.Detect(data));
    }

    [Fact]
    public void A_complete_jpeg_has_no_problem() =>
        Assert.Null(FileContent.JpegProblem(new TestJpeg { DateTimeOriginal = "2010:05:01 10:00:00" }.ToBytes()));

    [Fact]
    public void Trailing_data_after_the_end_marker_is_fine() =>
        Assert.Null(FileContent.JpegProblem([.. new TestJpeg().ToBytes(), 0, 0, 0, 0]));

    [Fact]
    public void Escaped_and_restart_markers_in_the_image_data_do_not_end_it() =>
        Assert.Null(FileContent.JpegProblem([0xFF, 0xD8, 0xFF, 0xDA, 0x00, 0x02, 0x11, 0xFF, 0x00, 0x22, 0xFF, 0xD3, 0x33, 0xFF, 0xD9]));

    [Fact]
    public void A_cut_off_jpeg_is_a_problem()
    {
        var bytes = new TestJpeg().ToBytes();
        Assert.NotNull(FileContent.JpegProblem(bytes[..^2]));
        Assert.NotNull(FileContent.JpegProblem(bytes[..5]));
        Assert.NotNull(FileContent.JpegProblem([0xFF, 0xD8, 0xFF, 0xD9]));
    }

    [Fact]
    public void Finds_and_repairs_wrong_extensions_with_their_sidecars()
    {
        Add(@"a\shot.jpg", Png);
        Add(@"a\shot.jpg.xmp", "<x/>"u8.ToArray());
        Add(@"a\shot.png", Png); // Takes the first choice of name.
        Add(@"b\clip.jpeg", Mp4);
        Add(@"b\real.jpg", new TestJpeg().ToBytes());
        Add(@"b\real.heic", Heic);

        var report = SourceTools.FindWrongExtensions(_root);
        Assert.Equal([@"a\shot.jpg", @"b\clip.jpeg"], report.Files.Select(f => f.Path));
        Assert.True(File.Exists(Path.Combine(_root, @"a\shot.jpg")), "a dry run changes nothing");

        var result = SourceTools.RepairExtensions(_root, report.Files);
        Assert.Equal(2, result.Changed);
        Assert.Empty(result.Failures);
        Assert.True(File.Exists(Path.Combine(_root, @"a\shot_1.png")));
        Assert.True(File.Exists(Path.Combine(_root, @"a\shot_1.png.xmp")));
        Assert.False(File.Exists(Path.Combine(_root, @"a\shot.jpg")));
        Assert.True(File.Exists(Path.Combine(_root, @"b\clip.mp4")));
        Assert.Empty(SourceTools.FindWrongExtensions(_root).Files);
    }

    [Fact]
    public void Finds_invalid_files_but_not_misnamed_ones_and_removes_them()
    {
        Add("empty.jpg", []);
        Add("junk.jpg", "not a photo at all"u8.ToArray());
        Add("cut.jpg", new TestJpeg().ToBytes()[..^2]);
        Add("good.jpg", new TestJpeg().ToBytes());
        Add("misnamed.jpg", Png);

        var report = SourceTools.FindInvalidFiles(_root);
        Assert.Equal(["cut.jpg", "empty.jpg", "junk.jpg"], report.Files.Select(f => f.Path));
        Assert.Equal(1, report.WrongExtensions);
        Assert.Equal(5, report.FilesScanned);

        var removed = new List<string>();
        var result = SourceTools.RemoveInvalidFiles(_root, report.Files, removed.Add);
        Assert.Equal(3, result.Changed);
        Assert.Equal(report.Files.Select(f => Path.Combine(_root, f.Path)), removed);
    }
}
