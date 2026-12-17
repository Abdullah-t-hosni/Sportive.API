using System.Security.Claims;
using Sportive.API.Attributes;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Sportive.API.Data;
using Sportive.API.Models;
using Sportive.API.Interfaces;
using Sportive.API.Services;
using Sportive.API.DTOs;

using Sportive.API.Utils;
using Sportive.API.Extensions;
using Hangfire;

namespace Sportive.API.Controllers;

[ApiController, Route("api/[controller]")]
[RequirePermission(ModuleKeys.AccountingMain + "," + ModuleKeys.Pos + "," + ModuleKeys.HrAdvances + "," + ModuleKeys.HrPayroll)]
public class PaymentVouchersController : ControllerBase
{
    private readonly ITranslator _t;
    private readonly IAccountingService _accounting;
    private readonly AppDbContext _db;
    private readonly SequenceService _seq;
    private readonly IPdfService _pdf;
    private readonly AccountingCoreService _core;
    private readonly IAuditService _audit;
    public PaymentVouchersController(IAccountingService accounting, AppDbContext db, SequenceService seq, IPdfService pdf, ITranslator t, AccountingCoreService core, IAuditService audit) {
        _accounting = accounting;
        _db = db;
        _seq = seq;
        _pdf = pdf;
        _t = t;
        _core = core;
        _audit = audit;
    }

    [HttpGet("{id}/pdf")]
    public async Task<IActionResult> GetPdf(int id)
    {
        var voucher = await _db.PaymentVouchers
            .Include(v => v.CashAccount)
            .Include(v => v.ToAccount)
            .Include(v => v.Supplier)
            .Include(v => v.Employee)
            .FirstOrDefaultAsync(v => v.Id == id);

        if (voucher == null) return NotFound();

        var pdfBytes = await _pdf.GenerateVoucherPdfAsync(null, voucher);
        return File(pdfBytes, "application/pdf", $"Payment-{voucher.VoucherNumber}.pdf");
    }

    [HttpGet]
    public async Task<IActionResult> GetAll(
        [FromQuery] int page = 1, 
        [FromQuery] int pageSize = 20, 
        [FromQuery] DateTime? fromDate = null, 
        [FromQuery] DateTime? toDate = null,
        [FromQuery] string? search = null,
        [FromQuery] bool? onlyEmployees = null,
        [FromQuery] OrderSource? source = null,
        [FromQuery] int? employeeId = null,
        [FromQuery] int? branchId = null)
    {
        var q = _db.PaymentVouchers.AsQueryable();

        if (!string.IsNullOrEmpty(search))
        {
            var isNumeric = decimal.TryParse(search, out var searchAmt);
            q = q.Where(v => v.VoucherNumber.Contains(search)
                          || (v.Description != null && v.Description.Contains(search))
                          || (v.Reference != null && v.Reference.Contains(search))
                          || (isNumeric && v.Amount == searchAmt)
                          || (v.Supplier != null && v.Supplier.Name.Contains(search))
                          || (v.Employee != null && v.Employee.Name.Contains(search))
                          || (v.CashAccount != null && (v.CashAccount.NameAr.Contains(search) || v.CashAccount.Code.Contains(search)))
                          || (v.ToAccount != null && (v.ToAccount.NameAr.Contains(search) || v.ToAccount.Code.Contains(search))));
        }
        
        if (fromDate.HasValue) q = q.Where(v => v.VoucherDate >= fromDate.Value.Date.AddHours(TimeHelper.GetBusinessDayEndHour()));
        if (toDate.HasValue) q = q.Where(v => v.VoucherDate <= toDate.Value.Date.AddDays(1).AddHours(TimeHelper.GetBusinessDayEndHour()).AddTicks(-1));
        if (source.HasValue) q = q.Where(v => v.CostCenter == source.Value);

        bool canViewAll = await User.HasViewAllBranchesAsync(HttpContext);
        if (!canViewAll)
        {
            int? isolatedBranchId = User.GetBranchId();
            if (isolatedBranchId.HasValue)
            {
                q = q.Where(v => v.BranchId == isolatedBranchId.Value || (v.CashAccount != null && v.CashAccount.BranchId == isolatedBranchId.Value));
            }
        }
        else if (branchId.HasValue) 
        {
            q = q.Where(v => v.BranchId == branchId.Value || (v.CashAccount != null && v.CashAccount.BranchId == branchId.Value));
        }

        if (employeeId.HasValue)
            q = q.Where(v => v.EmployeeId == employeeId.Value || _db.JournalLines.Any(l => l.JournalEntryId == v.JournalEntryId && l.EmployeeId == employeeId.Value));
        else if (onlyEmployees == true)
            q = q.Where(v => v.EmployeeId != null || _db.JournalLines.Any(l => l.JournalEntryId == v.JournalEntryId && l.EmployeeId != null));

        var total = await q.CountAsync();
        var rawItems = await q.OrderByDescending(v => v.VoucherDate).ThenByDescending(v => v.Id).Skip((page-1)*pageSize).Take(pageSize)
            .Select(v => new { 
                v.Id, v.VoucherNumber, v.VoucherDate, v.Amount, v.FeeAmount, v.FeeAccountId, v.PaymentMethod, v.Reference, v.Description, v.CreatedAt,
                v.CashAccountId, v.ToAccountId,
                v.CostCenter,
                CashAccountName = v.CashAccount != null ? v.CashAccount.NameAr : null,
                ToAccountName = v.ToAccount != null ? v.ToAccount.NameAr : null,
                SupplierName = v.Supplier != null ? v.Supplier.Name : null,
                EmployeeName = v.Employee != null ? v.Employee.Name : null
            }).ToListAsync();

        var items = rawItems.Select(v => new {
            v.Id, v.VoucherNumber, v.VoucherDate, v.Amount, v.FeeAmount, v.FeeAccountId, v.PaymentMethod, v.Reference, v.Description, v.CreatedAt,
            v.CashAccountId, v.ToAccountId,
            CostCenter = (int?)v.CostCenter,
            CostCenterLabel = v.CostCenter == OrderSource.Website ? _t.Get("Accounting.CostCenter.Website") : (v.CostCenter == OrderSource.POS ? _t.Get("Accounting.CostCenter.POS") : _t.Get("Accounting.CostCenter.General")),
            v.CashAccountName,
            v.ToAccountName,
            EntityName = v.SupplierName ?? v.EmployeeName
        }).ToList();

        return Ok(new { items, total, page, pageSize, totalPages = (int)Math.Ceiling(total/(double)pageSize) });
    }

