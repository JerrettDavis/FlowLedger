namespace FlowLedger.E2E.Tests;

using FluentAssertions;
using Microsoft.Playwright;

/// <summary>E2E smoke tests for the tax estimate page: it loads, estimates from typed wages, and shows what is still due.</summary>
[Collection("E2E Collection")]
[Trait("Category", "E2E")]
public class TaxTests : E2ETestBase
{
    [E2EFact(DisplayName = "Tax: page title and heading")]
    public async Task Tax_PageTitleAndHeading()
    {
        await NavigateAsync("/tax");
        await WaitForLoadAsync();
        await AssertNoErrorAlertVisible();
        (await Page!.TitleAsync()).Should().Contain("Tax estimate");
        await Assertions.Expect(Page.GetByRole(AriaRole.Heading, new() { Name = "Tax estimate" }).First).ToBeVisibleAsync();
        AssertNoPageErrors();
    }

    [E2EFact(DisplayName = "Tax: typed wages produce an estimate with what is still due")]
    public async Task Tax_TypedWagesProduceAnEstimate()
    {
        await NavigateAsync("/tax");
        await WaitForLoadAsync();
        await AssertNoErrorAlertVisible();

        await Page!.GetByLabel("Gross wages").First.FillAsync("100000");
        await Page.GetByRole(AriaRole.Button, new() { Name = "Estimate" }).ClickAsync();

        await Assertions.Expect(Page.GetByText("Total tax burden").First).ToBeVisibleAsync(new() { Timeout = 30_000 });
        await Assertions.Expect(Page.GetByText("What's still due").First).ToBeVisibleAsync();
        await Assertions.Expect(Page.GetByText("Not tax advice", new() { Exact = false }).First).ToBeVisibleAsync();
        AssertNoPageErrors();
    }

    [E2EFact(DisplayName = "Tax: nav link is present")]
    public async Task Tax_NavLinkIsPresent()
    {
        await NavigateAsync("/tax");
        await WaitForLoadAsync();
        (await Page!.GetByRole(AriaRole.Link, new() { Name = "Tax estimate" }).CountAsync()).Should().BeGreaterThan(0);
        AssertNoPageErrors();
    }
}
