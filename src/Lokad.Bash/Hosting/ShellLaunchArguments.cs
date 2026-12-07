using System;
using System.Collections.Generic;
using Lokad.Bash.Evaluation;

namespace Lokad.Bash;

/// <summary>Selects the reader and options, or reports why launch arguments were rejected.</summary>
internal readonly struct ShellLaunchArguments
{
    internal ShellLaunchReader? Reader { get; }
    internal ShellLaunchRejection? Rejection { get; }

    private ShellLaunchArguments(ShellLaunchReader reader) => Reader = reader;
    private ShellLaunchArguments(ShellLaunchRejection rejection) => Rejection = rejection;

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
        ShellLaunchRejection? unsupportedFlag = null;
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
                            return Failure(ShellLaunchError.InvalidFlag, spelling, EarlyErrorStatus(), flag);
                        unsupportedFlag ??= new ShellLaunchRejection(ShellLaunchError.UnsupportedFlag, spelling, 2, flag);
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
            return new ShellLaunchArguments(unavailable);
        var kind = commandString ? ShellLaunchReaderKind.CommandString
            : index < arguments.Count ? ShellLaunchReaderKind.ScriptFile : ShellLaunchReaderKind.Absent;
        return new ShellLaunchArguments(new ShellLaunchReader(kind, index, enabledOptions));

        int EarlyErrorStatus() => (enabledOptions & ShellOption.Errexit) != 0 ? 1 : 2;

        static ShellLaunchArguments Failure(ShellLaunchError error, ShellValue operand, int status, byte? flag = null) =>
            new(new ShellLaunchRejection(error, operand, status, flag));
    }
}

internal enum ShellLaunchReaderKind { Absent, ScriptFile, CommandString }

internal readonly record struct ShellLaunchReader(ShellLaunchReaderKind Kind, int ArgumentIndex, ShellOption EnabledOptions);

internal readonly record struct ShellLaunchRejection(ShellLaunchError Kind, ShellValue Operand, int ExitCode, byte? Flag);

internal enum ShellLaunchError
{
    MissingCommandString, MissingOptionName, InvalidOptionName, InvalidSetOptionName,
    InvalidFlag, UnsupportedFlag, InvalidLongOption
}
