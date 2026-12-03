-- READ-ONLY pre-flight for the ADR 0014 "second household tenant" (cross-tenant duplicate rows). Changes nothing.
-- Run as the owner/migration role against the ledger database (psql -f). It lists every tenant with who logs in to it, when it was
-- created and how much data it holds, so the OPERATOR can decide which tenant is the real household. It reads no encrypted column.
-- Pre-Stage-4 (row-level security still off) any role that can read the tables works; with RLS on, run it as the owner role,
-- which the --migrate path already uses with app.unscoped = on (the SET LOCAL below is harmless when RLS is off).
BEGIN READ ONLY;
SET LOCAL app.unscoped = 'on';

SELECT t.id                                   AS tenant_id,
       t.status,
       t.created_utc                          AS tenant_created_utc,
       COALESCE(l.logins, 0)                  AS logins,
       l.issuers,
       l.emails,
       l.first_login_utc,
       l.last_login_utc,
       COALESCE(a.accounts, 0)                AS accounts,
       COALESCE(x.transactions, 0)            AS transactions,
       x.first_posted,
       x.last_posted,
       x.last_row_created_at
FROM tenants t
LEFT JOIN (SELECT tenant_id,
                  count(*)                          AS logins,
                  string_agg(DISTINCT issuer, ', ') AS issuers,
                  string_agg(DISTINCT email, ', ')  AS emails,
                  min(created_utc)                  AS first_login_utc,
                  max(last_login_utc)               AS last_login_utc
           FROM app_users GROUP BY tenant_id) l ON l.tenant_id = t.id
LEFT JOIN (SELECT tenant_id, count(*) AS accounts FROM accounts GROUP BY tenant_id) a ON a.tenant_id = t.id
LEFT JOIN (SELECT tenant_id,
                  count(*)          AS transactions,
                  min(posted_date)  AS first_posted,
                  max(posted_date)  AS last_posted,
                  max(created_at)   AS last_row_created_at
           FROM transactions GROUP BY tenant_id) x ON x.tenant_id = t.id
ORDER BY t.created_utc, t.id;

-- Cross-tenant overlap, a rough signal only: rows of tenant A that have a row in tenant B with the same posted date,
-- direction and source (only plaintext columns are compared, so this works whatever is encrypted). A large number between
-- exactly two tenants is the mirror described in ADR 0014 (735 rows). Each pair is shown once (a < b).
SELECT a.tenant_id AS tenant_a, b.tenant_id AS tenant_b, count(DISTINCT a.id) AS rows_of_a_with_a_twin_in_b
FROM transactions a
JOIN transactions b
  ON a.tenant_id < b.tenant_id
 AND a.posted_date = b.posted_date
 AND a.direction = b.direction
 AND a.source = b.source
GROUP BY a.tenant_id, b.tenant_id
ORDER BY rows_of_a_with_a_twin_in_b DESC;

ROLLBACK;
