# FlowLedger Advanced User Guide

This guide covers the pages and workflows that go beyond the basics. For the Dashboard,
Accounts, Transactions, Money Plan, Recurring Flows and Forecasts, see the
[User Guide](user-guide.md). New here? Start with [Onboarding](onboarding.md).

Behavior below is taken from the application source. Where the UI offers no way to do something, the text says so.

---

## Table of Contents

1. [Spending (drill-down)](#spending-drill-down)
2. [Categories (rename, move, merge)](#categories-rename-move-merge)
3. [How a transaction gets its category (precedence)](#how-a-transaction-gets-its-category-precedence)
4. [Rules](#rules)
5. [Recategorizing a transaction](#recategorizing-a-transaction)
6. [Transaction notes and splits](#transaction-notes-and-splits)
7. [Budgets](#budgets)
8. [Goals](#goals)
9. [Alerts](#alerts)
10. [Suspicious activity and dismissing with a note](#suspicious-activity-and-dismissing-with-a-note)
11. [Debt payoff planner](#debt-payoff-planner)
12. [Investments](#investments)
13. [Assets](#assets)
14. [Query and Ask (natural language)](#query-and-ask-natural-language)
15. [Reports](#reports)
16. [Bill Sheet](#bill-sheet)
17. [Data and Backups (owner only)](#data-and-backups-owner-only)
18. [Linked logins](#linked-logins)
19. [Home Assistant alerts](#home-assistant-alerts)

---

## Spending (drill-down)

**Page:** Spending (`/spending`). Where your money went in a period, as a donut chart,
a trend bar chart and a list of the biggest transactions.

**How to use it**

1. Pick a **Period** (This month, Last month, Last 30 days, Last 90 days, Year to date,
   Last 12 months, All time, or Custom with From/To dates). Optionally narrow to one or
   more **Accounts**.
2. Switch between **Spending** and **Income**, and choose how to group: **Category**,
   **Tag**, **Merchant** or **Account**.
3. In Category mode, click a slice (or a row with a chevron) to drill into its
   sub-categories. The breadcrumb at the top (`All categories > Food > ...`) takes you
   back up.
4. Click a slice that has no children, or the filter icon on a row, to filter the trend
   chart and transaction list to just that slice. Click the "Filtered" chip to clear it.
5. In the transaction list, click a category chip to [recategorize](#recategorizing-a-transaction).
   If a grey `ML nn%` chip or a blue `Suggested: ...` chip appears, see the gotchas.

**Gotchas**

- Transfers between your own accounts are always excluded. The **Include transfers &
  investments** switch also brings back investment and other non-spending categories.
- The card "vs previous period" compares with the equally long period just before.
- The trend buckets are chosen automatically: daily up to 45 days, weekly up to 120 days,
  monthly beyond that.
- The transaction list shows at most the 200 largest, largest first.
- The donut shows the top 9 groups and folds the rest into "Other" (not clickable).
- `ML nn%` means the learned model categorized it automatically. A `Suggested: ...` chip
  is a one-click proposal that has **not** been applied until you click it. By default
  the model only suggests; it does not auto-apply.
- Changing any filter resets the drill-down and selection.

---

## Categories (rename, move, merge)

**Page:** Categories (`/categories`). A tree of every category. Categories are paths like
`Food/Dining`; the part before the `/` is the parent.

**How to use it**

1. Use the search box to find a category (matches and their parents are shown), or the
   expand/collapse-all buttons.
2. Click the rename icon on a row. The dialog is titled **Rename, move or merge**.
3. Type a new path in **New path**.
   - A path that does not exist yet renames or moves the category (and everything under it).
   - An existing category from the dropdown merges into it.
4. Review the live preview. Merges are shown with a merge icon, moves with an arrow. Up to
   six changes are listed, then "+ N more".
5. Click the action button (labelled **Rename**, **Move N** or **Merge N** depending on the
   preview). The result toast reports how many categories moved or merged and how many
   transactions changed.

**Gotchas**

- Transactions, splits, recurring flows, rules and budgets all follow the change.
- **Merges cannot be undone.** Merged categories cannot be split apart again. Moves and
  renames can be reversed by moving back.
- Categories marked **system** (for example Transfer) cannot be renamed or moved, and a
  parent containing one cannot be moved either.
- You cannot move a category inside itself, and the new path must differ from the old one.
- A parent that exists only because a child exists (for example `Food` when only
  `Food/Dining` has transactions) can still be renamed or moved.
- Categories only show up in the list once something uses them; new ones are created when
  you recategorize or save a rule.
- Paths are limited to 500 characters (rule and recategorize paths to 200).

---

## How a transaction gets its category (precedence)

Several things can set a category. In order of strength:

1. **You, by hand.** A category you set on a transaction is never overridden by automation
   or by rules. (The one exception: "apply to all from this merchant" in
   [Recategorize](#recategorizing-a-transaction) deliberately overwrites older manual
   choices for that merchant.)
2. **Rules** ([Rules page](#rules)). Fill uncategorized transactions and replace
   *automatic* categories. The longest matching text wins.
3. **Auto-categorize** (button on Transactions). Only fills transactions that have **no**
   category. In order: own-account transfer, then the category you most often gave that
   merchant, then built-in keyword rules, then the learned model (suggestions by default).
   It never changes a transaction that already has a category.

Because auto-categorize skips anything already categorized, fix a wrong automatic category
with a rule or a recategorize, not by re-running auto-categorize.

---

## Rules

**Page:** Rules (`/rules`). "If the description contains X, use category Y", applied now and
on every future sync.

**How to use it**

1. Enter the text under **If description contains** (a short, distinctive fragment of the
   bank description, for example `starbucks`).
2. Enter the **Category**, for example `Food/Coffee`. It is created if it does not exist.
3. Click **Save rule**. The toast shows how many transactions were updated immediately.
4. To remove a rule, click the bin icon beside it. Removing a rule does not undo
   categories it already applied.

**Gotchas**

- Matching ignores case, spaces and punctuation, and looks at both description and merchant
  name.
- If several rules match, the **longest** pattern wins, so `amazon prime` beats `amazon`.
- Rules never override a category you set by hand on a transaction.
- Saving a rule with an existing text replaces that rule's category.
- Recategorizing with "all from this merchant" also saves a rule automatically, so check
  here to see what has been created for you.
- To rename how a merchant is *displayed* (not its category), use the pencil icon beside the
  merchant on the Transactions page ("Rename merchant"); that is a separate alias feature.

---

## Recategorizing a transaction

Available by clicking a category chip on the Spending page transaction list (a dialog titled
**Change category**), and via the category dropdown on the Transactions page.

**How to use it (Spending page dialog)**

1. Click the category chip on the transaction.
2. Search for a category or type a new path (for example `Food/Takeout`). A new path shows
   "Create ...".
3. Choose scope: **Just this transaction**, or **All transactions from "merchant"**.
4. Optionally add a note.
5. Click **Move transaction** or **Move all matching**.

**Gotchas**

- "All" changes every transaction of that merchant, past and future, including ones you
  categorized by hand earlier, and saves a rule so future syncs follow.
- For a single transaction a toast offers **Undo**. There is no undo toast for the "all"
  option.
- A note typed in this dialog is **appended** to any existing note on the transaction.
- On the Transactions page the dropdown has no scope dialog; instead the checkbox **Apply
  category changes to same merchant** (on by default) decides whether the change spreads to
  the merchant's other transactions. Untick it to change only one. This path is gentler than
  the Spending dialog's "all" option: it only relabels the merchant's transactions that are
  uncategorized or were categorized automatically, leaves any you set by hand, and does
  **not** save a rule.

---

## Transaction notes and splits

On the Transactions page, three icons sit beside the merchant name.

**Notes**

1. Click the note icon (outlined when empty, filled when a note exists; hover to read it).
2. Type up to 1,000 characters and click **Save**. Saving a blank note removes it.
3. Notes are searchable from the Transactions search box.

**Rename merchant**: the pencil icon lets you set a display name for every transaction whose
bank description contains the text. The original description is kept.

**Splits** (one purchase, several categories)

1. Click the split icon.
2. Enter an amount and category for each part. Two parts are offered; add more with **Add
   part** (at least two parts are always kept).
3. The parts must add up exactly to the transaction total; the dialog shows what is left to
   assign. Each amount must be above zero.
4. Click **Save**. To undo, open the dialog again and click **Remove split**.

**Gotchas**

- Reports and budgets count each part in its own category.
- The note dialog **replaces** the note, while recategorize and suspicious-activity
  dismissal **append** to it (a new line).
- Notes added by dismissing a flag also show up here.
- **Export CSV** exports the visible rows with their single category; it does not contain
  notes or split parts. Use the Query/Ask page or a saved report if you need split parts.

---

## Budgets

**Page:** Budgets (`/budgets`). Monthly limits per category, tracked against this calendar
month.

**How to use it**

1. Pick a **Category** (the list shows what you have spent in it this month) and enter a
   **Monthly limit**, then click **Save budget**. Saving again for the same category
   changes the limit.
2. Or click one of the **Suggestions** chips (top spending categories without a budget).
   It pre-fills a rounded limit slightly above what you have spent so far; adjust and save.
3. Watch the bars: green is fine, amber at 80% or more, red when over. Remove a budget with
   the bin icon.

**Gotchas**

- A budget on a parent (for example `Food`) covers all its sub-categories.
- Transfers between your own accounts never count. Only debits count.
- Splits count in their own categories.
- Uncategorized spending cannot be budgeted; categorize it first.
- Budgets are monthly and based on the current month only. There is no rollover or per-month
  history on this page.
- At 80% used you get a warning [alert](#alerts) on the Dashboard; over the limit is an error.

---

## Goals

**Page:** Goals (`/goals`). Savings targets (emergency fund, vacation, down payment).

**How to use it**

1. Enter a **Name**, a **Target**, how much you have **Saved so far**, and optionally a
   **Target date**. Click **Save goal**.
2. With a target date, the goal shows **monthly needed** to reach the target by then.
3. Update progress by clicking the pencil icon, changing **Saved so far** and saving.
4. Remove with the bin icon.
5. Optionally pick **Track with account**. The goal then follows that account's balance (see
   below) instead of the amount you type.

**Account-tied goals**

A goal can be tied to one account (for example the savings account that holds the emergency
fund). Then:

- **Progress** is that account's balance, not the typed "Saved so far" (which is greyed out
  while an account is picked and kept if you untie the goal later).
- **Pace** is that account's own 90-day balance trend: how much its balance changed over the
  last 90 days, per month. It is rebuilt from the account's own transactions (transfers
  included), so it needs about two months of history; a newly added account has no trend yet.
- A "Goal behind schedule" [alert](#alerts) fires when the balance, growing at that trend, would
  not reach the target by the target date (a flat or falling account never does).
- If the account falls under $100 a "Low balance" alert names the goals that depend on it, even
  when it is not a checking, savings or cash account.

**Goals with no account** keep the older model: goals are tracked by hand, so there is no
saving history per goal. The pace is the household's **monthly surplus** (money in minus money
out over the last 3 months, transfers excluded) shared equally by every unfinished goal that
does not have an account trend. A linked goal whose account has too little history falls back
to this model, but still measures progress on the account's balance. With under about two
months of transactions in the household no pace is claimed and no slip alert is raised.

**Gotchas**

- Without an account the saved amount is something you type, and it does not update from synced
  balances.
- If a linked account is deactivated the goal quietly goes back to its typed amount.
- A goal past its target date and not yet complete raises a warning [alert](#alerts).
- A goal needs a target above zero to save.

---

## Alerts

Alerts appear in a panel at the top of the Dashboard. They are computed live from your data,
so there is nothing to dismiss; they disappear when the condition clears.

| Alert | Level | When |
|-------|-------|------|
| "<Category> is over budget" | Error (red) | Spent this month exceeds the limit |
| "<Category> budget is N% used" | Warning | 80% or more of the limit is used |
| "Goal <name> is past its target date" | Warning | Target date passed and goal not complete |
| "Goal behind schedule" | Warning | The goal's projected finish (see [Goals](#goals)) is after its target date |
| "Low balance" | Warning | A checking, savings or cash account, or the account behind an unfinished goal, is under $100 |

Errors are listed first. The header also shows a red backup warning chip (linking to Data &
Backups) in production when the last backup is stale or no off-site copy is configured.

Separately, the [Suspicious Activity](#suspicious-activity-and-dismissing-with-a-note) card on
the Dashboard flags individual transactions, and the Dashboard shows overdraft risk (see the
[User Guide](user-guide.md#dashboard)).

---

## Suspicious activity and dismissing with a note

**Where:** the Dashboard "Needs a Look" card and the **Suspicious Activity** card beneath it.
These are heuristics: worth a second look, not proof of fraud.

A debit in the last 30 days can be flagged for reasons such as:

- Possible duplicate charge (same account, merchant and amount within three days).
- A charge several times the usual amount for that merchant.
- A large charge from a merchant not seen before.
- A subscription price increase on a steady charge.
- An unusual amount for this merchant, or unusually large for its category (needs enough
  history, roughly five charges per merchant or ten per category).

Transfers between your own accounts, investments and card payments are never flagged.

**How to dismiss**

1. On the card, click **Dismiss** beside the transaction.
2. In the **Dismiss alert** dialog, optionally type a note (up to 500 characters), for
   example "Verified with the merchant, expected charge".
3. Click **Dismiss**. The transaction stops appearing under Suspicious Activity.

**Gotchas**

- A dismissal is per transaction. The same merchant can be flagged again on a later
  transaction.
- If you typed a note it is also appended to the transaction's own notes, so it shows the
  note icon on Transactions and is searchable.
- A dismissal cannot be reversed from the UI. There is no restore endpoint; ask an administrator if a flag was dismissed by mistake.
- Flagged lists show at most about eight items.

---

## Debt payoff planner

**Page:** Debt Payoff (`/debt`). Compares **avalanche** (highest interest rate first, least
interest) with **snowball** (smallest balance first, quickest wins).

**How to use it**

1. Balances are pre-filled from your active credit card, loan, mortgage and manual liability
   accounts. A suggested minimum payment of 2% of the balance (at least $25) is prefilled too.
2. Enter each debt's **APR %** and correct the **Min payment**. Use **Add debt** for debts not
   in FlowLedger and the bin icon to drop one.
3. Enter **Extra per month** you could add on top of the minimums.
4. Click **Compare**. Each strategy shows months to debt-free, total interest and per-debt
   payoff month. If both finish, it shows how much avalanche saves.

**Gotchas**

- APR is **not** known from your bank data; it starts at 0, which makes every strategy
  look free. Always enter real rates.
- The prefilled minimums are guesses; replace them with the real figures.
- A plan that does not finish within 50 years is reported as not feasible (payments do not
  cover the interest).
- Nothing is saved: leaving the page loses your entries.
- Edits here do not change your accounts.

---

## Investments

**Page:** Investments (`/investments`). Performance of each investment account with deposits
and withdrawals removed, so moving money in is not counted as a gain.

**How to use it**

1. Open the page. Each investment account shows its balance and a table for 30 days, 90 days
   and 1 year: starting balance, net deposits, gain or loss, and percent return.
2. Check back after more syncs for longer periods.

**Gotchas**

- It relies on balance history, which builds with each sync. New accounts show "Not enough
  balance history yet", and a short history is labelled (for example "history: 12d").
- It only lists accounts of the investment type. Check account types on the Accounts page.
- Net deposits are inferred from transactions. Brokerage-side moves the data does not show
  can distort the return. Treat the return as an estimate.
- This is a performance view, not a holdings or tax-lot view.

---

## Assets

**Page:** Assets (`/assets`). Physical items you own: vehicles, electronics, jewelry,
property, tools and so on. The [User Guide](user-guide.md#assets) has the full field list;
this section covers the workflow.

**How to use it**

1. Click **Add Asset**, give it a name and category, and fill in the details you have
   (manufacturer, model, serial number, purchase date and price, custom fields).
2. Choose how the value changes over time: manual, depreciates, straight-line or
   appreciates.
3. Open an asset (click its name) to see its value history and record an appraisal, which
   re-anchors the value going forward.
4. Optionally link it to the loan that finances it (to see equity) or to a Manual Asset
   account so that account's balance follows the asset.
5. Use the chart icon on a row to see value over time. **Refresh from feed** asks a
   valuation feed for a new value.

**Gotchas**

- The built-in `model` feed works offline; the generic HTTP `appraiser` feed is off by
  default and needs configuration. Serial numbers are never sent to feeds.
- Dashboard net worth counts each asset once, even when it is linked to an account.
- Removing an asset asks for confirmation. Its valuation history is kept, but it stops
  counting toward net worth.

---

## Query and Ask (natural language)

**Page:** Query (`/query`). Pipe-style queries over your own transactions, accounts and
assets, plus an **Ask in plain English** box. The full language reference is in
[Query and reports](query-and-reports.md).

**How to ask**

1. Type a question in **Ask in plain English**, for example "How much did I spend on dining
   last month?" (up to 500 characters), and press Enter or **Ask**.
2. A local AI model writes a query. FlowLedger checks it against your real data, retrying up
   to three times with the error fed back, then runs it.
3. The query is placed in the editor and run. Read the query to confirm it did what you
   meant, edit it if needed, and choose a **Display** (table, column, bar, line, area,
   donut).
4. Use **Save view** to keep it or **Add to report** to put it into a report. **Ctrl+Enter**
   re-runs the editor.

**Privacy: it runs locally.** Questions are translated by a model on your own machine
(Ollama; default address `http://localhost:11434`, default model `qwen3:8b`, settings under
`Ai:Ollama`). Your question, your category and account names (used to help the model
spell things correctly), and your data stay on the machine; nothing is sent to a cloud AI
service. Queries themselves run in memory, read-only, scoped to your tenant, never against
SQL.

**Gotchas**

- Ollama must be running with the configured model installed. If it is not reachable you
  get a message saying so. The first question after the model has been idle can take a couple
  of minutes while it loads.
- The model can get things wrong. A filter that matches nothing is retried once, and if the
  result is still empty you get a note to check the category or merchant spelling.
- Ask does not change data; it only produces a read-only query.
- Limits: queries up to 4,000 characters, results capped at 5,000 rows, at most 50,000
  transactions scanned per run.
- Spending means `direction == "Debit"`. Add `is_transfer == false` to ignore transfers
  between your own accounts.

---

## Reports

**Pages:** Reports (`/reports`) and a single report (`/reports/{id}`).

A **view** is one saved query with a chart setting. A **report** is a set of 1 to 12 panels.

**How to use it**

1. Build a result on the Query page, then click **Save view** (name, optional description,
   panel title) or **Add to report** (pick an existing report or "New report...").
2. Open Reports to see **My reports and views**, plus **Preset reports** and **Preset
   views** that ship with the app.
3. Click **Open** to run a report. Each panel is run fresh; use **Refresh** to re-run.
4. Click the query icon on a panel (or **Edit query** on a view) to edit it in the workbench.
5. Presets are read-only: use **Save a copy** to get an editable version.

**Gotchas**

- A failing panel shows a warning on that panel and does not break the rest of the report.
- You cannot delete the last remaining panel of a report from its page (the delete button is
  disabled); delete the whole report from the Reports list instead.
- Deleting a report or view cannot be undone (a confirmation is shown).
- Saved items are per user account; linked logins share them, other tenants do not.

---

## Bill Sheet

**Page:** Sheet (`/sheet`). Your recurring bills, subscriptions and debts as a spreadsheet
with a column per month. The matching rules and CSV import format are explained in the
[User Guide](user-guide.md#sheet-spreadsheet-mode).

**How to use it**

1. Open the page. FlowLedger refreshes the sheet and adds detected monthly expenses under
   **Detected**. Use the arrows to move between months.
2. Click **Add row** to add a bill: name, section, payer, how often it repeats (once a
   month, twice a month, every week, or every N weeks), due day, estimated and actual cost,
   flags (Debt, Perpetual, Optional, Business, Auto-pay) and **Match text**.
3. Click **Update from payments** to re-check recent transactions and tick rows.
4. Click a month cell to override it. The cycle is: auto tick, then manual "not paid", then
   manual tick, then back to automatic. Manual choices are never changed by automation.
5. Use **Import** to load a CSV export of your existing workbook.

**Gotchas**

- Match text is the key: words from the bank description separated by `|`. If a bill never
  ticks, fix the match text first. Amounts are not compared.
- For weekly and every-N-weeks bills the estimate is **per payment**; the sheet counts every
  payment that falls in the month.
- Only the last four digits of an account number are shown.
- A detected row you delete stays deleted.
- A snackbar after Update tells you how many were ticked, cleared and newly detected.

---

## Data and Backups (owner only)

**Page:** Data & Backups (`/data`). Visible only to the household owner, meaning the login
that owns the original household data. Other users do not see the menu entry, see an
information message if they open the URL, and the API returns 403 regardless.

**What it shows**

- **Backups**: healthy or not (healthy means a successful backup in the last 36 hours),
  whether an off-site restic copy is configured, last run, rows backed up, restore drill
  result and off-site result.
- **Back up now**: runs a backup immediately and verifies it.
- **Export my data (.zip)**: your tenant's rows, one CSV per table plus a manifest with hashes. **Full database dump (disaster recovery)** is the whole-database bundle that can be imported into an empty database.
- **Bank connection usage**: provider calls today and this month against your configured
  budgets, per-endpoint counts and a pause (kill switch) indicator.
- **Recent backup runs**.

**How to use it**

1. Open Data & Backups and check the green "Healthy" banner.
2. If the off-site copy says "NOT configured", set it up per
   [Backups and recovery](self-hosting/backups-and-recovery.md#turning-on-off-site-backups-restic--backblaze-b2).
3. Click **Back up now** before risky changes (for example before switching to real data).
4. Click **Full database dump (disaster recovery)** for a restorable copy (or **Export my data** for your own rows).

**Restore**

There is **no restore button** in the app. Restore is an operator task: install onto an empty
database and import the export or a backup snapshot via the API (`POST /api/data/import`).
Step by step: [Disaster recovery](self-hosting/backups-and-recovery.md#disaster-recovery-new-machine-empty-database).

**Gotchas**

- Backups and export cover the **whole installation**, not just one user.
- Import only works into an **empty** database.
- The data endpoints accept requests only from the host itself unless an administrator sets
  `DataAdmin__AllowRemote=true`. If Export or Back up now fails from a remote browser, that is
  likely why.
- If sign-in is on but no owner has been configured (`Tenancy__LegacyOwner*`), nobody is the
  owner and the page is unavailable.
- Provider usage numbers only matter for pay-per-call providers.

---

## Linked logins

**Page:** Linked logins (`/account/logins`). Lets two or more sign-ins (for example your
work and personal identity-provider accounts) see the **same** FlowLedger data.

**How to link a second login**

1. On your **main** login, open Linked logins and click **Generate code**.
2. Sign out, then sign in with the **other** login.
3. Open Linked logins on that login, enter the code under **Use a code from another
   login**, and click **Link this login**. You are signed in again silently to pick up the
   shared data.

**To unlink**, click **Unlink** beside a login in the list (shown only when there is more
than one login and not on the one you are using).

**Gotchas**

- Codes are single use, expire after 15 minutes and are stored hashed.
- Everything saved under the second login before linking stays stored but is not shown after
  linking. It is not deleted.
- Another person, such as a spouse, who signs in with their own login gets their own
  **separate** data. Do not link their login unless you want them to see everything.
- Until the operator switches on tenant roles (`Tenancy__Roles__Enabled`, see below), linked logins have identical
  access. With roles on, each login has a role and the page shows it.
- The page only makes sense when sign-in is enabled. Without sign-in there is only one household, so there is nothing to link.

### Roles (when the operator has switched them on)

| Role | Can do |
|---|---|
| **Viewer** | Read everything in the account. Cannot change anything (simulators and queries still work). |
| **Member** | Viewer, plus add and edit money data: accounts, transactions, budgets, goals, imports, syncs, reports. |
| **Admin** | Member, plus bank connections, integrations, Home Assistant, categorisation rules and aliases, and invite logins (codes for member or viewer only). |
| **Owner** | Admin, plus everything about the account itself: full data export, delete-account request and restore, billing, changing roles, making another login an owner, and unlinking logins. |

- The person who created the account is its owner, and so is every login that existed before roles were switched on.
- A **link code carries a role** (default **member**). Pick it from the list next to **Generate code**; the login that uses the code gets that role.
  Only an owner can create admin or owner codes.
- Owners change a login's role in the **Role** column and can use **Make owner** to hand ownership to another login (you become an admin).
- An account always keeps at least one owner: the last owner cannot be demoted, unlinked, or link away to another account.
- Menu items and buttons your role cannot use are hidden. If you reach one anyway you get a "your role does not allow this" message.
- Every role change, ownership transfer and link code is written to the audit log (with the role that was granted).

## Connectors

**What it is for.** The household owner's overview of the financial data feeds FlowLedger knows about (Simulated demo data, SimpleFIN
Bridge, MX), which are **enabled for this instance**, and which **accounts** each one feeds. It is not shown to other users, and operators
can hide it for production with `Features__ConnectorsPage=false` (API and Web).

**How it works**
- *Instance level:* the operator enables connectors by configuration (`SimpleFin__Enabled`, `Mx__Enabled`; a restart applies it). You can
  enable several at once.
- *Account level:* every account is fed by at most one connector. New accounts a connector discovers are created and linked to it;
  existing accounts are matched and linked on the next sync.

**Changing an account's data source** (household owner): on **Accounts**, the *Data source* column shows what feeds each account.
Click the swap icon to open the dialog:
1. Pick **Manual (never synced)** to stop syncing the account, or pick a connector.
2. For a connector, choose the **provider account** it should mirror. Only provider accounts that no other account uses are listed, plus
   the account's current one.
3. **Save**. **Remove link** clears the link (the next sync may match it again).

Provider accounts appear in the list after the connector has synced once. If the same real account is visible through two connectors,
link it to one; the other connector's copy is a separate account you can leave unlinked or ignore.

**Settings**
- `Connectors__<Id>__AutoCreateAccounts=false` (for example `Connectors__MX__AutoCreateAccounts=false`): the connector only *catalogues*
  the provider accounts it finds; you link them to accounts yourself instead of getting new accounts automatically.
- `Connectors__Simulated=true` adds demo accounts next to real connectors (only for trying things out; it creates fake accounts).

---

## Home Assistant alerts

**Home Assistant** (left nav) pushes heads-up alerts to your Home Assistant (HA) so your phone, dashboards and voice assistants
can tell you what is coming. It is **off by default** and shares **alerts, not numbers**.

**Set up**

1. In HA, create an automation with a **Webhook** trigger and copy its URL (`https://…/api/webhook/<id>`).
2. In FlowLedger, paste it, switch **Share alerts** on, press **Save**, then **Send test event**.
3. In the automation, act on `trigger.json`, e.g. a phone notification with `{{ trigger.json.title }}: {{ trigger.json.message }}`.

**What can be sent** (each is optional): a bill coming due, a bill paid, a paycheck coming, a paycheck landed, an account overdrawn,
a forecast overdraft in the next 7 days, a budget nearly used or over. Bill, paycheck and budget events are sent once per occurrence; overdraft alerts repeat at most once a day while the condition lasts.

**Privacy**

* Default events contain a title, message, severity, date and days-until-due only. Amounts and balances are sent **only** if you
  turn on *Also share amounts and balances*. *Include names* can be switched off to hide bill and account names.
* The webhook URL is write-only: it is never shown again (only its host), is validated, and is always encrypted at rest. The
  operator must set `HomeAssistant__EncryptionKey` (base64, 32 random bytes, on the API and worker); without it FlowLedger refuses to
  store a webhook. Use an `https` address; plain `http` or a local-network address works only for the household owner.
* *Include names* sends bill, paycheck and account names as written (an account called "Chase Freedom 7156" would include its
  last digits), so rename the account or turn names off if that matters.
* Disabled accounts and accounts with hidden transactions are not used.

Design and event format: [ADR 0012](adr/0012-home-assistant-alerts.md).

## Local AI (in-process models)

FlowLedger can run small AI models **inside the app itself** (no Ollama, no cloud, no extra service) from **Settings → Local AI**.

- **Embedder** (default all-MiniLM-L6-v2, ~23 MB): suggests categories for merchants you have not labelled (it compares them with merchants you *have*
  categorized), finds merchant names that are really the same business ("STARBUCKS #1042" / "SQ *STARBUCKS") so you can merge them into one alias with a click,
  and powers "similar transactions". Until a model is installed a built-in spelling-based fallback is used, so everything still works.
- **Held-out test:** "Run held-out test" hides each merchant you categorized from the model in turn and scores its guesses, so you can see real precision
  and coverage on your own data and pick `Categorization:MlThreshold` (auto-apply; default off = suggestions only).
- **Language-model tie-breaker (optional):** a small GGUF model (default Qwen2.5-1.5B-Instruct, ~1.1 GB) via llama.cpp. Off by default
  (`LocalAi:Llm:Enabled=true`). It only chooses among the embedder's candidates or "none", only when you press *Categorize with the model*, never during sync.
- **Installing models:** the household owner can press *Download* (pinned Hugging Face revision, SHA-256 verified), or copy the files into the model folder
  (`LocalAi:ModelDirectory`, default `%LOCALAPPDATA%/FlowLedger/models`; mount a volume in Docker). Set `LocalAi:AllowModelDownload=false` to forbid downloads.
- **Tuning (`LocalAi:*`):** `Enabled`, `Embedder` (Auto|Hashing|Onnx), `EmbeddingModel` (e.g. `bge-small-en-v1.5-q8`), `SemanticFloor`, `Neighbours`,
  `SameMerchantThreshold`, `Llm:MaxCallsPerRun`. Design and model research: [ADR 0013](adr/0013-local-in-process-ai.md).
