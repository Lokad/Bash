namespace Lokad.Bash.Benchmarks;

internal static class InterpreterCases
{
    internal static IReadOnlyList<Workload> Select(WorkloadCatalogSnapshot catalog, bool parse, string prefix) =>
        catalog.Cases.Where(row => row.Variant == WorkloadVariant.WholeInvocation && row.SkipReason.Length == 0
            && (parse || row.Domain != WorkloadDomain.Syntax)
            && (prefix.Length != 0 ? row.Id.StartsWith(prefix, StringComparison.Ordinal) : DefaultCase(row, parse))).ToArray();

    private static bool DefaultCase(Workload row, bool parse)
    {
        if (parse)
            return row.Domain == WorkloadDomain.Syntax || row.Id == "arithmetic-branch-64";
        return row.Domain == WorkloadDomain.Managed || row.Family switch
        {
            "arithmetic-branch" or "prefix-small" or "function-wide" or "shift" or "array-aggregation" or "sparse-window"
                or "read" or "mapfile" or "pipeline" or "command-substitution" or "format-output" or "pattern-adverse" => true,
            "prefix-large" => false, // The fixed-command prefix-width case varies binding count independently.
            _ => row.Scale == 64
        };
    }

    internal static void AddTo(List<Workload> cases, int seed)
    {
        foreach (var n in new[] { 16, 64, 256 })
        {
            const int Records = 32;
            var input = string.Concat(Enumerable.Repeat(new string('x', n * 16) + "\n", Records));
            Add("read-record-width", n,
                "count=0; while IFS= read -r line; do ((count+=1)); done; printf '%s' \"$count\"",
                Records.ToString(), Records, "records", input: input);
            Add("mapfile-record-width", n,
                "mapfile -t lines; printf '%s:%s' \"${#lines[@]}\" \"${#lines[31]}\"",
                $"{Records}:{n * 16}", Records, "records", input: input);

            var paths = string.Concat(Enumerable.Range(0, n).Select(i =>
            {
                var name = BenchmarkFixture.DirectoryName(i);
                return $"tree/{name}/a.txt\ntree/{name}/z.txt\n";
            }));
            Add("pathname-glob", n, "printf '%s\\n' tree/*/*.txt", paths, n, "child directories",
                fixture: new(BenchmarkFixtureKind.DirectoryTree, n));

            Add("command-environment-width", n,
                $"for ((i=0;i<{n};i++)); do export \"v$i=kept\"; done; "
                + $"for ((i=0;i<{BenchmarkFixture.CommandCalls};i++)); do "
                + $"v0=$i; {BenchmarkFixture.CommandName} \"alpha beta\" tail || exit; done; printf '%s' \"$i\"",
                BenchmarkFixture.CommandCalls.ToString(), BenchmarkFixture.CommandCalls, "command launches",
                fixture: new(BenchmarkFixtureKind.CommandDispatch, n));

            const int PrefixCommands = 4096;
            Add("prefix-binding-width", n,
                $"for ((i=0;i<{n * 16};i++)); do printf -v \"v$i\" '%s' kept; done; "
                + $"for ((i=0;i<{PrefixCommands};i++)); do TEMP=value :; done; printf '%s' \"$i\"",
                PrefixCommands.ToString(), PrefixCommands, "prefix commands");

            Add("associative-update-lookup", n,
                $"declare -A values; total=0; for ((i=0;i<{n};i++)); do values[k$i]=$i; done; "
                + $"for ((i={n}-1;i>=0;i--)); do ((total+=values[k$i])); done; printf '%s' \"$total\"",
                (n * (n - 1) / 2).ToString(), n, "insert and lookup pairs");

            var comparisons = string.Join(" || ", Enumerable.Repeat("x == y", n - 1));
            Add("conditional-width", n, $"if [[ {comparisons} || x == x ]]; then printf '%s' matched; fi",
                "matched", n, "reached string predicates");

            var source = string.Concat(Enumerable.Repeat(": <<'DOC'\nfixture record\nDOC\n", n));
            Add("parse-here-document-units", n, source, "", n, "command units", WorkloadDomain.Syntax);
        }

        const int Lookups = 128;
        foreach (var depth in new[] { 2, 8, 24 })
        {
            Add("dynamic-scope-depth", depth,
                "walk() { local level=$1; if ((level)); then walk \"$((level-1))\"; else "
                + $"for ((i=0;i<{Lookups};i++)); do ((total+=wanted)); done; fi; }}\n"
                + $"caller() {{ local wanted=3; walk {depth}; }}\ntotal=0; caller; printf '%s' \"$total\"",
                (3 * Lookups).ToString(), Lookups, "caller-binding lookups");
        }

        foreach (var depth in new[] { 2, 4, 8 })
        {
            var links = string.Concat(Enumerable.Range(0, depth).Select(i => $"declare -n r{i}=r{i + 1}; "));
            Add("nameref-depth", depth, links
                + $"r{depth}=3; sum=0; for ((i=0;i<{Lookups};i++)); do ((sum+=r0)); done; printf '%s' \"$sum\"",
                (3 * Lookups).ToString(), Lookups, "nameref reads");
        }

        const int Payload = 128 * 1024;
        var payload = new string('x', Payload);
        Add("pipe-backpressure", Payload, $"echo '{payload}' | "
            + "{ IFS= read -r line; printf '%s' \"$line\"; }", payload, Payload, "payload bytes",
            fixture: new(BenchmarkFixtureKind.BackpressuredPipe, Payload));

        void Add(string family, int scale, string source, string stdout, long workUnits, string unit,
            WorkloadDomain domain = WorkloadDomain.Managed, string input = "", BenchmarkFixture? fixture = null)
        {
            cases.Add(new Workload($"{family}-{scale}", family, domain, scale, seed, workUnits, unit,
                Blob.FromText(source), Blob.FromText(input), new Dictionary<string, Blob>(),
                new ExpectedResult(0, Blob.FromText(stdout), Blob.FromText(""), new Dictionary<string, Blob>()),
                "The managed profile uses a fresh evaluation for each invocation.", "") { Fixture = fixture });
        }
    }
}
