using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Sportive.API.Attributes;
using Sportive.API.Data;
using Sportive.API.DTOs;
using Sportive.API.Extensions;
using Sportive.API.Interfaces;
using Sportive.API.Models;
using Sportive.API.Services;
using Sportive.API.Utils;

namespace Sportive.API.Controllers
{
    [ApiController]
    [Route("api/[controller]")]
    [RequirePermission(ModuleKeys.Pos)]
    public class POSShiftClosuresController : ControllerBase
    {
        private readonly AppDbContext _db;
        private readonly IAuditService _audit;
        private readonly IInternalChatBotService _chatBot;
        private readonly ILogger<POSShiftClosuresController> _logger;
        private readonly IAccountingService? _accounting;

        public POSShiftClosuresController(
            AppDbContext db,
            IAuditService audit,
            IInternalChatBotService chatBot,
            ILogger<POSShiftClosuresController> logger,
            IAccountingService? accounting = null)
        {
            _db = db;
            _audit = audit;
            _chatBot = chatBot;
            _logger = logger;
            _accounting = accounting;
        }

        [HttpPost]
        public async Task<IActionResult> Create([FromBody] CreatePOSShiftClosureDto dto)
        {
            if (!ModelState.IsValid)
            {
                return BadRequest(ModelState);
            }

            if (dto.ActualCash < 0m || dto.StartingBalance < 0m)
            {
                return BadRequest(new { message = "الرصيد الافتتاحي والنقدية الفعلية لا يمكن أن تكون قيماً سالبة." });
            }

            if (string.IsNullOrWhiteSpace(dto.ClosureDate) || !DateTime.TryParse(dto.ClosureDate, out var parsedDate))
            {
                return BadRequest(new { message = "تاريخ إقفال الوردية غير صالح." });
            }

            if (dto.ClosingJournalEntry != null && dto.ClosingJournalEntry.Lines != null && dto.ClosingJournalEntry.Lines.Count > 0)
            {
                var preTotalDebit = dto.ClosingJournalEntry.Lines.Sum(l => l.Debit);
                var preTotalCredit = dto.ClosingJournalEntry.Lines.Sum(l => l.Credit);
                if (preTotalDebit <= 0m || Math.Abs(preTotalDebit - preTotalCredit) > 0.01m)
                {
                    return BadRequest(new { message = "قيد إقفال الوردية غير متوازن (المدين لا يساوي الدائن)." });
                }
            }

            try
            {
                int? resolvedBranchId = User.GetBranchId();
                bool canChangeBranch = await User.HasViewAllBranchesAsync(HttpContext);
                if (canChangeBranch && dto.BranchId.HasValue)
                {
                    resolvedBranchId = dto.BranchId.Value;
                }

                var normalizedDateStr = parsedDate.ToString("yyyy-MM-dd");
                var stationId = string.IsNullOrWhiteSpace(dto.StationId) ? "DEFAULT" : dto.StationId.Trim();

                // Idempotency guard 1: exact JournalEntryReference deduplication
                if (!string.IsNullOrWhiteSpace(dto.JournalEntryReference))
                {
                    var existingByRef = await _db.POSShiftClosures
                        .FirstOrDefaultAsync(c => c.JournalEntryReference == dto.JournalEntryReference);
                    if (existingByRef != null)
                    {
                        return Ok(existingByRef);
                    }
                }

                // Idempotency guard 2: rapid double-click protection (within 15 seconds)
                var egyptNow = TimeHelper.GetEgyptTime();
                var recentCutoff = egyptNow.AddSeconds(-15);
                var duplicateRecent = await _db.POSShiftClosures
                    .Where(c => c.CreatedAt >= recentCutoff
                             && c.ClosureDate == normalizedDateStr
                             && c.StationId == stationId
                             && c.BranchId == resolvedBranchId
                             && Math.Abs(c.ActualCash - dto.ActualCash) < 0.01m)
                    .OrderByDescending(c => c.Id)
                    .FirstOrDefaultAsync();
                if (duplicateRecent != null)
                {
                    return Ok(duplicateRecent);
                }

                CreateJournalEntryDto? sanitizedClosingJournal = null;
                if (dto.ClosingJournalEntry != null && dto.ClosingJournalEntry.Lines != null && dto.ClosingJournalEntry.Lines.Count > 0)
                {
                    var totalDebit = dto.ClosingJournalEntry.Lines.Sum(l => l.Debit);
                    var totalCredit = dto.ClosingJournalEntry.Lines.Sum(l => l.Credit);
                    if (totalDebit <= 0m || Math.Abs(totalDebit - totalCredit) > 0.01m)
                    {
                        return BadRequest(new { message = "قيد إقفال الوردية غير متوازن (المدين لا يساوي الدائن)." });
                    }

                    var resolvedRef = !string.IsNullOrWhiteSpace(dto.JournalEntryReference)
                        ? dto.JournalEntryReference.Trim()
                        : (!string.IsNullOrWhiteSpace(dto.ClosingJournalEntry.Reference)
                            ? dto.ClosingJournalEntry.Reference.Trim()
                            : $"SHIFT-CLOSE-{stationId}-{normalizedDateStr}-{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}");

                    dto.JournalEntryReference = resolvedRef;
                    sanitizedClosingJournal = dto.ClosingJournalEntry with
                    {
                        Reference = resolvedRef,
                        CostCenter = (int)OrderSource.POS,
                        BranchId = resolvedBranchId ?? dto.ClosingJournalEntry.BranchId,
                        AsDraft = false
                    };
                }

                var serverCalc = await POSDaySummaryCalculator.ComputeDaySummaryAsync(
                    _db, parsedDate, resolvedBranchId, stationId);

                decimal effectiveDayStartingBalance = Math.Max(dto.StartingBalance, serverCalc.PreviousMaxStartingBalance);
                decimal serverExpectedCash = Math.Round(
                    (serverCalc.TotalDayExpectedCash + effectiveDayStartingBalance) - serverCalc.ClosedExpectedCash,
                    2);
                decimal serverVariance = Math.Round(dto.ActualCash - serverExpectedCash, 2);

                var authenticatedClosedBy = User.Identity?.Name
                    ?? User.FindFirstValue(ClaimTypes.Email)
                    ?? (!string.IsNullOrWhiteSpace(dto.ClosedBy) ? dto.ClosedBy : "Cashier");

                var closure = new POSShiftClosure
                {
                    StationId = stationId,
                    BranchId = resolvedBranchId,
                    ClosureDate = normalizedDateStr,
                    ClosedBy = authenticatedClosedBy,
                    StartingBalance = Math.Round(dto.StartingBalance, 2),
                    ExpectedCash = serverExpectedCash,
                    ActualCash = Math.Round(dto.ActualCash, 2),
                    Variance = serverVariance,
                    GrossSales = Math.Round(serverCalc.GrossSales, 2),
                    NetSales = Math.Round(serverCalc.NetSales, 2),
                    CashSales = Math.Round(serverCalc.CashSales, 2),
                    CardSales = Math.Round(serverCalc.CardSales, 2),
                    VodafoneCashSales = Math.Round(serverCalc.VodafoneSales, 2),
                    InstapaySales = Math.Round(serverCalc.InstapaySales, 2),
                    WalletSales = Math.Round(serverCalc.WalletSales, 2),
                    CreditSales = Math.Round(serverCalc.CreditSales, 2),
                    Expenses = Math.Round(serverCalc.Expenses, 2),
                    SafeDrops = Math.Round(serverCalc.SafeDrops, 2),
                    Returns = Math.Round(serverCalc.TotalReturns, 2),
                    Discounts = Math.Round(serverCalc.TotalDiscounts, 2),
                    JournalEntryReference = dto.JournalEntryReference,
                    CreatedAt = egyptNow
                };

                async Task PersistAtomicAsync()
                {
                    if (sanitizedClosingJournal != null && _accounting != null)
                    {
                        var existingJe = await _db.JournalEntries.AsNoTracking()
                            .AnyAsync(e => e.Reference == sanitizedClosingJournal.Reference);
                        if (!existingJe)
                        {
                            await _accounting.PostManualEntryAsync(sanitizedClosingJournal, User);
                        }
                    }

                    _db.POSShiftClosures.Add(closure);
                    await _db.SaveChangesAsync();
                }

                if (_db.Database.IsRelational())
                {
                    var strategy = _db.Database.CreateExecutionStrategy();
                    await strategy.ExecuteAsync(async () =>
                    {
                        await using var tx = await _db.Database.BeginTransactionAsync();
                        try
                        {
                            await PersistAtomicAsync();
                            await tx.CommitAsync();
                        }
                        catch
                        {
                            await tx.RollbackAsync();
                            throw;
                        }
                    });
                }
                else
                {
                    await PersistAtomicAsync();
                }

                if (sanitizedClosingJournal != null && _accounting != null)
                {
                    try { await _accounting.SyncEntityBalancesAsync(); } catch { }
                }

                try { await _audit.LogAsync("CreatePOSClosure", "POSShiftClosure", closure.Id.ToString(), $"Created POS shift closure (Expected: {serverExpectedCash}, Actual: {closure.ActualCash}, Variance: {serverVariance})", User.FindFirstValue(ClaimTypes.NameIdentifier), User.FindFirstValue(ClaimTypes.Name)); } catch { }

                try
                {
                    await _chatBot.PostShiftAlertAsync(closure);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Failed to post shift alert for closure #{ClosureId}", closure.Id);
                }

                try
                {
                    var notifySvc = HttpContext?.RequestServices.GetService<INotificationService>();
                    if (notifySvc != null)
                    {
                        var meta = await _db.StoreInfo.AsNoTracking().Select(s => new { s.CurrencySymbol, s.CurrencyCode }).FirstOrDefaultAsync();
                        var sym = !string.IsNullOrWhiteSpace(meta?.CurrencySymbol) ? meta.CurrencySymbol : "ج.م";
                        var code = !string.IsNullOrWhiteSpace(meta?.CurrencyCode) ? meta.CurrencyCode : "EGP";

                        string titleAr, titleEn;
                        if (serverVariance < -0.01m)
                        {
                            titleAr = $"🚨 تقفيل وردية بعجز نقدي ({Math.Abs(serverVariance):N2} {sym})";
                            titleEn = $"🚨 Shift Closed with Cash Shortage ({Math.Abs(serverVariance):N2} {code})";
                        }
                        else if (serverVariance > 0.01m)
                        {
                            titleAr = $"💰 تقفيل وردية بزيادة نقدية (+{serverVariance:N2} {sym})";
                            titleEn = $"💰 Shift Closed with Cash Surplus (+{serverVariance:N2} {code})";
                        }
                        else
                        {
                            titleAr = "✅ تم تقفيل الوردية (مطابق تماماً)";
                            titleEn = "✅ POS Shift Closed (Balanced)";
                        }

                        var msgAr = $"الكاشير: {closure.ClosedBy} • صافي المبيعات: {closure.NetSales:N2} {sym} • المتوقع بالدرج: {serverExpectedCash:N2} {sym} • الفعلي: {closure.ActualCash:N2} {sym}";
                        var msgEn = $"Cashier: {closure.ClosedBy} • Net Sales: {closure.NetSales:N2} {code} • Expected: {serverExpectedCash:N2} {code} • Actual: {closure.ActualCash:N2} {code}";

                        await notifySvc.SendAsync(null, titleAr, titleEn, msgAr, msgEn, "ShiftClosure", null, branchId: closure.BranchId);
                    }
                }
                catch { }

                return Ok(closure);
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { message = "Failed to create shift closure", error = ex.Message });
            }
        }

