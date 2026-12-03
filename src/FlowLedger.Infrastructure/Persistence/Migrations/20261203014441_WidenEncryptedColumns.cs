using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace FlowLedger.Infrastructure.Persistence.Migrations;

/// <summary>
/// ADR 0023 P4: widens the free-text columns that can hold an envelope (<c>e1:{version}:base64</c>, at most 4 characters per plaintext
/// character plus 64) so a sealed value always fits. Widening a varchar is metadata-only in Postgres (no rewrite); existing values and
/// behaviour with <c>TenantProtection:ColumnEncryption</c> off are unchanged.
/// </summary>
internal partial class WidenEncryptedColumns : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AlterColumn<string>(
            name: "service",
            table: "sheet_bills",
            type: "character varying(1264)",
            maxLength: 1264,
            nullable: true,
            oldClrType: typeof(string),
            oldType: "character varying(300)",
            oldMaxLength: 300,
            oldNullable: true);

        migrationBuilder.AlterColumn<string>(
            name: "payer",
            table: "sheet_bills",
            type: "character varying(464)",
            maxLength: 464,
            nullable: true,
            oldClrType: typeof(string),
            oldType: "character varying(100)",
            oldMaxLength: 100,
            oldNullable: true);

        migrationBuilder.AlterColumn<string>(
            name: "match_text",
            table: "sheet_bills",
            type: "character varying(1264)",
            maxLength: 1264,
            nullable: true,
            oldClrType: typeof(string),
            oldType: "character varying(300)",
            oldMaxLength: 300,
            oldNullable: true);

        migrationBuilder.AlterColumn<string>(
            name: "account_ref",
            table: "sheet_bills",
            type: "character varying(1264)",
            maxLength: 1264,
            nullable: true,
            oldClrType: typeof(string),
            oldType: "character varying(300)",
            oldMaxLength: 300,
            oldNullable: true);

        migrationBuilder.AlterColumn<string>(
            name: "counterparty",
            table: "recurring_flows",
            type: "character varying(1264)",
            maxLength: 1264,
            nullable: true,
            oldClrType: typeof(string),
            oldType: "character varying(300)",
            oldMaxLength: 300,
            oldNullable: true);

        migrationBuilder.AlterColumn<string>(
            name: "serial_number",
            table: "assets",
            type: "character varying(864)",
            maxLength: 864,
            nullable: true,
            oldClrType: typeof(string),
            oldType: "character varying(200)",
            oldMaxLength: 200,
            oldNullable: true);

        migrationBuilder.AlterColumn<string>(
            name: "notes",
            table: "assets",
            type: "character varying(16064)",
            maxLength: 16064,
            nullable: true,
            oldClrType: typeof(string),
            oldType: "character varying(4000)",
            oldMaxLength: 4000,
            oldNullable: true);

        migrationBuilder.AlterColumn<string>(
            name: "name",
            table: "accounts",
            type: "character varying(864)",
            maxLength: 864,
            nullable: false,
            oldClrType: typeof(string),
            oldType: "character varying(200)",
            oldMaxLength: 200);

        migrationBuilder.AlterColumn<string>(
            name: "external_account_ref",
            table: "accounts",
            type: "character varying(2064)",
            maxLength: 2064,
            nullable: true,
            oldClrType: typeof(string),
            oldType: "character varying(500)",
            oldMaxLength: 500,
            oldNullable: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        // Deliberately empty: narrowing the columns again could truncate or reject sealed values, and a wider column is harmless.
    }
}
