using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using Lokad.Bash.Helpers;

namespace Lokad.Bash.Evaluation;

/// <summary>
/// Identifies shell builtins known to command resolution, including host-backed builtins.
/// </summary>
internal enum BuiltinKind
{
    Colon,
    True,
    False,
    Exit,
    Break,
    Continue,
    Return,
    Let,
    Test,
    Pwd,
    Cd,
    Echo,
    Printf,
    Read,
    Unset,
    Dirs,
    Pushd,
    Popd,
    Export,
    Readonly,
    Mapfile,
    Hash,
    Shift,
    Set,
    Shopt,
    Exec,
    Declare,
    Local,
    Caller,
    Source,
    Eval,
    Getopts,
    Compgen,
    ApplyPatch,
    Command,
    Type,
    Builtin,
    Help,
    Trap
}

/// <summary>
/// Provides the authoritative mapping from command names to shell builtins.
/// </summary>
internal static class BuiltinClassification
{
    private static readonly BuiltinRegistration[] Registered =
    [
        new(":", BuiltinKind.Colon),
        new("true", BuiltinKind.True),
        new("false", BuiltinKind.False),
        new("exit", BuiltinKind.Exit),
        new("break", BuiltinKind.Break),
        new("continue", BuiltinKind.Continue),
        new("return", BuiltinKind.Return),
        new("let", BuiltinKind.Let),
        new("test", BuiltinKind.Test),
        new("[", BuiltinKind.Test),
        new("pwd", BuiltinKind.Pwd),
        new("cd", BuiltinKind.Cd),
        new("echo", BuiltinKind.Echo),
        new("printf", BuiltinKind.Printf),
        new("read", BuiltinKind.Read),
        new("unset", BuiltinKind.Unset),
        new("dirs", BuiltinKind.Dirs),
        new("pushd", BuiltinKind.Pushd),
        new("popd", BuiltinKind.Popd),
        new("export", BuiltinKind.Export),
        new("readonly", BuiltinKind.Readonly),
        new("mapfile", BuiltinKind.Mapfile),
        new("readarray", BuiltinKind.Mapfile),
        new("hash", BuiltinKind.Hash),
        new("shift", BuiltinKind.Shift),
        new("set", BuiltinKind.Set),
        new("shopt", BuiltinKind.Shopt),
        new("exec", BuiltinKind.Exec),
        new("declare", BuiltinKind.Declare),
        new("typeset", BuiltinKind.Declare),
        new("local", BuiltinKind.Local),
        new("caller", BuiltinKind.Caller),
        new("source", BuiltinKind.Source),
        new(".", BuiltinKind.Source),
        new("eval", BuiltinKind.Eval),
        new("getopts", BuiltinKind.Getopts),
        new("compgen", BuiltinKind.Compgen),
        new("apply_patch", BuiltinKind.ApplyPatch),
        new("command", BuiltinKind.Command),
        new("type", BuiltinKind.Type),
        new("builtin", BuiltinKind.Builtin),
        new("help", BuiltinKind.Help),
        new("trap", BuiltinKind.Trap),
    ];

    private static readonly Dictionary<string, BuiltinRegistration> ByName =
        Registered.ToDictionary(static entry => entry.Name, StringComparer.Ordinal);

    /// <summary>Evaluator builtin topics from command resolution; host commands provide their own help.</summary>
    public static IReadOnlyList<BuiltinRegistration> Entries { get; } =
        Registered.Where(static entry => entry.Kind != BuiltinKind.ApplyPatch)
            .OrderBy(static entry => entry.Name, StringComparer.Ordinal).ToArray();

    public static bool TryResolve(ReadOnlySpan<char> word, out BuiltinKind kind)
    {
        if (ByName.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(word, out var registration))
        {
            kind = registration.Kind;
            return true;
        }

        kind = default;
        return false;
    }

    private static readonly int MaximumNameLength = Registered.Max(static entry => entry.Name.Length);

    public static bool TryResolve(ReadOnlySpan<byte> word, out BuiltinKind kind) => TryResolve(word, out _, out kind);

    /// <summary>Returns the registered spelling and kind for a byte-valued builtin name.</summary>
    public static bool TryResolve(ReadOnlySpan<byte> word, [NotNullWhen(true)] out string? name, out BuiltinKind kind)
    {
        var entry = FindRegistration(word);
        name = entry?.Name;
        kind = entry?.Kind ?? default;
        return entry != null;
    }

    internal static BuiltinRegistration? FindRegistration(ReadOnlySpan<byte> word)
    {
        if (word.Length > MaximumNameLength)
            return null;
        Span<char> spelling = stackalloc char[MaximumNameLength];
        for (var index = 0; index < word.Length; index++)
        {
            if (word[index] > 127)
                return null;
            spelling[index] = (char)word[index];
        }
        return ByName.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(spelling[..word.Length], out var entry)
            ? entry : null;
    }
}

/// <summary>A classified builtin name, with its UTF-8 spelling retained for help pattern matching.</summary>
internal sealed record BuiltinRegistration
{
    public string Name { get; }
    public BuiltinKind Kind { get; }
    public ShellValue NameValue { get; }
    public ReadOnlyMemory<byte> NameBytes => NameValue.Bytes;
    internal IReadOnlyList<ShellValue> NameOnlyOperands { get; }
    internal Evaluation.CommandResolution.Builtin Resolution { get; }

    public BuiltinRegistration(string name, BuiltinKind kind)
    {
        Name = name;
        Kind = kind;
        NameValue = ShellValue.FromBytes(Utf8Text.Encode(name));
        NameOnlyOperands = Array.AsReadOnly<ShellValue>([NameValue]);
        Resolution = Evaluation.CommandResolution.CreateBuiltin(name, kind);
    }

    public void Deconstruct(out string name, out BuiltinKind kind) =>
        (name, kind) = (Name, Kind);
}