    [HttpGet("{id}")]
    public async Task<IActionResult> GetById(int id)
    {
        var v = await _db.PaymentVouchers
            .Include(v => v.CashAccount).Include(v => v.ToAccount).Include(v => v.Supplier)
            .FirstOrDefaultAsync(v => v.Id == id);
        if (v == null) return NotFound();
        return Ok(v);
    }

    [HttpPost]
    public async Task<IActionResult> Create([FromBody] CreatePaymentVoucherDto dto)
    {
        if (dto.FeeAmount < 0)
            return BadRequest("عمولة التحويل لا يمكن أن تكون سالبة.");

        var resolvedToAccountId = dto.ToAccountId;
        if (resolvedToAccountId <= 0)
        {
            if (dto.SupplierId.HasValue && dto.SupplierId.Value > 0)
            {
                resolvedToAccountId = await _db.Suppliers
                    .Where(s => s.Id == dto.SupplierId.Value)
                    .Select(s => s.MainAccountId ?? 0)
                    .FirstOrDefaultAsync();
                if (resolvedToAccountId <= 0)
                    resolvedToAccountId = await _db.AccountSystemMappings
                        .Where(m => m.Key.ToLower() == MappingKeys.Supplier.ToLower())
                        .Select(m => m.AccountId)
                        .FirstOrDefaultAsync() ?? 0;
                if (resolvedToAccountId <= 0)
                    resolvedToAccountId = await _db.Accounts
                        .Where(a => a.Code.StartsWith("2101") && a.IsLeaf && a.AllowPosting)
                        .OrderBy(a => a.Code)
                        .Select(a => a.Id)
                        .FirstOrDefaultAsync();
            }
            else if (dto.EmployeeId.HasValue && dto.EmployeeId.Value > 0)
            {
                resolvedToAccountId = await _db.AccountSystemMappings
                    .Where(m => m.Key.ToLower() == MappingKeys.EmployeeAdvances.ToLower())
                    .Select(m => m.AccountId)
                    .FirstOrDefaultAsync() ?? 0;
                if (resolvedToAccountId <= 0)
                    resolvedToAccountId = await _db.Accounts
                        .Where(a => a.Code.StartsWith("1105") && a.IsLeaf && a.AllowPosting)
                        .OrderBy(a => a.Code)
                        .Select(a => a.Id)
                        .FirstOrDefaultAsync();
            }
        }
        if (resolvedToAccountId <= 0)
            return BadRequest(_t.Get("Accounting.PaymentVoucher.AccountNotFound"));

        // 🔒 حماية لمنع تكرار السند عند الضغط المتكرر (Double-Click / Idempotency Protection)
        var recentThreshold = TimeHelper.GetEgyptTime().AddSeconds(-15);
        var currentUserId = User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        var existingDuplicate = await _db.PaymentVouchers
            .Where(v => v.Amount == dto.Amount
                     && v.FeeAmount == dto.FeeAmount
                     && v.CashAccountId == dto.CashAccountId
                     && v.ToAccountId == resolvedToAccountId
                     && v.Description == dto.Description
                     && v.CreatedAt >= recentThreshold
                     && (currentUserId == null || v.CreatedByUserId == currentUserId))
            .FirstOrDefaultAsync();

        if (existingDuplicate != null)
        {
            return Ok(new {
                id = existingDuplicate.Id,
                voucherNumber = existingDuplicate.VoucherNumber,
                amount = existingDuplicate.Amount,
                feeAmount = existingDuplicate.FeeAmount,
                voucherDate = existingDuplicate.VoucherDate,
                message = "تم حفظ السند بنجاح."
            });
        }

        var vNo = await _seq.NextAsync("PV");

        var cashAccount = await _db.Accounts.FindAsync(dto.CashAccountId);
        if (cashAccount == null) return BadRequest(_t.Get("Accounting.PaymentVoucher.AccountNotFound"));
        if (!cashAccount.CanReceivePayment && (!User.IsInRole("SuperAdmin") && !User.IsInRole("Admin")))
            return BadRequest(_t.Get("Accounting.ReceiptVoucher.AccountCannotReceivePayment", cashAccount.NameAr));

        var vDate = TimeHelper.ResolveBusinessDateTime(dto.VoucherDate);

        int? resolvedBranchId = User.GetBranchId();
        bool canChangeBranch = await User.HasViewAllBranchesAsync(HttpContext);
        if (canChangeBranch)
        {
            resolvedBranchId = dto.BranchId;
        }

        var resolvedCostCenter = dto.CostCenter;
        if (!canChangeBranch && resolvedBranchId.HasValue)
        {
            resolvedCostCenter = (int?)OrderSource.POS;
        }

        var voucher = new PaymentVoucher {
            VoucherNumber = vNo, VoucherDate = vDate, Amount = dto.Amount, CashAccountId = dto.CashAccountId,
            ToAccountId = resolvedToAccountId, SupplierId = dto.SupplierId, PaymentMethod = dto.PaymentMethod,
            Reference = dto.Reference, Description = dto.Description, AttachmentUrl = dto.AttachmentUrl,
            AttachmentPublicId = dto.AttachmentPublicId,
            CostCenter = (OrderSource?)resolvedCostCenter,
            EmployeeId = dto.EmployeeId,
            BranchId = resolvedBranchId,
            FeeAmount = dto.FeeAmount,
            FeeAccountId = dto.FeeAmount > 0 ? dto.FeeAccountId : null,
            CreatedByUserId = User.FindFirst(ClaimTypes.NameIdentifier)?.Value, CreatedAt = TimeHelper.GetEgyptTime(), PurchaseInvoiceId = dto.PurchaseInvoiceId
        };

        if (dto.PurchaseInvoiceId.HasValue) {
            var invoice = await _db.PurchaseInvoices.FindAsync(dto.PurchaseInvoiceId.Value);
            if (invoice != null) {
                var remaining = invoice.TotalAmount - invoice.PaidAmount;
                if (dto.Amount > remaining + 0.1m) return BadRequest(_t.Get("Accounting.ReceiptVoucher.AmountExceedsRemaining", dto.Amount, remaining));
                invoice.PaidAmount += dto.Amount;
                invoice.Status = invoice.PaidAmount >= invoice.TotalAmount - 0.1m ? PurchaseInvoiceStatus.Paid : PurchaseInvoiceStatus.PartPaid;
            }
        }

        if (dto.SupplierId.HasValue && dto.SupplierId.Value > 0) {
            var supplier = await _db.Suppliers.FindAsync(dto.SupplierId.Value);
            if (supplier != null) {
                supplier.TotalPaid += dto.Amount;
            }
        }

        _db.PaymentVouchers.Add(voucher);
        await _db.SaveChangesAsync();

        // ✅ Wrap accounting post in try-catch — voucher is already saved, don't fail the request if journal posting has a transient error
        try { await _accounting.PostPaymentVoucherAsync(voucher); } catch { /* journal entry posting failed but voucher is saved */ }

        if (voucher.JournalEntryId.HasValue)
        {
            var jeId = voucher.JournalEntryId.Value;
            try { BackgroundJob.Enqueue<IAccountingService>(a => a.SyncPayrollForVoucherAsync(jeId)); } catch { /* non-critical */ }
        }

        var employeeAdvancesAccountId = await _db.AccountSystemMappings
            .Where(m => m.Key.ToLower() == MappingKeys.EmployeeAdvances.ToLower())
            .Select(m => m.AccountId)
            .FirstOrDefaultAsync();

        var toAccCode = await _db.Accounts
            .Where(a => a.Id == resolvedToAccountId)
            .Select(a => a.Code)
            .FirstOrDefaultAsync();

        if (((employeeAdvancesAccountId.HasValue && resolvedToAccountId == employeeAdvancesAccountId.Value)
             || (toAccCode != null && toAccCode.StartsWith("1105"))) && dto.EmployeeId.HasValue)
        {
            var advNo = await _seq.NextAsync("ADV");
            var advance = new EmployeeAdvance
            {
                AdvanceNumber = advNo,
                EmployeeId = dto.EmployeeId.Value,
                AdvanceDate = dto.VoucherDate.ToStoreTime(),
                Amount = dto.Amount,
                DeductedAmount = 0,
                Status = AdvanceStatus.Pending,
                Reason = dto.Description,
                Notes = dto.Description,
                CreatedByUserId = User.FindFirst(ClaimTypes.NameIdentifier)?.Value,
                CostCenter = (OrderSource?)dto.CostCenter,
                CashAccountId = dto.CashAccountId,
                JournalEntryId = voucher.JournalEntryId
            };
            _db.EmployeeAdvances.Add(advance);
            try { await _db.SaveChangesAsync(); } catch { /* non-critical */ }
        }

        try { BackgroundJob.Enqueue<IAccountingService>(a => a.SyncEntityBalancesAsync()); } catch { /* non-critical */ }
        
        try { await _audit.LogChangeAsync<PaymentVoucher>("CreatePaymentVoucher", "PaymentVoucher", voucher.Id.ToString(), null, voucher, User.FindFirstValue(ClaimTypes.NameIdentifier), User.FindFirstValue(ClaimTypes.Name)); } catch { }

        try
        {
            var notifySvc = HttpContext?.RequestServices.GetService<INotificationService>();
            if (notifySvc != null)
            {
                string? targetName = null;
                if (voucher.SupplierId.HasValue)
                    targetName = await _db.Suppliers.AsNoTracking().Where(s => s.Id == voucher.SupplierId.Value).Select(s => s.Name).FirstOrDefaultAsync();
                else if (voucher.EmployeeId.HasValue)
                    targetName = await _db.Employees.AsNoTracking().Where(e => e.Id == voucher.EmployeeId.Value).Select(e => e.Name).FirstOrDefaultAsync();
                if (string.IsNullOrWhiteSpace(targetName) && voucher.ToAccountId > 0)
                    targetName = await _db.Accounts.AsNoTracking().Where(a => a.Id == voucher.ToAccountId).Select(a => a.NameAr).FirstOrDefaultAsync();

                var actorName = User.FindFirstValue(ClaimTypes.Name) ?? User.FindFirstValue("FullName") ?? "مستخدم";
                var toAr = !string.IsNullOrWhiteSpace(targetName) ? $"إلى: {targetName} • " : "";
                var descAr = !string.IsNullOrWhiteSpace(voucher.Description) ? $" • البيان: {voucher.Description}" : "";
                await notifySvc.SendAsync(
                    null,
                    $"💸 سند صرف جديد #{voucher.VoucherNumber}",
                    $"💸 New Payment Voucher #{voucher.VoucherNumber}",
                    $"{toAr}المبلغ: {voucher.Amount:N2} ج.م • بواسطة: {actorName}{descAr}",
                    $"Amount: {voucher.Amount:N2} EGP • To: {targetName ?? "Account"} • By: {actorName}",
                    "Financial",
                    null);
            }
        }
        catch { }

        return Ok(new {
            id = voucher.Id,
            voucherNumber = voucher.VoucherNumber,
            amount = voucher.Amount,
            feeAmount = voucher.FeeAmount,
            voucherDate = voucher.VoucherDate,
            message = "تم حفظ السند بنجاح."
        });
    }

