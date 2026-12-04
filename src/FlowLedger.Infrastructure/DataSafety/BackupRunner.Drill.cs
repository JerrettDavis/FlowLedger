namespace FlowLedger.Infrastructure.DataSafety;

public sealed partial class BackupRunner
{
    /// <summary>#320: optional drill role (<c>ConnectionStrings:flowledger-drill</c>, with CREATEDB + SET session_replication_role) so the runtime role is not widened. Null falls back to the runtime connection; </summary>
    internal string? DrillConnection { get; init; }

    /// <summary><c>flowledger-drill-directory</c>: the directory drill role. Deliberately separate from the ledger drill role; null falls back to the directory connection itself.</summary>
    internal string? DirectoryDrillConnection { get; init; }

    /// <summary>Per-shard drill roles (<c>flowledger-drill-shard-&lt;name&gt;</c>) by shard name; a shard without one falls back to its own connection.</summary>
    internal IReadOnlyDictionary<string, string> ShardDrillConnections { get; init; } = new Dictionary<string, string>();
}
