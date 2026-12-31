-- GENERATED from the EF model by RowLevelSecuritySql (ADR 0023 P3). Do not edit by hand.
-- Regenerate: FLOWLEDGER_REGENERATE_RLS=1 dotnet test tests/FlowLedger.Infrastructure.Tests --filter RowLevelSecurityArchitectureTests
-- Idempotent: safe to re-run after every migration. Needs the table owner (the migration role).

ALTER TABLE "public"."account_balance_snapshots" ENABLE ROW LEVEL SECURITY;
ALTER TABLE "public"."account_balance_snapshots" FORCE ROW LEVEL SECURITY;
DROP POLICY IF EXISTS flowledger_tenant_isolation ON "public"."account_balance_snapshots";
CREATE POLICY flowledger_tenant_isolation ON "public"."account_balance_snapshots" AS PERMISSIVE FOR ALL USING ("tenant_id" = nullif(current_setting('app.tenant_id', true), '')::uuid OR current_setting('app.unscoped', true) = 'on') WITH CHECK ("tenant_id" = nullif(current_setting('app.tenant_id', true), '')::uuid OR current_setting('app.unscoped', true) = 'on');

ALTER TABLE "public"."account_connector_links" ENABLE ROW LEVEL SECURITY;
ALTER TABLE "public"."account_connector_links" FORCE ROW LEVEL SECURITY;
DROP POLICY IF EXISTS flowledger_tenant_isolation ON "public"."account_connector_links";
CREATE POLICY flowledger_tenant_isolation ON "public"."account_connector_links" AS PERMISSIVE FOR ALL USING ("tenant_id" = nullif(current_setting('app.tenant_id', true), '')::uuid OR current_setting('app.unscoped', true) = 'on') WITH CHECK ("tenant_id" = nullif(current_setting('app.tenant_id', true), '')::uuid OR current_setting('app.unscoped', true) = 'on');

ALTER TABLE "public"."account_rates" ENABLE ROW LEVEL SECURITY;
ALTER TABLE "public"."account_rates" FORCE ROW LEVEL SECURITY;
DROP POLICY IF EXISTS flowledger_tenant_isolation ON "public"."account_rates";
CREATE POLICY flowledger_tenant_isolation ON "public"."account_rates" AS PERMISSIVE FOR ALL USING ("tenant_id" = nullif(current_setting('app.tenant_id', true), '')::uuid OR current_setting('app.unscoped', true) = 'on') WITH CHECK ("tenant_id" = nullif(current_setting('app.tenant_id', true), '')::uuid OR current_setting('app.unscoped', true) = 'on');

ALTER TABLE "public"."accounts" ENABLE ROW LEVEL SECURITY;
ALTER TABLE "public"."accounts" FORCE ROW LEVEL SECURITY;
DROP POLICY IF EXISTS flowledger_tenant_isolation ON "public"."accounts";
CREATE POLICY flowledger_tenant_isolation ON "public"."accounts" AS PERMISSIVE FOR ALL USING ("tenant_id" = nullif(current_setting('app.tenant_id', true), '')::uuid OR current_setting('app.unscoped', true) = 'on') WITH CHECK ("tenant_id" = nullif(current_setting('app.tenant_id', true), '')::uuid OR current_setting('app.unscoped', true) = 'on');

ALTER TABLE "public"."assets" ENABLE ROW LEVEL SECURITY;
ALTER TABLE "public"."assets" FORCE ROW LEVEL SECURITY;
DROP POLICY IF EXISTS flowledger_tenant_isolation ON "public"."assets";
CREATE POLICY flowledger_tenant_isolation ON "public"."assets" AS PERMISSIVE FOR ALL USING ("tenant_id" = nullif(current_setting('app.tenant_id', true), '')::uuid OR current_setting('app.unscoped', true) = 'on') WITH CHECK ("tenant_id" = nullif(current_setting('app.tenant_id', true), '')::uuid OR current_setting('app.unscoped', true) = 'on');

ALTER TABLE "public"."budgets" ENABLE ROW LEVEL SECURITY;
ALTER TABLE "public"."budgets" FORCE ROW LEVEL SECURITY;
DROP POLICY IF EXISTS flowledger_tenant_isolation ON "public"."budgets";
CREATE POLICY flowledger_tenant_isolation ON "public"."budgets" AS PERMISSIVE FOR ALL USING ("tenant_id" = nullif(current_setting('app.tenant_id', true), '')::uuid OR current_setting('app.unscoped', true) = 'on') WITH CHECK ("tenant_id" = nullif(current_setting('app.tenant_id', true), '')::uuid OR current_setting('app.unscoped', true) = 'on');

