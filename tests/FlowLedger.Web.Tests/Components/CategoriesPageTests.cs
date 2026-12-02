using System.Net;
using System.Text;
using Bunit;
using FlowLedger.Web.ApiClient;
using FlowLedger.Web.Components.Pages;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MudBlazor.Services;

namespace FlowLedger.Web.Tests.Components;

/// <summary>The categories page: the "Add missing defaults" button posts to the additive restore endpoint.</summary>
public sealed class CategoriesPageTests : BunitContext, IAsyncLifetime
{
    private sealed class Handler : HttpMessageHandler
    {
        public List<(HttpMethod Method, string Path)> Calls { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            Calls.Add((request.Method, path));
            var json = path == "/api/categories/defaults"
                ? """{"added":3}"""
                : """[{"id":"11111111-1111-1111-1111-111111111111","path":"Food/Groceries","displayName":"Groceries","parentId":null,"isSystem":false,"version":1}]""";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") });
        }
    }

    private readonly Handler _handler = new();

    [Fact]
    public void Add_missing_defaults_posts_to_the_restore_endpoint()
    {
        Services.AddMudServices();
        Services.AddSingleton(new FlowLedgerApiClient(
            new HttpClient(_handler) { BaseAddress = new Uri("http://localhost") }, NullLogger<FlowLedgerApiClient>.Instance));
        JSInterop.Mode = JSRuntimeMode.Loose;
        var cut = Render<CategoriesPage>();

        cut.WaitForAssertion(() => cut.Find("button[aria-label='Add missing defaults to categories']"));
        cut.Find("button[aria-label='Add missing defaults to categories']").Click();

        cut.WaitForAssertion(() => _handler.Calls.Should().Contain((HttpMethod.Post, "/api/categories/defaults")));
    }

    Task IAsyncLifetime.DisposeAsync() => base.DisposeAsync().AsTask();

    Task IAsyncLifetime.InitializeAsync() => Task.CompletedTask;
}
