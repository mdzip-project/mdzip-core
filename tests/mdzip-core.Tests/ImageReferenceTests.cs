using MDZip.Core;

namespace MDZip.Core.Tests;

/// <summary>
/// Image references ignore code examples (mdzip-core#6). Cases follow core-js's
/// tests/image-code.test.mjs (core-js 2.1.2, #8 and #11), so both libraries agree.
/// </summary>
public class ImageReferenceTests
{
    private static string[] Targets(string markdown) =>
        MdzArchive.FindImageReferences(markdown).Select(reference => reference.Target).ToArray();

    [Fact]
    public void IgnoresCodeExamples_AndKeepsRealImages()
    {
        var markdown = string.Join("\r\n",
            "`![inline](inline.png)` and `<img src=\"inline-html.png\">`",
            "``a ` ![nested](nested.png)``",
            "`multi-line",
            "![multiline](multiline.png)`",
            "",
            "````markdown",
            "![fenced](fenced.png)",
            "```",
            "<img src=\"fenced-html.png\">",
            "`````",
            "~~~html",
            "<img src=\"tilde.png\">",
            "~~~~",
            "",
            "    ![indented](indented.png)",
            "",
            "\t<img src=\"tab.png\">",
            "",
            "![real](real.png)",
            "<img src=\"real-html.png\" title=\"a `backtick`\">",
            "<img src=\"`literal`.png\">");

        Assert.Equal(["real.png", "real-html.png", "`literal`.png"], Targets(markdown));
    }

    [Theory]
    [InlineData("```\n![a](a.png)\n~~~\n![b](b.png)")]
    [InlineData("~~~~\n![a](a.png)\n~~~\n![b](b.png)")]
    [InlineData("```\n![a](a.png)\n``` trailing text\n![b](b.png)")]
    [InlineData("```\n![a](a.png)")]
    public void FencesNeedMatchingMarkers_AndCloseOnlyOnAFenceOnlyLine(string markdown)
    {
        Assert.Empty(Targets(markdown));
    }

    [Theory]
    [InlineData("` unmatched ![a](a.png)")]
    [InlineData("\\`![a](a.png)\\`")]
    [InlineData("`` ![a](a.png) `")]
    [InlineData("Paragraph\n    ![a](a.png)")]
    public void UnmatchedAndEscapedBackticks_DoNotSwallowRealImages(string markdown)
    {
        Assert.Equal(["a.png"], Targets(markdown));
    }

    [Theory]
    // Ends at its closing tag, even on the same line (conditions 1-5).
    [InlineData("<pre>![a](y.png)</pre>\n![real](real.png)", "real.png")]
    [InlineData("<PRE class=\"x\">\n![a](y.png)\n</pre>\n![real](real.png)", "real.png")]
    [InlineData("<!-- ![a](c.png)\n![b](d.png) -->\n![real](real.png)", "real.png")]
    [InlineData("<?php ![a](p.png) ?>\n![real](real.png)", "real.png")]
    // Block-level tag (condition 6) and any complete tag alone on a line (condition 7): both end
    // at a blank line.
    [InlineData("<table><tr><td><code>![a](z.png)</code></td></tr>\n<tr><td>![b](w.png)</td></tr></table>\n\n![real](real.png)", "real.png")]
    [InlineData("<custom-box>\n![a](q.png)\n\n![real](real.png)", "real.png")]
    // Markdown between blank lines inside a wrapper is parsed again.
    [InlineData("<div align=\"right\">\n\n![me](me.png)\n\n</div>", "me.png")]
    public void MarkdownImageSyntaxInsideAnHtmlBlock_IsNotAnImage(string markdown, string expected)
    {
        Assert.Equal([expected], Targets(markdown));
    }

