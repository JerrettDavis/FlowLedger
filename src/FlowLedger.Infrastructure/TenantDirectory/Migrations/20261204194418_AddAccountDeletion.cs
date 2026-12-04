using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace FlowLedger.Infrastructure.TenantDirectory.Migrations;

/// <inheritdoc />
internal partial class AddAccountDeletion : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "deletion_requested_utc",
            schema: "directory",
            table: "tenants",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "purge_after_utc",
            schema: "directory",
            table: "tenants",
            type: "timestamp with time zone",
            nullable: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "deletion_requested_utc",
            schema: "directory",
            table: "tenants");

        migrationBuilder.DropColumn(
            name: "purge_after_utc",
            schema: "directory",
            table: "tenants");
    }
}
