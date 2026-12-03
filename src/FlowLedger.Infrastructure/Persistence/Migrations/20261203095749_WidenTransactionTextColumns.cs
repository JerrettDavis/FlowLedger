using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace FlowLedger.Infrastructure.Persistence.Migrations;

/// <summary>
/// ADR 0023 P4 / issue #296: widens the transaction text columns that can hold an envelope (<c>e1:{version}:base64</c>, at most 4 characters per
/// plaintext character plus 64) so a sealed value always fits. Widening a varchar is metadata-only in Postgres (no rewrite); existing values and
/// behaviour with <c>TenantProtection:TransactionTextEncryption</c> off are unchanged. The merge snapshot is already unbounded text.
/// </summary>
internal partial class WidenTransactionTextColumns : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AlterColumn<string>(
            name: "tags",
            table: "transactions",
            type: "character varying(2064)",
            maxLength: 2064,
            nullable: true,
            oldClrType: typeof(string),
            oldType: "character varying(500)",
            oldMaxLength: 500,
            oldNullable: true);

        migrationBuilder.AlterColumn<string>(
            name: "suggested_name",
            table: "transactions",
            type: "character varying(1264)",
            maxLength: 1264,
            nullable: true,
            oldClrType: typeof(string),
            oldType: "character varying(300)",
            oldMaxLength: 300,
            oldNullable: true);

        migrationBuilder.AlterColumn<string>(
            name: "notes",
            table: "transactions",
            type: "character varying(8064)",
            maxLength: 8064,
            nullable: true,
            oldClrType: typeof(string),
            oldType: "character varying(2000)",
            oldMaxLength: 2000,
            oldNullable: true);

        migrationBuilder.AlterColumn<string>(
            name: "merchant_name",
            table: "transactions",
            type: "character varying(1264)",
            maxLength: 1264,
            nullable: true,
            oldClrType: typeof(string),
            oldType: "character varying(300)",
            oldMaxLength: 300,
            oldNullable: true);

        migrationBuilder.AlterColumn<string>(
            name: "description",
            table: "transactions",
            type: "character varying(2064)",
            maxLength: 2064,
            nullable: false,
            oldClrType: typeof(string),
            oldType: "character varying(500)",
            oldMaxLength: 500);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        // Intentionally empty: narrowing the columns could truncate sealed values. Same policy as WidenEncryptedColumns.
    }
}
