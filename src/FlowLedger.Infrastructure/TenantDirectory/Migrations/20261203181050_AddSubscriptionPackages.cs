using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace FlowLedger.Infrastructure.TenantDirectory.Migrations;

/// <inheritdoc />
internal partial class AddSubscriptionPackages : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<bool>(
            name: "has_base_plan",
            schema: "directory",
            table: "subscriptions",
            type: "boolean",
            nullable: false,
            defaultValue: true);

        migrationBuilder.AddColumn<string[]>(
            name: "package_ids",
            schema: "directory",
            table: "subscriptions",
            type: "text[]",
            nullable: false,
            defaultValue: Array.Empty<string>());
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "has_base_plan",
            schema: "directory",
            table: "subscriptions");

        migrationBuilder.DropColumn(
            name: "package_ids",
            schema: "directory",
            table: "subscriptions");
    }
}
