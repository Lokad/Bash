using Lokad.Bash.Commands;
using Lokad.Bash.Evaluation;
using Lokad.Bash.Memory;
using Lokad.Bash.Syntax;
using Lokad.Bash.Tests.EndToEnd;
using ShellEvaluation = Lokad.Bash.Evaluation.Evaluation;

namespace Lokad.Bash.Tests;

public sealed class EvaluationStartupTests
{
    private const string VersionInfoDeclaration = "declare -ar BASH_VERSINFO=([0]=\"5\" [1]=\"2\" [2]=\"21\" [3]=\"1\" [4]=\"release\" [5]=\"x86_64-pc-linux-gnu\")\n";

    [Theory]
    [InlineData("-e", nameof(ShellLaunchReaderKind.Absent), 1)]
    [InlineData("-e script.bash", nameof(ShellLaunchReaderKind.ScriptFile), 1)]
    [InlineData("-ec :", nameof(ShellLaunchReaderKind.CommandString), 1)]
    public void LaunchParserSelectsTheReaderAfterOptions(string arguments, string kind, int index)
    {
        var launch = ShellLaunchArguments.Parse(arguments.Split(' ').Select(ShellValue.FromText).ToArray());
        var reader = Assert.IsType<ShellLaunchReader>(launch.Reader);
        Assert.Null(launch.Rejection);
        Assert.Equal(kind, reader.Kind.ToString());
        Assert.Equal(index, reader.ArgumentIndex);
        Assert.True(reader.EnabledOptions.HasFlag(ShellOption.Errexit));
    }

