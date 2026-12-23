using System.IO.Compression;
using System.Text;
using MDZip.Core;
using MDZip.Core.Models;

namespace MDZip.Core.Tests;

/// <summary>Core contract cases not covered elsewhere (mdzip-core#7, docs/baseline-contract-audit.md).</summary>
public class BaselineContractTests
{
    [Fact]
    public void ApplicationProvenance_IsWrittenAndKept()
    {
        // R5: callers supply application provenance through the manifest; R6: edits keep it.
        var source = Directory.CreateTempSubdirectory().FullName;
        var archive = Path.Combine(Path.GetTempPath(), $"mdzip-core-tests-{Guid.NewGuid():N}.mdz");
        try
        {
            File.WriteAllText(Path.Combine(source, "index.md"), "# Doc\n");
            MdzArchive.Create(archive, source, new Manifest
            {
                Producer = new ManifestProducer
                {
                    Application = new ManifestAgent { Name = "Example Editor", Version = "3.1", Url = "https://example.com" },
                },
            });

            var written = MdzArchive.ReadManifest(archive)!.Producer!.Application!;
            Assert.Equal(("Example Editor", "3.1", "https://example.com"), (written.Name, written.Version, written.Url));

            MdzArchive.UpdateManifest(archive, new ManifestEditableMetadata { Title = "Renamed" });
            MdzArchive.MoveFile(archive, "index.md", "start.md");

            var kept = MdzArchive.ReadManifest(archive)!;
            Assert.Equal("Renamed", kept.Title);
            Assert.Equal("Example Editor", kept.Producer!.Application!.Name);
        }
        finally
        {
            Directory.Delete(source, recursive: true);
            File.Delete(archive);
        }
    }

    private static string Archive(Action<ZipArchive> fill)
    {
        var path = Path.Combine(Path.GetTempPath(), $"mdzip-core-tests-{Guid.NewGuid():N}.mdz");
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
            fill(zip);
        return path;
    }

    private static void Write(ZipArchive zip, string name, byte[] bytes)
    {
        using var stream = zip.CreateEntry(name).Open();
        stream.Write(bytes);
    }

    private static void Write(ZipArchive zip, string name, string text) => Write(zip, name, Encoding.UTF8.GetBytes(text));

    private static Dictionary<string, DateTimeOffset> Entries(string path)
    {
        using var zip = ZipFile.OpenRead(path);
        return zip.Entries.ToDictionary(e => e.FullName, e => e.LastWriteTime);
    }

    // ---- G1 (R6, spec §14.1): rewrites keep folder entries ----

    private static string ArchiveWithFolders() => Archive(zip =>
    {
        zip.CreateEntry("empty/").LastWriteTime = new DateTimeOffset(2024, 5, 6, 7, 8, 10, TimeSpan.Zero);
        zip.CreateEntry("docs/");
        Write(zip, "docs/a.md", "a");
        Write(zip, "manifest.json", """{ "spec": { "version": "1.2.0" }, "entryPoint": "index.md" }""");
        Write(zip, "index.md", "# Doc\n");
    });

    public static TheoryData<string> Rewrites => new() { "AddFile", "RemoveFile", "UpdateFiles", "UpdateManifest", "MoveFile" };

    [Theory]
    [MemberData(nameof(Rewrites))]
    public void Rewrites_KeepFolderEntries(string rewrite)
    {
        var archive = ArchiveWithFolders();
        var local = Path.GetTempFileName();
        try
        {
            File.WriteAllText(local, "new");
            var folderTime = Entries(archive)["empty/"];
            switch (rewrite)
            {
                case "AddFile": MdzArchive.AddFile(archive, "notes.md", local); break;
                case "RemoveFile": MdzArchive.RemoveFile(archive, "docs/a.md"); break;
                case "UpdateFiles": MdzArchive.UpdateFiles(archive, [new ArchiveWriteSpec("docs/b.md", local)]); break;
                case "UpdateManifest": MdzArchive.UpdateManifest(archive, new ManifestEditableMetadata { Title = "T" }); break;
                case "MoveFile": MdzArchive.MoveFile(archive, "docs/a.md", "a.md"); break;
            }

            var entries = Entries(archive);
            Assert.Contains("docs/", entries.Keys);
            Assert.Equal(folderTime, entries["empty/"]);
            Assert.True(MdzArchive.HasEntry(archive, "empty"));
            Assert.True(MdzArchive.Validate(archive).IsValid);
        }
        finally
        {
            File.Delete(local);
            File.Delete(archive);
        }
    }