ALTER TABLE "public"."categories" ENABLE ROW LEVEL SECURITY;
ALTER TABLE "public"."categories" FORCE ROW LEVEL SECURITY;
DROP POLICY IF EXISTS flowledger_tenant_isolation ON "public"."categories";
CREATE POLICY flowledger_tenant_isolation ON "public"."categories" AS PERMISSIVE FOR ALL USING ("tenant_id" = nullif(current_setting('app.tenant_id', true), '')::uuid OR current_setting('app.unscoped', true) = 'on') WITH CHECK ("tenant_id" = nullif(current_setting('app.tenant_id', true), '')::uuid OR current_setting('app.unscoped', true) = 'on');

ALTER TABLE "public"."category_rules" ENABLE ROW LEVEL SECURITY;
ALTER TABLE "public"."category_rules" FORCE ROW LEVEL SECURITY;
DROP POLICY IF EXISTS flowledger_tenant_isolation ON "public"."category_rules";
CREATE POLICY flowledger_tenant_isolation ON "public"."category_rules" AS PERMISSIVE FOR ALL USING ("tenant_id" = nullif(current_setting('app.tenant_id', true), '')::uuid OR current_setting('app.unscoped', true) = 'on') WITH CHECK ("tenant_id" = nullif(current_setting('app.tenant_id', true), '')::uuid OR current_setting('app.unscoped', true) = 'on');

ALTER TABLE "public"."connector_provider_accounts" ENABLE ROW LEVEL SECURITY;
ALTER TABLE "public"."connector_provider_accounts" FORCE ROW LEVEL SECURITY;
DROP POLICY IF EXISTS flowledger_tenant_isolation ON "public"."connector_provider_accounts";
CREATE POLICY flowledger_tenant_isolation ON "public"."connector_provider_accounts" AS PERMISSIVE FOR ALL USING ("tenant_id" = nullif(current_setting('app.tenant_id', true), '')::uuid OR current_setting('app.unscoped', true) = 'on') WITH CHECK ("tenant_id" = nullif(current_setting('app.tenant_id', true), '')::uuid OR current_setting('app.unscoped', true) = 'on');

ALTER TABLE "public"."duplicate_dismissals" ENABLE ROW LEVEL SECURITY;
ALTER TABLE "public"."duplicate_dismissals" FORCE ROW LEVEL SECURITY;
DROP POLICY IF EXISTS flowledger_tenant_isolation ON "public"."duplicate_dismissals";
CREATE POLICY flowledger_tenant_isolation ON "public"."duplicate_dismissals" AS PERMISSIVE FOR ALL USING ("tenant_id" = nullif(current_setting('app.tenant_id', true), '')::uuid OR current_setting('app.unscoped', true) = 'on') WITH CHECK ("tenant_id" = nullif(current_setting('app.tenant_id', true), '')::uuid OR current_setting('app.unscoped', true) = 'on');

ALTER TABLE "public"."external_links" ENABLE ROW LEVEL SECURITY;
ALTER TABLE "public"."external_links" FORCE ROW LEVEL SECURITY;
DROP POLICY IF EXISTS flowledger_tenant_isolation ON "public"."external_links";
CREATE POLICY flowledger_tenant_isolation ON "public"."external_links" AS PERMISSIVE FOR ALL USING ("tenant_id" = nullif(current_setting('app.tenant_id', true), '')::uuid OR current_setting('app.unscoped', true) = 'on') WITH CHECK ("tenant_id" = nullif(current_setting('app.tenant_id', true), '')::uuid OR current_setting('app.unscoped', true) = 'on');

ALTER TABLE "public"."home_assistant_sent" ENABLE ROW LEVEL SECURITY;
ALTER TABLE "public"."home_assistant_sent" FORCE ROW LEVEL SECURITY;
DROP POLICY IF EXISTS flowledger_tenant_isolation ON "public"."home_assistant_sent";
CREATE POLICY flowledger_tenant_isolation ON "public"."home_assistant_sent" AS PERMISSIVE FOR ALL USING ("tenant_id" = nullif(current_setting('app.tenant_id', true), '')::uuid OR current_setting('app.unscoped', true) = 'on') WITH CHECK ("tenant_id" = nullif(current_setting('app.tenant_id', true), '')::uuid OR current_setting('app.unscoped', true) = 'on');

