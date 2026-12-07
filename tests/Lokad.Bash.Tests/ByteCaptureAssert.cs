namespace Lokad.Bash.Tests;

internal static class ByteCaptureAssert
{
    internal static void Empty(ReadOnlyMemory<byte> content)
    {
        if (content.IsEmpty)
            return;

        var prefix = content.Span[..Math.Min(content.Length, 64)];
        Assert.Fail($"Expected an empty byte capture. Actual length {content.Length}. "
            + $"First {prefix.Length} bytes in hex {Convert.ToHexString(prefix)}.");
    }
}