    [Fact]
    public void FolderEntries_AreRemovedOnlyWhenNamed()
    {
        var archive = ArchiveWithFolders();
        try
        {
            MdzArchive.RemoveFiles(archive, ["empty/"]);

            Assert.DoesNotContain("empty/", Entries(archive).Keys);
            Assert.Contains("docs/", Entries(archive).Keys);
        }
        finally
        {
            File.Delete(archive);
        }
    }

    [Fact]
    public void WritingAFileWhereAFolderIs_IsAConflict_AndChangesNothing()
    {
        var archive = ArchiveWithFolders();
        var local = Path.GetTempFileName();
        try
        {
            var before = File.ReadAllBytes(archive);

            var write = Assert.Throws<InvalidOperationException>(() => MdzArchive.AddFile(archive, "empty", local));
            var move = Assert.Throws<InvalidOperationException>(() => MdzArchive.MoveFile(archive, "docs/a.md", "empty"));

            Assert.Equal("ERR_PATH_CONFLICT", MdzSpec.ErrorCode(write));
            Assert.Equal("ERR_PATH_CONFLICT", MdzSpec.ErrorCode(move));
            Assert.Equal(before, File.ReadAllBytes(archive));
        }
        finally
        {
            File.Delete(local);
            File.Delete(archive);
        }
    }

    // ---- G2 (R2): folder entries are listed ----

    [Fact]
    public void ListDetailed_IncludesFolderEntries_AndListDoesNot()
    {
        var archive = ArchiveWithFolders();
        try
        {
            using var open = MdzArchive.Open(archive);
            var detailed = open.ListDetailed();

            Assert.Equal(["docs/", "docs/a.md", "empty/", "index.md", "manifest.json"], detailed.Select(e => e.Path));
            var folder = Assert.Single(detailed, e => e.Path == "empty/");
            Assert.True(folder.IsDirectory);
            Assert.Equal((0L, 0L, false, false), (folder.Size, folder.CompressedSize, folder.IsMarkdown, folder.IsImage));
            Assert.All(detailed.Where(e => !e.Path.EndsWith('/')), e => Assert.False(e.IsDirectory));

            Assert.Equal(["docs/a.md", "index.md", "manifest.json"], open.List());
            Assert.Equal(MdzArchive.ListDetailed(archive), detailed);
        }
        finally
        {
            File.Delete(archive);
        }
    }

    [Fact]
    public void FolderEntries_DontBecomeDocumentsOrAssets()
    {
        var archive = ArchiveWithFolders();
        try
        {
            using var open = MdzArchive.Open(archive);
            var workspace = open.OpenWorkspace(new MdzOpenWorkspaceOptions { IncludeOrphanedAssetAnalysis = true });

            Assert.Equal(["docs/a.md", "index.md"], workspace.Documents.Select(d => d.Path).Order(StringComparer.Ordinal));
            Assert.Empty(workspace.Assets);
            Assert.Empty(workspace.OrphanedAssets!.AssetPaths);
        }
        finally
        {
            File.Delete(archive);
        }
    }

    // ---- G4 (R4, spec §6.4): manifest.json must be valid UTF-8 ----

    private static byte[] ManifestWithBadByte() =>
    [
        .. Encoding.UTF8.GetBytes("""{ "spec": { "version": "1.2.0" }, "entryPoint": "index.md", "title": "A"""),
        0xFF,
        .. Encoding.UTF8.GetBytes("""B" }"""),
    ];

