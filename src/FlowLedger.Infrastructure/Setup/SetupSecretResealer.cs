using FlowLedger.Infrastructure.DataSafety;
using FlowLedger.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace FlowLedger.Infrastructure.Setup;

/// <summary>
/// Key rotation for the setup wizard's sealed values (#297): re-seals every secret in <c>setup_values</c> under the current key so the previous key can be
/// retired. Same contract as the other stores in <see cref="SecretReencryptor"/>: unreadable values are left alone and counted, already-current ones skipped.
/// </summary>
internal static class SetupSecretResealer
{
    public static async Task<(int Resealed, int Current, int Unreadable)> RunAsync(string connectionString, SecretKeyRing ring, CancellationToken ct)
    {
        int resealed = 0, current = 0, unreadable = 0;
        try
        {
            await using var db = new HostDb(connectionString).Create();
            foreach (var row in await db.SetupValues.Where(v => v.IsSecret).ToListAsync(ct))
            {
                if (!SecretBox.NeedsReseal(row.Value, ring))
                {
                    current++;
                    continue;
                }

                var next = SecretBox.Reseal(row.Value, ring, EfSetupStore.Aad(row.ConfigKey));
                if (next is null)
                {
                    unreadable++;
                    continue;
                }

                row.Apply(row.StepId, next, true, row.UpdatedUtc);
                resealed++;
            }

            await db.SaveChangesAsync(ct);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UndefinedTable)
        {
            // Database from before the wizard existed: nothing to re-seal.
        }

        return (resealed, current, unreadable);
    }
}
