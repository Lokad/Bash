namespace Lokad.Bash.Tests.EndToEnd;

public sealed class ChildShellLaunchTests
{
    private const string LaunchUsage = "Usage:\tbash [option] -c command [argument ...]\n\tbash [option] script-file [argument ...]\n";

    [Fact]
    public async Task AssocExpandOnceUsesTheExistingStartupAndExportPaths()
    {
        var result = await EvaluationTestHelper.RunAsync("""
            code='shopt -p assoc_expand_once'
            bash -O assoc_expand_once -c "$code" child
            bash +O assoc_expand_once -c "$code" child
            shopt -s assoc_expand_once
            export BASHOPTS
            bash +O assoc_expand_once -c "$code" child
            """);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("shopt -s assoc_expand_once\nshopt -u assoc_expand_once\nshopt -s assoc_expand_once\n", result.StdOut);
        Assert.Empty(result.StdErr);
    }

    [Fact]
    public async Task HostedAllexportUsesTheReachedOptionAndImportsExportedSettings()
    {
        var result = await EvaluationTestHelper.RunAsync("""
            code='probe=child; printf "<%s>" "${probe@a}"'
            bash -ac "$code" bash
            bash -o allexport -c "$code" bash
            bash +a -c "$code" bash
            set -a
            export SHELLOPTS
            bash +a -c "$code" bash
            """);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("<x><x><><x>", result.StdOut);
        Assert.Empty(result.StdErr);
    }

    [Fact]
    public async Task BashLaunchAppliesExplicitReplacementOptionAndKeepsTheFreshDefault()
    {
        var result = await EvaluationTestHelper.RunAsync("""
            code='value=aba; printf "<%s>" "${value/a/&!}"'
            bash +O patsub_replacement -c "$code" bash
            bash -O patsub_replacement -c "$code" bash
            shopt -u patsub_replacement
            export BASHOPTS
            bash -c "$code" bash
            """);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("<&!ba><a!ba><a!ba>", result.StdOut);
        Assert.Empty(result.StdErr);
    }

