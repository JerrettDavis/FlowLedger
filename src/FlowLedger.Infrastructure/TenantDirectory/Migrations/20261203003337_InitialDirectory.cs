using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace FlowLedger.Infrastructure.TenantDirectory.Migrations;
/// <inheritdoc />
internal partial class InitialDirectory : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.EnsureSchema(
            name: "directory");

        migrationBuilder.CreateTable(
            name: "tenant_keys",
            schema: "directory",
            columns: table => new
            {
                ledger_tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                version = table.Column<int>(type: "integer", nullable: false),
                kek_id = table.Column<string>(type: "text", nullable: false),
                wrapped_blob = table.Column<byte[]>(type: "bytea", nullable: false),
                created_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_tenant_keys", x => new { x.ledger_tenant_id, x.version });
            });

        migrationBuilder.CreateTable(
            name: "tenants",
            schema: "directory",
            columns: table => new
            {
                tenant_ref = table.Column<Guid>(type: "uuid", nullable: false),
                legacy_tenant_id = table.Column<Guid>(type: "uuid", nullable: true),
                status = table.Column<string>(type: "text", nullable: false, defaultValue: "active"),
                created_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_tenants", x => x.tenant_ref);
            });

        migrationBuilder.CreateTable(
            name: "logins",
            schema: "directory",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                issuer = table.Column<string>(type: "text", nullable: false),
                subject = table.Column<string>(type: "text", nullable: false),
                email = table.Column<string>(type: "text", nullable: true),
                display_name = table.Column<string>(type: "text", nullable: true),
                email_verified = table.Column<bool>(type: "boolean", nullable: false),
                tenant_ref = table.Column<Guid>(type: "uuid", nullable: false),
                legacy_user_id = table.Column<Guid>(type: "uuid", nullable: true),
                created_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_logins", x => x.id);
                table.ForeignKey(
                    name: "FK_logins_tenants_tenant_ref",
                    column: x => x.tenant_ref,
                    principalSchema: "directory",
                    principalTable: "tenants",
                    principalColumn: "tenant_ref",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateTable(
            name: "shards",
            schema: "directory",
            columns: table => new
            {
                tenant_ref = table.Column<Guid>(type: "uuid", nullable: false),
                shard_name = table.Column<string>(type: "text", nullable: false, defaultValue: "primary"),
                assigned_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_shards", x => x.tenant_ref);
                table.ForeignKey(
                    name: "FK_shards_tenants_tenant_ref",
                    column: x => x.tenant_ref,
                    principalSchema: "directory",
                    principalTable: "tenants",
                    principalColumn: "tenant_ref",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateIndex(
            name: "ix_directory_logins_tenant",
            schema: "directory",
            table: "logins",
            column: "tenant_ref");

        migrationBuilder.CreateIndex(
            name: "ux_directory_logins_issuer_subject",
            schema: "directory",
            table: "logins",
            columns: new[] { "issuer", "subject" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "ux_directory_tenants_legacy",
            schema: "directory",
            table: "tenants",
            column: "legacy_tenant_id",
            unique: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "logins",
            schema: "directory");

        migrationBuilder.DropTable(
            name: "shards",
            schema: "directory");

        migrationBuilder.DropTable(
            name: "tenant_keys",
            schema: "directory");

        migrationBuilder.DropTable(
            name: "tenants",
            schema: "directory");
    }
}
