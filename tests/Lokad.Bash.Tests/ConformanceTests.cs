using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Lokad.Bash.Files;
using Lokad.Bash.Tests.EndToEnd;

namespace Lokad.Bash.Tests;

/// <summary>Verifies shared GNU expectations and separately declared managed departures from the pinned references.</summary>
public sealed class ConformanceTests
{
    public static IEnumerable<object[]> Cases()
    {
        using var resource = typeof(ConformanceTests).Assembly.GetManifestResourceStream(
            "Lokad.Bash.Tests.Conformance.cases.json") ?? throw new InvalidOperationException("Missing conformance catalog.");
        using var catalog = JsonDocument.Parse(resource);
        if (catalog.RootElement.GetProperty("schemaVersion").GetInt32() != 1)
            throw new InvalidOperationException("Unsupported conformance catalog schema.");
        var samples = catalog.RootElement.GetProperty("cases");
        ValidateScheduling(catalog.RootElement.GetProperty("references"), samples);
        foreach (var sample in samples.EnumerateArray())
        {
            var expectation = sample.GetProperty("classification").ValueEquals("deviation"u8)
                ? sample.GetProperty("managedExpectation") : sample;
            var script = Text("script");
            if (sample.TryGetProperty("referenceStderrPrefixOffset", out var prefixOffset)
                && (prefixOffset.ValueKind != JsonValueKind.Number || !prefixOffset.TryGetInt32(out var offset)
                    || offset < 0 || offset >= Text("stderrHex").Length / 2))
                throw new InvalidOperationException($"Invalid reference stderr prefix byte offset: {Text("id")}");
            if (!StringComparer.OrdinalIgnoreCase.Equals(Text("scriptSha256"),
                    Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(script)))))
                throw new InvalidOperationException($"Script hash mismatch: {Text("id")}");
            yield return [Text("id"), script, Text("stdinHex"), expectation.GetProperty("exitCode").GetInt32(),
                ExpectedText("stdoutHex"), ExpectedText("stderrHex"),
                sample.GetProperty("files").GetRawText(), expectation.GetProperty("fileEffects").GetRawText(),
                expectation.TryGetProperty("finalEntries", out var entries) ? entries.GetRawText() : "null"];