    [Fact]
    public void ManifestThatIsNotUtf8_IsInvalid()
    {
        var archive = Archive(zip =>
        {
            Write(zip, "manifest.json", ManifestWithBadByte());
            Write(zip, "index.md", "# Doc\n");
        });
        var local = Path.GetTempFileName();
        try
        {
            var before = File.ReadAllBytes(archive);

            var result = MdzArchive.Validate(archive);
            Assert.False(result.IsValid);
            Assert.Contains(result.Errors, e => e.StartsWith("ERR_MANIFEST_INVALID", StringComparison.Ordinal) && e.Contains("UTF-8"));

            Assert.Equal("ERR_MANIFEST_INVALID", MdzSpec.ErrorCode(Assert.Throws<InvalidOperationException>(() => MdzArchive.ReadManifest(archive))));
            Assert.Null(MdzArchive.ResolveEntryPoint(archive)); // never falls back to another file
            Assert.Equal("ERR_MANIFEST_INVALID", MdzSpec.ErrorCode(Assert.Throws<InvalidOperationException>(() => MdzArchive.AddFile(archive, "notes.md", local))));
            Assert.Equal(before, File.ReadAllBytes(archive));
        }
        finally
        {
            File.Delete(local);
            File.Delete(archive);
        }
    }

    [Fact]
    public void ProvidedManifestThatIsNotUtf8_IsRejected()
    {
        var manifest = Path.GetTempFileName();
        var index = Path.GetTempFileName();
        var output = Path.Combine(Path.GetTempPath(), $"mdzip-core-tests-{Guid.NewGuid():N}.mdz");
        try
        {
            File.WriteAllBytes(manifest, ManifestWithBadByte());
            File.WriteAllText(index, "# Doc\n");

            var ex = Assert.Throws<InvalidOperationException>(() =>
                MdzArchive.CreateFromFiles(output, [("manifest.json", manifest), ("index.md", index)]));

            Assert.Equal("ERR_MANIFEST_INVALID", MdzSpec.ErrorCode(ex));
            Assert.False(File.Exists(output));
        }
        finally
        {
            File.Delete(manifest);
            File.Delete(index);
            File.Delete(output);
        }
    }

    [Fact]
    public void ManifestWithBom_StillReads()
    {
        var archive = Archive(zip =>
        {
            Write(zip, "manifest.json", [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes("""{ "spec": { "version": "1.2.0" }, "entryPoint": "index.md", "title": "Café" }""")]);
            Write(zip, "index.md", "# Doc\n");
        });
        try
        {
            Assert.Equal("Café", MdzArchive.ReadManifest(archive)!.Title);
            Assert.True(MdzArchive.Validate(archive).IsValid);
        }
        finally
        {
            File.Delete(archive);
        }
    }

    [Fact]
    public void TextThatIsNotUtf8_Throws()
    {
        var archive = Archive(zip =>
        {
            Write(zip, "manifest.json", """{ "spec": { "version": "1.2.0" }, "entryPoint": "index.md" }""");
            Write(zip, "index.md", [.. Encoding.UTF8.GetBytes("# Caf"), 0xE9, .. Encoding.UTF8.GetBytes("\n")]); // Latin-1 é
        });
        try
        {
            var ex = Assert.Throws<InvalidDataException>(() => MdzArchive.ReadText(archive, "index.md"));
            Assert.Contains("index.md", ex.Message);
            Assert.Contains("UTF-8", ex.Message);

            using (var open = MdzArchive.Open(archive))
                Assert.Throws<InvalidDataException>(() => open.ReadText("index.md"));

            // The bytes are still there to decode some other way. OpenWorkspace reads every document, so it throws too.
            Assert.Equal(0xE9, MdzArchive.ReadBytes(archive, "index.md")[5]);
            Assert.Throws<InvalidDataException>(() => MdzArchive.OpenWorkspace(archive));

            // The image check skips a document it can't read rather than failing the whole validation.
            Assert.True(MdzArchive.Validate(archive).IsValid);
        }
        finally
        {
            File.Delete(archive);
        }
    }

    [Fact]
    public void TextWithBom_ReadsWithoutIt()
    {
        var archive = Archive(zip => Write(zip, "index.md", [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes("# Café\n")]));
        try
        {
            Assert.Equal("# Café\n", MdzArchive.ReadText(archive, "index.md"));
        }
        finally
        {
            File.Delete(archive);
        }
    }
}
