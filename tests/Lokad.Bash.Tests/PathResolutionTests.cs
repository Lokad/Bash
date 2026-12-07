using Lokad.Bash.Helpers;
using Lokad.Bash.Files;
using System.Text;

namespace Lokad.Bash.Tests;

public sealed class PathResolutionTests
{
    [Theory]
    [InlineData("", "新/🙂")]
    [InlineData("章🙂", "章🙂/新/🙂")]
    [InlineData("章🙂//", "章🙂//新/🙂")]
    [InlineData("/", "/新/🙂")]
    public void ChildSeparatesDisplayBytesFromCanonicalAndLookupPaths(string prefix, string expected)
    {
        var lookup = new FilePathLookup(RawShellPath.Parse("/base/link/../"), ShellPath.Root, FileLinkFollowing.Follow);
        var parent = new ResolvedPath(Utf8Text.Encode(prefix), new ShellPath("/base"), lookup);
        var child = parent.Child("新/🙂", FileLinkFollowing.NoFollow);

        Assert.Equal(Utf8Text.Encode(expected).ToArray(), child.Display.ToArray());
        Assert.Equal("/base/新/🙂", child.Absolute.Path);
        Assert.Equal("/base/link/../新/🙂", child.Lookup.Path);
        Assert.Equal(FileLinkFollowing.NoFollow, child.Lookup.LinkFollowing);
        Assert.Equal(8 * (Math.Max(Utf8Text.Encode(prefix).Length, lookup.Path.Length) + 32), parent.EstimateMemoryBytes(32));
    }

    [Fact]
    public void ChildRejectsInvalidSuffixBeforeValidatingAuthoredDisplay()
    {
        var bytes = new byte[] { (byte)'a', 0xff };
        var parent = new ResolvedPath(bytes, ShellPath.Root);
        Assert.False(parent.TryChild("../name", out _));
        var expected = Assert.Throws<DecoderFallbackException>(() => Utf8Text.Decode(bytes));
        var actual = Assert.Throws<DecoderFallbackException>(() => parent.Child("valid"));
        Assert.Equal(expected.Index, actual.Index);
        Assert.Equal(expected.BytesUnknown, actual.BytesUnknown);
        Assert.Equal(expected.Message, actual.Message);
    }

    [Fact]
    public void ChildRejectsAnInvalidSurrogateAtThePathBoundary()
    {
        const string prefix = "章🙂";
        const string child = "a\ud800";
        var parent = new ResolvedPath(Utf8Text.Encode(prefix), ShellPath.Root);
        Assert.False(parent.TryChild(child, out _));
        Assert.Throws<ArgumentException>("name", () => parent.Child(child));
    }

    [Fact]
    public void ResolveRejectsMalformedUtf16BeforeEncodingDisplayBytes()
    {
        const string raw = "./\ud800/../file";
        Assert.False(PathResolution.TryResolveArgument(raw, ShellPath.Root, out _));
        Assert.False(PathResolution.TryResolveReadArgument(raw, ShellPath.Root, out _));
        Assert.Throws<FormatException>(() => PathResolution.ResolveArgument(raw, ShellPath.Root));
        Assert.Throws<FormatException>(() => PathResolution.ResolveReadArgument(raw, ShellPath.Root));
    }

    [Fact]
    public void FitsPathLimits_CountsPreservedInteriorSeparators()
    {
        var path = string.Join('/', Enumerable.Repeat("x", 63));
        var repeatedSlash = path.Insert(path.IndexOf('/'), "/");

        Assert.True(PathResolution.FitsPathLimits("/base", "//" + path + "///"));
        Assert.False(PathResolution.FitsPathLimits("/base", repeatedSlash));
        Assert.True(PathResolution.FitsPathLimits("", repeatedSlash));
    }

    [Fact]
    public void FitsPathLimits_AccountsForTheJoinAndTheRawLength()
    {
        Assert.True(PathResolution.FitsPathLimits("/base", new string('x', 4090)));
        Assert.False(PathResolution.FitsPathLimits("/base", new string('x', 4091)));
        Assert.True(PathResolution.FitsPathLimits("", new string('/', 4096)));
        Assert.False(PathResolution.FitsPathLimits("", new string('/', 4097)));
    }

