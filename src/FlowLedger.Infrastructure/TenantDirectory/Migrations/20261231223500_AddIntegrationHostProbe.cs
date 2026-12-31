using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace FlowLedger.Infrastructure.TenantDirectory.Migrations;

/// <inheritdoc />
internal partial class AddIntegrationHostProbe : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "last_probe",
            schema: "directory",
            table: "integration_hosts",
            type: "character varying(1000)",
            maxLength: 1000,
            nullable: true);

        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "probed_utc",
            schema: "directory",
            table: "integration_hosts",
            type: "timestamp with time zone",
            nullable: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "last_probe",
            schema: "directory",
            table: "integration_hosts");

        migrationBuilder.DropColumn(
            name: "probed_utc",
            schema: "directory",
            table: "integration_hosts");
    }
}