        [HttpGet]
        public async Task<IActionResult> Get([FromQuery] string? date = null, [FromQuery] string? stationId = null, [FromQuery] int? branchId = null)
        {
            try
            {
                var query = _db.POSShiftClosures.AsNoTracking().AsQueryable();

                bool canViewAll = await User.HasViewAllBranchesAsync(HttpContext);
                if (!canViewAll)
                {
                    int? isolatedBranchId = User.GetBranchId();
                    if (isolatedBranchId.HasValue)
                    {
                        query = query.Where(c => c.BranchId == isolatedBranchId.Value);
                    }
                }
                else if (branchId.HasValue)
                {
                    query = query.Where(c => c.BranchId == branchId.Value);
                }

                if (!string.IsNullOrEmpty(date))
                {
                    query = query.Where(c => c.ClosureDate == date);
                }

                if (!string.IsNullOrEmpty(stationId))
                {
                    query = query.Where(c => c.StationId == stationId);
                }

                var closures = await query
                    .Include(c => c.Branch)
                    .OrderBy(c => c.CreatedAt)
                    .ToListAsync();
                return Ok(closures);
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { message = "Failed to retrieve shift closures", error = ex.Message });
            }
        }

        [HttpGet("{id}")]
        public async Task<IActionResult> GetById(int id)
        {
            try
            {
                var closure = await _db.POSShiftClosures
                    .Include(c => c.Branch)
                    .FirstOrDefaultAsync(c => c.Id == id);

                if (closure == null)
                {
                    return NotFound(new { message = "Shift closure not found" });
                }

                return Ok(closure);
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { message = "Failed to retrieve shift closure", error = ex.Message });
            }
        }

        [HttpDelete("{id}")]
        [Authorize(Roles = "Admin,SuperAdmin,Manager")]
        public async Task<IActionResult> Delete(int id)
        {
            try
            {
                var closure = await _db.POSShiftClosures.FindAsync(id);
                if (closure == null)
                {
                    return NotFound(new { message = "Shift closure not found" });
                }

                if (!string.IsNullOrEmpty(closure.JournalEntryReference))
                {
                    var journalEntry = await _db.JournalEntries
                        .Include(j => j.Lines)
                        .FirstOrDefaultAsync(j => j.Reference == closure.JournalEntryReference);

                    if (journalEntry != null)
                    {
                        _db.JournalLines.RemoveRange(journalEntry.Lines);
                        _db.JournalEntries.Remove(journalEntry);
                    }
                }

                _db.POSShiftClosures.Remove(closure);
                await _db.SaveChangesAsync();
                try { await _audit.LogAsync("DeletePOSClosure", "POSShiftClosure", id.ToString(), $"Deleted POS shift closure", User.FindFirstValue(ClaimTypes.NameIdentifier), User.FindFirstValue(ClaimTypes.Name)); } catch { }

                return Ok(new { message = "Shift closure deleted successfully and associated accounting entries reversed" });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { message = "Failed to delete shift closure", error = ex.Message });
            }
        }

        [HttpPut("{id}")]
        [Authorize(Roles = "Admin,SuperAdmin,Manager")]
        public async Task<IActionResult> Update(int id, [FromBody] UpdatePOSShiftClosureDto dto)
        {
            if (!ModelState.IsValid)
            {
                return BadRequest(ModelState);
            }

            try
            {
                var closure = await _db.POSShiftClosures.FindAsync(id);
                if (closure == null)
                {
                    return NotFound(new { message = "Shift closure not found" });
                }

                closure.StartingBalance = dto.StartingBalance;
                closure.ActualCash = dto.ActualCash;
                closure.ExpectedCash = dto.ExpectedCash;
                closure.Variance = dto.Variance;
                closure.GrossSales = dto.GrossSales;
                closure.NetSales = dto.NetSales;
                closure.CashSales = dto.CashSales;
                closure.CardSales = dto.CardSales;
                closure.VodafoneCashSales = dto.VodafoneCashSales;
                closure.InstapaySales = dto.InstapaySales;
                closure.WalletSales = dto.WalletSales;
                closure.CreditSales = dto.CreditSales;
                closure.Expenses = dto.Expenses;
                closure.SafeDrops = dto.SafeDrops;
                closure.Returns = dto.Returns;
                closure.Discounts = dto.Discounts;
                closure.UpdatedAt = TimeHelper.GetEgyptTime();

                if (!string.IsNullOrEmpty(closure.JournalEntryReference))
                {
                    var journalEntry = await _db.JournalEntries
                        .Include(j => j.Lines)
                        .FirstOrDefaultAsync(j => j.Reference == closure.JournalEntryReference);

                    if (journalEntry != null)
                    {
                        var mappings = await _db.AccountSystemMappings
                            .AsNoTracking()
                            .ToDictionaryAsync(m => m.Key.ToLower(), m => m.AccountId);

                        mappings.TryGetValue(MappingKeys.PosCash.ToLower(), out var posCashId);
                        mappings.TryGetValue(MappingKeys.Cash.ToLower(), out var mainCashId);
                        var effectiveDrawerId = (posCashId != 0 && posCashId != null) ? posCashId.Value : (mainCashId != 0 && mainCashId != null ? mainCashId.Value : 0);

                        var previousClosureAccountId = journalEntry.Lines?.FirstOrDefault(l => l.Debit > 0)?.AccountId ?? 0;

                        mappings.TryGetValue(MappingKeys.PosDailyClosure.ToLower(), out var closureAccountIdVal);
                        var closureAccountId = (closureAccountIdVal != 0 && closureAccountIdVal != null) ? closureAccountIdVal.Value : 0;

                        if (closureAccountId != 0)
                        {
                            var closureAcc = await _db.Accounts.AsNoTracking().FirstOrDefaultAsync(a => a.Id == closureAccountId);
                            if (closureAcc != null && (closureAcc.Code.StartsWith("5") || closureAcc.NameAr.Contains("عجز") || closureAcc.NameAr.Contains("زيادة") || closureAcc.NameEn.Contains("Short") || closureAcc.NameEn.Contains("Overage")))
                            {
                                closureAccountId = 0;
                            }
                        }

                        if (closureAccountId == 0 && mainCashId.HasValue && mainCashId.Value > 0)
                        {
                            closureAccountId = mainCashId.Value;
                        }

                        if (closureAccountId == 0)
                        {
                            closureAccountId = previousClosureAccountId;
                            if (closureAccountId != 0)
                            {
                                var prevAcc = await _db.Accounts.AsNoTracking().FirstOrDefaultAsync(a => a.Id == closureAccountId);
                                if (prevAcc != null && (prevAcc.Code.StartsWith("5") || prevAcc.NameAr.Contains("عجز") || prevAcc.NameAr.Contains("زيادة")))
                                {
                                    closureAccountId = 0;
                                }
                            }
                        }

                        if (closureAccountId == 0)
                        {
                            var acc = await _db.Accounts.AsNoTracking().FirstOrDefaultAsync(a => (a.NameAr.Contains("تقفيلات اليومية") || a.NameAr.Contains("تسويات نقدية") || a.NameEn.Contains("Daily Closure") || a.NameAr.Contains("الخزينة الرئيسية") || a.NameEn.Contains("Main Safe") || a.Code.StartsWith("110105") || a.Code == "110103") && !a.NameAr.Contains("عجز") && !a.NameAr.Contains("زيادة"));
                            if (acc != null) closureAccountId = acc.Id;
                        }

                        if (closureAccountId == 0)
                        {
                            closureAccountId = effectiveDrawerId;
                        }

                        int? overShortId = null;
                        if (mappings.TryGetValue("overshortaccountid", out var id1) && id1.HasValue) overShortId = id1.Value;
                        else if (mappings.TryGetValue("surplusshortageaccountid", out var id2) && id2.HasValue) overShortId = id2.Value;

                        if (overShortId == null || overShortId == 0)
                        {
                            var acc = await _db.Accounts.FirstOrDefaultAsync(a => a.NameAr.Contains("عجز") || a.NameAr.Contains("زيادة") || a.NameEn.Contains("Short") || a.NameEn.Contains("Overage") || a.Code == "110104");
                            if (acc != null) overShortId = acc.Id;
                        }

                        _db.JournalLines.RemoveRange(journalEntry.Lines);
                        journalEntry.Lines.Clear();

                        var roundedExpected = Math.Round(dto.ExpectedCash * 100) / 100;
                        var roundedActual = Math.Round(dto.ActualCash * 100) / 100;
                        var roundedVariance = Math.Round((roundedActual - roundedExpected) * 100) / 100;
                        var hasVariance = Math.Abs(roundedVariance) >= 0.01m;

                        var lines = new List<JournalLine>();

                        lines.Add(new JournalLine
                        {
                            AccountId = closureAccountId != 0 ? closureAccountId : 0,
                            Debit = roundedActual,
                            Credit = 0,
                            Description = $"إغلاق وتسوية يومية لوردية الكاشير - {closure.ClosureDate}",
                            BranchId = closure.BranchId
                        });

                        if (hasVariance && overShortId.HasValue && overShortId.Value != 0)
                        {
                            if (roundedVariance > 0)
                            {
                                lines.Add(new JournalLine
                                {
                                    AccountId = effectiveDrawerId,
                                    Debit = 0,
                                    Credit = roundedExpected,
                                    Description = "تصفية رصيد درج الكاشير للربط بالدفاتر",
                                    BranchId = closure.BranchId
                                });
                                lines.Add(new JournalLine
                                {
                                    AccountId = overShortId.Value,
                                    Debit = 0,
                                    Credit = roundedVariance,
                                    Description = $"التحقق من الفائض أو العجز في الدرج - زيادة بقيمة {roundedVariance}",
                                    BranchId = closure.BranchId
                                });
                            }
                            else
                            {
                                lines.Add(new JournalLine
                                {
                                    AccountId = overShortId.Value,
                                    Debit = Math.Abs(roundedVariance),
                                    Credit = 0,
                                    Description = $"التحقق من الفائض أو العجز في الدرج - عجز بقيمة {Math.Abs(roundedVariance)}",
                                    BranchId = closure.BranchId
                                });
                                lines.Add(new JournalLine
                                {
                                    AccountId = effectiveDrawerId,
                                    Debit = 0,
                                    Credit = roundedExpected,
                                    Description = "تصفية رصيد درج الكاشير للربط بالدفاتر",
                                    BranchId = closure.BranchId
                                });
                            }
                        }
                        else
                        {
                            lines.Add(new JournalLine
                            {
                                AccountId = effectiveDrawerId,
                                Debit = 0,
                                Credit = roundedExpected,
                                Description = "تصفية رصيد درج الكاشير للربط بالدفاتر",
                                BranchId = closure.BranchId
                            });
                        }

                        foreach (var l in lines)
                        {
                            journalEntry.Lines.Add(l);
                        }

                        journalEntry.UpdatedAt = TimeHelper.GetEgyptTime();
                    }
                }

                await _db.SaveChangesAsync();
                try { await _audit.LogAsync("UpdatePOSClosure", "POSShiftClosure", closure.Id.ToString(), $"Updated POS shift closure", User.FindFirstValue(ClaimTypes.NameIdentifier), User.FindFirstValue(ClaimTypes.Name)); } catch { }
                await EditNotificationHelper.TryNotifyAsync(HttpContext, User, $"تعديل تقفيل وردية #{closure.Id}", $"Shift Closure Edited #{closure.Id}", $"تعديل تقفيل وردية الكاشير #{closure.Id}", $"edited POS shift closure #{closure.Id}", null, "/admin/pos-reports");
                return Ok(closure);
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { message = "Failed to update shift closure", error = ex.Message });
            }
        }

        [HttpPost("{id}/sweep")]
        [Authorize(Roles = "Admin,SuperAdmin,Manager")]
        public async Task<IActionResult> Sweep(int id, [FromBody] SweepPOSShiftClosureDto dto)
        {
            try
            {
                var closure = await _db.POSShiftClosures.FindAsync(id);
                if (closure == null)
                {
                    return NotFound(new { message = "Shift closure not found" });
                }

                var mappings = await _db.AccountSystemMappings
                    .AsNoTracking()
                    .ToDictionaryAsync(m => m.Key.ToLower(), m => m.AccountId);

                mappings.TryGetValue(MappingKeys.PosCash.ToLower(), out var posCashIdVal);
                mappings.TryGetValue(MappingKeys.Cash.ToLower(), out var mainCashIdVal);
                var effectiveDrawerId = (posCashIdVal != 0 && posCashIdVal != null) ? posCashIdVal.Value : (mainCashIdVal != 0 && mainCashIdVal != null ? mainCashIdVal.Value : 0);

                var targetCashId = (dto.TargetCashAccountId.HasValue && dto.TargetCashAccountId.Value > 0)
                    ? dto.TargetCashAccountId.Value
                    : (mainCashIdVal ?? effectiveDrawerId);

                var floatRetained = Math.Max(0, dto.FloatRetainedInDrawer);
                var sweptCash = dto.SweptCashAmount.HasValue
                    ? Math.Max(0, dto.SweptCashAmount.Value)
                    : Math.Max(0, closure.ActualCash - floatRetained);

                var storeInfo = await _db.StoreInfo.AsNoTracking().FirstOrDefaultAsync();
                var currSymbol = !string.IsNullOrWhiteSpace(storeInfo?.CurrencySymbol) ? storeInfo.CurrencySymbol : "ج.م";

                var lines = new List<JournalLine>();

                if (sweptCash > 0 && targetCashId != 0 && effectiveDrawerId != 0 && targetCashId != effectiveDrawerId)
                {
                    lines.Add(new JournalLine
                    {
                        AccountId = targetCashId,
                        Debit = sweptCash,
                        Credit = 0,
                        Description = floatRetained > 0
                            ? $"توريد نقدية الوردية إلى الخزينة (بعد استبقاء عهدة فكة بالدرج {floatRetained:N2} {currSymbol}) - وردية {closure.ClosureDate}"
                            : $"توريد نقدية الوردية إلى الخزينة العامة - وردية {closure.ClosureDate}",
                        BranchId = closure.BranchId
                    });
                    lines.Add(new JournalLine
                    {
                        AccountId = effectiveDrawerId,
                        Debit = 0,
                        Credit = sweptCash,
                        Description = $"تصفية ونقل نقدية الدرج إلى الخزينة - وردية {closure.ClosureDate}",
                        BranchId = closure.BranchId
                    });
                }

                // Vodafone Cash Sweep
                if (dto.SweepVodafone && dto.TargetVodafoneAccountId.HasValue && dto.TargetVodafoneAccountId.Value > 0)
                {
                    mappings.TryGetValue(MappingKeys.PosVodafone.ToLower(), out var posVodafoneIdVal);
                    var posVodafoneId = posVodafoneIdVal ?? 0;
                    if (posVodafoneId == 0)
                    {
                        posVodafoneId = await _db.Accounts.AsNoTracking()
                            .Where(a => a.Code == "110301" || a.Code.StartsWith("110301"))
                            .Select(a => a.Id)
                            .FirstOrDefaultAsync();
                    }
                    var vAmount = dto.SweptVodafoneAmount ?? closure.VodafoneCashSales;
                    if (vAmount > 0 && posVodafoneId > 0 && posVodafoneId == dto.TargetVodafoneAccountId.Value)
                    {
                        return BadRequest(new { message = "لا يمكن توريد رصيد فودافون كاش إلى نفس حساب الكاشير" });
                    }
                    if (vAmount > 0 && posVodafoneId > 0 && posVodafoneId != dto.TargetVodafoneAccountId.Value)
                    {
                        lines.Add(new JournalLine
                        {
                            AccountId = dto.TargetVodafoneAccountId.Value,
                            Debit = vAmount,
                            Credit = 0,
                            Description = $"تحويل وتوريد رصيد فودافون كاش للوردية للحساب العام - {closure.ClosureDate}",
                            BranchId = closure.BranchId
                        });
                        lines.Add(new JournalLine
                        {
                            AccountId = posVodafoneId,
                            Debit = 0,
                            Credit = vAmount,
                            Description = $"تصفية رصيد فودافون كاش لدرج الكاشير - {closure.ClosureDate}",
                            BranchId = closure.BranchId
                        });
                    }
                }

                // InstaPay Sweep
                if (dto.SweepInstapay && dto.TargetInstapayAccountId.HasValue && dto.TargetInstapayAccountId.Value > 0)
                {
                    mappings.TryGetValue(MappingKeys.PosInstaPay.ToLower(), out var posInstapayIdVal);
                    var posInstapayId = posInstapayIdVal ?? 0;
                    if (posInstapayId == 0)
                    {
                        posInstapayId = await _db.Accounts.AsNoTracking()
                            .Where(a => a.Code == "110303" || a.Code.StartsWith("110303"))
                            .Select(a => a.Id)
                            .FirstOrDefaultAsync();
                    }
                    var iAmount = dto.SweptInstapayAmount ?? closure.InstapaySales;
                    if (iAmount > 0 && posInstapayId > 0 && posInstapayId == dto.TargetInstapayAccountId.Value)
                    {
                        return BadRequest(new { message = "لا يمكن توريد رصيد انستاباي إلى نفس حساب الكاشير" });
                    }
                    if (iAmount > 0 && posInstapayId > 0 && posInstapayId != dto.TargetInstapayAccountId.Value)
                    {
                        lines.Add(new JournalLine
                        {
                            AccountId = dto.TargetInstapayAccountId.Value,
                            Debit = iAmount,
                            Credit = 0,
                            Description = $"تحويل وتوريد رصيد انستاباي للوردية للحساب العام - {closure.ClosureDate}",
                            BranchId = closure.BranchId
                        });
                        lines.Add(new JournalLine
                        {
                            AccountId = posInstapayId,
                            Debit = 0,
                            Credit = iAmount,
                            Description = $"تصفية رصيد انستاباي لدرج الكاشير - {closure.ClosureDate}",
                            BranchId = closure.BranchId
                        });
                    }
                }

                // Card / POS Sweep
                if (dto.SweepCard && dto.TargetCardAccountId.HasValue && dto.TargetCardAccountId.Value > 0)
                {
                    mappings.TryGetValue(MappingKeys.PosBank.ToLower(), out var posBankIdVal);
                    var posBankId = posBankIdVal ?? 0;
                    if (posBankId == 0)
                    {
                        posBankId = await _db.Accounts.AsNoTracking()
                            .Where(a => a.Code == "110202" || a.Code.StartsWith("110202"))
                            .Select(a => a.Id)
                            .FirstOrDefaultAsync();
                    }
                    var cAmount = dto.SweptCardAmount ?? closure.CardSales;
                    if (cAmount > 0 && posBankId > 0 && posBankId == dto.TargetCardAccountId.Value)
                    {
                        return BadRequest(new { message = "لا يمكن تسوية مبيعات البطاقات إلى نفس حساب الكاشير" });
                    }
                    if (cAmount > 0 && posBankId > 0 && posBankId != dto.TargetCardAccountId.Value)
                    {
                        lines.Add(new JournalLine
                        {
                            AccountId = dto.TargetCardAccountId.Value,
                            Debit = cAmount,
                            Credit = 0,
                            Description = $"تسوية وتوريد مبيعات البطاقات للحساب البنكي العام - {closure.ClosureDate}",
                            BranchId = closure.BranchId
                        });
                        lines.Add(new JournalLine
                        {
                            AccountId = posBankId,
                            Debit = 0,
                            Credit = cAmount,
                            Description = $"تصفية مبيعات البطاقات بنقطة البيع - {closure.ClosureDate}",
                            BranchId = closure.BranchId
                        });
                    }
                }

                if (lines.Count == 0)
                {
                    return BadRequest(new { message = "No valid sweep lines could be generated with the provided accounts/amounts" });
                }

                var now = TimeHelper.GetEgyptTime();
                var sweepRef = $"SHIFT-SWEEP-{closure.StationId}-{closure.ClosureDate}-{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}";
                var sweepEntry = new JournalEntry
                {
                    EntryNumber = $"JV-{now:yyyyMMdd}-{Guid.NewGuid().ToString().Substring(0, 6).ToUpper()}",
                    Reference = sweepRef,
                    EntryDate = now,
                    Description = $"توريد وتصفية أرصدة وردية الكاشير للحسابات العامة - {closure.ClosureDate}",
                    Type = JournalEntryType.Manual,
                    Status = JournalEntryStatus.Posted,
                    CostCenter = OrderSource.POS,
                    Lines = lines,
                    CreatedAt = now,
                    UpdatedAt = now
                };

                _db.JournalEntries.Add(sweepEntry);
                await _db.SaveChangesAsync();
                try { await _audit.LogAsync("SweepPOSClosure", "POSShiftClosure", closure.Id.ToString(), $"Swept POS shift closure balances to central accounts", User.FindFirstValue(ClaimTypes.NameIdentifier), User.FindFirstValue(ClaimTypes.Name)); } catch { }

                return Ok(new
                {
                    message = "Shift closure balances successfully swept to central accounts",
                    reference = sweepRef,
                    totalSwept = lines.Where(l => l.Debit > 0).Sum(l => l.Debit)
                });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { message = "Failed to sweep shift closure", error = ex.Message });
            }
        }
    }
}
