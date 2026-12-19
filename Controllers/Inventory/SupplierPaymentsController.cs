using System.Security.Claims;
using Sportive.API.Attributes;
using Sportive.API.Utils;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Sportive.API.Data;
using Sportive.API.DTOs;
using Sportive.API.Models;
using Sportive.API.Services;

using Sportive.API.Interfaces;

namespace Sportive.API.Controllers;

[ApiController]
[Route("api/[controller]")]
[RequirePermission(ModuleKeys.SupplierVouchers)]
public class SupplierPaymentsController : ControllerBase
{
    private readonly AppDbContext _db;
    private readonly IAccountingService _accounting;
    private readonly SequenceService _seq;
    private readonly ILogger<SupplierPaymentsController> _logger;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ITranslator _t;
    private readonly IAuditService _audit;

    public SupplierPaymentsController(AppDbContext db, IAccountingService accounting, SequenceService seq, ILogger<SupplierPaymentsController> logger, IServiceScopeFactory scopeFactory, ITranslator t, IAuditService audit)
    {
        _db = db;
        _accounting = accounting;
        _seq = seq;
        _logger = logger;
        _scopeFactory = scopeFactory;
        _t = t;
        _audit = audit;
    }

    [HttpGet]
    public async Task<IActionResult> GetAll(
        [FromQuery] int? supplierId = null,
        [FromQuery] int? purchaseInvoiceId = null,
        [FromQuery] DateTime? fromDate = null,
        [FromQuery] DateTime? toDate = null,
        [FromQuery] string? search = null,
        [FromQuery] int page = 1, [FromQuery] int pageSize = 20)
    {
        var q = _db.SupplierPayments
            .AsNoTracking()
            .Include(p => p.Supplier)
            .Include(p => p.Invoice)
            .AsQueryable();

        if (supplierId.HasValue) q = q.Where(p => p.SupplierId == supplierId.Value);
        if (purchaseInvoiceId.HasValue) q = q.Where(p => p.PurchaseInvoiceId == purchaseInvoiceId.Value);
        if (fromDate.HasValue) q = q.Where(p => p.PaymentDate >= fromDate.Value);
        if (toDate.HasValue) q = q.Where(p => p.PaymentDate <= toDate.Value.Date.AddDays(1).AddTicks(-1));

        if (!string.IsNullOrWhiteSpace(search))
        {
            var searchLower = search.Trim().ToLower();
            q = q.Where(p => 
                p.PaymentNumber.ToLower().Contains(searchLower) ||
                p.Supplier.Name.ToLower().Contains(searchLower) ||
                (p.Invoice != null && p.Invoice.InvoiceNumber.ToLower().Contains(searchLower)) ||
                (p.AccountName != null && p.AccountName.ToLower().Contains(searchLower)) ||
                (p.Notes != null && p.Notes.ToLower().Contains(searchLower)) ||
                (p.ReferenceNumber != null && p.ReferenceNumber.ToLower().Contains(searchLower))
            );
        }

        var pQueryDto = q.Select(p => new SupplierPaymentSummaryDto(
            p.Id, p.PaymentNumber, p.Supplier.Name, 
            p.Invoice != null ? p.Invoice.InvoiceNumber : null,
            p.PaymentDate, p.Amount, p.PaymentMethod.ToString(), p.AccountName, p.Notes,
            p.AttachmentUrl, p.AttachmentPublicId,
            p.CostCenter,
            p.CostCenter == OrderSource.Website ? _t.Get("SupplierPayments.Website") : (p.CostCenter == OrderSource.POS ? _t.Get("SupplierPayments.POS") : _t.Get("SupplierPayments.General")),
            p.SupplierId,
            p.PurchaseInvoiceId,
            p.CashAccountId,
            p.ReferenceNumber
        ));

        // Include manual journal entries & direct payment vouchers affecting suppliers (حساب الموردين مدين)
        var jLinesQ = _db.JournalLines
            .AsNoTracking()
            .Include(l => l.Supplier)
            .Include(l => l.Account)
            .Include(l => l.JournalEntry)
                .ThenInclude(e => e.Lines)
                    .ThenInclude(other => other.Account)
            .Where(l => l.SupplierId != null && l.Debit > 0 && 
                (l.JournalEntry.Type == JournalEntryType.Manual || l.JournalEntry.Type == JournalEntryType.PaymentVoucher) &&
                !_db.SupplierPayments.Any(sp => sp.PaymentNumber == l.JournalEntry.Reference) && (
                    l.AccountId == l.Supplier!.MainAccountId ||
                    (l.Supplier!.MainAccountId == null && l.Account.Code != null && l.Account.Code.StartsWith("2101")) ||
                    (l.Account.Code != null && l.Account.Code.StartsWith("2101"))
                ));

        if (supplierId.HasValue) jLinesQ = jLinesQ.Where(l => l.SupplierId == supplierId.Value);
        if (purchaseInvoiceId.HasValue) jLinesQ = jLinesQ.Where(l => l.PurchaseInvoiceId == purchaseInvoiceId.Value);
        if (fromDate.HasValue) jLinesQ = jLinesQ.Where(l => l.JournalEntry.EntryDate >= fromDate.Value);
        if (toDate.HasValue) jLinesQ = jLinesQ.Where(l => l.JournalEntry.EntryDate <= toDate.Value.Date.AddDays(1).AddTicks(-1));

        if (!string.IsNullOrWhiteSpace(search))
        {
            var searchLower = search.Trim().ToLower();
            jLinesQ = jLinesQ.Where(l => 
                l.JournalEntry.EntryNumber.ToLower().Contains(searchLower) ||
                l.Supplier!.Name.ToLower().Contains(searchLower) ||
                (l.PurchaseInvoice != null && l.PurchaseInvoice.InvoiceNumber.ToLower().Contains(searchLower)) ||
                (l.Account.NameAr != null && l.Account.NameAr.ToLower().Contains(searchLower)) ||
                (l.Description != null && l.Description.ToLower().Contains(searchLower)) ||
                (l.JournalEntry.Description != null && l.JournalEntry.Description.ToLower().Contains(searchLower)) ||
                (l.JournalEntry.Reference != null && l.JournalEntry.Reference.ToLower().Contains(searchLower))
            );
        }

        var jQuery = jLinesQ.Select(l => new SupplierPaymentSummaryDto(
            -l.Id, 
            l.JournalEntry.Reference ?? l.JournalEntry.EntryNumber, 
            l.Supplier!.Name, 
            l.PurchaseInvoice != null ? l.PurchaseInvoice.InvoiceNumber : null,
            l.JournalEntry.EntryDate, 
            l.Debit, 
            (l.JournalEntry.Reference != null && l.JournalEntry.Reference.StartsWith("SETT")) || (l.JournalEntry.Description != null && l.JournalEntry.Description.Contains("مقاصة")) 
                ? "Settlement" 
                : (l.JournalEntry.Type == JournalEntryType.PaymentVoucher || (l.JournalEntry.Reference != null && l.JournalEntry.Reference.StartsWith("PV-")) ? "PaymentVoucher" : "Manual"), 
            l.JournalEntry.Lines.Where(o => o.Credit > 0 && o.Id != l.Id).Select(o => o.Account.NameAr).FirstOrDefault() ?? l.Account.NameAr, 
            l.Description ?? l.JournalEntry.Description,
            l.JournalEntry.AttachmentUrl, 
            l.JournalEntry.AttachmentPublicId,
            l.JournalEntry.CostCenter,
            l.JournalEntry.CostCenter == OrderSource.Website ? _t.Get("SupplierPayments.Website") : (l.JournalEntry.CostCenter == OrderSource.POS ? _t.Get("SupplierPayments.POS") : _t.Get("SupplierPayments.General")),
            l.SupplierId,
            l.PurchaseInvoiceId,
            null,
            l.JournalEntry.Reference
        ));

        var allP = await pQueryDto.ToListAsync();
        var allJ = await jQuery.ToListAsync();

        var combined = allP.Concat(allJ).OrderByDescending(x => x.PaymentDate).ToList();
        var totalCount = combined.Count;
        var totalVolume = combined.Sum(x => x.Amount);
        var itemsList = combined.Skip((page - 1) * pageSize).Take(pageSize).ToList();

        return Ok(new PaginatedResult<SupplierPaymentSummaryDto>(
            itemsList, 
            totalCount, 
            page, 
            pageSize,
            (int)Math.Ceiling((double)totalCount / pageSize),
            totalVolume,
            null,
            null,
            totalCount
        ));
    }

