using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace FlowLedger.Infrastructure.Persistence.Migrations;
/// <inheritdoc />
internal partial class IntegrationHostRequests : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "integration_host_requests",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                plugin_id = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                host = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: false),
                requested_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_integration_host_requests", x => x.id);
            });

        migrationBuilder.CreateIndex(
            name: "IX_integration_host_requests_tenant_id_plugin_id_host",
            table: "integration_host_requests",
            columns: new[] { "tenant_id", "plugin_id", "host" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_integration_host_requests_tenant_id_requested_at",
            table: "integration_host_requests",
            columns: new[] { "tenant_id", "requested_at" });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "integration_host_requests");
    }
}
