using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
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
    private readonly ILogger<HcmIppsOverviewController> _logger;

    public HcmIppsOverviewController(HcmIppsOverviewService svc, ILogger<HcmIppsOverviewController> logger)
    {
        _svc    = svc;
        _logger = logger;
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
}
