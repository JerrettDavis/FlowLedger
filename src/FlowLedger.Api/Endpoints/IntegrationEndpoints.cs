using FlowLedger.Application.Features.Integrations;
using Microsoft.AspNetCore.Mvc;

namespace FlowLedger.Api.Endpoints;

/// <summary>
/// The base integration layer: connect FlowLedger to other services over REST, SOAP/WSDL or signed webhooks. Credentials and
/// signing secrets are write-only: no endpoint returns them (a webhook's signing secret is shown once, when it is created or rotated).
/// </summary>
internal static class IntegrationEndpoints
{
    internal static IEndpointRouteBuilder MapIntegrationEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/integrations").WithTags("Integrations").RequireRateLimiting("api");

        group.MapGet("/", async (IntegrationService service, CancellationToken ct) => Results.Ok(new
        {
            integrations = await service.ListAsync(ct),
            canStoreSecrets = service.CanStoreSecrets,
            events = IntegrationEvents.All,
            limit = IntegrationService.MaxIntegrationsPerTenant,
        }))
        .WithName("ListIntegrations")
        .WithSummary("Integrations, never including credentials or signing secrets");

        group.MapPost("/", async ([FromBody] IntegrationSaveRequest r, IntegrationService service, CancellationToken ct) =>
            Saved(await service.SaveAsync(null, r, ct), StatusCodes.Status201Created))
        .WithName("CreateIntegration")
        .WithSummary("Create a REST, SOAP or webhook integration (a webhook's signing secret is returned once)")
        .RequireRateLimiting("write");

        group.MapPut("/{id:guid}", async (Guid id, [FromBody] IntegrationSaveRequest r, IntegrationService service, CancellationToken ct) =>
            Saved(await service.SaveAsync(id, r, ct), StatusCodes.Status200OK))
        .WithName("UpdateIntegration")
        .WithSummary("Update an integration (null credential keeps the stored one)")
        .RequireRateLimiting("write");

        group.MapDelete("/{id:guid}", async (Guid id, IntegrationService service, CancellationToken ct) =>
            await service.DeleteAsync(id, ct) ? Results.NoContent() : Results.NotFound())
        .WithName("DeleteIntegration")
        .WithSummary("Delete an integration and its delivery log")
        .RequireRateLimiting("write");

        group.MapPost("/{id:guid}/rotate-secret", async (Guid id, IntegrationService service, CancellationToken ct) =>
        {
            var (integration, secret, error) = await service.RotateSigningSecretAsync(id, ct);
            return integration is null
                ? Results.Problem(title: "Couldn't rotate the signing secret", detail: error, statusCode: StatusCodes.Status422UnprocessableEntity)
                : Results.Ok(new { integration, signingSecret = secret });
        })
        .WithName("RotateIntegrationSecret")
        .WithSummary("Issue a new webhook signing secret (shown once)")
        .RequireRateLimiting("write");

        group.MapGet("/{id:guid}/deliveries", async (Guid id, IntegrationService service, CancellationToken ct) =>
            Results.Ok(await service.DeliveriesAsync(id, ct)))
        .WithName("ListIntegrationDeliveries")
        .WithSummary("Recent calls and deliveries (status and timing only, never bodies)");

        group.MapPost("/{id:guid}/test", async (Guid id, IntegrationService service, CancellationToken ct) =>
        {
            var (result, error) = await service.TestWebhookAsync(id, ct);
            return result is null ? Failed("Test failed", error) : Results.Ok(result);
        })
        .WithName("TestIntegrationWebhook")
        .WithSummary("Send a test event to a webhook")
        .RequireRateLimiting("write");

        group.MapPost("/{id:guid}/rest/call", async (Guid id, [FromBody] RestCallRequest r, IntegrationService service, CancellationToken ct) =>
        {
            var (result, error) = await service.CallRestAsync(id, r, ct);
            return result is null ? Failed("Request not sent", error) : Results.Ok(result);
        })
        .WithName("CallRestIntegration")
        .WithSummary("Send one request to a REST integration (base URL + path)")
        .RequireRateLimiting("write");

        group.MapPost("/{id:guid}/soap/operations", async (Guid id, IntegrationService service, CancellationToken ct) =>
            Results.Ok(await service.SoapOperationsAsync(id, ct)))
        .WithName("ListSoapOperations")
        .WithSummary("Fetch the WSDL and list its operations")
        .RequireRateLimiting("write");