    [HttpPut("{id}")]
    public async Task<IActionResult> Update(int id, [FromBody] UpdatePaymentVoucherDto dto)
    {
        if (dto.FeeAmount < 0)
            return BadRequest("عمولة التحويل لا يمكن أن تكون سالبة.");

        var voucher = await _db.PaymentVouchers.Include(v => v.CashAccount).FirstOrDefaultAsync(v => v.Id == id);
        if (voucher == null) return NotFound();

        var oldVoucher = await _db.PaymentVouchers.AsNoTracking().FirstOrDefaultAsync(v => v.Id == id);

        var entry = await _db.JournalEntries.Include(e => e.Lines).FirstOrDefaultAsync(e => e.Type == JournalEntryType.PaymentVoucher && e.Reference == voucher.VoucherNumber);
        if (entry != null && entry.Status == JournalEntryStatus.Posted && (!User.IsInRole("SuperAdmin") && !User.IsInRole("Admin")))
            return BadRequest(_t.Get("Accounting.PaymentVoucher.CannotEditPosted"));

        var oldAmount = voucher.Amount;
        var oldCashAccountId = voucher.CashAccountId;
        var vDate = TimeHelper.ResolveBusinessDateTime(dto.VoucherDate);

        int? resolvedBranchId = User.GetBranchId();
        bool canChangeBranch = await User.HasViewAllBranchesAsync(HttpContext);
        if (canChangeBranch)
        {
            resolvedBranchId = dto.BranchId;
        }

        var resolvedCostCenter = dto.CostCenter;
        if (!canChangeBranch && resolvedBranchId.HasValue)
        {
            resolvedCostCenter = (int?)OrderSource.POS;
        }

        voucher.VoucherDate = vDate; voucher.Amount = dto.Amount; voucher.CashAccountId = dto.CashAccountId;
        voucher.ToAccountId = dto.ToAccountId; voucher.SupplierId = dto.SupplierId; voucher.EmployeeId = dto.EmployeeId; voucher.Description = dto.Description;
        voucher.PurchaseInvoiceId = dto.PurchaseInvoiceId;
        voucher.CostCenter = (OrderSource?)resolvedCostCenter;
        voucher.BranchId = resolvedBranchId;
        voucher.FeeAmount = dto.FeeAmount;
        voucher.FeeAccountId = dto.FeeAmount > 0 ? dto.FeeAccountId : null;
        voucher.UpdatedAt = TimeHelper.GetEgyptTime();

        if (voucher.PurchaseInvoiceId.HasValue)
        {
            var invoice = await _db.PurchaseInvoices.FindAsync(voucher.PurchaseInvoiceId.Value);
            if (invoice != null)
            {
                invoice.PaidAmount = (invoice.PaidAmount - oldAmount) + voucher.Amount;
                invoice.Status = invoice.PaidAmount >= invoice.TotalAmount - 0.1m ? PurchaseInvoiceStatus.Paid : PurchaseInvoiceStatus.PartPaid;
                invoice.UpdatedAt = TimeHelper.GetEgyptTime();
            }
        }

        if (entry != null) {
            entry.EntryDate = voucher.VoucherDate; 
            entry.Description = voucher.Description;
            entry.UpdatedAt = TimeHelper.GetEgyptTime();
            _db.JournalLines.RemoveRange(entry.Lines);

            var cashAccName = voucher.CashAccountId == oldCashAccountId
                ? (voucher.CashAccount?.NameAr ?? "")
                : (await _db.Accounts.Where(a => a.Id == voucher.CashAccountId).Select(a => a.NameAr).FirstOrDefaultAsync() ?? "");
            var feeAmt = voucher.FeeAmount > 0 ? voucher.FeeAmount : 0m;
            
            entry.Lines.Add(new JournalLine { 
                AccountId = voucher.ToAccountId, 
                Debit = voucher.Amount, 
                Credit = 0, 
                Description = _t.Get("Accounting.ReceiptVoucher.UpdateLog", voucher.VoucherNumber),
                SupplierId = voucher.SupplierId,
                EmployeeId = voucher.EmployeeId,
                CostCenter = voucher.CostCenter,
                BranchId = voucher.BranchId
            });
            if (feeAmt > 0)
            {
                var feeAccId = await _accounting.ResolveBankCommissionAccountIdAsync(voucher.FeeAccountId);
                entry.Lines.Add(new JournalLine {
                    AccountId = feeAccId,
                    Debit = feeAmt,
                    Credit = 0,
                    Description = $"عمولة تحويل بنكي - سند صرف #{voucher.VoucherNumber}",
                    SupplierId = null, // SupplierId belongs on Payable line only, not Fee/Cash
                    EmployeeId = voucher.EmployeeId,
                    CostCenter = voucher.CostCenter,
                    BranchId = voucher.BranchId
                });
            }
            entry.Lines.Add(new JournalLine { 
                AccountId = voucher.CashAccountId, 
                Debit = 0, 
                Credit = voucher.Amount + feeAmt, 
                Description = _t.Get("Accounting.FromAccountDesc", cashAccName),
                SupplierId = null,
                EmployeeId = voucher.EmployeeId,
                CostCenter = voucher.CostCenter,
                BranchId = voucher.BranchId
            });
        }

        await _db.SaveChangesAsync();
        try { BackgroundJob.Enqueue<IAccountingService>(a => a.SyncEntityBalancesAsync()); } catch { /* non-critical */ }

        if (entry != null)
        {
            try { BackgroundJob.Enqueue<IAccountingService>(a => a.SyncPayrollForVoucherAsync(entry.Id)); } catch { /* non-critical */ }
        }
        
        try { await _audit.LogChangeAsync<PaymentVoucher>("UpdatePaymentVoucher", "PaymentVoucher", id.ToString(), oldVoucher, voucher, User.FindFirstValue(ClaimTypes.NameIdentifier), User.FindFirstValue(ClaimTypes.Name)); } catch { }
        try
        {
            var notifySvc = HttpContext?.RequestServices.GetService<INotificationService>();
            if (notifySvc != null)
            {
                var actor = User.FindFirstValue(ClaimTypes.Name) ?? "موظف";
                var amtPartAr = (oldVoucher != null && oldVoucher.Amount != voucher.Amount)
                    ? $"المبلغ: {oldVoucher.Amount:N2} ← {voucher.Amount:N2} ج.م"
                    : $"المبلغ: {voucher.Amount:N2} ج.م";
                var feePartAr = (oldVoucher != null && oldVoucher.FeeAmount != voucher.FeeAmount)
                    ? $" | العمولة: {oldVoucher.FeeAmount:N2} ← {voucher.FeeAmount:N2} ج.م"
                    : (voucher.FeeAmount > 0 ? $" | العمولة: {voucher.FeeAmount:N2} ج.م" : "");
                var amtPartEn = (oldVoucher != null && oldVoucher.Amount != voucher.Amount)
                    ? $"Amount: {oldVoucher.Amount:N2} -> {voucher.Amount:N2}"
                    : $"Amount: {voucher.Amount:N2}";
                var feePartEn = (oldVoucher != null && oldVoucher.FeeAmount != voucher.FeeAmount)
                    ? $" | Fee: {oldVoucher.FeeAmount:N2} -> {voucher.FeeAmount:N2}"
                    : (voucher.FeeAmount > 0 ? $" | Fee: {voucher.FeeAmount:N2}" : "");
                await notifySvc.SendAsync(
                    null,
                    $"تعديل سند صرف #{voucher.VoucherNumber}",
                    $"Payment Voucher Edited #{voucher.VoucherNumber}",
                    $"قام {actor} بتعديل سند الصرف #{voucher.VoucherNumber} ({amtPartAr}{feePartAr}).",
                    $"{actor} edited payment voucher #{voucher.VoucherNumber} ({amtPartEn}{feePartEn}).",
                    type: "Edit",
                    excludeUserId: User.FindFirstValue(ClaimTypes.NameIdentifier)
                );
            }
        }
        catch { /* non-critical */ }

        return Ok(new {
            id = voucher.Id,
            voucherNumber = voucher.VoucherNumber,
            amount = voucher.Amount,
            feeAmount = voucher.FeeAmount,
            voucherDate = voucher.VoucherDate,
            message = "تم تحديث السند بنجاح."
        });
    }

