using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace FlowLedger.Identity.Migrations;

/// <inheritdoc />
public partial class AddSignupThrottleHits : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "signup_throttle_hits",
            schema: "identity",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                Key = table.Column<string>(type: "character varying(70)", maxLength: 70, nullable: false),
                At = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_signup_throttle_hits", x => x.Id);
            });

        migrationBuilder.CreateIndex(
            name: "IX_signup_throttle_hits_At",
            schema: "identity",
            table: "signup_throttle_hits",
            column: "At");

        migrationBuilder.CreateIndex(
            name: "IX_signup_throttle_hits_Key_At",
            schema: "identity",
            table: "signup_throttle_hits",
            columns: new[] { "Key", "At" });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "signup_throttle_hits",
            schema: "identity");
    }
}
