using Npgsql;

namespace FlowLedger.Infrastructure.Tests.Helpers;

/// <summary>
/// Testcontainers declares a Postgres container started once <c>pg_isready</c> succeeds INSIDE the container. The first connection a test makes through the
/// published host port can still be refused or reset for a moment (port mapping not yet forwarding, the init-time restart of the server), which showed up as a
/// transient connect failure in <c>SharedDataSourceTests</c> (#317). Waiting here for one real round trip over the mapped port closes that window for every
/// test that shares the fixture.
/// </summary>
internal static class PostgresReadiness
{
    public static async Task WaitAsync(string connectionString, TimeSpan? timeout = null)
    {
        var limit = timeout ?? TimeSpan.FromSeconds(60);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var probe = new NpgsqlConnectionStringBuilder(connectionString) { Pooling = false, Timeout = 5 }.ConnectionString;
        while (true)
        {
            try
            {
                await using var connection = new NpgsqlConnection(probe);
                await connection.OpenAsync();
                await using var command = new NpgsqlCommand("SELECT 1", connection);
                await command.ExecuteScalarAsync();
                return;
            }
            catch (Exception ex) when (ex is NpgsqlException or System.Net.Sockets.SocketException or IOException or TimeoutException && clock.Elapsed < limit)
            {
                await Task.Delay(250);
            }
        }
    }
}
