using System.Text.Json;
using BalanceEmailer.Options;
using BalanceEmailer.Tasks;
using BalanceEmailer.Triggers;
using Microsoft.Extensions.Options;

namespace BalanceEmailer.Endpoints;

/// <summary>
/// Maps CRON trigger endpoints, on-demand single-BP SOA compilation, retry endpoints, and health check.
/// </summary>
public static class TriggerEndpoints
{
    public sealed record TriggerCompileRequest(string? SoaType);
    public sealed record OnDemandCompileRequest(string? DatabaseName, string? CardCode, string? SoaType);
    public sealed record RetryFailedRequest(string? DatabaseName, string? Stage);

    public static IEndpointRouteBuilder MapTriggerEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/health", () => Results.Ok(new { status = "ok" }))
            .WithName("HealthCheck");

        var triggers = app.MapGroup("/api/triggers")
            .AddEndpointFilter<ApiKeyEndpointFilter>();

        triggers.MapPost("/compile", async (
            HttpContext httpContext,
            CompileMode? mode,
            ICompileTriggerChannel channel,
            TimeProvider timeProvider,
            CancellationToken cancellationToken) =>
        {
            CompileMode resolvedMode;

            if (httpContext.Request.HasJsonContentType())
            {
                TriggerCompileRequest? body;
                try
                {
                    body = await httpContext.Request.ReadFromJsonAsync<TriggerCompileRequest>(cancellationToken);
                }
                catch (JsonException)
                {
                    return Results.BadRequest(new { message = "Invalid JSON request body." });
                }

                if (!string.IsNullOrWhiteSpace(body?.SoaType))
                {
                    if (!TryParseCompileMode(body.SoaType, out resolvedMode))
                    {
                        return Results.BadRequest(new { message = $"Invalid soaType '{body.SoaType}'. Expected NearingDue, Overdue, or Both." });
                    }
                }
                else
                {
                    resolvedMode = mode ?? CompileMode.Both;
                }
            }
            else
            {
                resolvedMode = mode ?? CompileMode.Both;
            }

            var trigger = new CompileTrigger(resolvedMode, timeProvider.GetUtcNow().UtcDateTime);
            var queued = channel.TryTrigger(trigger);

            return Results.Accepted(value: new
            {
                queued,
                mode = resolvedMode.ToString()
            });
        }).WithName("TriggerCompile");

        triggers.MapPost("/send", (
            ISendTriggerChannel channel,
            TimeProvider timeProvider) =>
        {
            var trigger = new SendTrigger(timeProvider.GetUtcNow().UtcDateTime);
            var queued = channel.TryTrigger(trigger);

            return Results.Accepted(value: new
            {
                queued
            });
        }).WithName("TriggerSend");

        var soa = app.MapGroup("/api/soa")
            .AddEndpointFilter<ApiKeyEndpointFilter>();

        soa.MapPost("/compile", async (
            OnDemandCompileRequest request,
            ISoaPartnerCompiler partnerCompiler,
            CancellationToken cancellationToken) =>
        {
            if (string.IsNullOrWhiteSpace(request.DatabaseName) || string.IsNullOrWhiteSpace(request.CardCode))
            {
                return Results.BadRequest(new { message = "Both databaseName and cardCode are required." });
            }

            var resolvedMode = CompileMode.Both;
            if (!string.IsNullOrWhiteSpace(request.SoaType) &&
                !TryParseCompileMode(request.SoaType, out resolvedMode))
            {
                return Results.BadRequest(new { message = $"Invalid soaType '{request.SoaType}'. Expected NearingDue, Overdue, or Both." });
            }

            var result = await partnerCompiler.CompileOnDemandAsync(
                request.DatabaseName.Trim(),
                request.CardCode.Trim(),
                resolvedMode,
                cancellationToken);

            return result.Outcome switch
            {
                SinglePartnerCompileOutcome.Compiled => Results.Accepted(value: new
                {
                    soaHeaderId = result.SoaHeaderId,
                    databaseName = result.DatabaseName,
                    cardCode = result.CardCode,
                    soaType = result.SoaType,
                    status = result.Status,
                    message = result.Message
                }),
                SinglePartnerCompileOutcome.AlreadyInFlight => Results.Conflict(new
                {
                    soaHeaderId = result.SoaHeaderId,
                    status = result.Status,
                    message = result.Message
                }),
                SinglePartnerCompileOutcome.CooldownActive => Results.Conflict(new
                {
                    message = result.Message
                }),
                SinglePartnerCompileOutcome.NotEligible => Results.UnprocessableEntity(new
                {
                    message = result.Message
                }),
                SinglePartnerCompileOutcome.DatabaseNotFound or SinglePartnerCompileOutcome.PartnerNotFound => Results.NotFound(new
                {
                    message = result.Message
                }),
                _ => Results.Problem(result.Message)
            };
        }).WithName("CompileSingleBusinessPartnerSoa");

