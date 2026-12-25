namespace LLMSurvivingProxyAgent.Harness;

public sealed record BaselineRate(int Numerator, int Denominator, int Unknown = 0)
{
    public double? Value => Denominator == 0 ? null : (double)Numerator / Denominator;
}

public sealed record BaselineTiming(int N, int Missing, double? P50Ms, double? P95Ms)
{
    public static BaselineTiming Measure(IEnumerable<double?> samples)
    {
        var all = samples.ToArray();
        var sorted = all.OfType<double>().Where(x => x >= 0 && double.IsFinite(x)).Order().ToArray();
        double? Rank(int percent) => sorted.Length == 0 ? null : sorted[(percent * sorted.Length - 1) / 100];
        return new(sorted.Length, all.Length - sorted.Length, Rank(50), Rank(95));
    }
}

public enum BoundaryLabel { Emergency, Mandatory, Blocked, Single, Multiple, Indeterminate }
public enum Arbitration { Unchanged, Replaced, Vetoed, Unknown }
public enum EffectLabel { Confirmed, Refused, Contradicted, Unknown, Pending }

// Final independent labels, not inferred from legacy step sources or model attempts.
public sealed record BoundaryLabelRow(string Id, BoundaryLabel Label, bool Delegated = false,
    bool? Available = null, bool Presented = false, bool Preempted = false, bool Valid = false,
    bool FreshAndUnblocked = false, Arbitration Result = Arbitration.Unknown, bool SafetyReplacement = false);

public sealed record BaselineMetrics(
    BaselineRate Indeterminate, BaselineRate Coverage, BaselineRate DelegatedCoverage,
    BaselineRate Availability, BaselineRate AvailableCoverage, BaselineRate Preemption,
    BaselineRate PreemptionLower, BaselineRate PreemptionUpper, BaselineRate Acceptance,
    BaselineRate ConditionalAcceptance, BaselineRate Override, BaselineRate SafetyOverride,
    BaselineRate Veto, BaselineRate Confirmation, BaselineRate Refusal, BaselineRate Contradiction,
    BaselineRate UnknownEffects, int Pending)
{
    public static BaselineMetrics Calculate(IEnumerable<BoundaryLabelRow> labels,
        IReadOnlyDictionary<string, EffectLabel> attempted)
    {
        var assessed = labels.GroupBy(x => x.Id).Select(group => group.Distinct().Single()).ToArray();
        int u = assessed.Count(x => x.Label == BoundaryLabel.Indeterminate);
        var m = assessed.Where(x => x.Label == BoundaryLabel.Multiple).ToArray();
        var d = m.Where(x => x.Delegated).ToArray();
        var a = d.Where(x => x.Available == true).ToArray();
        var v = d.Where(x => x.Valid).ToArray();
        int preempted = m.Count(x => x.Preempted);
        var due = attempted.Values.Where(x => x != EffectLabel.Pending).ToArray();
        static BaselineRate Presented(BoundaryLabelRow[] rows) => new(rows.Count(x => x.Presented), rows.Length);
        static BaselineRate Result(BoundaryLabelRow[] rows, Arbitration result) =>
            new(rows.Count(x => x.Result == result), rows.Length, rows.Count(x => x.Result == Arbitration.Unknown));
        BaselineRate Effect(EffectLabel label) => new(due.Count(x => x == label), due.Length,
            due.Count(x => x == EffectLabel.Unknown));
        return new(new(u, assessed.Length), Presented(m), Presented(d),
            new(a.Length, d.Length, d.Count(x => x.Available is null)), Presented(a),
            new(preempted, m.Length), new(preempted, m.Length + u), new(preempted + u, m.Length + u),
            Result(v, Arbitration.Unchanged), Result(v.Where(x => x.FreshAndUnblocked).ToArray(), Arbitration.Unchanged),
            Result(v, Arbitration.Replaced), new(v.Count(x => x.Result == Arbitration.Replaced && x.SafetyReplacement),
                v.Length, v.Count(x => x.Result == Arbitration.Unknown)), Result(v, Arbitration.Vetoed),
            Effect(EffectLabel.Confirmed), Effect(EffectLabel.Refused), Effect(EffectLabel.Contradicted),
            Effect(EffectLabel.Unknown), attempted.Count - due.Length);
    }
}
