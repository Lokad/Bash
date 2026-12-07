namespace Lokad.Bash.Benchmarks;

internal sealed record MicroRepeat(MicroObserved First, MicroObserved Repeated) : IVerificationObservation;
internal static class MicroGate
{
    public static MicroCatalog ReadVerifiedCatalog(string directory)
    {
        var report = ReadReport(directory);
        var bytes = File.ReadAllBytes(Path.Combine(directory, "micro-catalog.json"));
        ValidateIdentity(report, Blob.Hash(bytes));
        var catalog = MicroCatalog.Read(bytes);
        ValidateRows(report, catalog);
        return catalog;
    }

    public static void Verify(string directory, MicroCatalog catalog, string catalogSha256) =>
        Validate(ReadReport(directory), catalog, catalogSha256);

    private static VerificationReport ReadReport(string directory) =>
        VerificationReport.Read(VerificationReport.MicroPath(directory));

    public static void Validate(VerificationReport report, MicroCatalog catalog, string catalogSha256)
    {
        ValidateIdentity(report, catalogSha256);
        ValidateRows(report, catalog);
    }

    private static void ValidateIdentity(VerificationReport report, string catalogSha256)
    {
        VerificationGate.ValidateIdentity(report, catalogSha256, VerificationTransport.MicroCore);
        if (report.Reference != null || report.Probe != null || report.HostChecksPassed)
            throw new InvalidDataException("Core micro evidence must not claim host or native qualification.");
    }

    private static void ValidateRows(VerificationReport report, MicroCatalog catalog)
    {
        var expected = catalog.Cases.ToDictionary(row => row.Id, StringComparer.Ordinal);
        if (report.Results.Count != expected.Count) throw new InvalidDataException("Incomplete micro coverage.");
        foreach (var row in report.Results)
        {
            if (!expected.Remove(row.Id, out var workload) || row.Lane != VerificationLane.MicroCore
                || row.Status != VerificationStatus.Passed || row.Reason.Length != 0 || row.Observation is not MicroRepeat observed)
                throw new InvalidDataException("Missing, duplicate, failed or skipped core micro case.");
            MicroInvocation.Verify(workload, observed.First);
            MicroInvocation.Verify(workload, observed.Repeated);
        }
    }
    public static void CheckRejections(VerificationReport report, MicroCatalog catalog, string catalogSha256)
    {
        Rejected(report with { Complete = false });
        Rejected(report with { HarnessSha256 = "changed" });
        Rejected(report with { CatalogSha256 = "changed" });
        Rejected(report with { RuntimeMajor = 0 });
        Rejected(report with { Results = report.Results.Skip(1).ToArray() });
        var duplicate = report.Results.ToArray(); duplicate[1] = duplicate[0];
        Rejected(report with { Results = duplicate });
        var skipped = report.Results.ToArray(); skipped[0] = skipped[0] with { Status = VerificationStatus.Skipped };
        Rejected(report with { Results = skipped });
        var wrong = report.Results.ToArray();
        var observation = wrong[0].Observation as MicroRepeat
            ?? throw new InvalidDataException("Missing control observation.");
        wrong[0] = wrong[0] with { Observation = observation with { First = observation.First with { Checksum = long.MinValue } } };
        Rejected(report with { Results = wrong });
        wrong[0] = wrong[0] with { Observation = observation with { Repeated = observation.Repeated with { Checksum = long.MinValue } } };
        Rejected(report with { Results = wrong });
        foreach (var declaration in new VmDeclaration?[] { null, new(false, "machine", "isolated", "idle", "fixed"), new(true, "", "isolated", "idle", "fixed") })
        {
            var rejected = false;
            try { VmDeclaration.RequireQuiet(declaration); }
            catch (InvalidDataException) { rejected = true; }
            if (!rejected) throw new InvalidOperationException("Missing or incomplete quiet-VM declaration was accepted.");
        }

        void Rejected(VerificationReport invalid)
        {
            try { Validate(invalid, catalog, catalogSha256); }
            catch (InvalidDataException) { return; }
            throw new InvalidOperationException("Invalid micro evidence was accepted.");
        }
    }
}
