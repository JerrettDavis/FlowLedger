using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace FlowLedger.Infrastructure.TenantDirectory.Migrations;

/// <inheritdoc />
internal partial class AddBilling : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "billing_customers",
            schema: "directory",
            columns: table => new
            {
                stripe_customer_id = table.Column<string>(type: "text", nullable: false),
                tenant_ref = table.Column<Guid>(type: "uuid", nullable: false),
                created_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_billing_customers", x => x.stripe_customer_id);
                table.ForeignKey(
                    name: "FK_billing_customers_tenants_tenant_ref",
                    column: x => x.tenant_ref,
                    principalSchema: "directory",
                    principalTable: "tenants",
                    principalColumn: "tenant_ref",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateTable(
            name: "billing_events",
            schema: "directory",
            columns: table => new
            {
                event_id = table.Column<string>(type: "text", nullable: false),
                event_type = table.Column<string>(type: "text", nullable: false),
                tenant_ref = table.Column<Guid>(type: "uuid", nullable: false),
                outcome = table.Column<string>(type: "text", nullable: false),
                received_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_billing_events", x => x.event_id);
                table.ForeignKey(
                    name: "FK_billing_events_tenants_tenant_ref",
                    column: x => x.tenant_ref,
                    principalSchema: "directory",
                    principalTable: "tenants",
                    principalColumn: "tenant_ref",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateTable(
            name: "licences",
            schema: "directory",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                tenant_ref = table.Column<Guid>(type: "uuid", nullable: false),
                stripe_subscription_id = table.Column<string>(type: "text", nullable: false),
                period_start = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                period_end = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                source_event_id = table.Column<string>(type: "text", nullable: false),
                created_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_licences", x => x.id);
                table.ForeignKey(
                    name: "FK_licences_tenants_tenant_ref",
                    column: x => x.tenant_ref,
                    principalSchema: "directory",
                    principalTable: "tenants",
                    principalColumn: "tenant_ref",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateTable(
            name: "subscriptions",
            schema: "directory",
            columns: table => new
            {
                stripe_subscription_id = table.Column<string>(type: "text", nullable: false),
                tenant_ref = table.Column<Guid>(type: "uuid", nullable: false),
                stripe_customer_id = table.Column<string>(type: "text", nullable: false),
                status = table.Column<string>(type: "text", nullable: false),
                add_on_ids = table.Column<string[]>(type: "text[]", nullable: false),
                connectivity = table.Column<bool>(type: "boolean", nullable: false),
                period_start = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                period_end = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                ended_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                last_event_created = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                updated_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_subscriptions", x => x.stripe_subscription_id);
                table.ForeignKey(
                    name: "FK_subscriptions_tenants_tenant_ref",
                    column: x => x.tenant_ref,
                    principalSchema: "directory",
                    principalTable: "tenants",
                    principalColumn: "tenant_ref",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateIndex(
            name: "ux_directory_billing_customers_tenant",
            schema: "directory",
            table: "billing_customers",
            column: "tenant_ref",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "ix_directory_billing_events_tenant",
            schema: "directory",
            table: "billing_events",
            column: "tenant_ref");

        migrationBuilder.CreateIndex(
            name: "ix_directory_licences_tenant",
            schema: "directory",
            table: "licences",
            column: "tenant_ref");

        migrationBuilder.CreateIndex(
            name: "ux_directory_licences_subscription_start",
            schema: "directory",
            table: "licences",
            columns: ["stripe_subscription_id", "period_start"],
            unique: true);

        migrationBuilder.CreateIndex(
            name: "ix_directory_subscriptions_tenant",
            schema: "directory",
            table: "subscriptions",
            column: "tenant_ref");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "billing_customers",
            schema: "directory");

        migrationBuilder.DropTable(
            name: "billing_events",
            schema: "directory");

        migrationBuilder.DropTable(
            name: "licences",
            schema: "directory");

        migrationBuilder.DropTable(
            name: "subscriptions",
            schema: "directory");
    }
}
