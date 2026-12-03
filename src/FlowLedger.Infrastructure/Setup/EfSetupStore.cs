using FlowLedger.Application.Features.Setup;
using FlowLedger.Infrastructure.DataSafety;
using FlowLedger.Infrastructure.Persistence;
using FlowLedger.Infrastructure.Persistence.Entities;
using Microsoft.EntityFrameworkCore;

namespace FlowLedger.Infrastructure.Setup;

/// <summary>
/// <see cref="ISetupStore"/> on the host-wide <c>setup_steps</c> and <c>setup_values</c> tables (through <see cref="HostDb"/>). A secret is sealed as a
/// SecretBox v2 envelope under <c>Secrets:EncryptionKey</c> (or the legacy keys, like every other stored secret), bound to its configuration key; with no key
/// the store refuses secrets instead of writing them in the clear.
/// </summary>
internal sealed class EfSetupStore(HostDb host, SecretKeyRing ring, TimeProvider clock) : ISetupStore
{
    public bool CanStoreSecrets => ring.CanSeal;

    internal static string Purpose(string configKey) => "setup:" + configKey;

    internal static byte[] Aad(string configKey) => SecretBox.Aad(Guid.Empty, Purpose(configKey));

    public async Task<IReadOnlyList<SetupStepState>> LoadStatesAsync(CancellationToken ct)
    {
        await using var db = host.Create();
        var rows = await db.SetupSteps.AsNoTracking().ToListAsync(ct);
        return [.. rows.Select(r => new SetupStepState(
            r.StepId, Enum.TryParse<SetupStepStatus>(r.Status, out var status) ? status : SetupStepStatus.NotStarted, r.LastVerifiedUtc, r.LastError, r.UpdatedUtc))];
    }

    public async Task<IReadOnlyList<SetupStoredValue>> LoadValuesAsync(CancellationToken ct)
    {
        await using var db = host.Create();
        var rows = await db.SetupValues.AsNoTracking().ToListAsync(ct);
        return [.. rows.Select(r => new SetupStoredValue(
            r.ConfigKey, r.StepId, r.IsSecret ? SecretBox.Open(r.Value, ring, Aad(r.ConfigKey)) : r.Value, r.IsSecret, r.UpdatedUtc))];
    }

    public async Task SaveValuesAsync(string stepId, IReadOnlyList<SetupValueWrite> writes, DateTimeOffset now, CancellationToken ct)
    {
        await using var db = host.Create();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        foreach (var write in writes)
        {
            var existing = await db.SetupValues.SingleOrDefaultAsync(v => v.ConfigKey == write.ConfigKey, ct);
            if (write.Value is null)
            {
                if (existing is not null)
                {
                    db.SetupValues.Remove(existing);
                }

                continue;
            }

            var stored = write.IsSecret
                ? SecretBox.SealV2(write.Value, ring, Aad(write.ConfigKey))
                : write.Value;
            if (existing is null)
            {
                db.SetupValues.Add(SetupValueRecord.Create(write.ConfigKey, stepId, stored, write.IsSecret, now));
            }
            else
            {
                existing.Apply(stepId, stored, write.IsSecret, now);
            }
        }

        // A changed value is unverified again: back to "in progress" until the next verify.
        var step = await db.SetupSteps.SingleOrDefaultAsync(s => s.StepId == stepId, ct);
        if (step is null)
        {
            db.SetupSteps.Add(SetupStepRecord.Create(stepId, nameof(SetupStepStatus.InProgress), null, null, now));
        }
        else
        {
            step.Apply(nameof(SetupStepStatus.InProgress), null, null, now);
        }

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    public async Task SetStateAsync(SetupStepState state, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(state);
        await using var db = host.Create();
        var step = await db.SetupSteps.SingleOrDefaultAsync(s => s.StepId == state.StepId, ct);
        var now = state.UpdatedUtc == default ? clock.GetUtcNow() : state.UpdatedUtc;
        if (step is null)
        {
            db.SetupSteps.Add(SetupStepRecord.Create(state.StepId, state.Status.ToString(), state.LastVerifiedUtc, state.LastError, now));
        }
        else
        {
            step.Apply(state.Status.ToString(), state.LastVerifiedUtc, state.LastError, now);
        }

        await db.SaveChangesAsync(ct);
    }
}
