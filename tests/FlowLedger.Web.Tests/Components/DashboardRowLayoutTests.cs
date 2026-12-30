using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Bunit;
using FlowLedger.TestSupport.Builders;
using FlowLedger.Web.ApiClient;
using FlowLedger.Web.Components.Pages;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MudBlazor.Services;

namespace FlowLedger.Web.Tests.Components;

/// <summary>
/// #395: the Dismiss button in a dashboard list row used to move with the row's text, because the amount and the button sat
/// in a flex row beside a left block of unbounded width. They now live in their own right-hand column, so these tests pin
/// both the markup (the action is in that column, never inside the text) and the CSS that fixes the column in place.
/// </summary>
public sealed class DashboardRowLayoutTests : BunitContext, IAsyncLifetime
{
    private const string ShortReason = "Possible duplicate charge";
    private const string LongReason = "Unusually large for Shopping: $348.69 vs typical $47.50";

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private sealed class Handler(string activityJson) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var json = request.RequestUri!.AbsolutePath switch
            {
                "/api/dashboard/activity" => activityJson,
                "/api/accounts" => "[]",
                _ => "null",
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") });
        }
    }

    private static string ActivityJson()
    {
        var short1 = TransactionDtoBuilder.A().WithMerchant("ACH: EXAMPLE PAYMENTS").WithAmount(5.49m).Build();
        var long1 = TransactionDtoBuilder.A().WithMerchant("A very long merchant name that keeps going on and on Ltd").WithAmount(1234567.89m).Build();
        // Pending is not filtered by the selected history range, so this row renders whatever today's date is.
        var pending = TransactionDtoBuilder.A().WithMerchant("Corner Cafe").WithAmount(4.5m).WithStatus("Pending").Build();

        return JsonSerializer.Serialize(new
        {
            recentPosted = Array.Empty<object>(),
            pending = new[] { pending },
            pendingNetAmount = 0m,
            large = Array.Empty<object>(),
            largeThreshold = 250m,
            suspicious = new object[]
            {
                new { transaction = short1, reasons = new[] { ShortReason } },
                new { transaction = long1, reasons = new[] { ShortReason, LongReason } },
            },
            moneyInLast30Days = 0m,
            moneyOutLast30Days = 0m,
            transfersExcluded = 0,
        }, Web);
    }

    private IRenderedComponent<Home> RenderHome()
    {
        Services.AddMudServices();
        Services.AddSingleton(new FlowLedgerApiClient(
            new HttpClient(new Handler(ActivityJson())) { BaseAddress = new Uri("http://localhost") }, NullLogger<FlowLedgerApiClient>.Instance));
        JSInterop.Mode = JSRuntimeMode.Loose;
        this.AddAuthorization();
        var cut = Render<Home>();
        cut.WaitForState(() => !cut.Markup.Contains("Loading dashboard"));
        cut.WaitForAssertion(() => cut.FindAll("[data-testid=suspicious-row]").Should().HaveCount(2));
        return cut;
    }

    [Fact]
    public void Suspicious_rows_keep_the_dismiss_button_in_the_right_hand_column_whatever_the_text_says()
    {
        var cut = RenderHome();

        foreach (var row in cut.FindAll("[data-testid=suspicious-row]"))
        {
            var columns = row.Children;
            columns.Should().HaveCount(2, "a text column and an amount/action column, nothing that can wrap around them");
            columns[0].ClassList.Should().Contain("fl-widget-row__text");
            columns[1].ClassList.Should().Contain("fl-widget-row__end");

            var dismiss = columns[1].QuerySelector("button[aria-label^='Dismiss alert']");
            dismiss.Should().NotBeNull("the button belongs to the fixed column, so the reason chips cannot push it around");
            dismiss!.ClassList.Should().Contain("fl-widget-row__action");
            columns[0].QuerySelector("button").Should().BeNull();
        }
    }

    [Fact]
    public void Reason_chips_stay_in_the_text_column_however_many_there_are()
    {
        var cut = RenderHome();

        var rows = cut.FindAll("[data-testid=suspicious-row]");
        rows[0].QuerySelectorAll(".fl-widget-row__text .mud-chip").Should().HaveCount(1);
        rows[1].QuerySelectorAll(".fl-widget-row__text .mud-chip").Should().HaveCount(2);
        rows.SelectMany(r => r.Children[1].QuerySelectorAll(".mud-chip")).Should().BeEmpty();
    }

    [Fact]
    public void Activity_lists_use_the_same_row_so_their_amounts_line_up_at_the_card_edge()
    {
        var cut = RenderHome();

        var pendingRows = cut.FindAll(".fl-widget-row").Where(r => r.TextContent.Contains("Corner Cafe")).ToList();
        pendingRows.Should().ContainSingle();
        pendingRows[0].Children[1].ClassList.Should().Contain("fl-widget-row__end");
        pendingRows[0].Children[1].TextContent.Should().Contain("$4.50");
    }

    [Fact]
    public void Row_css_gives_the_text_the_leftover_width_and_pins_the_action_column()
    {
        var css = RepoFiles.Read("wwwroot/app.css");

        Block(css, ".fl-widget-row").Should().MatchRegex(@"display:\s*grid").And.MatchRegex(@"grid-template-columns:\s*minmax\(0,\s*1fr\)\s+auto");
        Block(css, ".fl-widget-row").Should().MatchRegex(@"align-items:\s*start");
        Block(css, ".fl-widget-row__text").Should().Contain("min-width: 0", "otherwise a long unbroken name or chip widens the track and pushes the button");
        Block(css, ".fl-widget-row__end").Should().Contain("justify-content: flex-end");
        Block(css, ".fl-widget-row__action").Should().MatchRegex(@"min-width:\s*\d").And.Contain("flex: none");
    }

    private static string Block(string css, string selector) =>
        Regex.Match(css, Regex.Escape(selector) + @"\s*\{(?<body>[^}]*)\}").Groups["body"].Value;

    Task IAsyncLifetime.DisposeAsync() => base.DisposeAsync().AsTask();

    Task IAsyncLifetime.InitializeAsync() => Task.CompletedTask;
}