    [Theory]
    [InlineData(FilePathKind.Other)]
    [InlineData(FilePathKind.BlockDevice)]
    [InlineData(FilePathKind.CharacterDevice)]
    [InlineData(FilePathKind.Fifo)]
    [InlineData(FilePathKind.Socket)]
    public async Task ClassifyMissingPath_ReportsSpecialFileAncestorsAsNotDirectory(FilePathKind ancestorKind)
    {
        var host = new TestOperationVisitor([]);
        host.EnqueuePathInfo(FilePathInfo.FromKind(FilePathKind.Missing));
        host.EnqueuePathInfo(FilePathInfo.FromKind(ancestorKind));

        var kind = await PathResolution.ClassifyMissingPathAsync(new ShellPath("/special/missing/child"),
            static path => path.Parent,
            (path, token) => host.GetPathKindAsync(new FilePathLookup(path, FileLinkFollowing.Follow), token), CancellationToken.None);

        Assert.Equal(OperationErrorKind.NotDirectory, kind);
        Assert.Equal(new[] { "/special/missing", "/special" }, host.PathInfoRequests.Select(path => path.Path));
    }

    [Theory]
    [InlineData("./a//../b/", "/base", "/base/b")]
    [InlineData("/other/路径", "/base", "/other/路径")]
    [InlineData(@"  a\b  ", "/base", @"/base/  a\b  ")]
    public void TryResolveArgument_PreservesDisplayAndMatchesThrowingResolution(string raw, string current, string expected)
    {
        var directory = new ShellPath(current);
        Assert.True(PathResolution.TryResolveArgument(raw, directory, out var result));
        Assert.Equal(expected, result.Absolute.Path);
        Assert.Equal(raw, Utf8Text.Decode(result.Display));
        Assert.Equal(PathResolution.ResolveArgument(raw, directory).Absolute, result.Absolute);
    }

    [Theory]
    [InlineData("", typeof(FormatException))]
    [InlineData("a\0b", typeof(FormatException))]
    [InlineData("a\rb", typeof(FormatException))]
    [InlineData("a\nb", typeof(FormatException))]
    [InlineData("a\u007fb", typeof(FormatException))]
    [InlineData("../file", typeof(ShellPathException))]
    [InlineData("/a/../../file", typeof(ShellPathException))]
    public void TryResolveArgument_RejectsInvalidPathsWithoutThrowing(string raw, Type exceptionType)
    {
        Assert.False(PathResolution.TryResolveArgument(raw, ShellPath.Root, out _));
        var thrown = Assert.Throws(exceptionType, () => PathResolution.ResolveArgument(raw, ShellPath.Root));
        var original = Assert.Throws(exceptionType, () => RawShellPath.Parse(raw, null).ToAbsolute(ShellPath.Root));
        Assert.Equal(original.Message, thrown.Message);
    }

    [Theory]
    [InlineData("", "/", "/")]
    [InlineData(".", "/", "/")]
    [InlineData("a/b", "/", "/a/b")]
    [InlineData("a/./b", "/", "/a/b")]
    [InlineData("a/../b", "/", "/b")]
    [InlineData("/a//b///c", "/", "/a/b/c")]
    [InlineData("../x", "/a/b", "/a/x")]
    [InlineData("..", "/a", "/")]
    [InlineData("/already/absolute", "/ignored", "/already/absolute")]
    [InlineData("  a  ", "/", "/  a  ")]
    [InlineData(@"a\b", "/", @"/a\b")]
    public void ResolveAbsolute_NormalizesAsExpected(string path, string currentDirectory, string expected)
    {
        var actual = PathResolution.ResolveAbsolute(path, currentDirectory);

        Assert.Equal(expected, actual);
    }

    [Fact]
    public void ResolveAbsolute_UsesRootWhenCurrentDirectoryIsInvalid()
    {
        var actual = PathResolution.ResolveAbsolute("a", "relative");

        Assert.Equal("/a", actual);
    }

    [Fact]
    public void ResolveAbsolute_ReturnsRootWhenBothPathAndCurrentDirectoryAreInvalid()
    {
        var actual = PathResolution.ResolveAbsolute(string.Empty, "relative");

        Assert.Equal("/", actual);
    }

    [Fact]
    public void ResolveAbsolute_PreservesCurrentDirectorySpellingForEmptyPath()
    {
        Assert.Equal("/reports/./daily//", PathResolution.ResolveAbsolute(string.Empty, "/reports/./daily//"));
    }
}
