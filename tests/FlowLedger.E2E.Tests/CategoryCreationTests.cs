namespace FlowLedger.E2E.Tests;

using Microsoft.Playwright;

/// <summary>The category picker lets a user create their own category on the spot (beyond the defaults).</summary>
[Collection("E2E Collection")]
[Trait("Category", "E2E")]
public class CategoryCreationTests : E2ETestBase
{
    [E2EFact(DisplayName = "Categories: a new category can be created from a transaction's category picker")]
    public async Task Transactions_PickerCreatesAUserCategory()
    {
        await NavigateAsync("/transactions");
        await WaitForLoadAsync();
        await AssertNoErrorAlertVisible();
        await WaitForGridDataAsync("[aria-label='Transactions table']");

        var name = $"Giving/E2E Test {Guid.NewGuid().ToString("N")[..6]}";
        await Page!.Locator("button[aria-label^='Change category for'], [aria-label^='Change category for'] button").First.ClickAsync();
        await Page.GetByRole(AriaRole.Menuitem, new() { Name = "Search or create a category…" }).ClickAsync();

        var picker = Page.GetByRole(AriaRole.Dialog).GetByRole(AriaRole.Combobox).Or(Page.GetByRole(AriaRole.Dialog).GetByRole(AriaRole.Textbox)).First;
        await picker.FillAsync(name);
        await Page.GetByText($"Create “{name}”").First.ClickAsync();

        await Assertions.Expect(Page.GetByText($"Created category {name}").First).ToBeVisibleAsync(new() { Timeout = 30_000 });
        await Page.GetByRole(AriaRole.Button, new() { Name = "Use this category" }).ClickAsync();
        AssertNoPageErrors();
    }

    [E2EFact(DisplayName = "Tax profile: saved demographics persist across a reload")]
    public async Task TaxProfile_PersistsAcrossReload()
    {
        await NavigateAsync("/settings/tax");
        await WaitForLoadAsync();
        await AssertNoErrorAlertVisible();

        await Page!.GetByLabel("State income tax rate %").FillAsync("4.5");
        await Page.GetByRole(AriaRole.Button, new() { Name = "Save tax profile" }).ClickAsync();
        await Assertions.Expect(Page.GetByText("Tax profile saved").First).ToBeVisibleAsync(new() { Timeout = 30_000 });

        await NavigateAsync("/settings/tax");
        await WaitForLoadAsync();
        await Assertions.Expect(Page.GetByLabel("State income tax rate %")).ToHaveValueAsync(new System.Text.RegularExpressions.Regex("^4[.,]5"), new() { Timeout = 30_000 });
        AssertNoPageErrors();
    }
}
