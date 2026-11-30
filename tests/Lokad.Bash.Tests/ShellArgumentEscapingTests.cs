using Lokad.Bash.Helpers;

namespace Lokad.Bash.Tests;

public sealed class ShellArgumentEscapingTests
{
    [Theory]
    [InlineData("", "''")]
    [InlineData("plain-text", "plain-text")]
    [InlineData("/tmp/file.txt", "/tmp/file.txt")]
    [InlineData("hello world", "'hello world'")]
    [InlineData("it's", "'it'\"'\"'s'")]
    [InlineData("é漢:_./-9", "é漢:_./-9")]
    [InlineData("é'' λ", "'é" + "'\"'\"'" + "'\"'\"'" + " λ'")]
    public void EscapeArgument_FormatsArgumentForShell(string argument, string expected)
    {
        var actual = ShellArgumentEscaping.EscapeArgument(argument);

        Assert.Equal(expected, actual);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EscapeArgumentAllocatesOnlyTheQuotedResult(bool apostrophes)
    {
        const string escapedApostrophe = "'\"'\"'";
        const int iterations = 32;
        var literal = new string('x', 2048);
        var argument = apostrophes ? "'" + literal + "'" : literal;
        var expected = apostrophes ? "'" + escapedApostrophe + literal + escapedApostrophe + "'" : literal;
        var maximumBytes = apostrophes ? (64L + 2L * expected.Length) * iterations : 0;
        var actual = string.Empty;

        AllocationAssert.SustainedReuse(() => actual = ShellArgumentEscaping.EscapeArgument(argument), iterations, maximumBytes);

        Assert.Equal(expected, actual);
    }

    [Fact]
    public void JoinArguments_FormatsCommandLine()
    {
        var actual = ShellArgumentEscaping.JoinArguments(["python", "-c", "print('hi there')"]);

        Assert.Equal("python -c 'print('\"'\"'hi there'\"'\"')'", actual);
    }
}
