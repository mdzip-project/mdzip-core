using System.IO.Compression;
using System.Text;
using MDZip.Core;

namespace MDZip.Core.Tests;

/// <summary><see cref="MdzArchive.Open(string)"/> and the instance API (mdzip-core#11).</summary>
public class OpenArchiveTests : IDisposable
{
    private readonly List<string> _archives = [];

    public void Dispose()
    {
        foreach (var path in _archives.Where(File.Exists))
            File.Delete(path);
    }

    private string Archive(Dictionary<string, string>? entries = null)
    {
        var path = TestFixtureHelper.CreateTempArchive(entries ?? new()
        {
            ["manifest.json"] = """{ "spec": { "version": "1.2.0" }, "entryPoint": "index.md", "title": "Guide", "cover": "img/cover.png" }""",
            ["index.md"] = "# Guide\n\n![Cover](img/cover.png) See [notes](notes.md).\n",
            ["notes.md"] = "Notes — ✅\n",
            ["img/cover.png"] = "png",
            ["img/unused.png"] = "png",
        });
        _archives.Add(path);
        return path;
    }

    public static TheoryData<string> Sources => new() { "path", "bytes", "stream", "unseekable" };

    private MdzArchive OpenFrom(string source, string path) => source switch
    {
        "path" => MdzArchive.Open(path),
        "bytes" => MdzArchive.Open(File.ReadAllBytes(path)),
        "stream" => MdzArchive.Open(File.OpenRead(path)),
        "unseekable" => MdzArchive.Open(new UnseekableStream(File.ReadAllBytes(path))),
        _ => throw new ArgumentOutOfRangeException(nameof(source)),
    };

    [Theory]
    [MemberData(nameof(Sources))]
    public void InstanceMethods_MatchTheStaticOnes(string source)
    {
        var path = Archive();
        using var archive = OpenFrom(source, path);

        Assert.Equal(MdzArchive.List(path), archive.List());
        Assert.Equal(MdzArchive.ListDetailed(path), archive.ListDetailed());
        Assert.Equal("index.md", archive.ResolveEntryPointStrict());
        Assert.Equal("index.md", archive.ResolveEntryPoint());
        Assert.Equal("document", archive.ResolveMode());
        Assert.Equal("Guide", archive.ReadManifest()!.Title);
        Assert.Equal("Notes — ✅\n", archive.ReadText("notes.md"));
        Assert.Equal("png"u8.ToArray(), archive.ReadBytes("img/cover.png"));
        Assert.Equal(MdzArchive.ReadDataUri(path, "img/cover.png"), archive.ReadDataUri("img/cover.png"));
        Assert.True(archive.HasEntry("notes.md"));
        Assert.False(archive.HasEntry("Notes.md"));
        Assert.Equal("notes.md", archive.FindEntry("notes.md")!.Path);
        Assert.Equal("notes.md", archive.FindCaseOnlyMatch("Notes.md"));
        Assert.Equal(MdzArchive.ResolveLink(path, "index.md", "notes.md"), archive.ResolveLink("index.md", "notes.md"));
        Assert.Equal("notes.md", archive.ResolveLink("index.md", "notes.md").Entry);
        Assert.Equal(["img/unused.png"], archive.FindOrphanedAssets().OrphanedAssetPaths);
        Assert.Equal(MdzArchive.Validate(path).Warnings, archive.Validate().Warnings);
        Assert.True(archive.Validate().IsValid);
        Assert.Equal(2, archive.OpenWorkspace().Documents.Count);
        Assert.Equal(MdzArchive.BuildPathTree(path).Select(n => n.Path), archive.BuildPathTree().Select(n => n.Path));
    }

    [Fact]
    public void Extract_FromBytes()
    {
        var path = Archive();
        var destination = Path.Combine(Path.GetTempPath(), $"mdz-open-{Guid.NewGuid():N}");
        try
        {
            using (var archive = MdzArchive.Open(File.ReadAllBytes(path)))
                archive.Extract(destination);

            Assert.Equal("Notes — ✅\n", File.ReadAllText(Path.Combine(destination, "notes.md"), Encoding.UTF8));
        }
        finally
        {
            if (Directory.Exists(destination))
                Directory.Delete(destination, recursive: true);
        }
    }

    [Fact]
    public void Dispose_ClosesTheFile_AndLaterCallsThrow()
    {
        var path = Archive();
        var archive = MdzArchive.Open(path);
        archive.Dispose();
        archive.Dispose(); // twice is fine

        Assert.Throws<ObjectDisposedException>(() => archive.List());
        File.Delete(path); // the file is no longer held open
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void LeaveOpen_KeepsTheCallersStreamOpen()
    {
        var path = Archive();
        using var stream = new MemoryStream(File.ReadAllBytes(path));

        using (var archive = MdzArchive.Open(stream, leaveOpen: true))
            Assert.Equal("index.md", archive.ResolveEntryPointStrict());

        Assert.True(stream.CanRead);
        stream.Position = 0;
        using var again = MdzArchive.Open(stream);
        Assert.Equal(5, again.List().Count);
    }

    [Fact]
    public void WithoutLeaveOpen_TheStreamIsClosedWithTheArchive()
    {
        var stream = new MemoryStream(File.ReadAllBytes(Archive()));

        using (MdzArchive.Open(stream))
        {
        }

        Assert.False(stream.CanRead);
    }

    [Fact]
    public void NotAZip_IsZipInvalid_AndTheStreamIsClosed()
    {
        var stream = new MemoryStream(Encoding.UTF8.GetBytes("# just markdown\n"));

        var ex = Assert.Throws<InvalidOperationException>(() => MdzArchive.Open(stream));

        Assert.Equal("ERR_ZIP_INVALID", MdzSpec.ErrorCode(ex));
        Assert.False(stream.CanRead);
    }

    [Fact]
    public void FailingChecks_LeaveTheCallersStreamOpen_WhenAsked()
    {
        var stream = new MemoryStream(Encoding.UTF8.GetBytes("not a zip"));

        Assert.Throws<InvalidOperationException>(() => MdzArchive.Open(stream, leaveOpen: true));

        Assert.True(stream.CanRead);
    }

    [Fact]
    public void ContainerChecks_ApplyToBytes()
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            zip.CreateEntry("index.md");
            zip.CreateEntry("index.md/child.md");
        }

        var ex = Assert.Throws<InvalidOperationException>(() => MdzArchive.Open(buffer.ToArray()));

        Assert.Equal("ERR_PATH_CONFLICT", MdzSpec.ErrorCode(ex));
    }

    [Fact]
    public void MissingFile_IsFileNotFound()
    {
        Assert.Throws<FileNotFoundException>(() => MdzArchive.Open(Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.mdz")));
    }

    [Fact]
    public void NullArguments_Throw()
    {
        Assert.Throws<ArgumentNullException>(() => MdzArchive.Open((byte[])null!));
        Assert.Throws<ArgumentNullException>(() => MdzArchive.Open((Stream)null!));
    }

    /// <summary>A read-only stream that can't seek, like a network response body.</summary>
    private sealed class UnseekableStream(byte[] bytes) : Stream
    {
        private readonly MemoryStream _inner = new(bytes);
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