        soa.MapPost("/{id:int}/retry", async (
            int id,
            ISoaRetryService retryService,
            CancellationToken cancellationToken) =>
        {
            var result = await retryService.RetryByIdAsync(id, cancellationToken);

            return result.Outcome switch
            {
                SingleRetryOutcome.Requeued => Results.Accepted(value: new
                {
                    soaHeaderId = result.SoaHeaderId,
                    databaseName = result.DatabaseName,
                    cardCode = result.CardCode,
                    status = result.Status,
                    message = result.Message
                }),
                SingleRetryOutcome.NotFound => Results.NotFound(new
                {
                    message = result.Message
                }),
                SingleRetryOutcome.NotFailed or SingleRetryOutcome.ConflictInFlight => Results.Conflict(new
                {
                    soaHeaderId = result.SoaHeaderId,
                    status = result.Status,
                    conflictingSoaHeaderId = result.ConflictingSoaHeaderId,
                    message = result.Message
                }),
                _ => Results.Problem(result.Message)
            };
        }).WithName("RetrySoaById");

        soa.MapPost("/retry-failed", async (
            HttpContext httpContext,
            ISoaRetryService retryService,
            IOptions<DatabaseOptions> databaseOptions,
            CancellationToken cancellationToken) =>
        {
            string? databaseName = null;
            var stage = RetryStage.All;

            if (httpContext.Request.HasJsonContentType())
            {
                RetryFailedRequest? body;
                try
                {
                    body = await httpContext.Request.ReadFromJsonAsync<RetryFailedRequest>(cancellationToken);
                }
                catch (JsonException)
                {
                    return Results.BadRequest(new { message = "Invalid JSON request body." });
                }

                if (!string.IsNullOrWhiteSpace(body?.DatabaseName))
                {
                    databaseName = body.DatabaseName.Trim();
                    if (!databaseOptions.Value.ContainsKey(databaseName))
                    {
                        return Results.NotFound(new { message = $"Database '{databaseName}' is not configured in DatabaseOptions." });
                    }
                }

                if (!string.IsNullOrWhiteSpace(body?.Stage) &&
                    !TryParseRetryStage(body.Stage, out stage))
                {
                    return Results.BadRequest(new { message = $"Invalid stage '{body.Stage}'. Expected All, Render, or Send." });
                }
            }

            var result = await retryService.RetryFailedAsync(databaseName, stage, cancellationToken);

            return Results.Accepted(value: new
            {
                requeuedCount = result.RequeuedCount,
                skippedCount = result.SkippedCount,
                requeuedIds = result.RequeuedIds,
                message = result.Message
            });
        }).WithName("RetryFailedSoas");

        return app;
    }

    private static bool TryParseCompileMode(string value, out CompileMode mode) =>
        Enum.TryParse(value.Trim(), ignoreCase: true, out mode) && Enum.IsDefined(mode);

    private static bool TryParseRetryStage(string value, out RetryStage stage) =>
        Enum.TryParse(value.Trim(), ignoreCase: true, out stage) && Enum.IsDefined(stage);
}
