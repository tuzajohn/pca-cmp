using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using MySqlConnector;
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
    string IppsReservationNumber,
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

public enum HcmIppsDeactivateScope
{
    /// <summary>Same loan on both: HCM has a loan for this bank and the amounts are equal.</summary>
    ExactMatch,
    /// <summary>HCM has a loan for this bank, whatever the amounts.</summary>
    HasHcmLoan,
    /// <summary>Every row, including employees with no loan for this bank on HCM.</summary>
    All
}

public record HcmIppsDeactivateResult(
    int Selected, int Deactivated, string BackupFilePath, List<string> Errors);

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
                var ippsRows = await FetchIppsActiveWithReservationAsync(code, ct);
                var hcmRows  = await _data.FetchDeductionsFromSourceAsync(_data.HcmSettings,  code, "HCM",  ct);

                var hcmByEmp = hcmRows
                    .GroupBy(r => r.EmployeeNumber)
                    .ToDictionary(g => g.Key, g => (Count: g.Count(), Amount: g.Sum(r => r.InstallmentAmount)));

                var matched = ippsRows
                    .Where(x => refNumbers.Contains(x.Row.EmployeeNumber))
                    .Select(x =>
                    {
                        var r = x.Row;
                        var hasHcm = hcmByEmp.TryGetValue(r.EmployeeNumber, out var h);
                        return new HcmIppsOverviewRow(
                            r.EmployeeNumber, lenderName, companyType, code,
                            x.ReservationNumber, r.ReferenceCode, r.InstallmentAmount, r.DateCreated,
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

    /// <summary>
    /// Active IPPS bank-loan rows for one deduction code, with the reservation number.
    /// Same filter as InvoiceDataService.FetchDeductionsFromSourceAsync (kept in step on purpose);
    /// it is a separate query so the invoice query and DeductionRow stay unchanged.
    /// </summary>
    private async Task<List<(DeductionRow Row, string ReservationNumber)>> FetchIppsActiveWithReservationAsync(
        string deductionCode, CancellationToken ct)
    {
        using var tunnel = await SshTunnelService.OpenAsync(_data.IppsSettings, _logger);
        const string sql = @"
            SELECT e.employeenumber,
                   d.referencecode,
                   d.deductiontype,
                   d.installmentamount,
                   d.datecreated,
                   d.reservationnumber
            FROM deductions d
            INNER JOIN employees e ON d.employeeid = e.id
            WHERE d.deductiontype = @code
              AND d.status = 'reserved'
              AND d.is_bank_res = 'Y'
              AND d.isactive = 'Y'
            ORDER BY d.datecreated";

        using var cmd = new MySqlCommand(sql, tunnel.Connection);
        cmd.Parameters.AddWithValue("@code", deductionCode);

        var rows = new List<(DeductionRow, string)>();
        using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var empRaw  = reader.IsDBNull(0) ? "" : reader.GetValue(0).ToString() ?? "";
            var refCode = reader.IsDBNull(1) ? "" : reader.GetValue(1).ToString() ?? "";
            var dedType = reader.IsDBNull(2) ? "" : reader.GetValue(2).ToString() ?? "";
            var amount  = reader.IsDBNull(3) ? 0m
                : decimal.TryParse(reader.GetValue(3).ToString(), System.Globalization.NumberStyles.Any,
                    System.Globalization.CultureInfo.InvariantCulture, out var a) ? a : 0m;
            var created = reader.IsDBNull(4) ? DateTime.MinValue : reader.GetDateTime(4);
            var resNo   = reader.IsDBNull(5) ? "" : reader.GetValue(5).ToString() ?? "";

            if (!long.TryParse(empRaw.Trim(), out var emp))
            {
                _logger.LogWarning("HcmIppsOverview: could not parse IPPS employee number '{Raw}', skipping", empRaw);
                continue;
            }
            rows.Add((new DeductionRow(emp, refCode, dedType, amount, created, "IPPS"), resNo));
        }

        _logger.LogInformation("HcmIppsOverview: IPPS returned {Count} active rows for {Code}", rows.Count, deductionCode);
        return rows;
    }

    public static IEnumerable<HcmIppsOverviewRow> ApplyScope(
        IEnumerable<HcmIppsOverviewRow> rows, HcmIppsDeactivateScope scope) => scope switch
    {
        HcmIppsDeactivateScope.ExactMatch => rows.Where(r => !r.MissingOnHcm && r.Difference == 0m),
        HcmIppsDeactivateScope.HasHcmLoan => rows.Where(r => !r.MissingOnHcm),
        _                                  => rows
    };

    /// <summary>
    /// Deactivates (isactive = 'N') the IPPS rows in scope. Rebuilds the overview first so it acts on
    /// fresh data, writes a backup Excel of every selected row before touching IPPS, then updates in
    /// batches per bank. Each UPDATE re-checks reservation number, deduction code, employee number and
    /// the same active filter, so only rows that are still active and still match are changed.
    /// HCM is never written to.
    /// </summary>
    public async Task<HcmIppsDeactivateResult> DeactivateAsync(
        string? monthYear, HcmIppsDeactivateScope scope, string? deductionCode, string storageRoot,
        string? userName, CancellationToken ct = default)
    {
        var overview = await BuildAsync(monthYear, ct);
        if (overview.RefFile == null)
            throw new InvalidOperationException("No monthly HCM file found for that month.");
        var failedBanks = overview.Lenders.Where(l => l.Error != null).ToList();
        if (failedBanks.Count > 0)
            throw new InvalidOperationException(
                "The overview failed for: " + string.Join(", ", failedBanks.Select(l => l.LenderName)) +
                ". Nothing was deactivated.");

        var selected = ApplyScope(overview.Rows, scope)
            .Where(r => string.IsNullOrEmpty(deductionCode) || r.DeductionCode == deductionCode)
            .Where(r => !string.IsNullOrWhiteSpace(r.IppsReservationNumber))
            .ToList();

        // Backup first: the list of rows about to change, so they can be checked or restored.
        var dir = Path.Combine(storageRoot, "invoices", "hcm-ipps-deactivations");
        Directory.CreateDirectory(dir);
        var backupPath = Path.Combine(dir,
            $"deactivated_{overview.RefFile.MonthYear}_{scope}_{DateTime.UtcNow:yyyyMMdd_HHmmss}.xlsx");
        await File.WriteAllBytesAsync(backupPath,
            BuildExcel(new HcmIppsOverviewResult
            {
                RefFile = overview.RefFile, RefEmployeeCount = overview.RefEmployeeCount,
                Lenders = overview.Lenders, Rows = selected
            }), ct);

        _logger.LogWarning(
            "HcmIppsDeactivate: {User} deactivating {Count} IPPS rows (month {Month}, scope {Scope}, code {Code}). Backup {Backup}",
            userName ?? "unknown", selected.Count, overview.RefFile.MonthYear, scope, deductionCode ?? "all", backupPath);

        var errors = new List<string>();
        int done = 0;
        if (selected.Count == 0)
            return new HcmIppsDeactivateResult(0, 0, backupPath, errors);

        using var tunnel = await SshTunnelService.OpenAsync(_data.IppsSettings, _logger);
        foreach (var bank in selected.GroupBy(r => r.DeductionCode))
        {
            foreach (var batch in bank.Chunk(500))
            {
                using var tx = await tunnel.Connection.BeginTransactionAsync(ct);
                try
                {
                    using var cmd = new MySqlCommand { Connection = tunnel.Connection, Transaction = tx };
                    var pairs = new List<string>();
                    for (int i = 0; i < batch.Length; i++)
                    {
                        pairs.Add($"(d.reservationnumber = @r{i} AND CAST(e.employeenumber AS UNSIGNED) = @e{i})");
                        cmd.Parameters.AddWithValue($"@r{i}", batch[i].IppsReservationNumber);
                        cmd.Parameters.AddWithValue($"@e{i}", batch[i].EmployeeNumber);
                    }
                    cmd.Parameters.AddWithValue("@code", bank.Key);
                    cmd.CommandText = $@"
                        UPDATE deductions d
                        INNER JOIN employees e ON d.employeeid = e.id
                        SET d.isactive = 'N'
                        WHERE d.deductiontype = @code
                          AND d.status = 'reserved'
                          AND d.is_bank_res = 'Y'
                          AND d.isactive = 'Y'
                          AND ({string.Join(" OR ", pairs)})";

                    var n = await cmd.ExecuteNonQueryAsync(ct);
                    if (n > batch.Length)
                    {
                        // More rows than expected would mean the key is not unique: undo this batch.
                        await tx.RollbackAsync(ct);
                        errors.Add($"{bank.First().LenderName}: a batch matched {n} rows for {batch.Length} reservations, rolled back.");
                        continue;
                    }
                    await tx.CommitAsync(ct);
                    done += n;
                }
                catch (Exception ex)
                {
                    await tx.RollbackAsync(CancellationToken.None);
                    _logger.LogError(ex, "HcmIppsDeactivate: batch failed for {Code}", bank.Key);
                    errors.Add($"{bank.First().LenderName}: {ex.Message}");
                }
            }
        }

        _logger.LogWarning("HcmIppsDeactivate: deactivated {Done} of {Count} selected rows, {Errors} error(s)",
            done, selected.Count, errors.Count);
        return new HcmIppsDeactivateResult(selected.Count, done, backupPath, errors);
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
        string[] headers = { "IPPS", "Bank", "DedCode", "Reservation No", "IPPS RefCode", "IPPS Amount",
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
            det.Cells[r, 4].Value = x.IppsReservationNumber;
            det.Cells[r, 5].Value = x.IppsReferenceCode;
            det.Cells[r, 6].Value = x.IppsAmount;
            det.Cells[r, 7].Value = x.HcmAmount;
            det.Cells[r, 8].Value = x.Difference;
            for (int c = 6; c <= 8; c++) det.Cells[r, c].Style.Numberformat.Format = "#,##0.00";
            det.Cells[r, 9].Value = x.HcmRowCount;
            det.Cells[r, 10].Value = x.IppsDateCreated;
            det.Cells[r, 10].Style.Numberformat.Format = "dd-mmm-yyyy";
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
