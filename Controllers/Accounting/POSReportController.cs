using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Sportive.API.Attributes;
using Sportive.API.Data;
using Sportive.API.Models;
using Sportive.API.Services;
using Sportive.API.Utils;
using Sportive.API.Extensions;

namespace Sportive.API.Controllers;

/// <summary>
/// Dedicated server-side POS daily report endpoint.
/// Computes all KPIs directly from DB — no pagination, no client-side math.
/// Delegates to POSDaySummaryCalculator (shared with POSShiftClosuresController).
/// </summary>
[ApiController]
[Route("api/pos-report")]
[RequirePermission(ModuleKeys.Pos)]
public class POSReportController : ControllerBase
{
    private readonly AppDbContext _db;

    public POSReportController(AppDbContext db)
    {
        _db = db;
    }

    /// <summary>
    /// GET /api/pos-report/summary?date=2024-06-01&stationId=DEFAULT
    /// Returns a fully computed POS daily summary — deterministic, no pagination gaps.
    /// Business day: 02:00 AM → next day 02:00 AM (Egypt time)
    /// </summary>
    [HttpGet("summary")]
    public async Task<IActionResult> GetDailySummary(
        [FromQuery] string date,
        [FromQuery] string? stationId = null,
        [FromQuery] int? branchId = null)
    {
        if (!DateTime.TryParse(date, out var parsedDate))
            return BadRequest(new { message = "Invalid date format. Use yyyy-MM-dd." });

        int? resolvedBranchId = branchId;
        bool canViewAll = await User.HasViewAllBranchesAsync(HttpContext);
        if (!canViewAll)
        {
            resolvedBranchId = User.GetBranchId();
        }

        var calc = await POSDaySummaryCalculator.ComputeDaySummaryAsync(_db, parsedDate, resolvedBranchId, stationId);

        return Ok(new
        {
            date = calc.Date,
            businessDayFrom = calc.BusinessDayFrom,
            businessDayTo = calc.BusinessDayTo,
            stationId = stationId ?? "DEFAULT",

            // Sales summary
            grossSales = Math.Round(calc.GrossSales, 2),
            totalDiscounts = Math.Round(calc.TotalDiscounts, 2),
            totalReturns = Math.Round(calc.TotalReturns, 2),
            netSales = Math.Round(calc.NetSales, 2),

            // Payment breakdown
            cashSales = Math.Round(calc.CashSales, 2),
            cardSales = Math.Round(calc.CardSales, 2),
            vodafoneSales = Math.Round(calc.VodafoneSales, 2),
            instapaySales = Math.Round(calc.InstapaySales, 2),
            walletSales = Math.Round(calc.WalletSales, 2),
            creditSales = Math.Round(calc.CreditSales, 2),

            // Cash flow
            cashReceipts = Math.Round(calc.CashReceipts, 2),
            expenses = Math.Round(calc.Expenses, 2),
            safeDrops = Math.Round(calc.SafeDrops, 2),
            paymentVoucherDebits = Math.Round(calc.PaymentVoucherDebits, 2),
            manualCashFlow = Math.Round(calc.ManualCashFlow, 2),
            cashReturns = Math.Round(calc.CashReturns, 2),
            expectedCash = Math.Round(calc.TotalDayExpectedCash, 2),
            totalDayExpectedCash = Math.Round(calc.TotalDayExpectedCash, 2),
            closedExpectedCash = Math.Round(calc.ClosedExpectedCash, 2),
            closedActualCash = Math.Round(calc.ClosedActualCash, 2),
            closedVariance = Math.Round(calc.ClosedVariance, 2),
            remainingExpectedCash = Math.Round(calc.RemainingExpectedCash, 2),
            closuresCount = calc.ClosuresCount,

            nonCashExpenses = Math.Round(calc.NonCashExpenses, 2),
            nonCashDrops = Math.Round(calc.NonCashDrops, 2),
            vodaExpenses = Math.Round(calc.VodaExpenses, 2),
            instaExpenses = Math.Round(calc.InstaExpenses, 2),
            bankExpenses = Math.Round(calc.BankExpenses, 2),

            // Counts
            ordersCount = calc.OrdersCount,
            returnsCount = calc.ReturnsCount,

            // Drawer movements (for shift closure table)
            drawerMovements = calc.DrawerMovements,

            // Raw account IDs (for frontend validation)
            accountIds = calc.AccountIds
        });
    }

