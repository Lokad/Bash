using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Lokad.Bash.Evaluation;
using Lokad.Bash.Memory;
using Lokad.Bash.Syntax;

namespace Lokad.Bash.Benchmarks;

internal static class GateChecks
{
    public static void Run(string directory, bool requireProcess)
    {
        var processPath = VerificationReport.ProcessPath(directory);
        var hasProcess = File.Exists(processPath);
        if (requireProcess && !hasProcess)
            throw new InvalidDataException("Required managed process verification report is missing: " + processPath);

        var catalogBytes = File.ReadAllBytes(Path.Combine(directory, "catalog.json"));
        var catalog = new WorkloadCatalogSnapshot(catalogBytes);
        var report = VerificationGate.Read(VerificationReport.ManagedPath(directory),
            catalog, VerificationTransport.InProcess, probeExecutable: null);
        Rejected(report with { Complete = false });
        Rejected(report with { CatalogSha256 = "changed" });
        CheckCatalogIdentity();
        CheckCatalogMembers();
        CheckDerivedCatalogFields();
        CheckAmortizedGeometry();
        CheckFixtureProfile();
        CheckCatalogSource();
        CheckBlobOwnership();
        Rejected(report with { HarnessSha256 = "changed" });
        Rejected(report with { InterpreterSha256 = "changed" });
        Rejected(report with { HostChecksPassed = false });
        Rejected(report with { RuntimeMajor = 0 });
        Rejected(report with { ProcessorCount = 0 });
        Rejected(report with { Results = report.Results.Skip(1).ToArray() });
        var duplicate = report.Results.ToArray(); duplicate[1] = duplicate[0];
        Rejected(report with { Results = duplicate });
        var skipped = report.Results.ToArray(); skipped[0] = skipped[0] with { Status = VerificationStatus.Skipped, Reason = "not qualified", Observation = null };
        Rejected(report with { Results = skipped });
        CheckOutcomes();
        CheckPrefixWorkloadsAsync(catalog.Cases).GetAwaiter().GetResult();
        CheckPatternWorkloadsAsync(catalog.Cases).GetAwaiter().GetResult();
        CheckInterpreterFixturesAsync(catalog).GetAwaiter().GetResult();
        CheckCaseSelection();
        if (hasProcess)
        {
            var process = VerificationGate.Read(processPath, catalog, VerificationTransport.ManagedProcess, probeExecutable: null);
            var rejected = false;
            try { VerificationGate.Validate(process with { Probe = null }, catalog, VerificationTransport.ManagedProcess, probeExecutable: null, expectedReference: null); }
            catch (InvalidDataException) { rejected = true; }
            if (!rejected) throw new InvalidOperationException("Unidentified probe was accepted.");
            CheckProcessObservations(process);
            CheckNativeEvidenceSelection(process);
        }
        CheckProbeResult();
        CheckNativeResource();
        CheckResourcePreflight();
        CheckExclusiveEvidence();
        CheckHotWindow(directory, catalog, report);
        try { new MeasurementContext(directory, directory, MeasurementLane.Public, [], null, null, null).Validate(timing: true, snapshot: null); }
        catch (InvalidDataException error) when (error.Message.Contains("quiet dedicated VM", StringComparison.Ordinal))
        {
            Console.WriteLine("Passed managed, probe result, hot setup, native resource and hot archive gate controls.");
            Console.WriteLine(hasProcess
                ? "Passed managed process observation and native reference selection controls."
                : "Skipped managed process observation and native reference selection controls. The process report was absent.");
            return;
        }
        throw new InvalidOperationException("Timing without a quiet VM declaration was accepted.");

        static void CheckNativeResource()
        {
            if (NativeMemory.Parse("32\n1\n"u8, 1) != new NativeResource(32, 32768, 1))
                throw new InvalidOperationException("Native resource units or status changed.");
            foreach (var raw in new[] { "", "0\n0\n", "-1\n0\n", "32\n1\n", "32\n0\nextra", "9223372036854775807\n0\n" })
            {
                try { NativeMemory.Parse(Encoding.ASCII.GetBytes(raw), 0); }
                catch (InvalidDataException) { continue; }
                throw new InvalidOperationException("Invalid native resource result was accepted.");
            }
        }

        void CheckResourcePreflight()
        {
            var workload = catalog.Cases.First(row => row.SkipReason.Length == 0 && row.NativeExclusion("gnu-linux").Length == 0);
            var root = Path.Combine(directory, "gate-checks", Guid.NewGuid().ToString("N"));
            Check("managed", input => ManagedMemory.RunAsync(["memory-managed", input, workload.Id, "public"]),
                input => VerificationReport.ManagedPath(input), "StageManagedReport");
            Check("native", input => NativeMemory.RunAsync(["memory-native", input, workload.Id, "unused", "unused", "unused"]),
                input => VerificationReport.NativePath(input, "gnu-linux"), "StageNativeReport");

            void Check(string lane, Func<string, Task> run, Func<string, string> expectedReport, string expectedPhase)
            {
                var input = Path.Combine(root, lane);
                EvidenceFiles.CreateDirectory(input);
                EvidenceFiles.WriteBytes(Path.Combine(input, "catalog.json"), catalogBytes);
                string? diagnostic = null;
                try { run(input).GetAwaiter().GetResult(); }
                catch (FileNotFoundException error) when (error.FileName == expectedReport(input)) { diagnostic = error.Message; }
                if (diagnostic == null) throw new InvalidOperationException("Resource collection accepted missing correctness evidence.");

                var packet = Directory.GetDirectories(Path.Combine(input, "memory")).Single();
                using var document = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(packet, "result.json")));
                var receipt = document.RootElement;
                var failure = receipt.GetProperty("failure");
                var phase = failure.ValueKind == JsonValueKind.Object
                    ? failure.GetProperty("phase") : receipt.GetProperty("failurePhase");
                var reason = failure.ValueKind == JsonValueKind.Object ? failure.GetProperty("diagnostic") : failure;
                if (receipt.GetProperty("complete").GetBoolean() || receipt.GetProperty("id").GetString() != workload.Id
                    || receipt.GetProperty("catalogSha256").GetString() != catalog.Sha256 || phase.GetString() != expectedPhase
                    || reason.GetString() != diagnostic || receipt.GetProperty("output").ValueKind != JsonValueKind.Null
                    || Directory.Exists(Path.Combine(packet, "child")))
                    throw new InvalidOperationException("Resource preflight receipt lost its workload, phase or original failure.");
            }
        }

        static void CheckBlobOwnership()
        {
            byte[] incoming = [0x03, 0xff, 0x0d, 0x04];
            var input = incoming.AsMemory(1, 2);
            var authored = Blob.FromBytes(input.Span);
            var imported = new Blob(input, authored.Sha256);
            incoming[1] = 0x01;
            authored.Validate();
            imported.Validate();
            var encoded = JsonSerializer.SerializeToElement(imported, WorkloadCatalog.Json);
            var replayed = encoded.Deserialize<Blob>(WorkloadCatalog.Json)
                ?? throw new InvalidDataException("Missing round-trip blob.");
            replayed.Validate();
            if (encoded.GetProperty("bytes").GetString() != "/w0=" ||
                !replayed.Bytes.Span.SequenceEqual(authored.Bytes.Span))
                throw new InvalidOperationException("Blob ownership or base64 serialization changed its bytes.");
        }

        void CheckCatalogIdentity()
        {
            // This preserves the decoded workloads while changing the catalog's exact byte identity.
            var changedBytes = new byte[catalogBytes.Length + 1];
            catalogBytes.CopyTo(changedBytes, 0);
            changedBytes[^1] = (byte)'\n';
            var changed = new WorkloadCatalogSnapshot(changedBytes);
            try { VerificationGate.Validate(report, changed, VerificationTransport.InProcess, probeExecutable: null, expectedReference: null); }
            catch (InvalidDataException error) when (error.Message == "Catalog changed after verification.") { return; }
            throw new InvalidOperationException("A changed catalog was accepted against an earlier verification report.");
        }

        void CheckCatalogMembers()
        {
            var document = JsonNode.Parse(catalogBytes) as JsonObject
                ?? throw new InvalidDataException("Missing catalog object.");
            var rows = document["cases"] as JsonArray ?? throw new InvalidDataException("Missing catalog rows.");
            var row = rows.OfType<JsonObject>().First(value => value["expected"] is JsonObject);
            rows.Clear();
            rows.Add(row);
            rows[0] = null;
            Reject("The workload catalog contains a null row.");
            rows[0] = row;

            var expected = row["expected"] as JsonObject ?? throw new InvalidDataException("Missing expected outcome.");
            var id = row["id"]?.GetValue<string>() ?? throw new InvalidDataException("Missing workload identifier.");
            RejectMember(row, "files", "missing-content", $"Workload '{id}' has a fixture with no content:");
            RejectMember(expected, "files", "missing-content", $"Workload '{id}' has a fixture with no content:");
            RejectMember(row, "referenceExclusions", "gnu-linux", "Invalid reference exclusion for workload");

            var options = document["bashOptions"] as JsonArray ?? throw new InvalidDataException("Missing catalog options.");
            options[0] = null;
            Reject("Unsupported workload schema or options.");

            void RejectMember(JsonObject owner, string collection, string member, string diagnostic)
            {
                var previous = owner[collection];
                var wasPresent = owner.ContainsKey(collection);
                var values = previous?.DeepClone() as JsonObject ?? new JsonObject();
                values[member] = null;
                owner[collection] = values;
                Reject(diagnostic);
                if (wasPresent) owner[collection] = previous;
                else owner.Remove(collection);
            }

            void Reject(string diagnostic)
            {
                var bytes = JsonSerializer.SerializeToUtf8Bytes(document, WorkloadCatalog.Json);
                Check(() => WorkloadCatalog.Read(bytes));
                Check(() => WorkloadCatalog.ReadArchive(bytes));

                void Check(Action read)
                {
                    try { read(); }
                    catch (InvalidDataException error) when (error.Message.StartsWith(diagnostic, StringComparison.Ordinal)) { return; }
                    throw new InvalidOperationException("A malformed workload catalog collection member was accepted.");
                }
            }
        }

        void CheckDerivedCatalogFields()
        {
            var document = JsonNode.Parse(catalogBytes) as JsonObject
                ?? throw new InvalidDataException("Missing catalog object.");
            var first = document["cases"]?[0] as JsonObject
                ?? throw new InvalidDataException("Missing catalog control row.");
            Reject("fixtureBytes", (first["fixtureBytes"]?.GetValue<long>() ?? 0L) + 1);
            Reject("canAmortize", !(first["canAmortize"]?.GetValue<bool>() ?? false));
            Reject("processComparisonExclusion", (first["processComparisonExclusion"]?.GetValue<string>() ?? "") + " changed");

            void Reject(string field, JsonNode replacement)
            {
                var previous = first[field];
                first[field] = replacement;
                try { WorkloadCatalog.Read(JsonSerializer.SerializeToUtf8Bytes(document, WorkloadCatalog.Json)); }
                catch (InvalidDataException error) when (error.Message.StartsWith("Derived catalog fields disagree", StringComparison.Ordinal))
                {
                    first[field] = previous;
                    return;
                }
                throw new InvalidOperationException($"A contradictory catalog {field} was accepted.");
            }
        }

        void CheckAmortizedGeometry()
        {
            var original = catalog.Cases.Single(row => row.Id == "arithmetic-branch-64");
            var amortized = catalog.Cases.Single(row => row.Id == original.Id + Workload.AmortizedSuffix);
            var fixture = new WorkloadCatalog(WorkloadCatalog.CurrentSchema, original.Seed,
                new Dictionary<string, int> { [original.Family] = amortized.Rounds },
                WorkloadCatalog.RequiredBashOptions, [original, amortized]);
            var mismatchedRounds = fixture with { Cases = [original, amortized with { Rounds = amortized.Rounds + 1 }] };
            const string rounds = "Amortized rounds disagree";
            const string units = "Amortized work units disagree";
            Reject(mismatchedRounds, rounds, replayArchive: false);
            Reject(mismatchedRounds, rounds, replayArchive: true);
            Reject(fixture with { AmortizationRounds = new Dictionary<string, int> { ["other-family"] = amortized.Rounds } },
                rounds, replayArchive: false);
            Reject(fixture with { Cases = [original, amortized with { WorkUnits = amortized.WorkUnits + 1 }] },
                units, replayArchive: false);
            Reject(fixture with { Cases = [original with { WorkUnits = long.MaxValue }, amortized] },
                units, replayArchive: false);

            var legacy = mismatchedRounds with { SchemaVersion = WorkloadCatalog.LegacySchema };
            Reject(legacy, rounds, replayArchive: false);
            var archived = WorkloadCatalogSnapshot.ReadArchive(JsonSerializer.SerializeToUtf8Bytes(legacy, WorkloadCatalog.Json));
            if (archived.Cases[1].Rounds != amortized.Rounds + 1)
                throw new InvalidOperationException("Legacy replay changed the recorded rounds.");

            static void Reject(WorkloadCatalog fixture, string diagnostic, bool replayArchive)
            {
                var bytes = JsonSerializer.SerializeToUtf8Bytes(fixture, WorkloadCatalog.Json);
                try
                {
                    if (replayArchive) WorkloadCatalogSnapshot.ReadArchive(bytes);
                    else WorkloadCatalog.Read(bytes);
                }
                catch (InvalidDataException error) when (error.Message.StartsWith(diagnostic, StringComparison.Ordinal)) { return; }
                throw new InvalidOperationException("Conflicting amortized geometry was accepted.");
            }
        }

        void CheckFixtureProfile()
        {
            var original = catalog.Cases.First(row => row.Expected != null);
            var fixture = new WorkloadCatalog(WorkloadCatalog.CurrentSchema, original.Seed,
                new Dictionary<string, int> { [original.Family] = Math.Max(2, original.Rounds) },
                WorkloadCatalog.RequiredBashOptions, [original]);
            foreach (var schema in new[] { WorkloadCatalog.CurrentSchema, WorkloadCatalog.LegacySchema })
            {
                var flat = WithFiles(schema, "input.data", "result.bytes");
                WorkloadCatalog.Read(flat);
                WorkloadCatalog.ReadArchive(flat);

                var nestedInput = WithFiles(schema, "sub/input.data", "result.bytes");
                var nestedOutput = WithFiles(schema, "input.data", "sub/result.bytes");
                Reject(nestedInput);
                Reject(nestedOutput);
                WorkloadCatalog.ReadArchive(nestedInput);
                WorkloadCatalog.ReadArchive(nestedOutput);

                foreach (var name in new[] { "", ".", "..", "/root", "sub\\input.data", "a\0b" })
                    Reject(WithFiles(schema, name, "result.bytes"));
            }

            byte[] WithFiles(int schema, string inputName, string outputName)
            {
                var input = new Dictionary<string, Blob> { [inputName] = Blob.FromText("input") };
                var output = new Dictionary<string, Blob> { [outputName] = Blob.FromText("output") };
                var row = original with { Files = input, Expected = original.RequiredExpected with { Files = output } };
                return JsonSerializer.SerializeToUtf8Bytes(fixture with { SchemaVersion = schema, Cases = [row] }, WorkloadCatalog.Json);
            }

            static void Reject(byte[] bytes)
            {
                try { WorkloadCatalog.Read(bytes); }
                catch (InvalidDataException error) when (error.Message.StartsWith("Benchmark fixtures require a flat file name", StringComparison.Ordinal)) { return; }
                throw new InvalidOperationException("A live catalog accepted a file outside the flat fixture profile.");
            }
        }

        void CheckCatalogSource()
        {
            var malformed = catalog.Cases[0] with { Script = Blob.FromBytes([(byte)':', (byte)' ', (byte)'#', 0xff, (byte)'\n']) };
            try { malformed.Validate(); }
            catch (InvalidDataException error) when (error.Message == "Workload source must be valid UTF-8.") { return; }
            throw new InvalidOperationException("Malformed benchmark source was accepted.");
        }

        void CheckOutcomes()
        {
            var rows = report.Results.ToArray();
            var index = Array.FindIndex(rows, row => row.Status == VerificationStatus.Passed);
            if (index < 0) throw new InvalidDataException("Gate controls require a verified workload.");
            var observed = ReadOutcome(rows[index]);
            var assemblies = VerificationAssemblyIdentity.Capture();

            RejectOutcome(index, "exit status", observed with { ExitCode = observed.ExitCode ^ 1 });
            RejectOutcome(index, "stdout byte count", observed with { Stdout = observed.Stdout with { Bytes = observed.Stdout.Bytes + 1 } });
            RejectOutcome(index, "stdout digest", observed with { Stdout = ChangeDigest(observed.Stdout) });
            RejectOutcome(index, "stderr byte count", observed with { Stderr = observed.Stderr with { Bytes = observed.Stderr.Bytes + 1 } });
            RejectOutcome(index, "stderr digest", observed with { Stderr = ChangeDigest(observed.Stderr) });
            // An empty pathname cannot name a fixture or file effect in a validated workload.
            var files = new Dictionary<string, ContentDigest>(observed.Files) { [""] = observed.Stdout };
            RejectOutcome(index, "file set", observed with { Files = files });

            var fileWorkload = catalog.Cases.FirstOrDefault(workload => workload.Expected is { Files.Count: > 0 });
            if (fileWorkload == null) return;
            var fileIndex = Array.FindIndex(rows, row => row.Id == fileWorkload.Id && row.Status == VerificationStatus.Passed);
            if (fileIndex < 0) throw new InvalidDataException("Gate controls require a verified file effect.");
            var fileOutcome = ReadOutcome(rows[fileIndex]);
            var path = fileWorkload.RequiredExpected.Files.Keys.First();
            var digest = fileOutcome.Files[path];
            var changedFiles = new Dictionary<string, ContentDigest>(fileOutcome.Files) { [path] = digest with { Bytes = digest.Bytes + 1 } };
            RejectOutcome(fileIndex, "file byte count", fileOutcome with { Files = changedFiles });
            changedFiles[path] = ChangeDigest(digest);
            RejectOutcome(fileIndex, "file digest", fileOutcome with { Files = changedFiles });

            void RejectOutcome(int rowIndex, string field, ObservedResult changed)
            {
                var row = rows[rowIndex];
                rows[rowIndex] = row with { Observation = changed };
                try { VerificationGate.Validate(report with { Results = rows }, catalog, VerificationTransport.InProcess,
                    probeExecutable: null, expectedReference: null, assemblies); }
                catch (InvalidDataException error) when (error.Message.StartsWith(row.Id + ": ", StringComparison.Ordinal)) { return; }
                finally { rows[rowIndex] = row; }
                throw new InvalidOperationException($"Verification accepted a changed {field}.");
            }

            static ObservedResult ReadOutcome(VerificationRow row) =>
                row.Observation as ObservedResult
                ?? throw new InvalidDataException("Missing verified outcome for gate controls.");

            static ContentDigest ChangeDigest(ContentDigest digest) =>
                digest with { Sha256 = (digest.Sha256[0] == '0' ? '1' : '0') + digest.Sha256[1..] };
        }

        void CheckProcessObservations(VerificationReport process)
        {
            var rows = process.Results.ToArray();
            var index = Array.FindIndex(rows, row => row.Status == VerificationStatus.Passed);
            if (index < 0 || rows[index].Observation is not ManagedProcessObservation { Probe: { } probe } observation)
                throw new InvalidDataException("Gate controls require a verified process outcome.");
            var row = rows[index];
            var assemblies = VerificationAssemblyIdentity.Capture();
            var probeIdentity = ProbeInvocation.Identify(ProbeInvocation.FindExecutable(), assemblies.InterpreterSha256);

            RejectProbe("runtime major", probe with { RuntimeMajor = probe.RuntimeMajor == 10 ? 11 : 10 });
            RejectProbe("runtime description", probe with { Runtime = probe.Runtime + " (other runtime)" });
            RejectProbe("architecture", probe with { Architecture = probe.Architecture == "X64" ? "Arm64" : "X64" });
            RejectProbe("execution mode", probe with { Mode = ProbeMode.Prepared });
            RejectProbe("allocation instrumentation", probe with { Allocations = new ProbeAllocations(1, 0, 0, 0) });
            RejectObservation(observation with { Probe = null }, "Verification observation is incomplete or does not match its lane.");
            RejectObservation(new NativeProcessObservation(observation.Output, probe.Files),
                "Verification observation is incomplete or does not match its lane.");

            var partial = process with
            {
                Complete = false,
                Results = [row with { Status = VerificationStatus.Failed, Reason = "synthetic partial failure",
                    Observation = observation with { Probe = null } }]
            };
            var wire = JsonSerializer.SerializeToUtf8Bytes(partial, WorkloadCatalog.Json);
            var decoded = VerificationReport.Read(wire).Results.Single();
            if (decoded is not { Status: VerificationStatus.Failed, Observation: ManagedProcessObservation { Probe: null } failed }
                || failed.Output != observation.Output)
                throw new InvalidOperationException("Partial process output did not survive the verification report round-trip.");
            RejectMalformedRow(row => row["observation"]?.AsObject().Remove("probe"));
            RejectMalformedRow(row => row.Remove("observation"));
            RejectMalformedRow(row => row.Remove("reason"));
            RejectMalformedRow(row => row["reason"] = null);

            void RejectMalformedRow(Action<JsonObject> change)
            {
                var malformed = JsonNode.Parse(wire);
                if (malformed?["results"] is not JsonArray { Count: 1 } results || results[0] is not JsonObject wireRow)
                    throw new InvalidOperationException("Missing test verification row.");
                change(wireRow);
                try { VerificationReport.Read(JsonSerializer.SerializeToUtf8Bytes(malformed, WorkloadCatalog.Json)); }
                catch (InvalidDataException error) when (error.InnerException is JsonException) { return; }
                throw new InvalidOperationException("Verification decoding accepted a malformed process row.");
            }

            void RejectProbe(string field, ProbeResult changed)
            {
                RejectObservation(observation with { Probe = changed }, "Process correctness used another runtime, execution or instrumentation lane.", field);
            }

            void RejectObservation(IVerificationObservation changed, string diagnostic, string field = "observation shape")
            {
                rows[index] = row with { Observation = changed };
                try { VerificationGate.ValidateWithFrozenProbe(process with { Results = rows }, catalog, probeIdentity, assemblies); }
                catch (InvalidDataException error) when (error.Message == diagnostic) { return; }
                finally { rows[index] = row; }
                throw new InvalidOperationException($"Verification accepted a changed probe {field}.");
            }
        }

        void CheckProbeResult()
        {
            var root = Path.Combine(directory, "gate-checks", Guid.NewGuid().ToString("N"));
            EvidenceFiles.CreateDirectory(root);
            var resultPath = Path.Combine(root, "result.json");
            var empty = new ContentDigest(0, Blob.Hash([]));
            var output = new ProcessOutput(73, empty, new ContentDigest(5, Blob.Hash("error"u8)));
            var rejected = false;
            try { ProbeInvocation.ReadResult(resultPath, output, "err"u8); }
            catch (InvalidDataException error) when (error.InnerException is FileNotFoundException
                && error.Message.Contains("status 73", StringComparison.Ordinal)
                && error.Message.Contains(output.Stderr.Sha256, StringComparison.Ordinal)
                && error.Message.EndsWith("\nerr\n[stderr preview limited to 3 bytes]", StringComparison.Ordinal))
            {
                rejected = true;
            }
            if (!rejected) throw new InvalidOperationException("Missing probe result lost its process outcome.");

            var digest = new ContentDigest(4, Blob.Hash("done"u8));
            var result = new ProbeResult(Environment.Version.Major, RuntimeInformation.FrameworkDescription,
                RuntimeInformation.ProcessArchitecture.ToString(), System.Runtime.GCSettings.IsServerGC,
                ProbeMode.Public, new Dictionary<string, ContentDigest> { ["file"] = digest },
                new HostCounts(2, 1, 0, 1, 1, 0), 512, null);
            EvidenceFiles.WriteJson(resultPath, result);
            var observed = ProbeInvocation.ReadResult(resultPath, output, default);
            if (observed.Mode != result.Mode || observed.Host != result.Host || observed.EstimatedPeakBytes != result.EstimatedPeakBytes
                || observed.Files.Count != 1 || !observed.Files.TryGetValue("file", out var file) || file != digest)
                throw new InvalidOperationException("A completed nonzero probe lost its observations.");

            var allocations = new ProbeAllocations(64, 0, 0, 0);
            CheckExecution("public", ProbeMode.Public, false, result, accepted: true);
            CheckExecution("prepared", ProbeMode.Prepared, false, result with { Mode = ProbeMode.Prepared }, accepted: true);
            CheckExecution("hot", ProbeMode.HotPrepared, false, result with { Mode = ProbeMode.HotPrepared }, accepted: true);
            CheckExecution("allocation", ProbeMode.Prepared, true,
                result with { Mode = ProbeMode.Prepared, Allocations = allocations }, accepted: true);
            CheckExecution("wrong-mode", ProbeMode.Public, false, result with { Mode = ProbeMode.Prepared }, accepted: false);
            CheckExecution("unexpected-allocation", ProbeMode.Public, false, result with { Allocations = allocations }, accepted: false);
            CheckExecution("missing-allocation", ProbeMode.Public, true, result, accepted: false);
            CheckExecution("invalid-allocation", ProbeMode.Public, true,
                result with { Allocations = allocations with { Gen2 = -1 } }, accepted: false);
            CheckManagedHotSetup();

            void CheckManagedHotSetup()
            {
                var empty = Blob.FromText("");
                var control = catalog.Cases.First(row => row.SkipReason.Length == 0) with
                {
                    Script = Blob.FromText(":"), Input = empty, Files = new Dictionary<string, Blob>(),
                    Expected = new(0, empty, empty, new Dictionary<string, Blob>())
                };
                var setupRoot = Path.Combine(root, "managed-hot-setup");
                var invocation = new ProbeInvocation(control, ProbeMode.HotPrepared, false,
                    ProbeInvocation.FindExecutable(), setupRoot, captureStderr: false);
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                var output = invocation.RunAsync(deadline.Token).GetAwaiter().GetResult();
                var expected = new WorkloadOutcome(control);
                HotComparison.VerifyManagedSetup(invocation, output, expected);

                var path = Path.Combine(setupRoot, "result.json");
                var original = File.ReadAllBytes(path);
                var observed = ProbeInvocation.ReadResult(path, output, default);
                try
                {
                    Reject(observed with { Mode = ProbeMode.Prepared }, "mode");
                    Reject(observed with { Allocations = new ProbeAllocations(64, 0, 0, 0) }, "allocation");
                }
                finally { File.WriteAllBytes(path, original); }

                void Reject(ProbeResult contradictory, string changed)
                {
                    expected.Verify(output.ExitCode, output.Stdout, output.Stderr, contradictory.Files);
                    var changedReceipt = JsonSerializer.SerializeToUtf8Bytes(contradictory, WorkloadCatalog.Json);
                    EvidenceFiles.WriteBytes(Path.Combine(setupRoot, $"conflicting-{changed}.json"), changedReceipt);
                    File.WriteAllBytes(path, changedReceipt);
                    try { HotComparison.VerifyManagedSetup(invocation, output, expected); }
                    catch (InvalidDataException error) when (error.Message == "Probe used another execution or instrumentation lane.") { return; }
                    throw new InvalidOperationException("Managed hot setup accepted contradictory " + changed + ".");
                }
            }

            void CheckExecution(string name, ProbeMode mode, bool counters, ProbeResult reply, bool accepted)
            {
                var invocationRoot = Path.Combine(root, name);
                var executable = ProbeInvocation.FindExecutable();
                var workload = catalog.Cases.First(row => row.SkipReason.Length == 0);
                var invocation = new ProbeInvocation(workload, mode, counters, executable, invocationRoot, captureStderr: false);
                EvidenceFiles.WriteJson(Path.Combine(invocationRoot, "result.json"), reply);
                ProbeResult? candidate = null;
                try { invocation.ObserveResult(output, out candidate); }
                catch (InvalidDataException error) when (!accepted && error.Message == "Probe used another execution or instrumentation lane.")
                {
                    if (candidate == null || candidate.Mode != reply.Mode || candidate.Allocations != reply.Allocations
                        || candidate.EstimatedPeakBytes != reply.EstimatedPeakBytes)
                        throw new InvalidOperationException("Rejected process evidence lost its observed outcome.");
                    return;
                }
                if (!accepted)
                    throw new InvalidOperationException($"Probe result reader accepted the {name} execution evidence.");
            }
        }

        void CheckNativeEvidenceSelection(VerificationReport process)
        {
            var ascii = catalog.Cases.Single(row => row.Id == "arithmetic-branch-16");
            var utf8 = catalog.Cases.Single(row => row.Id == "unicode-parameter-16");
            var testCatalog = WorkloadCatalog.Read(catalogBytes) with { Cases = [ascii, utf8] };
            var testBytes = JsonSerializer.SerializeToUtf8Bytes(testCatalog, WorkloadCatalog.Json);
            var snapshot = new WorkloadCatalogSnapshot(testBytes);
            var ids = testCatalog.Cases.Select(row => row.Id).ToHashSet(StringComparer.Ordinal);
            var root = Path.Combine(directory, "gate-checks", Guid.NewGuid().ToString("N"));
            var direct = NativeInvocation.ReferenceId(distribution: null);
            var alternate = direct == "gnu-msys" ? "gnu-linux" : "gnu-msys";
            var references = ReferenceCatalog.Read(CheckoutPaths.FindReferenceCatalog());
            var probe = ProbeInvocation.FindExecutable();
            var source = Path.Combine(root, "direct");
            Prepare(source);
            var directReport = NativeReport(direct, VerificationTransport.NativeDirect);
            CheckBashOptions(directReport);
            var directPath = VerificationReport.NativePath(source, direct);
            EvidenceFiles.WriteJson(directPath, directReport);
            EvidenceFiles.WriteJson(VerificationReport.NativePath(source, alternate),
                NativeReport(alternate, VerificationTransport.WslCorrectness) with { Complete = false });

            var context = new MeasurementContext(source, source, MeasurementLane.ManagedProcess, [ascii.Id], null, probe, null);
            var expectations = snapshot.Expectations;
            if (context.Validate(timing: false, snapshot).Single().Id != ascii.Id)
                throw new InvalidOperationException("The whole-process lane selected another case.");
            if (!ReferenceEquals(snapshot.Expectations, expectations))
                throw new InvalidOperationException("Qualification replaced the snapshot's expected workload outcomes.");
            var copy = Path.Combine(root, "copied");
            EvidenceFiles.CreateDirectory(copy);
            EvidenceFiles.CopyBenchmarkEvidence(source, copy, context.Lane);
            if (File.Exists(VerificationReport.NativePath(copy, alternate))
                || !File.Exists(VerificationReport.NativePath(copy, direct)))
                throw new InvalidOperationException("Whole-process staging copied the wrong native report.");

            CheckQualifiedNativePin();
            File.WriteAllBytes(directPath, JsonSerializer.SerializeToUtf8Bytes(directReport with { Complete = false }, WorkloadCatalog.Json));
            Reject(context, "Verification is partial");

            var wsl = Path.Combine(root, "wsl");
            Prepare(wsl);
            var linuxPin = references.Require("gnu-linux");
            var wslReportPath = VerificationReport.NativePath(wsl, linuxPin.Id);
            var wslReport = NativeReport(linuxPin.Id, VerificationTransport.WslCorrectness);
            CheckBashOptions(wslReport);
            EvidenceFiles.WriteJson(wslReportPath, wslReport);
            var fromWsl = context with { CatalogDirectory = wsl, CaseIds = [utf8.Id] };
            if ((fromWsl with { Lane = MeasurementLane.Prepared }).Validate(timing: false, snapshot).Single().Id != utf8.Id)
                throw new InvalidOperationException("Prepared qualification lost WSL UTF-8 evidence.");
            Reject(fromWsl, "Whole-process comparison needs direct native qualification");

            VerificationGate.Read(wslReportPath, snapshot, VerificationTransport.WslCorrectness,
                probeExecutable: null, expectedReference: linuxPin);
            RejectNativeReport(wslReportPath, VerificationTransport.NativeDirect, "Verification covers another transport.");
            var otherPin = Path.Combine(root, "other-pin.json");
            EvidenceFiles.WriteJson(otherPin, NativeReport("gnu-msys", VerificationTransport.WslCorrectness));
            RejectNativeReport(otherPin, VerificationTransport.WslCorrectness, "Native correctness evidence covers another reference pin.");

            void CheckQualifiedNativePin()
            {
                var packet = Path.Combine(root, "native-packet");
                Prepare(packet);
                var image = Path.Combine(packet, "reference-image");
                EvidenceFiles.WriteBytes(image, "synthetic native reference image"u8);
                var pin = references.Require(direct) with { Sha256 = Blob.HashFile(image) };
                var catalogPath = Path.Combine(packet, "reference-catalog.json");
                WritePin(pin);
                EvidenceFiles.WriteJson(VerificationReport.NativePath(packet, direct), directReport with { Reference = pin });
                var nativeContext = context with
                {
                    CatalogDirectory = packet, OutputDirectory = packet, Lane = MeasurementLane.NativeProcess, NativeExecutable = image
                };
                var (selected, qualified) = nativeContext.QualifyPacket(timing: false, snapshot);

                WritePin(pin with { Sha256 = references.Require(direct).Sha256 });
                if (!ReferenceEquals(selected.Single(), snapshot.Cases.Single(row => row.Id == ascii.Id))
                    || qualified?.Require(direct) != pin)
                    throw new InvalidOperationException("Native-process qualification did not retain the selected workload and pin.");
                Reject(nativeContext, "Native correctness evidence covers another reference pin.");
                WritePin(pin);
                File.AppendAllText(image, " changed");
                Reject(nativeContext, "Measured native executable differs from the pinned verified binary.");

                void WritePin(ReferencePin value) => File.WriteAllBytes(catalogPath,
                    JsonSerializer.SerializeToUtf8Bytes(new { schemaVersion = 1, references = new[] { value } }, WorkloadCatalog.Json));
            }

            void RejectNativeReport(string path, VerificationTransport transport, string diagnostic)
            {
                try { VerificationGate.Read(path, snapshot, transport, probeExecutable: null, expectedReference: linuxPin); }
                catch (InvalidDataException error) when (error.Message == diagnostic) { return; }
                throw new InvalidOperationException("Native correctness evidence accepted a mismatched pin or transport.");
            }

            void CheckBashOptions(VerificationReport native)
            {
                var legacy = native with { BashOptions = null };
                VerificationGate.ValidateArchived(legacy, snapshot, native.Transport, expectedReference: native.Reference);
                RejectOptions(legacy, "Native verification is missing the launched Bash options.");
                RejectOptions(native with { BashOptions = [] }, "Verification Bash options differ from the benchmark profile.");

                void RejectOptions(VerificationReport invalid, string diagnostic)
                {
                    try { VerificationGate.Validate(invalid, snapshot, native.Transport, probeExecutable: null, expectedReference: native.Reference); }
                    catch (InvalidDataException error) when (error.Message == diagnostic) { return; }
                    throw new InvalidOperationException("Native correctness evidence accepted missing or altered Bash options.");
                }
            }

            void Prepare(string path)
            {
                EvidenceFiles.CreateDirectory(path);
                EvidenceFiles.WriteBytes(Path.Combine(path, "catalog.json"), testBytes);
                File.Copy(CheckoutPaths.FindReferenceCatalog(), Path.Combine(path, "reference-catalog.json"));
                EvidenceFiles.WriteJson(VerificationReport.ManagedPath(path), report with
                {
                    CatalogSha256 = snapshot.Sha256, Results = report.Results.Where(row => ids.Contains(row.Id)).ToArray()
                });
                EvidenceFiles.WriteJson(VerificationReport.ProcessPath(path), process with
                {
                    CatalogSha256 = snapshot.Sha256, Results = process.Results.Where(row => ids.Contains(row.Id)).ToArray()
                });
            }

            VerificationReport NativeReport(string referenceId, VerificationTransport transport) =>
                VerificationReport.Begin(testBytes, transport) with
                {
                    Complete = true, Reference = references.Require(referenceId), BashOptions = WorkloadCatalog.RequiredBashOptions,
                    Results = testCatalog.Cases.Select(workload =>
                    {
                        var exclusion = workload.NativeExclusion(referenceId);
                        if (exclusion.Length > 0)
                            return new VerificationRow(workload.Id, VerificationLane.GnuCorrectness, VerificationStatus.Skipped, exclusion, null);
                        var expected = workload.RequiredExpected;
                        var output = new ProcessOutput(expected.ExitCode, ContentDigest.Of(expected.Stdout), ContentDigest.Of(expected.Stderr));
                        return new VerificationRow(workload.Id, VerificationLane.GnuCorrectness, VerificationStatus.Passed, "",
                            new NativeProcessObservation(output, new Dictionary<string, ContentDigest>()));
                    }).ToArray()
                };

            void Reject(MeasurementContext invalid, string diagnostic)
            {
                try { invalid.Validate(timing: false, snapshot); }
                catch (InvalidDataException error) when (error.Message.StartsWith(diagnostic, StringComparison.Ordinal)) { return; }
                throw new InvalidOperationException("Native evidence selection accepted an invalid process lane.");
            }
        }

        void CheckCaseSelection()
        {
            var workload = catalog.Cases.First(row => row.SkipReason.Length == 0);
            var first = workload with { Id = "first", Domain = WorkloadDomain.Language };
            var second = first with { Id = "second" };
            var excluded = workload with { Id = "excluded", SkipReason = "Synthetic exclusion", Expected = null };
            var processExcluded = workload with { Id = "input", Family = "input", Domain = WorkloadDomain.ByteIo };
            Workload[] cases = [first, excluded, second, processExcluded];
            var context = new MeasurementContext(directory, directory, MeasurementLane.Public, [second.Id, first.Id], null, null, null);
            if (!context.SelectedCases(cases).SequenceEqual([first, second]))
                throw new InvalidOperationException("Measurement selection lost the catalog order.");

            if ((context with { CaseIds = [processExcluded.Id] }).SelectedCases(cases).Single() != processExcluded)
                throw new InvalidOperationException("An in-process workload was excluded from public measurement.");

            RejectSelection(context with { CaseIds = [] });
            RejectSelection(context with { CaseIds = [first.Id, first.Id] });
            RejectSelection(context with { CaseIds = [first.Id, "FIRST"] });
            RejectSelection(context with { CaseIds = [excluded.Id] });
            RejectSelection(context with { CaseIds = [processExcluded.Id], Lane = MeasurementLane.ManagedProcess });
            RejectSelection(context with { CaseIds = [processExcluded.Id], Lane = MeasurementLane.NativeProcess });

            void RejectSelection(MeasurementContext invalid)
            {
                try { invalid.SelectedCases(cases); }
                catch (InvalidDataException error) when (error.Message == "Measurement selection contains missing, repeated or excluded cases.") { return; }
                throw new InvalidOperationException("Invalid measurement selection was accepted.");
            }
        }

        void CheckExclusiveEvidence()
        {
            var root = Path.Combine(directory, "gate-checks", Guid.NewGuid().ToString("N"));
            var wonDirectory = 0;
            Parallel.Invoke(CreatePacket, CreatePacket);
            if (wonDirectory != 1)
                throw new InvalidOperationException("Concurrent preparation did not reserve one packet.");

            var reportPath = Path.Combine(root, "report.json");
            using (var output = EvidenceFiles.Create(reportPath))
            {
                RejectCollision(() => EvidenceFiles.WriteBytes(reportPath, "{}"u8));
                EvidenceFiles.WriteJson(output, new { complete = true });
            }
            var original = File.ReadAllBytes(reportPath);
            RejectCollision(() => EvidenceFiles.WriteBytes(reportPath, "{}"u8));
            RejectCollision(() => EvidenceFiles.CreateDirectory(root));
            if (!original.AsSpan().SequenceEqual(File.ReadAllBytes(reportPath))
                || Directory.GetFileSystemEntries(root).Length != 1)
                throw new InvalidOperationException("A rejected producer changed the existing evidence packet.");

            void CreatePacket()
            {
                try { EvidenceFiles.CreateDirectory(root); }
                catch (IOException) { return; }
                Interlocked.Increment(ref wonDirectory);
            }

            static void RejectCollision(Action create)
            {
                try { create(); }
                catch (IOException) { return; }
                throw new InvalidOperationException("An existing evidence output was accepted.");
            }
        }

        void Rejected(VerificationReport invalid)
        {
            try { VerificationGate.Validate(invalid, catalog, VerificationTransport.InProcess, probeExecutable: null, expectedReference: null); }
            catch (InvalidDataException) { return; }
            throw new InvalidOperationException("Invalid verification evidence was accepted.");
        }
    }

    private static async Task CheckInterpreterFixturesAsync(WorkloadCatalogSnapshot catalog)
    {
        var defaults = InterpreterCases.Select(catalog, parse: false, "");
        var fixtures = defaults.Where(row => row.Fixture != null)
            .GroupBy(row => row.Fixture?.Kind).Select(group => group.First()).ToArray();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        foreach (var workload in fixtures)
        {
            if (workload.NativeExclusion("gnu-linux").Length == 0 || workload.ProcessComparisonExclusion.Length == 0)
                throw new InvalidOperationException("A synthetic fixture qualified for GNU timing.");
            var source = Parser.Parse(workload.DecodeScript());
            var expected = new WorkloadOutcome(workload);
            var invocation = new ManagedInvocation(workload, "", source, captureOutput: true);
            await invocation.RunAndDisposeAsync(async () =>
            {
                var observed = invocation.Observe(await invocation.ExecuteAsync(deadline.Token).ConfigureAwait(false));
                expected.Verify(observed);
                var host = observed.Host with { DirectoryListings = 0, CommandLaunches = 0, BlockedPipeWrites = 0 };
                try { expected.Verify(observed with { Host = host }); }
                catch (InvalidDataException error) when (error.Message.Contains("synthetic host operations", StringComparison.Ordinal))
                {
                    return observed;
                }
                throw new InvalidOperationException("Correct output qualified without the declared synthetic operation.");
            }).ConfigureAwait(false);
        }

        if (fixtures.Length != 0)
            Console.WriteLine($"Verified bounded capture and synthetic operation checks for {fixtures.Length} interpreter fixture types.");
    }

    private static async Task CheckPrefixWorkloadsAsync(IReadOnlyList<Workload> cases)
    {
        var checkedRows = 0;
        foreach (var workload in cases)
        {
            // Check every base row and the smallest authored amortized row from each family.
            if (workload.Family is not ("prefix-small" or "prefix-large") || workload.SkipReason.Length != 0
                || workload.Variant == WorkloadVariant.StartupAmortized && workload.Scale != 16)
                continue;

            var width = workload.Family == "prefix-small" ? 8 : checked(workload.Scale * 16);
            var last = "v" + (width - 1).ToString(CultureInfo.InvariantCulture);
            var outside = "v" + width.ToString(CultureInfo.InvariantCulture);
            var script = Parser.Parse(workload.DecodeScript());
            var outcome = new WorkloadOutcome(workload);
            await CheckCallerAsync(seedTemp: false).ConfigureAwait(false);
            await CheckCallerAsync(seedTemp: true).ConfigureAwait(false);
            checkedRows++;

            async Task CheckCallerAsync(bool seedTemp)
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(1));
                var memory = new MemoryGovernor(256 * 1024 * 1024);
                using var owner = memory.CreateScope();
                owner.Reserve(checked(workload.Input.Length + workload.FixtureBytes));
                await using var host = new BenchmarkHost(memory, workload.Input.Bytes,
                    workload.Files.ToDictionary(pair => pair.Key, pair => pair.Value.Bytes, StringComparer.Ordinal), null, null);
                var evaluation = new Evaluation.Evaluation(script, EvaluationDescriptorSetup.Standard, null, null,
                    EvaluationOptions.Default, owner, sourceMemory: null);
                var callerTemp = ShellValue.FromText("caller-temp");
                if (seedTemp)
                    evaluation.SetExportedVariable("TEMP", callerTemp);

                var result = await new Engine().RunAsync(evaluation, host, owner, deadline.Token).ConfigureAwait(false);
                outcome.Verify(result.ExitCode, host.Stdout, host.Stderr, host.FileDigests);
                var variables = evaluation.Variables;
                RequireKept("v0");
                RequireKept(last);
                if (variables.ContainsKey(outside))
                    throw new InvalidDataException($"{workload.Id}: binding {outside} exists beyond the retained prefix fixture.");
                var hasTemp = variables.TryGetValue("TEMP", out var temp);
                if (hasTemp != seedTemp || evaluation.ExportedVariables.Contains("TEMP") != seedTemp
                    || hasTemp && !temp.Bytes.Span.SequenceEqual(callerTemp.Bytes.Span))
                    throw new InvalidDataException($"{workload.Id}: TEMP did not {(seedTemp ? "restore the exported caller value" : "remain absent")}.");

                void RequireKept(string name)
                {
                    if (!variables.TryGetValue(name, out var value) || !value.Bytes.Span.SequenceEqual("kept"u8))
                        throw new InvalidDataException($"{workload.Id}: retained boundary binding {name} differs from 'kept'.");
                }
            }
        }

        if (checkedRows != 0)
            Console.WriteLine($"Verified retained boundary bindings and caller TEMP for {checkedRows} prefix workload rows.");
    }

    private static async Task CheckPatternWorkloadsAsync(IReadOnlyList<Workload> cases)
    {
        var checkedRows = 0;
        foreach (var workload in cases)
        {
            if (workload.Family is not ("pattern-prefix-suffix" or "pattern-adverse") || workload.SkipReason.Length != 0)
                continue;

            string observation;
            string values;
            if (workload.Family == "pattern-prefix-suffix")
            {
                var subject = CatalogBuilder.PatternRemovalSubject(workload.Scale);
                observation = "\nprintf '\\n%s\\n%s\\n' \"$left\" \"$right\"";
                values = "\n" + subject + "\n" + subject + "\n";
            }
            else
            {
                observation = "\nprintf '\\n%s\\n' \"$result\"";
                values = "\n" + CatalogBuilder.AdverseReplacementSubject(workload.Scale) + "\n";
            }

            var expected = workload.RequiredExpected;
            var qualified = workload with
            {
                Expected = expected with { Stdout = Blob.FromText(Encoding.UTF8.GetString(expected.Stdout.Bytes.Span) + values) }
            };
            var source = workload.DecodeScript() + observation;
            using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(1));
            var invocation = new ManagedInvocation(qualified, source, Parser.Parse(source));
            var observed = await invocation.RunAndDisposeAsync(() => invocation.RunAsync(deadline.Token)).ConfigureAwait(false);
            new WorkloadOutcome(qualified).Verify(observed);
            checkedRows++;
        }

        if (checkedRows != 0)
            Console.WriteLine($"Verified exact pattern results for {checkedRows} workload rows.");
    }

    private static void CheckHotWindow(string directory, WorkloadCatalogSnapshot catalog, VerificationReport verified)
    {
        var root = Path.Combine(directory, "gate-checks", Guid.NewGuid().ToString("N"));
        EvidenceFiles.CreateDirectory(root);
        try
        {
            var workload = HotComparison.SelectWorkload(catalog, "shift-16-amortized");
            var sourceCatalog = new WorkloadCatalog(WorkloadCatalog.CurrentSchema, workload.Seed,
                new Dictionary<string, int> { [workload.Family] = workload.Rounds },
                WorkloadCatalog.RequiredBashOptions, [workload]);
            var referenceCatalog = CheckoutPaths.FindReferenceCatalog();
            var references = ReferenceCatalog.Read(referenceCatalog);
            var linux = references.Require("gnu-linux");
            var msys = references.Require("gnu-msys");
            var pins = new[] { linux, msys };
            if (ReferenceCatalog.Read(JsonSerializer.SerializeToUtf8Bytes(
                    new { schemaVersion = 1, references = pins }, WorkloadCatalog.Json)).Require(linux.Id) != linux)
                throw new InvalidOperationException("Schema 1 reference catalog changed its pins.");
            RejectReference(new { schemaVersion = 999, references = pins }, "Unsupported GNU Bash reference catalog schema.");
            RejectReference(new { schemaVersion = "1", references = pins }, "Malformed GNU Bash reference catalog.");
            RejectReference(new { references = pins }, "Malformed GNU Bash reference catalog.");
            RejectReference(new { schemaVersion = 1, references = new[] { linux, msys, msys } }, "Duplicate GNU Bash reference ID");
            var probe = ProbeInvocation.FindExecutable();
            var identities = VerificationAssemblyIdentity.Capture();
            var probeIdentity = ProbeInvocation.Identify(probe, identities.InterpreterSha256);

            var source = Path.Combine(root, "current");
            Prepare(source, verified);
            var early = Path.Combine(root, "early-selection");
            EvidenceFiles.CreateDirectory(early);
            EvidenceFiles.WriteJson(Path.Combine(early, "catalog.json"), sourceCatalog);
            Reject(() => HotEvidenceWindow.Open(early, Path.Combine(early, "absent-references"), probe, "missing-case", Qualify),
                "Hot comparisons require a catalog workload with stdout only and no file effects.");
            if (Directory.Exists(Path.Combine(early, "hot")))
                throw new InvalidOperationException("An ineligible case started staging hot window evidence.");

            var opened = new System.Collections.Concurrent.ConcurrentBag<HotEvidenceWindow>();
            Parallel.Invoke(OpenWindow, OpenWindow);
            var window = opened.First();
            if (opened.Any(other => other.ManifestSha256 != window.ManifestSha256 || other.Root != window.Root)
                || Directory.GetDirectories(Path.Combine(source, "hot")).Length != 1)
                throw new InvalidOperationException("Identical cases did not share one hot evidence snapshot.");
            var frozenProcess = VerificationReport.ProcessPath(window.Root);
            Reject(() => VerificationGate.ReadWithFrozenProbe(frozenProcess, window.Catalog,
                window.ProbeIdentity with { InterpreterSha256 = "other interpreter" }, identities),
                "Probe and driver load different interpreter assemblies.");
            Reject(() => VerificationGate.ReadWithFrozenProbe(frozenProcess, window.Catalog,
                window.ProbeIdentity with { AssemblySha256 = "other probe" }, identities), "Verified process probe changed.");

            const string UnrelatedReport = "unrelated-verification.json";
            EvidenceFiles.WriteBytes(Path.Combine(source, UnrelatedReport), "synthetic"u8);
            OpenWindow();
            if (opened.Any(other => other.ManifestSha256 != window.ManifestSha256)
                || File.Exists(Path.Combine(window.Root, UnrelatedReport)))
                throw new InvalidOperationException("An unrelated report changed the hot evidence snapshot.");

            var reportPath = VerificationReport.ManagedPath(source);
            var reportBytes = File.ReadAllBytes(reportPath);
            File.AppendAllText(reportPath, "\n");
            Reject(OpenWindow, "Hot window inputs changed.");
            File.WriteAllBytes(reportPath, reportBytes);

            var frozenReport = VerificationReport.ManagedPath(window.Root);
            File.Delete(frozenReport);
            Reject(OpenWindow, "Frozen hot evidence does not match");
            File.WriteAllBytes(frozenReport, reportBytes);
            var frozenCatalogPath = Path.Combine(window.Root, "catalog.json");
            var frozenCatalogBytes = File.ReadAllBytes(frozenCatalogPath);
            File.AppendAllText(frozenCatalogPath, "\n");
            Reject(OpenWindow, "Frozen hot evidence does not match");
            File.WriteAllBytes(frozenCatalogPath, frozenCatalogBytes);

            var stale = Path.Combine(root, "stale");
            Prepare(stale, verified with { HarnessSha256 = "stale" });
            Reject(() => HotEvidenceWindow.Open(stale, referenceCatalog, probe, workload.Id, Qualify), "Verified binaries changed.");
            if (Directory.GetDirectories(Path.Combine(stale, "hot")).Length != 0)
                throw new InvalidOperationException("An unqualified window was published.");

            var nonMinimal = Path.Combine(root, "nonminimal");
            Prepare(nonMinimal, verified);
            var alternateProbeDirectory = Path.Combine(nonMinimal, "probe");
            var probeDirectory = Path.GetDirectoryName(probe) ?? throw new InvalidOperationException("Missing probe directory.");
            var appHost = Path.GetFileName(probe);
            Directory.CreateDirectory(alternateProbeDirectory);
            foreach (var asset in ProbeInvocation.AssetNames(appHost))
                File.Copy(Path.Combine(probeDirectory, asset), Path.Combine(alternateProbeDirectory, asset));
            File.WriteAllText(Path.Combine(alternateProbeDirectory, "Lokad.Bash.Probe.deps.json"),
                """{"libraries":{"BenchmarkDotNet/1.0":{}}}""");
            Reject(() => HotEvidenceWindow.Open(nonMinimal, referenceCatalog, Path.Combine(alternateProbeDirectory, appHost), workload.Id, Qualify),
                "The minimal process probe must not depend on BenchmarkDotNet.");
            if (Directory.GetDirectories(Path.Combine(nonMinimal, "hot")).Length != 0)
                throw new InvalidOperationException("A probe with extra dependencies was published.");

            // Archive checks need only the downloaded case and its sibling snapshot.
            File.Delete(reportPath);
            var ownedSource = Path.Combine(root, "owned");
            Prepare(ownedSource, verified);
            var referenceImage = Path.Combine(ownedSource, "reference-image");
            EvidenceFiles.WriteBytes(referenceImage, "synthetic pinned GNU image"u8);
            var syntheticPin = linux with { Sha256 = Blob.HashFile(referenceImage) };
            var syntheticReferences = Path.Combine(ownedSource, "synthetic-references.json");
            EvidenceFiles.WriteJson(syntheticReferences, new { schemaVersion = 1, references = new[] { syntheticPin } });
            var (ownedWindow, _, _) = HotEvidenceWindow.Open(ownedSource, syntheticReferences, probe, workload.Id, Qualify, referenceImage);
            var frozenReference = ownedWindow.NativeImage ?? throw new InvalidOperationException("Missing owned GNU image.");
            File.AppendAllText(referenceImage, " altered origin");
            if (frozenReference.Pin != syntheticPin || Blob.HashFile(frozenReference.Path) != syntheticPin.Sha256)
                throw new InvalidOperationException("The owned GNU image depended on the original file.");
            Reject(() => NativeInvocation.VerifyReferenceAsync(referenceImage, null, syntheticPin, CancellationToken.None)
                .GetAwaiter().GetResult(), "GNU Bash hash differs from the pinned reference.");
            Reject(() => HotEvidenceWindow.Open(ownedSource, syntheticReferences, probe, workload.Id, Qualify, referenceImage),
                "Hot window inputs changed.");
            CheckArchivedCases(ownedWindow, workload, syntheticPin, verified, Path.Combine(root, "archive"));

            void Prepare(string path, VerificationReport report)
            {
                Directory.CreateDirectory(path);
                var catalogPath = Path.Combine(path, "catalog.json");
                EvidenceFiles.WriteJson(catalogPath, sourceCatalog);
                var managed = report with
                {
                    CatalogSha256 = Blob.HashFile(catalogPath),
                    Results = report.Results.Where(row => row.Id == workload.Id).ToArray()
                };
                EvidenceFiles.WriteJson(VerificationReport.ManagedPath(path), managed);
                var managedPublic = managed.Results.Single(row => row.Lane == VerificationLane.ManagedPublic);
                if (managedPublic.Observation is not ObservedResult observed)
                    throw new InvalidOperationException("The live window control needs a verified managed outcome.");
                var output = new ProcessOutput(observed.ExitCode, observed.Stdout, observed.Stderr);
                var probeResult = new ProbeResult(managed.RuntimeMajor, managed.Runtime, managed.Architecture,
                    managed.ServerGC, ProbeMode.Public, observed.Files, observed.Host, observed.EstimatedPeakBytes, null);
                EvidenceFiles.WriteJson(VerificationReport.ProcessPath(path), managed with
                {
                    Transport = VerificationTransport.ManagedProcess, Probe = probeIdentity, HostChecksPassed = false,
                    Results = [managedPublic with { Lane = VerificationLane.ManagedProcess,
                        Observation = new ManagedProcessObservation(output, probeResult) }]
                });
                EvidenceFiles.WriteBytes(VerificationReport.NativePath(path, "gnu-linux"), "synthetic GNU report"u8);
            }

            string Qualify(HotEvidenceWindow evidence, Workload selected)
            {
                if (!ReferenceEquals(selected, evidence.Catalog.Cases.Single())
                    || evidence.Catalog.Sha256 != Blob.HashFile(Path.Combine(evidence.Root, "catalog.json")))
                    throw new InvalidOperationException("Early selection did not use the exact catalog bytes in the window.");
                VerificationGate.Read(VerificationReport.ManagedPath(evidence.Root), evidence.Catalog, VerificationTransport.InProcess,
                    probeExecutable: null, identities);
                VerificationGate.ReadWithFrozenProbe(VerificationReport.ProcessPath(evidence.Root), evidence.Catalog,
                    evidence.ProbeIdentity, identities);
                return selected.Id;
            }

            static void RejectReference<T>(T document, string prefix) =>
                Reject(() => ReferenceCatalog.Read(JsonSerializer.SerializeToUtf8Bytes(document, WorkloadCatalog.Json)), prefix);

            void OpenWindow()
            {
                var (snapshot, selected, qualification) = HotEvidenceWindow.Open(source, referenceCatalog, probe, workload.Id, Qualify);
                if (selected.Id != workload.Id || qualification != workload.Id)
                    throw new InvalidOperationException("Hot window selected another workload.");
                opened.Add(snapshot);
            }

            static void Reject(Action action, string prefix)
            {
                try { action(); }
                catch (InvalidDataException error) when (error.Message.StartsWith(prefix, StringComparison.Ordinal)) { return; }
                throw new InvalidOperationException("Invalid hot window evidence was accepted.");
            }
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static void CheckArchivedCases(HotEvidenceWindow window, Workload workload, ReferencePin reference,
        VerificationReport verified, string root)
    {
        const string Runtime = ".NET 11.0.0";
        const string Architecture = "X64";
        const string OS = "Linux";
        const int ProcessorCount = 4;
        const int Warmups = HotTimingReceipt.MinimumWarmups;
        const int Samples = HotTimingReceipt.SampleCount;
        const int Repetitions = 2;
        var script = HotComparison.TimedScript(workload, Warmups + Samples, Repetitions);
        var expectedOutput = HotComparison.ExpectedOutput(workload, Warmups + Samples, Repetitions);
        var current = MeasurementDispatch.IdentifySource().WithProbe(window.Probe);
        var source = current with
        {
            Commit = current.Binaries?.Harness ?? throw new InvalidOperationException("The test build lacks a source revision."),
            Dirty = false
        };
        source.RequireMatchingBuild(requireProbe: true);

        var archive = Path.Combine(root, "evidence");
        var probeDirectory = Path.Combine(archive, "probe");
        Directory.CreateDirectory(probeDirectory);
        var appHost = Path.GetFileName(window.Probe);
        var managedPath = VerificationReport.ManagedPath(archive, runtimeMajor: 11);
        var processPath = VerificationReport.ProcessPath(archive, runtimeMajor: 11);
        var nativePath = VerificationReport.NativePath(archive, reference.Id, runtimeMajor: 11);
        var archiveFiles = new List<string> { managedPath, processPath, nativePath };
        var image = Path.Combine(archive, "native", "bash");
        Directory.CreateDirectory(Path.Combine(archive, "native"));
        File.Copy((window.NativeImage ?? throw new InvalidOperationException("Missing fixture GNU image.")).Path, image);
        archiveFiles.Add(image);
        foreach (var name in new[] { "catalog.json", "reference-catalog.json" })
        {
            var destination = Path.Combine(archive, name);
            File.Copy(Path.Combine(window.Root, name), destination);
            archiveFiles.Add(destination);
        }
        foreach (var name in ProbeInvocation.AssetNames(appHost))
        {
            var destination = Path.Combine(probeDirectory, name);
            File.Copy(Path.Combine(window.Root, "probe", name), destination);
            archiveFiles.Add(destination);
        }

        var managed = verified with
        {
            CatalogSha256 = window.Catalog.Sha256, RuntimeMajor = 11, Runtime = Runtime, OS = OS,
            Architecture = Architecture, ProcessorCount = ProcessorCount, ServerGC = false,
            Results = verified.Results.Where(row => row.Id == workload.Id).ToArray()
        };
        var managedPublic = managed.Results.Single(row => row.Lane == VerificationLane.ManagedPublic);
        if (managedPublic.Observation is not ObservedResult observed)
            throw new InvalidOperationException("The archive control needs a verified managed outcome.");
        var output = new ProcessOutput(observed.ExitCode, observed.Stdout, observed.Stderr);
        var probe = new ProbeResult(11, Runtime, Architecture, false, ProbeMode.Public, observed.Files, observed.Host,
            observed.EstimatedPeakBytes, null);
        var process = managed with
        {
            Transport = VerificationTransport.ManagedProcess, Probe = window.ProbeIdentity, HostChecksPassed = false,
            Results = [managedPublic with { Lane = VerificationLane.ManagedProcess, Observation = new ManagedProcessObservation(output, probe) }]
        };
        var native = managed with
        {
            Transport = VerificationTransport.NativeDirect, Reference = reference, HostChecksPassed = false,
            Results = [managedPublic with { Lane = VerificationLane.GnuCorrectness, Observation = new NativeProcessObservation(output, observed.Files) }]
        };
        EvidenceFiles.WriteJson(managedPath, managed);
        EvidenceFiles.WriteJson(processPath, process);
        EvidenceFiles.WriteJson(nativePath, native);
        var archiveSha256 = WriteArchiveManifest(archive, archiveFiles);
        var ratioCase = Path.Combine(root, "synthetic-ratio");
        var boundCase = Path.Combine(root, "synthetic-bound");

        foreach (var bound in new[] { false, true })
        {
            var directory = bound ? boundCase : ratioCase;
            var runs = Enumerable.Range(0, HotTimingReceipt.LaunchCount).Select(index => new HotLaunch(
                CreateLane(bound ? 15 + index : 100 + index, true), CreateLane(75 + index, null))).ToArray();
            var receipt = new HotTimingReceipt(source,
                new VmDeclaration(true, "synthetic", "isolated control", "idle", "default"), reference, window.ProbeIdentity,
                window.Catalog.Sha256, archiveSha256, Runtime, OS, Architecture, ProcessorCount, false, workload.Id,
                workload.Locale, workload.WorkUnit, workload.WorkUnits * Repetitions, Repetitions, Warmups, Samples,
                script.Sha256, expectedOutput, runs) { SchemaVersion = HotTimingReceipt.TranscriptSchema };
            var summary = receipt.Summarize();
            receipt = receipt.WithSummary(summary);
            if (bound
                ? receipt.UpperBound != 50.0 / 75 || receipt.ManagedMaximum != 23
                : receipt.ManagedMedian != 104 || receipt.NativeMedian != 79 || receipt.Ratio != 104.0 / 79)
                throw new InvalidOperationException("The hot receipt summary used the wrong samples.");

            for (var index = 0; index < runs.Length; index++)
            {
                WriteLane(index, "managed", runs[index].Managed);
                WriteLane(index, "native", runs[index].Native);
            }
            var path = Path.Combine(directory, summary.FileName);
            EvidenceFiles.WriteJson(path, receipt);
            if (!HotEvidenceWindow.VerifyCase(directory))
                throw new InvalidOperationException("A current hot receipt did not replay its saved transcripts.");

            RejectChange(receipt with { Id = "missing" }, "Hot comparisons require a catalog workload");
            RejectChange(receipt with { Repetitions = Repetitions + 1 }, "Hot timing receipt does not match its catalog workload");
            RejectChange(receipt with { Samples = Samples + 1 }, "Hot timing receipt has invalid");
            RejectChange(receipt with { Reference = reference with { Version = "different GNU version" } },
                "Hot timing receipt has a different reference pin.");
            RejectChange(receipt with { Source = source with { Commit = new string('0', source.Commit.Length) } },
                "Measured binary revisions do not match");
            RejectChange(bound ? receipt with { UpperBound = 1 } : receipt with { Ratio = 1 },
                "Hot timing summary does not match");
            RejectChange(bound ? receipt with { Ratio = 1 } : receipt with { UpperBound = 1 },
                "Hot timing summary does not match");
            if (summary is HotTimingReceipt.Summary.Measured measured)
            {
                var launchRatios = (double[])measured.LaunchRatios.Clone();
                launchRatios[^1] += 1;
                RejectChange(receipt with { LaunchRatios = launchRatios }, "Hot timing summary does not match");
            }

            var wrongPath = Path.Combine(directory, bound ? HotTimingReceipt.MeasurementsFile : HotTimingReceipt.TimingBoundFile);
            File.Delete(path);
            EvidenceFiles.WriteJson(wrongPath, receipt);
            try { Reject("Hot timing summary does not match"); }
            finally { File.Delete(wrongPath); }

            var altered = runs.ToArray();
            altered[0] = runs[0] with { Managed = runs[0].Managed with { WarmupMs = Enumerable.Repeat(50d, Warmups).ToArray() } };
            RejectChange(receipt with { Runs = altered }, "A saved timing transcript disagrees");
            altered[0] = runs[0] with { Managed = runs[0].Managed with { ServerGC = false } };
            RejectChange(receipt with { Runs = altered }, "The saved managed hot probe observation disagrees");

            File.WriteAllBytes(path, JsonSerializer.SerializeToUtf8Bytes(receipt, WorkloadCatalog.Json));
            if (!bound)
            {
                var changedOutput = output with { Stdout = output.Stdout with { Bytes = output.Stdout.Bytes + 1 } };
                var changedProcess = process with
                {
                    Results = [process.Results[0] with { Observation = new ManagedProcessObservation(changedOutput, probe) }]
                };
                File.WriteAllBytes(processPath, JsonSerializer.SerializeToUtf8Bytes(changedProcess, WorkloadCatalog.Json));
                RejectChange(receipt with { WindowSha256 = WriteArchiveManifest(archive, archiveFiles) }, workload.Id + ": output/status mismatch");
                File.WriteAllText(processPath, "{ malformed report");
                RejectChange(receipt with { WindowSha256 = WriteArchiveManifest(archive, archiveFiles) }, "Invalid verification report JSON.");
                File.WriteAllBytes(processPath, JsonSerializer.SerializeToUtf8Bytes(process, WorkloadCatalog.Json));
                if (WriteArchiveManifest(archive, archiveFiles) != archiveSha256)
                    throw new InvalidOperationException("Archive report restoration changed the window manifest.");
                File.WriteAllBytes(path, JsonSerializer.SerializeToUtf8Bytes(receipt, WorkloadCatalog.Json));
                CheckVersionShapes(receipt);
                var driverPath = Path.Combine(directory, $"launch-{runs.Length}", "managed", "samples", "script.bash");
                File.AppendAllText(driverPath, "\n");
                Reject("A saved hot driver does not match");
                var rejected = false;
                try { HotEvidenceWindow.RetainCaseDriver(directory, script); }
                catch (InvalidDataException error) when (error.Message.StartsWith("A saved hot driver does not match", StringComparison.Ordinal))
                {
                    rejected = true;
                }
                if (!rejected || File.Exists(Path.Combine(directory, "script.bash"))
                    || Directory.EnumerateFiles(directory, "script.bash", SearchOption.AllDirectories).Count() != 2 * runs.Length)
                    throw new InvalidOperationException("Coalescing a corrupt driver changed the staged evidence.");
                File.WriteAllBytes(driverPath, script.Bytes.Span);
                CheckTranscriptBoundary(directory);
            }

            var compact = receipt with { SchemaVersion = HotTimingReceipt.CompactDriverSchema };
            RejectChange(compact, "A saved hot driver is missing");
            var caseDriver = Path.Combine(directory, "script.bash");
            if (!bound)
            {
                EvidenceFiles.WriteBytes(caseDriver, script.Bytes.Span);
                Reject("A case-driver receipt contains a per-launch hot driver");
                File.Delete(caseDriver);
            }
            var setupDirectory = Path.Combine(directory, "launch-1", "native", "setup");
            Directory.CreateDirectory(setupDirectory);
            var setup = Path.Combine(setupDirectory, "script.bash");
            EvidenceFiles.WriteBytes(setup, ":"u8);
            HotEvidenceWindow.RetainCaseDriver(directory, script);
            if (!HotEvidenceWindow.VerifyCase(directory) || File.ReadAllText(setup) != ":")
                throw new InvalidOperationException("A compact hot receipt failed replay or modified its setup driver.");
            RejectChange(receipt, "A saved hot driver is missing");
            File.WriteAllBytes(path, JsonSerializer.SerializeToUtf8Bytes(compact, WorkloadCatalog.Json));
            if (!bound)
            {
                File.AppendAllText(caseDriver, "\n");
                Reject("A saved hot driver does not match");
                File.WriteAllBytes(caseDriver, script.Bytes.Span);
                var transcript = Path.Combine(directory, $"launch-{runs.Length}", "native", "samples", "timing.txt");
                var transcriptBytes = File.ReadAllBytes(transcript);
                File.AppendAllText(transcript, "\n");
                Reject("The timing transcript has a missing or unexpected line");
                File.WriteAllBytes(transcript, transcriptBytes);
            }

            var attested = compact with { SchemaVersion = HotTimingReceipt.CurrentSchema };
            RejectChange(attested, "The managed probe did not observe the saved timed driver bytes.");
            string[] results = [.. Enumerable.Range(1, runs.Length).Select(index =>
                Path.Combine(directory, $"launch-{index}", "managed", "samples", "result.json"))];
            foreach (var result in results)
                WriteDigest(result, script.Sha256);
            if (!HotEvidenceWindow.VerifyCase(directory))
                throw new InvalidOperationException("A hot receipt with verified child input did not replay.");
            if (!bound)
            {
                WriteDigest(results[^1], Blob.Hash("different timed driver"u8));
                Reject("The managed probe did not observe the saved timed driver bytes.");
                WriteDigest(results[^1], script.Sha256);
                var legacyManifest = WriteArchiveManifest(archive, archiveFiles.Where(member => member != image), ownsNative: false);
                RejectChange(attested with { WindowSha256 = legacyManifest }, "Hot timing receipt requires an owned native reference image.");
                if (WriteArchiveManifest(archive, archiveFiles) != archiveSha256)
                    throw new InvalidOperationException("Restoring native evidence changed the window manifest.");
                File.WriteAllBytes(path, JsonSerializer.SerializeToUtf8Bytes(attested, WorkloadCatalog.Json));
                var imageBytes = File.ReadAllBytes(image);
                File.AppendAllText(image, " changed");
                Reject("Frozen hot evidence does not match its manifest.");
                RejectChange(attested with { WindowSha256 = WriteArchiveManifest(archive, archiveFiles) },
                    "Owned native image differs from the pinned GNU Bash reference.");
                File.WriteAllBytes(image, imageBytes);
                if (WriteArchiveManifest(archive, archiveFiles) != archiveSha256)
                    throw new InvalidOperationException("Archive image restoration changed the window manifest.");
                File.WriteAllBytes(path, JsonSerializer.SerializeToUtf8Bytes(attested, WorkloadCatalog.Json));
            }

            void RejectChange(HotTimingReceipt changed, string prefix)
            {
                File.WriteAllBytes(path, JsonSerializer.SerializeToUtf8Bytes(changed, WorkloadCatalog.Json));
                Reject(prefix);
            }

            void Reject(string prefix)
            {
                try { HotEvidenceWindow.VerifyCase(directory); }
                catch (InvalidDataException error) when (error.Message.StartsWith(prefix, StringComparison.Ordinal)) { return; }
                throw new InvalidOperationException("An invalid hot timing receipt was accepted.");
            }

            static void WriteDigest(string result, string digest)
            {
                var observation = JsonSerializer.Deserialize<ProbeResult>(File.ReadAllBytes(result), WorkloadCatalog.Json)
                    ?? throw new InvalidOperationException("Missing managed driver observation.");
                File.WriteAllBytes(result, JsonSerializer.SerializeToUtf8Bytes(observation with { SourceSha256 = digest }, WorkloadCatalog.Json));
            }

            void WriteLane(int index, string name, HotLaneRun lane)
            {
                var samples = Path.Combine(directory, $"launch-{index + 1}", name, "samples");
                Directory.CreateDirectory(samples);
                EvidenceFiles.WriteBytes(Path.Combine(samples, "script.bash"), script.Bytes.Span);
                var transcript = string.Concat(lane.WarmupMs.Concat(lane.HotMs)
                    .Select(value => FormattableString.Invariant($"lokad-hot {value / 1000:F3}\n")));
                EvidenceFiles.WriteBytes(Path.Combine(samples, "timing.txt"), System.Text.Encoding.ASCII.GetBytes(transcript));
                if (lane.ServerGC is { } serverGC)
                {
                    var probeResult = new ProbeResult(11, Runtime, Architecture, serverGC, ProbeMode.HotPrepared,
                        new Dictionary<string, ContentDigest>(), new HostCounts(0, 0, 0, 0, 0, 0), 0, null);
                    EvidenceFiles.WriteJson(Path.Combine(samples, "result.json"), probeResult);
                }
            }
        }

        CheckBatchWithMalformedCatalog();
        CheckManagedSourceIdentity();

        void CheckManagedSourceIdentity()
        {
            const string Source = "printf '%s' old";
            var input = workload with { Script = Blob.FromText(Source) };
            var good = Path.Combine(root, "probe-source-good");
            var bad = Path.Combine(root, "probe-source-bad");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var positive = new ProbeInvocation(input, ProbeMode.HotPrepared, false, window.Probe, good,
                stderrCaptureBytes: HotComparison.MaximumTranscriptBytes, attestSource: true);
            var output = positive.RunAsync(timeout.Token).GetAwaiter().GetResult();
            if (output.ExitCode != 0 || output.Stdout != ContentDigest.Of(Blob.FromText("old"))
                || positive.ObserveResult(output).SourceSha256 != input.Script.Sha256)
                throw new InvalidOperationException("The resident probe did not verify its own source bytes.");

            var negative = new ProbeInvocation(input, ProbeMode.HotPrepared, false, window.Probe, bad,
                stderrCaptureBytes: HotComparison.MaximumTranscriptBytes, attestSource: true);
            File.WriteAllText(Path.Combine(bad, "script.bash"), "printf '%s' new");
            var rejected = negative.RunAsync(timeout.Token).GetAwaiter().GetResult();
            if (rejected.ExitCode == 0 || rejected.Stdout.Bytes != 0 || File.Exists(Path.Combine(bad, "result.json"))
                || !Encoding.UTF8.GetString(negative.CapturedStderr(rejected).Span)
                    .Contains("Probe source bytes differ from the timed driver digest.", StringComparison.Ordinal))
                throw new InvalidOperationException("The resident probe accepted different source bytes of the same length.");
        }

        void CheckBatchWithMalformedCatalog()
        {
            var malformedRoot = Path.Combine(root, "malformed-window");
            var malformedArchive = Path.Combine(malformedRoot, "evidence");
            Directory.CreateDirectory(Path.Combine(malformedArchive, "probe"));
            Directory.CreateDirectory(Path.Combine(malformedArchive, "native"));
            var members = new List<string>();
            foreach (var member in archiveFiles)
            {
                var destination = Path.Combine(malformedArchive, Path.GetRelativePath(archive, member));
                File.Copy(member, destination);
                members.Add(destination);
            }
            var catalogPath = Path.Combine(malformedArchive, "catalog.json");
            var document = JsonNode.Parse(File.ReadAllBytes(catalogPath)) as JsonObject
                ?? throw new InvalidDataException("Missing archive catalog object.");
            var rows = document["cases"] as JsonArray ?? throw new InvalidDataException("Missing archive catalog rows.");
            rows[0] = null;
            var bytes = JsonSerializer.SerializeToUtf8Bytes(document, WorkloadCatalog.Json);
            File.WriteAllBytes(catalogPath, bytes);
            var malformedWindowSha256 = WriteArchiveManifest(malformedArchive, members);

            var malformedCase = Path.Combine(malformedRoot, "synthetic-ratio");
            Directory.CreateDirectory(malformedCase);
            var receiptName = HotTimingReceipt.MeasurementsFile;
            var receipt = JsonSerializer.Deserialize<HotTimingReceipt>(File.ReadAllBytes(Path.Combine(ratioCase, receiptName)), WorkloadCatalog.Json)
                ?? throw new InvalidDataException("Missing archive timing receipt.");
            EvidenceFiles.WriteJson(Path.Combine(malformedCase, receiptName), receipt with
            {
                CatalogSha256 = Blob.Hash(bytes), WindowSha256 = malformedWindowSha256
            });
            var ordered = HotEvidenceWindow.VerifyCases([ratioCase, malformedCase, boundCase]).ToArray();
            if (ordered.Length != 3 || ordered[0] != (ratioCase, true, null)
                || ordered[1] != (malformedCase, false, "The workload catalog contains a null row.")
                || ordered[2] != (boundCase, true, null))
                throw new InvalidOperationException("A malformed catalog window changed the surrounding archive replay results.");
        }

        string WriteArchiveManifest(string directory, IEnumerable<string> members, bool ownsNative = true)
        {
            var files = new Dictionary<string, ContentDigest>(StringComparer.Ordinal);
            foreach (var path in members.Order(StringComparer.Ordinal))
            {
                var name = Path.GetRelativePath(directory, path).Replace('\\', '/');
                files.Add(name, new ContentDigest(new FileInfo(path).Length, Blob.HashFile(path)));
            }
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new { schemaVersion = ownsNative ? 2 : 1, appHost, files }, WorkloadCatalog.Json);
            File.WriteAllBytes(Path.Combine(directory, "window.json"), bytes);
            return Blob.Hash(bytes);
        }

        void CheckVersionShapes(HotTimingReceipt receipt)
        {
            var directory = Path.Combine(root, "receipt-versions");
            for (var index = 0; index < receipt.Runs.Length; index++)
            {
                foreach (var lane in new[] { "native", "managed" })
                {
                    var samples = Path.Combine(directory, $"launch-{index + 1}", lane, "samples");
                    Directory.CreateDirectory(samples);
                    EvidenceFiles.WriteBytes(Path.Combine(samples, "script.bash"), script.Bytes.Span);
                }
            }
            var path = Path.Combine(directory, receipt.Summarize().FileName);
            var document = JsonSerializer.SerializeToNode(receipt, WorkloadCatalog.Json) as JsonObject
                ?? throw new InvalidOperationException("Missing receipt fixture.");
            var source = document["source"] as JsonObject ?? throw new InvalidOperationException("Missing receipt source.");
            var runs = document["runs"] as JsonArray ?? throw new InvalidOperationException("Missing receipt launches.");
            var binaries = source["binaries"]?.DeepClone() ?? throw new InvalidOperationException("Missing current build revisions.");

            document.Remove("schemaVersion");
            RejectMixedVersions();
            source.Remove("binaries");
            RejectMixedVersions();

            foreach (var run in runs)
            {
                foreach (var lane in new[] { "native", "managed" })
                {
                    var observations = run?[lane] as JsonObject ?? throw new InvalidOperationException("Missing receipt lane.");
                    observations.Remove("serverGC");
                }
            }
            Write();
            if (HotEvidenceWindow.VerifyCase(directory))
                throw new InvalidOperationException("The legacy fixture replayed a timing transcript.");

            source["binaries"] = binaries;
            RejectMixedVersions();

            void Write() => File.WriteAllBytes(path, JsonSerializer.SerializeToUtf8Bytes(document, WorkloadCatalog.Json));

            void RejectMixedVersions()
            {
                Write();
                try { HotEvidenceWindow.VerifyCase(directory); }
                catch (InvalidDataException error) when (error.Message == "Legacy hot timing receipt contains current-schema observations.") { return; }
                throw new InvalidOperationException("A legacy receipt accepted current-schema observations.");
            }
        }

        void CheckTranscriptBoundary(string directory)
        {
            var path = Path.Combine(directory, "launch-1", "managed", "samples", "timing.txt");
            var transcript = File.ReadAllText(path);
            const int limit = HotComparison.MaximumTranscriptBytes;
            var paddingOffset = "lokad-hot ".Length;
            var exact = transcript.Insert(paddingOffset, new string('0', limit - transcript.Length));
            var over = exact.Insert(paddingOffset, "0");

            File.WriteAllText(path, exact);
            if (!HotEvidenceWindow.VerifyCase(directory))
                throw new InvalidOperationException("The archive did not replay a transcript at its byte limit.");
            File.WriteAllText(path, over);
            try
            {
                HotEvidenceWindow.VerifyCase(directory);
                throw new InvalidOperationException("Archive replay accepted a transcript above its byte limit.");
            }
            catch (InvalidDataException error) when (error.Message == "A saved timing transcript exceeds its bound.") { }
            finally { File.WriteAllText(path, transcript); }
            CheckCapture(exact, "capture-exact");
            CheckCapture(over, "capture-over");

            void CheckCapture(string text, string name)
            {
                var input = workload with { Script = Blob.FromText("printf '%s' '" + text + "' >&2\n") };
                var probe = new ProbeInvocation(input, ProbeMode.HotPrepared, false, window.Probe,
                    Path.Combine(directory, name), stderrCaptureBytes: limit);
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                var output = probe.RunAsync(deadline.Token).GetAwaiter().GetResult();
                var bytes = System.Text.Encoding.ASCII.GetBytes(text);
                if (output.ExitCode != 0 || output.Stderr != new ContentDigest(bytes.Length, Blob.Hash(bytes)))
                    throw new InvalidOperationException("The transcript fixture emitted different bytes.");
                if (bytes.Length == limit)
                {
                    if (!probe.CapturedStderr(output).Span.SequenceEqual(bytes))
                        throw new InvalidOperationException("Capture truncated a transcript at its byte limit.");
                    return;
                }
                try { probe.CapturedStderr(output); }
                catch (InvalidDataException error) when (error.Message == "The complete child stderr was not captured.") { return; }
                throw new InvalidOperationException("Capture published a complete transcript above its byte limit.");
            }
        }

        static HotLaneRun CreateLane(int first, bool? serverGC) =>
            new(20, Enumerable.Repeat(25d, Warmups).ToArray(),
                Enumerable.Range(first, Samples).Select(value => (double)value).ToArray()) { ServerGC = serverGC };
    }

}
