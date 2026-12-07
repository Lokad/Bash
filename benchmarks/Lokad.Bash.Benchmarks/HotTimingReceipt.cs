namespace Lokad.Bash.Benchmarks;

internal sealed record HotLaneRun(double? SetupMs, double[] WarmupMs, double[] HotMs)
{
    public bool? ServerGC { get; init; }
}

internal sealed record HotLaunch(HotLaneRun Managed, HotLaneRun Native);

/// <summary>Recorded launches and the reproducible median or conservative upper bound they support.</summary>
internal sealed record HotTimingReceipt(
    MeasurementDispatch.SourceIdentity Source, VmDeclaration Vm, ReferencePin Reference, ProbeIdentity ProbeIdentity,
    string CatalogSha256, string WindowSha256, string Runtime, string Os, string Architecture, int ProcessorCount, bool ServerGC,
    string Id, string Locale, string WorkUnit, long WorkPerSample, int Repetitions, int Warmups, int Samples,
    string TimedScriptSha256, ContentDigest ExpectedOutput, HotLaunch[] Runs)
{
    internal const int LegacySchema = 1;
    internal const int TranscriptSchema = 2;
    internal const int CompactDriverSchema = 3;
    internal const int CurrentSchema = 4;
    internal const int MinimumWarmups = 6;
    internal const int MaximumWarmups = 64;
    internal const int MaximumRepetitions = 4096;
    internal const int SampleCount = 7;
    internal const int LaunchCount = 3;
    internal const double MinimumSampleMs = 50;
    internal const string MeasurementsFile = "measurements.json";
    internal const string TimingBoundFile = "timing-bound.json";

    public int SchemaVersion { get; init; } = LegacySchema;
    public double? ManagedMedian { get; init; }
    public double? NativeMedian { get; init; }
    public double? Ratio { get; init; }
    public double[]? LaunchRatios { get; init; }
    public double? TimingFloorMs { get; init; }
    public double? ManagedMaximum { get; init; }
    public double? NativeMinimum { get; init; }
    public double? UpperBound { get; init; }
    public string Boundary => "Identical timed shell batches after in-process warmup, with live output and a common parent byte collector. Setup control is a separate fresh-process empty command.";

    internal bool HasTranscripts => SchemaVersion is TranscriptSchema or CompactDriverSchema or CurrentSchema;
    internal bool HasCaseDriver => SchemaVersion is CompactDriverSchema or CurrentSchema;
    internal bool HasReadInputIdentity => SchemaVersion == CurrentSchema;

    internal void ValidateVersion()
    {
        if (SchemaVersion != LegacySchema && !HasTranscripts)
            throw new InvalidDataException("Unsupported hot timing receipt schema.");
        if (SchemaVersion == LegacySchema && (Source.Binaries != null
            || Runs.Any(run => run?.Managed?.ServerGC != null || run?.Native?.ServerGC != null)))
            throw new InvalidDataException("Legacy hot timing receipt contains current-schema observations.");
    }

    internal void ValidateCounts()
    {
        if (Repetitions is < 1 or > MaximumRepetitions || Warmups is < MinimumWarmups or > MaximumWarmups
            || Samples != SampleCount || Runs.Length != LaunchCount)
            throw new InvalidDataException("Hot timing receipt has invalid repetition, warmup, sample or launch counts.");
    }

    internal abstract record Summary
    {
        private Summary() { }

        internal string FileName => this is Bound ? TimingBoundFile : MeasurementsFile;

        internal sealed record Measured(double ManagedMedian, double NativeMedian, double[] LaunchRatios) : Summary
        {
            internal double Ratio => ManagedMedian / NativeMedian;
        }

        internal sealed record Bound(double ManagedMaximum, double NativeMinimum) : Summary
        {
            internal double UpperBound => MinimumSampleMs / NativeMinimum;
        }
    }

    internal Summary Summarize()
    {
        ValidateCounts();
        foreach (var run in Runs)
        {
            if (run == null || run.Managed == null || run.Native == null)
                throw new InvalidDataException("Hot timing receipt is missing a launch lane.");
            CheckLane(run.Managed, managed: true);
            CheckLane(run.Native, managed: false);
        }

        var nativeMinimum = Runs.Min(run => run.Native.HotMs.Min());
        var managedMinimum = Runs.Min(run => run.Managed.HotMs.Min());
        if (nativeMinimum < MinimumSampleMs)
            throw ShortBatch(Id);
        if (managedMinimum < MinimumSampleMs)
        {
            var managedMaximum = Runs.Max(run => run.Managed.HotMs.Max());
            if (managedMaximum >= MinimumSampleMs)
                throw ShortBatch(Id);
            return new Summary.Bound(managedMaximum, nativeMinimum);
        }

        var managedMedians = Runs.Select(run => Median(run.Managed.HotMs)).ToArray();
        var nativeMedians = Runs.Select(run => Median(run.Native.HotMs)).ToArray();
        return new Summary.Measured(Median(managedMedians), Median(nativeMedians),
            managedMedians.Zip(nativeMedians, (managed, native) => managed / native).ToArray());
    }

    // Keep nullable fields at the archive boundary, where older receipts still use them.
    internal HotTimingReceipt WithSummary(Summary summary) => summary switch
    {
        Summary.Measured measured => this with
        {
            ManagedMedian = measured.ManagedMedian, NativeMedian = measured.NativeMedian,
            Ratio = measured.Ratio, LaunchRatios = measured.LaunchRatios,
            TimingFloorMs = null, ManagedMaximum = null, NativeMinimum = null, UpperBound = null
        },
        Summary.Bound bound => this with
        {
            TimingFloorMs = MinimumSampleMs, ManagedMaximum = bound.ManagedMaximum,
            NativeMinimum = bound.NativeMinimum, UpperBound = bound.UpperBound,
            ManagedMedian = null, NativeMedian = null, Ratio = null, LaunchRatios = null
        },
        _ => throw new InvalidOperationException("Unknown hot timing summary.")
    };

    internal void VerifySummary(string fileName)
    {
        var summary = Summarize();
        var expected = WithSummary(summary);
        if (summary.FileName != fileName || Ratio != expected.Ratio || ManagedMedian != expected.ManagedMedian
            || NativeMedian != expected.NativeMedian || TimingFloorMs != expected.TimingFloorMs
            || ManagedMaximum != expected.ManagedMaximum || NativeMinimum != expected.NativeMinimum
            || UpperBound != expected.UpperBound
            || (LaunchRatios != null) != (expected.LaunchRatios != null)
            || !LaunchRatios.AsSpan().SequenceEqual(expected.LaunchRatios.AsSpan()))
            throw new InvalidDataException("Hot timing summary does not match the recorded samples.");
    }

    private void CheckLane(HotLaneRun lane, bool managed)
    {
        if (lane.SetupMs is not { } setup || !ValidSample(setup)
            || lane.WarmupMs.Length != Warmups || lane.HotMs.Length != Samples
            || !lane.WarmupMs.All(ValidSample) || !lane.HotMs.All(ValidSample)
            || (HasTranscripts && lane.ServerGC.HasValue != managed))
            throw new InvalidDataException("Hot timing receipt has an invalid launch observation.");
    }

    private static bool ValidSample(double value) => double.IsFinite(value) && value >= 0;

    private static double Median(double[] observations)
    {
        var ordered = observations.Order().ToArray();
        return ordered[ordered.Length / 2];
    }

    internal static InvalidDataException ShortBatch(string id) =>
        new($"{id}: a timed batch ran under {MinimumSampleMs} ms. Increase REPETITIONS for both engines.");
}
