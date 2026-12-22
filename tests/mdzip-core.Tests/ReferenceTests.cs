using MDZip.Core;

namespace MDZip.Core.Tests;

/// <summary>
/// <see cref="MdzArchive.FindReferences"/>: images and links. Image references ignore code
/// examples (mdzip-core#6). Cases follow core-js's
/// tests/image-code.test.mjs (core-js 2.1.2, #8 and #11), so both libraries agree.
/// </summary>
public class ReferenceTests
{
    private static string[] Targets(string markdown) =>
        Images(markdown).Select(reference => reference.Target).ToArray();

    private static MdzReference[] Images(string markdown) =>
        MdzArchive.FindReferences(markdown).Where(reference => reference.IsImage).ToArray();

    private static MdzReference[] Links(string markdown) =>
        MdzArchive.FindReferences(markdown).Where(reference => !reference.IsImage).ToArray();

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

        var references = MdzArchive.FindReferences(markdown);

        Assert.Equal(3, references.Count);
        Assert.Equal(MdzReferenceKind.Html, references[0].Kind);
        Assert.Equal("a.png", markdown.Substring(references[0].TargetStart, references[0].TargetLength));
        Assert.Equal(MdzReferenceKind.Markdown, references[1].Kind);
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
        foreach (var reference in MdzArchive.FindReferences(markdown).Reverse())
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
    public void ReferenceStyleImages_ReturnTheirDefinitions_OncePerDefinition()
    {
        var markdown = string.Join("\n",
            "# Doc",
            "",
            "![Full][shot] and ![Again][SHOT] and ![Collapsed][] and ![shortcut]",
            "",
            "A [plain link][unused] is not an image.",
            "",
            "[shot]: images/shot.png \"A shot\"",
            "[collapsed]: <images/my photo.png>",
            "[Shortcut]:",
            "  images/short\\(1\\).png",
            "  'Title on the next line'",
            "[unused]: images/unused.png");

        var references = Images(markdown);

        Assert.All(references, reference => Assert.Equal(MdzReferenceKind.ReferenceDefinition, reference.Kind));
        Assert.Equal(["images/shot.png", "images/my photo.png", "images/short(1).png"], references.Select(r => r.Target));
        Assert.Equal(
            ["images/shot.png", "images/my photo.png", "images/short\\(1\\).png"],
            references.Select(r => markdown.Substring(r.TargetStart, r.TargetLength)));
    }

    [Theory]
    // The first definition of a label wins.
    [InlineData("![a][x]\n\n[x]: first.png\n[x]: second.png", "first.png")]
    // Labels match case-insensitively, with whitespace collapsed.
    [InlineData("![a][My   Label]\n\n[my label]: label.png", "label.png")]
    // Indented up to three spaces; CRLF line endings.
    [InlineData("![a][x]\r\n\r\n   [x]: crlf.png\r\n", "crlf.png")]
    // After a heading, no blank line is needed.
    [InlineData("## Images\n[x]: heading.png\n\n![a][x]", "heading.png")]
    public void ReferenceDefinitions_FollowCommonMark(string markdown, string expected)
    {
        Assert.Equal([expected], Targets(markdown));
    }

    [Theory]
    // No definition for the label.
    [InlineData("![a][missing]")]
    // A definition can't interrupt a paragraph.
    [InlineData("![a][x]\nText\n[x]: para.png")]
    // Four spaces is indented code.
    [InlineData("![a][x]\n\n    [x]: code.png")]
    // Definitions and images in code are ignored.
    [InlineData("`![a][x]`\n\n[x]: inline.png")]
    [InlineData("![a][x]\n\n```\n[x]: fenced.png\n```")]
    // Footnotes aren't reference definitions.
    [InlineData("![a][^1]\n\n[^1]: note.png")]
    // Text after the destination makes it not a definition.
    [InlineData("![a][x]\n\n[x]: x.png trailing")]
    // Inside an HTML block, both are raw HTML.
    [InlineData("<div>\n![a][x]\n[x]: html.png\n</div>")]
    public void NotAReferenceStyleImage(string markdown)
    {
        Assert.Empty(Targets(markdown));
    }

