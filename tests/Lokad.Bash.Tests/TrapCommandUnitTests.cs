using Lokad.Bash.Evaluation;
using Lokad.Bash.Files;
using Lokad.Bash.Memory;
using Lokad.Bash.Syntax;
using Lokad.Bash.Tests.EndToEnd;
using Eval = Lokad.Bash.Evaluation.Evaluation;

namespace Lokad.Bash.Tests;

public sealed class TrapCommandUnitTests
{
    private const string RejectedNestedCapture =
        "value=\"$(printf latent; printf \"%s\" \"$({ cat <<DATA\nbody\nDATA\n}; printf extra)tail\")\"";
    private const string PrintExitFrame = "printf \"trap:%s:<%s>:<%s>\\n\" \"$?\" \"$1\" \"${x-}\"";
    private const string PrintStages = "\nprintf \"stages:%s\\n\" \"${PIPESTATUS[*]}\"\n";
    private const string PrintParserExitFrame =
        "printf \"<exit:%s:%s:%s:%s>\" \"$?\" \"${PIPESTATUS[*]}\" \"$1\" \"${x-unset}\"; printf handler >&2";

    [Theory]
    [BothExecutionModes(false, false, "<exit:1:1:reader:unset>", "timed\n", "timed\n", "handler")]
    [BothExecutionModes(true, false, "<exit:1:1:inner:unset>", "handler", "", "")]
    [BothExecutionModes(false, true, "<exit:1:1:reader:unset>", "timed\n", "timed\n", "handler")]
    [BothExecutionModes(true, true, "<exit:1:1:inner:unset>", "handler", "", "")]
    public async Task TerminalParameterFailureSelectsTheReaderAndSettlesItsTimers(
        bool prepared, bool errexit, bool invalidTransform, string output, string reachedSuffix, string invocationTiming, string readerOutput)
    {
        var expansion = invalidTransform ? "${value@Z}" : "${missing:?required}";
        var diagnostic = invalidTransform ? "./inner.sh: line 1: ${value@Z}: bad substitution\n"
            : "./inner.sh: line 1: missing: required\n";
        var script = (errexit ? "set -e" : "set +e") + """

            set -- outer
            TIMEFORMAT=timed
            value=present
            label=value source ./sample.sh reader 2>reader-error
            printf skipped
            """;
        var governor = new MemoryGovernor(256 * 1024);
        await using var host = new TestHost { MemoryBudget = governor };
        host.AddFile("/sample.sh", $"trap '{PrintParserExitFrame}; return 8' EXIT\n"
            + "time { source ./inner.sh inner 2>invocation-error; } 2>outer-error\nprintf skipped\n");
        host.AddFile("/inner.sh", $"time {{ : \"{expansion}\"; }} 2>reached-error\nprintf skipped\n");
        using var owner = governor.CreateScope();
        var result = prepared
            ? await new Engine().RunAsync(new Eval(Parser.Parse(script)), host, owner, CancellationToken.None)
            : await host.RunAsync(script, CancellationToken.None);

        Assert.Equal(8, result.ExitCode);
        Assert.Equal(output, host.StandardOutput.TextContent);
        ByteCaptureAssert.Empty(host.StandardError.Content);
        Assert.Equal(diagnostic + reachedSuffix, host.ReadFile("/reached-error"));
        Assert.Equal(invocationTiming, host.ReadFile("/invocation-error"));
        Assert.Empty(host.ReadFileBytes("/outer-error"));
        Assert.Equal(readerOutput, host.ReadFile("/reader-error"));
        Assert.Equal(0, host.OpenFileCount);
        owner.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData("set +e", 0, "<parent:1:1 0>", "<exit:0:0>")]
    [InlineData("set -e", 1, "", "<exit:1:1 0>")]
    public async Task InvalidTransformationInStageRedirectionRunsTheParentExitAction(
        string option, int status, string stdout, string actionOutput)
    {
        await using var host = new TestHost();
        var result = await host.RunAsync(option + """

            value=present
            trap 'printf "<exit:%s:%s>" "$?" "${PIPESTATUS[*]}" >&2' EXIT
            : 2>"${value@Z}" | :
            printf "<parent:%s:%s>" "$?" "${PIPESTATUS[*]}"
            """, CancellationToken.None);

        Assert.Equal(status, result.ExitCode);
        Assert.Equal(stdout, host.StandardOutput.TextContent);
        Assert.Equal("line 4: ${value@Z}: bad substitution\n" + actionOutput, host.StandardError.TextContent);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InvalidTransformationInPipelineArgumentKeepsTheFunctionFrameOnErrexit(bool prepared)
    {
        var script = $$"""
            set -e
            set -- outer
            value=present
            stage() {
                local x=local
                trap '{{PrintParserExitFrame}}' EXIT
                : | : "${value@Z}" 2>unreached-error
                printf skipped
            }
            stage inner 2>reached-error
            printf skipped
            """;
        await using var host = new TestHost();
        var exitCode = prepared ? (await EndToEndHarness.RunScriptAsync(script, host)).ExitCode
            : (await host.RunAsync(script, CancellationToken.None)).ExitCode;

        Assert.Equal(1, exitCode);
        Assert.Equal("<exit:1:1:inner:local><exit:1:0 1:inner:unset>", host.StandardOutput.TextContent);
        ByteCaptureAssert.Empty(host.StandardError.Content);
        Assert.Equal("line 7: ${value@Z}: bad substitution\nhandlerhandler", host.ReadFile("/reached-error"));
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InheritedPipelineExitRestoresTemporaryDescriptorMappings(bool prepared)
    {
        const string script = """
            set -- outer
            value=present
            exec <reader-in >reader-out 2>reader-error 3>reader-aux
            stage() {
                local x=local
                trap 'printf "<exit:%s:%s:%s>" "$?" "$1" "${x-unset}"; IFS= read -r item || item=eof; printf "<input:%s>" "$item"; printf handler >&2; printf auxiliary >&3' EXIT
                : | : "${value@Z}" 2>unreached-error
                printf "<result:%s:%s>" "$?" "${PIPESTATUS[*]}"
            }
            stage inner <active-in >active-out 2>active-error 3>&-
            printf "<parent>"
            """;
        var governor = new MemoryGovernor(256 * 1024);
        await using var host = new TestHost { MemoryBudget = governor };
        host.AddFile("/reader-in", "reader\n");
        host.AddFile("/active-in", "active\n");
        using var owner = governor.CreateScope();
        var result = prepared
            ? await new Engine().RunAsync(new Eval(Parser.Parse(script)), host, owner, CancellationToken.None)
            : await host.RunAsync(script, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        ByteCaptureAssert.Empty(host.StandardOutput.Content);
        ByteCaptureAssert.Empty(host.StandardError.Content);
        Assert.Equal("line 7: ${value@Z}: bad substitution\n", host.ReadFile("/active-error"));
        Assert.Equal("<result:1:0 1>", host.ReadFile("/active-out"));
        Assert.Equal("<exit:1:outer:unset><input:reader><parent><exit:0:outer:unset><input:eof>",
            host.ReadFile("/reader-out"));
        Assert.Equal("handlerhandler", host.ReadFile("/reader-error"));
        Assert.Equal("auxiliaryauxiliary", host.ReadFile("/reader-aux"));
        Assert.Equal(0, host.OpenFileCount);
        owner.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InheritedPipelineExitRestoresArgumentsAndDescriptorsToTheFirstLoadedReader(bool prepared)
    {
        var script = $$"""
            set -- outer
            value=present
            trap '{{PrintParserExitFrame}}' EXIT
            eval 'source ./sample.sh reader 2>source-error' 2>eval-error
            printf "<parent>"
            """;
        await using var host = new TestHost();
        host.AddFile("/sample.sh", """
            set -- changed
            stage() {
                local x=local
                : | : "${value@Z}"
                printf "<result:%s:%s>" "$?" "${PIPESTATUS[*]}"
            }
            stage inner 2>active-error

            """);
        var exitCode = prepared ? (await EndToEndHarness.RunScriptAsync(script, host)).ExitCode
            : (await host.RunAsync(script, CancellationToken.None)).ExitCode;

        Assert.Equal(0, exitCode);
        Assert.Equal("<exit:1:1:outer:unset><result:1:0 1><parent><exit:0:0:outer:unset>",
            host.StandardOutput.TextContent);
        Assert.Equal("handler", host.StandardError.TextContent);
        Assert.Equal("./sample.sh: line 4: ${value@Z}: bad substitution\n", host.ReadFile("/active-error"));
        Assert.Equal("handler", host.ReadFile("/eval-error"));
        Assert.Empty(host.ReadFileBytes("/source-error"));
        Assert.Equal(0, host.OpenFileCount);
    }

    [Fact]
    public async Task InheritedPipelineExitKeepsTheCompoundStagesEntryRedirection()
    {
        await using var host = new TestHost();
        var result = await host.RunAsync("""
            value=present
            : | {
                trap 'printf handler >&2' EXIT
                : | : "${value@Z}"
                printf "<result:%s:%s>" "$?" "${PIPESTATUS[*]}"
            } 2>stage-error
            """, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("<result:1:0 1>", host.StandardOutput.TextContent);
        ByteCaptureAssert.Empty(host.StandardError.Content);
        Assert.Equal("line 4: ${value@Z}: bad substitution\nhandlerhandler", host.ReadFile("/stage-error"));
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task InheritedPipelineExitRestoresOnlyTheDescriptorsChangedOutsideTheFork(bool subshell, bool restoreError)
    {
        var entry = subshell ? "(" : ": | {";
        var end = subshell ? ")" : "}";
        var outerRedirection = restoreError ? "2>outer-error" : "3>outer-aux";
        var script = $$"""
            value=present
            exec 3>base-aux
            {
                {{entry}}
                    trap 'printf handler >&2; printf aux >&3' EXIT
                    : | : "${value@Z}"
                    printf "<result:%s:%s>" "$?" "${PIPESTATUS[*]}"
                {{end}} 2>child-error 3>child-aux
            } {{outerRedirection}}
            """;
        var governor = new MemoryGovernor(256 * 1024);
        await using var host = new TestHost { MemoryBudget = governor };
        var result = await host.RunAsync(script, CancellationToken.None);

        var diagnostic = "line 6: ${value@Z}: bad substitution\n";
        Assert.Equal(0, result.ExitCode);
        Assert.Equal("<result:1:0 1>", host.StandardOutput.TextContent);
        Assert.Equal(restoreError ? "handler" : "", host.StandardError.TextContent);
        Assert.Equal(diagnostic + (restoreError ? "handler" : "handlerhandler"), host.ReadFile("/child-error"));
        Assert.Equal(restoreError ? "auxaux" : "aux", host.ReadFile("/child-aux"));
        Assert.Equal(restoreError ? "" : "aux", host.ReadFile("/base-aux"));
        Assert.Empty(host.ReadFileBytes(restoreError ? "/outer-error" : "/outer-aux"));
        Assert.Equal(0, host.OpenFileCount);
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Fact]
    public async Task InheritedPipelineExitInACaptureUnwindsTheNestedSource()
    {
        var script = $$"""
            set -- outer
            value=present
            {
                value=$(
                    trap '{{PrintParserExitFrame}}' EXIT
                    source ./sample.sh reader 2>reader-error
                )
            } 2>capture-error
            printf "%s" "$value"
            """;
        await using var host = new TestHost();
        host.AddFile("/sample.sh", """
            : | : "${value@Z}"
            printf "<result:%s:%s>" "$?" "${PIPESTATUS[*]}"

            """);
        var result = await host.RunAsync(script, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("<exit:1:1:outer:unset><result:1:0 1><exit:0:0:outer:unset>", host.StandardOutput.TextContent);
        ByteCaptureAssert.Empty(host.StandardError.Content);
        Assert.Equal("./sample.sh: line 1: ${value@Z}: bad substitution\n", host.ReadFile("/reader-error"));
        Assert.Equal("handlerhandler", host.ReadFile("/capture-error"));
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [BothExecutionModes("true | prefix=value source ./sample.sh reader 2>reader-error", "false 2>inner-error",
        "<exit:1:1:reader:unset><prefix:value>", "reader-error")]
    [BothExecutionModes("true | prefix=value source ./sample.sh reader 2>reader-error", "fail() { return 7; }; fail",
        "<exit:1:7:reader:unset><prefix:value>", "reader-error")]
    [BothExecutionModes("true | prefix=value source ./sample.sh reader 2>reader-error", "(exit 7)",
        "<exit:1:7:reader:unset><prefix:value>", "reader-error")]
    [BothExecutionModes("run() { local x=local; true | prefix=value source ./sample.sh reader 2>reader-error; }; run function",
        "{ false; } 2>inner-error", "<exit:1:1:reader:unset><prefix:unset>", "inner-error")]
    [BothExecutionModes("run() { local x=local; prefix=value source ./sample.sh reader 2>reader-error; }; true | run function 2>stage-error",
        "false", "<exit:1:1:function:unset><prefix:unset>", "stage-error")]
    [BothExecutionModes("(prefix=value source ./sample.sh reader 2>reader-error) 2>stage-error",
        "source ./nested.sh leaf 2>inner-error", "<exit:1:1:reader:unset><prefix:value>", "reader-error")]
    public async Task LoadedErrexitUsesTheReachedReaderAndDescriptorOwners(
        bool prepared, string invocation, string failure, string expectedOutput, string expectedFile)
    {
        var script = $"set -e\nset -- outer\n{invocation}\nprintf skipped\n";
        var body = $"trap '{PrintParserExitFrame}; printf \"<prefix:%s>\" \"${{prefix-unset}}\"' EXIT\n:\n{failure}\nprintf skipped\n";
        await using var host = new TestHost();
        host.AddFile("/sample.sh", body);
        host.AddFile("/nested.sh", "false\n");
        var status = prepared ? (await EndToEndHarness.RunScriptAsync(script, host)).ExitCode
            : (await host.RunAsync(script, CancellationToken.None)).ExitCode;

        Assert.Equal(1, status);
        Assert.Equal(expectedOutput, host.StandardOutput.TextContent);
        ByteCaptureAssert.Empty(host.StandardError.Content);
        Assert.Equal("handler", host.ReadFile("/" + expectedFile));
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [InlineData("false", " 2>inner-error", "<exit:1:1:outer:unset>", "/outer-error")]
    [InlineData(": | false", " 2>inner-error", "<exit:1:0 1:inner:unset>", "/outer-error")]
    [InlineData(": | false", "", "<exit:1:0 1:inner:unset>", "/function-error")]
    public async Task NestedLoadedErrexitRestoresOnlyMappingsBetweenReaderEntries(
        string failure, string innerRedirection, string expectedOutput, string handlerPath)
    {
        var script = $$"""
            set -e
            set -- outer
            trap '{{PrintParserExitFrame}}' EXIT
            f() {
                local x=local
                {{failure}}
                printf skipped
            }
            eval 'eval "f inner 2>function-error"{{innerRedirection}}' 2>outer-error
            """;
        var governor = new MemoryGovernor(256 * 1024);
        await using var host = new TestHost { MemoryBudget = governor };
        var result = await host.RunAsync(script, CancellationToken.None);

        Assert.Equal(1, result.ExitCode);
        Assert.Equal(expectedOutput, host.StandardOutput.TextContent);
        ByteCaptureAssert.Empty(host.StandardError.Content);
        Assert.Equal(handlerPath == "/outer-error" ? "handler" : "", host.ReadFile("/outer-error"));
        Assert.Equal(handlerPath == "/function-error" ? "handler" : "", host.ReadFile("/function-error"));
        if (innerRedirection.Length != 0)
            Assert.Empty(host.ReadFileBytes("/inner-error"));
        Assert.Equal(0, host.OpenFileCount);
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData("false", "<exit:1:1:caller:unset>", "")]
    [InlineData(": | false", "<exit:1:0 1:reader:unset>", "./sample.sh: ")]
    public async Task NestedLoadedErrexitRestoresTheReturnTargetAndItsDiagnosticSource(
        string failure, string expectedOutput, string diagnosticSource)
    {
        var script = $$"""
            set -e
            set -- caller
            trap '{{PrintParserExitFrame}}; return 8' EXIT
            eval 'source ./sample.sh reader 2>source-error' 2>eval-error
            """;
        await using var host = new TestHost();
        host.AddFile("/sample.sh", $$"""
            f() {
                local x=local
                {{failure}}
                printf skipped
            }
            f reached 2>function-error

            """);
        var result = await host.RunAsync(script, CancellationToken.None);

        Assert.Equal(2, result.ExitCode);
        Assert.Equal(expectedOutput, host.StandardOutput.TextContent);
        ByteCaptureAssert.Empty(host.StandardError.Content);
        Assert.Equal($"handler{diagnosticSource}line 1: return: can only `return' from a function or sourced script\n",
            host.ReadFile("/eval-error"));
        Assert.Empty(host.ReadFileBytes("/source-error"));
        Assert.Empty(host.ReadFileBytes("/function-error"));
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CallbackReaderExitInACaptureUsesTheEnclosingDescriptorMappings(bool useSource)
    {
        const string body = "f() { : | false; printf skipped; }; f 2>function-error";
        var reader = useSource ? "source ./sample.sh" : $"eval '{body}'";
        var script = $$"""
            set -e
            captured=$(
                set -e
                trap 'printf output; printf handler >&2; printf third >&3' EXIT
                callback() { {{reader}} >reader-out 2>reader-error 3>reader-three; }
                {
                    mapfile -c 1 -C callback rows <input >mapfile-out 3>mapfile-three
                } 2>group-error
            )
            printf skipped
            """;
        var governor = new MemoryGovernor(256 * 1024);
        await using var host = new TestHost { MemoryBudget = governor };
        host.AddFile("/input", "record\n");
        host.AddFile("/sample.sh", body);
        var result = await host.RunAsync(script, CancellationToken.None);

        Assert.Equal(1, result.ExitCode);
        ByteCaptureAssert.Empty(host.StandardOutput.Content);
        ByteCaptureAssert.Empty(host.StandardError.Content);
        Assert.Equal("output", host.ReadFile("/mapfile-out"));
        Assert.Equal("handler", host.ReadFile("/group-error"));
        Assert.Equal("third", host.ReadFile("/mapfile-three"));
        Assert.Empty(host.ReadFileBytes("/reader-out"));
        Assert.Empty(host.ReadFileBytes("/reader-error"));
        Assert.Empty(host.ReadFileBytes("/reader-three"));
        Assert.Empty(host.ReadFileBytes("/function-error"));
        Assert.Equal(0, host.OpenFileCount);
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Fact]
    public async Task NestedCallbackReaderExitInACaptureRestoresDisjointDescriptorScopes()
    {
        await using var host = new TestHost();
        host.AddFile("/input", "record\n");
        var result = await host.RunAsync("""
            set -e
            {
                captured=$(
                    set -e
                    trap 'printf handler >&2; printf third >&3; printf fourth >&4' EXIT
                    outer() {
                        mapfile -c 1 -C inner innerRows <input 2>inner-error 3>inner-three
                    }
                    inner() {
                        eval 'exec 4>persisted-four; f() { : | false; }; f 2>function-error' 2>eval-error 3>eval-three
                    }
                    mapfile -c 1 -C outer outerRows <input 2>outer-error
                )
            } 3>base-three 4>base-four
            """, CancellationToken.None);

        Assert.Equal(1, result.ExitCode);
        Assert.Equal("handler", host.StandardError.TextContent);
        Assert.Empty(host.ReadFileBytes("/outer-error"));
        Assert.Empty(host.ReadFileBytes("/inner-error"));
        Assert.Empty(host.ReadFileBytes("/eval-error"));
        Assert.Empty(host.ReadFileBytes("/function-error"));
        Assert.Empty(host.ReadFileBytes("/base-three"));
        Assert.Empty(host.ReadFileBytes("/eval-three"));
        Assert.Equal("third", host.ReadFile("/inner-three"));
        Assert.Equal("fourth", host.ReadFile("/persisted-four"));
        Assert.Empty(host.ReadFileBytes("/base-four"));
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [InlineData("eval", "f() { false; }; f reached 2>function-error", "<frame:1:1:outer>")]
    [InlineData("source ./sample.sh source", ": | false", "<frame:1:0 1:outer>")]
    [InlineData("source ./sample.sh", "f() { : | false; }; f reached 2>function-error", "<frame:1:0 1:inner>")]
    public async Task CaptureExitRestoresTheRemainingCallbackReturnFrame(string reader, string body, string expected)
    {
        var invocation = reader == "eval" ? $"eval '{body}'" : reader;
        var script = $$"""
            set -e
            set -- capture
            captured=$(
                set -e
                trap 'printf "<frame:%s:%s:%s>" "$?" "${PIPESTATUS[*]}" "$1" >&2; return 8' EXIT
                outer() {
                    set -- outer
                    mapfile -c 1 -C inner innerRows <input 2>inner-error
                }
                inner() {
                    set -- inner
                    {{invocation}} 2>reader-error
                }
                mapfile -c 1 -C outer outerRows <input 2>outer-error
            )
            printf skipped
            """;
        var governor = new MemoryGovernor(256 * 1024);
        await using var host = new TestHost { MemoryBudget = governor };
        host.AddFile("/input", "record\n");
        host.AddFile("/sample.sh", body);
        var result = await host.RunAsync(script, CancellationToken.None);

        Assert.Equal(8, result.ExitCode);
        Assert.Equal(expected, host.StandardError.TextContent);
        ByteCaptureAssert.Empty(host.StandardOutput.Content);
        Assert.Empty(host.ReadFileBytes("/outer-error"));
        Assert.Empty(host.ReadFileBytes("/inner-error"));
        Assert.Empty(host.ReadFileBytes("/reader-error"));
        Assert.Equal(0, host.OpenFileCount);
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Fact]
    public async Task CaptureExitRestoresTheDiagnosticSourceThroughDisjointReaderUnwinds()
    {
        await using var host = new TestHost();
        host.AddFile("/input", "record\n");
        host.AddFile("/driver.sh", """
            outer() {
                set -- outer
                mapfile -c 1 -C inner innerRows <input 2>inner-error
            }
            inner() {
                set -- inner
                source ./reached.sh reached 2>reached-error
            }
            mapfile -c 1 -C outer outerRows <input 2>outer-error
            """);
        host.AddFile("/reached.sh", "f() { false; }; f reached 2>function-error");
        var result = await host.RunAsync("""
            set -e
            set -- capture
            captured=$(
                set -e
                trap 'printf "<frame:%s:%s:%s>" "$?" "${PIPESTATUS[*]}" "$1" >&2; return 8' EXIT
                source ./driver.sh driver 2>driver-error
            )
            """, CancellationToken.None);

        Assert.Equal(2, result.ExitCode);
        Assert.Equal("<frame:1:1:driver>./driver.sh: line 1: return: can only `return' from a function or sourced script\n",
            host.StandardError.TextContent);
        Assert.Empty(host.ReadFileBytes("/driver-error"));
        Assert.Empty(host.ReadFileBytes("/reached-error"));
        Assert.Empty(host.ReadFileBytes("/function-error"));
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [InlineData("set -- from-reader", ":", "reached")]
    [InlineData(":", "set -- from-function", "reader")]
    [InlineData("set -- from-reader", "set -- from-function", "from-function")]
    public async Task NestedLoadedErrexitHonorsGlobalArgumentReplacementsAcrossFunctionEntry(
        string readerCommand, string functionCommand, string expectedArgument)
    {
        var script = $$"""
            set -e
            trap '{{PrintParserExitFrame}}' EXIT
            eval 'source ./sample.sh reader 2>source-error' 2>eval-error
            """;
        await using var host = new TestHost();
        host.AddFile("/sample.sh", $$"""
            {{readerCommand}}
            f() {
                {{functionCommand}}
                : | false
                printf skipped
            }
            f reached 2>function-error

            """);
        var result = await host.RunAsync(script, CancellationToken.None);

        Assert.Equal(1, result.ExitCode);
        Assert.Equal($"<exit:1:0 1:{expectedArgument}:unset>", host.StandardOutput.TextContent);
        Assert.Equal("handler", host.ReadFile("/eval-error"));
        Assert.Equal(0, host.OpenFileCount);
    }

    [Fact]
    public async Task ExitActionKeepsItsOwnErrexitStatusInADirectPipelineReader()
    {
        await using var host = new TestHost();
        var result = await host.RunAsync("""
            set -e
            true | eval 'trap "return 9" EXIT; (exit 7)' 2>reader-error
            printf skipped
            """, CancellationToken.None);

        Assert.Equal(2, result.ExitCode);
        ByteCaptureAssert.Empty(host.StandardOutput.Content);
        ByteCaptureAssert.Empty(host.StandardError.Content);
        Assert.Equal("line 1: return: can only `return' from a function or sourced script\n", host.ReadFile("/reader-error"));
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [BothExecutionModes("true | stage inner", "", "<exit:7:0:inner:local><parent:7:0 7>")]
    [BothExecutionModes("true | stage inner", "; return 9", "<exit:7:0:inner:local><parent:9:0 9>")]
    [BothExecutionModes("(stage inner)", "", "<exit:7:7:outer:unset><parent:7:7>")]
    public async Task FunctionStageRunsExitWhileItsReturnTargetIsActive(
        bool prepared, string invocation, string actionSuffix, string expectedOutput)
    {
        var script = $$"""
            set -- outer
            stage() {
                local x=local
                trap '{{PrintParserExitFrame}}{{actionSuffix}}' EXIT
                :
                return 7
            }
            {{invocation}} 2>stage-error
            printf "<parent:%s:%s>" "$?" "${PIPESTATUS[*]}"
            """;
        await using var host = new TestHost();
        var exitCode = prepared ? (await EndToEndHarness.RunScriptAsync(script, host)).ExitCode
            : (await host.RunAsync(script, CancellationToken.None)).ExitCode;

        Assert.Equal(0, exitCode);
        Assert.Equal(expectedOutput, host.StandardOutput.TextContent);
        ByteCaptureAssert.Empty(host.StandardError.Content);
        Assert.Equal("handler", host.ReadFile("/stage-error"));
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [BothExecutionModes(false, "return 7", 7, 0, "")]
    [BothExecutionModes(false, "false", 1, 1, "")]
    [BothExecutionModes(false, ")", 2, 257, "./sample.sh: line 3: syntax error near unexpected token `)'\n./sample.sh: line 3: `)'\n")]
    [BothExecutionModes(true, ")", 2, 257, "eval: line 4: syntax error near unexpected token `)'\neval: line 4: `)'\n")]
    public async Task OrdinaryPipelineReaderRestoresReaderArgumentsBeforeStageBindings(
        bool prepared, bool eval, string lastCommand, int status, int pipelineStatus, string diagnostic)
    {
        var body = $"trap '{PrintParserExitFrame}; printf \"<%s>\" \"$prefix\"' EXIT\n:\n{lastCommand}\n";
        var invocation = eval ? "eval '" + body.Replace("'", "'\\''", StringComparison.Ordinal) + "'" : "source ./sample.sh inner";
        var script = $$"""
            set -- outer
            true | prefix=local {{invocation}} 2>stage-error
            printf "<parent:%s:%s>" "$?" "${PIPESTATUS[*]}"
            """;
        await using var host = new TestHost();
        if (!eval)
            host.AddFile("/sample.sh", body);
        var exitCode = prepared ? (await EndToEndHarness.RunScriptAsync(script, host)).ExitCode
            : (await host.RunAsync(script, CancellationToken.None)).ExitCode;

        Assert.Equal(0, exitCode);
        Assert.Equal($"<exit:{status}:{pipelineStatus}:outer:unset><local><parent:{status}:0 {status}>",
            host.StandardOutput.TextContent);
        ByteCaptureAssert.Empty(host.StandardError.Content);
        Assert.Equal(diagnostic + "handler", host.ReadFile("/stage-error"));
        Assert.Equal(0, host.OpenFileCount);
    }

    [Fact]
    public async Task RedirectedGroupStageRunsExitWithItsInheritedReturnTarget()
    {
        await using var host = new TestHost();
        var result = await host.RunAsync($$"""
            caller() {
                true | {
                    trap '{{PrintParserExitFrame}}; return 9' EXIT
                    false
                } 2>stage-error
                printf "<parent:%s:%s>" "$?" "${PIPESTATUS[*]}"
            }
            caller outer
            """, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("<exit:1:1:outer:unset><parent:9:0 9>", host.StandardOutput.TextContent);
        ByteCaptureAssert.Empty(host.StandardError.Content);
        Assert.Equal("handler", host.ReadFile("/stage-error"));
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [BothExecutionModes(false, false, 1, "trap:257:<inner>:<>\n")]
    [BothExecutionModes(true, false, 1, "trap:257:<outer>:<>\n")]
    [BothExecutionModes(false, true, 2, "trap:2:<inner>:<>\n")]
    [BothExecutionModes(true, true, 2, "trap:2:<outer>:<>\n")]
    public async Task LoadedNestedCaptureSyntaxPassesTheReaderStatusToExit(
        bool prepared, bool eval, bool errexit, int expectedStatus, string expectedOutput)
    {
        var body = (errexit ? "set -e\n" : "") + "if " + RejectedNestedCapture + "; then printf unreached; fi\n";
        var reader = eval ? "eval '" + body + "'\n" : "source ./fixture inner\n";
        var script = "trap '" + PrintExitFrame + "' EXIT\nset -- outer\n" + reader + "printf unreached\n";
        await using var host = new TestHost();
        if (!eval)
            host.AddFile("/fixture", body);
        var status = prepared ? (await EndToEndHarness.RunScriptAsync(script, host)).ExitCode
            : (await host.RunAsync(script, CancellationToken.None)).ExitCode;

        Assert.Equal(expectedStatus, status);
        Assert.Equal(expectedOutput, host.StandardOutput.TextContent);
        Assert.Contains("syntax error near unexpected token `printf'", host.StandardError.TextContent);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [BothExecutionModes(false, ")", "./sample.sh: line 2: syntax error near unexpected token `)'\n")]
    [BothExecutionModes(true, ")", "eval: line 5: syntax error near unexpected token `)'\n")]
    [BothExecutionModes(false, "v=$(printf hidden |)", "./sample.sh: line 2: syntax error near unexpected token `)'\n")]
    [BothExecutionModes(false, "if true; then :", "./sample.sh: line 3: syntax error: unexpected end of file\n")]
    [BothExecutionModes(true, "printf \"unclosed", "eval: line 5: unexpected EOF while looking for matching `\"'\n")]
    [BothExecutionModes(true, "printf prefix; v=\"$(for ((1;)); do :; done)\"",
        "eval: line 5: syntax error: arithmetic expression required\n")]
    public async Task ErrexitParserFailureKeepsTheLoadedFrameAndRedirection(bool prepared, bool eval, string syntax, string diagnostic)
    {
        var body = "printf reached\n" + syntax + "\n";
        var invocation = eval ? $"eval '{body}'" : "source ./sample.sh inner";
        var script = $"set -e\nrun() {{ local x=local; trap '{PrintParserExitFrame}' EXIT; {invocation} 2>error\n"
            + "printf skipped\n}\nrun function\n";
        var governor = new MemoryGovernor(256 * 1024);
        await using var host = new TestHost { MemoryBudget = governor };
        if (!eval)
            host.AddFile("/sample.sh", body);
        using var owner = governor.CreateScope();
        var result = prepared
            ? await new Engine().RunAsync(new Eval(Parser.Parse(script)), host, owner, CancellationToken.None)
            : await host.RunAsync(script, CancellationToken.None);

        Assert.Equal(2, result.ExitCode);
        Assert.Equal(eval ? "reached<exit:2:0:function:local>" : "reached<exit:2:0:inner:local>",
            host.StandardOutput.TextContent);
        ByteCaptureAssert.Empty(host.StandardError.Content);
        Assert.Equal(diagnostic + "handler", host.ReadFile("/error"));
        Assert.Equal(0, host.OpenFileCount);
        owner.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Fact]
    public async Task ErrexitParserFailureRunsTheCapturingChildActionBeforeSourceUnwinds()
    {
        await using var host = new TestHost();
        host.AddFile("/sample.sh", "printf reached\nv=$(printf hidden |)\n");
        var script = $"result=$(set -- child; trap '{PrintParserExitFrame}' EXIT; set -e; source ./sample.sh inner 2>error\n"
            + "printf skipped\n)\nprintf \":parent:%s:<%s>:\" \"$?\" \"$result\"\n";

        var result = await host.RunAsync(script, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(":parent:2:<reached<exit:2:0:inner:unset>>:", host.StandardOutput.TextContent);
        ByteCaptureAssert.Empty(host.StandardError.Content);
        Assert.Equal("./sample.sh: line 2: syntax error near unexpected token `)'\nhandler", host.ReadFile("/error"));
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [InlineData(true, "items=(\"$(for ((1;)); do :; done)\")", 1,
        "./sample.sh: line 2: syntax error: arithmetic expression required\n"
        + "./sample.sh: line 2: syntax error: `((1;))'\n"
        + "./sample.sh: line 2: unexpected EOF while looking for matching `\"'\n")]
    [InlineData(false, "items=(\"$(for ((1;)); do :; done)\")", 1,
        "./sample.sh: line 2: syntax error: arithmetic expression required\n"
        + "./sample.sh: line 2: syntax error: `((1;))'\n"
        + "./sample.sh: line 2: unexpected EOF while looking for matching `\"'\n")]
    [InlineData(false, "items=(unfinished", 1, "./sample.sh: line 2: unexpected EOF while looking for matching `)'\n")]
    [InlineData(true, "value=$(printf hidden |)", 257, "./sample.sh: line 2: syntax error near unexpected token `)'\n"
        + "./sample.sh: line 2: `value=$(printf hidden |)'\n")]
    public async Task LoadedParserFailureEndsTheChildThroughItsOwnExitScope(
        bool capture, string unit, int pipelineStatus, string diagnostic)
    {
        var commands = $"set -- child\ntrap '{PrintParserExitFrame}' EXIT\n"
            + "source ./sample.sh inner 2>error || printf skipped\nprintf skipped\n";
        var script = capture ? "result=$(" + commands + ")\nprintf '<caller:%s:%s>' \"$?\" \"$result\"\n"
            : "(" + commands + ")\nprintf '<caller:%s>' \"$?\"\n";
        await using var host = new TestHost();
        host.AddFile("/sample.sh", "printf earlier\n" + unit + "\nprintf skipped\n");

        var result = await host.RunAsync(script, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(capture ? $"<caller:1:earlier<exit:1:{pipelineStatus}:child:unset>>"
            : $"earlier<exit:1:{pipelineStatus}:inner:unset><caller:1>", host.StandardOutput.TextContent);
        Assert.Equal(capture ? "handler" : "", host.StandardError.TextContent);
        Assert.Equal(diagnostic + (capture ? "" : "handler"), host.ReadFile("/error"));
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [BothExecutionModes(true, false, 1, 2, 1)]
    [BothExecutionModes(false, false, 2, 2, 2)]
    [BothExecutionModes(true, true, 1, 257, 1)]
    [BothExecutionModes(false, true, 257, 257, 1)]
    public async Task LoadedParserFailureKeepsTheActivePipelineInvocation(
        bool prepared, bool direct, bool grammar, int exitStatus, int pipelineStatus, int stageStatus)
    {
        var syntax = grammar ? "value=$(printf hidden |)" : "items=($(for ((1;)); do :; done))";
        var diagnostic = grammar ? "./sample.sh: line 3: syntax error near unexpected token `)'\n"
                + "./sample.sh: line 3: `value=$(printf hidden |)'\n"
            : "./sample.sh: line 3: syntax error: arithmetic expression required\n"
                + "./sample.sh: line 3: syntax error: `((1;))'\n";
        const string Call = "source ./sample.sh reader 2>error";
        var script = (direct ? "set -- outer\ntrue | " + Call
            : "stage() { local x=local;\n" + Call + "\nprintf skipped\n}\ntrue | stage child")
            + "\nprintf '<caller:%s>' \"${PIPESTATUS[*]}\"\n";

        var governor = new MemoryGovernor(256 * 1024);
        await using var host = new TestHost { MemoryBudget = governor };
        host.AddFile("/sample.sh", $"trap '{PrintParserExitFrame}' EXIT\nprintf earlier\n{syntax}\nprintf skipped\n");
        using var owner = governor.CreateScope();
        var result = prepared
            ? await new Engine().RunAsync(new Eval(Parser.Parse(script)), host, owner, CancellationToken.None)
            : await host.RunAsync(script, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        var local = direct ? "unset" : "local";
        Assert.Equal($"earlier<exit:{exitStatus}:{pipelineStatus}:reader:{local}><caller:0 {stageStatus}>",
            host.StandardOutput.TextContent);
        ByteCaptureAssert.Empty(host.StandardError.Content);
        Assert.Equal(diagnostic + "handler", host.ReadFile("/error"));
        Assert.Equal(0, host.OpenFileCount);
        owner.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Fact]
    public async Task DirectPipelineReaderKeepsItsExitStatusWithTemporaryBindings()
    {
        await using var host = new TestHost();
        host.AddFile("/sample.sh", $"trap '{PrintParserExitFrame}; printf \"<binding:%s>\" \"$prefix\"' EXIT\n"
            + "printf earlier\nitems=($(for ((1;)); do :; done))\n");
        var result = await host.RunAsync("""
            caller() { local x=local; true | prefix=value source ./sample.sh inner 2>error
            printf "<stage:%s>" "${PIPESTATUS[*]}"
            }
            caller outer
            """, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("earlier<exit:1:2:inner:local><binding:value><stage:0 1>", host.StandardOutput.TextContent);
        ByteCaptureAssert.Empty(host.StandardError.Content);
        Assert.Equal("./sample.sh: line 3: syntax error: arithmetic expression required\n"
            + "./sample.sh: line 3: syntax error: `((1;))'\nhandler", host.ReadFile("/error"));
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [InlineData("items=(\"$(for ((1;)); do :; done)\")", 1,
        "./inner.sh: line 3: syntax error: arithmetic expression required\n"
        + "./inner.sh: line 3: syntax error: `((1;))'\n"
        + "./inner.sh: line 3: unexpected EOF while looking for matching `\"'\n")]
    [InlineData("value=$(printf hidden |)", 257, "./inner.sh: line 3: syntax error near unexpected token `)'\n"
        + "./inner.sh: line 3: `value=$(printf hidden |)'\n")]
    public async Task DirectPipelineReaderRunsExitAfterRestoringItsNestedSource(string syntax, int parserStatus, string diagnostic)
    {
        await using var host = new TestHost();
        host.AddFile("/outer.sh", "source ./inner.sh innermost 2>inner-error\nprintf skipped\n");
        host.AddFile("/inner.sh", $"trap '{PrintParserExitFrame}' EXIT\nprintf before\n{syntax}\nprintf skipped\n");
        var result = await host.RunAsync("""
            set -- outer
            true | source ./outer.sh middle 2>outer-error
            printf "<stage:%s>" "${PIPESTATUS[*]}"
            """, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal($"before<exit:1:{parserStatus}:middle:unset><stage:0 1>", host.StandardOutput.TextContent);
        ByteCaptureAssert.Empty(host.StandardError.Content);
        Assert.Equal(diagnostic, host.ReadFile("/inner-error"));
        Assert.Equal("handler", host.ReadFile("/outer-error"));
        Assert.Equal(0, host.OpenFileCount);
    }

    [Fact]
    public async Task TestedEvalKeepsItsQuotedHeaderRecoveryUnderErrexit()
    {
        var result = await EvaluationTestHelper.RunAsync("""
            trap 'printf ":%s:" "$?"' EXIT
            set -e
            eval 'printf inner
            printf prefix; value="$(for ((1;)); do :; done)"
            ' || printf fallback
            printf after
            """);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("innerprefixafter:0:", result.StdOut);
        Assert.Equal("eval: line 6: syntax error: arithmetic expression required\n"
            + "eval: line 6: syntax error: `((1;))'\n"
            + "eval: line 6: unexpected EOF while looking for matching `\"'\n", result.StdErr);
    }

    [Fact]
    public async Task ErrexitParserFailureDiscardsTheLoadedCommandsTiming()
    {
        await using var host = new TestHost();
        host.AddFile("/sample.sh", "printf reached\n)\n");
        var result = await host.RunAsync("""
            trap 'printf handler >&2' EXIT
            set -e
            time -p source ./sample.sh
            printf skipped
            """, CancellationToken.None);

        Assert.Equal(2, result.ExitCode);
        Assert.Equal("reached", host.StandardOutput.TextContent);
        Assert.Equal("./sample.sh: line 2: syntax error near unexpected token `)'\nhandler", host.StandardError.TextContent);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [InlineData("{assignment} | cat", "", 0, "trap:2:<outer>:<global>\nstages:2 0\ntrap:0:<outer>:<global>\n")]
    [InlineData("{assignment} | cat", "; exit 7", 7, "trap:2:<outer>:<global>\nstages:7 0\ntrap:0:<outer>:<global>\n")]
    [InlineData("{ {assignment}; } | cat", "", 0, "stages:2 0\ntrap:0:<outer>:<global>\n")]
    public async Task RejectedCaptureRunsInheritedExitOnlyDuringSimpleStageExpansion(
        string form, string actionSuffix, int status, string output)
    {
        var script = "trap '" + PrintExitFrame + actionSuffix + "' EXIT\nset -- outer\nx=global\n"
            + form.Replace("{assignment}", RejectedNestedCapture) + PrintStages;
        var result = await EvaluationTestHelper.RunAsync(script);

        Assert.Equal(status, result.ExitCode);
        Assert.Equal(output, result.StdOut);
        Assert.Contains("syntax error near unexpected token `printf'", result.StdErr);
    }

    [Theory]
    [BothExecutionModes]
    public async Task InheritedStageExitRestoresTheLoadedReadersFunctionFrame(bool prepared)
    {
        var script = "trap '" + PrintExitFrame + "' EXIT\nset -- outer\nx=global\n"
            + "f() { local x=local; source ./fixture sourced; }\nf fun\n";
        var body = "g() { local x=local-inner; " + RejectedNestedCapture + " | cat" + PrintStages + "}\ng inner-fun\n";
        await using var host = new TestHost();
        host.AddFile("/fixture", body);
        var status = prepared ? (await EndToEndHarness.RunScriptAsync(script, host)).ExitCode
            : (await host.RunAsync(script, CancellationToken.None)).ExitCode;

        Assert.Equal(0, status);
        Assert.Equal("trap:257:<sourced>:<local>\nstages:1 0\ntrap:0:<outer>:<global>\n", host.StandardOutput.TextContent);
        Assert.Contains("./fixture: command substitution: line", host.StandardError.TextContent);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Fact]
    public async Task StageFunctionExitKeepsArgumentsAfterLosingItsReturnTarget()
    {
        var script = "trap '" + PrintExitFrame + "' EXIT\nset -- outer\nx=global\n"
            + "f() { trap '" + PrintExitFrame + "; return 7' EXIT; " + RejectedNestedCapture + "; }\nf fun | cat" + PrintStages;
        var result = await EvaluationTestHelper.RunAsync(script);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("trap:2:<fun>:<global>\nstages:2 0\ntrap:0:<outer>:<global>\n", result.StdOut);
        Assert.EndsWith("line 1: return: can only `return' from a function or sourced script\n", result.StdErr);
    }

    [Theory]
    [InlineData("trap", 0, "")]
    [InlineData("trap -p EXIT", 0, "")]
    [InlineData("trap -p unknown_name", 1, "line 1: trap: unknown_name: invalid signal specification\n")]
    [InlineData("trap ':' unknown_name", 1, "line 1: trap: unknown_name: invalid signal specification\n")]
    [InlineData("trap - EXIT", 0, "")]
    [InlineData("trap ':' EXIT; trap - EXIT", 0, "")]
    public async Task EmptyTrapCommandsLeaveNoState(string script, int status, string diagnostic)
    {
        var evaluation = new Eval(Parser.Parse(script));
        await using var host = new TestHost();
        var result = await new Engine().RunAsync(evaluation, host);
        var state = EvaluationInspection.State(evaluation);

        Assert.Equal(status, result.ExitCode);
        ByteCaptureAssert.Empty(host.StandardOutput.Content);
        Assert.Equal(diagnostic, host.StandardError.TextContent);
        Assert.Null(state.Traps);
    }

    [Theory]
    [InlineData("trap -p UNKNOWN EXIT", 1, "trap -- ':' EXIT\n",
        "./part: line 2: trap: UNKNOWN: invalid signal specification\n")]
    [InlineData("trap -pz EXIT", 2, "",
        "./part: line 2: trap: -z: invalid option\ntrap: usage: trap [-p] [--] [action condition ...]\n")]
    [InlineData("trap \\\n-pz EXIT", 2, "",
        "./part: line 3: trap: -z: invalid option\ntrap: usage: trap [-p] [--] [action condition ...]\n")]
    [InlineData("trap -p \\\nUNKNOWN EXIT", 1, "trap -- ':' EXIT\n",
        "./part: line 2: trap: UNKNOWN: invalid signal specification\n")]
    [InlineData("trap UNKNOWN", 2, "", "trap: usage: trap [-p] [--] [action condition ...]\n")]
    public async Task SourcedTrapDiagnosticsUseTheReachedStderr(string command, int status, string output, string diagnostic)
    {
        await using var host = new TestHost();
        host.AddFile("/part", "trap ':' EXIT\n" + command + "\nprintf '|result:%s|' \"$?\"\ntrap - EXIT\n");

        var result = await host.RunAsync(". ./part 2>errs\nprintf '|caller:%s|' \"$?\"\n", CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(output + $"|result:{status}||caller:0|", host.StandardOutput.TextContent);
        ByteCaptureAssert.Empty(host.StandardError.Content);
        Assert.Equal(diagnostic, host.ReadFile("/errs"));
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [BothExecutionModes("trap \\\n-pz EXIT", 2, "",
        "line 3: trap: -z: invalid option\ntrap: usage: trap [-p] [--] [action condition ...]\n")]
    [BothExecutionModes("command trap \\\n-pz EXIT", 2, "",
        "line 2: trap: -z: invalid option\ntrap: usage: trap [-p] [--] [action condition ...]\n")]
    [BothExecutionModes("trap -p \\\nUNKNOWN EXIT", 1, "trap -- ':' EXIT\n",
        "line 2: trap: UNKNOWN: invalid signal specification\n")]
    [BothExecutionModes("trap -p EXIT UNKNOWN TERM 1>&-", 1, "",
        "line 2: trap: UNKNOWN: invalid signal specification\nline 2: trap: write error: Bad file descriptor\n")]
    [BothExecutionModes("trap UNKNOWN", 2, "", "trap: usage: trap [-p] [--] [action condition ...]\n")]
    public async Task UnnamedTrapDiagnosticsUseTheReachedStderr(bool prepared, string command, int status, string output, string diagnostic)
    {
        var script = "trap ':' EXIT\n" + command + " 2>errs\nprintf '<%s>' \"$?\"\ntrap - EXIT\n";
        await using var host = new TestHost();
        var exitCode = prepared ? (await EndToEndHarness.RunScriptAsync(script, host)).ExitCode
            : (await host.RunAsync(script, CancellationToken.None)).ExitCode;

        Assert.Equal(0, exitCode);
        Assert.Equal(output + $"<{status}>", host.StandardOutput.TextContent);
        Assert.True(host.StandardError.Content.IsEmpty);
        Assert.Equal(diagnostic, host.ReadFile("/errs"));
        Assert.Equal(0, host.OpenFileCount);
    }

    [Fact]
    public async Task TrapListingErrorsUseTheRetainedFunctionSourceInOrder()
    {
        await using var host = new TestHost();
        host.AddFile("/part", "f(){\n  trap ':' EXIT TERM\n  trap -p EXIT UNKNOWN TERM >&-\n  printf '|result:%s|' \"$?\"\n  trap - EXIT TERM\n}\n");

        var result = await host.RunAsync(". ./part\nf\nprintf '|caller:%s|' \"$?\"\n", CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("|result:1||caller:0|", host.StandardOutput.TextContent);
        Assert.Equal("./part: line 3: trap: UNKNOWN: invalid signal specification\n"
            + "./part: line 3: trap: write error: Bad file descriptor\n", host.StandardError.TextContent);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Fact]
    public async Task ExitActionDiagnosticKeepsTheTerminatingFunctionSourceAfterUnwind()
    {
        var governor = new MemoryGovernor(256 * 1024);
        await using var host = new TestHost { MemoryBudget = governor };
        host.AddFile("/definition", "run() {\n  false\n}\n");
        host.AddFile("/calls", "run\n");
        const string Script = """
            trap 'printf "%s" "${missing:?action}"' EXIT
            set -e
            source ./definition
            source ./calls
            """;

        var result = await host.RunAsync(Script, CancellationToken.None);

        Assert.Equal(1, result.ExitCode);
        ByteCaptureAssert.Empty(host.StandardOutput.Content);
        Assert.Equal("./definition: line 1: missing: action\n", host.StandardError.TextContent);
        Assert.Equal(0, host.OpenFileCount);
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [BothExecutionModes("printf earlier\n)\n", "exit 7", 7,
        "exit trap: line 2: syntax error near unexpected token `)'\nexit trap: line 2: `)'\n")]
    [BothExecutionModes("printf earlier\n)\n", "set -e\nexit 7", 2,
        "exit trap: line 2: syntax error near unexpected token `)'\n")]
    [BothExecutionModes("set -e\nprintf earlier\n)\n", "exit 7", 2,
        "exit trap: line 3: syntax error near unexpected token `)'\n")]
    [BothExecutionModes("set +e\nprintf earlier\n)\n", "set -e\nfalse", 1,
        "exit trap: line 3: syntax error near unexpected token `)'\nexit trap: line 3: `)'\n")]
    [BothExecutionModes("printf earlier\nset -e; )\n", "exit 7", 7,
        "exit trap: line 2: syntax error near unexpected token `)'\nexit trap: line 2: `set -e; )'\n")]
    [BothExecutionModes("printf earlier\n[[ ( ( -z ]]\n", "set -e\nfalse", 2,
        "exit trap: line 2: unexpected argument `]]' to conditional unary operator\n")]
    [BothExecutionModes("printf earlier\n[[ ( ( ]]\n", "set -e\nfalse", 2,
        "exit trap: line 2: expected `)'\n")]
    [BothExecutionModes("printf earlier\n[[ -z \"\n", "set -e\nfalse", 2,
        "exit trap: line 2: unexpected EOF while looking for matching `\"'\n")]
    [BothExecutionModes("printf earlier\nif true; then :\n", "exit 7", 7,
        "exit trap: line 3: syntax error: unexpected end of file\n")]
    [BothExecutionModes("printf earlier\nvalue=$(printf hidden |)\n", "set -e\nfalse", 2,
        "exit trap: line 2: syntax error near unexpected token `)'\n")]
    public async Task ExitActionParserUsesTheReachedOptionState(bool prepared, string action, string ending, int status, string error)
    {
        var script = $"trap '{action}' EXIT\n{ending}\n";
        var governor = new MemoryGovernor(256 * 1024);
        await using var host = new TestHost { MemoryBudget = governor };
        using var owner = governor.CreateScope();
        var result = prepared
            ? await new Engine().RunAsync(new Eval(Parser.Parse(script)), host, owner, CancellationToken.None)
            : await host.RunAsync(script, CancellationToken.None);

        Assert.Equal(status, result.ExitCode);
        Assert.Equal("earlier", host.StandardOutput.TextContent);
        Assert.Equal(error, host.StandardError.TextContent);
        Assert.Equal(0, host.OpenFileCount);
        owner.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData("exit 7", 7, "earlierprefix", "exit trap: line 2: syntax error: `((1;))'\n"
        + "exit trap: line 2: unexpected EOF while looking for matching `\"'\n")]
    [InlineData("set -e\nfalse", 2, "earlier", "")]
    public async Task ExitActionQuotedHeaderRecoveryUsesTheReachedOptionState(string ending, int status, string output, string recovery)
    {
        var result = await EvaluationTestHelper.RunAsync("trap 'printf earlier\nprintf prefix; "
            + "value=\"$(for ((1;)); do :; done)\"\n' EXIT\n" + ending + "\n");

        Assert.Equal(status, result.ExitCode);
        Assert.Equal(output, result.StdOut);
        Assert.Equal("exit trap: line 2: syntax error: arithmetic expression required\n" + recovery, result.StdErr);
    }

    [Fact]
    public async Task ExitActionParserWritesItsLabelToTheReachedStderr()
    {
        await using var host = new TestHost();
        host.AddFile("/ending", "exit 7\n");
        var result = await host.RunAsync("trap 'printf earlier\n)\n' EXIT\nsource ./ending 2>diagnostics\n", CancellationToken.None);

        Assert.Equal(7, result.ExitCode);
        Assert.Equal("earlier", host.StandardOutput.TextContent);
        ByteCaptureAssert.Empty(host.StandardError.Content);
        Assert.Equal("./ending: exit trap: line 2: syntax error near unexpected token `)'\n"
            + "./ending: exit trap: line 2: `)'\n", host.ReadFile("/diagnostics"));
        Assert.Equal(0, host.OpenFileCount);
    }

    [Fact]
    public async Task ResetDuringExitKeepsTheSavedStatus()
    {
        var result = await EvaluationTestHelper.RunAsync("""
            trap 'trap - EXIT; trap -p; printf running; false; exit' EXIT
            exit 7
            """);

        Assert.Equal(7, result.ExitCode);
        Assert.Equal("running", result.StdOut);
        Assert.Empty(result.StdErr);
    }

    [Fact]
    public async Task BundledTrapListingAndAnInvalidOptionPreserveTheRegistration()
    {
        var result = await EvaluationTestHelper.RunAsync("""
            trap ':' EXIT
            trap -pz EXIT
            printf '<%s>' "$?"
            trap -pp -- EXIT
            trap - EXIT
            """);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("<2>trap -- ':' EXIT\n", result.StdOut);
        Assert.Equal("line 2: trap: -z: invalid option\ntrap: usage: trap [-p] [--] [action condition ...]\n", result.StdErr);
    }

    [Fact]
    public async Task TrapUsageWritesTheInvalidOptionByteToTheReachedDescriptor()
    {
        await using var host = new TestHost();
        var result = await host.RunAsync("trap $'-p\\xff' 2>diagnostic", CancellationToken.None);
        byte[] expected = [.. "line 1: trap: -"u8, 0xff,
            .. ": invalid option\ntrap: usage: trap [-p] [--] [action condition ...]\n"u8];

        Assert.Equal(2, result.ExitCode);
        ByteCaptureAssert.Empty(host.StandardOutput.Content);
        ByteCaptureAssert.Empty(host.StandardError.Content);
        Assert.Equal(expected, host.ReadFileBytes("/diagnostic"));
        Assert.Equal(0, host.OpenFileCount);
    }

    [Fact]
    public async Task TrapHelpUsesTheReachedOutputAndPreservesUsageWithClosedStdout()
    {
        await using var host = new TestHost();
        var result = await host.RunAsync("""
            trap -pp --help >documentation
            printf '<%s>' "$?"
            trap --help 1>&-
            printf '<%s>' "$?"
            """, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("<2><2>", host.StandardOutput.TextContent);
        ByteCaptureAssert.Empty(host.StandardError.Content);
        Assert.StartsWith("trap: trap [-p] [--] [action condition ...]\n    ", host.ReadFile("/documentation"));
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [InlineData("trap -- --help EXIT", "<0>trap -- '--help' EXIT\n", "")]
    [InlineData("trap -pp -- --help", "<1>trap -- ':' EXIT\n", "line 1: trap: --help: invalid signal specification\n")]
    [InlineData("trap --help=value", "<2>trap -- ':' EXIT\n",
        "line 1: trap: --: invalid option\ntrap: usage: trap [-p] [--] [action condition ...]\n")]
    public async Task TrapOnlyRecognizesExactHelpBeforeItsTerminator(string invocation, string output, string diagnostic)
    {
        var result = await EvaluationTestHelper.RunAsync(
            "trap ':' EXIT; " + invocation + "; printf '<%s>' \"$?\"; trap -p EXIT; trap - EXIT");

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(output, result.StdOut);
        Assert.Equal(diagnostic, result.StdErr);
    }

    [Theory]
    [InlineData("trap -p -- $'\\r+15\\t'", "trap -- 'sample' SIGTERM\n|0|trap -- 'sample' SIGTERM\n", "")]
    [InlineData("trap -p -- -0", "trap -- '' EXIT\n|0|trap -- 'sample' SIGTERM\n", "")]
    [InlineData("trap -- ' +15 '", "|0|", "")]
    [InlineData("trap -- - $'\\v15'", "|0|", "")]
    [InlineData("trap -- '+15' INT", "|0|trap -- 'sample' SIGTERM\ntrap -- '+15' SIGINT\n", "")]
    [InlineData("trap -p -- $'15\\n'", "|1|trap -- 'sample' SIGTERM\n", "line 1: trap: 15\n: invalid signal specification\n")]
    public async Task TrapNumericConditionsPreserveActionAndResetClassification(string command, string output, string error)
    {
        var script = "trap sample TERM; trap '' EXIT; " + command + "; printf '|%s|' \"$?\"; trap -p TERM INT";
        var result = await EndToEndHarness.RunScriptAsync(script, EndToEndHarness.BuildTree([]));

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(output, result.StdOut);
        Assert.Equal(error, result.StdErr);
    }

    [Theory]
    [InlineData("65")]
    [InlineData("00065")]
    [InlineData("9223372036854775808")]
    public async Task OutOfRangeDecimalTrapActionsPreserveTheirSpelling(string action)
    {
        var result = await EvaluationTestHelper.RunAsync(
            $"trap ':' EXIT; trap -- '{action}' EXIT TERM; printf '<%s>' \"$?\"; trap -p EXIT TERM; trap - EXIT TERM");

        Assert.Equal(0, result.ExitCode);
        Assert.Equal($"<0>trap -- '{action}' EXIT\ntrap -- '{action}' SIGTERM\n", result.StdOut);
        Assert.Empty(result.StdErr);
    }

    [Theory]
    [InlineData("000", 0, "")]
    [InlineData("64", 1, "line 1: trap: 64: invalid signal specification\n")]
    public async Task LegacyDecimalResetStillProcessesLaterConditions(string selector, int status, string diagnostic)
    {
        var result = await EvaluationTestHelper.RunAsync(
            $"trap 'printf old' EXIT; trap {selector} EXIT; printf '<%s>' \"$?\"; trap -p EXIT");

        Assert.Equal(0, result.ExitCode);
        Assert.Equal($"<{status}>", result.StdOut);
        Assert.Equal(diagnostic, result.StdErr);
    }

    [Theory]
    [InlineData("TERM", "<0>", "")]
    [InlineData("unknown_name", "<2>trap -- ':' SIGTERM\n", "trap: usage: trap [-p] [--] [action condition ...]\n")]
    public async Task SingleTrapResetDiscardsInheritedListingOnlyAfterValidatingTheCondition(
        string condition, string expected, string diagnostic)
    {
        await using var host = new TestHost();
        var result = await EndToEndHarness.RunScriptAsync(
            $"trap ':' TERM; (trap {condition}; printf '<%s>' \"$?\"; trap -p TERM); trap - TERM", host);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(expected, result.StdOut);
        Assert.Equal(diagnostic, result.StdErr);
    }

    [Fact]
    public async Task OutOfRangeDecimalActionRunsTheNamedFunctionOnExit()
    {
        var result = await EvaluationTestHelper.RunAsync("function 65 { printf reached; }; trap 65 EXIT; exit 7");

        Assert.Equal(7, result.ExitCode);
        Assert.Equal("reached", result.StdOut);
        Assert.Empty(result.StdErr);
    }

    [Theory]
    [InlineData("trap -p", "trap -- ':' EXIT\ntrap -- ':' SIGHUP\ntrap -- ':' SIGINT\ntrap -- ':' SIGTERM\n")]
    [InlineData("trap -p term INT 1 0 term",
        "trap -- ':' SIGTERM\ntrap -- ':' SIGINT\ntrap -- ':' SIGHUP\ntrap -- ':' EXIT\ntrap -- ':' SIGTERM\n")]
    public async Task TrapListingUsesCanonicalNamesInTheRequestedOrder(string listing, string output)
    {
        var result = await EvaluationTestHelper.RunAsync("trap ':' EXIT HUP INT TERM; " + listing + "; trap - EXIT HUP INT TERM");

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(output, result.StdOut);
        Assert.Empty(result.StdErr);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NestedSubshellTrapListingsFollowTheReachedShellWithoutRunningInheritedHandlers(bool prepared)
    {
        const string script = """
            trap 'printf P' EXIT
            trap 'printf T' TERM
            (
                printf '<child-before>\n'
                trap -p EXIT TERM
                printf '<grandchild-before>\n'
                (trap -p EXIT TERM)
                trap 'printf C' EXIT
                printf '<grandchild-after>\n'
                (trap -p EXIT TERM)
                printf '<child-after>\n'
                trap -p EXIT TERM
            )
            printf '\n<parent>\n'
            trap -p EXIT TERM
            """;
        const string parentListing = "trap -- 'printf P' EXIT\ntrap -- 'printf T' SIGTERM\n";
        const string childListing = "trap -- 'printf C' EXIT\n";
        await using var host = new TestHost();
        var status = prepared
            ? (await EndToEndHarness.RunScriptAsync(script, host)).ExitCode
            : (await host.RunAsync(script, CancellationToken.None)).ExitCode;

        Assert.Equal(0, status);
        Assert.Equal("<child-before>\n" + parentListing + "<grandchild-before>\n" + parentListing
            + "<grandchild-after>\n" + childListing + "<child-after>\n" + childListing + "C\n<parent>\n" + parentListing + "P",
            host.StandardOutput.TextContent);
        Assert.True(host.StandardError.Content.IsEmpty);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [InlineData("\"'\"", "\\'")]
    [InlineData("\"''\"", "''\\'''\\'''")]
    [InlineData("\"a'b\"", "'a'\\''b'")]
    public async Task TrapListingQuotesApostrophes(string action, string quoted)
    {
        var result = await EvaluationTestHelper.RunAsync($"trap -- {action} EXIT; trap -p EXIT; trap - EXIT");

        Assert.Equal(0, result.ExitCode);
        Assert.Equal($"trap -- {quoted} EXIT\n", result.StdOut);
        Assert.Empty(result.StdErr);
    }

    [Theory]
    [InlineData("trap -p", "line 1: trap: write error: Bad file descriptor\n")]
    [InlineData("trap -p HUP unknown_name TERM", "line 1: trap: unknown_name: invalid signal specification\n"
        + "line 1: trap: write error: Bad file descriptor\n")]
    public async Task ShellClosedTrapListingReportsItsWriteFailureAfterNameDiagnostics(string listing, string diagnostic)
    {
        await using var host = new TestHost();
        var result = await host.RunAsync("trap ':' HUP TERM; " + listing + " >&- 2>diagnostic", CancellationToken.None);

        Assert.Equal(1, result.ExitCode);
        ByteCaptureAssert.Empty(host.StandardOutput.Content);
        ByteCaptureAssert.Empty(host.StandardError.Content);
        Assert.Equal(diagnostic, host.ReadFile("/diagnostic"));
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [InlineData("trap", false, false)]
    [InlineData("trap -p unknown_name HUP TERM", true, false)]
    [InlineData("trap -p HUP TERM", false, true)]
    public async Task HostTrapListingStopsOnTheFirstTerminalWrite(
        string listing, bool invalidName, bool writeFailure)
    {
        var evaluation = new Eval(Parser.Parse("trap ':' HUP TERM; " + listing));
        var host = new TestOperationVisitor([]) { RecordAppends = true };
        if (invalidName)
            host.EnqueueAppendResult(DescriptorWriteResult.Open);
        host.EnqueueAppendResult(writeFailure
            ? DescriptorWriteResult.Failure(new OperationError("Synthetic write failure\n"))
            : DescriptorWriteResult.Closed);
        if (writeFailure)
            host.EnqueueAppendResult(DescriptorWriteResult.Open);

        var result = await new Engine().RunAsync(evaluation, host, CancellationToken.None);

        Assert.Equal(invalidName || writeFailure ? 1 : 0, result.ExitCode);
        FileDescriptor[] expected = invalidName ? [FileDescriptor.StdErr, FileDescriptor.StdOut]
            : writeFailure ? [FileDescriptor.StdOut, FileDescriptor.StdErr] : [FileDescriptor.StdOut];
        Assert.Equal(expected, host.Appends.Select(static append => append.Descriptor));
        Assert.Equal("trap -- ':' SIGHUP\n"u8.ToArray(), host.Appends[invalidName ? 1 : 0].Content);
        if (invalidName)
            Assert.Equal("line 1: trap: unknown_name: invalid signal specification\n"u8.ToArray(), host.Appends[0].Content);
        if (writeFailure)
            Assert.Equal("line 1: trap: write error: Synthetic write failure\n"u8.ToArray(), host.Appends[1].Content);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TrapListingReleasesTheFirstRecordBeforeWritingTheSecond(bool manyQuotes)
    {
        const int Width = 4096;
        var action = new byte[Width];
        action.AsSpan().Fill(manyQuotes ? (byte)'\'' : (byte)'x');
        action[^1] = 0xff;
        var printable = new string((char)action[0], Width - 1).Replace("'", "'\\''", StringComparison.Ordinal);
        byte[] expected = [.. "trap -- '"u8, .. System.Text.Encoding.ASCII.GetBytes(printable), 0xff, .. "' SIGINT\n"u8];
        var state = new Eval(Parser.Parse("trap \"$1\" INT; trap -p INT INT"));
        state.ReplacePositionalParameters([ShellValue.FromBytes(action)]);
        var governor = new MemoryGovernor(512 * 1024);
        using var owner = governor.CreateScope();
        state.Memory.Budget = owner;

        var first = Assert.IsType<WriteOperation>(await state.GetNextStep());
        var beforeFirst = (state.Memory.Workspace.Bytes, governor.ReservedBytes);
        var firstContent = first.Content.ToArray();
        first.SetResult(DescriptorWriteResult.Open);
        var second = Assert.IsType<WriteOperation>(await state.GetNextStep());
        var beforeSecond = (state.Memory.Workspace.Bytes, governor.ReservedBytes);
        var secondContent = second.Content.ToArray();
        second.SetResult(DescriptorWriteResult.Open);

        Assert.Null(await state.GetNextStep());
        Assert.Equal(0, state.LastExitCode);
        Assert.Equal(FileDescriptor.StdOut, first.FileDescriptor);
        Assert.Equal(FileDescriptor.StdOut, second.FileDescriptor);
        Assert.Equal(expected, firstContent);
        Assert.Equal(expected, secondContent);
        Assert.Equal(beforeFirst, beforeSecond);
        owner.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    // GNU Bash 5.2.21 / 5.2.37, C locale, pipefail. Golden bytes and complete
    // file effects are independent of managed parsing and diagnostic wording.
    public static IEnumerable<object[]> Actions()
    {
        var cases = new object[][]
        {
            ["root-separate", "trap 'printf first\n)\n' EXIT; exit 7", 7, "6669727374", true, true, false, false, ""],
            ["root-same-unit", "trap 'printf wrong; )\n' EXIT; exit 7", 7, "", true, true, false, false, ""],
            ["root-semicolon-newline", "trap 'printf first;\n)\n' EXIT; exit 7", 7, "6669727374", true, true, false, false, ""],
            ["root-second-unit", "trap 'printf A\nprintf wrong; )\n' EXIT; exit 7", 7, "41", true, true, false, false, ""],
            ["root-assignment", "trap 'value=changed\nprintf '\\''%s'\\'' \"$value\"\n)\n' EXIT; exit 7", 7, "6368616E676564", true, true, false, false, ""],
            ["root-file", "trap 'printf first >out\n)\n' EXIT; exit 7", 7, "", true, true, false, true, "6669727374"],
            ["root-same-unit-file", "trap 'printf wrong >out; )\n' EXIT; exit 7", 7, "", true, true, false, false, ""],
            ["root-descriptor", "trap 'exec 3>out\nprintf first >&3\n)\n' EXIT; exit 7", 7, "", true, true, false, true, "6669727374"],
            ["root-unfinished", "trap 'printf first\nif true; then printf wrong\n' EXIT; exit 7", 7, "6669727374", true, true, false, false, ""],
            ["root-invalid-function", "trap 'printf first\nf(){ printf wrong; )\n}\n' EXIT; exit 7", 7, "6669727374", true, true, false, false, ""],
            ["root-quoted-newline", "trap 'printf '\\''%s'\\'' '\\''first\nsecond'\\''\n)\n' EXIT; exit 7", 7, "66697273740A7365636F6E64", true, true, false, false, ""],
            ["root-here-document", "trap 'cat <<EOF\nbody ) '\\''\nEOF\n)\n' EXIT; exit 7", 7, "626F6479202920270A", true, true, false, false, ""],
            ["root-same-unit-here-document", "trap 'cat <<EOF; )\nbody\nEOF\n' EXIT; exit 7", 7, "", true, true, false, false, ""],
            ["root-early-exit", "trap 'printf first\nexit 9\n)\n' EXIT; exit 7", 9, "6669727374", false, false, false, false, ""],
            ["root-same-unit-exit", "trap 'exit 9; )\n' EXIT; exit 7", 7, "", true, true, false, false, ""],
            ["root-default-exit", "trap 'printf first\nexit\n)\n' EXIT; exit 7", 7, "6669727374", false, false, false, false, ""],
            ["root-return", "trap 'printf first\nreturn 9\n)\n' EXIT; exit 7", 7, "6669727374", true, true, false, false, ""],
            ["root-default-return", "trap 'printf first\nreturn\n)\n' EXIT; exit 7", 7, "6669727374", true, true, false, false, ""],
            ["root-arithmetic-expansion", "trap 'printf first\nx=$((1/0))\nprintf wrong\n)\n' EXIT; exit 7", 7, "666972737477726F6E67", true, true, false, false, ""],
            ["root-readonly-assignment", "trap 'readonly x=old\nprintf first\nx=new\nprintf wrong\n)\n' EXIT; exit 7", 7, "666972737477726F6E67", true, true, false, false, ""],
            ["root-parameter-failure", "trap 'printf first\n: ${missing?inner}\nprintf wrong\n)\n' EXIT; exit 7", 7, "6669727374", false, true, false, false, ""],
            ["root-valid-last-failure", "trap 'printf first\nfalse\n' EXIT; exit 7", 7, "6669727374", false, false, false, false, ""],
            ["root-valid-last-success", "trap 'printf first\ntrue\n' EXIT; exit 7", 7, "6669727374", false, false, false, false, ""],
            ["root-blank", "trap '# synthetic\n\n' EXIT; exit 7", 7, "", false, false, false, false, ""],
            ["root-replace-handler", "trap 'trap '\\''printf wrong'\\'' EXIT\nprintf once\nexit 9\n)\n' EXIT; exit 7", 9, "6F6E6365", false, false, false, false, ""],
            ["root-reset-handler", "trap 'trap - EXIT\nprintf once\nexit 9\n)\n' EXIT; exit 7", 9, "6F6E6365", false, false, false, false, ""],
            ["root-pipeline", "trap 'printf A | cat\n)\n' EXIT; exit 7", 7, "41", true, true, false, false, ""],
            ["root-compound", "trap '{\nprintf A\nprintf B\n}\n)\n' EXIT; exit 7", 7, "4142", true, true, false, false, ""],
            ["root-byte-output", "trap 'printf '\\''%s'\\'' $'\\''\\377\\r'\\''\n)\n' EXIT; exit 7", 7, "FF0D", true, true, false, false, ""],
            ["root-early-errexit", "set -e; trap 'printf first\nfalse\nprintf wrong\n)\n' EXIT; exit 7", 1, "6669727374", false, false, false, false, ""],
            ["function-early-errexit", "set -e; x=outer; set -- caller; trap 'printf first\nfalse\nprintf wrong\n)\n' EXIT; f(){ local x=inner; exit 7; }; f callee", 1, "6669727374", false, false, false, false, ""],
            ["source-early-errexit", "set -e; x=outer; set -- caller; trap 'printf first\nfalse\nprintf wrong\n)\n' EXIT; f(){ local x=inner; source ./unit callee; }; f function", 1, "6669727374", false, false, true, false, ""],
            ["subshell-early-errexit", "set -e; (trap 'printf first\nfalse\nprintf wrong\n)\n' EXIT; exit 7); printf '[after:%s]' \"$?\"", 1, "6669727374", false, false, false, false, ""],
            ["capture-early-errexit", "set -e; value=$(trap 'printf first\nfalse\nprintf wrong\n)\n' EXIT; exit 7); printf '[after:%s:%s]' \"$?\" \"$value\"", 7, "", true, true, false, false, ""],
            ["pipeline-early-errexit", "set -e; : | { trap 'printf first\nfalse\nprintf wrong\n)\n' EXIT; exit 7; }; printf '[after:%s]' \"$?\"", 1, "6669727374", false, false, false, false, ""],
            ["function-loop-early-errexit", "set -e; trap 'printf first\nfalse\nprintf wrong\n)\n' EXIT; f(){ for i in one; do exit 7; done; }; f", 1, "6669727374", false, false, false, false, ""],
            ["function-late-syntax", "x=outer; set -- caller; trap 'printf first\n)\n' EXIT; f(){ local x=inner; exit 7; }; f callee", 7, "6669727374", true, true, false, false, ""],
            ["function-early-exit", "x=outer; set -- caller; trap 'printf first\nexit 9\n)\n' EXIT; f(){ local x=inner; exit 7; }; f callee", 9, "6669727374", false, false, false, false, ""],
            ["source-late-syntax", "x=outer; set -- caller; trap 'printf first\n)\n' EXIT; f(){ local x=inner; source ./unit callee; }; f function", 7, "6669727374", true, true, true, false, ""],
            ["source-early-exit", "x=outer; set -- caller; trap 'printf first\nexit 9\n)\n' EXIT; f(){ local x=inner; source ./unit callee; }; f function", 9, "6669727374", false, false, true, false, ""],
            ["subshell-late-syntax", "(trap 'printf first\n)\n' EXIT; exit 7); printf '[after:%s]' \"$?\"", 0, "66697273745B61667465723A375D", true, true, false, false, ""],
            ["subshell-early-exit", "(trap 'printf first\nexit 9\n)\n' EXIT; exit 7); printf '[after:%s]' \"$?\"", 0, "66697273745B61667465723A395D", false, false, false, false, ""],
            ["capture-late-syntax", "value=$(trap 'printf first\n)\n' EXIT; exit 7); printf '[after:%s:%s]' \"$?\" \"$value\"", 0, "5B61667465723A373A66697273745D", true, true, false, false, ""],
            ["capture-early-exit", "value=$(trap 'printf first\nexit 9\n)\n' EXIT; exit 7); printf '[after:%s:%s]' \"$?\" \"$value\"", 0, "5B61667465723A393A66697273745D", false, false, false, false, ""],
            ["pipeline-late-syntax", ": | { trap 'printf first\n)\n' EXIT; exit 7; }; printf '[after:%s]' \"$?\"", 0, "66697273745B61667465723A375D", true, true, false, false, ""],
            ["pipeline-early-exit", ": | { trap 'printf first\nexit 9\n)\n' EXIT; exit 7; }; printf '[after:%s]' \"$?\"", 0, "66697273745B61667465723A395D", false, false, false, false, ""],
            ["falloff-late-syntax", "trap 'printf first\n)\n' EXIT; false", 1, "6669727374", true, true, false, false, ""],
            ["falloff-early-exit", "trap 'printf first\nexit 9\n)\n' EXIT; false", 9, "6669727374", false, false, false, false, ""],
            ["function-return", "x=outer; set -- caller; trap 'printf '\\''[%s:%s:%s]'\\'' \"$?\" \"$x\" \"$1\"\nreturn 9\n)\n' EXIT; f(){ local x=inner; exit 7; }; f callee", 9, "5B373A696E6E65723A63616C6C65655D", false, false, false, false, ""],
            ["function-default-return", "x=outer; set -- caller; trap 'printf '\\''[%s:%s:%s]'\\'' \"$?\" \"$x\" \"$1\"\nreturn\n)\n' EXIT; f(){ local x=inner; exit 7; }; f callee", 7, "5B373A696E6E65723A63616C6C65655D", false, false, false, false, ""],
            ["source-return", "x=outer; set -- caller; trap 'printf '\\''[%s:%s:%s]'\\'' \"$?\" \"$x\" \"$1\"\nreturn 9\n)\n' EXIT; f(){ local x=inner; source ./unit callee; }; f function", 9, "5B373A696E6E65723A63616C6C65655D", false, false, true, false, ""],
            ["source-default-return", "x=outer; set -- caller; trap 'printf '\\''[%s:%s:%s]'\\'' \"$?\" \"$x\" \"$1\"\nreturn\n)\n' EXIT; f(){ local x=inner; source ./unit callee; }; f function", 7, "5B373A696E6E65723A63616C6C65655D", false, false, true, false, ""],
            ["root-break", "trap 'printf first\nbreak\nprintf wrong\n)\n' EXIT; exit 7", 7, "666972737477726F6E67", true, true, false, false, ""],
            ["function-loop-break", "trap 'printf first\nbreak\nprintf wrong\n)\n' EXIT; f(){ for i in one; do exit 7; done; }; f", 7, "6669727374", true, true, false, false, ""],
            ["loop-break", "for i in one; do trap 'printf first\nbreak\nprintf wrong\n)\n' EXIT; exit 7; done", 7, "6669727374", true, true, false, false, ""],
            ["root-continue", "trap 'printf first\ncontinue\nprintf wrong\n)\n' EXIT; exit 7", 7, "666972737477726F6E67", true, true, false, false, ""],
            ["function-loop-continue", "trap 'printf first\ncontinue\nprintf wrong\n)\n' EXIT; f(){ for i in one; do exit 7; done; }; f", 7, "6669727374", true, true, false, false, ""],
            ["loop-continue", "for i in one; do trap 'printf first\ncontinue\nprintf wrong\n)\n' EXIT; exit 7; done", 7, "6669727374", true, true, false, false, ""],
            ["errexit-tested", "set -e; trap 'printf first\nfalse\nprintf wrong\n)\n' EXIT; f(){ exit 7; }; f || :", 1, "6669727374", false, false, false, false, ""],
            ["errexit-enabled-in-action", "set -e; trap 'set -e\nprintf first\nfalse\n)\n' EXIT; f(){ exit 7; }; f || :", 1, "6669727374", false, false, false, false, ""],
            ["parameter-before-handler", "trap 'printf first\n)\n' EXIT; : \"${missing?root}\"", 1, "6669727374", true, true, false, false, ""],
            ["parameter-before-handler-exit", "trap 'printf first\nexit 9\n)\n' EXIT; : \"${missing?root}\"", 9, "6669727374", false, true, false, false, ""],
            ["loop-tail-break", "for i in one; do trap 'printf first\nbreak\nprintf wrong\n)\n' EXIT; exit 7; done; printf after", 7, "6669727374", true, true, false, false, ""],
            ["loop-tail-continue", "for i in one; do trap 'printf first\ncontinue\nprintf wrong\n)\n' EXIT; exit 7; done; printf after", 7, "6669727374", true, true, false, false, ""],
            ["recovery-arithmetic-e", "set -e; trap 'printf first\nx=$((1/0))\nprintf wrong\n)\n' EXIT; exit 7", 2, "666972737477726F6E67", true, true, false, false, ""],
            ["recovery-readonly-e", "set -e; trap 'readonly x=old\nprintf first\nx=new\nprintf wrong\n)\n' EXIT; exit 7", 1, "6669727374", false, true, false, false, ""],
            ["recovery-nameref", "trap 'declare -n r\nprintf first\n: ${r:=inner}\nprintf wrong\n)\n' EXIT; exit 7", 7, "666972737477726F6E67", true, true, false, false, ""],
            ["recovery-nameref-e", "set -e; trap 'declare -n r\nprintf first\n: ${r:=inner}\nprintf wrong\n)\n' EXIT; exit 7", 2, "666972737477726F6E67", true, true, false, false, ""],
            ["root-exit-redirection", "trap 'printf first\n)\n' EXIT; exit 7 >out", 7, "", true, true, false, true, "6669727374"],
            ["root-source-exit-frame", "set -- caller; trap 'printf '\\''[%s]'\\'' \"$1\"\n)\n' EXIT; source ./unit callee", 7, "5B63616C6C65655D", true, true, true, false, ""],
            ["root-loop-numeric-exit", "for i in one; do trap 'printf first\nbreak\nprintf wrong\n)\n' EXIT; exit bad; done; printf after", 2, "6669727374", true, true, false, false, ""],
            ["captured-output-errexit", "set -e; trap 'printf \"[outer:%s]\" \"$value\"' EXIT; value=$(trap 'printf first\nfalse\nprintf wrong\n)\n' EXIT; exit 7); printf wrong", 7, "5B6F757465723A666972737477726F6E675D", true, true, false, false, ""],
            ["policy-syntax-e", "set -e; trap 'printf first\n)\n' EXIT; exit 7", 2, "6669727374", true, true, false, false, ""],
            ["policy-arithmetic-valid", "trap 'printf first\nx=$((1/0))\nprintf after\n' EXIT; exit 7", 7, "66697273746166746572", false, true, false, false, ""],
            ["policy-arithmetic-valid-e", "set -e; trap 'printf first\nx=$((1/0))\nprintf after\n' EXIT; exit 7", 7, "66697273746166746572", false, true, false, false, ""],
            ["policy-readonly-valid", "trap 'readonly x=old\nprintf first\nx=new\nprintf after\n' EXIT; exit 7", 7, "66697273746166746572", false, true, false, false, ""],
            ["policy-readonly-valid-e", "set -e; trap 'readonly x=old\nprintf first\nx=new\nprintf after\n' EXIT; exit 7", 1, "6669727374", false, true, false, false, ""],
            ["policy-parameter-e", "set -e; trap 'printf first\n: ${missing?inner}\nprintf wrong\n)\n' EXIT; exit 7", 1, "6669727374", false, true, false, false, ""],
            ["policy-tested-assignment", "trap 'readonly x=old\nprintf first\nif x=new; then printf wrong; fi\nprintf after\n)\n' EXIT; exit 7", 7, "66697273746166746572", true, true, false, false, ""],
            ["policy-tested-assignment-e", "set -e; trap 'readonly x=old\nprintf first\nif x=new; then printf wrong; fi\nprintf after\n)\n' EXIT; exit 7", 1, "6669727374", false, true, false, false, ""],
            ["policy-break-e", "set -e; trap 'printf first\nbreak\nprintf wrong\n)\n' EXIT; f(){ for i in one; do exit 7; done; }; f", 2, "6669727374", true, true, false, false, ""],
            ["policy-continue-e", "set -e; trap 'printf first\ncontinue\nprintf wrong\n)\n' EXIT; f(){ for i in one; do exit 7; done; }; f", 2, "6669727374", true, true, false, false, ""],
        };
        foreach (var prepared in new[] { false, true })
        foreach (var sample in cases)
            yield return [prepared, ..sample];
    }

    [Theory]
    [MemberData(nameof(Actions))]
    public async Task ExitActionsPreserveCommandUnitEffectsAndControl(
        bool prepared, string name, string script, int status, string outputHex,
        bool syntaxError, bool diagnostic, bool sourceFile, bool outputFile, string fileHex)
    {
        var memory = new MemoryGovernor(1024 * 1024);
        await using var host = new TestHost { MemoryBudget = memory };
        if (sourceFile) host.AddFile("/unit", "exit 7\n");
        using var owner = memory.CreateScope();
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var result = prepared
            ? await new Engine().RunAsync(new Eval(Parser.Parse(script)), host, owner, cancel.Token)
            : await BashScript.RunAsync(host, script, EvaluationOptions.Default, cancel.Token);

        Assert.Equal(status, result.ExitCode);
        Assert.Equal(Convert.FromHexString(outputHex), host.StandardOutput.Content.ToArray());
        Assert.Equal(diagnostic, !host.StandardError.Content.IsEmpty);
        Assert.Equal(syntaxError, host.StandardError.TextContent.Contains("syntax error", StringComparison.Ordinal));
        var expected = new SortedDictionary<string, (FilePathKind Kind, string ContentHex)>(StringComparer.Ordinal);
        if (sourceFile) expected.Add("unit", (FilePathKind.File, "6578697420370A"));
        if (outputFile) expected.Add("out", (FilePathKind.File, fileHex));
        Assert.Equal(expected.ToArray(), host.CaptureEntries().ToArray());
        Assert.True(host.OpenFileCount == 0, name + ": descriptors must close");
        owner.Dispose();
        Assert.Equal(0, memory.ReservedBytes);
    }
}
