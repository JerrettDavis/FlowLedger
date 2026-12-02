using System.Globalization;

namespace FlowLedger.Application.Features.Billing;

/// <summary>
/// A feature release train (ADR 0024), written <c>Year.Sequence</c> (for example <c>2026.1</c>). Trains are totally ordered; bugfix and
/// security releases are patch versions inside a train and are never a train of their own, so they are always covered.
/// </summary>
[System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Auto)]
internal readonly record struct ReleaseTrain(int Year, int Sequence) : IComparable<ReleaseTrain>
{
    public int CompareTo(ReleaseTrain other) => Year != other.Year ? Year.CompareTo(other.Year) : Sequence.CompareTo(other.Sequence);

    public static bool operator <(ReleaseTrain a, ReleaseTrain b) => a.CompareTo(b) < 0;

    public static bool operator >(ReleaseTrain a, ReleaseTrain b) => a.CompareTo(b) > 0;

    public static bool operator <=(ReleaseTrain a, ReleaseTrain b) => a.CompareTo(b) <= 0;

    public static bool operator >=(ReleaseTrain a, ReleaseTrain b) => a.CompareTo(b) >= 0;

    public static ReleaseTrain Parse(string text) =>
        TryParse(text, out var train) ? train : throw new FormatException($"'{text}' is not a release train (expected Year.Sequence, for example 2026.1).");

    public static bool TryParse(string? text, out ReleaseTrain train)
    {
        train = default;
        var parts = text?.Split('.');
        if (parts is not { Length: 2 }
            || !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var year)
            || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var sequence)
            || year < 2000 || sequence < 1)
        {
            return false;
        }

        train = new ReleaseTrain(year, sequence);
        return true;
    }

    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"{Year}.{Sequence}");
}
