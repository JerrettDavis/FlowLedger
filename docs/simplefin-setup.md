# Connect your bank with SimpleFIN

Sign in to FlowLedger and choose **Set up SimpleFIN** on an empty Dashboard or Accounts page. You can also use **Connect bank** in the top bar and choose **SimpleFIN Bridge** if a list appears. On a small screen, look for the bank icon.

Keep FlowLedger open while you work in Bridge. If you already have an unused token or a claimed access URL, choose **I already have a token or access URL** and go to step 3.

The illustrations show the actions to take. Labels on the Bridge website can change. The checkboxes in FlowLedger guide you through the steps.

<details>
<summary>Preview the setup guide on a phone</summary>

![FlowLedger mobile setup dialog showing the first step and the bank confirmation checkbox](assets/simplefin-mobile.png)

</details>

## Joining a household

1. The household owner opens **Linked logins** at `/account/logins` and selects **Generate code**. If roles are enabled, request member access or higher. Share the single-use code privately. It expires in 15 minutes.
2. Sign in with your own login and open **Linked logins**. Enter the household code.
3. **Already connected?** Select **Choose my SimpleFIN accounts**, check what you want to share, set the start date, then select **Join and share selected accounts**. FlowLedger imports from your personal Bridge after signing you back in. A shared legacy credential cannot be moved.
4. **Connecting later?** Select **Link without importing**, then follow the guide below in your household. You get the same account and date choices.

Your previous ledger remains separate. The household receives selected bank data from Bridge. Manual edits, categories and notes stay behind. Changing the selection later does not erase data already shared.

## 1. Link your bank

![Checking and savings accounts become available in SimpleFIN Bridge](../src/FlowLedger.Web/wwwroot/simplefin/bank.svg)

1. Open [SimpleFIN Bridge](https://bridge.simplefin.org/simplefin/) in a second tab. Choose **Sign in** or **Get started**. SimpleFIN sets and collects its own fees. FlowLedger has no control over those charges. On a hosted service, these fees are separate from any app subscription.
2. Add a financial institution. Search for your bank, sign in through the bank connection flow and complete any verification prompts.
3. Check which accounts are available to share. Repeat for other banks if needed.

- [ ] I see my accounts in Bridge. Return to FlowLedger, check this box and choose **Next**.

## 2. Create a setup token

![Create a FlowLedger app connection and copy the setup token](../src/FlowLedger.Web/wwwroot/simplefin/token.svg)

1. In Bridge, find the apps section and create a connection for a new app. Use **FlowLedger** if asked for a name.
2. Copy the entire setup token. It can be claimed once. Keep it out of screenshots, messages and support requests.

- [ ] I copied my setup token. Return to FlowLedger, check this box and choose **Next**.

## 3. Connect to FlowLedger

![Paste the token into the masked field and select Choose accounts](../src/FlowLedger.Web/wwwroot/simplefin/connect.svg)

Paste the token into **Setup token or access URL**. If you already claimed it and have the resulting access URL, paste that complete URL instead. The URL is also a secret. Never enter a bank username or password in FlowLedger.

Select **Choose accounts** to preview your accounts privately. Check each account to share and pick a start date (30 days ago by default, up to one year back). Then select **Connect and sync** within 15 minutes. New accounts are excluded until you select them. The date applies to posted transactions, including on later syncs. Current balances are visible for every selected account. Your bank determines how much history is available.

![Select Checking, leave Savings private, and choose a start date before syncing](assets/simplefin-sharing.png)

FlowLedger exchanges a new token for read-only access and encrypts the access URL. Saving replaces the connection for your login. Other household members keep their own connections, and everyone in the household can see the imported financial data.

- [ ] FlowLedger saved the connection and opened **Verify your first sync**.

## 4. Verify your first sync

![Example checking balance and recent transactions](../src/FlowLedger.Web/wwwroot/simplefin/review.svg)

1. Open **Accounts** from the guide and compare the imported accounts and balances with Bridge.
2. Open **Transactions** and check recent activity. A sync may add zero transactions if nothing has changed.
3. Return to the guide, check **I verified my imported accounts** and choose **Finish**. FlowLedger opens Accounts. Future syncs follow your server’s schedule.

- [ ] I verified my imported accounts.

## If something goes wrong

| What you see | What to do |
| --- | --- |
| SimpleFIN is missing | Check **Connect bank**. If the option is absent, ask the host to check [connector settings](architecture/connectors.md#simplefin-bridge) and your household role. |
| Token rejected | Use the full access URL if you have it. Otherwise generate a fresh setup token. A Bridge website address or a token claimed by another app won’t work. |
| Connection saved but sync delayed | Keep the saved connection. Wait for the interval shown by FlowLedger, then use **Retry sync** or **Sync now**. If syncing is paused, resolve the pause first. |
| A bank is missing or needs attention | Open Bridge, check that bank’s connection and finish any security prompts. Then use **Sync now**. You usually only need a new token if app access was revoked. |
| You closed the guide | Before saving, reopen **Connect bank** and skip ahead if you already have a token. After saving, check **Accounts** and use **Sync now** without re-entering the token. |
