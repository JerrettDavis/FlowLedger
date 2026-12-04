using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace FlowLedger.Infrastructure.TenantDirectory.Migrations;

/// <inheritdoc />
internal partial class AddLedgerRekeyState : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<Guid>(
            name: "ledger_index_salt",
            schema: "directory",
            table: "tenants",
            type: "uuid",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "ledger_rekey_state",
            schema: "directory",
            table: "tenants",
            type: "text",
            nullable: true);

        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "ledger_rekeyed_utc",
            schema: "directory",
            table: "tenants",
            type: "timestamp with time zone",
            nullable: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "ledger_index_salt",
            schema: "directory",
            table: "tenants");

        migrationBuilder.DropColumn(
            name: "ledger_rekey_state",
            schema: "directory",
            table: "tenants");

        migrationBuilder.DropColumn(
            name: "ledger_rekeyed_utc",
            schema: "directory",
            table: "tenants");
    }
}
