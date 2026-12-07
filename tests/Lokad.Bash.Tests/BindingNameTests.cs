using Lokad.Bash.Evaluation;

namespace Lokad.Bash.Tests;

public sealed class BindingNameTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BytePrefixComparisonsPreserveUncachedText(bool textIsPrefix)
    {
        BindingName text = "é";
        var bytes = BindingName.FromValue(ShellValue.FromBytes(new byte[] { 0xc3, 0xa9, 0xff }));
        var allowance = new EvaluationMemory(new global::Lokad.Bash.Memory.MemoryGovernor(TestMemoryBudget.EvaluationBytes));
        var spelling = (textIsPrefix ? text : bytes).ToValue();
        var prefix = BindingName.FromValue(spelling);

        Assert.Equal(textIsPrefix, textIsPrefix
            ? bytes.StartsWith(spelling.Bytes.Span, prefix, allowance)
            : text.StartsWith(spelling.Bytes.Span, prefix, allowance));
        allowance.Finish(retainVariables: false);
    }

    [Theory]
    [InlineData("615BFF5D", "615BFF", true)]
    [InlineData("615BFF5D", "615BFE", false)]
    [InlineData("615BC3A95D", "615BC3", true)]
    [InlineData("615BC3A95D", "615BFF", false)]
    public void CachedBytePrefixComparisonsNeedNoCopies(string nameHex, string prefixHex, bool matches)
    {
        var name = BindingName.FromValue(ShellValue.FromBytes(Convert.FromHexString(nameHex)));
        var spelling = ShellValue.FromBytes(Convert.FromHexString(prefixHex));
        var prefix = BindingName.FromValue(spelling);
        var allowance = new EvaluationMemory(new global::Lokad.Bash.Memory.MemoryGovernor(TestMemoryBudget.EvaluationBytes));

        Assert.Equal(matches, name.StartsWith(spelling.Bytes.Span, prefix, allowance));
        Assert.Equal(0, allowance.Workspace.Bytes);
        allowance.Finish(retainVariables: false);
    }

    [Fact]
    public void ByteNamesStayDistinctAcrossCopiesAndExports()
    {
        var spellings = new[] { "615BFF5D", "615BFE5D", "615BEFBFBD5D", "615BC3BF5D" };
        var names = spellings.Select(hex => BindingName.FromValue(ShellValue.FromBytes(Convert.FromHexString(hex)))).ToArray();
        var variables = Variables.CreateInitial(names.ToDictionary(name => name, _ => ShellValue.FromText("outer")), []);
        foreach (var name in names) variables.SetExported(name, true);

        var clone = variables.Clone();
        clone.SetScalarIgnoringReadonly(names[0], ShellValue.FromText("inner"));
        Assert.True(variables.TryGetScalar(names[0], out var original));
        Assert.Equal("outer", original.ToUtf8String());
        clone.CopyBindingFrom(variables, names[0]);

        var exports = clone.BuildExportedEnvironment();
        Assert.Equal(spellings.Length, exports.Count);
        foreach (var spelling in spellings)
        {
            var name = BindingName.FromValue(ShellValue.FromBytes(Convert.FromHexString(spelling)));
            Assert.Equal(spelling.Length / 2, name.ByteLength);
            var exported = Assert.Single(exports, entry => entry.Name == name);
            Assert.Equal(spelling, Convert.ToHexString(exported.Name.ToValue().Bytes.Span));
            Assert.Equal("outer", exported.Value.ToUtf8String());
        }
    }

    [Theory]
    [InlineData("", 0)]
    [InlineData("ordinary", 8)]
    [InlineData("a[é]", 5)]
    [InlineData("a[é🙂]", 9)]
    public void TextAndByteSpellingsHaveTheSameIdentity(string text, int length)
    {
        BindingName name = text;
        var parsed = BindingName.FromValue(ShellValue.FromText(text));
        Assert.Equal(name, parsed);
        Assert.Equal(name.GetHashCode(), parsed.GetHashCode());
        Assert.Equal(ShellValue.FromText(text), parsed.ToValue());
        Assert.Equal(length, name.ByteLength);
        Assert.Equal(length, parsed.ByteLength);
        Assert.Equal(length, name.WithEncodedSpelling().ByteLength);
        if (text.Length == 0) Assert.Equal(BindingName.Empty, parsed);
    }
}