    [HttpDelete("{id}")]
    public async Task<IActionResult> Delete(int id)
    {
        var voucher = await _db.PaymentVouchers.FindAsync(id);
        if (voucher == null) return NotFound();

        var entry = await _db.JournalEntries.Include(e => e.Lines).FirstOrDefaultAsync(e => e.Type == JournalEntryType.PaymentVoucher && e.Reference == voucher.VoucherNumber);
        if (entry != null && entry.Status == JournalEntryStatus.Posted && (!User.IsInRole("SuperAdmin") && !User.IsInRole("Admin"))) {
            await _accounting.ReverseEntryAsync(entry.Id, _t.Get("Accounting.PaymentVoucher.ReverseLog"));
            return Ok(new { message = _t.Get("Accounting.ReceiptVoucher.ReverseSuccess") });
        }

        List<PayrollRun> runsToSync = new();
        if (entry != null)
        {
            var textToSearch = $"{entry.Reference} {entry.Description} {string.Join(" ", entry.Lines.Select(l => l.Description))}".ToLower();
            var payrollRuns = await _db.PayrollRuns.Where(r => r.Status != PayrollStatus.Draft).ToListAsync();
            runsToSync = payrollRuns.Where(r => textToSearch.Contains(r.PayrollNumber.ToLower())).ToList();
        }

        if (voucher.SupplierId.HasValue && voucher.SupplierId.Value > 0)
        {
            var supplier = await _db.Suppliers.FindAsync(voucher.SupplierId.Value);
            if (supplier != null)
            {
                supplier.TotalPaid -= voucher.Amount;
            }
        }
        if (voucher.PurchaseInvoiceId.HasValue && voucher.PurchaseInvoiceId.Value > 0)
        {
            var inv = await _db.PurchaseInvoices.FindAsync(voucher.PurchaseInvoiceId.Value);
            if (inv != null)
            {
                inv.PaidAmount -= voucher.Amount;
                if (inv.PaidAmount <= 0) inv.Status = PurchaseInvoiceStatus.Received;
                else if (inv.PaidAmount < inv.TotalAmount) inv.Status = PurchaseInvoiceStatus.PartPaid;
            }
        }

        _db.PaymentVouchers.Remove(voucher);
        if (entry != null)
        {
            var childReversals = await _db.JournalEntries
                .Include(j => j.Lines)
                .Where(j => j.ReversalOfId == entry.Id)
                .ToListAsync();
            if (childReversals.Any())
            {
                foreach (var child in childReversals)
                {
                    _db.JournalLines.RemoveRange(child.Lines);
                }
                _db.JournalEntries.RemoveRange(childReversals);
            }
            _db.JournalLines.RemoveRange(entry.Lines);
            _db.JournalEntries.Remove(entry);
        }
        await _db.SaveChangesAsync();
        try { BackgroundJob.Enqueue<IAccountingService>(a => a.SyncEntityBalancesAsync()); } catch { /* non-critical */ }

        foreach (var run in runsToSync)
        {
            try { BackgroundJob.Enqueue<IAccountingService>(a => a.SyncPayrollRunPaymentsAsync(run.Id)); } catch { /* non-critical */ }
        }
        
        var vNo = voucher.VoucherNumber;
        try { await _audit.LogChangeAsync<PaymentVoucher>("DeletePaymentVoucher", "PaymentVoucher", id.ToString(), voucher, null, User.FindFirstValue(ClaimTypes.NameIdentifier), User.FindFirstValue(ClaimTypes.Name)); } catch { }
        await EditNotificationHelper.TryNotifyAsync(HttpContext, User, $"حذف سند صرف #{voucher.VoucherNumber}", $"Payment Voucher Deleted #{voucher.VoucherNumber}", $"حذف سند الصرف #{voucher.VoucherNumber} (المبلغ: {voucher.Amount:N2} ج.م)", $"deleted payment voucher #{voucher.VoucherNumber} (Amount: {voucher.Amount:N2})", null, "/admin/accounting?tab=payment");

        return NoContent();
    }
}
