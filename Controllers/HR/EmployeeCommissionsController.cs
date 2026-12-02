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
using Sportive.API.Interfaces;

namespace Sportive.API.Controllers;

[ApiController]
[Route("api/commissions")]
public class EmployeeCommissionsController : ControllerBase
{
    private readonly AppDbContext _db;
    private readonly ITranslator _t;
    private readonly IAuditService _audit;
    public EmployeeCommissionsController(AppDbContext db, ITranslator t, IAuditService audit) { _db = db; _t = t; _audit = audit; }

    [HttpGet("{employeeId}")]
    [RequirePermission(ModuleKeys.HrCommissions)]
    public async Task<ActionResult<CommissionSettingDto>> GetCommissionSetting(int employeeId)
    {
        var setting = await _db.EmployeeCommissionSettings
            .Include(s => s.Tiers)
            .FirstOrDefaultAsync(s => s.EmployeeId == employeeId);

        if (setting == null)
        {
            return Ok(new CommissionSettingDto(0, employeeId, CommissionType.PercentageOfSales, CommissionBasis.NetSales, 0, 0, new List<CommissionTierDto>()));
        }

        return Ok(new CommissionSettingDto(
            setting.Id,
            setting.EmployeeId,
            setting.Type,
            setting.Basis,
            setting.DefaultRate,
            setting.TargetAmount,
            setting.Tiers.Select(t => new CommissionTierDto(t.Id, t.MinAmount, t.MaxAmount, t.Rate)).ToList()
        ));
    }

    [HttpPut("{employeeId}")]
    [RequirePermission(ModuleKeys.HrCommissions)]
    public async Task<IActionResult> UpdateCommissionSetting(int employeeId, UpdateCommissionSettingDto dto)
    {
        var setting = await _db.EmployeeCommissionSettings
            .Include(s => s.Tiers)
            .FirstOrDefaultAsync(s => s.EmployeeId == employeeId);

        if (setting == null)
        {
            setting = new EmployeeCommissionSetting { EmployeeId = employeeId, CreatedAt = TimeHelper.GetEgyptTime() };
            _db.EmployeeCommissionSettings.Add(setting);
        }

        setting.Type = dto.Type;
        setting.Basis = dto.Basis;
        setting.DefaultRate = dto.DefaultRate;
        setting.TargetAmount = dto.TargetAmount;
        setting.CommissionSchemeId = dto.CommissionSchemeId;

        // Update Tiers
        _db.CommissionTiers.RemoveRange(setting.Tiers);
        setting.Tiers = dto.Tiers.Select(t => new CommissionTier
        {
            MinAmount = t.MinAmount,
            MaxAmount = t.MaxAmount,
            Rate = t.Rate,
            CreatedAt = TimeHelper.GetEgyptTime()
        }).ToList();

        await _db.SaveChangesAsync();
        try { await _audit.LogAsync("UpdateCommissionSetting", "EmployeeCommissionSetting", employeeId.ToString(), $"Updated commission setting for employee ID {employeeId}", User.FindFirstValue(ClaimTypes.NameIdentifier), User.FindFirstValue(ClaimTypes.Name)); } catch { }
        return NoContent();
    }

    [HttpGet("summary")]
    [RequirePermission(ModuleKeys.HrCommissions + "," + ModuleKeys.HrPayroll)]
    public async Task<ActionResult<IEnumerable<EmployeeCommissionSummaryDto>>> GetCommissionsSummary([FromQuery] int? year = null, [FromQuery] int? month = null)
    {
        var egyptTime = TimeHelper.GetEgyptTime();
        var startOfMonth = year.HasValue && month.HasValue
            ? new DateTime(year.Value, month.Value, 1)
            : new DateTime(egyptTime.Year, egyptTime.Month, 1);
        var endOfMonth = startOfMonth.AddMonths(1);
        
        var commContext = await CommissionCalculator.LoadPeriodContextAsync(_db, startOfMonth, endOfMonth);

        var employees = await _db.Employees
            .AsNoTracking()
            .Include(e => e.Department)
            .Include(e => e.CommissionSetting)
            .ThenInclude(s => s != null ? s.Tiers : null)
            .ToListAsync();

        var result = new List<EmployeeCommissionSummaryDto>();

        foreach (var e in employees)
        {
            if (commContext.HasGroupShare(e.Id) || e.CommissionSetting != null)
            {
                var calc = commContext.CalculateForEmployee(e);

                result.Add(new EmployeeCommissionSummaryDto(
                    e.Id,
                    e.Name,
                    e.JobTitle,
                    calc.IsGroup ? null : e.CommissionSetting?.CommissionSchemeId,
                    calc.Type,
                    calc.Basis,
                    calc.DefaultRate,
                    calc.TargetAmount,
                    calc.RelevantSales,
                    calc.EarnedCommission,
                    e.DepartmentId,
                    e.Department?.Name,
                    calc.IsGroup,
                    calc.GroupName
                ));
            }
            else
            {
                result.Add(new EmployeeCommissionSummaryDto(
                    e.Id,
                    e.Name,
                    e.JobTitle,
                    null,
                    CommissionType.PercentageOfSales,
                    CommissionBasis.NetSales,
                    0,
                    0,
                    0,
                    0,
                    e.DepartmentId,
                    e.Department?.Name
                ));
            }
        }

        return Ok(result);
    }

