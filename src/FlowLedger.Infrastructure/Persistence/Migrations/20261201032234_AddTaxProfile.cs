using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace FlowLedger.Infrastructure.Persistence.Migrations;

/// <summary>One tax profile per tenant (filing status, state rate, children, 65+ count, prior-year tax). No identifiers are stored.</summary>
internal partial class AddTaxProfile : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "tax_profiles",
            columns: table => new
            {
                tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                filing_status = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                state_rate_percent = table.Column<decimal>(type: "numeric(5,2)", precision: 5, scale: 2, nullable: false),
                qualifying_children = table.Column<int>(type: "integer", nullable: false),
                age65_count = table.Column<int>(type: "integer", nullable: false),
                prior_year_total_tax = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: true),
                updated_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()"),
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_tax_profiles", x => x.tenant_id);
            });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "tax_profiles");
    }
}
