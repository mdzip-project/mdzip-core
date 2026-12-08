namespace MDZip.Core.Tests;

/// <summary>The format's names (spec Section 10) and the Apple type identifier.</summary>
public class FileTypeTests
{
    [Fact]
    public void Names()
    {
        Assert.Equal("mdz", MdzSpec.FileExtension);
        Assert.Equal("application/vnd.mdzip+zip", MdzSpec.MimeType);
        Assert.Equal(["application/vnd.mdzip"], MdzSpec.MimeTypeAliases);
        Assert.Equal("org.mdzip.mdz", MdzSpec.AppleTypeIdentifier);
        Assert.Equal("1.2.2", MdzSpec.SpecVersion);
    }

    [Theory]
    [InlineData("application/vnd.mdzip+zip")]
    [InlineData("application/vnd.mdzip")]
    [InlineData("Application/VND.MDZip+ZIP")]
    [InlineData(" application/vnd.mdzip+zip ; charset=binary")]
    [InlineData("application/vnd.mdzip;x=1")]
    public void IsMimeType_AcceptsBothNames(string mediaType) => Assert.True(MdzSpec.IsMimeType(mediaType));

    [Theory]
    [InlineData("application/zip")]
    [InlineData("application/vnd.mdzip+json")]
    [InlineData("application/vnd.mdzipx")]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("text/markdown")]
    [InlineData("application/vnd.mdzıp")] // dotless ı: no culture-aware lowercasing
    public void IsMimeType_RejectsOthers(string? mediaType) => Assert.False(MdzSpec.IsMimeType(mediaType));
}
