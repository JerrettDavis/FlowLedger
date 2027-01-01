using FlowLedger.Application.Features.Users;

namespace FlowLedger.Api.Auth;

/// <summary>
/// The role each endpoint needs (#353), keyed by endpoint name like <c>AuditMiddleware.AuditedEndpoints</c>. A new route has to be added here;
/// <c>TenantRoleMatrixTests</c> fails for any mapped endpoint without an entry (and for an entry whose endpoint no longer exists), so a new route
/// can never silently go live without a declared role. An endpoint that is missing here at runtime needs <see cref="TenantRole.Owner"/> (fail safe).
/// <list type="bullet">
/// <item><b>Viewer</b>: reads, and POSTs that only compute or read (simulations, queries). The pages every signed-in login loads (status, billing status, deletion banner) are here.</item>
/// <item><b>Member</b>: read and write the ledger (accounts, transactions, budgets, goals, imports, sync, ...).</item>
/// <item><b>Admin</b>: bank and webhook integrations, setup, categorisation rules, and inviting logins (link codes up to Member).</item>
/// <item><b>Owner</b>: export, delete-account request/restore, billing, role changes, ownership transfer, unlinking logins, whole-database admin.</item>
/// </list>
/// </summary>
internal static class TenantRoleMatrix
{
    private static readonly (TenantRole Role, string[] Names)[] Groups =
    [
        (TenantRole.Viewer,
        [
            "GetAccount", "ListAccounts", "ListAccountConnectors", "ListAlerts", "GetAsset", "ListAssets", "ListAssetCategories", "GetAssetSummary",
            "BillingStatus", "ListBudgets", "GetCategory", "ListCategories", "ListCategoryRules", "GetDashboardActivity", "GetDashboardInsights",
            "ScanDuplicates", "DuplicateMergeLog", "GetEnvironment", "GetForecast", "ListGoals", "ListImportFormats", "ListMatchSuggestions",
            "GetSpendingBreakdown", "MyConnections", "ListConnectors", "GetProviderInfo", "GetLinkOptions", "GetInvestmentPerformance", "LocalAiMerchantGroups",
            "LocalAiSimilarTransactions", "LocalAiStatus", "ListMerchantAliases", "GetQuerySchema", "GetRecurringFlow", "ListRecurringFlows",
            "ListRecurringSuggestions", "RunReport", "GetReport", "ListReports", "GetBillSheet", "GetStatus", "GetStrategies", "ListAccountRates",
            "GetMarketRates", "ListSubscriptions", "GetSyncEstimate", "GetSyncStatus", "GetTaxProfile", "CountSameMerchantTransactions",
            "GetTransaction", "ListTransactions", "GetProcessingWindow", "GetAccountDeletion", "GetSetupOverview", "GetSetupStep", "GetSetupRehearsals", "GetSetupHub",

            // POSTs that only compute or read.
            "PlanDebtPayoff", "SimulateFire", "SimulateGoal", "SimulateGrowth", "SimulateLadder", "SimulatePast", "SimulateRefinance",
            "EstimateTax", "ProjectPayStub", "AskQuery", "RunQuery", "LocalAiEvaluate",

            // Redeeming a code is the login's own act: it is checked against the acting login in the handler, not against a role.
            "RedeemLinkCode",
        ]),
        (TenantRole.Member,
        [
            "ConnectSimpleFin", "PreviewSimpleFin", "SelectSimpleFin",
            "CreateAccount", "UpdateAccount", "UpdateAccountSettings", "ChangeAccountType", "DeactivateAccount",
            "CreateAsset", "UpdateAsset", "DeactivateAsset", "RecordAssetValuation", "RefreshAssetValuation",
            "CreateCategory", "UpdateCategory", "DeleteCategory", "RestoreDefaultCategories", "MoveCategory", "RunCategorization", "ClearAutoCategories",
            "SetBudget", "DeleteBudget", "SaveGoal", "DeleteGoal", "DismissSuspiciousTransaction",
            "AutoMergeDuplicates", "DismissDuplicate", "MergeDuplicate", "ImportTransactions", "ImportTransactionsAuto",
            "ImportBillSheet", "RefreshBillSheet", "CreateSheetBill", "UpdateSheetBill", "DeleteSheetBill", "SetSheetPayment", "ClearSheetPayment",
            "CreateRecurringFlow", "UpdateRecurringFlow", "DeactivateRecurringFlow", "FlagRecurringFlowNotRecurring", "AutoAddRecurringFlows",
            "AcceptRecurringSuggestion", "DismissRecurringSuggestion", "CreateReport", "UpdateReport", "DeleteReport",
            "SaveAccountRate", "RemoveAccountRate", "SaveTaxProfile", "Sync",
            "MatchTransaction", "UnmatchTransaction", "CreateTransaction", "BulkSetTransactionCategory", "EnrichTransactions",
            "RestoreTransactionCategories", "SetTransactionCategory", "SetTransactionNote", "RecategorizeTransaction", "SetTransactionSplits",
            "ExportTransactionsCsv",
        ]),
        (TenantRole.Admin,
        [
            // Bank connectors and provider sessions.
            "Connect", "SetAccountConnector", "ClearAccountConnector", "MxConnectToken", "QuilttSession", "QuilttConfig", "ListAvailableProviderAccounts",

            // QuickBooks setup, company access and accounting writes.
            "QuickBooksStatus", "SetupQuickBooks", "ConnectQuickBooks", "CompleteQuickBooks", "DisconnectQuickBooks",
            "QuickBooksAccounts", "PreviewQuickBooks", "ApplyQuickBooks",
            // Generic plugin setup and status.
            "ListPlugins", "PluginStatus", "SetupPlugin", "TestPlugin", "DisconnectPlugin",
            // A tenant submitting a plugin server for validation, and its own submissions (the operator decides; see Owner).
            "RequestPluginHost", "MyPluginHosts",
            // Outbound integrations and Home Assistant.
            "ListIntegrations", "ListIntegrationDeliveries", "CreateIntegration", "UpdateIntegration", "DeleteIntegration", "RotateIntegrationSecret",
            "TestIntegrationWebhook", "CallRestIntegration", "InvokeSoapOperation", "ListSoapOperations",
            "GetHomeAssistantSettings", "PreviewHomeAssistantEvents", "SaveHomeAssistantSettings", "TestHomeAssistant", "SendHomeAssistantEvents",

            // Categorisation rules and merchant aliases.
            "SetCategoryRule", "DeleteCategoryRule", "SetMerchantAlias", "DeleteMerchantAlias", "SeedSheetMerchantAliases",

            // Setup wizard (also household-only) and local AI models.
            "SaveSetupStep", "VerifySetupStep", "LiveCheckSetupStep", "ConfirmSetupLive", "ProvisionSetupStripe", "SendSetupTestEmail", "CheckSetupEmailDns", "GenerateSetupKey", "ConfirmSetupKeyBackup", "SetSetupMode",
            "ProveSetupEscrow", "DetectSetupDuplicateTenant", "SnapshotSetupDuplicateTenant", "RemoveSetupDuplicateTenant",
            "LocalAiDownloadModel", "LocalAiRemoveModel",

            // Inviting a login (an Admin may only issue Member and Viewer codes; see UserEndpoints).
            "CreateLinkCode",
        ]),
        (TenantRole.Owner,
        [
            "ExportMyData", "DeleteMyData", "CancelAccountDeletion",
            "BillingCheckout", "BillingPortal", "BillingMarginReport",
            "UnlinkLogin", "ChangeLoginRole", "TransferOwnership",

            // Whole-database administration (also household-only).
            "ExportData", "GetDataStatus", "ListTenants", "BackupNow", "ImportData", "SealRawArchive", "ReencryptSecrets", "OffboardTenant",

            // The plugin host allowlist decision is installation-wide and disconnects other tenants' connections (also household-only).
            "PendingPluginHosts", "DecidePluginHost",
        ]),
    ];

