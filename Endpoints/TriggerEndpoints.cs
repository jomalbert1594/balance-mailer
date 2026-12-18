using BalanceEmailer.Triggers;

namespace BalanceEmailer.Endpoints;

/// <summary>
/// Maps CRON trigger endpoints and the health check endpoint.
/// </summary>
public static class TriggerEndpoints
{
    public static IEndpointRouteBuilder MapTriggerEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/health", () => Results.Ok(new { status = "ok" }))
            .WithName("HealthCheck");

        var triggers = app.MapGroup("/api/triggers")
            .AddEndpointFilter<ApiKeyEndpointFilter>();

        triggers.MapPost("/compile", (
            CompileMode? mode,
            ICompileTriggerChannel channel,
            TimeProvider timeProvider) =>
        {
            var resolvedMode = mode ?? CompileMode.Both;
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

        return app;
    }
}