    [Theory]
    [InlineData("-eiZ", nameof(ShellLaunchError.InvalidFlag), "-eiZ", 1, "Z")]
    [InlineData("-iO unknown", nameof(ShellLaunchError.InvalidOptionName), "unknown", 2, null)]
    [InlineData("-ic", nameof(ShellLaunchError.MissingCommandString), "", 2, null)]
    public void LaunchParserKeepsTheReachedArgumentFailure(string arguments, string kind, string operand, int status, string? flag)
    {
        var launch = ShellLaunchArguments.Parse(arguments.Split(' ').Select(ShellValue.FromText).ToArray());
        var rejection = Assert.IsType<ShellLaunchRejection>(launch.Rejection);
        Assert.Null(launch.Reader);
        Assert.Equal(kind, rejection.Kind.ToString());
        Assert.Equal(ShellValue.FromText(operand), rejection.Operand);
        Assert.Equal(status, rejection.ExitCode);
        Assert.Equal(flag == null ? null : (byte?)flag[0], rejection.Flag);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PublicInheritedStartupSelectsTheCommandAfterLeadingOptions(bool prepared)
    {
        const string source = """printf '%s:%s:%s:%s\n' "${BASH_EXECUTION_STRING+set}" "$0" "$1" "$BASHOPTS" """;
        var label = ShellValue.FromText("chosen");
        var first = ShellValue.FromText("first");
        var invocation = new CommandInvocation("bash",
            [ShellValue.FromText("+O"), ShellValue.FromText("localvar_inherit"), ShellValue.FromText("-c"),
                ShellValue.FromText(source), label, first],
            ShellPath.Root, [new("BASHOPTS", ShellValue.FromText("unknown_option:localvar_inherit"))], null, null, null);
        var script = prepared ? Parser.Parse(source) : new ParsedScript([new ScriptCommand(ShellSource.FromText(source))]);
        var evaluation = ShellEvaluationStartup.CreateInherited(invocation, script, label, [first]);
        await using var host = new TestHost();

        var result = await new Engine().RunAsync(evaluation, host, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("set:chosen:first:extquote:globskipdots:localvar_inherit:patsub_replacement:promptvars:sourcepath\n", host.StandardOutput.TextContent);
        ByteCaptureAssert.Empty(host.StandardError.Content);
        Assert.Contains("BASHOPTS", evaluation.ExportedVariables);
        Assert.Contains("BASHOPTS", evaluation.ReadonlyVariables);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BashVersionIsAnOrdinaryBindingWithTheTraceProfileAsItsDefault(bool prepared)
    {
        const string source = """
            declare -p BASH_VERSION
            f() { local -I BASH_VERSION; BASH_VERSION+=:local; printf '%s\n' "$BASH_VERSION"; }
            f
            ( BASH_VERSION=fork; printf '%s\n' "$BASH_VERSION" )
            printf '%s\n' "$BASH_VERSION"
            unset BASH_VERSION
            BASH_VERSION=custom
            PS4='[\v|\V|$BASH_VERSION] '
            set -x
            : reached
            """;
        var script = prepared ? Parser.Parse(source) : new ParsedScript([new ScriptCommand(ShellSource.FromText(source))]);
        await using var host = new TestHost();
        var result = await new Engine().RunAsync(new ShellEvaluation(script), host, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("declare -- BASH_VERSION=\"5.2.21(1)-release\"\n"
            + "5.2.21(1)-release:local\nfork\n5.2.21(1)-release\n", host.StandardOutput.TextContent);
        Assert.Equal("[5.2|5.2.21|custom] : reached\n", host.StandardError.TextContent);
    }

    [Theory]
    [InlineData(false, null)]
    [InlineData(true, null)]
    [InlineData(false, "inherited")]
    [InlineData(true, "")]
    public async Task InheritedBashVersionKeepsItsExportAttributeAndRestoresTheProfile(bool prepared, string? inherited)
    {
        const string source = "declare -p BASH_VERSION";
        var label = ShellValue.FromText("fixture");
        EnvironmentVariable[] environment = inherited == null ? [] : [new("BASH_VERSION", ShellValue.FromText(inherited))];
        var invocation = new CommandInvocation("bash", [ShellValue.FromText("-c"), ShellValue.FromText(source), label],
            ShellPath.Root, environment, null, null, null);
        var script = prepared ? Parser.Parse(source) : new ParsedScript([new ScriptCommand(ShellSource.FromText(source))]);
        var evaluation = ShellEvaluationStartup.CreateInherited(invocation, script, label, []);
        await using var host = new TestHost();
        var result = await new Engine().RunAsync(evaluation, host, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal($"declare {(inherited == null ? "--" : "-x")} BASH_VERSION=\"5.2.21(1)-release\"\n",
            host.StandardOutput.TextContent);
        Assert.Equal(inherited != null, evaluation.ExportedVariables.Contains("BASH_VERSION"));
        ByteCaptureAssert.Empty(host.StandardError.Content);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task VersionInfoUsesTheFixedReferenceBuildAcrossForks(bool prepared)
    {
        const string source = """
            declare -p BASH_VERSINFO
            printf '<%s>' "${!BASH_VERSINFO[@]}"
            printf '\n'
            BASH_VERSION=custom
            (printf '%s:%s\n' "${#BASH_VERSINFO[@]}" "${BASH_VERSINFO[-1]}")
            version=$(printf '%s' "${BASH_VERSINFO[2]}")
            printf '%s:%s\n' "$BASH_VERSION" "$version"
            : | printf 'pipeline:%s\n' "${BASH_VERSINFO[4]}"
            """;
        var script = prepared ? Parser.Parse(source) : new ParsedScript([new ScriptCommand(ShellSource.FromText(source))]);
        var evaluation = new ShellEvaluation(script);
        await using var host = new TestHost();

        var result = await new Engine().RunAsync(evaluation, host, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(VersionInfoDeclaration + "<0><1><2><3><4><5>\n6:x86_64-pc-linux-gnu\ncustom:21\npipeline:release\n",
            host.StandardOutput.TextContent);
        ByteCaptureAssert.Empty(host.StandardError.Content);
        Assert.Contains("BASH_VERSINFO", evaluation.ReadonlyVariables);
    }

    [Theory]
    [InlineData("BASH_VERSINFO[0]=other", "BASH_VERSINFO: readonly variable")]
    [InlineData("BASH_VERSINFO=(other)", "BASH_VERSINFO: readonly variable")]
    [InlineData("unset 'BASH_VERSINFO[0]'", "unset: BASH_VERSINFO: cannot unset: readonly variable")]
    [InlineData("f(){ local BASH_VERSINFO=other; }; f", "local: BASH_VERSINFO: readonly variable")]
    public async Task VersionInfoRetainsItsBindingsWhenWritesFail(string command, string diagnostic)
    {
        await using var host = new TestHost();
        var source = command + "\nprintf '%s:%s\\n' \"$?\" \"${BASH_VERSINFO[0]}\"";

        var result = await host.RunAsync(source, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("1:5\n", host.StandardOutput.TextContent);
        Assert.Equal($"line 1: {diagnostic}\n", host.StandardError.TextContent);
    }

    [Theory]
    [InlineData(false, "supplied")]
    [InlineData(true, "supplied")]
    [InlineData(false, "")]
    [InlineData(true, "")]
    public async Task InheritedVersionInfoDiscardsTheScalarAndExportAttribute(bool prepared, string inherited)
    {
        const string source = "declare -p BASH_VERSINFO";
        var label = ShellValue.FromText("fixture");
        var invocation = new CommandInvocation("bash", [ShellValue.FromText("-c"), ShellValue.FromText(source), label],
            ShellPath.Root, [new("BASH_VERSINFO", ShellValue.FromText(inherited))], null, null, null);
        var script = prepared ? Parser.Parse(source) : new ParsedScript([new ScriptCommand(ShellSource.FromText(source))]);
        var evaluation = ShellEvaluationStartup.CreateInherited(invocation, script, label, []);
        await using var host = new TestHost();

        var result = await new Engine().RunAsync(evaluation, host, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(VersionInfoDeclaration, host.StandardOutput.TextContent);
        ByteCaptureAssert.Empty(host.StandardError.Content);
        Assert.DoesNotContain("BASH_VERSINFO", evaluation.ExportedVariables);
    }

    [Theory]
    [InlineData(false, null, "1", "")]
    [InlineData(true, null, "1", "")]
    [InlineData(false, " \t+007 \t", "8", "")]
    [InlineData(true, "7\n", "1", "")]
    [InlineData(false, "-7", "0", "")]
    [InlineData(true, "998", "999", "")]
    [InlineData(false, "999", "1", "bash: warning: shell level (1000) too high, resetting to 1\n")]
    [InlineData(true, "2000", "1", "bash: warning: shell level (2001) too high, resetting to 1\n")]
    public async Task InheritedShellLevelIsAdjustedAndExported(
        bool prepared, string? inherited, string expectedLevel, string expectedDiagnostic)
    {
        const string source = "inspect \"$SHLVL\"; :";
        var label = ShellValue.FromText("fixture");
        EnvironmentVariable[] environment = inherited == null ? [] : [new("SHLVL", ShellValue.FromText(inherited))];
        var invocation = new CommandInvocation("bash", [ShellValue.FromText("-c"), ShellValue.FromText(source), label],
            ShellPath.Root, environment, null, null, null);
        var script = prepared ? Parser.Parse(source) : new ParsedScript([new ScriptCommand(ShellSource.FromText(source))]);
        var evaluation = ShellEvaluationStartup.CreateInherited(invocation, script, label, []);
        await using var host = new MockFileSystem();
        host.ObserveCommand = (command, _) =>
        {
            var level = ShellValue.FromText(expectedLevel);
            Assert.Equal(level, Assert.Single(command.Arguments));
            Assert.Equal(level, Assert.Single(command.Environment, entry => entry.Name == "SHLVL").Value);
        };

        var result = await new Engine().RunAsync(evaluation, host, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(1, host.CommandCount);
        Assert.Equal(ShellValue.FromText(expectedDiagnostic).Bytes.ToArray(), host.GetOutputBytes(FileDescriptor.StdErr));
    }

    [Theory]
    [InlineData("", " # comment\n", "7")]
    [InlineData("", " # comment\n\n", "8")]
    [InlineData(":\n: && ", "", "7")]
    [InlineData(":; : && ", "", "8")]
    [InlineData(": <<'BODY'; ", "\ntext\nBODY\n", "7")]
    [InlineData(": <<'BODY'; ", "\ntext\nBODY\n\n", "8")]
    public async Task TerminalCommandStringLaunchUsesTheFinalReaderUnit(string before, string after, string expectedChild)
    {
        const string launch = """bash -c 'printf "%s:%s\n" "$1" "$SHLVL"' fixture "$SHLVL" """;
        var source = before + launch + after;
        var label = ShellValue.FromText("fixture");
        var invocation = new CommandInvocation("bash", [ShellValue.FromText("-c"), ShellValue.FromText(source), label],
            ShellPath.Root, [new("SHLVL", ShellValue.FromText("6"))], null, null, null);
        foreach (var script in new[] { Parser.Parse(source), new ParsedScript([new ScriptCommand(ShellSource.FromText(source))]) })
        {
            var evaluation = ShellEvaluationStartup.CreateInherited(invocation, script, label, []);
            await using var host = new TestHost();

            var result = await new Engine().RunAsync(evaluation, host, CancellationToken.None);

            Assert.Equal(0, result.ExitCode);
            Assert.Equal($"7:{expectedChild}\n", host.StandardOutput.TextContent);
            ByteCaptureAssert.Empty(host.StandardError.Content);
            Assert.Equal(0, host.OpenFileCount);
        }
    }

    [Fact]
    public async Task ForksShareTheLaunchLevelAndKeepOrdinaryAssignment()
    {
        const string source = """
            declare -p SHLVL
            SHLVL=003
            (SHLVL+=1; printf '%s:%s\n' "$SHLVL" "$BASH_SUBSHELL")
            printf '%s:%s\n' "$SHLVL" "$BASH_SUBSHELL"
            bash -c 'printf "%s:%s\n" "$SHLVL" "$BASH_SUBSHELL"' fixture
            """;
        await using var host = new TestHost();

        var result = await host.RunAsync(source, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("declare -x SHLVL=\"1\"\n0031:1\n003:0\n4:0\n", host.StandardOutput.TextContent);
        ByteCaptureAssert.Empty(host.StandardError.Content);
    }

    [Fact]
    public async Task EmptyChildReaderReportsShellLevelWarningToItsInheritedStderr()
    {
        await using var host = new TestHost();

        var result = await host.RunAsync("SHLVL=999 bash -c '' fixture 2>diagnostic; printf '%s\\n' \"$SHLVL\"",
            CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("1\n", host.StandardOutput.TextContent);
        Assert.Equal("bash: warning: shell level (1000) too high, resetting to 1\n", host.ReadFile("/diagnostic"));
        ByteCaptureAssert.Empty(host.StandardError.Content);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CommandStringAndItsFunctionsUseDifferentReaderNames(bool prepared)
    {
        const string source = "f(){ missing_body; }\nf\nmissing_top\n";
        var argumentZero = ShellValue.FromByte(0xff);
        var invocation = new CommandInvocation("bash", [ShellValue.FromText("-c"), ShellValue.FromText(source), argumentZero],
            ShellPath.Root, [], null, null, null);
        var script = prepared ? Parser.Parse(source) : new ParsedScript([new ScriptCommand(ShellSource.FromText(source))]);
        var evaluation = ShellEvaluationStartup.CreateInherited(invocation, script, argumentZero, []);
        var governor = new MemoryGovernor(1024 * 1024);
        using var owner = governor.CreateScope();
        await using var host = new TestHost { MemoryBudget = owner };

        try
        {
            var result = await new Engine().RunAsync(evaluation, host, owner, CancellationToken.None);

            Assert.Equal(127, result.ExitCode);
            byte[] diagnostics = [.. "environment: line 1: missing_body: command not found\n"u8,
                0xff, .. ": line 3: missing_top: command not found\n"u8];
            Assert.Equal(diagnostics, host.StandardError.Content.ToArray());
            Assert.Equal(0, host.OpenFileCount);
        }
        finally { evaluation.ReleaseFunctions(); }
        owner.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task CommandStringBindingUsesOriginalBytesAndInheritedExport(bool prepared, bool exported)
    {
        byte[] source = [.. """inspect "$BASH_EXECUTION_STRING" # """u8, 0xff, (byte)'\r', (byte)'\n', (byte)'\n'];
        var commandString = ShellValue.FromBytes(source);
        IReadOnlyList<EnvironmentVariable> environment = exported
            ? [new("BASH_EXECUTION_STRING", ShellValue.FromText("inherited"))] : [];
        var argumentZero = ShellValue.FromText("fixture");
        var invocation = new CommandInvocation("bash", [ShellValue.FromText("-c"), commandString, argumentZero],
            ShellPath.Root, environment, null, null, null);
        var script = prepared ? Parser.Parse(source) : new ParsedScript([new ScriptCommand(ShellSource.FromBytes(source))]);
        var evaluation = ShellEvaluationStartup.CreateInherited(invocation, script, argumentZero, []);
        var governor = new MemoryGovernor(1024 * 1024);
        using var owner = governor.CreateScope();
        await using var host = new MockFileSystem { MemoryBudget = owner };
        host.ObserveCommand = (command, _) =>
        {
            Assert.Equal(commandString, Assert.Single(command.Arguments));
            var forwarded = command.Environment.Where(entry => entry.Name == "BASH_EXECUTION_STRING");
            if (exported)
                Assert.Equal(commandString, Assert.Single(forwarded).Value);
            else
                Assert.Empty(forwarded);
        };

        try
        {
            var result = await new Engine().RunAsync(evaluation, host, owner, CancellationToken.None);
            Assert.Equal(0, result.ExitCode);
            Assert.Equal(1, host.CommandCount);
            Assert.Empty(host.GetOutputBytes(FileDescriptor.StdErr));
            Assert.Equal(0, host.OpenFileCount);
        }
        finally { evaluation.ReleaseFunctions(); }
        owner.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Fact]
    public async Task CommandStringBindingUsesOrdinaryAssignmentAndScope()
    {
        const string script = """
            bash -c '
            initial=$BASH_EXECUTION_STRING
            test -n "$initial" && printf "initial\n"
            f() { local BASH_EXECUTION_STRING; BASH_EXECUTION_STRING=local; printf "%s\n" "$BASH_EXECUTION_STRING"; }
            f
            test "$BASH_EXECUTION_STRING" = "$initial" && printf "restored\n"
            ( BASH_EXECUTION_STRING=child; printf "%s\n" "$BASH_EXECUTION_STRING" )
            BASH_EXECUTION_STRING=changed
            BASH_EXECUTION_STRING+=-value
            printf "%s\n" "$BASH_EXECUTION_STRING"
            unset BASH_EXECUTION_STRING
            printf "%s\n" "${BASH_EXECUTION_STRING-unset}"
            ' fixture
            """;
        await using var host = new TestHost();

        var result = await host.RunAsync(script, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("initial\nlocal\nrestored\nchild\nchanged-value\nunset\n", host.StandardOutput.TextContent);
        ByteCaptureAssert.Empty(host.StandardError.Content);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [InlineData("bash ./input", "unset")]
    [InlineData("BASH_EXECUTION_STRING=inherited bash ./input", "inherited")]
    public async Task FileReaderKeepsTheEnvironmentCommandString(string launch, string expected)
    {
        await using var host = EndToEndHarness.BuildTree([("/input", "printf '%s\\n' \"${BASH_EXECUTION_STRING-unset}\"\n")]);

        var result = await host.RunAsync(launch, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(expected + "\n", host.StandardOutput.TextContent);
        ByteCaptureAssert.Empty(host.StandardError.Content);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Fact]
    public async Task NamedChildRetainsItsDefinitionPathThroughASourcedCaller()
    {
        await using var host = EndToEndHarness.BuildTree([
            ("/definition", "f(){\n missing_body\n}\nsource ./caller\n"),
            ("/caller", "\nf\n")
        ]);

        var result = await host.RunAsync("bash ./definition", CancellationToken.None);

        Assert.Equal(127, result.ExitCode);
        Assert.Equal("./definition: line 2: missing_body: command not found\n", host.StandardError.TextContent);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Fact]
    public async Task CommandStringSyntaxErrorNamesTheCommandReader()
    {
        await using var host = new TestHost();

        var result = await host.RunAsync("bash -c ')' label", CancellationToken.None);

        Assert.Equal(2, result.ExitCode);
        Assert.Equal("label: -c: line 1: syntax error near unexpected token `)'\nlabel: -c: line 1: `)'\n", host.StandardError.TextContent);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IfsStartsAssignedAndUnexported(bool prepared)
    {
        const string script = "declare -p IFS\ninspect \"$IFS\"\n"
            + "unset IFS\nwords='left right'; inspect \"${IFS-unset}\" $words\n";
        await using var host = new MockFileSystem();
        host.ObserveCommand = (command, index) =>
        {
            Assert.InRange(index, 0, 1);
            if (index == 0)
                Assert.Equal(ShellValue.FromText(" \t\n"), Assert.Single(command.Arguments));
            else
                Assert.Equal(new[] { "unset", "left", "right" }.Select(ShellValue.FromText), command.Arguments);
            Assert.DoesNotContain(command.Environment, entry => entry.Name == "IFS");
        };
        var result = prepared
            ? await new Engine().RunAsync(ShellEvaluationStartup.CreateForNewHost(Parser.Parse(script),
                EvaluationOptions.Default), host, CancellationToken.None)
            : await BashScript.RunAsync(host, script, EvaluationOptions.Default, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("declare -- IFS=$' \\t\\n'\n", host.GetOutput(FileDescriptor.StdOut));
        Assert.Empty(host.GetOutputBytes(FileDescriptor.StdErr));
        Assert.Equal(2, host.CommandCount);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("empty")]
    [InlineData("opaque")]
    public async Task InheritedStartupSelectsCapturedIfsWhenProvided(string input)
    {
        ShellValue? value = input switch
        {
            "missing" => null,
            "empty" => ShellValue.Empty,
            "opaque" => ShellValue.FromByte(0xff),
            _ => throw new ArgumentOutOfRangeException(nameof(input))
        };
        IReadOnlyList<EnvironmentVariable> environment = value is { } assigned ? [new("IFS", assigned)] : [];
        var invocation = new CommandInvocation("bash", [], ShellPath.Root, environment, null, null, null);
        var evaluation = ShellEvaluationStartup.CreateInherited(invocation, Parser.Parse("inspect \"$IFS\""),
            ShellValue.FromText("bash"), []);
        await using var host = new MockFileSystem();
        host.ObserveCommand = (command, _) =>
        {
            Assert.Equal(value ?? ShellValue.FromText(" \t\n"), Assert.Single(command.Arguments));
            Assert.Equal(environment, command.Environment.Where(entry => entry.Name == "IFS").ToArray());
        };

        var result = await new Engine().RunAsync(evaluation, host, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(1, host.CommandCount);
        Assert.Empty(host.GetOutputBytes(FileDescriptor.StdErr));
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OldPwdStartsExportedAndUnassigned(bool prepared)
    {
        const string script = """
            declare -p OLDPWD
            inspect "${OLDPWD-unset}"
            OLDPWD=temporary inspect "${OLDPWD-unset}"
            declare -p OLDPWD
            OLDPWD=
            inspect "${OLDPWD-unset}"
            OLDPWD=previous
            inspect "${OLDPWD-unset}"
            export -n OLDPWD
            inspect "${OLDPWD-unset}"
            unset OLDPWD
            (declare -p OLDPWD 2>/dev/null; printf 'fork=<%s>\n' "$?")
            """;
        await using var host = new MockFileSystem();
        (string Argument, string? Exported)[] expected =
            [("unset", null), ("unset", "temporary"), ("", ""), ("previous", "previous"), ("previous", null)];
        host.ObserveCommand = (command, index) =>
        {
            Assert.InRange(index, 0, expected.Length - 1);
            var (argument, exported) = expected[index];
            Verify(command, argument, exported);
        };
        var result = prepared
            ? await new Engine().RunAsync(ShellEvaluationStartup.CreateForNewHost(Parser.Parse(script),
                EvaluationOptions.Default), host, CancellationToken.None)
            : await BashScript.RunAsync(host, script, EvaluationOptions.Default, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("declare -x OLDPWD\ndeclare -x OLDPWD\nfork=<1>\n", host.GetOutput(FileDescriptor.StdOut));
        Assert.Empty(host.GetOutputBytes(FileDescriptor.StdErr));
        Assert.Equal(expected.Length, host.CommandCount);
        Assert.Equal(0, host.OpenFileCount);

        static void Verify(CommandInvocation command, string argument, string? exported)
        {
            Assert.Equal(ShellValue.FromText(argument), Assert.Single(command.Arguments));
            var values = command.Environment.Where(variable => variable.Name == "OLDPWD");
            if (exported is null)
                Assert.Empty(values);
            else
                Assert.Equal(ShellValue.FromText(exported), Assert.Single(values).Value);
        }
    }

    [Fact]
    public async Task FirstDirectoryChangeExportsThePreviousPath()
    {
        var work = new ShellPath("/work");
        var destination = new ShellPath("/leaf");
        var evaluation = ShellEvaluationStartup.CreateForNewHost(
            Parser.Parse("cd /leaf; inspect \"$OLDPWD\""), new EvaluationOptions(0, work));
        var lookups = new List<ShellPath>();
        await using var host = new MockFileSystem { BeforeGetPathInfo = lookups.Add };
        host.ObserveCommand = (command, _) =>
        {
            Assert.Equal(ShellValue.FromText(work.Path), Assert.Single(command.Arguments));
            Assert.Equal(ShellValue.FromText(work.Path), Assert.Single(command.Environment, variable => variable.Name == "OLDPWD").Value);
        };
        host.AddDirectory(destination.Path);

        var result = await new Engine().RunAsync(evaluation, host, CancellationToken.None);

        Assert.Equal(new RunResult(0, destination), result);
        Assert.Equal(destination, Assert.Single(lookups));
        Assert.Equal(1, host.CommandCount);
        Assert.Empty(host.GetOutputBytes(FileDescriptor.StdErr));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("empty")]
    [InlineData("opaque")]
    public async Task InheritedStartupPreservesCapturedOldPwd(string input)
    {
        ShellValue? value = input switch
        {
            "missing" => null,
            "empty" => ShellValue.Empty,
            "opaque" => ShellValue.FromBytes(new byte[] { 0xff, 0x20 }),
            _ => throw new ArgumentOutOfRangeException(nameof(input))
        };
        IReadOnlyList<EnvironmentVariable> environment = value is { } assigned ? [new("OLDPWD", assigned)] : [];
        var parent = new CommandInvocation("bash", [], ShellPath.Root, environment, null, null, null);
        var evaluation = ShellEvaluationStartup.CreateInherited(parent, Parser.Parse("inspect \"${OLDPWD-unset}\""),
            ShellValue.FromText("bash"), []);
        var lookups = new List<ShellPath>();
        await using var host = new MockFileSystem { BeforeGetPathInfo = lookups.Add };
        host.ObserveCommand = (command, _) =>
        {
            Assert.Equal(value ?? ShellValue.FromText("unset"), Assert.Single(command.Arguments));
            Assert.Equal(environment, command.Environment.Where(variable => variable.Name == "OLDPWD").ToArray());
        };

        var result = await new Engine().RunAsync(evaluation, host, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Empty(lookups);
        Assert.Equal(1, host.CommandCount);
        Assert.Empty(host.GetOutputBytes(FileDescriptor.StdErr));
    }

    [Fact]
    public async Task InheritedStartupImportsValidDefinitionsBesideHostOverrides()
    {
        var invocation = new CommandInvocation("bash", [], ShellPath.Root, [], null, null, null)
        {
            Functions = [new("f(){ printf inherited; }"u8.ToArray()), new("g(){ printf stable; }"u8.ToArray())]
        };
        var evaluation = ShellEvaluationStartup.CreateInherited(invocation, Parser.Parse("f; g"),
            ShellValue.FromText("bash"), []);
        evaluation.SetExportedFunction(Assert.IsType<FunctionDefinition>(
            Assert.Single(Parser.Parse("f(){ printf host; }").Commands)));
        await using var host = new MockFileSystem();
        try
        {
            var result = await new Engine().RunAsync(evaluation, host, CancellationToken.None);

            Assert.Equal(0, result.ExitCode);
            Assert.Equal("hoststable"u8.ToArray(), host.GetOutputBytes(FileDescriptor.StdOut));
            Assert.Empty(host.GetOutputBytes(FileDescriptor.StdErr));
        }
        finally { evaluation.ReleaseFunctions(); }
    }

    [Fact]
    public async Task InvalidInheritedSourceLeavesTheChildScriptAndStagedDefinitionsUnpublished()
    {
        var invocation = new CommandInvocation("bash", [], ShellPath.Root, [], null, null, null)
        {
            Functions = [new("f(){ printf inherited; }"u8.ToArray()), new("printf input"u8.ToArray())]
        };
        var evaluation = ShellEvaluationStartup.CreateInherited(invocation, Parser.Parse("printf script"),
            ShellValue.FromText("bash"), []);
        await using var host = new MockFileSystem();
        var result = await new Engine().RunAsync(evaluation, host, CancellationToken.None);

        Assert.Equal(2, result.ExitCode);
        Assert.Empty(host.GetOutputBytes(FileDescriptor.StdOut));
        Assert.Equal("syntax error: Expected a single exported function definition.\n"u8.ToArray(),
            host.GetOutputBytes(FileDescriptor.StdErr));
        Assert.Equal(0, evaluation.RetainedFunctionMemoryBytes);
    }

    [Fact]
    public async Task InheritedFunctionWithPathSeparatorReportsErrorAndRunsChildScript()
    {
        var invocation = new CommandInvocation("bash", [], ShellPath.Root, [], null, null, null)
        {
            Functions = [new("function a/b { printf wrong; }"u8.ToArray())]
        };
        var evaluation = ShellEvaluationStartup.CreateInherited(invocation, Parser.Parse("printf ready"),
            ShellValue.FromText("bash"), []);
        await using var host = new MockFileSystem();
        var result = await new Engine().RunAsync(evaluation, host, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("ready"u8.ToArray(), host.GetOutputBytes(FileDescriptor.StdOut));
        Assert.Equal("bash: error importing function definition for `a/b'\n"u8.ToArray(),
            host.GetOutputBytes(FileDescriptor.StdErr));
        Assert.Equal(0, evaluation.RetainedFunctionMemoryBytes);
    }

    [Theory]
    [InlineData(32 * 1024, true)]
    [InlineData(1024 * 1024, false)]
    public async Task InheritedStartupRefundsStagedDefinitionsWhenLaterAdmissionFails(int allowance, bool refuse)
    {
        var first = System.Text.Encoding.ASCII.GetBytes("first(){ : '" + new string('a', 4096) + "'; printf first; }");
        var second = System.Text.Encoding.ASCII.GetBytes("second(){ : '" + new string('b', 64 * 1024) + "'; printf second; }");
        var afterStaging = await RunAsync([new(first), new(second)]);
        if (refuse)
            Assert.Equal(await RunAsync([new(second)]), afterStaging);

        async Task<long> RunAsync(IReadOnlyList<ExportedFunction> functions)
        {
            var invocation = new CommandInvocation("bash", [], ShellPath.Root, [], null, null, null) { Functions = functions };
            var evaluation = ShellEvaluationStartup.CreateInherited(invocation,
                Parser.Parse("printf started; first; second; unset -f first second"), ShellValue.FromText("bash"), []);
            var governor = new MemoryGovernor(allowance);
            using var owner = governor.CreateScope();
            await using var host = new MockFileSystem { MemoryBudget = owner };
            long retained;
            try
            {
                var engine = new Engine();
                if (refuse)
                {
                    await Assert.ThrowsAsync<MemoryBudgetExceededException>(
                        () => engine.RunAsync(evaluation, host, owner, CancellationToken.None));
                    Assert.Empty(host.GetOutputBytes(FileDescriptor.StdOut));
                    Assert.Equal(0, evaluation.RetainedFunctionMemoryBytes);
                }
                else
                {
                    var result = await engine.RunAsync(evaluation, host, owner, CancellationToken.None);
                    Assert.Equal(0, result.ExitCode);
                    Assert.Equal("startedfirstsecond"u8.ToArray(), host.GetOutputBytes(FileDescriptor.StdOut));
                }
                Assert.Empty(host.GetOutputBytes(FileDescriptor.StdErr));
                Assert.Equal(0, host.OpenFileCount);
                retained = governor.ReservedBytes;
            }
            finally { evaluation.ReleaseFunctions(); }
            owner.Dispose();
            Assert.Equal(0, governor.ReservedBytes);
            return retained;
        }
    }

    [Theory]
    [InlineData("/work")]
    [InlineData("/work/🙂/\ufffd")]
    public async Task DirectStartupUsesItsOwnStateAndStandardDescriptors(string directoryText)
    {
        var directory = new ShellPath(directoryText);
        var evaluation = ShellEvaluationStartup.CreateForNewHost(
            Parser.Parse("inspect \"$#\" \"$PWD\" \"${PARENT_VALUE-unset}\""), new EvaluationOptions(0, directory));
        var host = new MockFileSystem();
        host.ObserveCommand = (command, _) =>
        {
            Assert.Equal(new[] { ShellValue.FromText("0"), ShellValue.FromText(directoryText), ShellValue.FromText("unset") },
                command.Arguments);
            Assert.Equal(directory, command.CurrentDirectory);
            Assert.Equal(FileDescriptor.StdIn, command.StdIn);
            Assert.Equal(FileDescriptor.StdOut, command.StdOut);
            Assert.Equal(FileDescriptor.StdErr, command.StdErr);
        };

        var result = await new Engine().RunAsync(evaluation, host, CancellationToken.None);

        Assert.Equal(new RunResult(0, directory), result);
        Assert.Equal(1, host.CommandCount);
        Assert.Empty(evaluation.GetDescriptorsForCleanup());
    }

    [Fact]
    public async Task FreshStartupKeepsItsWorkspaceUnderTheSuppliedOwner()
    {
        var governor = new MemoryGovernor(TestMemoryBudget.DefaultBytes);
        using var owner = governor.CreateScope();
        await using var host = new MockFileSystem { MemoryBudget = governor };
        var evaluation = ShellEvaluationStartup.CreateForNewHost(
            Parser.Parse("saved=value"), EvaluationOptions.Default, owner, sourceMemory: null);
        var workspace = evaluation.Memory.Workspace;

        var result = await Engine.RunCoreAsync(evaluation, host, evaluationMemory: null, CancellationToken.None, reportFailure: null);

        Assert.Equal(0, result.ExitCode);
        Assert.Same(owner, evaluation.Memory.Budget);
        Assert.Same(workspace, evaluation.Memory.Workspace);
        Assert.Equal(ShellValue.FromText("value"), evaluation.Variables["saved"]);
        Assert.True(governor.ReservedBytes > 0);
        owner.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Fact]
    public async Task InitializationCopiesByteArgumentsAndEnvironmentWithoutCommandInvocation()
    {
        var directory = new ShellPath("/work");
        var argumentZero = ShellValue.FromBytes(new byte[] { 0xfe });
        var positional = ShellValue.FromBytes(new byte[] { 0xff });
        var value = ShellValue.FromBytes(new byte[] { 0xa9 });
        var arguments = new List<ShellValue> { positional };
        var environment = new List<EnvironmentVariable>
        {
            new("PWD", ShellValue.FromText("/different")),
            new("VALUE", value)
        };
        var output = new FileDescriptor(11);
        var descriptors = new EvaluationDescriptorSetup(
            DescriptorTable.Snapshot.Standard.WithStandardStreams(FileDescriptor.StdIn, output, FileDescriptor.StdErr),
            [output]);
        var evaluation = new ShellEvaluation(Parser.Parse("inspect \"$0\" \"$1\" \"$#\" \"$PWD\" \"$VALUE\""),
            new EvaluationOptions(0, directory), descriptors, "bash", environment, argumentZero, arguments,
            ShellOptions.Default, commandString: false);

        arguments.Clear();
        environment.Clear();
        var host = new MockFileSystem();
        host.ObserveCommand = (command, _) =>
        {
            Assert.Equal(new[] { argumentZero, positional, ShellValue.FromText("1"), ShellValue.FromText("/different"), value },
                command.Arguments);
            Assert.Equal(directory, command.CurrentDirectory);
            Assert.Equal(output, command.StdOut);
            Assert.Empty(command.DescriptorsToClose);
        };
        await new Engine().RunAsync(evaluation, host, CancellationToken.None);

        Assert.Equal(0, evaluation.LastExitCode);
        Assert.Equal(1, host.CommandCount);
        Assert.Empty(evaluation.GetDescriptorsForCleanup());
    }
}
