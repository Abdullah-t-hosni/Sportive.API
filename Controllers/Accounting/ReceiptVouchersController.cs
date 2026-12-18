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
[RequirePermission(ModuleKeys.AccountingMain + "," + ModuleKeys.Pos)]
public class ReceiptVouchersController : ControllerBase
{
    private readonly ITranslator _t;
    private readonly IAccountingService _accounting;
    private readonly AppDbContext _db;
    private readonly SequenceService _seq;
    private readonly IPdfService _pdf;
    private readonly IAuditService _audit;
    public ReceiptVouchersController(IAccountingService accounting, AppDbContext db, SequenceService seq, IPdfService pdf, ITranslator t, IAuditService audit) {
        _accounting = accounting;
        _db = db;
        _seq = seq;
        _pdf = pdf;
        _t = t;
        _audit = audit;
    }

    [HttpGet("{id}/pdf")]
    public async Task<IActionResult> GetPdf(int id)
    {
        var voucher = await _db.ReceiptVouchers
            .Include(v => v.CashAccount)
            .Include(v => v.FromAccount)
            .Include(v => v.Customer)
            .Include(v => v.Employee)
            .FirstOrDefaultAsync(v => v.Id == id);

        if (voucher == null) return NotFound();

        var pdfBytes = await _pdf.GenerateVoucherPdfAsync(voucher, null);
        return File(pdfBytes, "application/pdf", $"Receipt-{voucher.VoucherNumber}.pdf");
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
        var q = _db.ReceiptVouchers.AsQueryable();

        if (!string.IsNullOrEmpty(search))
        {
            var isNumeric = decimal.TryParse(search, out var searchAmt);
            q = q.Where(v => v.VoucherNumber.Contains(search)
                          || (v.Description != null && v.Description.Contains(search))
                          || (v.Reference != null && v.Reference.Contains(search))
                          || (isNumeric && v.Amount == searchAmt)
                          || (v.Customer != null && v.Customer.FullName.Contains(search))
                          || (v.Employee != null && v.Employee.Name.Contains(search))
                          || (v.CashAccount != null && (v.CashAccount.NameAr.Contains(search) || v.CashAccount.Code.Contains(search)))
                          || (v.FromAccount != null && (v.FromAccount.NameAr.Contains(search) || v.FromAccount.Code.Contains(search))));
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
                q = q.Where(v => v.BranchId == isolatedBranchId.Value);
            }
        }
        else if (branchId.HasValue) 
        {
            q = q.Where(v => v.BranchId == branchId.Value);
        }

        if (employeeId.HasValue)
            q = q.Where(v => v.EmployeeId == employeeId.Value || _db.JournalLines.Any(l => l.JournalEntryId == v.JournalEntryId && l.EmployeeId == employeeId.Value));
        else if (onlyEmployees == true)
            q = q.Where(v => v.EmployeeId != null || _db.JournalLines.Any(l => l.JournalEntryId == v.JournalEntryId && l.EmployeeId != null));
        
        var total = await q.CountAsync();
        var rawItems = await q.OrderByDescending(v => v.VoucherDate).ThenByDescending(v => v.Id)
            .Skip((page-1)*pageSize).Take(pageSize)
            .Select(v => new { 
                v.Id, v.VoucherNumber, v.VoucherDate, v.Amount, v.FeeAmount, v.FeeAccountId, v.PaymentMethod, v.Reference, v.Description, v.CreatedAt,
                v.CashAccountId, v.FromAccountId,
                v.CostCenter,
                CashAccountName = v.CashAccount != null ? v.CashAccount.NameAr : null,
                FromAccountName = v.FromAccount != null ? v.FromAccount.NameAr : null,
                CustomerName = v.Customer != null ? v.Customer.FullName : null,
                EmployeeName = v.Employee != null ? v.Employee.Name : null
            })
            .ToListAsync();

