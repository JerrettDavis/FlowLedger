using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace FlowLedger.Infrastructure.TenantDirectory.Migrations;

/// <inheritdoc />
internal partial class AddUsageSnapshots : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "usage_snapshots",
            schema: "directory",
            columns: table => new
            {
                tenant_ref = table.Column<Guid>(type: "uuid", nullable: false),
                provider = table.Column<string>(type: "text", nullable: false),
                month = table.Column<DateOnly>(type: "date", nullable: false),
                first_active_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_usage_snapshots", x => new { x.tenant_ref, x.provider, x.month });
                table.ForeignKey(
                    name: "FK_usage_snapshots_tenants_tenant_ref",
                    column: x => x.tenant_ref,
                    principalSchema: "directory",
                    principalTable: "tenants",
                    principalColumn: "tenant_ref",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateIndex(
            name: "ix_directory_usage_snapshots_month",
            schema: "directory",
            table: "usage_snapshots",
            column: "month");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "usage_snapshots",
            schema: "directory");
    }
}
