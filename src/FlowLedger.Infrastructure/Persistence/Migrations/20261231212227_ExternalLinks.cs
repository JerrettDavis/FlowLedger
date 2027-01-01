using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace FlowLedger.Infrastructure.Persistence.Migrations;
/// <inheritdoc />
internal partial class ExternalLinks : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "external_links",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                plugin_id = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                scope = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                remote_kind = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                remote_id = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                local_kind = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                local_id = table.Column<Guid>(type: "uuid", nullable: false),
                payload_hash = table.Column<string>(type: "text", nullable: true),
                linked_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_external_links", x => x.id);
            });

        migrationBuilder.CreateIndex(
            name: "IX_external_links_tenant_id_local_kind_local_id",
            table: "external_links",
            columns: new[] { "tenant_id", "local_kind", "local_id" });

        migrationBuilder.CreateIndex(
            name: "IX_external_links_tenant_id_plugin_id_scope_remote_kind_remote~",
            table: "external_links",
            columns: new[] { "tenant_id", "plugin_id", "scope", "remote_kind", "remote_id", "local_kind", "local_id" },
            unique: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "external_links");
    }
}
