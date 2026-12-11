namespace FlowLedger.E2E.Tests;

using Deque.AxeCore.Commons;
using Deque.AxeCore.Playwright;
using FluentAssertions;
using Microsoft.Playwright;

/// <summary>
/// axe-core sweep of the operator setup wizard (#312) in light and dark: the landing step and then every step in turn, because each step renders
/// different fields, help and status chips. The route-level sweep in <see cref="AccessibilityTests"/> only sees the step the wizard resumes at.
/// </summary>
[Collection("E2E Collection")]
[Trait("Category", "A11y")]
public class SetupAccessibilityTests : E2ETestBase
{
    private static readonly string[] FailingImpacts = ["serious", "critical"];

    [E2ETheory(DisplayName = "Setup wizard: no serious or critical axe violations on any step")]
    [InlineData("light")]
    [InlineData("dark")]
    public async Task Every_setup_step_has_no_serious_axe_violations(string scheme)
    {
        await Page!.SetViewportSizeAsync(1440, 900);
        await Page.EmulateMediaAsync(new PageEmulateMediaOptions { ColorScheme = scheme == "dark" ? ColorScheme.Dark : ColorScheme.Light });
        await NavigateAsync("/setup");
        await WaitForLoadAsync();
        await Page.WaitForTimeoutAsync(1_000);

        var steps = Page.Locator("nav[aria-label='Setup steps'] button");
        var count = await steps.CountAsync();
        var failures = new List<string>();
        await Audit("landing step");
        for (var i = 0; i < count; i++)
        {
            var name = (await steps.Nth(i).InnerTextAsync()).Replace('\n', ' ').Trim();
            await steps.Nth(i).ClickAsync();
            await Page.WaitForTimeoutAsync(300);
            await Audit(name);
        }

        failures.Should().BeEmpty($"/setup ({scheme}) should have no serious or critical accessibility violations on any of its {count} steps");
        AssertNoPageErrors();

        async Task Audit(string step)
        {
            var results = await Page!.RunAxe(new AxeRunOptions
            {
                RunOnly = new RunOnlyOptions { Type = "tag", Values = ["wcag2a", "wcag2aa", "wcag21a", "wcag21aa", "best-practice"] },
            });
            failures.AddRange(results.Violations.Where(v => FailingImpacts.Contains(v.Impact))
                .Select(v => $"{step}: {v.Id} [{v.Impact}] {v.Help}: {string.Join(" | ", v.Nodes.Take(3).Select(n => n.Target.ToString()))}"));
        }
    }

    [E2ETheory(DisplayName = "Onboarding hub: no serious or critical axe violations, and the next action is keyboard reachable")]
    [InlineData("light")]
    [InlineData("dark")]
    public async Task The_onboarding_hub_has_no_serious_axe_violations_and_a_reachable_next_action(string scheme)
    {
        await Page!.SetViewportSizeAsync(1440, 900);
        await Page.EmulateMediaAsync(new PageEmulateMediaOptions { ColorScheme = scheme == "dark" ? ColorScheme.Dark : ColorScheme.Light });
        await NavigateAsync("/setup/hub");
        await WaitForLoadAsync();
        await Page.WaitForTimeoutAsync(1_000);

        var next = Page.Locator("a#hub-next-action, a#hub-open-wizard");
        await next.First.WaitForAsync();
        (await next.First.GetAttributeAsync("href")).Should().Contain("setup");
        for (var i = 0; i < 250 && !await Page.EvaluateAsync<bool>("() => document.activeElement && (document.activeElement.id === 'hub-next-action' || document.activeElement.id === 'hub-open-wizard')"); i++)
        {
            await Page.Keyboard.PressAsync("Tab");
        }

        (await Page.EvaluateAsync<bool>("() => document.activeElement && (document.activeElement.id === 'hub-next-action' || document.activeElement.id === 'hub-open-wizard')"))
            .Should().BeTrue("the one-click next action can be reached with the keyboard alone");

        var results = await Page.RunAxe(new AxeRunOptions
        {
            RunOnly = new RunOnlyOptions { Type = "tag", Values = ["wcag2a", "wcag2aa", "wcag21a", "wcag21aa", "best-practice"] },
        });
        results.Violations.Where(v => FailingImpacts.Contains(v.Impact))
            .Select(v => $"{v.Id} [{v.Impact}] {v.Help}: {string.Join(" | ", v.Nodes.Take(3).Select(n => n.Target.ToString()))}")
            .Should().BeEmpty($"/setup/hub ({scheme}) should have no serious or critical accessibility violations");
        AssertNoPageErrors();
    }
}