            string Text(string property) => sample.GetProperty(property).GetString()
                ?? throw new InvalidOperationException($"Missing {property} in conformance case.");
            string ExpectedText(string property) => expectation.GetProperty(property).GetString()
                ?? throw new InvalidOperationException($"Missing managed {property} in conformance case.");
        }
    }

    private static void ValidateScheduling(JsonElement references, JsonElement samples)
    {
        var referenceIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var reference in references.EnumerateArray())
        {
            if (reference.GetProperty("id").GetString() is not { Length: > 0 } id || !referenceIds.Add(id))
                throw new InvalidOperationException("Missing or duplicate conformance reference identifier.");
        }

        var caseIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var sample in samples.EnumerateArray())
        {
            if (sample.GetProperty("id").GetString() is not { } id
                || !Regex.IsMatch(id, @"\A[a-z0-9][a-z0-9-]+\z") || !caseIds.Add(id))
                throw new InvalidOperationException("Invalid or duplicate conformance case identifier.");
            var classification = sample.TryGetProperty("classification", out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString() : null;
            if (classification is not ("supported" or "deviation"))
                throw new InvalidOperationException($"Invalid conformance classification: {id}");
            if (classification == "deviation")
            {
                if (!sample.TryGetProperty("reason", out var reason)
                    || reason.ValueKind != JsonValueKind.String || string.IsNullOrEmpty(reason.GetString()))
                    throw new InvalidOperationException($"Every deviation needs an explicit reason: {id}");
                if (!sample.TryGetProperty("managedExpectation", out var expectation) || expectation.ValueKind != JsonValueKind.Object)
                    throw new InvalidOperationException($"Every deviation needs a managed expectation object: {id}");
            }
            if (!sample.TryGetProperty("referenceIds", out var selected) || selected.ValueKind == JsonValueKind.Null)
                continue;
            if (selected.ValueKind != JsonValueKind.Array)
                throw new InvalidOperationException($"Expected an array of conformance reference selectors: {id}");
            var selectedIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var reference in selected.EnumerateArray())
            {
                if (reference.ValueKind != JsonValueKind.String || reference.GetString() is not { } selector
                    || !referenceIds.Contains(selector))
                    throw new InvalidOperationException($"Unknown conformance reference selector: {id}");
                selectedIds.Add(selector);
            }
            if (selectedIds.Count != 0 && selectedIds.Count != referenceIds.Count
                && (!sample.TryGetProperty("referenceReason", out var referenceReason)
                    || referenceReason.ValueKind != JsonValueKind.String || string.IsNullOrEmpty(referenceReason.GetString())))
                throw new InvalidOperationException($"Every excluded reference needs a reason: {id}");
        }
    }

    [Theory]
    [InlineData("""[{"id":"same-id","classification":"supported"},{"id":"same-id","classification":"supported"}]""", "duplicate conformance case identifier")]
    [InlineData("""[{"id":"Upper-case","classification":"supported"}]""", "Invalid or duplicate")]
    [InlineData("""[{"id":"first-id","classification":"supported","referenceIds":["gnu-linx"]}]""", "Unknown conformance reference selector")]
    [InlineData("""[{"id":"first-id","classification":"supported","referenceIds":["GNU-LINUX"]}]""", "Unknown conformance reference selector")]
    [InlineData("""[{"id":"first-id","classification":"supported","referenceIds":"gnu-linux"}]""", "Expected an array")]
    [InlineData("""[{"id":"first-id","classification":"supported","referenceIds":["gnu-linux"]}]""", "needs a reason")]
    public void SchedulingRejectsMalformedCatalogRows(string samplesJson, string message)
    {
        using var references = JsonDocument.Parse("""[{"id":"gnu-linux"},{"id":"gnu-msys"}]""");
        using var samples = JsonDocument.Parse(samplesJson);
        var error = Assert.Throws<InvalidOperationException>(() => ValidateScheduling(references.RootElement, samples.RootElement));
        Assert.Contains(message, error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{"id":"later-id"}""", "Invalid conformance classification")]
    [InlineData("""{"id":"later-id","classification":"devation"}""", "Invalid conformance classification")]
    [InlineData("""{"id":"later-id","classification":"Deviation"}""", "Invalid conformance classification")]
    [InlineData("""{"id":"later-id","classification":"deviation","managedExpectation":{}}""", "explicit reason")]
    [InlineData("""{"id":"later-id","classification":"deviation","reason":7,"managedExpectation":{}}""", "explicit reason")]
    [InlineData("""{"id":"later-id","classification":"deviation","reason":"ordinary difference"}""", "managed expectation object")]
    [InlineData("""{"id":"later-id","classification":"deviation","reason":"ordinary difference","managedExpectation":null}""", "managed expectation object")]
    [InlineData("""{"id":"later-id","classification":"deviation","reason":"ordinary difference","managedExpectation":[{}]}""", "managed expectation object")]
    public void ClassificationPreflightChecksLaterRows(string rowJson, string message)
    {
        using var references = JsonDocument.Parse("""[{"id":"gnu-linux"},{"id":"gnu-msys"}]""");
        using var samples = JsonDocument.Parse("""[{"id":"first-id","classification":"supported"},""" + rowJson + "]");
        var error = Assert.Throws<InvalidOperationException>(() => ValidateScheduling(references.RootElement, samples.RootElement));
        Assert.Contains(message, error.Message, StringComparison.Ordinal);
        Assert.Contains("later-id", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task CasesMatchDeclaredExpectations(
        string id, string script, string stdinHex, int exitCode, string stdoutHex, string stderrHex,
        string filesJson, string effectsJson, string finalEntriesJson)
    {
        using var files = JsonDocument.Parse(filesJson);
        using var effects = JsonDocument.Parse(effectsJson);
        using var entries = JsonDocument.Parse(finalEntriesJson);
        var fixture = ReadFilePaths(files.RootElement, effects.RootElement, entries.RootElement);
        await using var host = new TestHost();
        foreach (var (path, file) in fixture.Files)
        {
            var content = Convert.FromHexString(file.GetProperty("contentHex").GetString()
                ?? throw new InvalidOperationException("Missing fixture bytes."));
            var hash = file.GetProperty("sha256").GetString();
            Assert.Equal(hash, Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant());
            host.AddFile("/" + path, content);
        }
        host.SetStandardInputBytes(Convert.FromHexString(stdinHex));
        var timeout = TimeSpan.FromSeconds(10);
        using var deadline = new CancellationTokenSource(timeout);
        var result = await RunCaseAsync(host, id, script, timeout, deadline.Token);

        Assert.True(result.ExitCode == exitCode, $"{id}: expected exit {exitCode}, got {result.ExitCode}");
        Assert.Equal(Convert.FromHexString(stdoutHex), host.StandardOutput.Content.ToArray());
        Assert.Equal(Convert.FromHexString(stderrHex), host.StandardError.Content.ToArray());
        AssertFileState(host, fixture);
        Assert.Equal(0, host.OpenFileCount);
        Assert.Equal(0, host.OpenPipeCount);
    }

    private static async Task<RunResult> RunCaseAsync(
        TestHost host, string id, string script, TimeSpan timeout, CancellationToken deadline)
    {
        try { return await host.RunAsync(script, deadline); }
        catch (OperationCanceledException error) when (deadline.IsCancellationRequested)
        {
            throw new TimeoutException($"{id}: managed conformance evaluation exceeded {timeout}.", error);
        }
    }

    [Fact]
    public async Task CaseDeadlineSettlesThePendingWriteBeforeHostDisposal()
    {
        const string id = "pending-write-deadline";
        var timeout = TimeSpan.Zero;
        using var deadline = new CancellationTokenSource();
        using var watchdog = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var host = new PendingDeadlineHost();
        var running = RunAndDisposeAsync();
        try
        {
            await host.WriteStarted.Task.WaitAsync(watchdog.Token);
            Assert.Equal(1, host.OpenFileCount);
            deadline.CancelAfter(timeout);
            await host.WriteCanceled.Task.WaitAsync(watchdog.Token);
            Assert.False(running.IsCompleted);
            Assert.Null(host.OpenFilesAtDisposal);
        }
        finally { host.ReleaseWrite.TrySetResult(); }

        var error = await Assert.ThrowsAsync<TimeoutException>(() => running.WaitAsync(watchdog.Token));
        Assert.Equal($"{id}: managed conformance evaluation exceeded {timeout}.", error.Message);
        Assert.IsAssignableFrom<OperationCanceledException>(error.InnerException);
        Assert.True(host.WriteSettledBeforeDisposal);
        Assert.Equal(0, host.OpenFilesAtDisposal);

        async Task RunAndDisposeAsync()
        {
            await using (host)
                await RunCaseAsync(host, id, "printf held >output", timeout, deadline.Token);
        }
    }

    private sealed class PendingDeadlineHost : TestHost
    {
        private bool _writeSettled;
        public TaskCompletionSource WriteStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource WriteCanceled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseWrite { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool WriteSettledBeforeDisposal { get; private set; }
        public int? OpenFilesAtDisposal { get; private set; }

        public override async ValueTask<DescriptorWriteResult> WriteAsync(
            FileDescriptor descriptor, ReadOnlyMemory<byte> content, CancellationToken cancellationToken)
        {
            WriteStarted.SetResult();
            try
            {
                await ReleaseWrite.Task.WaitAsync(cancellationToken);
                return await base.WriteAsync(descriptor, content, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                WriteCanceled.SetResult();
                await ReleaseWrite.Task;
                throw;
            }
            finally { _writeSettled = true; }
        }

        public override async ValueTask DisposeAsync()
        {
            WriteSettledBeforeDisposal = _writeSettled;
            OpenFilesAtDisposal = OpenFileCount;
            await base.DisposeAsync();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FileOracleRejectsUnlistedFilesAndDirectories(bool directory)
    {
        await using var host = new TestHost();
        host.AddFile("/out", "expected");
        if (directory) host.AddDirectory("/unexpected");
        else host.AddFile("/3-", "unintended");
        using var files = JsonDocument.Parse("[]");
        using var effects = JsonDocument.Parse("[{\"path\":\"out\",\"contentHex\":\"6578706563746564\"}]");
        using var entries = JsonDocument.Parse("null");

        Assert.ThrowsAny<Xunit.Sdk.XunitException>(() =>
            AssertFileState(host, files.RootElement, effects.RootElement, entries.RootElement));
    }

    [Theory]
    [InlineData("directory")]
    [InlineData("file")]
    [InlineData("FILE")]
    [InlineData("empty")]
    public async Task ExplicitFinalEntriesDescribeRemovalAndCheckEntryKinds(string kind)
    {
        await using var host = new TestHost();
        if (kind != "empty") host.AddDirectory("/kept");
        using var files = JsonDocument.Parse("[{\"path\":\"removed\",\"contentHex\":\"00\"}]");
        using var effects = JsonDocument.Parse("[]");
        using var entries = JsonDocument.Parse(kind == "empty" ? "[]"
            : "[{\"path\":\"kept\",\"kind\":\"" + kind + "\",\"contentHex\":\"\"}]");

        if (kind is "directory" or "empty")
            AssertFileState(host, files.RootElement, effects.RootElement, entries.RootElement);
        else if (kind == "FILE")
            Assert.Throws<InvalidOperationException>(() => AssertFileState(host, files.RootElement, effects.RootElement, entries.RootElement));
        else
            Assert.ThrowsAny<Xunit.Sdk.XunitException>(() =>
                AssertFileState(host, files.RootElement, effects.RootElement, entries.RootElement));
    }

    [Fact]
    public async Task FileOracleChecksUntouchedFixtureBytesAndImplicitParentDirectories()
    {
        await using var host = new TestHost();
        host.AddFile("/nested/deep/in", new byte[] { 0xff, 0x00 });
        host.AddFile("/out", "new");
        using var files = JsonDocument.Parse("[{\"path\":\"nested/deep/in\",\"contentHex\":\"ff00\"},{\"path\":\"out\",\"contentHex\":\"6f6c64\"}]");
        using var effects = JsonDocument.Parse("[{\"path\":\"out\",\"contentHex\":\"6e6577\"}]");
        using var entries = JsonDocument.Parse("null");
        AssertFileState(host, files.RootElement, effects.RootElement, entries.RootElement);

        host.AddFile("/nested/deep/in", new byte[] { 0xff });
        Assert.ThrowsAny<Xunit.Sdk.XunitException>(() =>
            AssertFileState(host, files.RootElement, effects.RootElement, entries.RootElement));
    }

    [Fact]
    public async Task FileOracleChecksEffectsIndependentlyOfAnExplicitFinalTree()
    {
        await using var host = new TestHost();
        host.AddFile("/out", new byte[] { 0xff, 0x00 });
        using var files = JsonDocument.Parse("[]");
        using var effects = JsonDocument.Parse("[{\"path\":\"out\",\"contentHex\":\"ff01\"}]");
        using var entries = JsonDocument.Parse("[{\"path\":\"out\",\"kind\":\"file\",\"contentHex\":\"ff00\"}]");
        Assert.ThrowsAny<Xunit.Sdk.XunitException>(() =>
            AssertFileState(host, files.RootElement, effects.RootElement, entries.RootElement));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FileOracleRejectsDuplicatePathsWithinEachOverlayLayer(bool duplicateFixturePath)
    {
        await using var host = new TestHost();
        host.AddFile("/out", new byte[] { 0xff });
        const string single = """[{"path":"out","contentHex":"ff"}]""";
        const string twice = """[{"path":"out","contentHex":"ff"},{"path":"out","contentHex":"FF"}]""";
        using var files = JsonDocument.Parse(duplicateFixturePath ? twice : single);
        using var effects = JsonDocument.Parse(duplicateFixturePath ? single : twice);
        using var entries = JsonDocument.Parse("null");
        Assert.Throws<InvalidOperationException>(() =>
            AssertFileState(host, files.RootElement, effects.RootElement, entries.RootElement));
    }

    [Theory]
    [InlineData("", true)]
    [InlineData("/rooted", true)]
    [InlineData("nested//input", true)]
    [InlineData("nested/./input", true)]
    [InlineData("nested/../input", true)]
    [InlineData("nested\\input", true)]
    [InlineData("C:input", true)]
    [InlineData("nested/input:part", true)]
    [InlineData("nested/input/", true)]
    [InlineData("nested/\0input", true)]
    [InlineData("nested/./input", false)]
    public async Task FixturePathsAreValidatedBeforeMaterializingEarlierInputs(string badPath, bool explicitTree)
    {
        // A bad earlier digest distinguishes whole-row path validation from validation in the materialization loop.
        var files = "[{\"path\":\"first\",\"contentHex\":\"ff\",\"sha256\":\"wrong\"},"
            + "{\"path\":" + JsonSerializer.Serialize(badPath) + ",\"contentHex\":\"00\"}]";
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            CasesMatchDeclaredExpectations("malformed-fixture", ":", "", 0, "", "", files, "[]", explicitTree ? "[]" : "null"));
        Assert.Equal($"Invalid conformance fixture path: {badPath}", error.Message);
    }

    [Theory]
    [InlineData("effect")]
    [InlineData("final entry")]
    public async Task ExpectedPathsAreValidatedBeforeMaterializingInputs(string layer)
    {
        const string files = """[{"path":"input","contentHex":"ff","sha256":"wrong"}]""";
        const string invalidPath = """[{"path":"nested/./input","kind":"file","contentHex":"00"}]""";
        var effects = layer == "effect" ? invalidPath : "[]";
        var entries = layer == "final entry" ? invalidPath : "[]";
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            CasesMatchDeclaredExpectations("malformed-expected-path", ":", "", 0, "", "", files, effects, entries));
        Assert.Equal($"Invalid conformance {layer} path: nested/./input", error.Message);
    }

    [Theory]
    [InlineData("fixture")]
    [InlineData("effect")]
    [InlineData("final entry")]
    public async Task PathDuplicatesAreClassifiedByTheirOwnLayer(string layer)
    {
        const string once = """[{"path":"input","kind":"file","contentHex":"ff","sha256":"wrong"}]""";
        const string twice = """[{"path":"input","kind":"file","contentHex":"ff"},{"path":"input","kind":"file","contentHex":"FF"}]""";
        var files = layer == "fixture" ? twice : once;
        var effects = layer == "effect" ? twice : once;
        var entries = layer == "final entry" ? twice : "[]";
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            CasesMatchDeclaredExpectations("duplicate-paths", ":", "", 0, "", "", files, effects, entries));
        Assert.Equal($"Repeated conformance {layer} path: input", error.Message);
    }

    private static void AssertFileState(TestHost host, JsonElement files, JsonElement effects, JsonElement finalEntries) =>
        AssertFileState(host, ReadFilePaths(files, effects, finalEntries));

    private static void AssertFileState(TestHost host, CaseFilePaths fixture)
    {
        var observed = host.CaptureEntries();
        var expected = new SortedDictionary<string, (FilePathKind Kind, string ContentHex)>(StringComparer.Ordinal);
        if (fixture.FinalEntries is { } finalEntries)
        {
            foreach (var (path, entry) in finalEntries)
            {
                var kind = entry.GetProperty("kind").GetString() switch
                {
                    "file" => FilePathKind.File,
                    "directory" => FilePathKind.Directory,
                    _ => throw new InvalidOperationException("Unsupported expected entry kind.")
                };
                expected.Add(path, (kind, kind == FilePathKind.File ? ReadContent(entry) : string.Empty));
            }
        }
        else
        {
            foreach (var (path, file) in fixture.Files) AddFile(path, ReadContent(file));
        }
        foreach (var (path, file) in fixture.Effects)
        {
            var content = ReadContent(file);
            if (fixture.FinalEntries is null)
                AddFile(path, content);
            else
            {
                Assert.True(observed.TryGetValue(path, out var entry), $"Missing effect: {path}");
                Assert.Equal((FilePathKind.File, content), entry);
            }
        }
        Assert.Equal(expected.ToArray(), observed.ToArray());

        void AddFile(string path, string content)
        {
            expected[path] = (FilePathKind.File, content);
            for (var separator = path.LastIndexOf('/'); separator >= 0; separator = path.LastIndexOf('/', separator - 1))
                expected[path[..separator]] = (FilePathKind.Directory, string.Empty);
        }

        static string ReadContent(JsonElement entry) => Convert.ToHexString(Convert.FromHexString(
            entry.GetProperty("contentHex").GetString() ?? throw new InvalidOperationException("Missing expected bytes.")));
    }

    private static CaseFilePaths ReadFilePaths(JsonElement files, JsonElement effects, JsonElement finalEntries) =>
        new(ReadEntryPaths(files, "fixture"), ReadEntryPaths(effects, "effect"),
            finalEntries.ValueKind == JsonValueKind.Null ? null : ReadEntryPaths(finalEntries, "final entry"));

    private sealed record CaseFilePaths(
        IReadOnlyList<(string Path, JsonElement Entry)> Files,
        IReadOnlyList<(string Path, JsonElement Entry)> Effects,
        IReadOnlyList<(string Path, JsonElement Entry)>? FinalEntries);

    private static List<(string Path, JsonElement Entry)> ReadEntryPaths(JsonElement entries, string layer)
    {
        var paths = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<(string Path, JsonElement Entry)>(entries.GetArrayLength());
        foreach (var entry in entries.EnumerateArray())
        {
            if (!entry.TryGetProperty("path", out var value) || value.ValueKind != JsonValueKind.String
                || value.GetString() is not { } path)
                throw new InvalidOperationException($"Missing conformance {layer} path.");
            if (path.AsSpan().ContainsAny('\\', ':', '\0')
                || path.Split('/').Any(static part => part is "" or "." or ".."))
                throw new InvalidOperationException($"Invalid conformance {layer} path: {path}");
            if (!paths.Add(path))
                throw new InvalidOperationException($"Repeated conformance {layer} path: {path}");
            result.Add((path, entry));
        }
        return result;
    }
}
