namespace Lokad.Bash.Benchmarks;

internal static class BenchmarkCommandLine
{
    private static readonly Dictionary<string, string> Arguments = new(StringComparer.Ordinal)
    {
        ["prepare"] = "DIRECTORY",
        ["verify-managed"] = "DIRECTORY",
        ["verify-process"] = "DIRECTORY",
        ["verify-native"] = "DIRECTORY BASH_PATH [WSL_DISTRIBUTION]",
        ["verify-gates"] = "DIRECTORY [--require-process]",
        ["smoke"] = "DIRECTORY CASE_ID parse|prepared|public",
        ["plan"] = "DIRECTORY LANE [CASE_PREFIX] [NATIVE_PATH]",
        ["measure"] = "DIRECTORY LANE VM_JSON [CASE_PREFIX] [NATIVE_PATH]",
        ["measure-interpreter"] = "DIRECTORY parse|prepared [CASE_PREFIX]",
        ["hot-check"] = "DIRECTORY BASH_PATH CASE_ID [REPETITIONS]",
        ["measure-hot"] = "DIRECTORY BASH_PATH CASE_ID VM_JSON [REPETITIONS [WARMUP_BATCHES]]",
        ["verify-hot-evidence"] = "CASE_DIRECTORY [CASE_DIRECTORY ...]",
        ["memory-managed"] = "DIRECTORY CASE_ID public|prepared",
        ["memory-native"] = "DIRECTORY CASE_ID BASH_PATH GNU_TIME_PATH [WSL_DISTRIBUTION]",
        ["micro-prepare"] = "DIRECTORY",
        ["micro-verify"] = "DIRECTORY",
        ["micro-smoke"] = "DIRECTORY CASE_ID",
        ["micro-plan"] = "DIRECTORY [PREFIX]",
        ["micro-measure"] = "DIRECTORY VM_JSON [PREFIX]",
        ["build-check"] = "DIRECTORY"
    };

    public static bool HandleDiscovery(string[] args)
    {
        if (args.Length == 0)
        {
            UnknownCommand("A benchmark command is required.");
            return true;
        }

        var help = args[0] is "--help" or "-h" or "help";
        if (args.Length == 1 && help)
        {
            Console.WriteLine("Lokad.Bash benchmark commands");
            foreach (var (command, arguments) in Arguments)
                Console.WriteLine($"  {command} {arguments}");
            Console.WriteLine("Use COMMAND --help for its arguments.");
            return true;
        }
        if (args.Length == 2 && (help || args[1] is "--help" or "-h"))
        {
            var command = help ? args[1] : args[0];
            if (Arguments.TryGetValue(command, out var arguments))
                WriteUsage(Console.Out, command, arguments);
            else
                UnknownCommand($"Unknown benchmark command '{command}'.");
            return true;
        }
        if (help)
        {
            UnknownCommand("Help accepts at most one benchmark command.");
            return true;
        }
        if (Arguments.ContainsKey(args[0]))
            return false;

        UnknownCommand($"Unknown benchmark command '{args[0]}'.");
        return true;
    }

    public static void InvalidArguments(string command) =>
        InvalidArguments(command, "Invalid benchmark arguments.");

    public static void InvalidArguments(string command, string message)
    {
        if (!Arguments.TryGetValue(command, out var arguments))
        {
            UnknownCommand($"Unknown benchmark command '{command}'.");
            return;
        }
        Console.Error.WriteLine(message);
        WriteUsage(Console.Error, command, arguments);
        Environment.ExitCode = 2;
    }

    private static void UnknownCommand(string message)
    {
        Console.Error.WriteLine(message);
        Console.Error.WriteLine("Run with --help to list benchmark commands.");
        Environment.ExitCode = 2;
    }

    private static void WriteUsage(TextWriter writer, string command, string arguments)
    {
        writer.WriteLine($"Usage: {command} {arguments}");
        if (command is "plan" or "measure")
            writer.WriteLine("LANE is parse, prepared, public, managed-process or native-process.");
    }
}
