-- GENERATED from the EF model by RowLevelSecuritySql (ADR 0023 P3): disables row-level security. Do not edit by hand.
-- Regenerate: FLOWLEDGER_REGENERATE_RLS=1 dotnet test tests/FlowLedger.Infrastructure.Tests --filter RowLevelSecurityArchitectureTests
-- Operator rollback: run as the table owner (the migration role) BEFORE setting TenantProtection:RowLevelSecurity=false. Idempotent.

DROP POLICY IF EXISTS flowledger_tenant_isolation ON "public"."account_balance_snapshots";
ALTER TABLE "public"."account_balance_snapshots" NO FORCE ROW LEVEL SECURITY;
ALTER TABLE "public"."account_balance_snapshots" DISABLE ROW LEVEL SECURITY;

DROP POLICY IF EXISTS flowledger_tenant_isolation ON "public"."account_connector_links";
ALTER TABLE "public"."account_connector_links" NO FORCE ROW LEVEL SECURITY;
ALTER TABLE "public"."account_connector_links" DISABLE ROW LEVEL SECURITY;

DROP POLICY IF EXISTS flowledger_tenant_isolation ON "public"."account_rates";
ALTER TABLE "public"."account_rates" NO FORCE ROW LEVEL SECURITY;
ALTER TABLE "public"."account_rates" DISABLE ROW LEVEL SECURITY;

DROP POLICY IF EXISTS flowledger_tenant_isolation ON "public"."accounts";
ALTER TABLE "public"."accounts" NO FORCE ROW LEVEL SECURITY;
ALTER TABLE "public"."accounts" DISABLE ROW LEVEL SECURITY;

DROP POLICY IF EXISTS flowledger_tenant_isolation ON "public"."assets";
ALTER TABLE "public"."assets" NO FORCE ROW LEVEL SECURITY;
ALTER TABLE "public"."assets" DISABLE ROW LEVEL SECURITY;

DROP POLICY IF EXISTS flowledger_tenant_isolation ON "public"."budgets";
ALTER TABLE "public"."budgets" NO FORCE ROW LEVEL SECURITY;
ALTER TABLE "public"."budgets" DISABLE ROW LEVEL SECURITY;

DROP POLICY IF EXISTS flowledger_tenant_isolation ON "public"."categories";
ALTER TABLE "public"."categories" NO FORCE ROW LEVEL SECURITY;
ALTER TABLE "public"."categories" DISABLE ROW LEVEL SECURITY;

DROP POLICY IF EXISTS flowledger_tenant_isolation ON "public"."category_rules";
ALTER TABLE "public"."category_rules" NO FORCE ROW LEVEL SECURITY;
ALTER TABLE "public"."category_rules" DISABLE ROW LEVEL SECURITY;

DROP POLICY IF EXISTS flowledger_tenant_isolation ON "public"."connector_provider_accounts";
ALTER TABLE "public"."connector_provider_accounts" NO FORCE ROW LEVEL SECURITY;
ALTER TABLE "public"."connector_provider_accounts" DISABLE ROW LEVEL SECURITY;

DROP POLICY IF EXISTS flowledger_tenant_isolation ON "public"."duplicate_dismissals";
ALTER TABLE "public"."duplicate_dismissals" NO FORCE ROW LEVEL SECURITY;
ALTER TABLE "public"."duplicate_dismissals" DISABLE ROW LEVEL SECURITY;

DROP POLICY IF EXISTS flowledger_tenant_isolation ON "public"."external_links";
ALTER TABLE "public"."external_links" NO FORCE ROW LEVEL SECURITY;
ALTER TABLE "public"."external_links" DISABLE ROW LEVEL SECURITY;

DROP POLICY IF EXISTS flowledger_tenant_isolation ON "public"."home_assistant_sent";
ALTER TABLE "public"."home_assistant_sent" NO FORCE ROW LEVEL SECURITY;
ALTER TABLE "public"."home_assistant_sent" DISABLE ROW LEVEL SECURITY;

DROP POLICY IF EXISTS flowledger_tenant_isolation ON "public"."home_assistant_settings";
ALTER TABLE "public"."home_assistant_settings" NO FORCE ROW LEVEL SECURITY;
ALTER TABLE "public"."home_assistant_settings" DISABLE ROW LEVEL SECURITY;

DROP POLICY IF EXISTS flowledger_tenant_isolation ON "public"."integration_deliveries";
ALTER TABLE "public"."integration_deliveries" NO FORCE ROW LEVEL SECURITY;
ALTER TABLE "public"."integration_deliveries" DISABLE ROW LEVEL SECURITY;

DROP POLICY IF EXISTS flowledger_tenant_isolation ON "public"."integration_host_requests";
ALTER TABLE "public"."integration_host_requests" NO FORCE ROW LEVEL SECURITY;
ALTER TABLE "public"."integration_host_requests" DISABLE ROW LEVEL SECURITY;

