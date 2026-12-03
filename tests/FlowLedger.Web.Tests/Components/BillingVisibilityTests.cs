using System.Net;
using Bunit;
using FlowLedger.Web.ApiClient;
using FlowLedger.Web.Components.Layout;
using FlowLedger.Web.Connections;
using FlowLedger.Web.Shared;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor;
using MudBlazor.Services;

namespace FlowLedger.Web.Tests.Components;

/// <summary>ADR 0024 B4: billing UI is invisible by default, and a 402 from linking a bank is explained with a way to the Subscription page.</summary>
public sealed class BillingVisibilityTests : BunitContext, IAsyncLifetime
{
    private void ArrangeNav(string? mode)
    {
        Services.AddMudServices();
        Services.AddSingleton(new FlowLedger.Web.Auth.OidcOptions());
        Services.AddSingleton<IConfiguration>(new ConfigurationBuilder()
            .AddInMemoryCollection(mode is null ? [] : new Dictionary<string, string?> { ["Billing:Mode"] = mode })
            .Build());
        JSInterop.Mode = JSRuntimeMode.Loose;
        this.AddAuthorization();
    }

    [Fact]
    public void The_nav_has_no_subscription_entry_by_default()
    {
        ArrangeNav(null);

        var cut = Render<NavMenu>();

        cut.FindAll("a[href='account/subscription']").Should().BeEmpty();
        cut.Markup.Should().NotContain("Subscription<");
    }

    [Fact]
    public void The_nav_has_no_subscription_entry_when_billing_is_Disabled()
    {
        ArrangeNav("Disabled");

        Render<NavMenu>().FindAll("a[href='account/subscription']").Should().BeEmpty();
    }

    [Fact]
    public void The_nav_lists_the_subscription_page_when_billing_is_Enabled()
    {
        ArrangeNav("Enabled");

        var cut = Render<NavMenu>();

        cut.Find("a[href='account/subscription']").TextContent.Should().Contain("Subscription");
    }

    [Theory]
    [InlineData("Enabled", true)]
    [InlineData("enabled", true)]
    [InlineData("Disabled", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Billing_is_on_only_for_an_explicit_Enabled(string? mode, bool expected)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Billing:Mode"] = mode }).Build();

        BillingUi.IsEnabled(config).Should().Be(expected);
        BillingUi.IsEnabled(null).Should().BeFalse();
    }

    [Fact]
    public void A_402_is_recognised_as_subscription_required_and_other_failures_are_not()
    {
        BillingUi.IsSubscriptionRequired(new ApiClientException("x", HttpStatusCode.PaymentRequired)).Should().BeTrue();
        BillingUi.IsSubscriptionRequired(new ApiClientException("x", HttpStatusCode.BadGateway)).Should().BeFalse();
        BillingUi.IsSubscriptionRequired(new InvalidOperationException()).Should().BeFalse();
    }

    [Fact]
    public void The_problem_toast_for_a_402_explains_and_offers_the_subscription_page()
    {
        var toast = ProblemToast.From(new ApiClientException("Couldn't start the bank connection (server returned 402).", HttpStatusCode.PaymentRequired), "Connect", DateTimeOffset.UtcNow);

        toast.Severity.Should().Be(Severity.Warning);
        toast.OfferSubscribe.Should().BeTrue();
        toast.OfferReconnect.Should().BeFalse();
        toast.Message.Should().Contain("active subscription").And.Contain("existing data is untouched");
    }

    [Fact]
    public void A_non_402_failure_does_not_offer_the_subscription_page()
    {
        ProblemToast.From(new ApiClientException("boom", HttpStatusCode.InternalServerError), "Sync", DateTimeOffset.UtcNow)
            .OfferSubscribe.Should().BeFalse();
    }

    [Theory]
    [InlineData("https://checkout.stripe.com/c/pay_1", true)]
    [InlineData("http://checkout.stripe.com/c/pay_1", false)]
    [InlineData("javascript:alert(1)", false)]
    [InlineData("/relative", false)]
    [InlineData(null, false)]
    public void Only_absolute_https_addresses_are_followed(string? url, bool expected) => BillingUi.IsSafeRedirect(url).Should().Be(expected);

    Task IAsyncLifetime.DisposeAsync() => base.DisposeAsync().AsTask();

    Task IAsyncLifetime.InitializeAsync() => Task.CompletedTask;
}
