using System.Reflection;
using System.Text.RegularExpressions;
using FlowLedger.Application.Features.Billing;
using FluentAssertions;

namespace FlowLedger.Architecture.Tests;

/// <summary>
/// ADR 0024: "an architecture test fails if a gated endpoint lacks [RequiresFeature]". The feature catalogue is the source of truth for which
/// features are gated over HTTP; the checks run in both directions so neither side can drift: every such feature has an attributed endpoint
/// class, every attributed class names a catalogue feature, and the attribute is the one the group actually enforces.
/// </summary>
public sealed class FeatureGatingRuleTests
{
    private static readonly Assembly Api = typeof(FlowLedger.Api.Endpoints.AccountVersioning).Assembly;

    private static List<(Type Type, string Key)> AttributedEndpointClasses() =>
        Api.GetTypes()
            .Select(t => (Type: t, Attribute: t.GetCustomAttribute<RequiresFeatureAttribute>(inherit: false)))
            .Where(x => x.Attribute is not null)
            .Select(x => (x.Type, x.Attribute!.FeatureKey))
            .ToList();

    [Fact]
    public void Every_feature_that_gates_endpoints_has_an_endpoint_class_carrying_RequiresFeature()
    {
        var attributed = AttributedEndpointClasses().Select(a => a.Key).ToHashSet(StringComparer.Ordinal);

        var missing = FeatureCatalogue.All
            .Where(f => f.GatesEndpoints && !attributed.Contains(f.Key.Value))
            .Select(f => f.Key.Value)
            .ToList();

        missing.Should().BeEmpty("a gated feature needs an endpoint class marked [RequiresFeature(\"<key>\")] and mapped through RequireFeatureOf");
    }

    [Fact]
    public void Every_RequiresFeature_names_a_catalogue_feature_that_declares_it_gates_endpoints()
    {
        var offenders = AttributedEndpointClasses()
            .Where(a => !FeatureKey.TryFrom(a.Key, out var key) || FeatureCatalogue.Find(key) is not { GatesEndpoints: true })
            .Select(a => $"{a.Type.Name}: '{a.Key}'")
            .ToList();

        offenders.Should().BeEmpty();
    }

    [Fact]
    public void RequiresFeature_is_only_placed_on_static_endpoint_classes()
    {
        AttributedEndpointClasses()
            .Where(a => !(a.Type.IsAbstract && a.Type.IsSealed) || !a.Type.Name.EndsWith("Endpoints", StringComparison.Ordinal))
            .Select(a => a.Type.Name)
            .Should().BeEmpty();
    }

    [Fact]
    public void Catalogue_keys_are_unique_and_every_endpoint_gating_feature_is_granted_by_a_shipped_plan()
    {
        FeatureCatalogue.All.Select(f => f.Key).Should().OnlyHaveUniqueItems();

        // Plan membership is configuration (appsettings.json): the base plan, every add-on and every package list feature keys.
        using var settings = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(FindRepoRoot(), "src", "FlowLedger.Api", "appsettings.json")));
        var billing = settings.RootElement.GetProperty("Billing");
        var granted = new HashSet<string>(StringComparer.Ordinal);
        void Collect(System.Text.Json.JsonElement owner)
        {
            if (owner.TryGetProperty("Features", out var features))
            {
                granted.UnionWith(features.EnumerateArray().Select(f => f.GetString()!));
            }
        }

        Collect(billing.GetProperty("BasePlan"));
        billing.GetProperty("AddOns").EnumerateArray().ToList().ForEach(Collect);
        billing.GetProperty("Packages").EnumerateArray().ToList().ForEach(Collect);

        granted.Except(FeatureCatalogue.All.Select(f => f.Key.Value)).Should().BeEmpty("config may only list catalogue features");
        FeatureCatalogue.All.Where(f => f.GatesEndpoints).Select(f => f.Key.Value).Except(granted).Should().BeEmpty(
            "a gated feature that no shipped plan grants could never be used once billing is enabled");
    }

    /// <summary>The attribute only counts if the group is mapped through it: each attributed file calls RequireFeatureOf(typeof(ThatClass)) and no other file does.</summary>
    [Fact]
    public void The_attribute_and_the_RequireFeatureOf_mapping_appear_together_in_the_same_endpoint_file()
    {
        var root = FindRepoRoot();
        var endpointsDir = Path.Combine(root, "src", "FlowLedger.Api", "Endpoints");
        var mapped = new Regex(@"RequireFeatureOf\(\s*typeof\((\w+)\)\s*\)", RegexOptions.ExplicitCapture | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));
        var problems = new List<string>();

        foreach (var file in Directory.EnumerateFiles(endpointsDir, "*.cs"))
        {
            var text = File.ReadAllText(file);
            var name = Path.GetFileName(file);
            if (name == "FeatureGating.cs")
            {
                continue;
            }

            var attributedClasses = Regex.Matches(text, @"\[RequiresFeature\([^)]*\)\]\s*(?:internal\s+|public\s+)?static\s+class\s+(\w+)",
                RegexOptions.ExplicitCapture | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2)).Select(m => m.Groups[1].Value).ToList();
            var mappedClasses = mapped.Matches(text).Select(m => m.Groups[1].Value).ToList();

            problems.AddRange(attributedClasses.Except(mappedClasses).Select(c => $"{name}: {c} is [RequiresFeature] but never mapped through RequireFeatureOf(typeof({c}))"));
            problems.AddRange(mappedClasses.Except(attributedClasses).Select(c => $"{name}: RequireFeatureOf(typeof({c})) without [RequiresFeature] on {c}"));
        }

        problems.Should().BeEmpty();
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "FlowLedger.slnx")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("Repository root (FlowLedger.slnx) not found.");
    }
}
