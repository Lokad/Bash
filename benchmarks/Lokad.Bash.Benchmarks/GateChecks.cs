using System.Runtime.InteropServices;
using System.Text.Json;

namespace Lokad.Bash.Benchmarks;

internal static class GateChecks
{
    public static void Run(string directory)
    {
        var catalogBytes = File.ReadAllBytes(Path.Combine(directory, "catalog.json"));
        var catalog = new WorkloadCatalogSnapshot(catalogBytes);
        var report = VerificationGate.Read(Path.Combine(directory, $"managed-net{Environment.Version.Major}-verification.json"),
            catalog, VerificationTransport.InProcess, probeExecutable: null);
        Rejected(report with { Complete = false });
        Rejected(report with { CatalogSha256 = "changed" });
        CheckCatalogIdentity();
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
        CheckCaseSelection();
        var processPath = Path.Combine(directory, $"process-net{Environment.Version.Major}-verification.json");
        if (File.Exists(processPath))
        {
            var process = VerificationGate.Read(processPath, catalog, VerificationTransport.ManagedProcess, probeExecutable: null);
            var rejected = false;
            try { VerificationGate.Validate(process with { Probe = null }, catalog, VerificationTransport.ManagedProcess, probeExecutable: null, referenceCatalog: null); }
            catch (InvalidDataException) { rejected = true; }
            if (!rejected) throw new InvalidOperationException("Unidentified probe was accepted.");
            CheckProcessObservations(process);
        }
        CheckProbeResult();
        CheckExclusiveEvidence();
        try { new MeasurementContext(directory, directory, MeasurementLane.Public, [], null, null, null).Validate(timing: true, snapshot: null); }
        catch (InvalidDataException error) when (error.Message.Contains("quiet dedicated VM", StringComparison.Ordinal))
        {
            Console.WriteLine("Verification gates reject stale, partial or duplicate evidence, mismatched outcomes and timing without a quiet VM declaration.");
            return;
        }
        throw new InvalidOperationException("Timing without a quiet VM declaration was accepted.");

        void CheckCatalogIdentity()
        {
            // This preserves the decoded workloads while changing the catalog's exact byte identity.
            var changedBytes = new byte[catalogBytes.Length + 1];
            catalogBytes.CopyTo(changedBytes, 0);
            changedBytes[^1] = (byte)'\n';
            var changed = new WorkloadCatalogSnapshot(changedBytes);
            try { VerificationGate.Validate(report, changed, VerificationTransport.InProcess, probeExecutable: null, referenceCatalog: null); }
            catch (InvalidDataException error) when (error.Message == "Catalog changed after verification.") { return; }
            throw new InvalidOperationException("A changed catalog was accepted against an earlier verification report.");
        }

        void CheckOutcomes()
        {
            var rows = report.Results.ToArray();
            var index = Array.FindIndex(rows, row => row.Status == VerificationStatus.Passed);
            if (index < 0) throw new InvalidDataException("Gate controls require a verified workload.");
            var observed = ReadOutcome(rows[index]);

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
                rows[rowIndex] = row with { Observation = JsonSerializer.SerializeToElement(changed, WorkloadCatalog.Json) };
                try { VerificationGate.Validate(report with { Results = rows }, catalog, VerificationTransport.InProcess,
                    probeExecutable: null, referenceCatalog: null); }
                catch (InvalidDataException error) when (error.Message.StartsWith(row.Id + ": ", StringComparison.Ordinal)) { return; }
                finally { rows[rowIndex] = row; }
                throw new InvalidOperationException($"Verification accepted a changed {field}.");
            }

            static ObservedResult ReadOutcome(VerificationRow row) =>
                (row.Observation is JsonElement encoded ? encoded.Deserialize<ObservedResult>(WorkloadCatalog.Json) : null)
                ?? throw new InvalidDataException("Missing verified outcome for gate controls.");

            static ContentDigest ChangeDigest(ContentDigest digest) =>
                digest with { Sha256 = (digest.Sha256[0] == '0' ? '1' : '0') + digest.Sha256[1..] };
        }

        void CheckProcessObservations(VerificationReport process)
        {
            var rows = process.Results.ToArray();
            var index = Array.FindIndex(rows, row => row.Status == VerificationStatus.Passed);
            if (index < 0 || rows[index].Observation is not JsonElement observation)
                throw new InvalidDataException("Gate controls require a verified process outcome.");
            var row = rows[index];
            var output = observation.GetProperty("output");
            var probe = observation.GetProperty("probe").Deserialize<ProbeResult>(WorkloadCatalog.Json)
                ?? throw new InvalidDataException("Missing verified probe observation for gate controls.");

            RejectProbe("runtime major", probe with { RuntimeMajor = probe.RuntimeMajor == 10 ? 11 : 10 });
            RejectProbe("runtime description", probe with { Runtime = probe.Runtime + " (other runtime)" });
            RejectProbe("architecture", probe with { Architecture = probe.Architecture == "X64" ? "Arm64" : "X64" });
            RejectProbe("execution mode", probe with { Mode = ProbeMode.Prepared });
            RejectProbe("allocation instrumentation", probe with { Allocations = new ProbeAllocations(1, 0, 0, 0) });

            void RejectProbe(string field, ProbeResult changed)
            {
                rows[index] = row with { Observation = JsonSerializer.SerializeToElement(new { output, probe = changed }, WorkloadCatalog.Json) };
                try { VerificationGate.Validate(process with { Results = rows }, catalog, VerificationTransport.ManagedProcess,
                    probeExecutable: null, referenceCatalog: null); }
                catch (InvalidDataException error) when (error.Message == "Process correctness used another runtime, execution or instrumentation lane.") { return; }
                throw new InvalidOperationException($"Verification accepted a changed probe {field}.");
            }
        }

        void CheckProbeResult()
        {
            var workload = catalog.Cases.First(row => row.SkipReason.Length == 0);
            var root = Path.Combine(directory, "gate-checks", Guid.NewGuid().ToString("N"));
            var invocation = new ProbeInvocation(workload, ProbeMode.Public, allocationCounters: false,
                Path.Combine(root, "synthetic-probe"), root, captureStderr: false);
            var empty = new ContentDigest(0, Blob.Hash([]));
            var output = new ProcessOutput(73, empty, new ContentDigest(5, Blob.Hash("error"u8)));
            var rejected = false;
            try { invocation.ObserveResult(output); }
            catch (InvalidDataException error) when (error.InnerException is FileNotFoundException
                && error.Message.Contains("status 73", StringComparison.Ordinal)
                && error.Message.Contains(output.Stderr.Sha256, StringComparison.Ordinal))
            {
                rejected = true;
            }
            if (!rejected) throw new InvalidOperationException("Missing probe result lost its process outcome.");

            var result = new ProbeResult(Environment.Version.Major, RuntimeInformation.FrameworkDescription,
                RuntimeInformation.ProcessArchitecture.ToString(), System.Runtime.GCSettings.IsServerGC,
                ProbeMode.Public, new Dictionary<string, ContentDigest>(), new HostCounts(0, 0, 0, 0, 0, 0), 0, null);
            EvidenceFiles.WriteJson(Path.Combine(root, "result.json"), result);
            if (invocation.ObserveResult(output).Mode != ProbeMode.Public)
                throw new InvalidOperationException("A completed nonzero probe lost its result.");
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
            try { VerificationGate.Validate(invalid, catalog, VerificationTransport.InProcess, probeExecutable: null, referenceCatalog: null); }
            catch (InvalidDataException) { return; }
            throw new InvalidOperationException("Invalid verification evidence was accepted.");
        }
    }
}