ALTER TABLE "public"."home_assistant_settings" ENABLE ROW LEVEL SECURITY;
ALTER TABLE "public"."home_assistant_settings" FORCE ROW LEVEL SECURITY;
DROP POLICY IF EXISTS flowledger_tenant_isolation ON "public"."home_assistant_settings";
CREATE POLICY flowledger_tenant_isolation ON "public"."home_assistant_settings" AS PERMISSIVE FOR ALL USING ("tenant_id" = nullif(current_setting('app.tenant_id', true), '')::uuid OR current_setting('app.unscoped', true) = 'on') WITH CHECK ("tenant_id" = nullif(current_setting('app.tenant_id', true), '')::uuid OR current_setting('app.unscoped', true) = 'on');

ALTER TABLE "public"."integration_deliveries" ENABLE ROW LEVEL SECURITY;
ALTER TABLE "public"."integration_deliveries" FORCE ROW LEVEL SECURITY;
DROP POLICY IF EXISTS flowledger_tenant_isolation ON "public"."integration_deliveries";
CREATE POLICY flowledger_tenant_isolation ON "public"."integration_deliveries" AS PERMISSIVE FOR ALL USING ("tenant_id" = nullif(current_setting('app.tenant_id', true), '')::uuid OR current_setting('app.unscoped', true) = 'on') WITH CHECK ("tenant_id" = nullif(current_setting('app.tenant_id', true), '')::uuid OR current_setting('app.unscoped', true) = 'on');

ALTER TABLE "public"."integration_host_requests" ENABLE ROW LEVEL SECURITY;
ALTER TABLE "public"."integration_host_requests" FORCE ROW LEVEL SECURITY;
DROP POLICY IF EXISTS flowledger_tenant_isolation ON "public"."integration_host_requests";
CREATE POLICY flowledger_tenant_isolation ON "public"."integration_host_requests" AS PERMISSIVE FOR ALL USING ("tenant_id" = nullif(current_setting('app.tenant_id', true), '')::uuid OR current_setting('app.unscoped', true) = 'on') WITH CHECK ("tenant_id" = nullif(current_setting('app.tenant_id', true), '')::uuid OR current_setting('app.unscoped', true) = 'on');

ALTER TABLE "public"."integrations" ENABLE ROW LEVEL SECURITY;
ALTER TABLE "public"."integrations" FORCE ROW LEVEL SECURITY;
DROP POLICY IF EXISTS flowledger_tenant_isolation ON "public"."integrations";
CREATE POLICY flowledger_tenant_isolation ON "public"."integrations" AS PERMISSIVE FOR ALL USING ("tenant_id" = nullif(current_setting('app.tenant_id', true), '')::uuid OR current_setting('app.unscoped', true) = 'on') WITH CHECK ("tenant_id" = nullif(current_setting('app.tenant_id', true), '')::uuid OR current_setting('app.unscoped', true) = 'on');

ALTER TABLE "public"."merchant_aliases" ENABLE ROW LEVEL SECURITY;
ALTER TABLE "public"."merchant_aliases" FORCE ROW LEVEL SECURITY;
DROP POLICY IF EXISTS flowledger_tenant_isolation ON "public"."merchant_aliases";
CREATE POLICY flowledger_tenant_isolation ON "public"."merchant_aliases" AS PERMISSIVE FOR ALL USING ("tenant_id" = nullif(current_setting('app.tenant_id', true), '')::uuid OR current_setting('app.unscoped', true) = 'on') WITH CHECK ("tenant_id" = nullif(current_setting('app.tenant_id', true), '')::uuid OR current_setting('app.unscoped', true) = 'on');

ALTER TABLE "public"."merged_transactions" ENABLE ROW LEVEL SECURITY;
ALTER TABLE "public"."merged_transactions" FORCE ROW LEVEL SECURITY;
DROP POLICY IF EXISTS flowledger_tenant_isolation ON "public"."merged_transactions";
CREATE POLICY flowledger_tenant_isolation ON "public"."merged_transactions" AS PERMISSIVE FOR ALL USING ("tenant_id" = nullif(current_setting('app.tenant_id', true), '')::uuid OR current_setting('app.unscoped', true) = 'on') WITH CHECK ("tenant_id" = nullif(current_setting('app.tenant_id', true), '')::uuid OR current_setting('app.unscoped', true) = 'on');

