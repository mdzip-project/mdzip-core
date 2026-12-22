using MDZip.Core;

namespace MDZip.Core.Tests;

/// <summary>
/// <c>Validate</c> warns about images a document uses that aren't in the archive (mdzip-core#4).
/// Cases and warning text follow core-js's tests/errors-producer-images.test.mjs (core-js#7).
/// </summary>
public class MissingImageValidationTests
{
    private static ValidationResult ValidateEntries(Dictionary<string, string> entries, MdzValidateOptions? options = null)
    {
        entries.TryAdd("manifest.json", """{ "spec": { "version": "1.2.0" }, "entryPoint": "index.md" }""");
        var archivePath = TestFixtureHelper.CreateTempArchive(entries);
        try
        {
            return MdzArchive.Validate(archivePath, options);
        }
        finally
        {
            File.Delete(archivePath);
        }
    }

    [Fact]
    public void WarnsAboutImagesNotInTheArchive_OncePerDocument_WithCaseSuggestion()
    {
        var result = ValidateEntries(new()
        {
            ["index.md"] = "# A\n\n![ok](images/a.png)\n\n![gone](images/gone.png)\n\n<img src=\"images/also-gone.png\" alt=\"x\">\n\n![twice](images/gone.png)\n",
            ["docs/guide.md"] = "![up](../images/a.png) ![case](../Images/A.png)\n",
            ["images/a.png"] = "png",
        });

        Assert.True(result.IsValid);
        Assert.Empty(result.Errors);
        Assert.Equal(
        [
            "docs/guide.md uses image \"../Images/A.png\", which is not in the archive. (Did you mean \"images/a.png\"? Paths are case-sensitive.)",
            "index.md uses image \"images/gone.png\", which is not in the archive.",
            "index.md uses image \"images/also-gone.png\", which is not in the archive.",
        ], result.Warnings);
    }

    [Fact]
    public void WebDataAndOutsideTheArchiveImages_AreNotReported()
    {
        var result = ValidateEntries(new()
        {
            ["index.md"] = "![w](https://example.com/x.png) ![d](data:image/png;base64,AA==) ![o](../outside.png) ![r](/root.png)\n",
        });

        Assert.Empty(result.Warnings);
    }

    [Fact]
    public void EveryImagePresent_NoImageWarnings()
    {
        var result = ValidateEntries(new()
        {
            ["index.md"] = "![a](images/my%20photo.png) <img src=\"images/my photo.png\">\n",
            ["images/my photo.png"] = "png",
        });

        Assert.Empty(result.Warnings);
    }

    [Fact]
    public void ImagesInCodeExamples_AreNotReported()
    {
        var result = ValidateEntries(new()
        {
            ["index.md"] = "`![example](missing.png)`\n\n```\n<img src=\"example.png\">\n```\n\n![broken](broken.png)\n",
        });

        Assert.Equal(["index.md uses image \"broken.png\", which is not in the archive."], result.Warnings);
    }

    [Fact]
    public void MissingReferenceStyleImage_IsReported_ByItsDefinition()
    {
        var result = ValidateEntries(new()
        {
            ["index.md"] = "![Logo][logo] ![Logo again][logo]\n\n[logo]: images/logo.png\n",
        });

        Assert.Equal(["index.md uses image \"images/logo.png\", which is not in the archive."], result.Warnings);
    }

    [Fact]
    public void CheckImagesFalse_AndOpenWorkspace_SkipTheImageCheck()
    {
        var entries = new Dictionary<string, string>
        {
            ["manifest.json"] = """{ "spec": { "version": "1.2.0" }, "entryPoint": "index.md" }""",
            ["index.md"] = "![gone](images/gone.png)\n",
        };

        Assert.Single(ValidateEntries(new(entries)).Warnings);
        Assert.Single(ValidateEntries(new(entries), new MdzValidateOptions()).Warnings);
        Assert.Empty(ValidateEntries(new(entries), new MdzValidateOptions { CheckImages = false }).Warnings);

        var archivePath = TestFixtureHelper.CreateTempArchive(entries);
        try
        {
            Assert.Empty(MdzArchive.OpenWorkspace(archivePath).Validation.Warnings);
        }
        finally
        {
            File.Delete(archivePath);
        }
    }
}
