using FlowLedger.Application.Features.Billing;
using FlowLedger.Application.Features.Tax;
using Microsoft.AspNetCore.Mvc;

namespace FlowLedger.Api.Endpoints;

/// <summary>US federal tax liability estimate from the ledger plus what the user enters. Nothing is stored.</summary>
[RequiresFeature("tax.estimator")]
internal static class TaxEndpoints
{
    internal static IEndpointRouteBuilder MapTaxEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/tax").WithTags("Tax").RequireRateLimiting("api").RequireFeatureOf(typeof(TaxEndpoints));

        group.MapGet("/profile", async (TaxService svc, CancellationToken ct) => Results.Ok(await svc.GetProfileAsync(ct)))
            .WithName("GetTaxProfile")
            .WithSummary("The saved tax profile (filing status, state rate, children, 65+ count, prior-year tax), or defaults");

        group.MapPut("/profile", async ([FromBody] TaxProfile profile, TaxService svc, CancellationToken ct) =>
            {
                if (profile.Validate() is { } problem)
                {
                    return Results.ValidationProblem(new Dictionary<string, string[]> { [problem.Field] = [problem.Message] });
                }

                await svc.SaveProfileAsync(profile, ct);
                return Results.Ok(profile);
            })
            .WithName("SaveTaxProfile")
            .WithSummary("Save the tax profile used as the default for estimates");

        group.MapPost("/estimate", async ([FromBody] TaxEstimateRequest r, TaxService svc, CancellationToken ct) =>
            {
                var errors = Validate(r);
                if (errors.Count > 0)
                {
                    return Results.ValidationProblem(errors);
                }

                return Results.Ok(await svc.EstimateAsync(r, ct));
            })
            .WithName("EstimateTax")
            .WithSummary("Estimate federal income, self-employment and payroll tax, what is still due, and quarterly payments");

        group.MapPost("/paystub-projection", ([FromBody] PayStubProjectionRequest r) =>
            {
                if (r.Validate() is { } problem)
                {
                    return Results.ValidationProblem(new Dictionary<string, string[]> { [problem.Field] = [problem.Message] });
                }

                return Results.Ok(PayStubProjector.Project(r));
            })
            .WithName("ProjectPayStub")
            .WithSummary("Project a pay stub's year-to-date figures to year end and suggest the tax profile's expected income and withholding");

        return app;
    }

    private static Dictionary<string, string[]> Validate(TaxEstimateRequest r)
    {
        var errors = new Dictionary<string, string[]>();
        if (r.Year is { } y && !TaxService.SupportedYears.Contains(y))
        {
            errors["year"] = [$"Supported tax years: {string.Join(", ", TaxService.SupportedYears)}."];
        }

        if (r.FilingStatus is { } fs && !Enum.IsDefined(fs))
        {
            errors["filingStatus"] = ["Unknown filing status."];
        }

        foreach (var (name, value) in new (string, decimal?)[]
        {
            ("wages", r.Wages), ("preTaxRetirement", r.PreTaxRetirement), ("otherOrdinaryIncome", r.OtherOrdinaryIncome),
            ("longTermCapitalGains", r.LongTermCapitalGains), ("itemizedDeductions", r.ItemizedDeductions),
            ("federalPaidToDate", r.FederalPaidToDate), ("priorYearTotalTax", r.PriorYearTotalTax), ("businessExpenses", r.BusinessExpenses),
        })
        {
            if (value is < 0 or > ApiLimits.SimulationAnnualCeiling)
            {
                errors[name] = ["Enter an amount between 0 and 100,000,000."];
            }
        }

        if (r.SelfEmploymentNetIncome is < -ApiLimits.SimulationAnnualCeiling or > ApiLimits.SimulationAnnualCeiling)
        {
            errors["selfEmploymentNetIncome"] = ["Enter an amount within 100,000,000."];
        }

        if (r.StateRatePercent is < 0 or > 20)
        {
            errors["stateRatePercent"] = ["State rate must be between 0 and 20 percent."];
        }

        if (r.QualifyingChildren is < 0 or > 20)
        {
            errors["qualifyingChildren"] = ["Enter 0 to 20 children."];
        }

        if (r.Age65Count is < 0 or > 2)
        {
            errors["age65Count"] = ["Enter 0, 1 or 2."];
        }

        return errors;
    }
}
