using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace FlowLedger.Infrastructure.Persistence.Migrations;

/// <summary>
/// Deepens the saved tax profile: a typical yearly dependent-care cost, last year's AGI (110% safe-harbor test), and optional expected
/// annual income and withholding so an estimate does not have to guess gross pay from take-home deposits.
/// </summary>
internal partial class AddTaxProfileDepth : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<decimal>(
            name: "dependent_care_expenses",
            table: "tax_profiles",
            type: "numeric(18,2)",
            precision: 18,
            scale: 2,
            nullable: false,
            defaultValue: 0m);

        migrationBuilder.AddColumn<decimal>(
            name: "prior_year_agi",
            table: "tax_profiles",
            type: "numeric(18,2)",
            precision: 18,
            scale: 2,
            nullable: true);

        migrationBuilder.AddColumn<decimal>(
            name: "expected_wages",
            table: "tax_profiles",
            type: "numeric(18,2)",
            precision: 18,
            scale: 2,
            nullable: true);

        migrationBuilder.AddColumn<decimal>(
            name: "expected_pre_tax_retirement",
            table: "tax_profiles",
            type: "numeric(18,2)",
            precision: 18,
            scale: 2,
            nullable: true);

        migrationBuilder.AddColumn<decimal>(
            name: "expected_self_employment_profit",
            table: "tax_profiles",
            type: "numeric(18,2)",
            precision: 18,
            scale: 2,
            nullable: true);

        migrationBuilder.AddColumn<decimal>(
            name: "expected_other_income",
            table: "tax_profiles",
            type: "numeric(18,2)",
            precision: 18,
            scale: 2,
            nullable: true);

        migrationBuilder.AddColumn<decimal>(
            name: "expected_federal_withholding",
            table: "tax_profiles",
            type: "numeric(18,2)",
            precision: 18,
            scale: 2,
            nullable: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "dependent_care_expenses",
            table: "tax_profiles");

        migrationBuilder.DropColumn(
            name: "prior_year_agi",
            table: "tax_profiles");

        migrationBuilder.DropColumn(
            name: "expected_wages",
            table: "tax_profiles");

        migrationBuilder.DropColumn(
            name: "expected_pre_tax_retirement",
            table: "tax_profiles");

        migrationBuilder.DropColumn(
            name: "expected_self_employment_profit",
            table: "tax_profiles");

        migrationBuilder.DropColumn(
            name: "expected_other_income",
            table: "tax_profiles");

        migrationBuilder.DropColumn(
            name: "expected_federal_withholding",
            table: "tax_profiles");
    }
}
