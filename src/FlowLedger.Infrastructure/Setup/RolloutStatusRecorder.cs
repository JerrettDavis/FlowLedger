using FlowLedger.Application.Features.Setup;

namespace FlowLedger.Infrastructure.Setup;

/// <summary>Writes the outcome of the <c>--rollout</c> command into the setup wizard's flags so the Data rollout step can show it (issue #338). Non-secret values only.</summary>
internal sealed class RolloutStatusRecorder(ISetupStore store, TimeProvider clock)
{
    public const int MaxDetail = 500;

    public Task RecordAsync(string status, string detail, CancellationToken ct)
    {
        var shown = detail.Length > MaxDetail ? detail[..MaxDetail] : detail;
        return store.SaveValuesAsync(
            SetupRegistry.Rollout,
            [new SetupValueWrite(SetupRegistry.RolloutStatusFlag, status, false), new SetupValueWrite(SetupRegistry.RolloutDetailFlag, shown, false)],
            clock.GetUtcNow(),
            ct);
    }
}
