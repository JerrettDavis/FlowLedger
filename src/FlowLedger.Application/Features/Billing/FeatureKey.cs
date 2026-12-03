namespace FlowLedger.Application.Features.Billing;

/// <summary>Stable, lower-case dotted identifier of a gated capability (for example <c>tax.estimator</c>).</summary>
internal readonly record struct FeatureKey
{
    public string Value { get; }

    private FeatureKey(string value) => Value = value;

    public static FeatureKey From(string value) =>
        TryFrom(value, out var key) ? key : throw new ArgumentException($"'{value}' is not a feature key (lower-case dotted segments, for example tax.estimator).", nameof(value));

    public static bool TryFrom(string? value, out FeatureKey key)
    {
        key = default;
        if (string.IsNullOrEmpty(value) || !IsWellFormed(value))
        {
            return false;
        }

        key = new FeatureKey(value);
        return true;
    }

    public override string ToString() => Value ?? string.Empty;

    /// <summary>Dot-separated segments, each starting with a lower-case letter followed by lower-case letters or digits.</summary>
    private static bool IsWellFormed(string value)
    {
        var segmentStart = true;
        foreach (var c in value)
        {
            if (c == '.')
            {
                if (segmentStart)
                {
                    return false;
                }

                segmentStart = true;
            }
            else if (c is >= 'a' and <= 'z' || (!segmentStart && c is >= '0' and <= '9'))
            {
                segmentStart = false;
            }
            else
            {
                return false;
            }
        }

        return !segmentStart;
    }
}
