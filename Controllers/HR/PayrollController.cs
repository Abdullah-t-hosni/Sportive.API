using System.Security.Claims;
using Sportive.API.Attributes;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

using Sportive.API.Data;
using Sportive.API.DTOs;
using Sportive.API.Models;
using Sportive.API.Services;
using Sportive.API.Services.HR;
using Sportive.API.Utils;
using Sportive.API.Extensions;
using Sportive.API.Interfaces;

namespace Sportive.API.Controllers;

[ApiController]
[Route("api/payroll")]
[RequirePermission(ModuleKeys.HrPayroll)]
public class PayrollController : ControllerBase
{
    private readonly AppDbContext    _db;
    private readonly SequenceService _seq;
    private readonly AccountingCoreService _core;
    private readonly ITranslator _t;
    private readonly IAuditService _audit;

    public PayrollController(AppDbContext db, SequenceService seq, AccountingCoreService core, ITranslator t, IAuditService audit)
        => (_db, _seq, _core, _t, _audit) = (db, seq, core, t, audit);
    private string UserId => User.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? "";
    [HttpGet]
    public async Task<IActionResult> GetAll(
        [FromQuery] int? year = null, [FromQuery] int? month = null,
        [FromQuery] int page = 1, [FromQuery] int pageSize = 20)
    {
        try { await _db.Database.ExecuteSqlRawAsync("ALTER TABLE `PayrollRuns` ADD COLUMN `PeriodType` int NOT NULL DEFAULT 1;"); } catch {}
        try { await _db.Database.ExecuteSqlRawAsync("ALTER TABLE `PayrollRuns` ADD COLUMN `FromDate` datetime NULL;"); } catch {}
        try { await _db.Database.ExecuteSqlRawAsync("ALTER TABLE `PayrollRuns` ADD COLUMN `ToDate` datetime NULL;"); } catch {}
        try { 
            await _db.Database.ExecuteSqlRawAsync(@"
                UPDATE PayrollRuns pr 
                JOIN (
                    SELECT PayrollRunId, SUM(BasicSalary + TransportationAllowance + CommunicationAllowance + BonusAmount + FixedAllowance + OvertimeAmount + CommissionAmount - DeductionAmount - AdvanceDeducted - AbsenceDeduction) as RealNet 
                    FROM PayrollItems 
                    GROUP BY PayrollRunId
                ) pi ON pr.Id = pi.PayrollRunId 
                SET pr.TotalNetPayable = pi.RealNet 
                WHERE ABS(pr.TotalNetPayable - pi.RealNet) > 0.001;"); 
        } catch {}

        var q = _db.PayrollRuns.Include(p => p.Items).ThenInclude(i => i.Employee).AsQueryable();
        if (year.HasValue)  q = q.Where(p => p.PeriodYear  == year.Value);
        if (month.HasValue) q = q.Where(p => p.PeriodMonth == month.Value);

        bool canViewAll = await User.HasViewAllBranchesAsync(HttpContext);
        if (!canViewAll)
        {
            int? isolatedBranchId = User.GetBranchId();
            if (isolatedBranchId.HasValue)
            {
                q = q.Where(p => p.Items.Any(i => i.Employee.BranchId == isolatedBranchId.Value));
            }
        }

        var total = await q.CountAsync();
        var items = await q.OrderByDescending(p => p.PeriodYear).ThenByDescending(p => p.PeriodMonth)
            .Skip((page - 1) * pageSize).Take(pageSize)
            .Select(p => new PayrollRunSummaryDto(
                p.Id, p.PayrollNumber, p.PeriodYear, p.PeriodMonth,
                p.TotalNetPayable, p.Items.Count,
                p.Status == PayrollStatus.Paid ? 3 : p.Status == PayrollStatus.Posted ? 2 : 1,
                p.JournalEntryId, p.PaymentJournalEntryId, p.CreatedAt,
                p.Items.Count(i => i.IsPaid),
                p.Items.Sum(i => i.PaidAmount),
                p.PeriodType, p.FromDate, p.ToDate))
            .ToListAsync();

        return Ok(new PaginatedResult<PayrollRunSummaryDto>(items, total, page, pageSize,
            (int)Math.Ceiling((double)total / pageSize)));
    }

    [HttpGet("{id}")]
    public async Task<IActionResult> GetById(int id)
    {
        var run = await _db.PayrollRuns
            .Include(p => p.Items).ThenInclude(i => i.Employee).ThenInclude(e => e.Department)
            .FirstOrDefaultAsync(p => p.Id == id);
        if (run == null) return NotFound();

        // Dynamically sync and self-heal manual and automatic payments
        await PayrollSyncHelper.SyncPayrollRunPaymentsAsync(_db, _core, run.Id);

        var realNet = run.Items.Sum(i => i.NetPayable);
        if (Math.Abs(run.TotalNetPayable - realNet) > 0.001m)
        {
            run.TotalNetPayable = realNet;
            await _db.SaveChangesAsync();
        }

        return Ok(ToDto(run));
    }

    [HttpGet("calculate-attendance")]
    public async Task<IActionResult> CalculateAttendance(
        [FromQuery] int year, 
        [FromQuery] int month,
        [FromQuery] PayrollRunType runType = PayrollRunType.Monthly,
        [FromQuery] DateTime? fromDate = null,
        [FromQuery] DateTime? toDate = null)
    {
        DateTime startOfPeriod;
        DateTime endOfPeriod;

        if (runType == PayrollRunType.Weekly || runType == PayrollRunType.Daily || runType == PayrollRunType.Custom)
        {
            startOfPeriod = (fromDate ?? TimeHelper.GetEgyptTime()).Date;
            endOfPeriod = (toDate ?? startOfPeriod).Date.AddDays(1).AddTicks(-1);
        }
        else
        {
            startOfPeriod = new DateTime(year, month, 1);
            endOfPeriod = startOfPeriod.AddMonths(1).AddDays(-1);
        }

        var settings = await _db.StoreInfo.FirstOrDefaultAsync(x => x.StoreConfigId == 1);
        var enableGradPolicy = settings?.EnableGraduatedDelayPolicy ?? true;
        var graceMins = settings?.DelayGraceMinutes ?? 15;
        var quarterLimit = settings?.DelayQuarterDayLimitMinutes ?? 30;
        var halfLimit = settings?.DelayHalfDayLimitMinutes ?? 60;

        var periodStartDate = startOfPeriod.Date;
        var periodEndDate = endOfPeriod.Date;

        var empQuery = _db.Employees
            .Include(e => e.Advances)
            .Include(e => e.Bonuses)
            .Include(e => e.Deductions)
            .Include(e => e.CommissionSetting)
            .ThenInclude(s => s != null ? s.Tiers : null)
            .Where(e => e.HireDate <= endOfPeriod &&
                        (e.Status == EmployeeStatus.Active ||
                         (e.TerminationDate != null && e.TerminationDate >= periodStartDate)));

        bool canViewAll = await User.HasViewAllBranchesAsync(HttpContext);
        if (!canViewAll)
        {
            int? isolatedBranchId = User.GetBranchId();
            if (isolatedBranchId.HasValue)
            {
                empQuery = empQuery.Where(e => e.BranchId == isolatedBranchId.Value);
            }
        }

        var activeEmployees = (await empQuery.ToListAsync())
            .Where(e => CommissionCalculator.IsEmployeeEligibleForPayrollPeriod(e, periodStartDate, periodEndDate))
            .ToList();

        var attendances = await _db.EmployeeAttendances
            .Where(a => a.Date >= startOfPeriod.Date && a.Date <= endOfPeriod.Date)
            .ToListAsync();

        // Calculate commissions for the period
        // Calculate commissions for the period
        var endOfPeriodExclusive = (runType == PayrollRunType.Weekly || runType == PayrollRunType.Daily || runType == PayrollRunType.Custom)
            ? endOfPeriod.Date.AddDays(1)
            : startOfPeriod.AddMonths(1);
        var commContext = await CommissionCalculator.LoadPeriodContextAsync(_db, startOfPeriod, endOfPeriodExclusive);

        var result = new List<CreatePayrollItemDto>();

        foreach (var emp in activeEmployees)
        {
            var empEffectiveStart = emp.HireDate != default && emp.HireDate.Date > periodStartDate
                ? emp.HireDate.Date
                : periodStartDate;
            var empEffectiveEnd = emp.Status != EmployeeStatus.Active && emp.TerminationDate.HasValue && emp.TerminationDate.Value.Date < periodEndDate
                ? emp.TerminationDate.Value.Date
                : periodEndDate;
            var empEndExclusive = empEffectiveEnd.AddDays(1);
            bool isPartialServicePeriod = empEffectiveStart > periodStartDate || empEffectiveEnd < periodEndDate;

            var empAttendances = attendances
                .Where(a => a.EmployeeId == emp.Id && a.Date.Date >= empEffectiveStart && a.Date.Date <= empEffectiveEnd)
                .ToList();

            decimal overtimeHours;
            decimal absenceDays;
            decimal delayMinutes;

            var globalToday = TimeHelper.GetEgyptTime().Date;
            int missingCheckoutDays = 0;
            foreach (var a in empAttendances)
            {
                bool isVerified = !string.IsNullOrEmpty(a.Notes) && (a.Notes.Contains("[Verified]") || a.Notes.Contains("[Ù…Ø¹ØªÙ…Ø¯]"));
                bool isMissingCheckout = !a.IsAbsent && a.CheckIn != null && a.CheckOut == null;
                bool isToday = a.Date.Date == globalToday;
                
                if (isMissingCheckout && !isVerified && !isToday)
                {
                    missingCheckoutDays++;
                }
            }

            if (emp.AttendanceMode == AttendanceMode.MonthlyTotal)
            {
                // â•â•â• ÙˆØ¶Ø¹ Ø§Ù„Ø¥Ø¬Ù…Ø§Ù„ÙŠ Ø§Ù„Ø´Ù‡Ø±ÙŠ â•â•â•â•â•â•â•â•â•â•â•â•â•â•â•â•â•â•â•â•â•â•â•â•â•â•â•â•â•â•â•â•â•â•â•â•â•â•â•â•â•â•â•â•â•â•
                // Ø§Ù„Ù…Ø³ØªÙ‡Ø¯Ù = (Ø£ÙŠØ§Ù… Ø§Ù„Ø¹Ù…Ù„ Ø§Ù„Ø´Ù‡Ø±ÙŠØ© - Ø£ÙŠØ§Ù… Ø§Ù„Ø¥Ø¬Ø§Ø²Ø©) Ã— Ø³Ø§Ø¹Ø§Øª Ø§Ù„Ø¹Ù…Ù„ Ø§Ù„ÙŠÙˆÙ…ÙŠØ©
                var workDays     = emp.DaysPerMonth > 0 ? emp.DaysPerMonth : 26;
                var vacDays      = emp.MonthlyVacationDays >= 0 ? emp.MonthlyVacationDays : 0;
                
                var weekendDays = (emp.WeeklyDaysOff ?? "Friday")
                    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Select(d => d.Trim().ToLower())
                    .ToList();

                var daysInPeriod = DateTime.DaysInMonth(year, month);
                var passedWorkingDays = 0;
                var totalWorkingDaysInMonth = 0;

                for (int day = 1; day <= daysInPeriod; day++)
                {
                    var date = new DateTime(year, month, day);
                    var dayNameAr = date.ToString("dddd", new System.Globalization.CultureInfo("ar-EG")).ToLower();
                    var dayNameEn = date.ToString("dddd", new System.Globalization.CultureInfo("en-US")).ToLower();
                    var isWeekend = weekendDays.Contains(dayNameEn) || weekendDays.Contains(dayNameAr);
                    
                    if (!isWeekend) 
                    {
                        totalWorkingDaysInMonth++;
                        bool inServiceWindow = date >= empEffectiveStart && date <= empEffectiveEnd;
                        bool isCountableDay = (year == globalToday.Year && month == globalToday.Month) ? date < globalToday : true;
                        if (inServiceWindow && isCountableDay) passedWorkingDays++;
                    }
                }

                // Ø¥Ø°Ø§ Ù„Ù… ÙŠÙƒÙ† Ù‡Ù†Ø§Ùƒ Ø£ÙŠ Ø³Ø¬Ù„ Ø­Ø¶ÙˆØ± â†’ Ø§Ù„Ù…ÙˆØ¸Ù ØºÙŠØ± Ù…Ø³Ø¬Ù‘Ù„ ÙÙŠ Ù‡Ø°Ø§ Ø§Ù„Ù†Ø¸Ø§Ù…
                if (empAttendances.Count == 0)
                {
                    absenceDays   = 0;
                    overtimeHours = 0;
                    delayMinutes  = 0;
                }
                else
                {
                    var effWorkDays = (decimal)workDays;
                    if (((year == globalToday.Year && month == globalToday.Month) || isPartialServicePeriod) && totalWorkingDaysInMonth > 0)
                    {
                        var targetRatio = (decimal)passedWorkingDays / totalWorkingDaysInMonth;
                        effWorkDays = workDays * targetRatio;
                    }
                    
                    effWorkDays  = Math.Max(effWorkDays - vacDays, 1m); // Ù„Ø§ ÙŠÙ‚Ù„ Ø¹Ù† 1
                    var dailyHours   = emp.WorkHoursPerDay > 0 ? emp.WorkHoursPerDay : 9m;
                    var monthlyTarget = (decimal)effWorkDays * dailyHours;

                    var actualHours  = empAttendances.Where(a => !a.IsAbsent).Sum(a => a.WorkHours);
                    var diff         = actualHours - monthlyTarget;

                    overtimeHours = diff > 0 ? diff : 0;

                    // Ø§Ù„Ø³Ø§Ø¹Ø§Øª Ø§Ù„Ù†Ø§Ù‚ØµØ© â†’ ØªØ­ÙˆÙŠÙ„ Ù„Ø£ÙŠØ§Ù… ØºÙŠØ§Ø¨ Ø¨Ø§Ù„ØªÙ†Ø§Ø³Ø¨
                    // Ù…Ù„Ø§Ø­Ø¸Ø©: missingCheckoutDays Ù„Ø§ ÙŠÙØ¶Ø§Ù Ù‡Ù†Ø§ Ù„Ø£Ù† Ø§Ù„Ø³Ø§Ø¹Ø§Øª ØªØ¹ÙƒØ³ Ø°Ù„Ùƒ Ù…Ø¨Ø§Ø´Ø±Ø©Ù‹
                    var shortHours   = diff < 0 ? Math.Abs(diff) : 0;
                    absenceDays      = dailyHours > 0 ? shortHours / dailyHours : 0;
                    delayMinutes     = 0; // Ù„Ø§ ØªØ£Ø®ÙŠØ± ÙÙŠ Ù‡Ø°Ø§ Ø§Ù„ÙˆØ¶Ø¹
                }
            }
            else if (emp.AttendanceMode == AttendanceMode.Daily)
            {
                // â•â•â• ÙˆØ¶Ø¹ ÙˆØ±Ø¯ÙŠØ© Ø¨Ø§Ù„ÙŠÙˆÙ… (Ø§Ù„Ø¹Ù…Ø§Ù„Ø© Ø§Ù„ÙŠÙˆÙ…ÙŠØ©) â•â•â•â•â•â•â•â•â•â•â•â•â•â•â•â•â•â•â•â•â•â•â•â•â•â•â•â•â•â•â•â•â•â•â•â•â•â•â•â•â•â•
                // ÙŠÙØ­Ø§Ø³Ø¨ Ø§Ù„Ø¹Ø§Ù…Ù„ Ø¹Ù„Ù‰ Ø£ÙŠØ§Ù… Ø§Ù„Ø­Ø¶ÙˆØ± Ø§Ù„ÙØ¹Ù„ÙŠØ© ÙÙ‚Ø· (Ù„Ø§ ÙŠÙˆØ¬Ø¯ Ø®ØµÙ… ØºÙŠØ§Ø¨)
                absenceDays = 0;
                overtimeHours = empAttendances.Sum(a => a.OvertimeHours);
                delayMinutes = (!emp.IsFlexible && emp.EnableDelayRules) ? empAttendances.Sum(a => a.DelayMinutes) : 0;
            }
            else
            {
                // â•â•â• ÙˆØ¶Ø¹ Fixed / Flexible: Ø­Ø³Ø§Ø¨ ÙŠÙˆÙ…ÙŠ ÙƒØ§Ù„Ù…Ø¹ØªØ§Ø¯ â•â•â•â•â•â•â•â•â•â•â•â•â•â•â•â•â•â•â•â•â•â•

                // Ø­Ø³Ø§Ø¨ Ø§Ù„ØºÙŠØ§Ø¨ (ØµØ±ÙŠØ­ Ø£Ùˆ Ø£ÙŠØ§Ù… Ù†Ø§Ù‚ØµØ©)
                var weekendDays = (emp.WeeklyDaysOff ?? "Friday")
                    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Select(d => d.Trim().ToLower())
                    .ToList();

                var today = TimeHelper.GetEgyptTime().Date;
                var daysInPeriod = DateTime.DaysInMonth(year, month);
                var missingDays = 0;

                // Ù†Ø­Ø³Ø¨ Ø§Ù„Ø£ÙŠØ§Ù… Ø§Ù„Ù†Ø§Ù‚ØµØ© ÙÙ‚Ø· Ø¥Ø°Ø§ ÙƒØ§Ù† Ø§Ù„Ù…ÙˆØ¸Ù Ù„Ø¯ÙŠÙ‡ Ø³Ø¬Ù„Ø§Øª Ø­Ø¶ÙˆØ± ÙÙŠ Ø§Ù„ÙØªØ±Ø©
                // (Ù…ÙˆØ¸Ù Ø¨Ø¯ÙˆÙ† Ø£ÙŠ Ø³Ø¬Ù„Ø§Øª ÙŠÙØ¹ØªØ¨Ø± ØºÙŠØ± Ù…Ø³Ø¬Ù‘Ù„ ÙÙŠ Ø§Ù„Ù†Ø¸Ø§Ù… ÙˆÙ„ÙŠØ³ ØºØ§Ø¦Ø¨Ø§Ù‹)
                if (empAttendances.Count > 0)
                {
                    for (int day = 1; day <= daysInPeriod; day++)
                    {
                        var date = new DateTime(year, month, day);
                        if (date < empEffectiveStart || date > empEffectiveEnd) continue;
                        if (date >= today) continue; // ØªØ¬Ø§Ù‡Ù„ Ø§Ù„ÙŠÙˆÙ… Ø§Ù„Ø­Ø§Ù„ÙŠ (Ù‚Ø¯ Ù„Ø§ ÙŠÙƒÙˆÙ† Ø³Ø¬Ù„ Ø¨Ø¹Ø¯)

                        var dayNameAr = date.ToString("dddd", new System.Globalization.CultureInfo("ar-EG")).ToLower();
                        var dayNameEn = date.ToString("dddd", new System.Globalization.CultureInfo("en-US")).ToLower();
                        var isWeekend = weekendDays.Contains(dayNameEn) || weekendDays.Contains(dayNameAr);
                        if (isWeekend) continue;

                        if (!empAttendances.Any(a => a.Date.Date == date)) missingDays++;
                    }
                }

                absenceDays   = empAttendances.Count(a => a.IsAbsent) + missingDays + missingCheckoutDays;
                overtimeHours = empAttendances.Sum(a => a.OvertimeHours);
                delayMinutes  = empAttendances.Sum(a => a.DelayMinutes);
            }


            // Financial Calculations
            decimal? overrideBasicSalary = null;
            decimal absenceDeduction = 0m;
            decimal overtimeAmount = 0m;
            decimal delayDeduction = 0m;

            if (emp.AttendanceMode == AttendanceMode.Daily)
            {
                var dailyWage = emp.BaseSalary;
                var targetDailyHours = emp.WorkHoursPerDay > 0 ? (decimal)emp.WorkHoursPerDay : 9m;
                var hourlyWage = targetDailyHours > 0 ? (dailyWage / targetDailyHours) : 0m;

                // â•â•â• Ø§Ù„Ø¹Ù…Ø§Ù„Ø© Ø§Ù„ÙŠÙˆÙ…ÙŠØ©: Ø§Ø­ØªØ³Ø§Ø¨ ÙŠÙˆÙ…ÙŠØ© ÙƒØ§Ù…Ù„Ø© Ù„ÙƒÙ„ ÙŠÙˆÙ… Ø­Ø¶ÙˆØ± Ù…Ø¹ØªÙ…Ø¯ â•â•â•â•â•â•â•â•â•â•â•â•â•â•
                // ÙƒÙ„ ÙŠÙˆÙ… ØªÙ… ØªØ³Ø¬ÙŠÙ„ Ø­Ø¶ÙˆØ± ÙÙŠÙ‡ (Ø³Ø§Ø¹Ø§Øª Ø¹Ù…Ù„ > 0 Ø£Ùˆ Ø¨ØµÙ…Ø© Ø¯Ø®ÙˆÙ„ Ù…Ø³Ø¬Ù„Ø©) ÙˆÙ„Ù… ÙŠÙØ³Ø¬Ù„ ØºØ§Ø¦Ø¨Ø§Ù‹ = ÙŠÙˆÙ…ÙŠØ© ÙƒØ§Ù…Ù„Ø©
                var attendedDays = empAttendances
                    .Where(a => !a.IsAbsent && (a.WorkHours > 0 || a.CheckIn != null))
                    .Select(a => a.Date.Date)
                    .Distinct()
                    .Count();

                var calculatedBasic = Math.Round(attendedDays * dailyWage, 2);
                overrideBasicSalary = calculatedBasic;

                absenceDeduction = 0m;

                overtimeAmount = Math.Round(overtimeHours * hourlyWage * emp.OvertimeMultiplier, 2);

                if (!emp.IsFlexible && emp.EnableDelayRules)
                {
                    if (enableGradPolicy)
                    {
                        decimal totalDeductedDays = 0m;
                        foreach (var att in empAttendances)
                        {
                            if (att.DelayMinutes > 0 && !att.IsAbsent)
                            {
                                if (att.DelayMinutes > graceMins)
                                {
                                    if (quarterLimit > 0 && att.DelayMinutes <= quarterLimit)
                                        totalDeductedDays += 0.25m;
                                    else if (halfLimit > 0 && att.DelayMinutes <= halfLimit)
                                        totalDeductedDays += 0.50m;
                                    else if (halfLimit > 0 && att.DelayMinutes > halfLimit)
                                        totalDeductedDays += 1.00m;
                                }
                            }
                        }
                        delayDeduction = Math.Round(totalDeductedDays * dailyWage, 2);
                    }
                    else
                    {
                        delayDeduction = Math.Round((delayMinutes / 60m) * hourlyWage, 2);
                    }
                }
                else
                {
                    delayDeduction = 0m;
                }
            }
            else
            {
                var baseSalary = emp.BaseSalary;
                var daysPerMonth = emp.DaysPerMonth > 0 ? emp.DaysPerMonth : 26;
                var workHoursPerDay = emp.WorkHoursPerDay > 0 ? (decimal)emp.WorkHoursPerDay : 9m;

                if (isPartialServicePeriod)
                {
                    var totalPeriodDays = Math.Max(1, (periodEndDate - periodStartDate).Days + 1);
                    var activeServiceDays = Math.Max(0, (empEffectiveEnd - empEffectiveStart).Days + 1);
                    overrideBasicSalary = Math.Round(baseSalary * activeServiceDays / totalPeriodDays, 2);
                }

                absenceDeduction = Math.Round(absenceDays * (baseSalary / daysPerMonth), 2);
                overtimeAmount = Math.Round(overtimeHours * (baseSalary / daysPerMonth / workHoursPerDay) * emp.OvertimeMultiplier, 2);

                if (enableGradPolicy)
                {
                    decimal totalDeductedDays = 0m;
                    foreach (var att in empAttendances)
                    {
                        if (att.DelayMinutes > 0 && !att.IsAbsent)
                        {
                            if (att.DelayMinutes > graceMins)
                            {
                                if (quarterLimit > 0 && att.DelayMinutes <= quarterLimit)
                                {
                                    totalDeductedDays += 0.25m; // Ø±Ø¨Ø¹ ÙŠÙˆÙ…
                                }
                                else if (halfLimit > 0 && att.DelayMinutes <= halfLimit)
                                {
                                    totalDeductedDays += 0.50m; // Ù†ØµÙ ÙŠÙˆÙ…
                                }
                                else if (halfLimit > 0 && att.DelayMinutes > halfLimit)
                                {
                                    totalDeductedDays += 1.00m; // ÙŠÙˆÙ… ÙƒØ§Ù…Ù„
                                }
                            }
                        }
                    }
                    delayDeduction = Math.Round(totalDeductedDays * (baseSalary / daysPerMonth), 2);
                }
                else
                {
                    delayDeduction = Math.Round((delayMinutes / 60m) * (baseSalary / daysPerMonth / workHoursPerDay), 2);
                }
            }

            // Advances
            var remainingAdvance = emp.Advances
                .Where(a => a.Status != AdvanceStatus.FullyDeducted && a.AdvanceDate <= endOfPeriod)
                .Sum(a => a.Amount - a.DeductedAmount);
            var effectiveBaseForAdvance = overrideBasicSalary ?? emp.BaseSalary;
            var proposedAdvanceDeduct = Math.Min(remainingAdvance, Math.Round(effectiveBaseForAdvance * 0.25m, 2));

            // Bonuses (Pending)
            var pendingBonuses = emp.Bonuses
                .Where(b => b.PayrollRunId == null && b.CashAccountId == null && b.BonusDate <= endOfPeriod)
                .Sum(b => b.Amount);

            // Deductions (Pending)
            var pendingDeductions = emp.Deductions
                .Where(d => d.PayrollRunId == null && d.CashAccountId == null && d.DeductionDate <= endOfPeriod)
                .Sum(d => d.Amount);
            // Total Deduction = Pending Deductions + Delay Deduction (FixedDeduction has been deprecated/removed)
            var totalDeduction = pendingDeductions + delayDeduction;

            var notesList = new List<string>();
            if (isPartialServicePeriod && emp.AttendanceMode != AttendanceMode.Daily)
            {
                var totalPeriodDays = Math.Max(1, (periodEndDate - periodStartDate).Days + 1);
                var activeServiceDays = Math.Max(0, (empEffectiveEnd - empEffectiveStart).Days + 1);
                if (empEffectiveEnd < periodEndDate && emp.Status != EmployeeStatus.Active)
                {
                    var reasonLabel = emp.Status == EmployeeStatus.Terminated ? "Ø¥Ù†Ù‡Ø§Ø¡ Ø§Ù„Ø®Ø¯Ù…Ø©" : "Ø§Ù„Ø¥ÙŠÙ‚Ø§Ù";
                    notesList.Add($"Ø§Ø­ØªØ³Ø§Ø¨ Ù†Ø³Ø¨ÙŠ ({activeServiceDays}/{totalPeriodDays} ÙŠÙˆÙ…) Ø­ØªÙ‰ ØªØ§Ø±ÙŠØ® {reasonLabel} {empEffectiveEnd:yyyy-MM-dd}");
                }
                else if (empEffectiveStart > periodStartDate)
                {
                    notesList.Add($"Ø§Ø­ØªØ³Ø§Ø¨ Ù†Ø³Ø¨ÙŠ ({activeServiceDays}/{totalPeriodDays} ÙŠÙˆÙ…) Ù…Ù† ØªØ§Ø±ÙŠØ® Ø§Ù„ØªØ¹ÙŠÙŠÙ† {empEffectiveStart:yyyy-MM-dd}");
                }
            }
            if (emp.AttendanceMode == AttendanceMode.Daily)
            {
                var dailyWage = emp.BaseSalary;
                var attendedDays = empAttendances
                    .Where(a => !a.IsAbsent && (a.WorkHours > 0 || a.CheckIn != null))
                    .Select(a => a.Date.Date)
                    .Distinct()
                    .Count();
                notesList.Add($"Ø¹Ù…Ø§Ù„Ø© ÙŠÙˆÙ…ÙŠØ©: {attendedDays} ÙŠÙˆÙ… Ø­Ø¶ÙˆØ± Ã— {dailyWage:N0} Ø¬.Ù…/ÙŠÙˆÙ… = {overrideBasicSalary} Ø¬.Ù…");
            }
            if (delayMinutes > 0)
                notesList.Add($"Ø®ØµÙ… ØªØ£Ø®ÙŠØ±: {(int)delayMinutes} Ø¯Ù‚ÙŠÙ‚Ø© Ø¨Ù‚ÙŠÙ…Ø© {delayDeduction} Ø¬.Ù…");
            if (absenceDays > 0)
                notesList.Add($"ØºÙŠØ§Ø¨: {absenceDays} Ø£ÙŠØ§Ù… Ø¨Ù‚ÙŠÙ…Ø© {absenceDeduction} Ø¬.Ù…");
            if (overtimeHours > 0)
                notesList.Add($"Ø¥Ø¶Ø§ÙÙŠ: {overtimeHours:F1} Ø³Ø§Ø¹Ø© Ø¨Ù‚ÙŠÙ…Ø© {overtimeAmount} Ø¬.Ù…");

            // Calculate Commission Amount for Draft
            var commCalc = commContext.CalculateForEmployee(emp);
            decimal earnedCommission = commCalc.EarnedCommission;
            if (!string.IsNullOrEmpty(commCalc.AuditNote))
            {
                notesList.Add(commCalc.AuditNote);
            }

            var notes = string.Join(" | ", notesList);

            result.Add(new CreatePayrollItemDto(
                emp.Id,
                overrideBasicSalary,
                emp.TransportationAllowance,
                emp.CommunicationAllowance,
                emp.BonusAmount + pendingBonuses,
                emp.FixedAllowance,
                totalDeduction,
                proposedAdvanceDeduct,
                (int)Math.Round(absenceDays, MidpointRounding.AwayFromZero),
                absenceDeduction,
                overtimeHours,
                overtimeAmount,
                notes,
                earnedCommission
            ));
        }

        return Ok(result);
    }

    // POST /api/payroll 
    [HttpPost]
    public async Task<IActionResult> Create([FromBody] CreatePayrollRunDto dto)
    {
        try 
        {
            if (dto == null || dto.Items == null || !dto.Items.Any()) 
                return BadRequest(new { message = _t.Get("HR.PayrollMinOneEmployee") });

            var lang = Request.Headers["Accept-Language"].ToString().StartsWith("en") ? "en" : "ar";

            var existing = await _db.PayrollRuns.FirstOrDefaultAsync(p => 
                p.PeriodType == dto.PeriodType && 
                ((dto.PeriodType == PayrollRunType.Monthly && p.PeriodYear == dto.PeriodYear && p.PeriodMonth == dto.PeriodMonth) ||
                 (dto.PeriodType != PayrollRunType.Monthly && p.FromDate == dto.FromDate && p.ToDate == dto.ToDate)));
            if (existing != null)
            {
                return Conflict(new { 
                    message = lang == "ar" ? _t.Get("HR.PayrollAlreadyExists", dto.PeriodMonth.ToString(), dto.PeriodYear.ToString(), existing.PayrollNumber) : $"A payroll run for {dto.PeriodMonth}/{dto.PeriodYear} already exists with number ({existing.PayrollNumber}).",
                    existingId = existing.Id
                });
            }

            var payNo = await _seq.NextAsync("PAY");

            var run = new PayrollRun
            {
                PayrollNumber              = payNo,
                PeriodYear                 = dto.PeriodYear,
                PeriodMonth                = dto.PeriodMonth,
                PeriodType                 = dto.PeriodType,
                FromDate                   = dto.FromDate,
                ToDate                     = dto.ToDate,
                Notes                      = dto.Notes?.Trim(),
                WagesExpenseAccountId      = dto.WagesExpenseAccountId,
                AccruedSalariesAccountId   = dto.AccruedSalariesAccountId,
                DeductionRevenueAccountId  = dto.DeductionRevenueAccountId,
                AdvancesAccountId          = dto.AdvancesAccountId,
                Status                     = PayrollStatus.Draft,
                CreatedAt                  = TimeHelper.GetEgyptTime(),
                CreatedByUserId            = UserId
            };

            decimal totalBasic = 0, totalTrans = 0, totalComm = 0, totalBonus = 0, totalFixedAll = 0, totalDed = 0, totalAdv = 0, totalAbsence = 0, totalOvertime = 0;
            decimal totalCommission = 0;

            DateTime startOfPeriod;
            DateTime endOfPeriod;

            if (dto.PeriodType == PayrollRunType.Weekly || dto.PeriodType == PayrollRunType.Daily || dto.PeriodType == PayrollRunType.Custom)
            {
                startOfPeriod = (dto.FromDate ?? TimeHelper.GetEgyptTime()).Date;
                endOfPeriod = (dto.ToDate ?? startOfPeriod).Date.AddDays(1).AddTicks(-1);
            }
            else
            {
                startOfPeriod = new DateTime(dto.PeriodYear, dto.PeriodMonth, 1);
                endOfPeriod = startOfPeriod.AddMonths(1);
            }
            
            var endOfPeriodExclusive = (dto.PeriodType != PayrollRunType.Monthly) ? (dto.ToDate ?? startOfPeriod).Date.AddDays(1) : startOfPeriod.AddMonths(1);
            var commContext = await CommissionCalculator.LoadPeriodContextAsync(_db, startOfPeriod, endOfPeriodExclusive);

            foreach (var itemDto in dto.Items)
            {
                var emp = await _db.Employees
                    .Include(e => e.CommissionSetting)
                    .ThenInclude(s => s != null ? s.Tiers : null)
                    .FirstOrDefaultAsync(e => e.Id == itemDto.EmployeeId);
                    
                if (emp == null) continue;

                var basic = itemDto.OverrideBasicSalary ?? emp.BaseSalary;
                var trans = itemDto.TransportationAllowance;
                var comm  = itemDto.CommunicationAllowance;
                var bonus = itemDto.BonusAmount;
                var fixAll = itemDto.FixedAllowance;

                // Calculate Commission (respect explicit manual override including 0; only auto-calc when omitted/null)
                decimal earnedCommission = itemDto.CommissionAmount ?? 0;
                string? itemNotes = itemDto.Notes;
                if (!itemDto.CommissionAmount.HasValue)
                {
                    var commCalc = commContext.CalculateForEmployee(emp);
                    earnedCommission = commCalc.EarnedCommission;
                    if (string.IsNullOrWhiteSpace(itemNotes) && !string.IsNullOrEmpty(commCalc.AuditNote))
                    {
                        itemNotes = commCalc.AuditNote;
                    }
                }

                totalBasic += basic;
                totalTrans += trans;
                totalComm  += comm;
                totalBonus += bonus;
                totalFixedAll += fixAll;
                totalDed   += itemDto.DeductionAmount;
                totalAdv   += itemDto.AdvanceDeducted;
                totalAbsence += itemDto.AbsenceDeduction;
                totalOvertime += itemDto.OvertimeAmount;
                totalCommission += earnedCommission;

                run.Items.Add(new PayrollItem
                {
                    EmployeeId      = emp.Id,
                    BasicSalary     = basic,
                    TransportationAllowance = trans,
                    CommunicationAllowance  = comm,
                    BonusAmount     = bonus,
                    FixedAllowance  = fixAll,
                    DeductionAmount = itemDto.DeductionAmount,
                    AdvanceDeducted = itemDto.AdvanceDeducted,
                    AbsenceDays     = itemDto.AbsenceDays,
                    AbsenceDeduction = itemDto.AbsenceDeduction,
                    OvertimeHours   = itemDto.OvertimeHours,
                    OvertimeAmount  = itemDto.OvertimeAmount,
                    CommissionAmount = earnedCommission,
                    Notes           = itemNotes,
                    CreatedAt       = TimeHelper.GetEgyptTime()
                });
            }

            run.TotalBasicSalary      = totalBasic;
            run.TotalTransportation   = totalTrans;
            run.TotalCommunication    = totalComm;
            run.TotalBonuses          = totalBonus;
            run.TotalFixedAllowances  = totalFixedAll;
            run.TotalOvertimeAmount    = totalOvertime;
            run.TotalDeductions       = totalDed;
            run.TotalAbsenceDeduction  = totalAbsence;
            run.TotalAdvancesDeducted = totalAdv;
            run.TotalNetPayable       = run.Items.Sum(i => i.NetPayable);

            _db.PayrollRuns.Add(run);
            await _db.SaveChangesAsync();
            try { await _audit.LogAsync("CreatePayrollRun", "PayrollRun", run.Id.ToString(), $"Created payroll run {run.PayrollNumber}", User.FindFirstValue(ClaimTypes.NameIdentifier), User.FindFirstValue(ClaimTypes.Name)); } catch { }
            return Ok(new { id = run.Id, payrollNumber = run.PayrollNumber });
        }
        catch (Exception ex)
        {
            return StatusCode(500, new { message = _t.Get("HR.PayrollCreateError"), details = ex.Message });
        }
    }

    // PUT /api/payroll/{id}
    [HttpPut("{id}")]
    public async Task<IActionResult> Update(int id, [FromBody] CreatePayrollRunDto dto)
    {
        try 
        {
            if (dto == null || dto.Items == null || !dto.Items.Any()) 
                return BadRequest(new { message = _t.Get("HR.PayrollMinOneEmployee") });

            var run = await _db.PayrollRuns
                .Include(p => p.Items)
                .FirstOrDefaultAsync(p => p.Id == id);

            if (run == null) return NotFound();
            if (run.Status != PayrollStatus.Draft)
                return BadRequest(new { message = "Only draft payroll runs can be updated." });

            var lang = Request.Headers["Accept-Language"].ToString().StartsWith("en") ? "en" : "ar";

            // Update basic fields
            run.PeriodYear                 = dto.PeriodYear;
            run.PeriodMonth                = dto.PeriodMonth;
            run.Notes                      = dto.Notes?.Trim();
            if (dto.WagesExpenseAccountId.HasValue) run.WagesExpenseAccountId = dto.WagesExpenseAccountId;
            if (dto.AccruedSalariesAccountId.HasValue) run.AccruedSalariesAccountId = dto.AccruedSalariesAccountId;
            if (dto.DeductionRevenueAccountId.HasValue) run.DeductionRevenueAccountId = dto.DeductionRevenueAccountId;
            if (dto.AdvancesAccountId.HasValue) run.AdvancesAccountId = dto.AdvancesAccountId;
            run.UpdatedAt                  = TimeHelper.GetEgyptTime();

            // Clear old items
            _db.PayrollItems.RemoveRange(run.Items);
            run.Items.Clear();

            decimal totalBasic = 0, totalTrans = 0, totalComm = 0, totalBonus = 0, totalFixedAll = 0, totalDed = 0, totalAdv = 0, totalAbsence = 0, totalOvertime = 0;
            decimal totalCommission = 0;

            DateTime startOfPeriod;
            if (dto.PeriodType == PayrollRunType.Weekly || dto.PeriodType == PayrollRunType.Daily || dto.PeriodType == PayrollRunType.Custom)
            {
                startOfPeriod = (dto.FromDate ?? TimeHelper.GetEgyptTime()).Date;
            }
            else
            {
                startOfPeriod = new DateTime(dto.PeriodYear, dto.PeriodMonth, 1);
            }
            var endOfPeriodExclusive = (dto.PeriodType != PayrollRunType.Monthly) ? (dto.ToDate ?? startOfPeriod).Date.AddDays(1) : startOfPeriod.AddMonths(1);
            var commContext = await CommissionCalculator.LoadPeriodContextAsync(_db, startOfPeriod, endOfPeriodExclusive);

            foreach (var itemDto in dto.Items)
            {
                var emp = await _db.Employees
                    .Include(e => e.CommissionSetting)
                    .ThenInclude(s => s != null ? s.Tiers : null)
                    .FirstOrDefaultAsync(e => e.Id == itemDto.EmployeeId);
                    
                if (emp == null) continue;

                var basic = itemDto.OverrideBasicSalary ?? emp.BaseSalary;
                var trans = itemDto.TransportationAllowance;
                var comm  = itemDto.CommunicationAllowance;
                var bonus = itemDto.BonusAmount;
                var fixAll = itemDto.FixedAllowance;

                // Calculate Commission (respect explicit manual override including 0; only auto-calc when omitted/null)
                decimal earnedCommission = itemDto.CommissionAmount ?? 0;
                string? itemNotes = itemDto.Notes;
                if (!itemDto.CommissionAmount.HasValue)
                {
                    var commCalc = commContext.CalculateForEmployee(emp);
                    earnedCommission = commCalc.EarnedCommission;
                    if (string.IsNullOrWhiteSpace(itemNotes) && !string.IsNullOrEmpty(commCalc.AuditNote))
                    {
                        itemNotes = commCalc.AuditNote;
                    }
                }

                totalBasic += basic;
                totalTrans += trans;
                totalComm  += comm;
                totalBonus += bonus;
                totalFixedAll += fixAll;
                totalDed   += itemDto.DeductionAmount;
                totalAdv   += itemDto.AdvanceDeducted;
                totalAbsence += itemDto.AbsenceDeduction;
                totalOvertime += itemDto.OvertimeAmount;
                totalCommission += earnedCommission;

                run.Items.Add(new PayrollItem
                {
                    EmployeeId      = emp.Id,
                    BasicSalary     = basic,
                    TransportationAllowance = trans,
                    CommunicationAllowance  = comm,
                    BonusAmount     = bonus,
                    FixedAllowance  = fixAll,
                    DeductionAmount = itemDto.DeductionAmount,
                    AdvanceDeducted = itemDto.AdvanceDeducted,
                    AbsenceDays     = itemDto.AbsenceDays,
                    AbsenceDeduction = itemDto.AbsenceDeduction,
                    OvertimeHours   = itemDto.OvertimeHours,
                    OvertimeAmount  = itemDto.OvertimeAmount,
                    CommissionAmount = earnedCommission,
                    Notes           = itemNotes,
                    CreatedAt       = TimeHelper.GetEgyptTime()
                });
            }

            run.TotalBasicSalary      = totalBasic;
            run.TotalTransportation   = totalTrans;
            run.TotalCommunication    = totalComm;
            run.TotalBonuses          = totalBonus;
            run.TotalFixedAllowances  = totalFixedAll;
            run.TotalOvertimeAmount    = totalOvertime;
            run.TotalDeductions       = totalDed;
            run.TotalAbsenceDeduction  = totalAbsence;
            run.TotalAdvancesDeducted = totalAdv;
            run.TotalNetPayable       = run.Items.Sum(i => i.NetPayable);

            await _db.SaveChangesAsync();
            try { await _audit.LogAsync("UpdatePayrollRun", "PayrollRun", run.Id.ToString(), $"Updated payroll run {run.PayrollNumber}", User.FindFirstValue(ClaimTypes.NameIdentifier), User.FindFirstValue(ClaimTypes.Name)); } catch { }
            return Ok(new { id = run.Id, payrollNumber = run.PayrollNumber });
        }
        catch (Exception ex)
        {
            return StatusCode(500, new { message = "Error updating payroll run.", details = ex.Message });
        }
    }

    // POST /api/payroll/{id}/post 
    [HttpPost("{id}/post")]
    public async Task<IActionResult> Post(int id)
    {
        var run = await _db.PayrollRuns
            .Include(p => p.Items).ThenInclude(i => i.Employee)
            .FirstOrDefaultAsync(p => p.Id == id);
        if (run == null) return NotFound();
        if (run.Status == PayrollStatus.Posted)
            return BadRequest(new { message = _t.Get("HR.PayrollAlreadyPosted") });

        var mapDict = await _core.GetSafeSystemMappingsAsync();

        var wagesAccId   = run.WagesExpenseAccountId ?? await _core.GetRequiredMappedAccountAsync(MappingKeys.SalaryExpense, mapDict);
        var accrualAccId = run.AccruedSalariesAccountId ?? await _core.GetRequiredMappedAccountAsync(MappingKeys.SalariesPayable, mapDict);
        var dedAccId     = run.DeductionRevenueAccountId ?? await _core.GetRequiredMappedAccountAsync(MappingKeys.EmployeeDeductions, mapDict);
        var advAccId     = run.AdvancesAccountId ?? await _core.GetRequiredMappedAccountAsync(MappingKeys.EmployeeAdvances, mapDict);
        var overtimeAccId = await _core.GetRequiredMappedAccountAsync(MappingKeys.OvertimeExpense, mapDict);
        
        var transAccId   = run.TotalTransportation > 0 ? await _core.GetRequiredMappedAccountAsync(MappingKeys.TransportationAllowanceExpense, mapDict) : 0;
        var commAccId    = run.TotalCommunication > 0 ? await _core.GetRequiredMappedAccountAsync(MappingKeys.CommunicationAllowanceExpense, mapDict) : 0;
        var bonusAccId   = (run.TotalBonuses > 0 || run.Items.Any(i => i.BonusAmount > 0)) ? await _core.GetRequiredMappedAccountAsync(MappingKeys.EmployeeBonuses, mapDict) : 0;
        var fixAllAccId  = run.TotalFixedAllowances > 0 ? await _core.GetRequiredMappedAccountAsync(MappingKeys.FixedAllowanceExpense, mapDict) : 0;
        var commissionAccId = run.Items.Any(i => i.CommissionAmount > 0) ? await _core.GetRequiredMappedAccountAsync(MappingKeys.SalesCommissionExpense, mapDict) : 0;

        JournalEntry? je = null;

        if (true) // Always proceed with strict mappings
        {
            var jeNo = await _seq.NextAsync("JE");

            var totalGross = run.TotalBasicSalary + run.TotalBonuses;

            int lastDay = DateTime.DaysInMonth(run.PeriodYear, run.PeriodMonth);
            var entryDate = (run.PeriodType != PayrollRunType.Monthly && run.ToDate.HasValue)
                ? run.ToDate.Value.Date.AddHours(23).AddMinutes(59).AddSeconds(59)
                : new DateTime(run.PeriodYear, run.PeriodMonth, lastDay, 23, 59, 59);

            je = new JournalEntry
            {
                EntryNumber     = jeNo,
                EntryDate       = entryDate,
                Type            = JournalEntryType.Payroll,
                Status          = JournalEntryStatus.Posted,
                Description     = _t.Get("HR.PayrollRunDescription", run.PeriodMonth, run.PeriodYear),
                Reference       = run.PayrollNumber,
                CreatedByUserId = UserId,
                CreatedAt       = TimeHelper.GetEgyptTime(),
                Lines           = new List<JournalLine>()
            };

            var itemsByBranchAndCostCenter = run.Items.GroupBy(i => new { 
                BranchId = i.Employee?.BranchId, 
                CostCenter = i.Employee?.BranchId == 5 ? OrderSource.Website : (i.Employee?.CostCenter ?? OrderSource.General) 
            });

            foreach (var group in itemsByBranchAndCostCenter)
            {
                var branchId = group.Key.BranchId;
                var cc = group.Key.CostCenter;
                var ccBasic = group.Sum(i => i.BasicSalary); // Gross basic salary (not net of absence)
                var ccOvertime = group.Sum(i => i.OvertimeAmount);
                var ccTrans = group.Sum(i => i.TransportationAllowance);
                var ccComm  = group.Sum(i => i.CommunicationAllowance);
                var ccFix   = group.Sum(i => i.FixedAllowance);
                var ccBonus = group.Sum(i => i.BonusAmount);
                var ccCommission = group.Sum(i => i.CommissionAmount);
                var ccDed   = group.Sum(i => i.DeductionAmount) + group.Sum(i => i.AbsenceDeduction); // All deductions & absences go here

                if (ccBasic > 0)
                {
                    je.Lines.Add(new JournalLine { AccountId = wagesAccId, Debit = ccBasic, Description = _t.Get("HR.BasicSalaryDesc", cc, run.PeriodMonth, run.PeriodYear), CostCenter = cc, BranchId = branchId });
                }
                else if (ccBasic < 0)
                {
                    je.Lines.Add(new JournalLine { AccountId = wagesAccId, Credit = Math.Abs(ccBasic), Description = _t.Get("HR.BasicSalaryDesc", cc, run.PeriodMonth, run.PeriodYear), CostCenter = cc, BranchId = branchId });
                }

                if (ccOvertime > 0)
                {
                    je.Lines.Add(new JournalLine { AccountId = overtimeAccId, Debit = ccOvertime, Description = _t.Get("HR.OvertimeDesc", cc, run.PeriodMonth, run.PeriodYear), CostCenter = cc, BranchId = branchId });
                }
                
                if (ccTrans > 0)
                {
                    je.Lines.Add(new JournalLine { AccountId = transAccId, Debit = ccTrans, Description = _t.Get("HR.TransAllowanceDesc", cc, run.PeriodMonth, run.PeriodYear), CostCenter = cc, BranchId = branchId });
                }
                if (ccComm > 0)
                {
                    je.Lines.Add(new JournalLine { AccountId = commAccId, Debit = ccComm, Description = _t.Get("HR.CommAllowanceDesc", cc, run.PeriodMonth, run.PeriodYear), CostCenter = cc, BranchId = branchId });
                }
                if (ccFix > 0)
                {
                    je.Lines.Add(new JournalLine { AccountId = fixAllAccId, Debit = ccFix, Description = _t.Get("HR.FixedAllowanceDesc", cc, run.PeriodMonth, run.PeriodYear), CostCenter = cc, BranchId = branchId });
                }
                if (ccBonus > 0)
                {
                    je.Lines.Add(new JournalLine { AccountId = bonusAccId, Debit = ccBonus, Description = _t.Get("HR.BonusDesc", cc, run.PeriodMonth, run.PeriodYear), CostCenter = cc, BranchId = branchId });
                }
                if (ccCommission > 0)
                {
                    je.Lines.Add(new JournalLine { AccountId = commissionAccId, Debit = ccCommission, Description = _t.Get("HR.CommissionDesc", cc, run.PeriodMonth, run.PeriodYear), CostCenter = cc, BranchId = branchId });
                }
                if (ccDed > 0)
                {
                    je.Lines.Add(new JournalLine { AccountId = dedAccId, Credit = ccDed, Description = _t.Get("HR.DeductionDesc", cc, run.PeriodMonth, run.PeriodYear), CostCenter = cc, BranchId = branchId });
                }
            }

            foreach (var item in run.Items)
            {
                var employeeCC = item.Employee?.BranchId == 5 ? OrderSource.Website : (item.Employee?.CostCenter ?? OrderSource.General);
                var employeeBranchId = item.Employee?.BranchId;

                // Accrued Salaries gets the net amount due (ØµØ§ÙÙŠ Ø§Ù„Ù…Ø³ØªØ­Ù‚)
                if (item.NetPayable > 0)
                {
                    je.Lines.Add(new JournalLine
                    {
                        AccountId   = accrualAccId,
                        Debit       = 0,
                        Credit      = item.NetPayable,
                        Description = _t.Get("HR.NetPayableDesc", item.Employee?.Name ?? "", run.PeriodMonth, run.PeriodYear),
                        EmployeeId  = item.EmployeeId,
                        CostCenter  = employeeCC,
                        BranchId    = employeeBranchId
                    });
                }
                else if (item.NetPayable < 0)
                {
                    je.Lines.Add(new JournalLine
                    {
                        AccountId   = accrualAccId,
                        Debit       = Math.Abs(item.NetPayable),
                        Credit      = 0,
                        Description = _t.Get("HR.NetPayableDesc", item.Employee?.Name ?? "", run.PeriodMonth, run.PeriodYear),
                        EmployeeId  = item.EmployeeId,
                        CostCenter  = employeeCC,
                        BranchId    = employeeBranchId
                    });
                }

                // Employee Advances is credited directly for advance repayments (Ø³Ù„Ù Ù…ÙˆØ¸ÙÙŠÙ†)
                if (item.AdvanceDeducted > 0)
                {
                    je.Lines.Add(new JournalLine
                    {
                        AccountId   = advAccId,
                        Debit       = 0,
                        Credit      = item.AdvanceDeducted,
                        Description = _t.Get("HR.AdvanceSettlementDesc", item.Employee?.Name ?? "", run.PeriodMonth, run.PeriodYear),
                        EmployeeId  = item.EmployeeId,
                        CostCenter  = employeeCC,
                        BranchId    = employeeBranchId
                    });
                }
            }

            _db.JournalEntries.Add(je);

            foreach (var item in run.Items.Where(i => i.AdvanceDeducted > 0))
            {
                var pendingAdvances = await _db.EmployeeAdvances
                    .Where(a => a.EmployeeId == item.EmployeeId && a.Status != AdvanceStatus.FullyDeducted)
                    .OrderBy(a => a.AdvanceDate)
                    .ToListAsync();

                var remaining = item.AdvanceDeducted;
                foreach (var adv in pendingAdvances)
                {
                    if (remaining <= 0) break;
                    var canDeduct = Math.Min(adv.RemainingAmount, remaining);
                    adv.DeductedAmount += canDeduct;
                    adv.Status = adv.DeductedAmount >= adv.Amount
                        ? AdvanceStatus.FullyDeducted
                        : AdvanceStatus.PartiallyDeducted;
                    remaining -= canDeduct;
                    adv.UpdatedAt = TimeHelper.GetEgyptTime();
                }
            }

            var empIds = run.Items.Select(i => i.EmployeeId).ToList();
            
            var pendingBonuses = await _db.EmployeeBonuses
                .Where(b => empIds.Contains(b.EmployeeId) && b.PayrollRunId == null && b.CashAccountId == null)
                .ToListAsync();
            foreach (var b in pendingBonuses) b.PayrollRunId = run.Id;

            var pendingDeductions = await _db.EmployeeDeductions
                .Where(d => empIds.Contains(d.EmployeeId) && d.PayrollRunId == null && d.CashAccountId == null)
                .ToListAsync();
            foreach (var d in pendingDeductions) d.PayrollRunId = run.Id;
        }

        run.Status    = PayrollStatus.Posted;
        run.UpdatedAt = TimeHelper.GetEgyptTime();

        await _db.SaveChangesAsync();
        if (je != null) { run.JournalEntryId = je.Id; await _db.SaveChangesAsync(); }
        try { await _audit.LogAsync("PostPayrollRun", "PayrollRun", run.Id.ToString(), $"Posted payroll run {run.PayrollNumber}", User.FindFirstValue(ClaimTypes.NameIdentifier), User.FindFirstValue(ClaimTypes.Name)); } catch { }

        return Ok(new { id = run.Id, payrollNumber = run.PayrollNumber, journalEntryId = je?.Id });
    }

    [HttpPost("{id}/pay")]
    public async Task<IActionResult> Pay(int id, [FromBody] PayPayrollDto dto)
    {
        var run = await _db.PayrollRuns
            .Include(p => p.Items).ThenInclude(i => i.Employee)
            .FirstOrDefaultAsync(p => p.Id == id);

        if (run == null) return NotFound();
        if (run.Status != PayrollStatus.Posted)
            return BadRequest(new { message = _t.Get("HR.PayrollMustBePostedToPay") });

        var mapDict = await _core.GetSafeSystemMappingsAsync();
        var accrualAccId = run.AccruedSalariesAccountId ?? await _core.GetRequiredMappedAccountAsync(MappingKeys.SalariesPayable, mapDict);
        var cashAcc = await _db.Accounts.FindAsync(dto.CashAccountId);
        
        if (cashAcc == null) return BadRequest(new { message = _t.Get("Accounting.PaymentVoucher.AccountNotFound") });

        // Filter items that have remaining amount to pay
        var itemsToPay = run.Items.Where(i => (i.NetPayable - i.PaidAmount) > 0).ToList();
        if (!itemsToPay.Any())
        {
            return BadRequest(new { message = "ØªÙ… ØµØ±Ù ÙƒØ§ÙØ© Ø§Ù„Ø±ÙˆØ§ØªØ¨ ÙÙŠ Ù‡Ø°Ø§ Ø§Ù„Ù…Ø³ÙŠØ± Ø¨Ø§Ù„ÙØ¹Ù„." });
        }

        var jeNo = await _seq.NextAsync("JE");
        var now = TimeHelper.GetEgyptTime();
        var payJe = new JournalEntry
        {
            EntryNumber     = jeNo,
            EntryDate       = dto.PaymentDate.Date.Add(now.TimeOfDay),
            Type            = JournalEntryType.PaymentVoucher,
            Status          = JournalEntryStatus.Posted,
            Description     = _t.Get("HR.PayrollPaymentDescription", run.PayrollNumber, run.PeriodMonth, run.PeriodYear),
            Reference       = $"{run.PayrollNumber}-PAY-{jeNo}",
            CreatedByUserId = UserId,
            CreatedAt       = now,
            Lines           = new List<JournalLine>()
        };

        decimal payTotal = 0;

        // 1. Debit Accrued Salaries (Clear Liability) - Distributed by Employee for remaining amounts
        foreach (var item in itemsToPay)
        {
            var remaining = item.NetPayable - item.PaidAmount;
            payTotal += remaining;

            payJe.Lines.Add(new JournalLine
            {
                AccountId = accrualAccId,
                Debit     = remaining,
                Credit    = 0,
                Description = _t.Get("HR.PayrollPaymentLineDescription", item.Employee?.Name ?? "", run.PayrollNumber),
                EmployeeId  = item.EmployeeId,
                CostCenter  = item.Employee?.CostCenter ?? OrderSource.General,
                BranchId    = item.Employee?.BranchId
            });
        }

        // 2. Credit Cash/Bank (Release Money)
        payJe.Lines.Add(new JournalLine
        {
            AccountId = cashAcc.Id,
            Debit     = 0,
            Credit    = payTotal,
            Description = _t.Get("HR.PayrollPaymentFrom", cashAcc.NameAr)
        });

        _db.JournalEntries.Add(payJe);
        await _db.SaveChangesAsync();

        // Mark items as paid
        foreach (var item in itemsToPay)
        {
            item.PaidAmount = item.NetPayable;
            item.IsPaid = true;
            item.PaidAt = now;
            item.PaymentJournalEntryId = payJe.Id;
        }

        run.Status = PayrollStatus.Paid;
        run.PaymentJournalEntryId = payJe.Id;
        run.UpdatedAt = now;
        await _db.SaveChangesAsync();
        try { await _audit.LogAsync("PayPayrollRun", "PayrollRun", run.Id.ToString(), $"Paid payroll run {run.PayrollNumber}", User.FindFirstValue(ClaimTypes.NameIdentifier), User.FindFirstValue(ClaimTypes.Name)); } catch { }

        return Ok(new { id = run.Id, status = (int)run.Status, paymentJournalEntryId = payJe.Id });
    }

    // POST /api/payroll/{id}/pay-partial
    [HttpPost("{id}/pay-partial")]
    public async Task<IActionResult> PayPartial(int id, [FromBody] PayPartialPayrollDto dto)
    {
        if (dto.Items == null || !dto.Items.Any())
            return BadRequest(new { message = "ÙŠØ¬Ø¨ Ø§Ø®ØªÙŠØ§Ø± Ù…ÙˆØ¸Ù ÙˆØ§Ø­Ø¯ Ø¹Ù„Ù‰ Ø§Ù„Ø£Ù‚Ù„ Ù„Ù„ØµØ±Ù." });

        var run = await _db.PayrollRuns
            .Include(p => p.Items).ThenInclude(i => i.Employee)
            .FirstOrDefaultAsync(p => p.Id == id);

        if (run == null) return NotFound();
        if (run.Status != PayrollStatus.Posted)
            return BadRequest(new { message = _t.Get("HR.PayrollMustBePostedToPay") });

        // Retrieve items to pay by finding their matching IDs in dto.Items
        var inputItemIds = dto.Items.Select(x => x.ItemId).ToList();
        var itemsToPay = run.Items
            .Where(i => inputItemIds.Contains(i.Id) && !i.IsPaid && i.NetPayable > 0)
            .ToList();

        if (!itemsToPay.Any())
            return BadRequest(new { message = "Ù„Ø§ ØªÙˆØ¬Ø¯ Ø¨Ù†ÙˆØ¯ ØµØ§Ù„Ø­Ø© Ù„Ù„ØµØ±Ù. Ø±Ø¨Ù…Ø§ ØªÙ… ØµØ±Ù Ù‡Ø°Ù‡ Ø§Ù„Ø¨Ù†ÙˆØ¯ Ù…Ø³Ø¨Ù‚Ø§Ù‹." });

        // Create a dictionary for quick lookup of amount to pay
        var amountMap = dto.Items.ToDictionary(x => x.ItemId, x => x.AmountToPay);

        // Validate that amounts to pay are positive and don't exceed the remaining payable
        foreach (var item in itemsToPay)
        {
            if (!amountMap.TryGetValue(item.Id, out var amountToPay) || amountToPay <= 0)
            {
                return BadRequest(new { message = $"ÙŠØ¬Ø¨ ØªØ­Ø¯ÙŠØ¯ Ù…Ø¨Ù„Øº ØµØ±Ù ØµØ§Ù„Ø­ Ø£ÙƒØ¨Ø± Ù…Ù† Ø§Ù„ØµÙØ± Ù„Ù„Ù…ÙˆØ¸Ù {item.Employee?.Name}." });
            }

            var remaining = item.NetPayable - item.PaidAmount;
            if (amountToPay > remaining)
            {
                return BadRequest(new { message = $"Ø§Ù„Ù…Ø¨Ù„Øº Ø§Ù„Ù…Ø­Ø¯Ø¯ Ù„Ù„ØµØ±Ù ({amountToPay}) ÙŠØªØ¬Ø§ÙˆØ² Ø§Ù„Ù…ØªØ¨Ù‚ÙŠ Ù„Ù„Ù…ÙˆØ¸Ù {item.Employee?.Name} ÙˆÙ‡Ùˆ ({remaining})." });
            }
        }

        var mapDict  = await _core.GetSafeSystemMappingsAsync();
        var accrualAccId = run.AccruedSalariesAccountId ?? await _core.GetRequiredMappedAccountAsync(MappingKeys.SalariesPayable, mapDict);
        var cashAcc  = await _db.Accounts.FindAsync(dto.CashAccountId);
        if (cashAcc == null) return BadRequest(new { message = _t.Get("Accounting.PaymentVoucher.AccountNotFound") });

        decimal partialTotal = 0;
        var jeNo = await _seq.NextAsync("JE");
        var now  = TimeHelper.GetEgyptTime();

        var payJe = new JournalEntry
        {
            EntryNumber     = jeNo,
            EntryDate       = dto.PaymentDate.Date.Add(now.TimeOfDay),
            Type            = JournalEntryType.PaymentVoucher,
            Status          = JournalEntryStatus.Posted,
            Description     = _t.Get("HR.PayrollPaymentDescription", run.PayrollNumber, run.PeriodMonth, run.PeriodYear)
                              + $" ({(dto.Notes?.Trim() ?? (itemsToPay.Count == 1 ? itemsToPay[0].Employee?.Name ?? "" : $"{itemsToPay.Count} Ù…ÙˆØ¸ÙÙŠÙ†"))})",
            Reference       = $"{run.PayrollNumber}-PAY-{jeNo}",
            CreatedByUserId = UserId,
            CreatedAt       = now,
            Lines           = new List<JournalLine>()
        };

        // 1. Ù…Ø¯ÙŠÙ†: Ø±ÙˆØ§ØªØ¨ Ù…Ø³ØªØ­Ù‚Ø© (ØªØµÙÙŠØ© Ø§Ù„Ø§Ù„ØªØ²Ø§Ù…) â€” Ù„ÙƒÙ„ Ù…ÙˆØ¸Ù Ù…Ù†ÙØ±Ø¯Ø§Ù‹ Ø¨Ø§Ù„Ù…Ø¨Ù„Øº Ø§Ù„Ù…ØµØ±ÙˆÙ Ù„Ù‡
        foreach (var item in itemsToPay)
        {
            var amountToPay = amountMap[item.Id];
            partialTotal += amountToPay;
            var employeeCC = item.Employee?.CostCenter ?? OrderSource.General;
            payJe.Lines.Add(new JournalLine
            {
                AccountId   = accrualAccId,
                Debit       = amountToPay,
                Credit      = 0,
                Description = _t.Get("HR.PayrollPaymentLineDescription", item.Employee?.Name ?? "", run.PayrollNumber),
                EmployeeId  = item.EmployeeId,
                CostCenter  = employeeCC,
                BranchId    = item.Employee?.BranchId
            });
        }

        // 2. Ø¯Ø§Ø¦Ù†: Ø§Ù„Ø®Ø²ÙŠÙ†Ø©/Ø§Ù„Ø¨Ù†Ùƒ â€” Ø¥Ø¬Ù…Ø§Ù„ÙŠ Ø§Ù„ØµØ±Ù Ø§Ù„Ø¬Ø²Ø¦ÙŠ
        payJe.Lines.Add(new JournalLine
        {
            AccountId   = cashAcc.Id,
            Debit       = 0,
            Credit      = partialTotal,
            Description = _t.Get("HR.PayrollPaymentFrom", cashAcc.NameAr)
        });

        _db.JournalEntries.Add(payJe);
        await _db.SaveChangesAsync();

        // Ø¹Ù„Ù‘Ù… Ø§Ù„Ø¨Ù†ÙˆØ¯ Ø§Ù„Ù…Ø¯ÙÙˆØ¹Ø© ÙˆØªØ­Ø¯ÙŠØ« Ø§Ù„Ù‚ÙŠÙ…Ø© Ø§Ù„Ù…ØµØ±ÙˆÙØ©
        foreach (var item in itemsToPay)
        {
            var amountToPay = amountMap[item.Id];
            item.PaidAmount += amountToPay;
            if (item.PaidAmount >= item.NetPayable)
            {
                item.IsPaid = true;
                item.PaidAt = now;
            }
            item.PaymentJournalEntryId = payJe.Id;
        }

        // Ø¥Ø°Ø§ ÙƒÙ„ Ø§Ù„Ø¨Ù†ÙˆØ¯ ØªÙ… ØµØ±ÙÙ‡Ø§ â†’ Ø§Ù„Ù…Ø³ÙŠØ± ÙŠÙ†ØªÙ‚Ù„ Ù„Ù€ Paid
        bool allPaid = run.Items.All(i => i.IsPaid || i.NetPayable <= 0);
        if (allPaid)
        {
            run.Status                = PayrollStatus.Paid;
            run.PaymentJournalEntryId = payJe.Id;
        }

        run.UpdatedAt = now;
        await _db.SaveChangesAsync();
        try { await _audit.LogAsync("PayPartialPayrollRun", "PayrollRun", run.Id.ToString(), $"Partially paid payroll run {run.PayrollNumber}", User.FindFirstValue(ClaimTypes.NameIdentifier), User.FindFirstValue(ClaimTypes.Name)); } catch { }

        return Ok(new
        {
            id                     = run.Id,
            status                 = (int)run.Status,
            allPaid,
            paidCount              = itemsToPay.Count,
            partialTotal,
            paymentJournalEntryId  = payJe.Id
        });
    }

    [HttpDelete("{id}")]
    public async Task<IActionResult> Delete(int id)
    {
        var run = await _db.PayrollRuns.Include(p => p.Items).FirstOrDefaultAsync(p => p.Id == id);
        if (run == null) return NotFound();

        bool isAdmin = User.IsInRole("Admin") || User.IsInRole("SuperAdmin");
        
        if (run.Status == PayrollStatus.Posted && !isAdmin)
            return BadRequest(new { message = _t.Get("HR.PayrollCannotDelete") });

        if (run.Status == PayrollStatus.Posted)
        {
            if (run.JournalEntryId.HasValue)
            {
                var je = await _db.JournalEntries.Include(j => j.Lines).FirstOrDefaultAsync(j => j.Id == run.JournalEntryId.Value);
                if (je != null)
                {
                    var childReversals = await _db.JournalEntries
                        .Include(j => j.Lines)
                        .Where(j => j.ReversalOfId == je.Id)
                        .ToListAsync();
                    if (childReversals.Any())
                    {
                        foreach (var child in childReversals)
                        {
                            _db.JournalLines.RemoveRange(child.Lines);
                        }
                        _db.JournalEntries.RemoveRange(childReversals);
                    }
                    _db.JournalLines.RemoveRange(je.Lines);
                    _db.JournalEntries.Remove(je);
                }
            }

            foreach (var item in run.Items.Where(i => i.AdvanceDeducted > 0))
            {
                var advances = await _db.EmployeeAdvances
                    .Where(a => a.EmployeeId == item.EmployeeId && a.DeductedAmount > 0)
                    .OrderByDescending(a => a.AdvanceDate) // Ø¹ÙƒØ³ Ø§Ù„Ø­Ø±ÙƒØ§Øª Ù…Ù† Ø§Ù„Ø£Ø­Ø¯Ø« Ù„Ù„Ø£Ù‚Ø¯Ù…
                    .ToListAsync();

                var toRestore = item.AdvanceDeducted;
                foreach (var adv in advances)
                {
                    if (toRestore <= 0) break;
                    var restored = Math.Min(adv.DeductedAmount, toRestore);
                    adv.DeductedAmount -= restored;
                    
                    if (adv.DeductedAmount <= 0) adv.Status = AdvanceStatus.Pending;
                    else if (adv.DeductedAmount < adv.Amount) adv.Status = AdvanceStatus.PartiallyDeducted;
                    else adv.Status = AdvanceStatus.FullyDeducted;

                    toRestore -= restored;
                    adv.UpdatedAt = TimeHelper.GetEgyptTime();
                }
            }

            var bonuses = await _db.EmployeeBonuses.Where(b => b.PayrollRunId == run.Id).ToListAsync();
            foreach (var b in bonuses) b.PayrollRunId = null;

            var deductions = await _db.EmployeeDeductions.Where(d => d.PayrollRunId == run.Id).ToListAsync();
            foreach (var d in deductions) d.PayrollRunId = null;
        }

        var payrollNumber = run.PayrollNumber;
        _db.PayrollRuns.Remove(run);
        await _db.SaveChangesAsync();
        try { await _audit.LogAsync("DeletePayrollRun", "PayrollRun", id.ToString(), $"Deleted payroll run {payrollNumber}", User.FindFirstValue(ClaimTypes.NameIdentifier), User.FindFirstValue(ClaimTypes.Name)); } catch { }
        return NoContent();
    }

    public class SendEmailsDto
    {
        public List<int>? EmployeeIds { get; set; }
        public string? StoreUrl { get; set; }
    }

    [HttpPost("{id}/send-emails")]
    public async Task<IActionResult> SendEmails(int id, [FromBody] SendEmailsDto? dto = null)
    {
        var exists = await _db.PayrollRuns.AnyAsync(p => p.Id == id);
        if (!exists) return NotFound();

        var requestBaseUrl = dto?.StoreUrl;
        if (string.IsNullOrEmpty(requestBaseUrl))
        {
            requestBaseUrl = $"{Request.Scheme}://{Request.Host}";
        }

        Hangfire.BackgroundJob.Enqueue<IEmailService>(e => e.SendBulkPayrollEmailsAsync(id, requestBaseUrl, dto != null ? dto.EmployeeIds : null));

        return Ok(new { message = "Bulk emails enqueued successfully." });
    }

    [AllowAnonymous]
    [HttpGet("public/payslip")]
    public async Task<IActionResult> GetPublicPayslip([FromQuery] int id, [FromQuery] string hash)
    {
        if (string.IsNullOrEmpty(hash))
            return BadRequest(new { message = "Hash is required." });

        var expectedHash = GeneratePayslipHash(id);
        var clientHash = hash.ToLower();
        if (clientHash.Length > 10) clientHash = clientHash.Substring(0, 10);
        if (expectedHash != clientHash)
            return Unauthorized(new { message = "Invalid hash signature." });

        var item = await _db.PayrollItems
            .Include(i => i.Employee).ThenInclude(e => e.Department)
            .Include(i => i.PayrollRun)
            .FirstOrDefaultAsync(i => i.Id == id);

        if (item == null)
            return NotFound(new { message = "Payslip item not found." });

        var totalAllowances = item.TransportationAllowance + item.CommunicationAllowance + item.FixedAllowance;
        var gross = item.BasicSalary + totalAllowances + item.OvertimeAmount + item.BonusAmount + item.CommissionAmount;
        var deductions = item.AbsenceDeduction + item.DeductionAmount + item.AdvanceDeducted;

        var slipInfo = new
        {
            employeeName = item.Employee.Name,
            employeeNumber = item.Employee.EmployeeNumber,
            jobTitle = item.Employee.JobTitle ?? "",
            departmentName = item.Employee.Department?.Name ?? "",
            basicSalary = item.BasicSalary,
            transportationAllowance = item.TransportationAllowance,
            communicationAllowance = item.CommunicationAllowance,
            fixedAllowance = item.FixedAllowance,
            overtimeAmount = item.OvertimeAmount,
            overtimeHours = item.OvertimeHours,
            bonusAmount = item.BonusAmount,
            commissionAmount = item.CommissionAmount,
            absenceDeduction = item.AbsenceDeduction,
            absenceDays = item.AbsenceDays,
            deductionAmount = item.DeductionAmount,
            advanceDeducted = item.AdvanceDeducted,
            gross = gross,
            deductions = deductions,
            netPayable = item.NetPayable,
            periodMonth = item.PayrollRun.PeriodMonth,
            periodYear = item.PayrollRun.PeriodYear
        };

        return Ok(slipInfo);
    }

    private static string GeneratePayslipHash(int payrollItemId)
    {
        using var hmac = new System.Security.Cryptography.HMACSHA256(System.Text.Encoding.UTF8.GetBytes("SportiveSecretPayslipSaltKey2026"));
        var hashBytes = hmac.ComputeHash(System.Text.Encoding.UTF8.GetBytes($"payslip-{payrollItemId}"));
        return Convert.ToHexString(hashBytes).ToLower().Substring(0, 10);
    }

    private static PayrollRunDto ToDto(PayrollRun run) => new(
        run.Id, run.PayrollNumber, run.PeriodYear, run.PeriodMonth,
        run.TotalBasicSalary, run.TotalTransportation, run.TotalCommunication, run.TotalBonuses,
        run.TotalFixedAllowances,
        run.TotalOvertimeAmount,
        run.TotalDeductions,
        run.TotalAdvancesDeducted, run.TotalNetPayable, (int)run.Status, run.Notes,
        run.JournalEntryId, run.PaymentJournalEntryId, run.CreatedAt,
        run.Items.Select(i => new PayrollItemDto(
            i.Id, i.EmployeeId, i.Employee?.Name ?? "Ù…ÙˆØ¸Ù Ù…Ø­Ø°ÙˆÙ", i.Employee?.EmployeeNumber ?? "",
            i.Employee?.JobTitle, i.Employee?.Department?.Name,
            i.BasicSalary, i.TransportationAllowance, i.CommunicationAllowance, i.BonusAmount,
            i.FixedAllowance,
            i.DeductionAmount, i.AdvanceDeducted, i.AbsenceDays, i.AbsenceDeduction, i.OvertimeHours, i.OvertimeAmount, i.CommissionAmount, i.NetPayable, i.Notes,
            i.IsPaid, i.PaidAt, i.PaymentJournalEntryId,
            GeneratePayslipHash(i.Id), i.PaidAmount
        )).ToList(),
        run.Items.Count(i => i.IsPaid),
        run.Items.Sum(i => i.PaidAmount),
        run.PeriodType, run.FromDate, run.ToDate
    );
}

