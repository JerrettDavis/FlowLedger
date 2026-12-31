using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace FlowLedger.Infrastructure.Persistence.Migrations;
/// <inheritdoc />
internal partial class QuickBooksLinks : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "quickbooks_links",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                company = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                account_id = table.Column<Guid>(type: "uuid", nullable: false),
                remote_account = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                transaction_id = table.Column<Guid>(type: "uuid", nullable: false),
                entity = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                remote_id = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                payload_hash = table.Column<string>(type: "text", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_quickbooks_links", x => x.id);
            });

        migrationBuilder.CreateIndex(
            name: "IX_quickbooks_links_tenant_id_company_remote_account_entity_re~",
            table: "quickbooks_links",
            columns: new[] { "tenant_id", "company", "remote_account", "entity", "remote_id" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_quickbooks_links_tenant_id_company_transaction_id",
            table: "quickbooks_links",
            columns: new[] { "tenant_id", "company", "transaction_id" },
            unique: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "quickbooks_links");
    }
}
