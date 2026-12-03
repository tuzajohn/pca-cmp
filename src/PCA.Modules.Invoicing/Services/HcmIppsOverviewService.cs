using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using OfficeOpenXml;
using OfficeOpenXml.Style;
using PCA.Modules.Invoicing.Models;
using System.Drawing;

namespace PCA.Modules.Invoicing.Services;

/// <summary>
/// One active IPPS bank-loan row for an employee who is in the monthly HCM ref file.
/// HCM columns describe the same employee + bank on the HCM DB (null when HCM has none).
/// </summary>
public record HcmIppsOverviewRow(
    long EmployeeNumber,
    string LenderName,
    string CompanyType,
    string DeductionCode,
    string IppsReferenceCode,
    decimal IppsAmount,
    DateTime IppsDateCreated,
    int HcmRowCount,
    decimal? HcmAmount)
{
    /// <summary>IPPS amount minus HCM amount. Null when HCM has no active loan for this bank.</summary>
    public decimal? Difference => HcmAmount.HasValue ? IppsAmount - HcmAmount.Value : null;
    public bool MissingOnHcm => HcmRowCount == 0;
}

public record HcmIppsLenderSummary(
    string LenderName,
    string CompanyType,
    string DeductionCode,
    int IppsActiveRows,
    int HcmActiveRows,
    int StillActiveOnIpps,
    int EmployeesStillActiveOnIpps,
    int MissingOnHcm,
    decimal IppsAmount,
    string? Error);

public class HcmIppsOverviewResult
{
    public InvoiceHcmRefFile? RefFile { get; init; }
    public int RefEmployeeCount { get; init; }
    public List<HcmIppsLenderSummary> Lenders { get; init; } = new();
    public List<HcmIppsOverviewRow> Rows { get; init; } = new();
    public DateTime GeneratedAt { get; init; } = DateTime.UtcNow;
}

/// <summary>
/// Read-only overview: employees in the monthly HCM ref file who still have active bank loans on IPPS.
/// Reuses the invoice split-sheets building blocks as-is (same ref file, same active-loan query, same DBs).
/// Never writes to IPPS or HCM. Matches on employee number + bank (deduction code), never on amount.
/// </summary>
public class HcmIppsOverviewService
{
    private readonly IApplicationDbContextForInvoicing _db;
    private readonly InvoiceDataService _data;
    private readonly ILogger<HcmIppsOverviewService> _logger;

    public HcmIppsOverviewService(IApplicationDbContextForInvoicing db, InvoiceDataService data,
        ILogger<HcmIppsOverviewService> logger)
    {
        _db     = db;
        _data   = data;
        _logger = logger;
    }

    /// <summary>Months ("YYYY-MM") that have an HCM ref file, newest first.</summary>
    public Task<List<string>> GetRefFileMonthsAsync() =>
        _db.InvoiceHcmRefFiles.Select(f => f.MonthYear).Distinct()
            .OrderByDescending(m => m).ToListAsync();

    /// <summary>
    /// The HCM ref file for a month (newest month when null). Several schedules may share the
    /// same month's file; the most recently uploaded one is used.
    /// </summary>
    public Task<InvoiceHcmRefFile?> GetRefFileAsync(string? monthYear)
    {
        var q = _db.InvoiceHcmRefFiles.Include(f => f.Schedule).AsQueryable();
        if (!string.IsNullOrWhiteSpace(monthYear))
            q = q.Where(f => f.MonthYear == monthYear);
        return q.OrderByDescending(f => f.MonthYear)
                .ThenByDescending(f => f.UploadedAt)
                .FirstOrDefaultAsync();
    }

    public async Task<HcmIppsOverviewResult> BuildAsync(string? monthYear, CancellationToken ct = default)
    {
        var refFile = await GetRefFileAsync(monthYear);
        if (refFile == null)
            return new HcmIppsOverviewResult();

        if (!File.Exists(refFile.FilePath))
            throw new FileNotFoundException(
                $"The HCM ref file for {refFile.MonthYear} ({refFile.OriginalFileName}) is missing on disk.");

        var refNumbers = InvoiceDataService.ReadHcmRefNumbers(refFile.FilePath);
        _logger.LogInformation("HcmIppsOverview: ref file {File} ({Month}) has {Count} employee numbers",
            refFile.OriginalFileName, refFile.MonthYear, refNumbers.Count);

        // One pass per bank. Lenders sharing a deduction code are the same bank on IPPS, so fetch once.
        var lenders = await _db.InvoiceLenders
            .Where(l => l.IsActive && l.DeductionCode != "")
            .OrderBy(l => l.Name)
            .ToListAsync(ct);

        var rows      = new List<HcmIppsOverviewRow>();
        var summaries = new List<HcmIppsLenderSummary>();

        foreach (var group in lenders.GroupBy(l => l.DeductionCode))
        {
            var lenderName  = string.Join(" / ", group.Select(l => l.Name));
            var companyType = group.First().CompanyType;
            var code        = group.Key;

            try
            {
                var ippsRows = await _data.FetchDeductionsFromSourceAsync(_data.IppsSettings, code, "IPPS", ct);
                var hcmRows  = await _data.FetchDeductionsFromSourceAsync(_data.HcmSettings,  code, "HCM",  ct);

                var hcmByEmp = hcmRows
                    .GroupBy(r => r.EmployeeNumber)
                    .ToDictionary(g => g.Key, g => (Count: g.Count(), Amount: g.Sum(r => r.InstallmentAmount)));

                var matched = ippsRows
                    .Where(r => refNumbers.Contains(r.EmployeeNumber))
                    .Select(r =>
                    {
                        var hasHcm = hcmByEmp.TryGetValue(r.EmployeeNumber, out var h);
                        return new HcmIppsOverviewRow(
                            r.EmployeeNumber, lenderName, companyType, code,
                            r.ReferenceCode, r.InstallmentAmount, r.DateCreated,
                            hasHcm ? h.Count : 0,
                            hasHcm ? h.Amount : null);
                    })
                    .ToList();

                rows.AddRange(matched);
                summaries.Add(new HcmIppsLenderSummary(
                    lenderName, companyType, code,
                    IppsActiveRows: ippsRows.Count,
                    HcmActiveRows: hcmRows.Count,
                    StillActiveOnIpps: matched.Count,
                    EmployeesStillActiveOnIpps: matched.Select(m => m.EmployeeNumber).Distinct().Count(),
                    MissingOnHcm: matched.Count(m => m.MissingOnHcm),
                    IppsAmount: matched.Sum(m => m.IppsAmount),
                    Error: null));
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "HcmIppsOverview: failed for {Lender} ({Code})", lenderName, code);
                summaries.Add(new HcmIppsLenderSummary(lenderName, companyType, code,
                    0, 0, 0, 0, 0, 0m, ex.Message));
            }
        }