    [HttpGet("{id}")]
    public async Task<IActionResult> GetById(int id)
    {
        if (id < 0)
        {
            var lineId = -id;
            var l = await _db.JournalLines
                .Include(x => x.JournalEntry)
                    .ThenInclude(e => e.Lines)
                        .ThenInclude(other => other.Account)
                .Include(x => x.Supplier)
                .Include(x => x.Account)
                .Include(x => x.PurchaseInvoice)
                .FirstOrDefaultAsync(x => x.Id == lineId);

            if (l == null) return NotFound();

            return Ok(new SupplierPaymentSummaryDto(
                -l.Id, 
                l.JournalEntry.Reference ?? l.JournalEntry.EntryNumber, 
                l.Supplier?.Name ?? "", 
                l.PurchaseInvoice != null ? l.PurchaseInvoice.InvoiceNumber : null,
                l.JournalEntry.EntryDate, 
                l.Debit, 
                (l.JournalEntry.Reference != null && l.JournalEntry.Reference.StartsWith("SETT")) || (l.JournalEntry.Description != null && l.JournalEntry.Description.Contains("مقاصة")) 
                    ? "Settlement" 
                    : (l.JournalEntry.Type == JournalEntryType.PaymentVoucher || (l.JournalEntry.Reference != null && l.JournalEntry.Reference.StartsWith("PV-")) ? "PaymentVoucher" : "Manual"), 
                l.JournalEntry.Lines.Where(o => o.Credit > 0 && o.Id != l.Id).Select(o => o.Account.NameAr).FirstOrDefault() ?? l.Account.NameAr, 
                l.Description ?? l.JournalEntry.Description,
                l.JournalEntry.AttachmentUrl, 
                l.JournalEntry.AttachmentPublicId,
                l.JournalEntry.CostCenter,
                l.JournalEntry.CostCenter == OrderSource.Website ? _t.Get("SupplierPayments.Website") : (l.JournalEntry.CostCenter == OrderSource.POS ? _t.Get("SupplierPayments.POS") : _t.Get("SupplierPayments.General")),
                l.SupplierId,
                l.PurchaseInvoiceId,
                null,
                l.JournalEntry.Reference
            ));
        }

        var p = await _db.SupplierPayments
            .Include(p => p.Supplier)
            .Include(p => p.Invoice)
            .FirstOrDefaultAsync(x => x.Id == id);

        if (p == null) return NotFound();

        return Ok(new SupplierPaymentSummaryDto(
            p.Id, p.PaymentNumber, p.Supplier.Name, 
            p.Invoice != null ? p.Invoice.InvoiceNumber : null,
            p.PaymentDate, p.Amount, p.PaymentMethod.ToString(), p.AccountName, p.Notes,
            p.AttachmentUrl, p.AttachmentPublicId,
            p.CostCenter,
            p.CostCenter == OrderSource.Website ? _t.Get("SupplierPayments.Website") : (p.CostCenter == OrderSource.POS ? _t.Get("SupplierPayments.POS") : _t.Get("SupplierPayments.General")),
            p.SupplierId,
            p.PurchaseInvoiceId,
            p.CashAccountId,
            p.ReferenceNumber
        ));
    }