ALTER TABLE "public"."outbox_messages" ENABLE ROW LEVEL SECURITY;
ALTER TABLE "public"."outbox_messages" FORCE ROW LEVEL SECURITY;
DROP POLICY IF EXISTS flowledger_tenant_isolation ON "public"."outbox_messages";
CREATE POLICY flowledger_tenant_isolation ON "public"."outbox_messages" AS PERMISSIVE FOR ALL USING ("tenant_id" = nullif(current_setting('app.tenant_id', true), '')::uuid OR current_setting('app.unscoped', true) = 'on') WITH CHECK ("tenant_id" = nullif(current_setting('app.tenant_id', true), '')::uuid OR current_setting('app.unscoped', true) = 'on');

ALTER TABLE "public"."provider_connections" ENABLE ROW LEVEL SECURITY;
ALTER TABLE "public"."provider_connections" FORCE ROW LEVEL SECURITY;
DROP POLICY IF EXISTS flowledger_tenant_isolation ON "public"."provider_connections";
CREATE POLICY flowledger_tenant_isolation ON "public"."provider_connections" AS PERMISSIVE FOR ALL USING ("tenant_id" = nullif(current_setting('app.tenant_id', true), '')::uuid OR current_setting('app.unscoped', true) = 'on') WITH CHECK ("tenant_id" = nullif(current_setting('app.tenant_id', true), '')::uuid OR current_setting('app.unscoped', true) = 'on');

ALTER TABLE "public"."quickbooks_links" ENABLE ROW LEVEL SECURITY;
ALTER TABLE "public"."quickbooks_links" FORCE ROW LEVEL SECURITY;
DROP POLICY IF EXISTS flowledger_tenant_isolation ON "public"."quickbooks_links";
CREATE POLICY flowledger_tenant_isolation ON "public"."quickbooks_links" AS PERMISSIVE FOR ALL USING ("tenant_id" = nullif(current_setting('app.tenant_id', true), '')::uuid OR current_setting('app.unscoped', true) = 'on') WITH CHECK ("tenant_id" = nullif(current_setting('app.tenant_id', true), '')::uuid OR current_setting('app.unscoped', true) = 'on');

ALTER TABLE "public"."recurring_dismissals" ENABLE ROW LEVEL SECURITY;
ALTER TABLE "public"."recurring_dismissals" FORCE ROW LEVEL SECURITY;
DROP POLICY IF EXISTS flowledger_tenant_isolation ON "public"."recurring_dismissals";
CREATE POLICY flowledger_tenant_isolation ON "public"."recurring_dismissals" AS PERMISSIVE FOR ALL USING ("tenant_id" = nullif(current_setting('app.tenant_id', true), '')::uuid OR current_setting('app.unscoped', true) = 'on') WITH CHECK ("tenant_id" = nullif(current_setting('app.tenant_id', true), '')::uuid OR current_setting('app.unscoped', true) = 'on');

ALTER TABLE "public"."recurring_flows" ENABLE ROW LEVEL SECURITY;
ALTER TABLE "public"."recurring_flows" FORCE ROW LEVEL SECURITY;
DROP POLICY IF EXISTS flowledger_tenant_isolation ON "public"."recurring_flows";
CREATE POLICY flowledger_tenant_isolation ON "public"."recurring_flows" AS PERMISSIVE FOR ALL USING ("tenant_id" = nullif(current_setting('app.tenant_id', true), '')::uuid OR current_setting('app.unscoped', true) = 'on') WITH CHECK ("tenant_id" = nullif(current_setting('app.tenant_id', true), '')::uuid OR current_setting('app.unscoped', true) = 'on');

ALTER TABLE "public"."saved_reports" ENABLE ROW LEVEL SECURITY;
ALTER TABLE "public"."saved_reports" FORCE ROW LEVEL SECURITY;
DROP POLICY IF EXISTS flowledger_tenant_isolation ON "public"."saved_reports";
CREATE POLICY flowledger_tenant_isolation ON "public"."saved_reports" AS PERMISSIVE FOR ALL USING ("tenant_id" = nullif(current_setting('app.tenant_id', true), '')::uuid OR current_setting('app.unscoped', true) = 'on') WITH CHECK ("tenant_id" = nullif(current_setting('app.tenant_id', true), '')::uuid OR current_setting('app.unscoped', true) = 'on');

ALTER TABLE "public"."savings_goals" ENABLE ROW LEVEL SECURITY;
ALTER TABLE "public"."savings_goals" FORCE ROW LEVEL SECURITY;
DROP POLICY IF EXISTS flowledger_tenant_isolation ON "public"."savings_goals";
CREATE POLICY flowledger_tenant_isolation ON "public"."savings_goals" AS PERMISSIVE FOR ALL USING ("tenant_id" = nullif(current_setting('app.tenant_id', true), '')::uuid OR current_setting('app.unscoped', true) = 'on') WITH CHECK ("tenant_id" = nullif(current_setting('app.tenant_id', true), '')::uuid OR current_setting('app.unscoped', true) = 'on');