        var items = rawItems.Select(v => new {
            v.Id, v.VoucherNumber, v.VoucherDate, v.Amount, v.FeeAmount, v.FeeAccountId, v.PaymentMethod, v.Reference, v.Description, v.CreatedAt,
            v.CashAccountId, v.FromAccountId,
            CostCenter = (int?)v.CostCenter,
            CostCenterLabel = v.CostCenter == OrderSource.Website ? _t.Get("Accounting.CostCenter.Website") : (v.CostCenter == OrderSource.POS ? _t.Get("Accounting.CostCenter.POS") : _t.Get("Accounting.CostCenter.General")),
            v.CashAccountName,
            v.FromAccountName,
            EntityName = v.CustomerName ?? v.EmployeeName
        }).ToList();

        return Ok(new { items, total, page, pageSize, totalPages = (int)Math.Ceiling(total/(double)pageSize) });
    }

    [HttpGet("order/{orderId}")]
    public async Task<IActionResult> GetByOrderId(int orderId)
    {
        var rawItems = await _db.ReceiptVouchers
            .Where(v => v.OrderId == orderId)
            .Include(v => v.CashAccount)
            .Include(v => v.FromAccount)
            .Include(v => v.Customer)
            .OrderByDescending(v => v.VoucherDate).ThenByDescending(v => v.Id)
            .Select(v => new { 
                v.Id, v.VoucherNumber, v.VoucherDate, v.Amount, v.FeeAmount, v.FeeAccountId, v.PaymentMethod, v.Reference, v.Description,
                v.CashAccountId, v.FromAccountId,
                v.CostCenter,
                CashAccountName = v.CashAccount != null ? v.CashAccount.NameAr : null,
                FromAccountName = v.FromAccount != null ? v.FromAccount.NameAr : null,
                CustomerName = v.Customer != null ? v.Customer.FullName : null,
                EmployeeName = v.Employee != null ? v.Employee.Name : null
            })
            .ToListAsync();

        var items = rawItems.Select(v => new {
            v.Id, v.VoucherNumber, v.VoucherDate, v.Amount, v.FeeAmount, v.FeeAccountId, v.PaymentMethod, v.Reference, v.Description,
            v.CashAccountId, v.FromAccountId,
            CostCenter = (int?)v.CostCenter,
            CostCenterLabel = v.CostCenter == OrderSource.Website ? _t.Get("Accounting.CostCenter.Website") : (v.CostCenter == OrderSource.POS ? _t.Get("Accounting.CostCenter.POS") : _t.Get("Accounting.CostCenter.General")),
            v.CashAccountName,
            v.FromAccountName,
            EntityName = v.CustomerName ?? v.EmployeeName
        }).ToList();
        return Ok(items);
    }

    [HttpGet("{id}")]
    public async Task<IActionResult> GetById(int id)
    {
        var v = await _db.ReceiptVouchers
            .Include(v => v.CashAccount).Include(v => v.FromAccount).Include(v => v.Customer)
            .FirstOrDefaultAsync(v => v.Id == id);
        if (v == null) return NotFound();
        return Ok(v);
    }

    [HttpPost]
    public async Task<IActionResult> Create([FromBody] CreateReceiptVoucherDto dto)
    {
        if (dto.FeeAmount < 0)
            return BadRequest("عمولة التحويل لا يمكن أن تكون سالبة.");
        if (dto.FeeAmount > 0 && dto.FeeAmount >= dto.Amount)
            return BadRequest("عمولة التحويل لا يمكن أن تساوي أو تتجاوز إجمالي مبلغ السند.");

        var resolvedFromAccountId = dto.FromAccountId;
        if (resolvedFromAccountId <= 0 && dto.CustomerId.HasValue && dto.CustomerId.Value > 0)
        {
            resolvedFromAccountId = await _db.Customers
                .Where(c => c.Id == dto.CustomerId.Value)
                .Select(c => c.MainAccountId ?? 0)
                .FirstOrDefaultAsync();
            if (resolvedFromAccountId <= 0)
                resolvedFromAccountId = await _db.AccountSystemMappings
                    .Where(m => m.Key.ToLower() == MappingKeys.Customer.ToLower())
                    .Select(m => m.AccountId)
                    .FirstOrDefaultAsync() ?? 0;
            if (resolvedFromAccountId <= 0)
                resolvedFromAccountId = await _db.Accounts
                    .Where(a => a.Code.StartsWith("1107") && a.IsLeaf && a.AllowPosting)
                    .OrderBy(a => a.Code)
                    .Select(a => a.Id)
                    .FirstOrDefaultAsync();
        }
        if (resolvedFromAccountId <= 0)
            return BadRequest(_t.Get("Accounting.ReceiptVoucher.AccountNotFound"));

        // 🔒 حماية لمنع تكرار السند عند الضغط المتكرر (Double-Click / Idempotency Protection)
        var recentThreshold = TimeHelper.GetEgyptTime().AddSeconds(-15);
        var currentUserId = User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        var existingDuplicate = await _db.ReceiptVouchers
            .Where(v => v.Amount == dto.Amount
                     && v.FeeAmount == dto.FeeAmount
                     && v.CashAccountId == dto.CashAccountId
                     && v.FromAccountId == resolvedFromAccountId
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

        var vNo = await _seq.NextAsync("RV");
        
        var cashAccount = await _db.Accounts.FindAsync(dto.CashAccountId);
        if (cashAccount == null) return BadRequest(_t.Get("Accounting.ReceiptVoucher.AccountNotFound"));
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

        var voucher = new ReceiptVoucher {
            VoucherNumber = vNo, VoucherDate = vDate, Amount = dto.Amount, CashAccountId = dto.CashAccountId,
            FromAccountId = resolvedFromAccountId, CustomerId = dto.CustomerId, PaymentMethod = dto.PaymentMethod,
            Reference = dto.Reference, Description = dto.Description, AttachmentUrl = dto.AttachmentUrl,
            AttachmentPublicId = dto.AttachmentPublicId,
            CostCenter = (OrderSource?)resolvedCostCenter,
            EmployeeId = dto.EmployeeId,
            BranchId = resolvedBranchId,
            FeeAmount = dto.FeeAmount,
            FeeAccountId = dto.FeeAmount > 0 ? dto.FeeAccountId : null,
            CreatedByUserId = User.FindFirst(ClaimTypes.NameIdentifier)?.Value, CreatedAt = TimeHelper.GetEgyptTime(), OrderId = dto.OrderId
        };

        if (voucher.CostCenter == null && dto.OrderId.HasValue)
        {
            voucher.CostCenter = await _db.Orders.Where(o => o.Id == dto.OrderId.Value).Select(o => (OrderSource?)o.Source).FirstOrDefaultAsync();
        }

        _db.ReceiptVouchers.Add(voucher);

        if (dto.OrderId.HasValue) {
            var order = await _db.Orders.FindAsync(dto.OrderId.Value);
            if (order != null) {
                var remaining = order.TotalAmount - order.PaidAmount;
                if (dto.Amount > remaining + 0.01m) return BadRequest(_t.Get("Accounting.ReceiptVoucher.AmountExceedsRemaining", dto.Amount, remaining));
                
                order.PaidAmount += dto.Amount;
                order.PaymentStatus = order.PaidAmount >= order.TotalAmount - 0.01m
                    ? PaymentStatus.Paid
                    : (order.PaidAmount > 0.01m ? PaymentStatus.PartiallyPaid : PaymentStatus.Pending);
                order.UpdatedAt = TimeHelper.GetEgyptTime();

                var changedUserId = dto.EmployeeId?.ToString() ?? User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
                string? changedUserName = null;
                if (dto.EmployeeId.HasValue)
                {
                    changedUserName = (await _db.Employees.AsNoTracking().FirstOrDefaultAsync(e => e.Id == dto.EmployeeId.Value))?.Name;
                }
                if (string.IsNullOrEmpty(changedUserName))
                {
                    changedUserName = User.FindFirst(ClaimTypes.Name)?.Value;
                }

                _db.OrderStatusHistories.Add(new OrderStatusHistory
                {
                    OrderId = order.Id,
                    Status = order.Status,
                    Note = _t.Get("Accounting.ReceiptVoucher.DebtCollectionLog", dto.Amount, dto.PaymentMethod),
                    ChangedByUserId = changedUserId,
                    ChangedByName = changedUserName,
                    CreatedAt = TimeHelper.GetEgyptTime()
                });
            }
        }
        else if (dto.CustomerId.HasValue)
        {
            var customer = await _db.Customers.FindAsync(dto.CustomerId.Value);
            if (customer != null)
            {
                var customerAccountId = await _db.AccountSystemMappings
                    .Where(m => m.Key == MappingKeys.Customer.ToLower())
                    .Select(m => m.AccountId)
                    .FirstOrDefaultAsync();

                if (customerAccountId.HasValue)
                {
                    var currentBalance = await _db.JournalLines
                        .Where(l => l.AccountId == customerAccountId.Value && l.CustomerId == dto.CustomerId.Value)
                        .SumAsync(l => (decimal?)l.Debit - (decimal?)l.Credit) ?? 0;

                    if (dto.Amount > currentBalance + 0.1m)
                    {
                        return BadRequest(_t.Get("Accounting.ReceiptVoucher.AmountExceedsCustomerBalance", currentBalance));
                    }
                }

                if (dto.Reference == null || !dto.Reference.StartsWith("Installment-"))
                {
                    var pendingInstallments = await _db.CustomerInstallments
                        .Where(i => i.CustomerId == dto.CustomerId.Value && i.Status != InstallmentStatus.Paid && i.Status != InstallmentStatus.Cancelled)
                        .OrderBy(i => i.DueDate)
                        .ToListAsync();

                    decimal remainingToDistribute = dto.Amount;
                    foreach (var inst in pendingInstallments)
                    {
                        if (remainingToDistribute <= 0) break;

                        decimal amountToPay = Math.Min(remainingToDistribute, inst.RemainingAmount);
                        remainingToDistribute -= amountToPay;

                        var payment = new InstallmentPayment
                        {
                            CustomerInstallmentId = inst.Id,
                            Amount = amountToPay,
                            PaymentDate = TimeHelper.GetEgyptTime(),
                            Note = $"سداد آلي من سند قبض رقم {vNo}",
                            CollectedBy = voucher.CreatedByUserId,
                            ReceiptVoucher = voucher
                        };
                        _db.InstallmentPayments.Add(payment);

                        inst.PaidAmount += amountToPay;
                        inst.UpdatedAt = TimeHelper.GetEgyptTime();

                        if (inst.PaidAmount >= inst.TotalAmount)
                            inst.Status = InstallmentStatus.Paid;
                        else if (inst.DueDate < DateTime.Today)
                            inst.Status = InstallmentStatus.Overdue;
                        else
                            inst.Status = InstallmentStatus.Partial;
                    }
                }
            }
        }

        await _db.SaveChangesAsync();
        try { await _accounting.PostReceiptVoucherAsync(voucher, dto.OrderId); } catch { /* non-critical: voucher is saved */ }
        try { BackgroundJob.Enqueue<IAccountingService>(a => a.SyncEntityBalancesAsync()); } catch { /* non-critical */ }

        if (dto.OrderId.HasValue && dto.Amount > 0.01m)
        {
            var scopeFactory = HttpContext?.RequestServices.GetService<IServiceScopeFactory>();
            var logger = HttpContext?.RequestServices.GetService<ILogger<ReceiptVouchersController>>();
            if (scopeFactory != null)
            {
                WhatsAppSecretHelper.EnqueueOrderPaymentWhatsAppAsync(
                    scopeFactory, logger, dto.OrderId.Value, dto.Amount, dto.PaymentMethod.ToString());
            }
        }
        
        try { await _audit.LogChangeAsync<ReceiptVoucher>("CreateReceiptVoucher", "ReceiptVoucher", voucher.Id.ToString(), null, voucher, User.FindFirstValue(ClaimTypes.NameIdentifier), User.FindFirstValue(ClaimTypes.Name)); } catch { }

        try
        {
            var notifySvc = HttpContext?.RequestServices.GetService<INotificationService>();
            if (notifySvc != null)
            {
                string? partyName = null;
                if (voucher.CustomerId.HasValue)
                    partyName = await _db.Customers.AsNoTracking().Where(c => c.Id == voucher.CustomerId.Value).Select(c => c.FullName).FirstOrDefaultAsync();
                if (string.IsNullOrWhiteSpace(partyName) && voucher.FromAccountId > 0)
                    partyName = await _db.Accounts.AsNoTracking().Where(a => a.Id == voucher.FromAccountId).Select(a => a.NameAr).FirstOrDefaultAsync();

                var actorName = User.FindFirstValue(ClaimTypes.Name) ?? User.FindFirstValue("FullName") ?? "مستخدم";
                var partyAr = !string.IsNullOrWhiteSpace(partyName) ? $"من: {partyName} • " : "";
                var descAr = !string.IsNullOrWhiteSpace(voucher.Description) ? $" • البيان: {voucher.Description}" : "";
                await notifySvc.SendAsync(
                    null,
                    $"💵 سند قبض جديد #{voucher.VoucherNumber}",
                    $"💵 New Receipt Voucher #{voucher.VoucherNumber}",
                    $"{partyAr}المبلغ: {voucher.Amount:N2} ج.م • بواسطة: {actorName}{descAr}",
                    $"Amount: {voucher.Amount:N2} EGP • From: {partyName ?? "Account"} • By: {actorName}",
                    "Financial",
                    voucher.OrderId);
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
    public async Task<IActionResult> Update(int id, [FromBody] UpdateReceiptVoucherDto dto)
    {
        if (dto.FeeAmount < 0)
            return BadRequest("عمولة التحويل لا يمكن أن تكون سالبة.");
        if (dto.FeeAmount > 0 && dto.FeeAmount >= dto.Amount)
            return BadRequest("عمولة التحويل لا يمكن أن تساوي أو تتجاوز إجمالي مبلغ السند.");

        var voucher = await _db.ReceiptVouchers.Include(v => v.FromAccount).FirstOrDefaultAsync(v => v.Id == id);
        if (voucher == null) return NotFound();

        var oldVoucher = await _db.ReceiptVouchers.AsNoTracking().FirstOrDefaultAsync(v => v.Id == id);

        var entry = await _db.JournalEntries.Include(e => e.Lines)
            .FirstOrDefaultAsync(e => e.Type == JournalEntryType.ReceiptVoucher && e.Reference == voucher.VoucherNumber);
        
        if (entry != null && entry.Status == JournalEntryStatus.Posted && (!User.IsInRole("SuperAdmin") && !User.IsInRole("Admin")))
            return BadRequest(_t.Get("Accounting.ReceiptVoucher.CannotEditPosted"));

        var oldAmount = voucher.Amount;
        var oldFromAccountId = voucher.FromAccountId;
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

        voucher.VoucherDate = vDate;
        voucher.Amount = dto.Amount;
        voucher.CashAccountId = dto.CashAccountId;
        voucher.FromAccountId = dto.FromAccountId;
        voucher.CustomerId = dto.CustomerId;
        voucher.EmployeeId = dto.EmployeeId;
        voucher.PaymentMethod = dto.PaymentMethod;
        voucher.Reference = dto.Reference;
        voucher.Description = dto.Description;
        voucher.AttachmentUrl = dto.AttachmentUrl;
        voucher.AttachmentPublicId = dto.AttachmentPublicId;
        voucher.CostCenter = (OrderSource?)resolvedCostCenter;
        voucher.BranchId = resolvedBranchId;
        voucher.FeeAmount = dto.FeeAmount;
        voucher.FeeAccountId = dto.FeeAmount > 0 ? dto.FeeAccountId : null;
        voucher.UpdatedAt = TimeHelper.GetEgyptTime();

        decimal voucherDelta = 0m;
        if (voucher.OrderId.HasValue)
        {
            var order = await _db.Orders.FindAsync(voucher.OrderId.Value);
            if (order != null)
            {
                var oldOrderPaid = order.PaidAmount;
                order.PaidAmount = Math.Max(0m, (order.PaidAmount - oldAmount) + voucher.Amount);
                order.PaymentStatus = order.PaidAmount >= order.TotalAmount - 0.01m
                    ? PaymentStatus.Paid
                    : (order.PaidAmount > 0.01m ? PaymentStatus.PartiallyPaid : PaymentStatus.Pending);
                order.UpdatedAt = TimeHelper.GetEgyptTime();
                voucherDelta = order.PaidAmount - oldOrderPaid;
            }
        }

        if (entry != null) {
            entry.EntryDate = voucher.VoucherDate; 
            entry.Description = voucher.Description; 
            entry.UpdatedAt = TimeHelper.GetEgyptTime();
            _db.JournalLines.RemoveRange(entry.Lines);

            var fromAccName = voucher.FromAccountId == oldFromAccountId
                ? (voucher.FromAccount?.NameAr ?? "")
                : (await _db.Accounts.Where(a => a.Id == voucher.FromAccountId).Select(a => a.NameAr).FirstOrDefaultAsync() ?? "");

            var feeAmt = voucher.FeeAmount > 0 ? voucher.FeeAmount : 0m;
            var netCash = Math.Max(0m, voucher.Amount - feeAmt);
            if (netCash > 0)
            {
                entry.Lines.Add(new JournalLine { 
                    AccountId = voucher.CashAccountId, 
                    Debit = netCash, 
                    Credit = 0, 
                    Description = _t.Get("Accounting.ReceiptVoucher.UpdateLog", voucher.VoucherNumber),
                    CustomerId = null, // CustomerId belongs on Receivable line only, not Cash/Wallet
                    EmployeeId = voucher.EmployeeId,
                    CostCenter = voucher.CostCenter,
                    BranchId = voucher.BranchId
                });
            }
            if (feeAmt > 0)
            {
                var feeAccId = await _accounting.ResolveBankCommissionAccountIdAsync(voucher.FeeAccountId);
                entry.Lines.Add(new JournalLine {
                    AccountId = feeAccId,
                    Debit = feeAmt,
                    Credit = 0,
                    Description = $"عمولة تحصيل إلكتروني - سند قبض #{voucher.VoucherNumber}",
                    CustomerId = null,
                    EmployeeId = voucher.EmployeeId,
                    CostCenter = voucher.CostCenter,
                    BranchId = voucher.BranchId
                });
            }
            entry.Lines.Add(new JournalLine { 
                AccountId = voucher.FromAccountId, 
                Debit = 0, 
                Credit = voucher.Amount, 
                Description = _t.Get("Accounting.FromAccountDesc", fromAccName),
                CustomerId = voucher.CustomerId,
                EmployeeId = voucher.EmployeeId,
                CostCenter = voucher.CostCenter,
                BranchId = voucher.BranchId
            });
        }

        await _db.SaveChangesAsync();
        try { BackgroundJob.Enqueue<IAccountingService>(a => a.SyncEntityBalancesAsync()); } catch { /* non-critical */ }

        if (voucher.OrderId.HasValue && voucherDelta > 0.01m)
        {
            var scopeFactory = HttpContext?.RequestServices.GetService<IServiceScopeFactory>();
            var logger = HttpContext?.RequestServices.GetService<ILogger<ReceiptVouchersController>>();
            if (scopeFactory != null)
            {
                WhatsAppSecretHelper.EnqueueOrderPaymentWhatsAppAsync(
                    scopeFactory, logger, voucher.OrderId.Value, voucherDelta, voucher.PaymentMethod.ToString());
            }
        }
        
        try { await _audit.LogChangeAsync<ReceiptVoucher>("UpdateReceiptVoucher", "ReceiptVoucher", id.ToString(), oldVoucher, voucher, User.FindFirstValue(ClaimTypes.NameIdentifier), User.FindFirstValue(ClaimTypes.Name)); } catch { }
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
                    $"تعديل سند قبض #{voucher.VoucherNumber}",
                    $"Receipt Voucher Edited #{voucher.VoucherNumber}",
                    $"قام {actor} بتعديل سند القبض #{voucher.VoucherNumber} ({amtPartAr}{feePartAr}).",
                    $"{actor} edited receipt voucher #{voucher.VoucherNumber} ({amtPartEn}{feePartEn}).",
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
        var voucher = await _db.ReceiptVouchers.FindAsync(id);
        if (voucher == null) return NotFound();

        var linkedInstallment = await _db.InstallmentPayments.AnyAsync(ip => ip.ReceiptVoucherId == id);
        if (linkedInstallment)
        {
            return BadRequest(new { message = "لا يمكن حذف هذا السند لأنه مرتبط بسداد قسط. يرجى إلغاء السداد من صفحة الأقساط بدلاً من ذلك." });
        }

        var entry = await _db.JournalEntries.Include(e => e.Lines).FirstOrDefaultAsync(e => e.Type == JournalEntryType.ReceiptVoucher && e.Reference == voucher.VoucherNumber);
        
        if (entry != null && entry.Status == JournalEntryStatus.Posted && (!User.IsInRole("SuperAdmin") && !User.IsInRole("Admin"))) {
            await _accounting.ReverseEntryAsync(entry.Id, _t.Get("Accounting.ReceiptVoucher.ReverseLog"));
            return Ok(new { message = _t.Get("Accounting.ReceiptVoucher.ReverseSuccess") });
        }

        if (voucher.OrderId.HasValue)
        {
            var linkedOrder = await _db.Orders.FindAsync(voucher.OrderId.Value);
            if (linkedOrder != null)
            {
                linkedOrder.PaidAmount = Math.Max(0m, linkedOrder.PaidAmount - voucher.Amount);
                linkedOrder.PaymentStatus = linkedOrder.PaidAmount >= linkedOrder.TotalAmount - 0.01m
                    ? PaymentStatus.Paid
                    : (linkedOrder.PaidAmount > 0.01m ? PaymentStatus.PartiallyPaid : PaymentStatus.Pending);
                linkedOrder.UpdatedAt = TimeHelper.GetEgyptTime();
            }
        }

        _db.ReceiptVouchers.Remove(voucher);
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
        
        var vNo = voucher.VoucherNumber;
        try { await _audit.LogChangeAsync<ReceiptVoucher>("DeleteReceiptVoucher", "ReceiptVoucher", id.ToString(), voucher, null, User.FindFirstValue(ClaimTypes.NameIdentifier), User.FindFirstValue(ClaimTypes.Name)); } catch { }
        await EditNotificationHelper.TryNotifyAsync(HttpContext, User, $"حذف سند قبض #{voucher.VoucherNumber}", $"Receipt Voucher Deleted #{voucher.VoucherNumber}", $"حذف سند القبض #{voucher.VoucherNumber} (المبلغ: {voucher.Amount:N2} ج.م)", $"deleted receipt voucher #{voucher.VoucherNumber} (Amount: {voucher.Amount:N2})", null, "/admin/accounting?tab=receipt");

        return NoContent();
    }
}
