using Lokad.Bash.Evaluation;
using Lokad.Bash.Files;
using Lokad.Bash.Syntax;
using Eval = Lokad.Bash.Evaluation.Evaluation;

namespace Lokad.Bash.Tests.EndToEnd;

public sealed class EvaluationIfTestsEndToEnd
{
    [Theory]
    [BothExecutionModes("f() { ! if false; then :; elif return 7; then :; fi; printf wrong; }; f; printf '<%s>' \"$?\"")]
    public async Task NegatedElifConditionReturnKeepsTheReturnStatus(bool prepared, string source)
    {
        await using var host = new TestHost();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var result = prepared
            ? await EndToEndHarness.RunWithConfiguredInputAsync(source, host)
            : await host.RunAsync(source, deadline.Token);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("<7>", host.StandardOutput.TextContent);
        Assert.True(host.StandardError.Content.IsEmpty);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RepeatedPendingElifConditionsResumeInOrder(bool chooseElif)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var lastCondition = chooseElif ? ":" : "false";
        var source = "set -e; ! if false; then printf wrong; "
            + "elif false; then printf wrong; elif printf first; false; then printf wrong; "
            + "elif false; then printf wrong; "
            + $"elif printf second; {lastCondition}; then selected=elif; printf branch; false; "
            + "else selected=else; printf branch; false; fi; after=$?";
        var state = new Eval(Parser.Parse(source));

        foreach (var expected in new[] { "first", "second", "branch" })
        {
            var write = Assert.IsType<WriteOperation>(await state.GetNextStep(deadline.Token));
            Assert.Equal(FileDescriptor.StdOut, write.FileDescriptor);
            Assert.Equal(ShellValue.FromText(expected).Bytes.ToArray(), write.Content.ToArray());
            if (expected == "branch")
                Assert.Equal(ShellValue.FromText(chooseElif ? "elif" : "else"), state.Variables["selected"]);
            else
                Assert.False(state.Variables.ContainsKey("selected"));
            Assert.False(state.Variables.ContainsKey("after"));
            Assert.False(state.Completion.IsCompleted);
            write.SetResult(DescriptorWriteResult.Open);
        }

        Assert.Null(await state.GetNextStep(deadline.Token));
        Assert.Equal(0, state.LastExitCode);
        Assert.Equal(ShellValue.FromText("0"), state.Variables["after"]);
    }

    [Theory]
    [InlineData(true, "printf condition; :", "condition")]
    [InlineData(false, "printf condition; :", "condition")]
    [InlineData(true, "printf condition; false", "condition|alternative")]
    [InlineData(false, "printf condition; false", "condition|alternative")]
    [InlineData(true, "printf condition; false", "condition|alternative", true)]
    [InlineData(false, "printf condition; false", "condition|alternative", true)]
    public async Task SelectedBodyRestoresCallerErrexitAfterSuspendingConditions(
        bool outerTested, string firstCondition, string expectedConditions, bool elseOnly = false)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        const string body = "printf body; false; printf resumed";
        var second = $"elif printf alternative; {(elseOnly ? "false" : ":")}; then {body}; ";
        var source = $"set -e; if {firstCondition}; then {body}; {second}else {body}; fi"
            + (outerTested ? " || printf wrong; printf after" : "; printf wrong");
        var state = new Eval(Parser.Parse(source));

        var writes = expectedConditions + "|body" + (outerTested ? "|resumed|after" : "");
        foreach (var expected in writes.Split('|'))
        {
            var write = Assert.IsType<WriteOperation>(await state.GetNextStep(deadline.Token));
            Assert.Equal(FileDescriptor.StdOut, write.FileDescriptor);
            Assert.Equal(ShellValue.FromText(expected).Bytes.ToArray(), write.Content.ToArray());
            Assert.False(state.Completion.IsCompleted);
            write.SetResult(DescriptorWriteResult.Open);
        }

