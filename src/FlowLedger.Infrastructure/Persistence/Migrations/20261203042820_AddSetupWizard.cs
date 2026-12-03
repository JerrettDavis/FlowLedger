using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace FlowLedger.Infrastructure.Persistence.Migrations;

/// <summary>
/// Operator setup wizard (#297): <c>setup_steps</c> (per-step status, last verified, last error) and <c>setup_values</c> (one row per configuration key;
/// secrets sealed with SecretBox v2). Both are host-wide, additive, and empty until the operator uses the wizard.
/// </summary>
internal partial class AddSetupWizard : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "setup_steps",
            columns: table => new
            {
                step_id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                status = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                last_verified_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                last_error = table.Column<string>(type: "character varying(600)", maxLength: 600, nullable: true),
                updated_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_setup_steps", x => x.step_id);
            });

        migrationBuilder.CreateTable(
            name: "setup_values",
            columns: table => new
            {
                config_key = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                step_id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                value = table.Column<string>(type: "text", nullable: false),
                is_secret = table.Column<bool>(type: "boolean", nullable: false),
                updated_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_setup_values", x => x.config_key);
            });

        migrationBuilder.CreateIndex(
            name: "ix_setup_values_step",
            table: "setup_values",
            column: "step_id");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "setup_steps");

        migrationBuilder.DropTable(
            name: "setup_values");
    }
}