    [Theory]
    [InlineData("<table><tr><td><img src=\"cell.png\"> ![a](z.png)</td></tr></table>", "cell.png")]
    [InlineData("<pre>\n<img src=\"pre.png\">\n</pre>", "pre.png")]
    public void HtmlImgInsideAnHtmlBlock_StillCounts(string markdown, string expected)
    {
        Assert.Equal([expected], Targets(markdown));
    }

    [Theory]
    [InlineData("<code>![a](x.png)</code>")]
    [InlineData("<span>text</span> ![a](x.png)")]
    // Condition 7 can't interrupt a paragraph.
    [InlineData("Paragraph\n<custom-box>\n![a](x.png)")]
    // Indented four spaces is code, not HTML.
    [InlineData("    <div>\n\n![a](x.png)")]
    public void InlineTagsInAParagraph_DoNotStartAnHtmlBlock(string markdown)
    {
        Assert.Equal(["x.png"], Targets(markdown));
    }

    [Fact]
    public void ReturnsKind_AndTargetSpansInSourceOrder()
    {
        var markdown = "<img src=\"a.png\" width=\"420\">\n\n![b](< b b.png > \"Title\")\n\n![c](photo\\(1\\).png)\n\n`![x](x.png)`";

        var references = MdzArchive.FindImageReferences(markdown);

        Assert.Equal(3, references.Count);
        Assert.Equal(MdzImageReferenceKind.Html, references[0].Kind);
        Assert.Equal("a.png", markdown.Substring(references[0].TargetStart, references[0].TargetLength));
        Assert.Equal(MdzImageReferenceKind.Markdown, references[1].Kind);
        Assert.Equal("b b.png", references[1].Target);
        Assert.Equal("b b.png", markdown.Substring(references[1].TargetStart, references[1].TargetLength));
        Assert.Equal("photo(1).png", references[2].Target);
        Assert.Equal("photo\\(1\\).png", markdown.Substring(references[2].TargetStart, references[2].TargetLength));
    }

    [Fact]
    public void TargetSpans_RewriteInPlace_LastFirst()
    {
        var markdown = "# Post — ✅\n\n<p align=\"center\"><img src=\"images/tile.png\" alt=\"Tile\" width=\"420\" height=\"180\"></p>\n\n![Shot](images/shot.png \"A shot\")\n";

        var rewritten = markdown;
        foreach (var reference in MdzArchive.FindImageReferences(markdown).Reverse())
        {
            rewritten = rewritten[..reference.TargetStart]
                + "https://example.test/" + reference.Target
                + rewritten[(reference.TargetStart + reference.TargetLength)..];
        }

        Assert.Equal(
            "# Post — ✅\n\n<p align=\"center\"><img src=\"https://example.test/images/tile.png\" alt=\"Tile\" width=\"420\" height=\"180\"></p>\n\n![Shot](https://example.test/images/shot.png \"A shot\")\n",
            rewritten);
    }

    [Fact]
    public void FindOrphanedAssets_IgnoresCode_ButStillReportsActualMissingImages()
    {
        var archivePath = TestFixtureHelper.CreateTempArchive(new Dictionary<string, string>
        {
            ["manifest.json"] = """{ "spec": { "version": "1.2.0" }, "entryPoint": "index.md" }""",
            ["index.md"] = "`![example](missing.png)`\n\n```\n<img src=\"example.png\">\n```\n\n![real](used.png)\n![broken](broken.png)",
            ["example.png"] = "1",
            ["used.png"] = "2",
        });

        try
        {
            var result = MdzArchive.FindOrphanedAssets(archivePath, new MdzOrphanedAssetsOptions { ScanMode = "all-markdown" });

            Assert.Equal(["used.png"], result.ReferencedAssetPaths);
            Assert.Equal(["example.png"], result.OrphanedAssetPaths);
            var unresolved = Assert.Single(result.UnresolvedReferences);
            Assert.Equal("broken.png", unresolved.Reference);
            Assert.Equal("not-found", unresolved.Reason);
        }
        finally
        {
            File.Delete(archivePath);
        }
    }
}
