using System.IO.Compression;
using System.Text.Json.Nodes;
using MDZip.Core;

namespace MDZip.Core.Tests;

/// <summary><see cref="MdzArchive.MoveFile"/> (mdzip-core#12).</summary>
public class MoveFileTests : IDisposable
{
    private readonly List<string> _archives = [];

    public void Dispose()
    {
        foreach (var path in _archives.Where(File.Exists))
            File.Delete(path);
    }

    private string Archive(Dictionary<string, string> entries)
    {
        var path = TestFixtureHelper.CreateTempArchive(entries);
        _archives.Add(path);
        return path;
    }

    private static JsonObject ManifestNode(string archivePath) =>
        JsonNode.Parse(MdzArchive.ReadText(archivePath, "manifest.json"))!.AsObject();

    private static string Manifest(string entryPoint, string extra = "") =>
        $$"""{ "spec": { "version": "1.2.0" }, "entryPoint": "{{entryPoint}}"{{extra}} }""";

    [Fact]
    public void MovesAFile_KeepingContentTimestampAndOtherEntries()
    {
        var archive = Archive(new()
        {
            ["manifest.json"] = Manifest("index.md", """, "x-other-app": { "keep": true }"""),
            ["index.md"] = "# Doc\n",
            ["notes.md"] = "Notes — ✅\n",
        });
        DateTimeOffset before;
        using (var zip = ZipFile.OpenRead(archive))
            before = zip.GetEntry("notes.md")!.LastWriteTime;

        var result = MdzArchive.MoveFile(archive, "notes.md", "chapters/notes.md");

        Assert.Equal(["chapters/notes.md", "index.md", "manifest.json"], MdzArchive.List(archive).Order(StringComparer.Ordinal));
        Assert.Equal("Notes — ✅\n", MdzArchive.ReadText(archive, "chapters/notes.md"));
        using (var zip = ZipFile.OpenRead(archive))
            Assert.Equal(before, zip.GetEntry("chapters/notes.md")!.LastWriteTime);
        Assert.Equal("index.md", result.ResolvedEntryPoint);
        Assert.True(ManifestNode(archive)["x-other-app"]!["keep"]!.GetValue<bool>());
        Assert.True(MdzArchive.Validate(archive).IsValid);
    }

    [Fact]
    public void MovingTheEntryPoint_UpdatesEntryPoint()
    {
        var archive = Archive(new()
        {
            ["manifest.json"] = Manifest("./index.md"),
            ["index.md"] = "# Doc\n",
        });

        var result = MdzArchive.MoveFile(archive, "index.md", "docs/start.md");

        Assert.Equal("docs/start.md", result.ResolvedEntryPoint);
        Assert.Equal("./docs/start.md", ManifestNode(archive)["entryPoint"]!.GetValue<string>());
        Assert.Equal("docs/start.md", MdzArchive.ResolveEntryPointStrict(archive));
    }

    [Fact]
    public void MovingTheEntryPoint_WithoutAManifest_RecordsTheNewEntryPoint()
    {
        var archive = Archive(new() { ["index.md"] = "# Doc\n" });

        MdzArchive.MoveFile(archive, "index.md", "start.md");

        Assert.Equal("start.md", ManifestNode(archive)["entryPoint"]!.GetValue<string>());
        Assert.Equal("start.md", MdzArchive.ResolveEntryPointStrict(archive));
    }

    [Fact]
    public void MovingTheCoverAndAMappedFile_UpdatesCoverAndFiles()
    {
        var archive = Archive(new()
        {
            ["manifest.json"] = Manifest("index.md", """, "cover": "img/cover.png", "files": [ { "path": "index.md", "originalPath": "Index.md" }, { "path": "img/cover.png", "originalPath": "Cover.PNG" } ]"""),
            ["index.md"] = "# Doc\n",
            ["img/cover.png"] = "png",
        });

        MdzArchive.MoveFile(archive, "img/cover.png", "images/cover.png");

        var manifest = ManifestNode(archive);
        Assert.Equal("images/cover.png", manifest["cover"]!.GetValue<string>());
        Assert.Equal("images/cover.png", manifest["files"]![1]!["path"]!.GetValue<string>());
        Assert.Equal("index.md", manifest["files"]![0]!["path"]!.GetValue<string>());
        Assert.Empty(MdzArchive.Validate(archive).Warnings);
    }

    [Fact]
    public void CaseOnlyRenameOfTheSameFile_IsAllowed()
    {
        var archive = Archive(new()
        {
            ["manifest.json"] = Manifest("index.md"),
            ["index.md"] = "# Doc\n",
            ["Readme.md"] = "x",
        });

        MdzArchive.MoveFile(archive, "Readme.md", "README.md");

        Assert.Contains("README.md", MdzArchive.List(archive));
        Assert.DoesNotContain("Readme.md", MdzArchive.List(archive));
    }

    [Theory]
    [InlineData("notes.md", "other.md", "ERR_DUPLICATE_PATH")]      // an existing file
    [InlineData("notes.md", "Other.md", "ERR_DUPLICATE_PATH")]      // differs only in case
    [InlineData("notes.md", "docs", "ERR_PATH_CONFLICT")]          // a folder of another file
    [InlineData("notes.md", "other.md/x.md", "ERR_PATH_CONFLICT")] // under a file
    [InlineData("notes.md", "../escape.md", "ERR_PATH_INVALID")]
    [InlineData("notes.md", "a<b.md", "ERR_PATH_INVALID")]
    [InlineData("manifest.json", "m.json", "ERR_PATH_INVALID")]
    [InlineData("notes.md", "manifest.json", "ERR_PATH_INVALID")]
    public void RejectedMoves_LeaveTheArchiveUnchanged(string from, string to, string code)
    {
        var archive = Archive(new()
        {
            ["manifest.json"] = Manifest("index.md"),
            ["index.md"] = "# Doc\n",
            ["notes.md"] = "n",
            ["other.md"] = "o",
            ["docs/a.md"] = "a",
        });
        var bytes = File.ReadAllBytes(archive);

        var ex = Assert.Throws<InvalidOperationException>(() => MdzArchive.MoveFile(archive, from, to));

        Assert.Equal(code, MdzSpec.ErrorCode(ex));
        Assert.Equal(bytes, File.ReadAllBytes(archive));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(archive)!, $".{Path.GetFileName(archive)}.*.tmp"));
    }

    [Fact]
    public void MissingFile_IsNotFound_AndPathsAreCaseSensitive()
    {
        var archive = Archive(new()
        {
            ["manifest.json"] = Manifest("index.md"),
            ["index.md"] = "# Doc\n",
        });

        var ex = Assert.Throws<FileNotFoundException>(() => MdzArchive.MoveFile(archive, "Index.md", "start.md"));

        Assert.StartsWith("ERR_NOT_FOUND", ex.Message);
    }
}
