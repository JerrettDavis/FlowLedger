using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace FlowLedger.Infrastructure.TenantDirectory.Migrations;

/// <inheritdoc />
internal partial class AddIntegrationHosts : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "integration_hosts",
            schema: "directory",
            columns: table => new
            {
                plugin_id = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                host = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: false),
                status = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false, defaultValue: "Pending"),
                reason = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                created_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                decided_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_integration_hosts", x => new { x.plugin_id, x.host });
            });

        migrationBuilder.CreateIndex(
            name: "ix_directory_integration_hosts_status",
            schema: "directory",
            table: "integration_hosts",
            column: "status");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "integration_hosts",
            schema: "directory");
    }
}