    /// <summary>
    /// GET /api/pos-report/unclosed-days?stationId=...&branchId=...&daysLookback=30
    /// Finds any past business days in the last N days that have POS sales but were never closed or have unclosed remaining cash.
    /// Strictly excludes today's active business day.
    /// </summary>
    [HttpGet("unclosed-days")]
    public async Task<IActionResult> GetUnclosedDays(
        [FromQuery] string? stationId = null,
        [FromQuery] int? branchId = null,
        [FromQuery] int daysLookback = 30)
    {
        int? resolvedBranchId = branchId;
        bool canViewAll = await User.HasViewAllBranchesAsync(HttpContext);
        if (!canViewAll)
        {
            resolvedBranchId = User.GetBranchId();
        }

        var nowUtc = DateTime.UtcNow;
        var egyptTz = TimeZoneInfo.FindSystemTimeZoneById("Egypt Standard Time")
                      ?? TimeZoneInfo.FindSystemTimeZoneById("Arabic Standard Time");
        var egyptNow = TimeZoneInfo.ConvertTimeFromUtc(nowUtc, egyptTz);

        var todayBizDate = (egyptNow.Hour < TimeHelper.GetBusinessDayEndHour() ? egyptNow.Date.AddDays(-1) : egyptNow.Date);
        var todayBizDateStr = todayBizDate.ToString("yyyy-MM-dd");

        var lookback = Math.Min(90, Math.Max(7, daysLookback));
        var minDate = todayBizDate.AddDays(-lookback);

        var accountContext = await POSDaySummaryCalculator.LoadAccountContextAsync(_db);

        var minDateTime = minDate.AddHours(TimeHelper.GetBusinessDayEndHour());
        var maxDateTime = todayBizDate.AddHours(TimeHelper.GetBusinessDayEndHour());

        var pastOrderDatesQuery = _db.Orders.AsNoTracking()
            .Where(o => o.Source == OrderSource.POS
                     && o.CreatedAt >= minDateTime
                     && o.CreatedAt < maxDateTime
                     && o.Status != OrderStatus.Cancelled);

        if (resolvedBranchId.HasValue)
        {
            pastOrderDatesQuery = pastOrderDatesQuery.Where(o => o.BranchId == resolvedBranchId.Value);
        }

        var pastOrders = await pastOrderDatesQuery
            .Select(o => o.CreatedAt)
            .ToListAsync();

        var pastClosuresQuery = _db.POSShiftClosures.AsNoTracking()
            .Where(c => string.Compare(c.ClosureDate, minDate.ToString("yyyy-MM-dd")) >= 0
                     && string.Compare(c.ClosureDate, todayBizDateStr) < 0);

        if (resolvedBranchId.HasValue)
        {
            pastClosuresQuery = pastClosuresQuery.Where(c => c.BranchId == resolvedBranchId.Value);
        }

        var pastClosureDates = await pastClosuresQuery
            .Select(c => c.ClosureDate)
            .Distinct()
            .ToListAsync();

        var candidateDatesSet = new HashSet<string>(pastClosureDates);

        foreach (var dt in pastOrders)
        {
            var dtLocal = TimeZoneInfo.ConvertTimeFromUtc(dt.Kind == DateTimeKind.Utc ? dt : DateTime.SpecifyKind(dt, DateTimeKind.Utc), egyptTz);
            var bDate = dtLocal.Hour < TimeHelper.GetBusinessDayEndHour() ? dtLocal.Date.AddDays(-1) : dtLocal.Date;
            var bDateStr = bDate.ToString("yyyy-MM-dd");
            if (bDateStr != todayBizDateStr)
            {
                candidateDatesSet.Add(bDateStr);
            }
        }

        var unclosedDays = new List<object>();

        foreach (var dateStr in candidateDatesSet.OrderByDescending(d => d))
        {
            if (dateStr == todayBizDateStr) continue;
            if (!DateTime.TryParse(dateStr, out var parsedDate)) continue;

            var calc = await POSDaySummaryCalculator.ComputeDayCalculationAsync(_db, parsedDate, resolvedBranchId, stationId, accountContext);

            if (calc.OrdersCount > 0 || calc.ClosuresCount > 0 || calc.TotalDayExpectedCash != 0)
            {
                if (calc.ClosuresCount == 0 || calc.RemainingExpectedCash >= 1.0m)
                {
                    unclosedDays.Add(new
                    {
                        date = calc.Date,
                        ordersCount = calc.OrdersCount,
                        totalSales = Math.Round(calc.NetSales, 2),
                        expectedCash = Math.Round(calc.TotalDayExpectedCash, 2),
                        closedExpectedCash = Math.Round(calc.ClosedExpectedCash, 2),
                        closedActualCash = Math.Round(calc.ClosedActualCash, 2),
                        unclosedCash = Math.Round(Math.Max(0, calc.RemainingExpectedCash), 2),
                        closuresCount = calc.ClosuresCount,
                        isPartial = calc.ClosuresCount > 0
                    });
                }
            }
        }

        return Ok(unclosedDays);
    }