        group.MapPost("/{id:guid}/soap/invoke", async (Guid id, [FromBody] SoapInvokeRequest r, IntegrationService service, CancellationToken ct) =>
        {
            var (result, error) = await service.SoapInvokeAsync(id, r, ct);
            return result is null ? Failed("Request not sent", error) : Results.Ok(result);
        })
        .WithName("InvokeSoapOperation")
        .WithSummary("Call one operation of a SOAP integration")
        .RequireRateLimiting("write");

        group.MapPluginEndpoints();
        group.MapPluginHostEndpoints();

        var books = group.MapGroup("/quickbooks").AddEndpointFilter(QuickBooksErrorsAsync);
        books.MapGet("/status", (IQuickBooksConnection connection, CancellationToken ct) => connection.StatusAsync(ct))
            .WithName("QuickBooksStatus");
        books.MapPost("/setup", async (QuickBooksSetup setup, IQuickBooksConnection connection, CancellationToken ct) =>
        {
            await connection.ConfigureAsync(setup, ct);
            return Results.NoContent();
        }).WithName("SetupQuickBooks").RequireRateLimiting("write");
        books.MapPost("/connect", async (IQuickBooksConnection connection, CancellationToken ct) =>
            Results.Ok(new { url = await connection.BeginAsync(ct) }))
            .WithName("ConnectQuickBooks").RequireRateLimiting("write");
        books.MapPost("/callback", async (QuickBooksCallback callback, IQuickBooksConnection connection, CancellationToken ct) =>
            await connection.CompleteAsync(callback, ct) ? Results.NoContent() : Results.BadRequest())
            .WithName("CompleteQuickBooks").RequireRateLimiting("write");
        books.MapPost("/disconnect", async (IQuickBooksConnection connection, CancellationToken ct) =>
        {
            await connection.DisconnectAsync(ct);
            return Results.NoContent();
        }).WithName("DisconnectQuickBooks").RequireRateLimiting("write");

        books.MapGet("/accounts", (IQuickBooksExchange service, CancellationToken ct) => service.AccountsAsync(ct))
            .WithName("QuickBooksAccounts");
        books.MapPost("/preview", (BooksSelection selection, IQuickBooksExchange service, CancellationToken ct) =>
            service.PreviewAsync(selection, ct)).WithName("PreviewQuickBooks").RequireRateLimiting("write");
        books.MapPost("/apply", (BooksApply request, IQuickBooksExchange service, CancellationToken ct) =>
            service.ApplyAsync(request, ct)).WithName("ApplyQuickBooks").RequireRateLimiting("write");

        return app;
    }

    private static IResult Saved(IntegrationSaveResult result, int status)
    {
        if (result.Integration is null)
        {
            return Results.ValidationProblem(result.Errors ?? new Dictionary<string, string[]>());
        }

        var body = new { integration = result.Integration, signingSecret = result.NewSigningSecret };
        return status == StatusCodes.Status201Created ? Results.Created($"/api/integrations/{result.Integration.Id}", body) : Results.Ok(body);
    }

    private static IResult Failed(string title, string? detail)
        => Results.Problem(title: title, detail: detail, statusCode: StatusCodes.Status422UnprocessableEntity);

    /// <summary>A rejected console call: with a field it is a 422 validation problem so the console can mark that input (#211).</summary>
    private static IResult Failed(string title, CallRejection? rejection)
        => rejection?.Field is { } field
            ? Results.ValidationProblem(
                new Dictionary<string, string[]> { [field] = [rejection.Message] }, detail: rejection.Message, title: title, statusCode: StatusCodes.Status422UnprocessableEntity)
            : Failed(title, rejection?.Message);

    private static async ValueTask<object?> QuickBooksErrorsAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        try
        {
            return await next(context);
        }
        catch (BooksValidationException ex)
        {
            return Results.Problem(statusCode: 422, title: ex.Message);
        }
        catch (BooksConnectionException ex)
        {
            return Results.Problem(statusCode: 409, title: ex.Message);
        }
        catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.TooManyRequests)
        {
            return Results.Problem(statusCode: 429, title: "QuickBooks is rate limiting requests. Wait a minute before retrying.");
        }
        catch (HttpRequestException ex) when (ex.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden)
        {
            return Results.Problem(statusCode: 409, title: "Reconnect QuickBooks and verify access to this company.");
        }
        catch (OperationCanceledException) when (!context.HttpContext.RequestAborted.IsCancellationRequested)
        {
            return Results.Problem(statusCode: 504, title: "QuickBooks timed out. Check the company ledger before retrying.");
        }
        catch (Exception ex) when (ex is HttpRequestException or System.Text.Json.JsonException or InvalidDataException or KeyNotFoundException)
        {
            return Results.Problem(statusCode: 502, title: "QuickBooks could not complete the request. Check the connection and retry.");
        }
    }
}