    [HttpPost]
    public async Task<IActionResult> Create([FromBody] CreateSupplierPaymentDto dto)
    {
        if (dto.Amount <= 0) return BadRequest(new { message = _t.Get("SupplierPayments.AmountGreaterThanZero") });

        var supplier = await _db.Suppliers.FirstOrDefaultAsync(s => s.Id == dto.SupplierId);
        if (supplier == null)
            return BadRequest(new { message = _t.Get("SupplierPayments.SupplierNotFound", dto.SupplierId.ToString()) });

        PurchaseInvoice? invoice = null;
        if (dto.PurchaseInvoiceId.HasValue && dto.PurchaseInvoiceId > 0)
        {
            invoice = await _db.PurchaseInvoices.FirstOrDefaultAsync(i => i.Id == dto.PurchaseInvoiceId.Value);
            if (invoice == null) return BadRequest(new { message = _t.Get("SupplierPayments.InvoiceNotFound") });
        }

        var pNo = await _seq.NextAsync("SP");

        var payment = new SupplierPayment
        {
            PaymentNumber = pNo,
            SupplierId = dto.SupplierId,
            PurchaseInvoiceId = (dto.PurchaseInvoiceId > 0) ? dto.PurchaseInvoiceId : null,
            Amount = dto.Amount,
            PaymentDate = TimeHelper.ResolveBusinessDateTime(dto.PaymentDate),
            PaymentMethod = dto.PaymentMethod,
            AccountName = dto.AccountName,
            CashAccountId = (dto.CashAccountId > 0) ? dto.CashAccountId : null,
            Notes = dto.Notes ?? _t.Get("SupplierPayments.PaymentDescription", supplier.Name),
            ReferenceNumber = dto.ReferenceNumber,
            CreatedByUserId = User.FindFirst(ClaimTypes.NameIdentifier)?.Value,
            AttachmentUrl = dto.AttachmentUrl,
            AttachmentPublicId = dto.AttachmentPublicId,
            CreatedAt = TimeHelper.GetEgyptTime(),
            CostCenter = dto.CostCenter
        };

        _db.SupplierPayments.Add(payment);

        if (invoice != null)
        {
            var remaining = invoice.TotalAmount - invoice.PaidAmount - invoice.ReturnedAmount;
            if (dto.Amount > remaining + 0.1m)
            {
                return BadRequest(new { message = _t.Get("SupplierPayments.AmountExceedsDebt", dto.Amount.ToString(), remaining.ToString()) });
            }
            invoice.PaidAmount += dto.Amount;
            var netTotal = invoice.TotalAmount - invoice.ReturnedAmount;
            invoice.Status = invoice.PaidAmount >= netTotal - 0.1m ? PurchaseInvoiceStatus.Paid : PurchaseInvoiceStatus.PartPaid;
        }

        // Update Supplier Balance
        supplier.TotalPaid += dto.Amount;

        await _db.SaveChangesAsync();

        // ðŸ’¡ Ensure accounting sync gets the correct ID
        _ = PostSupplierPaymentWithRetryAsync(payment.Id, pNo);
        
        try { await _audit.LogAsync("CreateSupplierPayment", "SupplierPayment", payment.Id.ToString(), $"Created supplier payment {payment.PaymentNumber} for {payment.Amount}", User.FindFirstValue(ClaimTypes.NameIdentifier), User.FindFirstValue(ClaimTypes.Name)); } catch { }

        try
        {
            var notifySvc = HttpContext?.RequestServices.GetService<INotificationService>();
            if (notifySvc != null)
            {
                var actorId = User.FindFirstValue(ClaimTypes.NameIdentifier);
                var actor = User.FindFirstValue(ClaimTypes.Name) ?? "مستخدم";
                await notifySvc.SendAsync(null,
                    $"💳 دفعة سداد لمورد #{payment.PaymentNumber}",
                    $"💳 Supplier Payment #{payment.PaymentNumber}",
                    $"المورد: {supplier.Name} • المبلغ: {payment.Amount:N2} • بواسطة: {actor}",
                    $"Supplier: {supplier.Name} • Amount: {payment.Amount:N2} • By: {actor}",
                    "Financial", null, link: "/admin/purchases/invoices", excludeUserId: actorId);
            }
        }
        catch { }

        return CreatedAtAction(nameof(GetById), new { id = payment.Id }, new SupplierPaymentSummaryDto(
            payment.Id, payment.PaymentNumber, supplier.Name,
            invoice?.InvoiceNumber,
            payment.PaymentDate, payment.Amount, payment.PaymentMethod.ToString(),
            payment.AccountName, payment.Notes,
            payment.AttachmentUrl, payment.AttachmentPublicId,
            payment.CostCenter,
            payment.CostCenter == OrderSource.Website ? _t.Get("SupplierPayments.Website") : (payment.CostCenter == OrderSource.POS ? _t.Get("SupplierPayments.POS") : _t.Get("SupplierPayments.General")),
            payment.SupplierId,
            payment.PurchaseInvoiceId,
            payment.CashAccountId,
            payment.ReferenceNumber
        ));
    }