    [HttpGet("debug-day4")]
    public async Task<IActionResult> DebugDay4()
    {
        var date = new DateTime(2026, 7, 4);
        var from = date.Date.AddHours(TimeHelper.GetBusinessDayEndHour());
        var to = date.Date.AddDays(1).AddHours(TimeHelper.GetBusinessDayEndHour()).AddTicks(-1);

        var orders = await _db.Orders.Include(o => o.Items).Include(o => o.Payments).Where(o => o.CreatedAt >= from && o.CreatedAt <= to && o.Source == OrderSource.POS).ToListAsync();
        var journalEntries = await _db.JournalEntries.Include(j => j.Lines).Where(j => j.EntryDate >= from && j.EntryDate <= to).ToListAsync();

        var missingInvoices = orders.Where(o => o.Status != OrderStatus.Cancelled && !journalEntries.Any(j => j.Type == JournalEntryType.SalesInvoice && j.OrderId == o.Id)).Select(o => o.OrderNumber).ToList();
        var duplicateInvoices = journalEntries.Where(j => j.Type == JournalEntryType.SalesInvoice).GroupBy(j => j.OrderId).Where(g => g.Count() > 1).Select(g => g.Key).ToList();

        var sumSales = journalEntries.Where(j => j.Type == JournalEntryType.SalesInvoice).Sum(j => j.Lines.Where(l => l.Credit > 0).Sum(l => l.Credit));
        var sumReceipts = journalEntries.Where(j => j.Type == JournalEntryType.ReceiptVoucher).Sum(j => j.Lines.Where(l => l.Debit > 0).Sum(l => l.Debit));

        var expectedCash = orders.Sum(o => o.PaidAmount);

        var returnedOrders = orders.Where(o => o.Status == OrderStatus.Returned).ToList();
        var missingReturns = returnedOrders.Where(o => !journalEntries.Any(j => j.Type == JournalEntryType.SalesReturn && j.OrderId == o.Id)).Select(o => o.OrderNumber).ToList();

        return Ok(new {
            TotalOrders = orders.Count,
            TotalEntries = journalEntries.Count,
            MissingInvoices = missingInvoices,
            DuplicateInvoices = duplicateInvoices,
            SumSales = sumSales,
            SumReceipts = sumReceipts,
            ExpectedCashFromOrders = expectedCash,
            MissingReturns = missingReturns
        });
    }
}
