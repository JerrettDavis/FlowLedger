namespace FlowLedger.Infrastructure.InvoiceNinja;

/// <summary><c>InvoiceNinja</c> configuration. Off by default: with <see cref="Enabled"/> false the plugin reports Disabled and refuses every operation.</summary>
internal sealed class InvoiceNinjaOptions
{
    public const string SectionName = "InvoiceNinja";

    /// <summary><c>InvoiceNinja__Enabled</c>.</summary>
    public bool Enabled { get; set; }

    /// <summary><c>InvoiceNinja__CallsPaused</c>: kill switch for every outbound Invoice Ninja call (the shared connector call guard).</summary>
    public bool CallsPaused { get; set; }
}