        Assert.Null(await state.GetNextStep(deadline.Token));
        Assert.Equal(outerTested ? 0 : 1, state.LastExitCode);
    }

    [Theory]
    [InlineData("if false; then :; fi", 0)]
    [InlineData("! if false; then :; fi", 1)]
    [InlineData("if true; then false; fi", 1)]
    [InlineData("if false; then :; else false; fi", 1)]
    [InlineData("if exit 7; then :; fi", 7)]
    public async Task Evaluation_IfCommand_PreservesCompletionAndExitFlow(string script, int expectedExitCode)
    {
        var result = await EvaluationTestHelper.RunAsync(script);

        Assert.Equal(expectedExitCode, result.ExitCode);
        Assert.Equal(string.Empty, result.StdOut);
        Assert.Equal(string.Empty, result.StdErr);
    }

    [Theory]
    [BothExecutionModes("if false; then printf wrong; elif (printf reached; exit 7); then printf wrong; fi; printf '<%s>' \"$?\"", 0, "reached<0>")]
    [BothExecutionModes("if false; then printf wrong; elif exit 7; then printf wrong; fi; printf wrong", 7, "")]
    public async Task ReachedElifSettlesSubshellStatusAndPropagatesExit(bool prepared, string source, int status, string output)
    {
        await using var host = new TestHost();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var result = prepared
            ? await EndToEndHarness.RunWithConfiguredInputAsync(source, host)
            : await host.RunAsync(source, deadline.Token);

        Assert.Equal(status, result.ExitCode);
        Assert.Equal(output, host.StandardOutput.TextContent);
        Assert.True(host.StandardError.Content.IsEmpty);
    }

    [Fact]
    public async Task Evaluation_IfCommand_ExecutesThenBranch()
    {
        // This test verifies that an "if" executes the then-branch when the condition succeeds.
        // The script uses "if true; then echo yes; else echo no; fi" so a correct run must emit
        // "yes\n", produce no STDERR, and exit with code 0.
        // If the condition is mis-evaluated or branches are swapped, STDOUT would be "no\n".
        var script = @"if true; then echo yes; else echo no; fi";
        var result = await EvaluationTestHelper.RunAsync(script);

        Assert.Equal("yes\n", result.StdOut);
        Assert.Equal(string.Empty, result.StdErr);
        Assert.Equal(0, result.ExitCode);
    }

    [Fact]
    public async Task Evaluation_IfCommand_ExecutesElseBranch()
    {
        // This test verifies that an "if" executes the else-branch when the condition fails.
        // The script uses "if false; then echo yes; else echo no; fi" so a correct run must emit
        // "no\n", produce no STDERR, and exit with code 0.
        // If the else branch is skipped, STDOUT would be empty.
        var script = @"if false; then echo yes; else echo no; fi";
        var result = await EvaluationTestHelper.RunAsync(script);

        Assert.Equal("no\n", result.StdOut);
        Assert.Equal(string.Empty, result.StdErr);
        Assert.Equal(0, result.ExitCode);
    }

    [Fact]
    public async Task Evaluation_IfCommand_ExecutesElifBranch()
    {
        // This test verifies that an "elif" branch is taken when earlier conditions fail.
        // The script uses "if false; then echo a; elif true; then echo b; else echo c; fi" so a
        // correct run must emit "b\n", no STDERR, and exit 0.
        // If elif is ignored, STDOUT would be "c\n" or empty.
        var script = @"if false; then echo a; elif true; then echo b; else echo c; fi";
        var result = await EvaluationTestHelper.RunAsync(script);

        Assert.Equal("b\n", result.StdOut);
        Assert.Equal(string.Empty, result.StdErr);
        Assert.Equal(0, result.ExitCode);
    }

    [Fact]
    public async Task Evaluation_IfCommand_NegationInvertsExitStatus()
    {
        // This test verifies that "!" negates the exit status of an if-command.
        // The script uses "! if true; then :; fi" which normally succeeds; negation must flip the
        // exit code to 1 while leaving STDOUT/STDERR empty.
        // If negation is ignored, the exit code would remain 0.
        var script = @"! if true; then :; fi";
        var result = await EvaluationTestHelper.RunAsync(script);

        Assert.Equal(string.Empty, result.StdOut);
        Assert.Equal(string.Empty, result.StdErr);
        Assert.Equal(1, result.ExitCode);
    }
}
