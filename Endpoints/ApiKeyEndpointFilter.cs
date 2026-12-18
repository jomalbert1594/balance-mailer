using System.Security.Cryptography;
using System.Text;
using BalanceEmailer.Options;
using Microsoft.Extensions.Options;

namespace BalanceEmailer.Endpoints;

/// <summary>
/// Validates the <c>X-Api-Key</c> header against <see cref="CoreOptions.TriggerApiKey"/>
/// using constant-time comparison.
/// </summary>
public sealed class ApiKeyEndpointFilter : IEndpointFilter
{
    public const string HeaderName = "X-Api-Key";

    private readonly IOptions<CoreOptions> _coreOptions;

    public ApiKeyEndpointFilter(IOptions<CoreOptions> coreOptions)
    {
        _coreOptions = coreOptions;
    }

    public ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var expectedKey = _coreOptions.Value.TriggerApiKey;
        if (string.IsNullOrWhiteSpace(expectedKey))
        {
            return ValueTask.FromResult<object?>(Results.Unauthorized());
        }

        if (!context.HttpContext.Request.Headers.TryGetValue(HeaderName, out var providedValues))
        {
            return ValueTask.FromResult<object?>(Results.Unauthorized());
        }

        var providedKey = providedValues.ToString();
        var expectedBytes = Encoding.UTF8.GetBytes(expectedKey);
        var providedBytes = Encoding.UTF8.GetBytes(providedKey);

        if (!CryptographicOperations.FixedTimeEquals(expectedBytes, providedBytes))
        {
            return ValueTask.FromResult<object?>(Results.Unauthorized());
        }

        return next(context);
    }
}