    [HttpPut("{id}")]
    [RequirePermission(ModuleKeys.SupplierVouchers, requireEdit: true)]
    public async Task<IActionResult> Update(int id, [FromBody] CreateSupplierPaymentDto dto)
    {
        if (dto.Amount <= 0) return BadRequest(new { message = _t.Get("SupplierPayments.AmountGreaterThanZero") });

        var payment = await _db.SupplierPayments
            .Include(p => p.Supplier)
            .Include(p => p.Invoice)
            .FirstOrDefaultAsync(x => x.Id == id);

        if (payment == null) return NotFound();

        decimal oldAmount = payment.Amount;

        // 1. Reverse old supplier total paid
        payment.Supplier.TotalPaid -= oldAmount;

        // 2. Reverse old invoice paid amount
        if (payment.Invoice != null)
        {
            payment.Invoice.PaidAmount -= oldAmount;
            var oldNetTotal = payment.Invoice.TotalAmount - payment.Invoice.ReturnedAmount;
            if (payment.Invoice.PaidAmount <= 0) 
                payment.Invoice.Status = PurchaseInvoiceStatus.Received;
            else 
                payment.Invoice.Status = payment.Invoice.PaidAmount >= oldNetTotal - 0.1m ? PurchaseInvoiceStatus.Paid : PurchaseInvoiceStatus.PartPaid;
        }

        // 3. Load new Supplier if changed
        var newSupplier = payment.Supplier;
        if (payment.SupplierId != dto.SupplierId)
        {
            newSupplier = await _db.Suppliers.FirstOrDefaultAsync(s => s.Id == dto.SupplierId);
            if (newSupplier == null)
                return BadRequest(new { message = _t.Get("SupplierPayments.SupplierNotFound", dto.SupplierId.ToString()) });
        }

        // 4. Load new Invoice if changed or added
        PurchaseInvoice? newInvoice = null;
        if (dto.PurchaseInvoiceId.HasValue && dto.PurchaseInvoiceId > 0)
        {
            if (payment.PurchaseInvoiceId == dto.PurchaseInvoiceId.Value)
            {
                newInvoice = payment.Invoice;
            }
            else
            {
                newInvoice = await _db.PurchaseInvoices.FirstOrDefaultAsync(i => i.Id == dto.PurchaseInvoiceId.Value);
                if (newInvoice == null) return BadRequest(new { message = _t.Get("SupplierPayments.InvoiceNotFound") });
            }
        }

        // 5. Validate new Amount against remaining invoice debt
        if (newInvoice != null)
        {
            var remaining = newInvoice.TotalAmount - newInvoice.PaidAmount - newInvoice.ReturnedAmount;
            if (dto.Amount > remaining + 0.1m)
            {
                return BadRequest(new { message = _t.Get("SupplierPayments.AmountExceedsDebt", dto.Amount.ToString(), remaining.ToString()) });
            }
            newInvoice.PaidAmount += dto.Amount;
            var netTotal = newInvoice.TotalAmount - newInvoice.ReturnedAmount;
            newInvoice.Status = newInvoice.PaidAmount >= netTotal - 0.1m ? PurchaseInvoiceStatus.Paid : PurchaseInvoiceStatus.PartPaid;
        }

        // 6. Update Supplier Balance
        newSupplier.TotalPaid += dto.Amount;

        // 7. Update payment properties
        payment.SupplierId = dto.SupplierId;
        payment.Supplier = newSupplier;
        payment.PurchaseInvoiceId = (dto.PurchaseInvoiceId > 0) ? dto.PurchaseInvoiceId : null;
        payment.Invoice = newInvoice;
        payment.Amount = dto.Amount;
        payment.PaymentDate = TimeHelper.ResolveBusinessDateTime(dto.PaymentDate);
        payment.PaymentMethod = dto.PaymentMethod;
        payment.AccountName = dto.AccountName;
        payment.CashAccountId = (dto.CashAccountId > 0) ? dto.CashAccountId : null;
        payment.Notes = dto.Notes ?? _t.Get("SupplierPayments.PaymentDescription", newSupplier.Name);
        payment.ReferenceNumber = dto.ReferenceNumber;
        payment.AttachmentUrl = dto.AttachmentUrl;
        payment.AttachmentPublicId = dto.AttachmentPublicId;
        payment.CostCenter = dto.CostCenter;

        // 8. Delete old Journal Entry
        var entry = await _db.JournalEntries.FirstOrDefaultAsync(e => 
            e.Type == JournalEntryType.PaymentVoucher && 
            e.Reference != null &&
            e.Reference.Trim().ToLower() == payment.PaymentNumber.Trim().ToLower());
        
        if (entry != null)
        {
            _db.JournalEntries.Remove(entry);
        }

        await _db.SaveChangesAsync();

        // 9. Post updated Journal Entry
        _ = PostSupplierPaymentWithRetryAsync(payment.Id, payment.PaymentNumber);
        
        try { await _audit.LogAsync("UpdateSupplierPayment", "SupplierPayment", id.ToString(), $"Updated supplier payment {payment.PaymentNumber}", User.FindFirstValue(ClaimTypes.NameIdentifier), User.FindFirstValue(ClaimTypes.Name)); } catch { }
        await EditNotificationHelper.TryNotifyAsync(HttpContext, User, $"تعديل دفعة مورد #{payment.PaymentNumber}", $"Supplier Payment Edited #{payment.PaymentNumber}", $"تعديل دفعة المورد #{payment.PaymentNumber}", $"edited supplier payment #{payment.PaymentNumber}", null, "/admin/purchases");

        return Ok(new SupplierPaymentSummaryDto(
            payment.Id, payment.PaymentNumber, newSupplier.Name,
            newInvoice?.InvoiceNumber,
            payment.PaymentDate, payment.Amount, payment.PaymentMethod.ToString(),
            payment.AccountName, payment.Notes,
            payment.AttachmentUrl, payment.AttachmentPublicId,
            payment.CostCenter,
            payment.CostCenter == OrderSource.Website ? _t.Get("SupplierPayments.Website") : (payment.CostCenter == OrderSource.POS ? _t.Get("SupplierPayments.POS") : _t.Get("SupplierPayments.General")),
            payment.SupplierId,
            payment.PurchaseInvoiceId,
            payment.CashAccountId,
            payment.ReferenceNumber
        ));
    }

