-- Rollback of ADR 0023 P3 row-level security: removes the policy, drops FORCE and disables RLS on every table that has it.
-- Equivalent to RowLevelSecuritySql.GenerateRollback, but needs no build. Run it as the table owner (the migration role),
-- AFTER pointing ConnectionStrings:flowledger back at a role that may see every row (or while the app is stopped),
-- and BEFORE setting TenantProtection:RowLevelSecurity=false (a forced policy hides every row from a NOBYPASSRLS role that sets no tenant).
-- Idempotent.
DO $$
DECLARE r record;
BEGIN
  FOR r IN SELECT schemaname, tablename FROM pg_policies WHERE policyname = 'flowledger_tenant_isolation' LOOP
    EXECUTE format('DROP POLICY flowledger_tenant_isolation ON %I.%I', r.schemaname, r.tablename);
    EXECUTE format('ALTER TABLE %I.%I NO FORCE ROW LEVEL SECURITY', r.schemaname, r.tablename);
    EXECUTE format('ALTER TABLE %I.%I DISABLE ROW LEVEL SECURITY', r.schemaname, r.tablename);
  END LOOP;
END
$$;
