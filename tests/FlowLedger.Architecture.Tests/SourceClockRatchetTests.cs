using System.Text.RegularExpressions;
using FluentAssertions;

namespace FlowLedger.Architecture.Tests;

/// <summary>
/// Ratchet for production code: nothing under src/ may read the wall clock directly (<c>DateTime</c>/<c>DateTimeOffset</c>
/// <c>.UtcNow</c>/<c>.Now</c>/<c>.Today</c>). Inject <see cref="TimeProvider"/> and call <c>GetUtcNow()</c> so tests can pin "now"
/// (the tax tables, month boundaries and sync windows all depend on it). The files that still do are listed with their counts in
/// <c>SourceClockBaseline.txt</c> next to this test. That list may only shrink: a new file or a higher count fails, and so does an
/// entry that is now higher than the code (lower or delete it). Both .cs and .razor files are scanned; <c>//</c> comment lines are not.
/// The companion <see cref="TestClockRatchetTests"/> covers tests/.
/// </summary>
public sealed class SourceClockRatchetTests
{
    private static readonly Regex ClockRead = new(@"\b(DateTime|DateTimeOffset)\.(UtcNow|Now|Today)\b", RegexOptions.Compiled);

    private static readonly string[] ScannedExtensions = [".cs", ".razor"];

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "FlowLedger.slnx")))
        {
            dir = dir.Parent;
        }

        dir.Should().NotBeNull("the repository root (FlowLedger.slnx) must be above the test binaries");
        return dir!.FullName;
    }

    private static string BaselinePath() => Path.Combine(RepoRoot(), "tests", "FlowLedger.Architecture.Tests", "SourceClockBaseline.txt");

    /// <summary>Path relative to src/ (forward slashes) to number of direct clock reads still allowed.</summary>
    private static Dictionary<string, int> Baseline()
    {
        var result = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var raw in File.ReadLines(BaselinePath()))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }

            var space = line.LastIndexOf(' ');
            space.Should().BePositive($"baseline line '{line}' must be '<path> <count>'");
            var path = line[..space].Trim();
            int.TryParse(line[(space + 1)..], out var count).Should().BeTrue($"baseline line '{line}' must end in a count");
            result.TryAdd(path, count).Should().BeTrue($"'{path}' is listed twice in the baseline");
        }

        return result;
    }

    private static Dictionary<string, int> Scan()
    {
        var root = Path.Combine(RepoRoot(), "src");
        var result = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            if (!ScannedExtensions.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }

            var relative = Path.GetRelativePath(root, file).Replace('\\', '/');
            var parts = relative.Split('/');
            if (parts.Contains("bin") || parts.Contains("obj"))
            {
                continue;
            }

            var count = File.ReadLines(file)
                .Where(line => !line.TrimStart().StartsWith("//", StringComparison.Ordinal))
                .Sum(line => ClockRead.Matches(line).Count);
            if (count > 0)
            {
                result[relative] = count;
            }
        }

        return result;
    }

    [Fact]
    public void Source_does_not_gain_new_wall_clock_reads()
    {
        var baseline = Baseline();
        var actual = Scan();

        var regressions = actual
            .Where(kv => !baseline.TryGetValue(kv.Key, out var allowed) || kv.Value > allowed)
            .Select(kv => $"src/{kv.Key}: {kv.Value} read(s), baseline {(baseline.TryGetValue(kv.Key, out var a) ? a : 0)}")
            .OrderBy(s => s, StringComparer.Ordinal)
            .ToList();

        regressions.Should().BeEmpty(
            "production code must not read DateTime/DateTimeOffset .UtcNow/.Now/.Today directly: inject TimeProvider and call GetUtcNow() instead " +
            "(do not add to tests/FlowLedger.Architecture.Tests/SourceClockBaseline.txt; it may only shrink)");
    }

    [Fact]
    public void The_source_clock_baseline_is_not_stale()
    {
        var baseline = Baseline();
        var actual = Scan();

        var stale = baseline
            .Where(kv => !actual.TryGetValue(kv.Key, out var now) || now < kv.Value)
            .Select(kv => $"src/{kv.Key}: baseline {kv.Value}, now {(actual.TryGetValue(kv.Key, out var n) ? n : 0)}; lower or remove the entry in SourceClockBaseline.txt")
            .OrderBy(s => s, StringComparer.Ordinal)
            .ToList();

        stale.Should().BeEmpty("the ratchet must tighten as wall-clock reads are replaced with TimeProvider");
    }

    [Fact]
    public void The_source_clock_baseline_is_sorted()
    {
        var keys = Baseline().Keys.ToList();

        keys.Should().Equal(keys.OrderBy(k => k, StringComparer.Ordinal), "keep SourceClockBaseline.txt sorted ordinally so diffs stay reviewable");
    }
}