DROP POLICY IF EXISTS flowledger_tenant_isolation ON "public"."integrations";
ALTER TABLE "public"."integrations" NO FORCE ROW LEVEL SECURITY;
ALTER TABLE "public"."integrations" DISABLE ROW LEVEL SECURITY;

DROP POLICY IF EXISTS flowledger_tenant_isolation ON "public"."merchant_aliases";
ALTER TABLE "public"."merchant_aliases" NO FORCE ROW LEVEL SECURITY;
ALTER TABLE "public"."merchant_aliases" DISABLE ROW LEVEL SECURITY;

DROP POLICY IF EXISTS flowledger_tenant_isolation ON "public"."merged_transactions";
ALTER TABLE "public"."merged_transactions" NO FORCE ROW LEVEL SECURITY;
ALTER TABLE "public"."merged_transactions" DISABLE ROW LEVEL SECURITY;

DROP POLICY IF EXISTS flowledger_tenant_isolation ON "public"."outbox_messages";
ALTER TABLE "public"."outbox_messages" NO FORCE ROW LEVEL SECURITY;
ALTER TABLE "public"."outbox_messages" DISABLE ROW LEVEL SECURITY;

DROP POLICY IF EXISTS flowledger_tenant_isolation ON "public"."provider_connections";
ALTER TABLE "public"."provider_connections" NO FORCE ROW LEVEL SECURITY;
ALTER TABLE "public"."provider_connections" DISABLE ROW LEVEL SECURITY;

DROP POLICY IF EXISTS flowledger_tenant_isolation ON "public"."quickbooks_links";
ALTER TABLE "public"."quickbooks_links" NO FORCE ROW LEVEL SECURITY;
ALTER TABLE "public"."quickbooks_links" DISABLE ROW LEVEL SECURITY;

DROP POLICY IF EXISTS flowledger_tenant_isolation ON "public"."recurring_dismissals";
ALTER TABLE "public"."recurring_dismissals" NO FORCE ROW LEVEL SECURITY;
ALTER TABLE "public"."recurring_dismissals" DISABLE ROW LEVEL SECURITY;

DROP POLICY IF EXISTS flowledger_tenant_isolation ON "public"."recurring_flows";
ALTER TABLE "public"."recurring_flows" NO FORCE ROW LEVEL SECURITY;
ALTER TABLE "public"."recurring_flows" DISABLE ROW LEVEL SECURITY;

DROP POLICY IF EXISTS flowledger_tenant_isolation ON "public"."saved_reports";
ALTER TABLE "public"."saved_reports" NO FORCE ROW LEVEL SECURITY;
ALTER TABLE "public"."saved_reports" DISABLE ROW LEVEL SECURITY;

DROP POLICY IF EXISTS flowledger_tenant_isolation ON "public"."savings_goals";
ALTER TABLE "public"."savings_goals" NO FORCE ROW LEVEL SECURITY;
ALTER TABLE "public"."savings_goals" DISABLE ROW LEVEL SECURITY;

DROP POLICY IF EXISTS flowledger_tenant_isolation ON "public"."sheet_bills";
ALTER TABLE "public"."sheet_bills" NO FORCE ROW LEVEL SECURITY;
ALTER TABLE "public"."sheet_bills" DISABLE ROW LEVEL SECURITY;

DROP POLICY IF EXISTS flowledger_tenant_isolation ON "public"."sheet_payments";
ALTER TABLE "public"."sheet_payments" NO FORCE ROW LEVEL SECURITY;
ALTER TABLE "public"."sheet_payments" DISABLE ROW LEVEL SECURITY;

DROP POLICY IF EXISTS flowledger_tenant_isolation ON "public"."suspicious_dismissals";
ALTER TABLE "public"."suspicious_dismissals" NO FORCE ROW LEVEL SECURITY;
ALTER TABLE "public"."suspicious_dismissals" DISABLE ROW LEVEL SECURITY;

DROP POLICY IF EXISTS flowledger_tenant_isolation ON "public"."sync_cursors";
ALTER TABLE "public"."sync_cursors" NO FORCE ROW LEVEL SECURITY;
ALTER TABLE "public"."sync_cursors" DISABLE ROW LEVEL SECURITY;

DROP POLICY IF EXISTS flowledger_tenant_isolation ON "public"."tax_profiles";
ALTER TABLE "public"."tax_profiles" NO FORCE ROW LEVEL SECURITY;
ALTER TABLE "public"."tax_profiles" DISABLE ROW LEVEL SECURITY;

DROP POLICY IF EXISTS flowledger_tenant_isolation ON "public"."transactions";
ALTER TABLE "public"."transactions" NO FORCE ROW LEVEL SECURITY;
ALTER TABLE "public"."transactions" DISABLE ROW LEVEL SECURITY;