    [HttpGet("audit")]
    [RequirePermission(ModuleKeys.HrCommissions + "," + ModuleKeys.HrPayroll)]
    public async Task<ActionResult<CommissionAuditReportDto>> GetCommissionAudit(
        [FromQuery] int employeeId = 0,
        [FromQuery] int? year = null,
        [FromQuery] int? month = null,
        [FromQuery] DateTime? fromDate = null,
        [FromQuery] DateTime? toDate = null,
        [FromQuery] int? payrollItemId = null,
        [FromQuery] bool liveRecalc = false)
    {
        await CommissionAuditBuilder.EnsureCommissionSnapshotSchemaAsync(_db);

        if (payrollItemId.HasValue)
        {
            var item = await _db.PayrollItems
                .AsNoTracking()
                .Include(i => i.PayrollRun)
                .FirstOrDefaultAsync(i => i.Id == payrollItemId.Value);

            if (item == null)
                return NotFound(new { message = "Payroll item not found." });

            if (employeeId <= 0)
                employeeId = item.EmployeeId;
            else if (employeeId != item.EmployeeId)
                return BadRequest(new { message = "EmployeeId does not match the specified PayrollItem." });

            var (pStart, pEndExclusive) = CommissionAuditBuilder.ResolvePayrollPeriodWindow(
                item.PayrollRun.PeriodYear,
                item.PayrollRun.PeriodMonth,
                item.PayrollRun.PeriodType,
                item.PayrollRun.FromDate,
                item.PayrollRun.ToDate);

            if (!liveRecalc)
            {
                var snapshot = CommissionAuditBuilder.TryDeserializeSnapshot(item.CommissionSnapshotJson);
                if (snapshot != null)
                {
                    decimal snapVariance = Math.Round(item.CommissionAmount - (snapshot.LiveEarnedCommission ?? snapshot.EarnedCommission), 2);
                    return Ok(snapshot with
                    {
                        IsSnapshot = true,
                        PayrollRunId = item.PayrollRunId,
                        PayrollNumber = item.PayrollRun.PayrollNumber,
                        PayrollStatus = (int)item.PayrollRun.Status,
                        PayrollItemId = item.Id,
                        RecordedPayrollCommission = item.CommissionAmount,
                        IsManualOverride = Math.Abs(snapVariance) > 0.009m,
                        LiveEarnedCommission = snapshot.LiveEarnedCommission ?? snapshot.EarnedCommission,
                        LiveVariance = snapVariance
                    });
                }
            }

            var liveForItem = await CommissionAuditBuilder.BuildAuditReportAsync(_db, employeeId, pStart, pEndExclusive);
            if (liveForItem == null)
                return NotFound(new { message = "Employee not found." });

            decimal liveVar = Math.Round(item.CommissionAmount - liveForItem.EarnedCommission, 2);
            return Ok(liveForItem with
            {
                IsSnapshot = false,
                PayrollRunId = item.PayrollRunId,
                PayrollNumber = item.PayrollRun.PayrollNumber,
                PayrollStatus = (int)item.PayrollRun.Status,
                PayrollItemId = item.Id,
                RecordedPayrollCommission = item.CommissionAmount,
                IsManualOverride = Math.Abs(liveVar) > 0.009m,
                LiveEarnedCommission = liveForItem.EarnedCommission,
                LiveVariance = liveVar
            });
        }

        if (employeeId <= 0)
            return BadRequest(new { message = "EmployeeId or PayrollItemId is required." });

        DateTime startOfPeriod;
        DateTime endOfPeriodExclusive;
        if (fromDate.HasValue || toDate.HasValue)
        {
            startOfPeriod = (fromDate ?? toDate)!.Value.Date;
            endOfPeriodExclusive = (toDate ?? fromDate)!.Value.Date.AddDays(1);
        }
        else
        {
            var egyptTime = TimeHelper.GetEgyptTime();
            startOfPeriod = year.HasValue && month.HasValue
                ? new DateTime(year.Value, month.Value, 1)
                : new DateTime(egyptTime.Year, egyptTime.Month, 1);
            endOfPeriodExclusive = startOfPeriod.AddMonths(1);
        }

        var report = await CommissionAuditBuilder.BuildAuditReportAsync(_db, employeeId, startOfPeriod, endOfPeriodExclusive);
        if (report == null)
            return NotFound(new { message = "Employee not found." });

        return Ok(report);
    }
}
