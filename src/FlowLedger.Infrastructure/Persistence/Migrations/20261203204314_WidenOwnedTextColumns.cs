using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace FlowLedger.Infrastructure.Persistence.Migrations;

/// <summary>
/// ADR 0023 P4 / issue #310: widens the owned-row text columns that can hold an envelope (<c>e1:{version}:base64</c>, at most 4 characters per plaintext
/// character plus 64) so a sealed value always fits: <c>transaction_splits.notes</c> and <c>asset_valuations.note</c>. Widening a varchar is metadata-only
/// in Postgres (no rewrite); existing values and behaviour with <c>TenantProtection:OwnedTextEncryption</c> off are unchanged.
/// </summary>
internal partial class WidenOwnedTextColumns : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AlterColumn<string>(
            name: "notes",
            table: "transaction_splits",
            type: "character varying(8064)",
            maxLength: 8064,
            nullable: true,
            oldClrType: typeof(string),
            oldType: "character varying(2000)",
            oldMaxLength: 2000,
            oldNullable: true);
        migrationBuilder.AlterColumn<string>(
            name: "note",
            table: "asset_valuations",
            type: "character varying(4064)",
            maxLength: 4064,
            nullable: true,
            oldClrType: typeof(string),
            oldType: "character varying(1000)",
            oldMaxLength: 1000,
            oldNullable: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        // Intentionally empty: narrowing the columns could truncate sealed values. Same policy as WidenTransactionTextColumns.
    }
}
