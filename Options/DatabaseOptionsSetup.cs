using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;

namespace BalanceEmailer.Options;

/// <summary>
/// Resolves per-database <see cref="DatabaseConfig.Email"/> and <see cref="DatabaseConfig.Password"/>
/// from <see cref="IConfiguration"/> using the configured environment variable names
/// (<see cref="DatabaseConfig.EmailEnvVar"/> and <see cref="DatabaseConfig.PasswordEnvVar"/>).
/// Supports OS environment variables and <c>dotnet user-secrets</c>.
/// </summary>
public sealed class DatabaseOptionsPostConfigure : IPostConfigureOptions<DatabaseOptions>
{
    private readonly IConfiguration _configuration;

    public DatabaseOptionsPostConfigure(IConfiguration configuration)
    {
        _configuration = configuration;
    }

    public void PostConfigure(string? name, DatabaseOptions options)
    {
        foreach (var (_, config) in options)
        {
            if (!string.IsNullOrWhiteSpace(config.EmailEnvVar))
            {
                var resolvedEmail = _configuration[config.EmailEnvVar];
                if (!string.IsNullOrWhiteSpace(resolvedEmail))
                {
                    config.Email = resolvedEmail.Trim();
                }
            }

            if (!string.IsNullOrWhiteSpace(config.PasswordEnvVar))
            {
                var resolvedPassword = _configuration[config.PasswordEnvVar];
                if (!string.IsNullOrWhiteSpace(resolvedPassword))
                {
                    config.Password = resolvedPassword;
                }
            }
        }
    }
}

/// <summary>
/// Validates on startup that all configured databases in <see cref="DatabaseOptions"/> have
/// required paths, SMTP connection settings, and resolved email credentials.
/// </summary>
public sealed class DatabaseOptionsValidator : IValidateOptions<DatabaseOptions>
{
    public ValidateOptionsResult Validate(string? name, DatabaseOptions options)
    {
        var failures = new List<string>();

        foreach (var (dbKey, config) in options)
        {
            if (string.IsNullOrWhiteSpace(config.Database))
            {
                failures.Add($"DatabaseOptions['{dbKey}'].Database is required.");
            }

            if (string.IsNullOrWhiteSpace(config.Directory))
            {
                failures.Add($"DatabaseOptions['{dbKey}'].Directory is required.");
            }

            if (string.IsNullOrWhiteSpace(config.EmailEnvVar))
            {
                failures.Add($"DatabaseOptions['{dbKey}'].EmailEnvVar is required.");
            }
            else if (string.IsNullOrWhiteSpace(config.Email))
            {
                failures.Add($"DatabaseOptions['{dbKey}'] email could not be resolved from configuration key '{config.EmailEnvVar}'.");
            }

            if (string.IsNullOrWhiteSpace(config.PasswordEnvVar))
            {
                failures.Add($"DatabaseOptions['{dbKey}'].PasswordEnvVar is required.");
            }
            else if (string.IsNullOrWhiteSpace(config.Password))
            {
                failures.Add($"DatabaseOptions['{dbKey}'] password could not be resolved from configuration key '{config.PasswordEnvVar}'.");
            }

            if (string.IsNullOrWhiteSpace(config.Smtp.Host))
            {
                failures.Add($"DatabaseOptions['{dbKey}'].Smtp.Host is required.");
            }

            if (config.Smtp.Port <= 0 || config.Smtp.Port > 65535)
            {
                failures.Add($"DatabaseOptions['{dbKey}'].Smtp.Port must be between 1 and 65535.");
            }
        }

        return failures.Count > 0
            ? ValidateOptionsResult.Fail(failures)
            : ValidateOptionsResult.Success;
    }
}
