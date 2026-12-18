using System.Globalization;
using System.Text.RegularExpressions;
using BalanceEmailer.Data.Entities;

namespace BalanceEmailer.Services;

/// <summary>
/// Formats email subject, body, and sanitized attachment filenames from template strings.
/// </summary>
public static partial class EmailTemplateFormatter
{
    public static string Format(string template, SoaHeader header)
    {
        if (string.IsNullOrEmpty(template))
        {
            return string.Empty;
        }

        return TokenRegex().Replace(template, match =>
        {
            var token = match.Groups["name"].Value;
            var format = match.Groups["fmt"].Success ? match.Groups["fmt"].Value : null;

            return token switch
            {
                "CompanyName" => header.CompanyName,
                "CustomerName" => header.CustomerName,
                "CardCode" => header.CardCode,
                "SoaType" => header.SoaType,
                "DateIssued" => string.IsNullOrEmpty(format)
                    ? header.DateIssued.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                    : header.DateIssued.ToString(format, CultureInfo.InvariantCulture),
                "TotalDue" => string.IsNullOrEmpty(format)
                    ? header.TotalDue.ToString("N2", CultureInfo.InvariantCulture)
                    : header.TotalDue.ToString(format, CultureInfo.InvariantCulture),
                "TotalBalance" => string.IsNullOrEmpty(format)
                    ? header.TotalBalance.ToString("N2", CultureInfo.InvariantCulture)
                    : header.TotalBalance.ToString(format, CultureInfo.InvariantCulture),
                _ => match.Value
            };
        });
    }

    public static string FormatAttachmentFileName(string template, SoaHeader header)
    {
        var raw = Format(template, header);
        if (string.IsNullOrWhiteSpace(raw))
        {
            raw = $"SOA_{header.Id}.pdf";
        }

        var invalidChars = Path.GetInvalidFileNameChars();
        var sanitized = new string(raw.Select(ch => Array.IndexOf(invalidChars, ch) >= 0 ? '_' : ch).ToArray()).Trim();
        if (!sanitized.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
        {
            sanitized += ".pdf";
        }

        return sanitized;
    }

    [GeneratedRegex(@"\{(?<name>[A-Za-z0-9_]+)(?::(?<fmt>[^}]+))?\}")]
    private static partial Regex TokenRegex();
}