    [HttpDelete("{id}")]
    [RequirePermission(ModuleKeys.SupplierVouchers, requireEdit: true)]
    public async Task<IActionResult> Delete(int id)
    {
        if (id < 0)
        {
            var lineId = -id;
            var l = await _db.JournalLines.Include(x => x.JournalEntry).FirstOrDefaultAsync(x => x.Id == lineId);
            if (l == null) return NotFound();

            var pv = await _db.PaymentVouchers.FirstOrDefaultAsync(v => v.JournalEntryId == l.JournalEntryId || (l.JournalEntry.Reference != null && v.VoucherNumber == l.JournalEntry.Reference));
            if (pv != null)
            {
                if (pv.SupplierId.HasValue && pv.SupplierId.Value > 0)
                {
                    var supplier = await _db.Suppliers.FindAsync(pv.SupplierId.Value);
                    if (supplier != null) supplier.TotalPaid -= pv.Amount;
                }
                if (pv.PurchaseInvoiceId.HasValue && pv.PurchaseInvoiceId.Value > 0)
                {
                    var inv = await _db.PurchaseInvoices.FindAsync(pv.PurchaseInvoiceId.Value);
                    if (inv != null)
                    {
                        inv.PaidAmount -= pv.Amount;
                        if (inv.PaidAmount <= 0) inv.Status = PurchaseInvoiceStatus.Received;
                        else if (inv.PaidAmount < inv.TotalAmount) inv.Status = PurchaseInvoiceStatus.PartPaid;
                    }
                }
                _db.PaymentVouchers.Remove(pv);
            }
            else if (l.SupplierId.HasValue && l.Debit > 0)
            {
                var supplier = await _db.Suppliers.FindAsync(l.SupplierId.Value);
                if (supplier != null) supplier.TotalPaid -= l.Debit;
            }

            _db.JournalEntries.Remove(l.JournalEntry);
            await _db.SaveChangesAsync();
            return NoContent();
        }

        var p = await _db.SupplierPayments
            .Include(p => p.Supplier)
            .Include(p => p.Invoice)
            .FirstOrDefaultAsync(x => x.Id == id);

        if (p == null) return NotFound();

        // Reverse balances
        p.Supplier.TotalPaid -= p.Amount;
        if (p.Invoice != null)
        {
            p.Invoice.PaidAmount -= p.Amount;
            if (p.Invoice.PaidAmount <= 0) p.Invoice.Status = PurchaseInvoiceStatus.Received;
            else if (p.Invoice.PaidAmount < p.Invoice.TotalAmount) p.Invoice.Status = PurchaseInvoiceStatus.PartPaid;
        }

        // Search and delete linked Journal Entries
        var entry = await _db.JournalEntries.FirstOrDefaultAsync(e => 
            e.Type == JournalEntryType.PaymentVoucher && 
            e.Reference != null &&
            e.Reference.Trim().ToLower() == p.PaymentNumber.Trim().ToLower());
        
        if (entry != null)
        {
            _db.JournalEntries.Remove(entry);
        }

        _db.SupplierPayments.Remove(p);

        await _db.SaveChangesAsync();
        
        var pNo = p.PaymentNumber;
        try { await _audit.LogAsync("DeleteSupplierPayment", "SupplierPayment", id.ToString(), $"Deleted supplier payment {pNo}", User.FindFirstValue(ClaimTypes.NameIdentifier), User.FindFirstValue(ClaimTypes.Name)); } catch { }

        return NoContent();
    }