        return new HcmIppsOverviewResult
        {
            RefFile          = refFile,
            RefEmployeeCount = refNumbers.Count,
            Lenders          = summaries,
            Rows             = rows.OrderBy(r => r.LenderName).ThenBy(r => r.EmployeeNumber).ToList()
        };
    }

    public static byte[] BuildExcel(HcmIppsOverviewResult result)
    {
        ExcelPackage.LicenseContext = LicenseContext.NonCommercial;
        using var pkg = new ExcelPackage();

        var sum = pkg.Workbook.Worksheets.Add("Summary");
        string[] sumHeaders = { "Bank", "Type", "DedCode", "IPPS active rows", "HCM active rows",
            "Still active on IPPS (rows)", "Employees", "No loan on HCM", "IPPS amount", "Error" };
        WriteHeader(sum, sumHeaders);
        for (int i = 0; i < result.Lenders.Count; i++)
        {
            var l = result.Lenders[i];
            int r = i + 2;
            sum.Cells[r, 1].Value  = l.LenderName;
            sum.Cells[r, 2].Value  = l.CompanyType;
            sum.Cells[r, 3].Value  = l.DeductionCode;
            sum.Cells[r, 4].Value  = l.IppsActiveRows;
            sum.Cells[r, 5].Value  = l.HcmActiveRows;
            sum.Cells[r, 6].Value  = l.StillActiveOnIpps;
            sum.Cells[r, 7].Value  = l.EmployeesStillActiveOnIpps;
            sum.Cells[r, 8].Value  = l.MissingOnHcm;
            sum.Cells[r, 9].Value  = l.IppsAmount;
            sum.Cells[r, 9].Style.Numberformat.Format = "#,##0.00";
            sum.Cells[r, 10].Value = l.Error;
        }
        Finish(sum);

        var det = pkg.Workbook.Worksheets.Add("Still active on IPPS");
        string[] headers = { "IPPS", "Bank", "DedCode", "IPPS RefCode", "IPPS Amount",
            "HCM Amount", "Difference (IPPS - HCM)", "HCM rows", "IPPS DateCreated" };
        WriteHeader(det, headers);
        for (int i = 0; i < result.Rows.Count; i++)
        {
            var x = result.Rows[i];
            int r = i + 2;
            det.Cells[r, 1].Value = x.EmployeeNumber;
            det.Cells[r, 1].Style.Numberformat.Format = "0";
            det.Cells[r, 2].Value = x.LenderName;
            det.Cells[r, 3].Value = x.DeductionCode;
            det.Cells[r, 4].Value = x.IppsReferenceCode;
            det.Cells[r, 5].Value = x.IppsAmount;
            det.Cells[r, 6].Value = x.HcmAmount;
            det.Cells[r, 7].Value = x.Difference;
            for (int c = 5; c <= 7; c++) det.Cells[r, c].Style.Numberformat.Format = "#,##0.00";
            det.Cells[r, 8].Value = x.HcmRowCount;
            det.Cells[r, 9].Value = x.IppsDateCreated;
            det.Cells[r, 9].Style.Numberformat.Format = "dd-mmm-yyyy";
        }
        Finish(det);

        return pkg.GetAsByteArray();
    }

    private static void WriteHeader(ExcelWorksheet ws, string[] headers)
    {
        for (int i = 0; i < headers.Length; i++)
        {
            var cell = ws.Cells[1, i + 1];
            cell.Value = headers[i];
            cell.Style.Font.Bold = true;
            cell.Style.Fill.PatternType = ExcelFillStyle.Solid;
            cell.Style.Fill.BackgroundColor.SetColor(Color.FromArgb(31, 78, 121));
            cell.Style.Font.Color.SetColor(Color.White);
        }
    }

    private static void Finish(ExcelWorksheet ws)
    {
        if (ws.Dimension == null) return;
        ws.Cells[ws.Dimension.Address].AutoFitColumns();
        ws.View.FreezePanes(2, 1);
    }
}