    [Fact]
    public async Task ShiftVerboseLaunchUsesExplicitAndExportedSettings()
    {
        await using var host = new TestHost();
        var result = await host.RunAsync("""
            bash -O shift_verbose -c 'shift 003; printf "explicit:%s\n" "$?"'
            shopt -s shift_verbose
            bash -c 'shift 004; printf "unexported:%s\n" "$?"'
            export BASHOPTS
            bash +O shift_verbose -c 'shift 005; printf "imported:%s\n" "$?"'
            """, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("explicit:1\nunexported:1\nimported:1\n", host.StandardOutput.TextContent);
        Assert.Equal("bash: line 1: shift: 003: shift count out of range\nbash: line 1: shift: 005: shift count out of range\n",
            host.StandardError.TextContent);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Fact]
    public async Task FreshShellImportsThePublishedOptionAfterCallerRestoration()
    {
        var result = await EvaluationTestHelper.RunAsync("""
            export BASHOPTS
            code='shopt -q shift_verbose; printf "%s\n" "$?"'
            change() { local -; shopt -s shift_verbose; return; }
            change
            printf 'subshell:'; (eval "$code")
            printf 'launch:'; bash -c "$code" child
            shopt -s missing_option 2>/dev/null
            printf 'refreshed:'; bash -c "$code" child
            """);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("subshell:1\nlaunch:0\nrefreshed:1\n", result.StdOut);
        Assert.Empty(result.StdErr);
    }

    [Fact]
    public async Task SourcePathStartsEnabledAndCanBeClearedBeforeImport()
    {
        await using var host = EndToEndHarness.BuildTree([
            ("/item", "printf 'direct:%s\\n' \"${BASH_SOURCE[0]}\""),
            ("/lib/item", "printf 'search:%s\\n' \"${BASH_SOURCE[0]}\"")
        ]);
        var result = await host.RunAsync("""
            shopt -u sourcepath
            bash -c 'PATH=lib; source item'
            bash +O sourcepath -c 'PATH=lib; source item'
            shopt -s sourcepath
            export BASHOPTS
            bash +O sourcepath -c 'PATH=lib; . item'
            """, CancellationToken.None);

        Assert.Equal("search:lib/item\ndirect:item\nsearch:lib/item\n", host.StandardOutput.TextContent);
        ByteCaptureAssert.Empty(host.StandardError.Content);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Fact]
    public async Task XpgEchoLaunchUsesExplicitAndExportedSettings()
    {
        await using var host = new TestHost();
        var result = await host.RunAsync("""
            bash -O xpg_echo -c 'echo "explicit:a\nb"'
            shopt -s xpg_echo
            bash -c 'echo "unexported:a\nb"'
            export BASHOPTS
            bash +O xpg_echo -c 'echo "imported:a\nb"'
            exec -c bash -c 'echo "empty:a\nb"'
            """, CancellationToken.None);

        Assert.Equal("explicit:a\nb\nunexported:a\\nb\nimported:a\nb\nempty:a\\nb\n",
            host.StandardOutput.TextContent);
        ByteCaptureAssert.Empty(host.StandardError.Content);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Fact]
    public async Task BraceStartupSelectsTheFlagThenImportsAnEnabledOption()
    {
        await using var host = new TestHost();
        var result = await host.RunAsync("""
            bash +Bc 'printf "short:<%s>\n" p{a,b}'
            bash +o braceexpand -c 'printf "named:<%s>\n" p{a,b}'
            export SHELLOPTS
            bash +B -c 'printf "imported:<%s>\n" p{a,b}'
            set +B
            bash -c 'printf "default:<%s>\n" p{a,b}'
            exec -c bash +B -c 'printf "empty:<%s>\n" p{a,b}'
            """, CancellationToken.None);

        Assert.Equal("short:<p{a,b}>\nnamed:<p{a,b}>\nimported:<pa>\nimported:<pb>\n"
            + "default:<pa>\ndefault:<pb>\nempty:<p{a,b}>\n", host.StandardOutput.TextContent);
        ByteCaptureAssert.Empty(host.StandardError.Content);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Fact]
    public async Task NoglobStartupReadsShortNamedAndInheritedOptionState()
    {
        await using var host = EndToEndHarness.BuildTree([("/itemA.txt", "")]);
        var result = await host.RunAsync("""
            bash -fc 'printf "short:<%s>\n" item[AB].txt'
            bash -o noglob -c 'printf "named:<%s>\n" item[AB].txt'
            bash -f +o noglob -c 'printf "cleared:<%s>\n" item[AB].txt'
            set -f
            bash -c 'printf "unexported:<%s>\n" item[AB].txt'
            export SHELLOPTS
            bash +f -c 'printf "imported:<%s>\n" item[AB].txt'
            exec -c bash -c 'printf "empty:<%s>\n" item[AB].txt'
            """, CancellationToken.None);

        Assert.Equal("short:<item[AB].txt>\nnamed:<item[AB].txt>\ncleared:<itemA.txt>\n"
            + "unexported:<itemA.txt>\nimported:<item[AB].txt>\nempty:<itemA.txt>\n", host.StandardOutput.TextContent);
        ByteCaptureAssert.Empty(host.StandardError.Content);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Fact]
    public async Task FileLaunchUsesInvocationDirectoryAndPreservesSourceAndArguments()
    {
        await using var host = new TestHost();
        host.AddFile("/unit", "printf wrong\n");
        host.AddFile("/sub/unit", [.. "printf '<%s>' \"$0\" \"$#\" \"$@\" 'L"u8, 0xff, .. "R'\n"u8]);

        var result = await host.RunAsync("cd sub; PWD=/wrong bash ./unit '' $'a\\200b'", CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        byte[] expected = [.. "<./unit><2><><a"u8, 0x80, .. "b><L"u8, 0xff, .. "R>"u8];
        Assert.Equal(expected, host.StandardOutput.Content.ToArray());
        ByteCaptureAssert.Empty(host.StandardError.Content);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Fact]
    public async Task CommandStringLaunchPreservesRawSource()
    {
        await using var host = new TestHost();

        var result = await host.RunAsync("bash -c $'printf %s L\\377R'", CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(new byte[] { (byte)'L', 0xff, (byte)'R' }, host.StandardOutput.Content.ToArray());
        ByteCaptureAssert.Empty(host.StandardError.Content);
    }

    [Fact]
    public async Task GroupedLaunchOptionsApplyBeforeTheFileReaderAndItsPositionals()
    {
        await using var host = new TestHost();
        host.AddFile("/unit", """
            x=outer
            f() { local x; printf '%s:%s:%s:%s\n' "$0" "$x" "$-" "${BASH_SOURCE[0]}"; }
            f
            printf 'arg:%s\n' "$1"
            """);

        var result = await host.RunAsync("bash -eO localvar_inherit -- ./unit first", CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("./unit:outer:eB:./unit\narg:first\n", host.StandardOutput.TextContent);
        ByteCaptureAssert.Empty(host.StandardError.Content);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Fact]
    public async Task ExportedOptionStateIsReadAfterLeadingLaunchOptions()
    {
        await using var host = new TestHost();
        var result = await host.RunAsync("""
            shopt -s localvar_inherit
            set -e
            export BASHOPTS SHELLOPTS
            bash +e +O localvar_inherit -c 'printf "child:%s/%s\n" "$BASHOPTS" "$SHELLOPTS"'
            exec -c bash -c 'printf "cleared:%s/%s\n" "$BASHOPTS" "$SHELLOPTS"'
            """, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("child:extquote:globskipdots:localvar_inherit:patsub_replacement:promptvars:sourcepath/braceexpand:errexit:pipefail\n"
            + "cleared:extquote:globskipdots:patsub_replacement:promptvars:sourcepath/braceexpand:pipefail\n", host.StandardOutput.TextContent);
        ByteCaptureAssert.Empty(host.StandardError.Content);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Fact]
    public async Task ImportedGlobIgnoreRemainsInactiveUntilAssigned()
    {
        var host = EndToEndHarness.BuildTree([("/.hidden.txt", ""), ("/visible.txt", "")]);
        var result = await EvaluationTestHelper.RunAsync("""
            export GLOBIGNORE=visible.txt
            bash -c 'printf "value:%s\n" "$GLOBIGNORE"
                printf "before:<%s>\n" *.txt
                GLOBIGNORE="$GLOBIGNORE"
                printf "after:<%s>\n" *.txt'
            """, tree: host);

        Assert.Equal("value:visible.txt\nbefore:<visible.txt>\nafter:<.hidden.txt>\n", result.StdOut);
        Assert.Empty(result.StdErr);
        Assert.Equal(0, result.ExitCode);
    }

    [Fact]
    public async Task LeadingPlusOCanDisableAnEnabledDefaultBeforeImport()
    {
        var result = await EvaluationTestHelper.RunAsync("""
            bash +O globskipdots -c 'shopt -p globskipdots'
            export BASHOPTS
            bash +O globskipdots -c 'shopt -p globskipdots'
            """);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("shopt -u globskipdots\nshopt -s globskipdots\n", result.StdOut);
        Assert.Empty(result.StdErr);
    }

    [Theory]
    [InlineData("unsupported_test_option")]
    [InlineData("-c")]
    public async Task LaunchOptionNameIsValidatedBeforeTheSelectedReaderRuns(string name)
    {
        await using var host = new TestHost();
        var result = await host.RunAsync("bash -O " + name + " -c 'printf wrong'", CancellationToken.None);

        Assert.Equal(2, result.ExitCode);
        ByteCaptureAssert.Empty(host.StandardOutput.Content);
        Assert.Equal($"bash: line 0: {name}: invalid shell option name\n", host.StandardError.TextContent);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [InlineData("-z -c 'printf wrong'", 2, "bash: -z: invalid option\n", true)]
    [InlineData("+fz -c 'printf wrong'", 2, "bash: +z: invalid option\n", true)]
    [InlineData("-e +e -z -c 'printf wrong'", 2, "bash: -z: invalid option\n", true)]
    [InlineData("-ez -c 'printf wrong'", 1, "bash: -z: invalid option\n", false)]
    [InlineData("-Onullglob -c 'printf wrong'", 2, "bash: -g: invalid option\n", true)]
    [InlineData("-eO missingopt -z -c 'printf wrong'", 1, "bash: -z: invalid option\n", false)]
    [InlineData("-ecO missingopt", 1, "bash: -c: option requires an argument\n", false)]
    [InlineData("-eO missingopt -o otheropt -c 'printf wrong'", 2, "bash: line 0: bash: otheropt: invalid option name\n", false)]
    [InlineData("-OO missingopt otheropt -c 'printf wrong'", 2, "bash: line 0: missingopt: invalid shell option name\n", false)]
    public async Task LaunchErrorsUseReachedOptionsAndPrecedeTheReader(
        string arguments, int status, string diagnostic, bool showUsage)
    {
        await using var host = new TestHost();

        var result = await host.RunAsync("bash " + arguments, CancellationToken.None);

        Assert.Equal(status, result.ExitCode);
        ByteCaptureAssert.Empty(host.StandardOutput.Content);
        Assert.Equal(showUsage ? diagnostic + LaunchUsage : diagnostic, host.StandardError.TextContent);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Fact]
    public async Task EmptyPlusOptionGroupKeepsScanningBeforeTheFileOperand()
    {
        await using var host = new TestHost();
        host.AddFile("/unit", "printf '%s:%s\\n' \"$0\" \"$1\"; false; printf wrong\n");

        var result = await host.RunAsync("bash + -e ./unit -u", CancellationToken.None);

        Assert.Equal(1, result.ExitCode);
        Assert.Equal("./unit:-u\n", host.StandardOutput.TextContent);
        ByteCaptureAssert.Empty(host.StandardError.Content);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [InlineData("--noprofile --norc")]
    [InlineData("-noprofile -norc --norc")]
    public async Task LeadingReaderFlagsLeaveTheCommandOperandAndItsArgumentsInPlace(string options)
    {
        await using var host = new TestHost();
        host.AddFile("/--norc", "printf wrong\n");

        var result = await host.RunAsync("bash " + options + " -c 'printf \"%s:%s\" \"$0\" \"$1\"' name --norc",
            CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("name:--norc", host.StandardOutput.TextContent);
        ByteCaptureAssert.Empty(host.StandardError.Content);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [InlineData("--norc --verbose", true)]
    [InlineData("-verbose +v", false)]
    public async Task NamedVerboseLaunchFlagUsesTheReachedReaderOption(string options, bool echoSource)
    {
        await using var host = new TestHost();
        const string source = "printf '%s\\n' \"$1\"\n";
        host.AddFile("/--norc", source);

        var result = await host.RunAsync("bash " + options + " -- --norc first", CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("first\n", host.StandardOutput.TextContent);
        Assert.Equal(echoSource ? source : "", host.StandardError.TextContent);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [InlineData("--norc --misspelled", "--misspelled", 2)]
    [InlineData("-u --norc", "--", 2)]
    [InlineData("-e --norc", "--", 1)]
    public async Task InvalidLongLaunchFlagReportsTheSpellingOfItsOptionPhase(string options, string rejected, int status)
    {
        await using var host = new TestHost();

        var result = await host.RunAsync("bash " + options + " -c 'printf wrong'", CancellationToken.None);

        Assert.Equal(status, result.ExitCode);
        ByteCaptureAssert.Empty(host.StandardOutput.Content);
        Assert.Equal($"bash: {rejected}: invalid option\n" + (status == 2 ? LaunchUsage : ""), host.StandardError.TextContent);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Fact]
    public async Task SourceCallsProjectTheDefinitionPathAndCallLineThroughAFork()
    {
        await using var host = new TestHost();
        host.AddFile("/unit", """
            outer() {
                source ./defs
                printf '%s:%s\n' "${BASH_SOURCE[*]}" "${BASH_LINENO[*]}"
            }
            outer
            printf '%s:%s\n' "${BASH_SOURCE[*]}" "${BASH_LINENO[*]}"
            """);
        host.AddFile("/defs", """
            inner() { (printf '%s:%s\n' "${BASH_SOURCE[*]}" "${BASH_LINENO[*]}"); }
            inner
            """);

        var result = await host.RunAsync("bash ./unit", CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("./defs ./defs ./unit ./unit:2 2 5 0\n./unit ./unit:5 0\n./unit:0\n", host.StandardOutput.TextContent);
        ByteCaptureAssert.Empty(host.StandardError.Content);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [InlineData("BASH_SOURCE", "./fixture")]
    [InlineData("BASH_LINENO", "0")]
    public async Task CallArraysKeepTheirCellsAcrossAssignmentAndUnset(string name, string first)
    {
        await using var host = new TestHost();
        host.AddFile("/fixture", name + "[0]=value; printf '%s\\n' \"$?\"\n"
            + name + "=(value); printf '%s\\n' \"$?\"\n"
            + "unset '" + name + "[0]'; printf '%s\\n' \"$?\" \"$" + name + "\"");

        var result = await host.RunAsync("bash ./fixture", CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal($"0\n1\n1\n{first}\n", host.StandardOutput.TextContent);
        Assert.Equal($"./fixture: line 3: unset: {name}: cannot unset\n", host.StandardError.TextContent);
    }

    [Fact]
    public async Task CallerArgumentSnapshotPreservesReversedBytesAfterPositionalReplacement()
    {
        await using var host = new TestHost();
        host.AddFile("/unit", """
            shift
            printf '<%s>' "${BASH_ARGC[0]}"
            set -- different
            printf '<%s>' "${BASH_ARGV[@]}"
            """);

        var result = await host.RunAsync("bash ./unit discard '' $'a\\377b'", CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        byte[] expected = [.. "<2><a"u8, 0xff, .. "b><>"u8];
        Assert.Equal(expected, host.StandardOutput.Content.ToArray());
        ByteCaptureAssert.Empty(host.StandardError.Content);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Fact]
    public async Task FirstCallerArgumentReadInAFunctionLeavesTheRootSnapshotPending()
    {
        await using var host = new TestHost();
        host.AddFile("/unit", """
            f() { declare -p BASH_ARGC BASH_ARGV; }
            f one two three
            shift
            declare -p BASH_ARGC BASH_ARGV
            """);

        var result = await host.RunAsync("bash ./unit first second", CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("declare -a BASH_ARGC=()\ndeclare -a BASH_ARGV=()\n"
            + "declare -a BASH_ARGC=([0]=\"1\")\ndeclare -a BASH_ARGV=([0]=\"second\")\n",
            host.StandardOutput.TextContent);
        ByteCaptureAssert.Empty(host.StandardError.Content);
    }

    [Theory]
    [InlineData("", "capture:1:child\nroot:2:second first\n")]
    [InlineData(": \"$BASH_ARGV\"", "capture:2:second first\nroot:2:second first\n")]
    public async Task CallerArgumentCaptureKeepsItsOwnFirstReadState(string prime, string expected)
    {
        await using var host = new TestHost();
        host.AddFile("/unit", prime + "\n" + """
            observed=$(set -- child; printf '%s:%s' "$BASH_ARGC" "${BASH_ARGV[*]}")
            printf 'capture:%s\nroot:%s:%s\n' "$observed" "$BASH_ARGC" "${BASH_ARGV[*]}"
            """);

        var result = await host.RunAsync("bash ./unit first second", CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(expected, host.StandardOutput.TextContent);
        ByteCaptureAssert.Empty(host.StandardError.Content);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Fact]
    public async Task TopLevelSourceCanInitializeCallerArgumentsFromItsOwnFrame()
    {
        await using var host = new TestHost();
        host.AddFile("/unit", """
            . ./sub child-a child-b
            printf '%s:%s:%s\n' "$1" "$BASH_ARGC" "${BASH_ARGV[*]}"
            """);
        host.AddFile("/sub", "[[ -v 'BASH_ARGV[0]' ]]\n");

        var result = await host.RunAsync("bash ./unit root", CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("root:2:child-b child-a\n", host.StandardOutput.TextContent);
        ByteCaptureAssert.Empty(host.StandardError.Content);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [InlineData("BASH_ARGV=ignored", "0:1:second\n", "")]
    [InlineData("BASH_ARGV[0]=ignored", "0:2:second first\n", "")]
    [InlineData("unset -n BASH_ARGV", "1:2:second first\n", "./unit: line 1: unset: BASH_ARGV: cannot unset\n")]
    public async Task CallerArgumentWritesSelectTheirLookupBeforeShift(string operation, string expected, string diagnostic)
    {
        await using var host = new TestHost();
        host.AddFile("/unit", operation + "\n" + """
            status=$?
            shift
            printf '%s:%s:%s\n' "$status" "$BASH_ARGC" "${BASH_ARGV[*]}"
            """);

        var result = await host.RunAsync("bash ./unit first second", CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(expected, host.StandardOutput.TextContent);
        Assert.Equal(diagnostic, host.StandardError.TextContent);
    }

    [Theory]
    [InlineData("SHLVL=7 exec bash -c 'printf \"%s\\n\" \"$SHLVL\"'", "7\n")]
    [InlineData("(SHLVL=7 exec bash -c 'printf \"%s\\n\" \"$SHLVL\"')", "8\n")]
    [InlineData("SHLVL=7 exec -c bash -c 'printf \"%s\\n\" \"$SHLVL\"'", "1\n")]
    [InlineData("bash -c 'SHLVL=7 command bash -c \"echo \\$SHLVL\"' fixture", "2\n")]
    [InlineData("unset SHLVL; OTHER=7; declare -n SHLVL=OTHER; exec bash -c 'printf \"%s:%s\\n\" \"$SHLVL\" \"$OTHER\"'", "1:6\n")]
    [InlineData("f(){ bash -c 'printf \"%s\\n\" \"$SHLVL\"'; }; row=$(f); printf '%s\\n' \"$row\"", "1\n")]
    public async Task ReplacementProjectsTheReachedLaunchLevel(string source, string expected)
    {
        await using var host = new TestHost();

        var result = await host.RunAsync(source, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(expected, host.StandardOutput.TextContent);
        ByteCaptureAssert.Empty(host.StandardError.Content);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [InlineData("readonly SHLVL=7; exec bash -c 'printf \"%s\\n\" \"$SHLVL\"' 2>&1",
        "line 1: SHLVL: readonly variable\n8\n", "")]
    [InlineData("SHLVL=1001; exec bash -c 'printf \"%s\\n\" \"$SHLVL\"' 2>&1",
        "line 1: warning: shell level (1000) too high, resetting to 1\n2\n", "")]
    [InlineData("trap 'printf \"%s\\n\" \"$SHLVL\"' EXIT; SHLVL=1001; exec missing",
        "1001\n", "line 1: exec: missing: not found\n")]
    public async Task ReplacementDiagnosticsFollowLookupAndPrecedeChildOutput(string source, string output, string diagnostic)
    {
        await using var host = new TestHost();

        var result = await host.RunAsync(source, CancellationToken.None);

        Assert.Equal(diagnostic.Length == 0 ? 0 : 127, result.ExitCode);
        Assert.Equal(output, host.StandardOutput.TextContent);
        Assert.Equal(diagnostic, host.StandardError.TextContent);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [InlineData("", "level-7", "7:7\n")]
    [InlineData("SHLVL=12 ", "level-12", "7:12\n")]
    public async Task DirectSubshellRedirectionCanChangeItsBindingAfterTheChildEnvironmentIsCaptured(
        string prefix, string target, string content)
    {
        var source = "SHLVL=7; (" + prefix
            + """bash -c 'printf "%s:%s\n" "$1" "$SHLVL"' fixture "$SHLVL" >"level-$((SHLVL+=1))"); printf '%s\n' "$SHLVL" """;
        await using var host = new TestHost();

        var result = await host.RunAsync(source, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("7\n", host.StandardOutput.TextContent);
        Assert.Equal(content, host.ReadFile("/" + target));
        ByteCaptureAssert.Empty(host.StandardError.Content);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [InlineData(">report 2>&1", "2\n", "")]
    [InlineData("2>&-", "", "2\n")]
    public async Task DirectSubshellWarningUsesStderrBeforeTheLeafRedirection(
        string redirection, string report, string output)
    {
        var source = """SHLVL=1001; (bash -c 'printf "%s\n" "$SHLVL"' fixture """ + redirection + "); :";
        await using var host = new TestHost();

        var result = await host.RunAsync(source, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("line 1: warning: shell level (1000) too high, resetting to 1\n", host.StandardError.TextContent);
        Assert.Equal(output, host.StandardOutput.TextContent);
        if (report.Length != 0)
            Assert.Equal(report, host.ReadFile("/report"));
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DirectSubshellRedirectionRetainsTheReadonlyShellLevel(bool prepared)
    {
        const string source = """readonly SHLVL=7; (bash -c 'printf "%s\n" "$SHLVL"' fixture >"level-$SHLVL")""";
        await using var host = new TestHost();

        var status = prepared
            ? (await EndToEndHarness.RunScriptAsync(source, host)).ExitCode
            : (await host.RunAsync(source, CancellationToken.None)).ExitCode;

        Assert.Equal(0, status);
        ByteCaptureAssert.Empty(host.StandardOutput.Content);
        Assert.Equal("line 1: SHLVL: readonly variable\n", host.StandardError.TextContent);
        Assert.Equal("8\n", host.ReadFile("/level-7"));
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [InlineData("tail\\", "[tail]", "[tail\\]")]
    [InlineData("\"tail\"\\", "[tail]", "[tail\\]")]
    [InlineData("tail\\\\", "[tail\\]", "[tail\\]")]
    [InlineData("ta\\\nil", "[tail]", "[tail]")]
    public async Task FileAndCommandStringUseTheirOwnContinuationRules(string operand, string fileOutput, string commandOutput)
    {
        var source = "printf \"[%s]\" " + operand;
        await using var host = new TestHost();
        host.AddFile("/unit", source);

        var result = await host.RunAsync($"bash ./unit; printf '|'; bash -c '{source}'", CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(fileOutput + "|" + commandOutput, host.StandardOutput.TextContent);
        ByteCaptureAssert.Empty(host.StandardError.Content);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [InlineData("bash ./broken 2>errors", "./broken: line 3: ")]
    [InlineData("bash -c 'printf earlier >effect\nif\n' launcher 2>errors", "launcher: -c: line 3: ")]
    public async Task ChildReportsLateSyntaxThroughItsDescriptorAfterEarlierEffects(string invocation, string diagnosticPrefix)
    {
        await using var host = new TestHost();
        host.AddFile("/sub/broken", "printf earlier >effect\nif\n");

        var result = await host.RunAsync("cd sub; " + invocation, CancellationToken.None);

        Assert.Equal(2, result.ExitCode);
        ByteCaptureAssert.Empty(host.StandardOutput.Content);
        ByteCaptureAssert.Empty(host.StandardError.Content);
        Assert.Equal("earlier", host.ReadFile("/sub/effect"));
        Assert.Equal(diagnosticPrefix + "syntax error: unexpected end of file\n", host.ReadFile("/sub/errors"));
        Assert.Equal(0, host.OpenFileCount);
    }

    [Fact]
    public async Task MissingChildScriptKeepsTheLookupFailureAndReleasesRedirection()
    {
        await using var host = new TestHost();
        host.AddDirectory("/sub");

        var result = await host.RunAsync("cd sub; bash ./missing 2>errors", CancellationToken.None);

        Assert.Equal(127, result.ExitCode);
        ByteCaptureAssert.Empty(host.StandardOutput.Content);
        ByteCaptureAssert.Empty(host.StandardError.Content);
        Assert.Equal("bash: ./missing: No such file or directory\n", host.ReadFile("/sub/errors"));
        Assert.False(host.FileExists("/sub/missing"));
        Assert.Equal(0, host.OpenFileCount);
    }

    [Fact]
    public async Task ExportFixtureImportsSourcedDefinitionIntoFileLaunch()
    {
        await using var host = new ExportTestHost();
        host.AddFile("/definitions", "f(){ printf '<%s>' \"$0\" \"$@\"; }\n");
        host.AddFile("/sub/unit", "f \"$@\"\n");

        var result = await host.RunAsync(
            "source /definitions; export -f f; cd sub; /usr/bin/bash ./unit 'a b'", CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("<./unit><a b>", host.StandardOutput.TextContent);
        ByteCaptureAssert.Empty(host.StandardError.Content);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Fact]
    public async Task ExportedFunctionShadowsBuiltinNameInChildFile()
    {
        await using var host = new ExportTestHost();
        host.AddFile("/sub/unit", "set -- first second\nshift\nprintf 'args:%s:%s\\n' \"$#\" \"$1\"\n");

        var result = await host.RunAsync(
            "shift() { printf 'shadow\\n'; }; export -f shift; cd sub; /usr/bin/bash ./unit", CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("shadow\nargs:2:first\n", host.StandardOutput.TextContent);
        ByteCaptureAssert.Empty(host.StandardError.Content);
        Assert.Equal(0, host.OpenFileCount);
    }
}