    private async Task PostSupplierPaymentWithRetryAsync(int paymentId, string paymentNumber)
    {
        var tenantContextCurrent = HttpContext.RequestServices.GetRequiredService<Sportive.API.Interfaces.ITenantContext>();
        var tenant = tenantContextCurrent.CurrentTenant;
        
        _ = Task.Run(async () =>
        {
            const int maxAttempts = 3;
            for (int attempt = 1; attempt <= maxAttempts; attempt++)
            {
                try
                {
                    using var scope = _scopeFactory.CreateScope();
                    if (tenant != null) scope.ServiceProvider.GetRequiredService<Sportive.API.Interfaces.ITenantContext>().SetTenant(tenant);
                    
                    var accounting = scope.ServiceProvider.GetRequiredService<IAccountingService>();
                    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                    var payment = await db.SupplierPayments.FirstAsync(p => p.Id == paymentId);
                    await accounting.PostSupplierPaymentAsync(payment);
                    return;
                }
                catch (Exception ex) when (attempt < maxAttempts)
                {
                    _logger.LogWarning(ex,
                        "[Accounting] Supplier payment journal attempt {Attempt}/{Max} failed for {Number}. Retrying...",
                        attempt, maxAttempts, paymentNumber);
                    await Task.Delay(TimeSpan.FromSeconds(Math.Pow(2, attempt)));
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex,
                        "[Accounting] Supplier payment journal permanently failed for {Number} after {Max} attempts.",
                        paymentNumber, maxAttempts);
                }
            }
        });
    }

    [HttpPatch("{id}/link-invoice")]
    [HttpPost("{id}/link-invoice")]
    [RequirePermission(ModuleKeys.SupplierVouchers, requireEdit: true)]
    public async Task<IActionResult> LinkInvoice(int id, [FromBody] LinkInvoiceDto dto)
    {
        if (id < 0)
        {
            var lineId = -id;
            var line = await _db.JournalLines.Include(l => l.JournalEntry).FirstOrDefaultAsync(l => l.Id == lineId);
            if (line == null) return NotFound();
            if (line.PurchaseInvoiceId.HasValue) return BadRequest(new { message = "هذا القيد مرتبط بالفعل بفاتورة." });

            var inv = await _db.PurchaseInvoices.FirstOrDefaultAsync(i => i.Id == dto.PurchaseInvoiceId && i.SupplierId == line.SupplierId);
            if (inv == null) return BadRequest(new { message = "الفاتورة غير موجودة أو لا تخص هذا المورد." });

            var rem = inv.TotalAmount - inv.PaidAmount - inv.ReturnedAmount;
            if (rem <= 0) return BadRequest(new { message = "هذه الفاتورة مسددة بالكامل." });

            if (line.Debit > rem)
            {
                var remainder = line.Debit - rem;

                // Create new JournalLine for the remainder balance
                var splitLine = new JournalLine
                {
                    JournalEntryId = line.JournalEntryId,
                    AccountId = line.AccountId,
                    Debit = remainder,
                    Credit = 0,
                    SupplierId = line.SupplierId,
                    CustomerId = line.CustomerId,
                    EmployeeId = line.EmployeeId,
                    CostCenter = line.CostCenter,
                    BranchId = line.BranchId,
                    PurchaseInvoiceId = null,
                    Description = (line.Description ?? "") + " (رصيد متبقي بعد الربط)"
                };
                _db.JournalLines.Add(splitLine);

                // Current line gets tied to the invoice with exact remaining amount
                line.Debit = rem;
                line.PurchaseInvoiceId = inv.Id;
                inv.PaidAmount += rem;
            }
            else
            {
                line.PurchaseInvoiceId = inv.Id;
                inv.PaidAmount += line.Debit;
            }

            if (line.JournalEntry != null && line.JournalEntry.PurchaseInvoiceId == null)
            {
                line.JournalEntry.PurchaseInvoiceId = inv.Id;
            }

            var netTotalLines = inv.TotalAmount - inv.ReturnedAmount;
            inv.Status = inv.PaidAmount >= netTotalLines - 0.01m ? PurchaseInvoiceStatus.Paid : PurchaseInvoiceStatus.PartPaid;
            
            await _db.SaveChangesAsync();
            await _accounting.SyncEntityBalancesAsync();
            return Ok(new { message = "تم ربط القيد اليدوي بالفاتورة وتجزئته بنجاح." });
        }

        var payment = await _db.SupplierPayments
            .Include(p => p.Supplier)
            .Include(p => p.Invoice)
            .FirstOrDefaultAsync(x => x.Id == id);

        if (payment == null) return NotFound();
        if (payment.PurchaseInvoiceId.HasValue) return BadRequest(new { message = "هذا السند مرتبط بالفعل بفاتورة." });

        var invoice = await _db.PurchaseInvoices.FirstOrDefaultAsync(i => i.Id == dto.PurchaseInvoiceId && i.SupplierId == payment.SupplierId);
        if (invoice == null) return BadRequest(new { message = "الفاتورة غير موجودة أو لا تخص هذا المورد." });

        var remaining = invoice.TotalAmount - invoice.PaidAmount - invoice.ReturnedAmount;
        if (remaining <= 0) return BadRequest(new { message = "هذه الفاتورة مسددة بالكامل." });

        var newlySplitAdvancePayments = new List<SupplierPayment>();

        // Always check if an existing JournalEntry exists for this payment
        var existingJE = await _db.JournalEntries
            .Include(e => e.Lines)
            .FirstOrDefaultAsync(e => e.Reference == payment.PaymentNumber && e.Type == JournalEntryType.PaymentVoucher);

        if (payment.Amount > remaining)
        {
            // Split the payment
            decimal remainder = payment.Amount - remaining;

            // The current payment takes the remaining amount of the invoice and gets linked
            payment.Amount = remaining;
            payment.PurchaseInvoiceId = invoice.Id;
            payment.Invoice = invoice;

            // Create new payment for the rest (keeps the advance nature)
            var newPNo = await _seq.NextAsync("SP");
            var splitPayment = new SupplierPayment
            {
                PaymentNumber = newPNo,
                SupplierId = payment.SupplierId,
                Amount = remainder,
                PaymentDate = payment.PaymentDate,
                PaymentMethod = payment.PaymentMethod,
                CashAccountId = payment.CashAccountId,
                AccountName = payment.AccountName,
                Notes = payment.Notes + " (رصيد متبقي بعد الربط)",
                CreatedAt = payment.CreatedAt,
                CostCenter = payment.CostCenter,
                AttachmentUrl = payment.AttachmentUrl,
                AttachmentPublicId = payment.AttachmentPublicId,
                CreatedByUserId = payment.CreatedByUserId,
                ReferenceNumber = payment.ReferenceNumber
            };
            _db.SupplierPayments.Add(splitPayment);

            if (existingJE != null)
            {
                // Update existing JE to reflect the linked portion
                existingJE.PurchaseInvoiceId = invoice.Id;
                foreach (var l in existingJE.Lines)
                {
                    if (l.Debit > 0) l.Debit = remaining;
                    if (l.Credit > 0) l.Credit = remaining;
                    l.PurchaseInvoiceId = invoice.Id;
                }

                // Create a split JE for the remainder without pulling new cash
                var splitJE = new JournalEntry
                {
                    EntryNumber = "JE-GEN-" + newPNo,
                    EntryDate = existingJE.EntryDate,
                    Type = JournalEntryType.PaymentVoucher,
                    Status = JournalEntryStatus.Posted,
                    Reference = newPNo,
                    Description = splitPayment.Notes,
                    CostCenter = existingJE.CostCenter,
                    CreatedByUserId = existingJE.CreatedByUserId,
                    PurchaseInvoiceId = null
                };
                foreach (var l in existingJE.Lines)
                {
                    splitJE.Lines.Add(new JournalLine
                    {
                        AccountId = l.AccountId,
                        Debit = l.Debit > 0 ? remainder : 0,
                        Credit = l.Credit > 0 ? remainder : 0,
                        SupplierId = l.SupplierId,
                        CustomerId = l.CustomerId,
                        EmployeeId = l.EmployeeId,
                        CostCenter = l.CostCenter,
                        BranchId = l.BranchId,
                        Description = splitPayment.Notes,
                        PurchaseInvoiceId = null
                    });
                }
                _db.JournalEntries.Add(splitJE);
            }
            else
            {
                // Only if no JE existed, create one
                newlySplitAdvancePayments.Add(splitPayment);
            }

            invoice.PaidAmount += remaining;
        }
        else
        {
            invoice.PaidAmount += payment.Amount;
            payment.PurchaseInvoiceId = invoice.Id;
            payment.Invoice = invoice;

            // 💡 Immediately link the journal entry and lines to the invoice
            if (existingJE != null)
            {
                existingJE.PurchaseInvoiceId = invoice.Id;
                foreach (var l in existingJE.Lines)
                {
                    l.PurchaseInvoiceId = invoice.Id;
                }
            }
            else
            {
                _ = PostSupplierPaymentWithRetryAsync(payment.Id, payment.PaymentNumber);
            }
        }

        var netTotal = invoice.TotalAmount - invoice.ReturnedAmount;
        invoice.Status = invoice.PaidAmount >= netTotal - 0.01m ? PurchaseInvoiceStatus.Paid : PurchaseInvoiceStatus.PartPaid;

        await _db.SaveChangesAsync();

        // Sync journal entries only for newly created payments that had no previous journal
        if (newlySplitAdvancePayments.Any())
        {
            var newlySplitIds = newlySplitAdvancePayments.Select(p => p.Id).ToList();
            _ = Task.Run(async () => {
                try {
                    using var scope = _scopeFactory.CreateScope();
                    var acc = scope.ServiceProvider.GetRequiredService<IAccountingService>();
                    var innerDb = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                    var payments = await innerDb.SupplierPayments.Where(p => newlySplitIds.Contains(p.Id)).ToListAsync();
                    foreach (var sp in payments) { await acc.PostSupplierPaymentAsync(sp); }
                } catch (Exception ex) {
                    _logger.LogError(ex, "Failed to post journal for newly split linked payments.");
                }
            });
        }

        await _accounting.SyncEntityBalancesAsync();

        try { await _audit.LogAsync("LinkSupplierPayment", "SupplierPayment", id.ToString(), $"Linked payment {payment.PaymentNumber} to invoice {invoice.InvoiceNumber}", User.FindFirstValue(ClaimTypes.NameIdentifier), User.FindFirstValue(ClaimTypes.Name)); } catch { }

        return Ok(new { message = "تم ربط السند بالفاتورة بنجاح." });
    }

    [HttpPost("settlement")]
    public async Task<IActionResult> CreateSettlement([FromBody] CreateSettlementDto dto)
    {
        if (dto.Amount <= 0)
            return BadRequest(new { message = "يجب أن يكون مبلغ المقاصة أكبر من الصفر." });

        var customer = await _db.Customers
            .Include(c => c.MainAccount)
            .FirstOrDefaultAsync(c => c.Id == dto.CustomerId);
        if (customer == null)
            return BadRequest(new { message = "العميل المحدد غير موجود." });

        var supplier = await _db.Suppliers
            .Include(s => s.MainAccount)
            .FirstOrDefaultAsync(s => s.Id == dto.SupplierId);
        if (supplier == null)
            return BadRequest(new { message = "المورد المحدد غير موجود." });

        // 1-2. Compute ledger-based customer & supplier positions consistently
        var position = await PartnerLedgerHelper.ComputePartnerPositionAsync(_db, customer, supplier);
        var custBal = position.CustomerBalance;
        var suppBal = position.SupplierBalance;
        var maxSettlement = position.MaxSettlementAmount;
        if (dto.Amount > maxSettlement + 0.05m)
        {
            return BadRequest(new { message = $"مبلغ المقاصة ({dto.Amount:N2}) يتجاوز الحد الأقصى المتاح للتسوية ({maxSettlement:N2})." });
        }

        // 3. Resolve Supplier Account (Credit balance being debited)
        int supplierAccountId;
        if (supplier.MainAccountId.HasValue)
        {
            supplierAccountId = supplier.MainAccountId.Value;
        }
        else
        {
            var suppAcc = await _db.Accounts.FirstOrDefaultAsync(a => a.Code == "2101" || a.Code.StartsWith("2101"));
            if (suppAcc == null)
                suppAcc = await _db.Accounts.FirstOrDefaultAsync(a => a.Type == AccountType.Liability);
            if (suppAcc == null)
                return BadRequest(new { message = "لم يتم العثور على حساب موردين في شجرة الحسابات." });
            supplierAccountId = suppAcc.Id;
        }

        // 4. Resolve Customer Account (Debit balance being credited)
        int customerAccountId;
        if (customer.MainAccountId.HasValue)
        {
            customerAccountId = customer.MainAccountId.Value;
        }
        else
        {
            var custAcc = await _db.Accounts.FirstOrDefaultAsync(a => a.Code == "1107" || a.Code == "1104" || a.Code.StartsWith("1107") || a.Code.StartsWith("1104"));
            if (custAcc == null)
                custAcc = await _db.Accounts.FirstOrDefaultAsync(a => a.Type == AccountType.Asset && a.Code.StartsWith("11"));
            if (custAcc == null)
                return BadRequest(new { message = "لم يتم العثور على حساب عملاء في شجرة الحسابات." });
            customerAccountId = custAcc.Id;
        }

        var jeNo = await _seq.NextAsync("JE-GEN");
        var refNo = !string.IsNullOrWhiteSpace(dto.Reference) ? dto.Reference.Trim() : await _seq.NextAsync("SETT");
        DateTime entryDate;
        if (dto.SettlementDate.HasValue)
        {
            var now = TimeHelper.GetEgyptTime();
            if (dto.SettlementDate.Value.Date == now.Date)
                entryDate = now;
            else
                entryDate = dto.SettlementDate.Value.Date.Add(now.TimeOfDay);
        }
        else
        {
            entryDate = TimeHelper.GetEgyptTime();
        }
        var desc = !string.IsNullOrWhiteSpace(dto.Notes) 
            ? dto.Notes.Trim() 
            : $"سند تسوية مقاصة أرصدة بين العميل ({customer.FullName}) والمورد ({supplier.Name})";

        var entry = new JournalEntry
        {
            EntryNumber = jeNo,
            EntryDate = entryDate,
            Type = JournalEntryType.Manual,
            Status = JournalEntryStatus.Posted,
            Reference = refNo,
            Description = desc,
            CostCenter = OrderSource.General,
            CreatedByUserId = User.FindFirstValue(ClaimTypes.NameIdentifier),
            CreatedAt = TimeHelper.GetEgyptTime()
        };

        // Line 1: Debit Supplier Account (reduces supplier claim)
        entry.Lines.Add(new JournalLine
        {
            AccountId = supplierAccountId,
            Debit = dto.Amount,
            Credit = 0,
            SupplierId = supplier.Id,
            CustomerId = null,
            CostCenter = OrderSource.General,
            Description = $"تسوية مقاصة - خصم من مستحقات المورد ({supplier.Name})",
            CreatedAt = TimeHelper.GetEgyptTime()
        });

        // Line 2: Credit Customer Account (reduces customer debt)
        entry.Lines.Add(new JournalLine
        {
            AccountId = customerAccountId,
            Debit = 0,
            Credit = dto.Amount,
            CustomerId = customer.Id,
            SupplierId = null,
            CostCenter = OrderSource.General,
            Description = $"تسوية مقاصة - سداد من مديونية العميل ({customer.FullName})",
            CreatedAt = TimeHelper.GetEgyptTime()
        });

        _db.JournalEntries.Add(entry);

        // Update entity balances
        customer.TotalPaid += dto.Amount;
        supplier.TotalPaid += dto.Amount;

        await _db.SaveChangesAsync();

        try
        {
            await _accounting.SyncEntityBalancesAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to sync entity balances after settlement {RefNo}", refNo);
        }

        try
        {
            await _audit.LogAsync(
                "CreateSettlement",
                "JournalEntry",
                entry.Id.ToString(),
                $"Executed partner settlement of {dto.Amount:N2} between customer {customer.FullName} and supplier {supplier.Name} (Ref: {refNo})",
                User.FindFirstValue(ClaimTypes.NameIdentifier),
                User.FindFirstValue(ClaimTypes.Name)
            );
        }
        catch { }

        var customerRemaining = Math.Max(0, custBal - dto.Amount);
        var supplierRemaining = Math.Max(0, suppBal - dto.Amount);
        var netRemaining = customerRemaining - supplierRemaining;

        return Ok(new SettlementResultDto(
            entry.Id,
            entry.EntryNumber,
            dto.Amount,
            customerRemaining,
            supplierRemaining,
            netRemaining,
            $"تم تنفيذ سند المقاصة والتسوية بنجاح برقم قيد {entry.EntryNumber} ورقم مرجعي {refNo} بمبلغ {dto.Amount:N2} ج.م."
        ));
    }
}

public record LinkInvoiceDto(int PurchaseInvoiceId);