ALTER TABLE "public"."sheet_bills" ENABLE ROW LEVEL SECURITY;
ALTER TABLE "public"."sheet_bills" FORCE ROW LEVEL SECURITY;
DROP POLICY IF EXISTS flowledger_tenant_isolation ON "public"."sheet_bills";
CREATE POLICY flowledger_tenant_isolation ON "public"."sheet_bills" AS PERMISSIVE FOR ALL USING ("tenant_id" = nullif(current_setting('app.tenant_id', true), '')::uuid OR current_setting('app.unscoped', true) = 'on') WITH CHECK ("tenant_id" = nullif(current_setting('app.tenant_id', true), '')::uuid OR current_setting('app.unscoped', true) = 'on');

ALTER TABLE "public"."sheet_payments" ENABLE ROW LEVEL SECURITY;
ALTER TABLE "public"."sheet_payments" FORCE ROW LEVEL SECURITY;
DROP POLICY IF EXISTS flowledger_tenant_isolation ON "public"."sheet_payments";
CREATE POLICY flowledger_tenant_isolation ON "public"."sheet_payments" AS PERMISSIVE FOR ALL USING ("tenant_id" = nullif(current_setting('app.tenant_id', true), '')::uuid OR current_setting('app.unscoped', true) = 'on') WITH CHECK ("tenant_id" = nullif(current_setting('app.tenant_id', true), '')::uuid OR current_setting('app.unscoped', true) = 'on');

ALTER TABLE "public"."suspicious_dismissals" ENABLE ROW LEVEL SECURITY;
ALTER TABLE "public"."suspicious_dismissals" FORCE ROW LEVEL SECURITY;
DROP POLICY IF EXISTS flowledger_tenant_isolation ON "public"."suspicious_dismissals";
CREATE POLICY flowledger_tenant_isolation ON "public"."suspicious_dismissals" AS PERMISSIVE FOR ALL USING ("tenant_id" = nullif(current_setting('app.tenant_id', true), '')::uuid OR current_setting('app.unscoped', true) = 'on') WITH CHECK ("tenant_id" = nullif(current_setting('app.tenant_id', true), '')::uuid OR current_setting('app.unscoped', true) = 'on');

ALTER TABLE "public"."sync_cursors" ENABLE ROW LEVEL SECURITY;
ALTER TABLE "public"."sync_cursors" FORCE ROW LEVEL SECURITY;
DROP POLICY IF EXISTS flowledger_tenant_isolation ON "public"."sync_cursors";
CREATE POLICY flowledger_tenant_isolation ON "public"."sync_cursors" AS PERMISSIVE FOR ALL USING ("tenant_id" = nullif(current_setting('app.tenant_id', true), '')::uuid OR current_setting('app.unscoped', true) = 'on') WITH CHECK ("tenant_id" = nullif(current_setting('app.tenant_id', true), '')::uuid OR current_setting('app.unscoped', true) = 'on');

ALTER TABLE "public"."tax_profiles" ENABLE ROW LEVEL SECURITY;
ALTER TABLE "public"."tax_profiles" FORCE ROW LEVEL SECURITY;
DROP POLICY IF EXISTS flowledger_tenant_isolation ON "public"."tax_profiles";
CREATE POLICY flowledger_tenant_isolation ON "public"."tax_profiles" AS PERMISSIVE FOR ALL USING ("tenant_id" = nullif(current_setting('app.tenant_id', true), '')::uuid OR current_setting('app.unscoped', true) = 'on') WITH CHECK ("tenant_id" = nullif(current_setting('app.tenant_id', true), '')::uuid OR current_setting('app.unscoped', true) = 'on');

ALTER TABLE "public"."transactions" ENABLE ROW LEVEL SECURITY;
ALTER TABLE "public"."transactions" FORCE ROW LEVEL SECURITY;
DROP POLICY IF EXISTS flowledger_tenant_isolation ON "public"."transactions";
CREATE POLICY flowledger_tenant_isolation ON "public"."transactions" AS PERMISSIVE FOR ALL USING ("tenant_id" = nullif(current_setting('app.tenant_id', true), '')::uuid OR current_setting('app.unscoped', true) = 'on') WITH CHECK ("tenant_id" = nullif(current_setting('app.tenant_id', true), '')::uuid OR current_setting('app.unscoped', true) = 'on');