    /// <summary>
    /// Endpoints that carry no acting login by design. <c>ResolveUser</c> runs before a login maps to a tenant. <c>ListLinkedLogins</c> is how the Web app
    /// revalidates a session ("is this login still linked to its tenant?"): an unlinked login has no role in the old tenant, so a role check would turn
    /// the definite "no longer linked" answer into a 403 that the Web app reads as "API unreachable", and the stale session would never be signed out.
    /// Authenticated by the API key (and tenant signature) like everything else, but never role-checked.
    /// </summary>
    internal static readonly IReadOnlySet<string> NoLogin = new HashSet<string>(StringComparer.Ordinal) { "ResolveUser", "ListLinkedLogins" };

    /// <summary>Endpoint name to the role it needs.</summary>
    internal static readonly IReadOnlyDictionary<string, TenantRole> Required = Groups
        .SelectMany(g => g.Names.Select(n => (n, g.Role)))
        .ToDictionary(x => x.n, x => x.Role, StringComparer.Ordinal);

    /// <summary>POSTs (or other non-GET verbs) that read only, so they may stay at Viewer.</summary>
    internal static readonly IReadOnlySet<string> ReadOnlyNonGets = new HashSet<string>(StringComparer.Ordinal)
    {
        "PlanDebtPayoff", "SimulateFire", "SimulateGoal", "SimulateGrowth", "SimulateLadder", "SimulatePast", "SimulateRefinance",
        "EstimateTax", "ProjectPayStub", "AskQuery", "RunQuery", "LocalAiEvaluate", "RedeemLinkCode",
    };

    /// <summary>The role an endpoint needs; null when it is declared as carrying no login. Unknown or unnamed endpoints need an Owner.</summary>
    internal static TenantRole? RequiredFor(string? endpointName) =>
        endpointName is not null && NoLogin.Contains(endpointName) ? null
        : endpointName is not null && Required.TryGetValue(endpointName, out var role) ? role
        : TenantRole.Owner;
}
