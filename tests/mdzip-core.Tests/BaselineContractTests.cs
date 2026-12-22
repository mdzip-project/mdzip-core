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
}
