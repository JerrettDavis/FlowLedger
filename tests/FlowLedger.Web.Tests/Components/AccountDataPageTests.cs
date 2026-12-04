using System.Net;
using Bunit;
using FlowLedger.Web.ApiClient;
using FlowLedger.Web.Components.Pages;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MudBlazor.Services;

namespace FlowLedger.Web.Tests.Components;

/// <summary>#316: "Export my data" on the Your data page downloads the tenant's own zip from the self-service route, and the footer links follow sign-up availability.</summary>
public sealed class AccountDataPageTests : BunitContext, IAsyncLifetime
{
    private sealed class Handler(HttpStatusCode code) : HttpMessageHandler
    {
        public List<string> Paths { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Paths.Add(request.RequestUri!.PathAndQuery);
            return Task.FromResult(new HttpResponseMessage(code) { Content = new ByteArrayContent([1, 2, 3]) });
        }
    }

    private Handler Arrange(HttpStatusCode code)
    {
        var handler = new Handler(code);
        Services.AddMudServices();
        Services.AddSingleton(new FlowLedgerApiClient(
            new HttpClient(handler) { BaseAddress = new Uri("http://localhost") }, NullLogger<FlowLedgerApiClient>.Instance));
        JSInterop.Mode = JSRuntimeMode.Loose;
        return handler;
    }

    [Fact]
    public void The_export_button_calls_the_self_service_route_not_the_household_admin_one_and_triggers_a_download()
    {
        var handler = Arrange(HttpStatusCode.OK);
        var cut = Render<AccountDataPage>();

        cut.Find("[data-testid=account-export]").Click();

        cut.WaitForAssertion(() => cut.Find("[data-testid=account-export-done]"));
        handler.Paths.Should().Equal("/api/account/export");
        JSInterop.Invocations.Should().Contain(i => i.Identifier == "flowledgerDownload" && ((string)i.Arguments[0]!).StartsWith("flowledger-my-data-", StringComparison.Ordinal));
    }

    [Fact]
    public void A_failed_export_does_not_claim_a_download_started()
    {
        Arrange(HttpStatusCode.InternalServerError);
        var cut = Render<AccountDataPage>();

        cut.Find("[data-testid=account-export]").Click();

        cut.WaitForAssertion(() => cut.Find("[data-testid=account-export]").HasAttribute("disabled").Should().BeFalse());
        cut.FindAll("[data-testid=account-export-done]").Should().BeEmpty();
        JSInterop.Invocations.Should().NotContain(i => i.Identifier == "flowledgerDownload");
    }

    [Fact]
    public void The_page_has_one_heading_and_a_labelled_status_region()
    {
        Arrange(HttpStatusCode.OK);

        var cut = Render<AccountDataPage>();

        cut.FindAll("h1").Should().HaveCount(1);
        cut.Find("[role=status][aria-live=polite]").Should().NotBeNull();
    }

    Task IAsyncLifetime.DisposeAsync() => base.DisposeAsync().AsTask();

    Task IAsyncLifetime.InitializeAsync() => Task.CompletedTask;
}
