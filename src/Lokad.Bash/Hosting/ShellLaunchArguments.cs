using System;
using System.Collections.Generic;
using Lokad.Bash.Evaluation;

namespace Lokad.Bash;

/// <summary>Selects the reader and options for the supported same-host launch forms.</summary>
internal readonly record struct ShellLaunchArguments(
    int ReaderIndex, bool CommandString, ShellOption EnabledOptions,
    ShellLaunchError Error, ShellValue ErrorOperand)
{
    internal int ErrorExitCode { get; init; }
    internal byte ErrorFlag { get; init; }

    internal static ShellLaunchArguments Parse(IReadOnlyList<ShellValue> arguments)
    {
        var index = 0;
        var commandString = false;
        var enabledOptions = ShellOptions.Default;
        // Bash scans its named launch flags before it considers short option groups.
        for (; index < arguments.Count; index++)
        {
            var spelling = arguments[index];
            var bytes = spelling.Bytes.Span;
            if (bytes.Length < 2 || bytes[0] != (byte)'-')
                break;

            var doubleDash = bytes.Length > 2 && bytes[1] == (byte)'-';
            var name = bytes[(doubleDash ? 2 : 1)..];
            // The hosted reader runs without profile or rc input.
            if (name.SequenceEqual("noprofile"u8) || name.SequenceEqual("norc"u8))
                continue;
            if (name.SequenceEqual("verbose"u8))
            {
                enabledOptions |= ShellOption.Verbose;
                continue;
            }
            if (doubleDash)
                return Failure(ShellLaunchError.InvalidLongOption, spelling, 2);
            break;
        }

        ShellValue? invalidShoptName = null;
        ShellLaunchArguments? unsupportedFlag = null;
        while (index < arguments.Count)
        {
            var group = arguments[index].Bytes.Span;
            if (group.SequenceEqual("--"u8) || group.SequenceEqual("-"u8))
            {
                index++;
                break;
            }
            if (group.IsEmpty || group[0] is not ((byte)'-' or (byte)'+'))
                break;

            var enable = group[0] == (byte)'-';
            var spelling = arguments[index++];
            foreach (var flag in group[1..])
            {
                if (flag == (byte)'c')
                {
                    commandString = true;
                    continue;
                }

                ShellOption option;
                if (flag is (byte)'o' or (byte)'O')
                {
                    if (index == arguments.Count)
                        return Failure(ShellLaunchError.MissingOptionName, spelling, 2);
                    var name = arguments[index++];
                    var setOptions = flag == (byte)'o';
                    option = ShellOptions.Find(name.Bytes.Span, setOptions);
                    if (option == ShellOption.None || !enable && (option & ShellOptions.Fixed) != 0)
                    {
                        if (setOptions)
                            return Failure(ShellLaunchError.InvalidSetOptionName, name, 2);
                        // Bash checks collected shopt names after selecting its reader.
                        invalidShoptName ??= name;
                        continue;
                    }
                }
                else
                {
                    option = ShellOptions.FindShortSetOption(flag);
                    if (option == ShellOption.None)
                    {
                        // These Bash flags are outside the hosted profile. Keep reading so a
                        // later malformed flag still gets the short-option diagnostic.
                        if (!"hkmpsirlDCEHPT"u8.Contains(flag))
                            return Failure(ShellLaunchError.InvalidFlag, spelling, EarlyErrorStatus()) with { ErrorFlag = flag };
                        unsupportedFlag ??= Failure(ShellLaunchError.UnsupportedFlag, spelling, 2) with { ErrorFlag = flag };
                        continue;
                    }
                }

                enabledOptions = enable ? enabledOptions | option : enabledOptions & ~option;
            }
        }

        if (commandString && index == arguments.Count)
            return Failure(ShellLaunchError.MissingCommandString, ShellValue.Empty, EarlyErrorStatus());
        if (invalidShoptName is { } invalid)
            return Failure(ShellLaunchError.InvalidOptionName, invalid, 2);
        if (unsupportedFlag is { } unavailable)
            return unavailable;
        return new ShellLaunchArguments(index, commandString, enabledOptions, ShellLaunchError.None, ShellValue.Empty);

        int EarlyErrorStatus() => (enabledOptions & ShellOption.Errexit) != 0 ? 1 : 2;

        static ShellLaunchArguments Failure(ShellLaunchError error, ShellValue operand, int status) =>
            new(0, false, ShellOptions.Default, error, operand) { ErrorExitCode = status };
    }
}

internal enum ShellLaunchError
{
    None, MissingCommandString, MissingOptionName, InvalidOptionName, InvalidSetOptionName,
    InvalidFlag, UnsupportedFlag, InvalidLongOption
}
