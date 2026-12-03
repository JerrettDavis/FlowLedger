namespace FlowLedger.Application.Features.Billing;

/// <summary>A paid interval, <c>[Start, End)</c>: paid at <c>Start</c>, no longer paid at <c>End</c>. Periods that touch (<c>next.Start == End</c>) or overlap are one continuous run.</summary>
[System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Auto)]
internal readonly record struct PaidPeriod(DateTimeOffset Start, DateTimeOffset End);

/// <summary>
/// What a tenant has paid for. <see cref="AddOnIds"/> are the add-ons held (the set in effect when the licence last lapsed is what a lapsed
/// licence keeps). <see cref="ConnectivityPaid"/> is the separate provider-connectivity entitlement (the connectivity Price is on a billing subscription).
/// <see cref="HasBasePlan"/> says whether the base plan is on the subscription: a connectivity-only or add-on-only subscription is paid time too, but
/// grants no base-plan feature. <see cref="PackageIds"/> are the held <c>Billing:Packages</c>.
/// </summary>
internal sealed record LicenceRecord(
    IReadOnlyList<PaidPeriod> PaidPeriods,
    IReadOnlyCollection<string> AddOnIds,
    bool ConnectivityPaid,
    bool HasBasePlan = true,
    IReadOnlyCollection<string>? PackageIds = null)
{
    /// <summary>The held package ids (never null).</summary>
    public IReadOnlyCollection<string> Packages => PackageIds ?? [];
}

/// <summary>The release calendar, ordered by train.</summary>
internal sealed class TrainSchedule
{
    private readonly List<(ReleaseTrain Train, DateTimeOffset ReleasedOn)> _releases;

    public TrainSchedule(IEnumerable<(ReleaseTrain Train, DateTimeOffset ReleasedOn)> releases) =>
        _releases = releases.OrderBy(r => r.Train).ToList();

    public static TrainSchedule From(BillingOptions options) =>
        new(options.Trains.Where(t => ReleaseTrain.TryParse(t.Train, out _))
            .Select(t => (ReleaseTrain.Parse(t.Train!), t.ReleasedOn)));

    public int Count => _releases.Count;

    public ReleaseTrain At(int index) => _releases[index].Train;

    /// <summary>Index of the newest train released at or before <paramref name="instant"/>, or -1.</summary>
    public int IndexInEffectAt(DateTimeOffset instant)
    {
        var index = -1;
        for (var i = 0; i < _releases.Count; i++)
        {
            if (_releases[i].ReleasedOn <= instant)
            {
                index = i;
            }
        }

        return index;
    }

    /// <summary>Index of the newest train released strictly before <paramref name="instant"/> (a train shipped on the lapse instant was not paid for), or -1.</summary>
    public int IndexReleasedBefore(DateTimeOffset instant)
    {
        var index = -1;
        for (var i = 0; i < _releases.Count; i++)
        {
            if (_releases[i].ReleasedOn < instant)
            {
                index = i;
            }
        }

        return index;
    }
}

/// <summary>
/// The fallback-version rule (ADR 0024, JetBrains-style), pure and clock-free (<c>now</c> is passed in).
/// <list type="bullet">
/// <item>While a paid period covers <c>now</c> the licence is active and every train is allowed.</item>
/// <item>After a lapse the licence keeps the highest train its paid history covers. Per paid run the cover is the train in effect when the run began,
/// advanced by one train for every <c>MonthsPerTrain</c> whole paid months, never beyond the newest train released before the run ended.</item>
/// <item><see cref="LicenceAccrualMode.Monthly"/> adds whole months of every run together (the baseline is the earliest run's start); <see cref="LicenceAccrualMode.ContinuousYear"/>
/// scores each unbroken run on its own and keeps the best.</item>
/// <item>Bugfix and security releases are patch versions inside a train, so they are always covered. Re-subscribing makes the licence active again, which reopens newer trains.</item>
/// </list>
/// Paid periods are half-open <c>[Start, End)</c>, periods in the future accrue nothing, and a period still running is counted only up to <c>now</c>.
/// </summary>
internal static class LicenceEvaluator
{
    public static bool IsActive(LicenceRecord licence, DateTimeOffset now) =>
        licence.PaidPeriods.Any(p => p.End > p.Start && p.Start <= now && now < p.End);

    /// <summary>The highest covered train, or null when the paid history covers none (no paid time, or nothing had shipped yet).</summary>
    public static ReleaseTrain? CoveredTrain(
        LicenceRecord licence, TrainSchedule schedule, LicenceAccrualMode mode, int monthsPerTrain, DateTimeOffset now)
    {
        var runs = MergeRuns(licence.PaidPeriods, now);
        if (runs.Count == 0 || schedule.Count == 0 || monthsPerTrain < 1)
        {
            return null;
        }

        var best = -1;
        if (mode == LicenceAccrualMode.Monthly)
        {
            var months = runs.Sum(r => WholeMonths(r.Start, r.End));
            best = Cover(schedule, runs[0].Start, runs[^1].End, months / monthsPerTrain);
        }
        else
        {
            foreach (var run in runs)
            {
                best = Math.Max(best, Cover(schedule, run.Start, run.End, WholeMonths(run.Start, run.End) / monthsPerTrain));
            }
        }

        return best < 0 ? null : schedule.At(best);
    }

    private static int Cover(TrainSchedule schedule, DateTimeOffset baselineAt, DateTimeOffset paidUntil, int credits)
    {
        var baseline = schedule.IndexInEffectAt(baselineAt);
        var cap = schedule.IndexReleasedBefore(paidUntil);
        return Math.Min(baseline + credits, cap);
    }

    /// <summary>Whole calendar months in <c>[start, end)</c>; month-end starts clamp (Jan 31 plus one month is the last day of February).</summary>
    internal static int WholeMonths(DateTimeOffset start, DateTimeOffset end)
    {
        var s = start.UtcDateTime;
        var e = end.UtcDateTime;
        var months = Math.Max(0, ((e.Year - s.Year) * 12) + e.Month - s.Month);
        while (months > 0 && s.AddMonths(months) > e)
        {
            months--;
        }

        return months;
    }

    private static List<PaidPeriod> MergeRuns(IReadOnlyList<PaidPeriod> periods, DateTimeOffset now)
    {
        var runs = new List<PaidPeriod>();
        foreach (var period in periods
                     .Where(p => p.End > p.Start && p.Start <= now)
                     .Select(p => new PaidPeriod(p.Start, p.End < now ? p.End : now))
                     .Where(p => p.End > p.Start)
                     .OrderBy(p => p.Start))
        {
            if (runs.Count > 0 && period.Start <= runs[^1].End)
            {
                runs[^1] = runs[^1] with { End = period.End > runs[^1].End ? period.End : runs[^1].End };
            }
            else
            {
                runs.Add(period);
            }
        }

        return runs;
    }
}
