# Owner checklist: what is left after the open-signup build-out

Everything the repository can do for the open-signup, billing and setup-wizard work is merged (last updated 2026-12-29). What remains needs the
operator, a product decision, or a collaborative design session. These items were tracked in GitHub issues #272-#274, #297, #308, #309, #313-#316,
#318, #338 and #347, which were closed in favour of this list. Re-open an issue (or file a new one) when you pick an item up.

## A. Production runs (operator)

Run these through `/setup` and `/setup/hub`; the rehearsals and probes are in the app. The first line of each step is the order to run them in.

1. Deploy master and set `DataAdmin:Key` (the rehearsal routes need it; Web sends it). Check `GET /health/version` on the prod host against the master SHA.
2. Escrow rehearsal (also escrow `Secrets__EncryptionKey`, the directory key and `DataAdmin:Key`).
3. Duplicate-tenant detect against the 735 mirrored rows, then choose the real household (ADR 0014). Removal needs escrow proven and a KEK configured.
4. HMAC tenant-id re-key (`--tenant-rekey`), once, before sign-up opens (decided 2026-12-28). Then the directory restore drill on staging.
5. Stripe in test mode: provisioning dry run, then apply. The live switch stays manual.
6. SMTP test send and the SPF/DKIM/DMARC check against the real server and domain.
7. Live provider checks with real credentials: SimpleFIN, MX, Turnstile, Google, Facebook, Microsoft, Apple, X. Try each social sign-in button once.
8. Stage the roles flag: deploy Web first, then turn the flag on for the API and Web.
9. Flip the open-signup flags on prod only after the steps above pass.

## B. Product and billing inputs (owner)

Decisions made 2026-12-28 and already in the code: Monthly accrual (one release train per 12 whole paid months), connectivity included in the base plan,
Stripe Tax as the tax mechanism, a lapsed licence keeps its add-ons, `tax.estimator` needs the base plan.

1. Fill the $10 / $25 / $50 add-on tier rows in `docs/self-hosting/billing-catalogue.md` (which features belong in which add-on) and create the Stripe Prices. Nothing is enforced until you do.
2. Enable Stripe Tax and register where needed. With `Billing:Stripe:AutomaticTax` on (the default), Checkout is rejected until you do; set it to false to run without.
3. Dunning, annual billing and cancel UX, a Stripe margin reconcile, and the release-train calendar (former #318). These need the catalogue from item 1 first.

## C. Deferred engineering (later collaborative sessions)

1. **Key management:** Vault Transit and cloud KMS provider plugs on the existing `IKeyProvider` seam (see `key-management.md`), a KMS-held directory key, and the `BYPASSRLS` pool.
2. **Signup hardening:** a dedicated identity database role, the disposable-email-domain policy, and a check that the durable outbox (`DurableOutbox`, `email_outbox`) already covers the old outbox item. TOTP and the DB-backed throttle shipped; passkeys did not. Session list and revoke were skipped because sessions are stateless cookies.
3. **Account lifecycle:** API-side enforcement of the re-authentication proof on delete-my-data (today it is enforced in the Web app only), the legal-page wording, and Playwright/axe coverage of the legal pages.
4. **Re-keyed tenants and erasure (former #347):** erasure of the legacy-id archive folder is fixed. Still open: provisioning derived tenant ids in `EfUserDirectory`, which needs directory `tenants`, `shards` and `logins` rows written in the sign-up path (cross-database, non-atomic), a `DirectoryPopulator` guard against duplicating derived-id tenants, the same change in `UnlinkAsync`, and two-database tests. Suggested order: directory rows first, then the ledger tenant with `Derive(ref)`, then the populator guard, then `UnlinkAsync`, then tests with the flag off and on.
