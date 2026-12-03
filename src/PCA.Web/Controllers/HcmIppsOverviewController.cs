using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using PCA.Modules.Identity.Models;
using PCA.Modules.Invoicing.Models;
using PCA.Modules.Invoicing.Services;

namespace PCA.Web.Controllers;

/// <summary>
/// Read-only overview of employees in the monthly HCM ref file who still have active
/// bank loans on IPPS. Nothing here writes to IPPS or HCM.
/// </summary>
[Authorize(Policy = "Module:Invoicing")]
public class HcmIppsOverviewController : Controller
{
    private readonly HcmIppsOverviewService _svc;
    private readonly IInvoicingService _invoicing;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<HcmIppsOverviewController> _logger;
    private readonly string _storageRoot;

    public HcmIppsOverviewController(
        HcmIppsOverviewService svc,
        IInvoicingService invoicing,
        UserManager<ApplicationUser> users,
        ILogger<HcmIppsOverviewController> logger,
        IConfiguration config,
        IWebHostEnvironment env)
    {
        _svc       = svc;
        _invoicing = invoicing;
        _users     = users;
        _logger    = logger;
        // Same storage root as InvoiceSchedulesController.UploadHcmRef
        _storageRoot = config["InvoiceStoragePath"]
            ?? Path.Combine(env.ContentRootPath, "uploads", "documents");
    }

    // GET /HcmIppsOverview?month=2026-12&run=true
    public async Task<IActionResult> Index(string? month, bool run = false, CancellationToken ct = default)
    {
        ViewBag.Months  = await _svc.GetRefFileMonthsAsync();
        ViewBag.RefFile = await _svc.GetRefFileAsync(month);
        ViewBag.Month   = month;

        if (!run) return View(model: null);

        try
        {
            var result = await _svc.BuildAsync(month, ct);
            return View(result);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "HCM vs IPPS overview failed for month {Month}", month);
            TempData["Error"] = $"Overview failed: {ex.Message}";
            return View(model: null);
        }
    }

    public async Task<IActionResult> Download(string? month, CancellationToken ct = default)
    {
        var result = await _svc.BuildAsync(month, ct);
        if (result.RefFile == null) return NotFound();

        var bytes = HcmIppsOverviewService.BuildExcel(result);
        return File(bytes,
            "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            $"HCM_vs_IPPS_still_active_{result.RefFile.MonthYear}.xlsx");
    }

    /// <summary>
    /// Uploads the monthly HCM file once and attaches it to every split-sheets schedule for that
    /// month, through the same SaveHcmRefFileAsync the schedule page uses. That keeps one file
    /// for the month everywhere it is needed (invoices and this overview). It replaces any file
    /// those schedules already had for that month.
    /// </summary>
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Upload(IFormFile refFile, string monthYear)
    {
        if (refFile == null || refFile.Length == 0)
        {
            TempData["Error"] = "Please select an Excel file to upload.";
            return RedirectToAction(nameof(Index));
        }
        if (!Path.GetExtension(refFile.FileName).Equals(".xlsx", StringComparison.OrdinalIgnoreCase))
        {
            TempData["Error"] = "The HCM file must be an .xlsx Excel file.";
            return RedirectToAction(nameof(Index));
        }
        if (string.IsNullOrWhiteSpace(monthYear) || !Regex.IsMatch(monthYear, @"^\d{4}-(0[1-9]|1[0-2])$"))
        {
            TempData["Error"] = "Pick a valid month.";
            return RedirectToAction(nameof(Index));
        }

        var schedules = (await _invoicing.GetSchedulesAsync()).Where(s => s.SplitSheets).ToList();
        if (schedules.Count == 0)
        {
            TempData["Error"] = "No invoice schedule has split sheets enabled, so there is nowhere to attach the HCM file. " +
                                "Enable split sheets on a schedule first.";
            return RedirectToAction(nameof(Index), new { month = monthYear });
        }

        var dir = Path.Combine(_storageRoot, "invoices", "hcm-ref");
        Directory.CreateDirectory(dir);
        var filePath = Path.Combine(dir, $"hcm_ref_shared_{monthYear}.xlsx");

        using (var fs = System.IO.File.Create(filePath))
            await refFile.CopyToAsync(fs);

        var user = await _users.GetUserAsync(User);
        foreach (var s in schedules)
        {
            await _invoicing.SaveHcmRefFileAsync(new InvoiceHcmRefFile
            {
                ScheduleId       = s.Id,
                MonthYear        = monthYear,
                FilePath         = filePath,
                OriginalFileName = refFile.FileName,
                UploadedAt       = DateTime.UtcNow,
                UploadedById     = user?.Id
            });
        }

        _logger.LogInformation("HCM file {File} uploaded for {Month} and attached to {Count} split-sheets schedule(s)",
            refFile.FileName, monthYear, schedules.Count);
        TempData["Success"] = $"HCM file uploaded for {monthYear} and attached to {schedules.Count} split-sheets schedule(s).";
        return RedirectToAction(nameof(Index), new { month = monthYear });
    }

    /// <summary>
    /// Deactivates IPPS rows in the chosen scope (isactive = 'N'). Only IPPS is changed, never HCM.
    /// A backup Excel of the selected rows is written before any update.
    /// </summary>
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Deactivate(string? month, HcmIppsDeactivateScope scope,
        string? deductionCode, string? confirmText, CancellationToken ct = default)
    {
        if (!string.Equals(confirmText?.Trim(), "DEACTIVATE", StringComparison.Ordinal))
        {
            TempData["Error"] = "Type DEACTIVATE to confirm. Nothing was changed.";
            return RedirectToAction(nameof(Index), new { month });
        }

        try
        {
            var user = await _users.GetUserAsync(User);
            var result = await _svc.DeactivateAsync(month, scope, deductionCode, _storageRoot,
                user?.UserName, ct);

            var msg = $"Deactivated {result.Deactivated:N0} of {result.Selected:N0} selected IPPS rows ({scope}). " +
                      $"Backup saved as {Path.GetFileName(result.BackupFilePath)}.";
            if (result.Errors.Count > 0)
            {
                TempData["Error"] = msg + " Errors: " + string.Join(" | ", result.Errors);
            }
            else
            {
                TempData["Success"] = msg;
            }
            TempData["BackupFile"] = Path.GetFileName(result.BackupFilePath);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "HCM vs IPPS deactivation failed");
            TempData["Error"] = $"Deactivation failed: {ex.Message}";
        }

        return RedirectToAction(nameof(Index), new { month });
    }

    public IActionResult DownloadBackup(string file)
    {
        var name = Path.GetFileName(file ?? "");
        var path = Path.Combine(_storageRoot, "invoices", "hcm-ipps-deactivations", name);
        if (string.IsNullOrEmpty(name) || !System.IO.File.Exists(path)) return NotFound();
        return PhysicalFile(path,
            "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", name);
    }
}