    [Fact]
    public void ReferenceDefinitionSpan_RewritesEveryImageThatUsesIt()
    {
        var markdown = "![One][logo] ![Two][logo]\n\n[logo]: images/logo.png\n";

        var reference = Assert.Single(MdzArchive.FindReferences(markdown));
        var rewritten = markdown[..reference.TargetStart] + "https://example.test/logo.png"
            + markdown[(reference.TargetStart + reference.TargetLength)..];

        Assert.Equal("![One][logo] ![Two][logo]\n\n[logo]: https://example.test/logo.png\n", rewritten);
    }

    [Fact]
    public void FindOrphanedAssets_CountsReferenceStyleImages()
    {
        var archivePath = TestFixtureHelper.CreateTempArchive(new Dictionary<string, string>
        {
            ["manifest.json"] = """{ "spec": { "version": "1.2.0" }, "entryPoint": "index.md" }""",
            ["index.md"] = "![Logo][logo]\n\n[logo]: images/logo.png\n",
            ["images/logo.png"] = "1",
        });

        try
        {
            var result = MdzArchive.FindOrphanedAssets(archivePath);

            Assert.Equal(["images/logo.png"], result.ReferencedAssetPaths);
            Assert.Empty(result.OrphanedAssetPaths);
        }
        finally
        {
            File.Delete(archivePath);
        }
    }

    [Fact]
    public void Links_AreReturned_AndToldApartFromImages()
    {
        var markdown = string.Join("\n",
            "See [the notes](notes.md \"Notes\") and [chapter 2](<chapters/two part.md#start>).",
            "[![Badge](images/badge.svg)](https://example.test/ci)",
            "<a href=\"appendix.md\">Appendix</a> and [glossary][gl].",
            "\\[not a link](escaped.md) and ![image](images/pic.png)",
            "",
            "[gl]: glossary.md");

        var links = Links(markdown);
        var images = Images(markdown);

        Assert.Equal(
            ["notes.md", "chapters/two part.md#start", "https://example.test/ci", "appendix.md", "glossary.md"],
            links.Select(r => r.Target));
        Assert.Equal(
            [MdzReferenceKind.Markdown, MdzReferenceKind.Markdown, MdzReferenceKind.Markdown, MdzReferenceKind.Html, MdzReferenceKind.ReferenceDefinition],
            links.Select(r => r.Kind));
        Assert.Equal(["images/badge.svg", "images/pic.png"], images.Select(r => r.Target));
        Assert.Equal("chapters/two part.md#start",
            markdown.Substring(links[1].TargetStart, links[1].TargetLength));
    }

    [Theory]
    // Code and HTML blocks hide links as they hide images.
    [InlineData("`[a](code.md)`")]
    [InlineData("```\n[a](fenced.md)\n```")]
    [InlineData("<div>\n[a](html.md)\n</div>")]
    // A definition line is not a shortcut link to itself.
    [InlineData("[x]: lonely.md")]
    // A shortcut with no definition, such as a task list box.
    [InlineData("- [x] done\n- [ ] to do")]
    public void NotALink(string markdown)
    {
        Assert.Empty(Links(markdown));
    }

    [Fact]
    public void DefinitionUsedByAnImageAndALink_IsReturnedOnce_AsAnImage()
    {
        var markdown = "![Logo][logo] and [the logo][logo]\n\n[logo]: images/logo.png\n[other]: other.md\n";

        var reference = Assert.Single(MdzArchive.FindReferences(markdown));

        Assert.Equal(MdzReferenceKind.ReferenceDefinition, reference.Kind);
        Assert.True(reference.IsImage);
        Assert.Equal("images/logo.png", reference.Target);
    }

    [Fact]
    public void FindOrphanedAssets_DoesNotCountLinksToImages()
    {
        var archivePath = TestFixtureHelper.CreateTempArchive(new Dictionary<string, string>
        {
            ["manifest.json"] = """{ "spec": { "version": "1.2.0" }, "entryPoint": "index.md" }""",
            ["index.md"] = "[Download the picture](images/big.png)\n",
            ["images/big.png"] = "1",
        });

        try
        {
            var result = MdzArchive.FindOrphanedAssets(archivePath);

            Assert.Empty(result.ReferencedAssetPaths);
            Assert.Equal(["images/big.png"], result.OrphanedAssetPaths);
            Assert.Empty(result.UnresolvedReferences);
        }
        finally
        {
            File.Delete(archivePath);
        }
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
