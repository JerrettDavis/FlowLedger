using System.Globalization;
using System.Text.Json;

namespace FlowLedger.Application.Features.Setup;

/// <summary>The stored, dated, non-secret result of a provider's live check (#338, #308): written as <c>setup:flag:livecheck:{step}:*</c> flags, read back into the step view.</summary>
internal sealed partial class SetupService
{
    private const int MaxStoredDetail = 300;

    private async Task RecordLiveCheckAsync(SetupStepDefinition step, bool ok, string message, IReadOnlyList<SetupCheck>? checks, DateTimeOffset now, CancellationToken ct) =>
        await store.SaveValuesAsync(step.Id,
        [
            new SetupValueWrite(SetupRegistry.LiveCheckFlag(step.Id, "status"), ok ? "passed" : "failed", false),
            new SetupValueWrite(SetupRegistry.LiveCheckFlag(step.Id, "date"), now.ToString("O", CultureInfo.InvariantCulture), false),
            new SetupValueWrite(SetupRegistry.LiveCheckFlag(step.Id, "detail"), message.Length > MaxStoredDetail ? message[..MaxStoredDetail] : message, false),
            new SetupValueWrite(SetupRegistry.LiveCheckFlag(step.Id, "checks"), checks is { Count: > 0 } ? JsonSerializer.Serialize(checks) : null, false),
        ], now, ct);

    private static SetupLiveCheckView BuildLiveCheck(SetupStepDefinition step, Snapshot snapshot)
    {
        var stored = snapshot.FlagValue(SetupRegistry.LiveCheckFlag(step.Id, "status"));
        if (stored is not ("passed" or "failed"))
        {
            return new SetupLiveCheckView("notrun", null, null, []);
        }

        DateTimeOffset? at = DateTimeOffset.TryParse(snapshot.FlagValue(SetupRegistry.LiveCheckFlag(step.Id, "date")), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed) ? parsed : null;
        IReadOnlyList<SetupCheck> checks = [];
        if (snapshot.FlagValue(SetupRegistry.LiveCheckFlag(step.Id, "checks")) is { Length: > 0 } json)
        {
            try
            {
                checks = JsonSerializer.Deserialize<List<SetupCheck>>(json) ?? [];
            }
            catch (JsonException)
            {
                checks = [];
            }
        }

        return new SetupLiveCheckView(stored, at, snapshot.FlagValue(SetupRegistry.LiveCheckFlag(step.Id, "detail")), checks);
    }
}
