using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace FlowLedger.Infrastructure.Persistence.Migrations;

/// <summary>#353: per-login tenant role (additive). Existing logins are backfilled as owner; link codes carry the role the redeeming login gets (default member).</summary>
internal partial class AddTenantRoles : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "tenant_role",
            table: "app_users",
            type: "character varying(16)",
            maxLength: 16,
            nullable: false,
            defaultValue: "owner");

        // Every existing login becomes an Owner (today any linked login can do anything). The default exists only to backfill: it is dropped so a
        // future insert path that forgets the role fails instead of silently minting an Owner.
        migrationBuilder.Sql("ALTER TABLE app_users ALTER COLUMN tenant_role DROP DEFAULT;");

        migrationBuilder.AddColumn<string>(
            name: "role",
            table: "app_user_link_codes",
            type: "character varying(16)",
            maxLength: 16,
            nullable: false,
            defaultValue: "member");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "tenant_role",
            table: "app_users");

        migrationBuilder.DropColumn(
            name: "role",
            table: "app_user_link_codes");
    }
}
