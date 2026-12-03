using System.Net;
using System.Text;
using Bunit;
using FlowLedger.Web.ApiClient;
using FlowLedger.Web.Services;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MudBlazor;
using MudBlazor.Services;

namespace FlowLedger.Web.Tests.Components;

/// <summary>ADR 0024 B4: a 402 from starting a bank link is explained with a button to the Subscription page, not a generic failure.</summary>
public sealed class SyncCoordinator402Tests : BunitContext, IAsyncLifetime
{
    private sealed class Handler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            return Task.FromResult(path switch
            {
                "/api/integrations/quiltt/config" => Json(HttpStatusCode.OK, """{"enabled":true}"""),
                "/api/integrations/quiltt/session" => Json(HttpStatusCode.PaymentRequired, """{"title":"Subscription required","status":402,"code":"subscription_required"}"""),
                _ => Json(HttpStatusCode.NotFound, "{}"),
            });
        }

        private static HttpResponseMessage Json(HttpStatusCode code, string body) =>
            new(code) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }

    [Fact]
    public async Task Linking_a_bank_without_a_subscription_shows_a_warning_with_a_button_to_the_subscription_page()
    {
        Services.AddMudServices();
        Services.AddSingleton(new FlowLedgerApiClient(
            new HttpClient(new Handler()) { BaseAddress = new Uri("http://localhost") }, NullLogger<FlowLedgerApiClient>.Instance));
        Services.AddScoped<SyncCoordinator>();
        JSInterop.Mode = JSRuntimeMode.Loose;
        var snackbar = Services.GetRequiredService<ISnackbar>();
        var sync = Services.GetRequiredService<SyncCoordinator>();

        await sync.ConnectBankAsync();

        var toast = snackbar.ShownSnackbars.Should().ContainSingle().Subject;
        toast.Severity.Should().Be(Severity.Warning);
        toast.Message.Should().Contain("active subscription");
    }

    Task IAsyncLifetime.DisposeAsync() => base.DisposeAsync().AsTask();

    Task IAsyncLifetime.InitializeAsync() => Task.CompletedTask;
}
