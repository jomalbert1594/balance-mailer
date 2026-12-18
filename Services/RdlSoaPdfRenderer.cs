using BalanceEmailer.Data.Entities;
using Microsoft.Reporting.NETCore;

namespace BalanceEmailer.Services;

/// <summary>
/// Renders Statement of Account PDFs directly from <c>Reports/SoaReport.rdlc</c> using ReportViewerCore.
/// </summary>
public sealed class RdlSoaPdfRenderer : ISoaPdfRenderer
{
    private readonly string _reportPath;

    public RdlSoaPdfRenderer()
        : this(Path.Combine(AppContext.BaseDirectory, "Reports", "SoaReport.rdlc"))
    {
    }

    public RdlSoaPdfRenderer(string reportPath)
    {
        _reportPath = reportPath;
    }

    public byte[] RenderPdf(SoaHeader header)
    {
        if (!File.Exists(_reportPath))
        {
            throw new FileNotFoundException($"RDLC report template not found at '{_reportPath}'.", _reportPath);
        }

        var issuedDate = DateOnly.FromDateTime(header.DateIssued);

        var headerRows = new[]
        {
            new HeaderReportRow(
                header.Id,
                header.CompanyName,
                header.CompanyAddress,
                header.BankAccountName,
                header.BankAccountNumber,
                header.BankAddress,
                header.BankName,
                header.DateIssued.ToString("yyyy-MM-dd"),
                header.SoaType,
                header.CardCode,
                header.CustomerName,
                header.CustomerAddress,
                header.CustomerContactNo,
                header.CustomerEmail,
                header.TotalDue,
                header.TotalBalance)
        };

        var itemRows = header.Items
            .OrderBy(i => i.DueDate)
            .ThenBy(i => i.OrderNo, StringComparer.Ordinal)
            .Select(i => new ItemReportRow(
                i.OrderNo,
                i.DeliveryDate.ToString("yyyy-MM-dd"),
                i.DueDate.ToString("yyyy-MM-dd"),
                i.Status,
                i.TotalAmount,
                i.Balance,
                i.DueDate <= issuedDate))
            .ToList();

        using var report = new LocalReport();
        using var rdlStream = File.OpenRead(_reportPath);
        report.LoadReportDefinition(rdlStream);
        report.DataSources.Add(new ReportDataSource("SOAHeader", headerRows));
        report.DataSources.Add(new ReportDataSource("SOAItems", itemRows));

        return report.Render("PDF");
    }

    private sealed record HeaderReportRow(
        int Id,
        string CompanyName,
        string CompanyAddress,
        string BankAccountName,
        string BankAccountNumber,
        string BankAddress,
        string BankName,
        string DateIssued,
        string SoaType,
        string CardCode,
        string CustomerName,
        string CustomerAddress,
        string CustomerContactNo,
        string CustomerEmail,
        decimal TotalDue,
        decimal TotalBalance);

    private sealed record ItemReportRow(
        string OrderNo,
        string DeliveryDate,
        string DueDate,
        string Status,
        decimal TotalAmount,
        decimal Balance,
        bool IsOverdue);
}
