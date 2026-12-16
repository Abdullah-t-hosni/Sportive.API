using Microsoft.EntityFrameworkCore;
using Sportive.API.Data;
using Sportive.API.Models;
using Sportive.API.Utils;
using Sportive.API.DTOs;
using System.Security.Claims;
using Sportive.API.Extensions;

namespace Sportive.API.Services;

/// <summary>
/// خدمة مخصصة للقيود اليدوية وعكس القيود
/// </summary>
public class JournalAccountingService
{
    private readonly AppDbContext _db;
    private readonly SequenceService _seq;
    private readonly AccountingCoreService _core;

    public JournalAccountingService(AppDbContext db, SequenceService seq, AccountingCoreService core)
    {
        _db = db;
        _seq = seq;
        _core = core;
    }

    public async Task ReverseEntryAsync(int journalEntryId, string reason)
    {
        var entry = await _db.JournalEntries.Include(e => e.Lines).FirstOrDefaultAsync(e => e.Id == journalEntryId);
        if (entry == null || entry.Status == JournalEntryStatus.Reversed) return;

        var revNo = await _seq.NextAsync("JE");

        var reversal = new JournalEntry {
            EntryNumber = revNo, EntryDate = TimeHelper.GetEgyptTime(), Type = entry.Type, Status = JournalEntryStatus.Posted, Reference = entry.EntryNumber, Description = $"عكس: {entry.EntryNumber} — {reason}", ReversalOfId = entry.Id, CostCenter = entry.CostCenter, CreatedAt = TimeHelper.GetEgyptTime()
        };

        foreach (var line in entry.Lines) {
            reversal.Lines.Add(new JournalLine { AccountId = line.AccountId, Debit = line.Credit, Credit = line.Debit, Description = line.Description, CustomerId = line.CustomerId, SupplierId = line.SupplierId, CostCenter = line.CostCenter, CreatedAt = TimeHelper.GetEgyptTime(), BranchId = line.BranchId });
        }
        entry.Status = JournalEntryStatus.Reversed;
        _db.JournalEntries.Add(reversal);

        // If reversing a shipping settlement entry, revert order settlement status so orders need settlement again
        if (!string.IsNullOrEmpty(entry.Reference) && entry.Reference.StartsWith("SETTLE-"))
        {
            var matchRef = entry.Reference;
            var parts = matchRef.Split('-');
            var timestampPart = parts.Length >= 4 ? parts[3] : "";

            var settledOrders = await _db.Orders
                .Where(o => (o.IsSettledWithCourier && 
                             (o.CourierSettlementReference == matchRef || 
                              (!string.IsNullOrEmpty(timestampPart) && o.CourierSettlementReference != null && o.CourierSettlementReference.Contains(timestampPart)))) ||
                            (o.IsReturnSettledWithCourier &&
                             (o.ReturnCourierSettlementReference == matchRef ||
                              (!string.IsNullOrEmpty(timestampPart) && o.ReturnCourierSettlementReference != null && o.ReturnCourierSettlementReference.Contains(timestampPart)))))
                .ToListAsync();

            foreach (var o in settledOrders)
            {
                bool matchesDelivery = o.CourierSettlementReference == matchRef ||
                    (!string.IsNullOrEmpty(timestampPart) && o.CourierSettlementReference != null && o.CourierSettlementReference.Contains(timestampPart));
                bool matchesReturn = o.ReturnCourierSettlementReference == matchRef ||
                    (!string.IsNullOrEmpty(timestampPart) && o.ReturnCourierSettlementReference != null && o.ReturnCourierSettlementReference.Contains(timestampPart));

                if (matchesDelivery)
                {
                    o.IsSettledWithCourier = false;
                    o.CourierSettlementDate = null;
                    o.CourierSettlementReference = null;
                }
                if (matchesReturn)
                {
                    o.IsReturnSettledWithCourier = false;
                    o.ReturnCourierSettlementDate = null;
                    o.ReturnCourierSettlementReference = null;
                }
            }
        }

        await _db.SaveChangesAsync();
        try { Hangfire.BackgroundJob.Enqueue<IAccountingService>(a => a.SyncPayrollForVoucherAsync(entry.Id)); } catch { /* non-critical */ }
        try { Hangfire.BackgroundJob.Enqueue<IAccountingService>(a => a.SyncEntityBalancesAsync()); } catch { /* non-critical */ }
    }

    public async Task<JournalEntry> PostManualEntryAsync(CreateJournalEntryDto dto, ClaimsPrincipal? user)
    {
        await _core.CheckDateLockAsync(dto.EntryDate, user);
        
        var userId = user?.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        var userBranchId = user?.GetBranchId();
        var type = dto.Type ?? JournalEntryType.Manual;
        var prefix = type == JournalEntryType.OpeningBalance ? "OPE" : "JE";
        var entryNumber = await _seq.NextAsync(prefix);

        if (!string.IsNullOrWhiteSpace(dto.Reference) && await _db.JournalEntries.AnyAsync(e => e.Reference == dto.Reference && e.Type == type))
        {
            throw new InvalidOperationException($"المرجع '{dto.Reference}' موجود مسبقاً لهذا النوع من القيود.");
        }

        // 💡 AUTO-REFERENCE: If reference is empty, default to the generated EntryNumber
        var finalReference = string.IsNullOrWhiteSpace(dto.Reference) ? entryNumber : dto.Reference;

        var vDate = TimeHelper.ResolveBusinessDateTime(dto.EntryDate);

        var entry = new JournalEntry { 
            EntryNumber = entryNumber, 
            EntryDate = vDate, 
            Description = dto.Description, 
            Reference = finalReference, 
            Type = type, 
            Status = JournalEntryStatus.Posted, 
            CreatedByUserId = userId, 
            CostCenter = (OrderSource?)dto.CostCenter,
            CreatedAt = TimeHelper.GetEgyptTime()
        };
        
        // 🎯 AUTO-RESOLVE COST CENTER: If not provided, try to infer from the first line that has an OrderId
        if (entry.CostCenter == null)
        {
            var firstOrderLine = dto.Lines.FirstOrDefault(l => l.OrderId.HasValue);
            if (firstOrderLine != null)
            {
                entry.CostCenter = await _db.Orders.Where(o => o.Id == firstOrderLine.OrderId!.Value).Select(o => (OrderSource?)o.Source).FirstOrDefaultAsync();
            }
        }
        
        // If still null, default based on User Role (Cashiers -> POS, Others -> Website)
        if (entry.CostCenter == null)
        {
            entry.CostCenter = user?.IsInRole("Cashier") == true ? OrderSource.POS : OrderSource.General;
        }

        // ✅ PERF FIX: batch-load all accounts needed by this entry in ONE query (avoid N+1 round-trips)
        var neededAccountIds = dto.Lines.Select(l => l.AccountId).Distinct().ToList();
        var accountsMap = await _db.Accounts
            .AsNoTracking()
            .Where(a => neededAccountIds.Contains(a.Id))
            .ToDictionaryAsync(a => a.Id);

        // Auto-resolve entity IDs from accounts if not explicitly provided
        var suppliersList = await _db.Suppliers.AsNoTracking().Where(s => s.MainAccountId != null && neededAccountIds.Contains(s.MainAccountId!.Value)).Select(s => new { s.Id, AccountId = s.MainAccountId!.Value }).ToListAsync();
        var supplierAccountsMap = suppliersList.GroupBy(x => x.AccountId).ToDictionary(g => g.Key, g => g.First().Id);

        var customersList = await _db.Customers.AsNoTracking().Where(c => c.MainAccountId != null && neededAccountIds.Contains(c.MainAccountId!.Value)).Select(c => new { c.Id, AccountId = c.MainAccountId!.Value }).ToListAsync();
        var customerAccountsMap = customersList.GroupBy(x => x.AccountId).ToDictionary(g => g.Key, g => g.First().Id);

        var employeesList = await _db.Employees.AsNoTracking().Where(e => e.AccountId != null && neededAccountIds.Contains(e.AccountId!.Value)).Select(e => new { e.Id, AccountId = e.AccountId!.Value }).ToListAsync();
        var employeeAccountsMap = employeesList.GroupBy(x => x.AccountId).ToDictionary(g => g.Key, g => g.First().Id);

        // ✅ PERF FIX: batch-load order branch IDs in ONE query (avoid N+1 round-trips)
        var neededOrderIds = dto.Lines.Where(l => l.OrderId.HasValue).Select(l => l.OrderId!.Value).Distinct().ToList();
        var orderBranchMap = neededOrderIds.Any()
            ? await _db.Orders.AsNoTracking()
                .Where(o => neededOrderIds.Contains(o.Id))
                .ToDictionaryAsync(o => o.Id, o => o.BranchId)
            : new Dictionary<int, int?>();

        bool isAdminUser = (user?.IsInRole("Admin") ?? false) || (user?.IsInRole("SuperAdmin") ?? false);
        foreach (var l in dto.Lines) {
            if (!accountsMap.TryGetValue(l.AccountId, out var account))
                throw new InvalidOperationException($"الحساب رقم {l.AccountId} غير موجود.");
            if (!account.AllowPosting && !isAdminUser)
                throw new InvalidOperationException($"الحساب '{account.NameAr}' لا يقبل الترحيل المباشر.");

            int? lineBranchId = l.BranchId ?? dto.BranchId ?? userBranchId;
            if (l.OrderId.HasValue && orderBranchMap.TryGetValue(l.OrderId.Value, out var orderBranch))
            {
                lineBranchId = orderBranch ?? userBranchId;
            }

            int? resolvedSupplierId = l.SupplierId ?? (supplierAccountsMap.TryGetValue(l.AccountId, out var sId) ? sId : null);
            int? resolvedCustomerId = l.CustomerId ?? (customerAccountsMap.TryGetValue(l.AccountId, out var cId) ? cId : null);
            int? resolvedEmployeeId = l.EmployeeId ?? (employeeAccountsMap.TryGetValue(l.AccountId, out var eId) ? eId : null);

            entry.Lines.Add(new JournalLine { AccountId = l.AccountId, Debit = l.Debit, Credit = l.Credit, Description = l.Description, CustomerId = resolvedCustomerId, SupplierId = resolvedSupplierId, EmployeeId = resolvedEmployeeId, OrderId = l.OrderId, CostCenter = (OrderSource?)l.CostCenter ?? entry.CostCenter, BranchId = lineBranchId });
        }

        // التحقق من التوازن قبل الحفظ
        var totalDr = entry.Lines.Sum(l => l.Debit);
        var totalCr = entry.Lines.Sum(l => l.Credit);
        if (Math.Round(totalDr, 2) != Math.Round(totalCr, 2))
            throw new InvalidOperationException($"القيد غير متوازن: مجموع المدين ({totalDr}) لا يساوي مجموع الدائن ({totalCr})");

        _db.JournalEntries.Add(entry);
        await _db.SaveChangesAsync();

        // 🔗 HR Link: Create EmployeeAdvance or deduct if account is "Employee Advances"
        var mappings = await _core.GetSafeSystemMappingsAsync();
        if (mappings.TryGetValue(MappingKeys.EmployeeAdvances.ToLower(), out var advAccId) && advAccId.HasValue)
        {
            var employeeAdvancesAccountId = advAccId.Value;
            foreach (var l in entry.Lines)
            {
                if (l.AccountId == employeeAdvancesAccountId && l.EmployeeId.HasValue)
                {
                    if (l.Debit > 0)
                    {
                        var advNo = await _seq.NextAsync("ADV");
                        var advance = new EmployeeAdvance
                        {
                            AdvanceNumber = advNo,
                            EmployeeId = l.EmployeeId.Value,
                            AdvanceDate = entry.EntryDate,
                            Amount = l.Debit,
                            Reason = l.Description ?? entry.Description,
                            Status = AdvanceStatus.Pending,
                            CreatedAt = TimeHelper.GetEgyptTime(),
                            CreatedByUserId = userId,
                            JournalEntryId = entry.Id
                        };
                        _db.EmployeeAdvances.Add(advance);
                    }
                    else if (l.Credit > 0)
                    {
                        // Deduct from pending advances
                        var pendingAdvances = await _db.EmployeeAdvances
                            .Where(a => a.EmployeeId == l.EmployeeId.Value && a.Status != AdvanceStatus.FullyDeducted)
                            .OrderBy(a => a.AdvanceDate)
                            .ToListAsync();

                        var remaining = l.Credit;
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
                }
            }
            await _db.SaveChangesAsync();
        }

        Hangfire.BackgroundJob.Enqueue<IAccountingService>(a => a.SyncEntityBalancesAsync());
        return entry;
    }

    public async Task<JournalEntry> UpdateManualEntryAsync(int id, UpdateJournalEntryDto dto, ClaimsPrincipal? user)
    {
        var entry = await _db.JournalEntries.Include(e => e.Lines).FirstOrDefaultAsync(e => e.Id == id);
        if (entry == null) throw new KeyNotFoundException("القيد غير موجود");

        // 🚨 PRO-ACCOUNTING: لا يجوز تعديل قيد مرحل (إلا للأدمن أو السوبر أدمن)
        if (entry.Status == JournalEntryStatus.Posted && !((user?.IsInRole("Admin") ?? false) || (user?.IsInRole("SuperAdmin") ?? false)))
            throw new InvalidOperationException("لا يمكن تعديل قيد مرحل. يرجى عمل قيد عكسي ثم قيد جديد.");

        await _core.CheckDateLockAsync(entry.EntryDate, user); // Check old date
        await _core.CheckDateLockAsync(dto.EntryDate, user);   // Check new date

        // التحقق من توازن القيد الجديد
        var totalDr = dto.Lines.Sum(l => l.Debit);
        var totalCr = dto.Lines.Sum(l => l.Credit);
        if (Math.Round(totalDr, 2) != Math.Round(totalCr, 2))
            throw new InvalidOperationException($"القيد غير متوازن: مجموع المدين ({totalDr}) لا يساوي مجموع الدائن ({totalCr})");

        var vDate = TimeHelper.ResolveBusinessDateTime(dto.EntryDate);

        // تحديث البيانات الأساسية
        entry.EntryDate = vDate;
        entry.Description = dto.Description;
        if (!string.IsNullOrWhiteSpace(dto.Reference) && await _db.JournalEntries.AnyAsync(e => e.Reference == dto.Reference && e.Type == entry.Type && e.Id != id))
        {
            throw new InvalidOperationException($"المرجع '{dto.Reference}' موجود مسبقاً في قيد آخر من نفس النوع.");
        }

        entry.Reference = string.IsNullOrWhiteSpace(dto.Reference) ? entry.EntryNumber : dto.Reference;
        entry.CostCenter = (OrderSource?)dto.CostCenter;
        entry.UpdatedAt = TimeHelper.GetEgyptTime();

        var userBranchId = user?.GetBranchId();

        // تحديث الأسطر (مسح الحالية وإعادتها)
        _db.JournalLines.RemoveRange(entry.Lines);
        entry.Lines.Clear();

        // ✅ PERF FIX: batch-load all accounts needed by this entry in ONE query (avoid N+1 round-trips)
        var neededAccountIds = dto.Lines.Select(l => l.AccountId).Distinct().ToList();
        var accountsMap = await _db.Accounts
            .AsNoTracking()
            .Where(a => neededAccountIds.Contains(a.Id))
            .ToDictionaryAsync(a => a.Id);

        // Auto-resolve entity IDs from accounts if not explicitly provided
        var suppliersList = await _db.Suppliers.AsNoTracking().Where(s => s.MainAccountId != null && neededAccountIds.Contains(s.MainAccountId!.Value)).Select(s => new { s.Id, AccountId = s.MainAccountId!.Value }).ToListAsync();
        var supplierAccountsMap = suppliersList.GroupBy(x => x.AccountId).ToDictionary(g => g.Key, g => g.First().Id);

        var customersList = await _db.Customers.AsNoTracking().Where(c => c.MainAccountId != null && neededAccountIds.Contains(c.MainAccountId!.Value)).Select(c => new { c.Id, AccountId = c.MainAccountId!.Value }).ToListAsync();
        var customerAccountsMap = customersList.GroupBy(x => x.AccountId).ToDictionary(g => g.Key, g => g.First().Id);

        var employeesList = await _db.Employees.AsNoTracking().Where(e => e.AccountId != null && neededAccountIds.Contains(e.AccountId!.Value)).Select(e => new { e.Id, AccountId = e.AccountId!.Value }).ToListAsync();
        var employeeAccountsMap = employeesList.GroupBy(x => x.AccountId).ToDictionary(g => g.Key, g => g.First().Id);

        // ✅ PERF FIX: batch-load order branch IDs in ONE query (avoid N+1 round-trips)
        var neededOrderIds = dto.Lines.Where(l => l.OrderId.HasValue).Select(l => l.OrderId!.Value).Distinct().ToList();
        var orderBranchMap = neededOrderIds.Any()
            ? await _db.Orders.AsNoTracking()
                .Where(o => neededOrderIds.Contains(o.Id))
                .ToDictionaryAsync(o => o.Id, o => o.BranchId)
            : new Dictionary<int, int?>();

        bool isAdminUser = (user?.IsInRole("Admin") ?? false) || (user?.IsInRole("SuperAdmin") ?? false);
        foreach (var l in dto.Lines)
        {
            if (!accountsMap.TryGetValue(l.AccountId, out var account))
                throw new InvalidOperationException($"الحساب رقم {l.AccountId} غير موجود.");
            if (!account.AllowPosting && !isAdminUser)
                throw new InvalidOperationException($"الحساب '{account.NameAr}' لا يقبل الترحيل المباشر.");

            int? lineBranchId = l.BranchId ?? dto.BranchId ?? userBranchId;
            if (l.OrderId.HasValue && orderBranchMap.TryGetValue(l.OrderId.Value, out var orderBranch))
            {
                lineBranchId = orderBranch ?? userBranchId;
            }

            int? resolvedSupplierId = l.SupplierId ?? (supplierAccountsMap.TryGetValue(l.AccountId, out var sId) ? sId : null);
            int? resolvedCustomerId = l.CustomerId ?? (customerAccountsMap.TryGetValue(l.AccountId, out var cId) ? cId : null);
            int? resolvedEmployeeId = l.EmployeeId ?? (employeeAccountsMap.TryGetValue(l.AccountId, out var eId) ? eId : null);

            entry.Lines.Add(new JournalLine
            {
                AccountId = l.AccountId,
                Debit = l.Debit,
                Credit = l.Credit,
                Description = l.Description,
                CustomerId = resolvedCustomerId,
                SupplierId = resolvedSupplierId,
                EmployeeId = resolvedEmployeeId,
                OrderId = l.OrderId,
                CostCenter = (OrderSource?)l.CostCenter ?? entry.CostCenter,
                CreatedAt = TimeHelper.GetEgyptTime(),
                BranchId = lineBranchId
            });
        }

        // --- مزامنة التغييرات مع الطلب المرتبط (فقط إذا كان القيد فاتورة مبيعات وليس قيد مرتجع أو تسوية) ---
        Order? order = null;
        bool isSalesInvoiceEntry = (entry.Type == JournalEntryType.SalesInvoice || entry.Type == JournalEntryType.Sales) &&
                                   (string.IsNullOrEmpty(entry.Reference) || !entry.Reference.Contains("-RTN"));

        if (isSalesInvoiceEntry)
        {
            if (entry.OrderId.HasValue)
            {
                order = await _db.Orders.Include(o => o.Items).Include(o => o.Payments).FirstOrDefaultAsync(o => o.Id == entry.OrderId.Value);
            }
            else if (!string.IsNullOrEmpty(entry.Reference))
            {
                order = await _db.Orders.Include(o => o.Items).Include(o => o.Payments).FirstOrDefaultAsync(o => o.OrderNumber == entry.Reference);
            }
        }

        if (order != null)
        {
            var salesAccountId = await _core.GetRequiredMappedAccountAsync(MappingKeys.Sales);
            var discountAccountId = await _core.GetRequiredMappedAccountAsync(MappingKeys.SalesDiscount);

            // استبعاد حسابات المرتجعات (4102) وحساب الخصم من حسابات الإيراد
            var revAccountIds = await _db.Accounts.Where(a => a.Code.StartsWith("4") && a.Id != discountAccountId && !a.Code.StartsWith("4102")).Select(a => a.Id).ToListAsync();

            decimal newSubTotal = dto.Lines.Where(l => l.AccountId == salesAccountId || revAccountIds.Contains(l.AccountId)).Sum(l => l.Credit);
            decimal newDiscount = dto.Lines.Where(l => l.AccountId == discountAccountId).Sum(l => l.Debit);
            if (newDiscount == 0)
            {
                // حسابات الخصم فقط (410101 أو 4105)، وتجنب حساب مرتجع المبيعات 4102 نهائياً
                var discAccountIds = await _db.Accounts.Where(a => a.Code.StartsWith("410101") || a.Code.StartsWith("4105")).Select(a => a.Id).ToListAsync();
                newDiscount = dto.Lines.Where(l => discAccountIds.Contains(l.AccountId)).Sum(l => l.Debit);
            }

            if (newSubTotal > 0 || !order.Items.Any())
            {
                order.SubTotal = newSubTotal;
            }
            order.DiscountAmount = newDiscount;
            order.TemporalDiscount = 0; // تصفير خصم العروض لأن القيد يدمج كل الخصومات في الحساب المالي
            order.TotalAmount = Math.Max(0, order.SubTotal - newDiscount + order.DeliveryFee + order.TotalVatAmount);

            var mappings = await _core.GetSafeSystemMappingsAsync();
            var accountToMethodMap = new Dictionary<int, PaymentMethod>();
            foreach (var kvp in mappings)
            {
                if (kvp.Value.HasValue)
                {
                    var method = kvp.Key.ToLower() switch {
                        var k when k.Contains("vodafone") => PaymentMethod.Vodafone,
                        var k when k.Contains("instapay") => PaymentMethod.InstaPay,
                        var k when k.Contains("bank") || k.Contains("creditcard") => PaymentMethod.CreditCard,
                        var k when k.Contains("cash") => PaymentMethod.Cash,
                        _ => (PaymentMethod?)null
                    };
                    if (method.HasValue)
                    {
                        accountToMethodMap[kvp.Value.Value] = method.Value;
                    }
                }
            }

            // مسح المدفوعات القديمة لإعادة بنائها
            if (order.Payments.Any())
            {
                _db.OrderPayments.RemoveRange(order.Payments);
                order.Payments.Clear();
            }

            var paymentsToCreate = dto.Lines
                .Where(l => l.Debit > 0 && accountToMethodMap.ContainsKey(l.AccountId))
                .GroupBy(l => accountToMethodMap[l.AccountId])
                .Select(g => new OrderPayment
                {
                    OrderId = order.Id,
                    Method = g.Key,
                    Amount = g.Sum(l => l.Debit),
                    IsPosted = true
                }).ToList();

            foreach (var p in paymentsToCreate)
            {
                order.Payments.Add(p);
            }

            decimal newPaidAmount = paymentsToCreate.Sum(p => p.Amount);
            order.PaidAmount = newPaidAmount;

            // تحديث طريقة الدفع
            if (order.Payments.Count == 1)
            {
                order.PaymentMethod = order.Payments.First().Method;
            }
            else if (order.Payments.Count > 1)
            {
                order.PaymentMethod = PaymentMethod.Mixed;
            }
            else
            {
                // ✅ SMART PRESERVE: Only change to Credit if cashier (POS) or if it was already Credit
                if (order.Source == OrderSource.POS || order.PaymentMethod == PaymentMethod.Credit)
                {
                    order.PaymentMethod = PaymentMethod.Credit;
                }
            }

            // تحديث حالة الدفع
            if (order.PaidAmount >= order.TotalAmount)
            {
                order.PaymentStatus = PaymentStatus.Paid;
            }
            else if (order.PaidAmount > 0)
            {
                order.PaymentStatus = PaymentStatus.PartiallyPaid;
            }
            else
            {
                order.PaymentStatus = PaymentStatus.Pending;
            }
        }

        await SyncVoucherFromJournalEntryAsync(_db, entry, accountsMap, dto.BranchId, dryRun: false);

        await _db.SaveChangesAsync();
        try { Hangfire.BackgroundJob.Enqueue<IAccountingService>(a => a.SyncEntityBalancesAsync()); } catch { /* non-critical */ }
        return entry;
    }

    public record VoucherSyncItemDto(
        string VoucherType,
        string VoucherNumber,
        string EntryNumber,
        DateTime EntryDate,
        string? Description,
        decimal OldAmount,
        decimal NewAmount,
        decimal OldFee,
        decimal NewFee,
        List<string> ChangedFields,
        string Summary);

    private static bool IsBankFeeLine(JournalLine line, int? existingFeeAccountId, Dictionary<int, Account> accountsMap)
    {
        if (existingFeeAccountId.HasValue && line.AccountId == existingFeeAccountId.Value)
            return true;

        var desc = (line.Description ?? string.Empty).ToLowerInvariant();
        if (desc.Contains("عمولة") || desc.Contains("رسوم بنكية") || desc.Contains("commission") || desc.Contains("bank fee"))
            return true;

        if (accountsMap.TryGetValue(line.AccountId, out var acc))
        {
            var name = $"{acc.NameAr} {acc.NameEn}".ToLowerInvariant();
            if (name.Contains("عمولات بنكية") || name.Contains("رسوم بنكية") || name.Contains("bank commission") || name.Contains("bank fee"))
                return true;
        }

        return false;
    }

    private static VoucherPaymentMethod InferVoucherPaymentMethod(Account? cashAccount, VoucherPaymentMethod fallback)
    {
        if (cashAccount == null) return fallback;
        var code = cashAccount.Code ?? string.Empty;
        var name = $"{cashAccount.NameAr} {cashAccount.NameEn}".ToUpperInvariant();

        if (name.Contains("VODAFONE") || name.Contains("فودافون") || code.StartsWith("110301"))
            return VoucherPaymentMethod.Vodafone;
        if (name.Contains("INSTAPAY") || name.Contains("انستاباي") || name.Contains("انستا") || code.StartsWith("110303"))
            return VoucherPaymentMethod.InstaPay;
        if (name.Contains("شيك") || name.Contains("CHECK"))
            return VoucherPaymentMethod.Check;
        if (code.StartsWith("1102") || name.Contains("بنك") || name.Contains("BANK") || name.Contains("فيزا") || name.Contains("VISA") || name.Contains("شبكة"))
            return VoucherPaymentMethod.BankTransfer;
        if (code.StartsWith("1101") || name.Contains("نقدية") || name.Contains("خزينة") || name.Contains("درج") || name.Contains("CASH"))
            return VoucherPaymentMethod.Cash;

        return fallback;
    }

    public static async Task<List<VoucherSyncItemDto>> SyncVoucherFromJournalEntryAsync(
        AppDbContext db,
        JournalEntry entry,
        Dictionary<int, Account> accountsMap,
        int? overrideBranchId = null,
        bool dryRun = false)
    {
        var now = TimeHelper.GetEgyptTime();
        var items = new List<VoucherSyncItemDto>();

        var paymentVoucher = await db.PaymentVouchers.FirstOrDefaultAsync(v =>
            v.JournalEntryId == entry.Id ||
            (!string.IsNullOrEmpty(entry.Reference) && v.VoucherNumber == entry.Reference));

        if (paymentVoucher != null)
        {
            var oldAmount = paymentVoucher.Amount;
            var oldFee = paymentVoucher.FeeAmount;
            var debitLines = entry.Lines.Where(l => l.Debit > 0).ToList();
            var creditLines = entry.Lines.Where(l => l.Credit > 0).ToList();

            var feeLines = debitLines.Count > 1
                ? debitLines.Where(l => IsBankFeeLine(l, paymentVoucher.FeeAccountId, accountsMap)).ToList()
                : new List<JournalLine>();
            var nonFeeDebits = debitLines.Except(feeLines).ToList();
            if (!nonFeeDebits.Any() && debitLines.Any())
            {
                feeLines.Clear();
                nonFeeDebits = debitLines;
            }

            var mainDebitLine = nonFeeDebits.OrderByDescending(l => l.Debit).FirstOrDefault();
            var mainCreditLine = creditLines.OrderByDescending(l => l.Credit).FirstOrDefault();
            var newFeeAmount = feeLines.Sum(l => l.Debit);
            var newFeeAccountId = newFeeAmount > 0 ? feeLines.First().AccountId : (int?)null;
            var newAmount = nonFeeDebits.Any() ? nonFeeDebits.Sum(l => l.Debit) : debitLines.Sum(l => l.Debit);
            var newToAccountId = mainDebitLine?.AccountId ?? paymentVoucher.ToAccountId;
            var newCashAccountId = mainCreditLine?.AccountId ?? paymentVoucher.CashAccountId;
            var newPaymentMethod = mainCreditLine != null
                ? InferVoucherPaymentMethod(accountsMap.GetValueOrDefault(mainCreditLine.AccountId), paymentVoucher.PaymentMethod)
                : paymentVoucher.PaymentMethod;
            var newBranchId = overrideBranchId ?? mainDebitLine?.BranchId ?? mainCreditLine?.BranchId ?? paymentVoucher.BranchId;

            var changedFields = new List<string>();
            if (Math.Abs(paymentVoucher.Amount - newAmount) > 0.01m)
                changedFields.Add($"المبلغ: {oldAmount:N2} ← {newAmount:N2}");
            if (Math.Abs(paymentVoucher.FeeAmount - newFeeAmount) > 0.01m || paymentVoucher.FeeAccountId != newFeeAccountId)
                changedFields.Add($"العمولة: {oldFee:N2} ← {newFeeAmount:N2}");
            if (paymentVoucher.ToAccountId != newToAccountId)
            {
                var oldAccName = accountsMap.TryGetValue(paymentVoucher.ToAccountId, out var oa) ? oa.NameAr : paymentVoucher.ToAccountId.ToString();
                var newAccName = accountsMap.TryGetValue(newToAccountId, out var na) ? na.NameAr : newToAccountId.ToString();
                changedFields.Add($"الحساب المقابل: {oldAccName} ← {newAccName}");
            }
            if (paymentVoucher.CashAccountId != newCashAccountId)
            {
                var oldAccName = accountsMap.TryGetValue(paymentVoucher.CashAccountId, out var oa) ? oa.NameAr : paymentVoucher.CashAccountId.ToString();
                var newAccName = accountsMap.TryGetValue(newCashAccountId, out var na) ? na.NameAr : newCashAccountId.ToString();
                changedFields.Add($"حساب الصرف: {oldAccName} ← {newAccName}");
            }
            if (paymentVoucher.PaymentMethod != newPaymentMethod)
                changedFields.Add($"طريقة الدفع: {paymentVoucher.PaymentMethod} ← {newPaymentMethod}");
            if (Math.Abs((paymentVoucher.VoucherDate - entry.EntryDate).TotalMinutes) > 1)
                changedFields.Add($"التاريخ: {paymentVoucher.VoucherDate:yyyy-MM-dd} ← {entry.EntryDate:yyyy-MM-dd}");
            if ((paymentVoucher.Description ?? "").Trim() != (entry.Description ?? "").Trim())
                changedFields.Add($"البيان: \"{(paymentVoucher.Description ?? "-")}\" ← \"{(entry.Description ?? "-")}\"");
            if (paymentVoucher.BranchId.HasValue && newBranchId.HasValue && paymentVoucher.BranchId != newBranchId)
                changedFields.Add($"الفرع: #{paymentVoucher.BranchId} ← #{newBranchId}");

            if (changedFields.Any())
            {
                var summary = string.Join(" | ", changedFields);
                items.Add(new VoucherSyncItemDto(
                    "PV",
                    paymentVoucher.VoucherNumber,
                    entry.EntryNumber,
                    entry.EntryDate,
                    entry.Description,
                    oldAmount,
                    newAmount,
                    oldFee,
                    newFeeAmount,
                    changedFields,
                    summary));

                if (!dryRun)
                {
                    paymentVoucher.VoucherDate = entry.EntryDate;
                    paymentVoucher.Amount = newAmount;
                    paymentVoucher.FeeAmount = newFeeAmount;
                    paymentVoucher.FeeAccountId = newFeeAccountId;
                    if (mainDebitLine != null)
                    {
                        if (!mainDebitLine.SupplierId.HasValue && paymentVoucher.SupplierId.HasValue && mainDebitLine.AccountId == paymentVoucher.ToAccountId)
                            mainDebitLine.SupplierId = paymentVoucher.SupplierId;
                        if (!mainDebitLine.EmployeeId.HasValue && paymentVoucher.EmployeeId.HasValue && mainDebitLine.AccountId == paymentVoucher.ToAccountId)
                            mainDebitLine.EmployeeId = paymentVoucher.EmployeeId;

                        paymentVoucher.ToAccountId = mainDebitLine.AccountId;
                        paymentVoucher.SupplierId = mainDebitLine.SupplierId ?? paymentVoucher.SupplierId;
                        paymentVoucher.EmployeeId = mainDebitLine.EmployeeId ?? paymentVoucher.EmployeeId;
                    }
                    if (mainCreditLine != null)
                    {
                        paymentVoucher.CashAccountId = mainCreditLine.AccountId;
                        paymentVoucher.PaymentMethod = newPaymentMethod;
                    }
                    paymentVoucher.Description = entry.Description;
                    paymentVoucher.CostCenter = entry.CostCenter;
                    paymentVoucher.BranchId = newBranchId;
                    paymentVoucher.JournalEntryId ??= entry.Id;
                    paymentVoucher.UpdatedAt = now;

                    if (paymentVoucher.PurchaseInvoiceId.HasValue && Math.Abs(oldAmount - newAmount) > 0.01m)
                    {
                        var invoice = await db.PurchaseInvoices.FindAsync(paymentVoucher.PurchaseInvoiceId.Value);
                        if (invoice != null)
                        {
                            invoice.PaidAmount = Math.Max(0, (invoice.PaidAmount - oldAmount) + paymentVoucher.Amount);
                            invoice.Status = invoice.PaidAmount >= invoice.TotalAmount - 0.1m
                                ? PurchaseInvoiceStatus.Paid
                                : (invoice.PaidAmount > 0 ? PurchaseInvoiceStatus.PartPaid : PurchaseInvoiceStatus.Received);
                            invoice.UpdatedAt = now;
                        }
                    }
                }
            }
        }

        var receiptVoucher = await db.ReceiptVouchers.FirstOrDefaultAsync(v =>
            v.JournalEntryId == entry.Id ||
            (!string.IsNullOrEmpty(entry.Reference) && v.VoucherNumber == entry.Reference));

        if (receiptVoucher != null)
        {
            var oldAmount = receiptVoucher.Amount;
            var oldFee = receiptVoucher.FeeAmount;
            var debitLines = entry.Lines.Where(l => l.Debit > 0).ToList();
            var creditLines = entry.Lines.Where(l => l.Credit > 0).ToList();

            var feeLines = debitLines.Count > 1
                ? debitLines.Where(l => IsBankFeeLine(l, receiptVoucher.FeeAccountId, accountsMap)).ToList()
                : new List<JournalLine>();
            var cashDebitLines = debitLines.Except(feeLines).ToList();
            if (!cashDebitLines.Any() && debitLines.Any())
            {
                feeLines.Clear();
                cashDebitLines = debitLines;
            }

            var mainCreditLine = creditLines.OrderByDescending(l => l.Credit).FirstOrDefault();
            var newFeeAmount = feeLines.Sum(l => l.Debit);
            var newFeeAccountId = newFeeAmount > 0 ? feeLines.First().AccountId : (int?)null;
            var newAmount = mainCreditLine != null ? creditLines.Sum(l => l.Credit) : cashDebitLines.Sum(l => l.Debit);
            var newCashAccountId = cashDebitLines.Any() ? cashDebitLines.First().AccountId : receiptVoucher.CashAccountId;
            var newFromAccountId = mainCreditLine?.AccountId ?? receiptVoucher.FromAccountId;
            var newPaymentMethod = cashDebitLines.Any()
                ? InferVoucherPaymentMethod(accountsMap.GetValueOrDefault(cashDebitLines.First().AccountId), receiptVoucher.PaymentMethod)
                : receiptVoucher.PaymentMethod;
            var newBranchId = overrideBranchId ?? mainCreditLine?.BranchId ?? cashDebitLines.FirstOrDefault()?.BranchId ?? receiptVoucher.BranchId;

            var changedFields = new List<string>();
            if (Math.Abs(receiptVoucher.Amount - newAmount) > 0.01m)
                changedFields.Add($"المبلغ: {oldAmount:N2} ← {newAmount:N2}");
            if (Math.Abs(receiptVoucher.FeeAmount - newFeeAmount) > 0.01m || receiptVoucher.FeeAccountId != newFeeAccountId)
                changedFields.Add($"العمولة: {oldFee:N2} ← {newFeeAmount:N2}");
            if (receiptVoucher.FromAccountId != newFromAccountId)
            {
                var oldAccName = accountsMap.TryGetValue(receiptVoucher.FromAccountId, out var oa) ? oa.NameAr : receiptVoucher.FromAccountId.ToString();
                var newAccName = accountsMap.TryGetValue(newFromAccountId, out var na) ? na.NameAr : newFromAccountId.ToString();
                changedFields.Add($"الحساب المقابل: {oldAccName} ← {newAccName}");
            }
            if (receiptVoucher.CashAccountId != newCashAccountId)
            {
                var oldAccName = accountsMap.TryGetValue(receiptVoucher.CashAccountId, out var oa) ? oa.NameAr : receiptVoucher.CashAccountId.ToString();
                var newAccName = accountsMap.TryGetValue(newCashAccountId, out var na) ? na.NameAr : newCashAccountId.ToString();
                changedFields.Add($"حساب التحصيل: {oldAccName} ← {newAccName}");
            }
            if (receiptVoucher.PaymentMethod != newPaymentMethod)
                changedFields.Add($"طريقة الدفع: {receiptVoucher.PaymentMethod} ← {newPaymentMethod}");
            if (Math.Abs((receiptVoucher.VoucherDate - entry.EntryDate).TotalMinutes) > 1)
                changedFields.Add($"التاريخ: {receiptVoucher.VoucherDate:yyyy-MM-dd} ← {entry.EntryDate:yyyy-MM-dd}");
            if ((receiptVoucher.Description ?? "").Trim() != (entry.Description ?? "").Trim())
                changedFields.Add($"البيان: \"{(receiptVoucher.Description ?? "-")}\" ← \"{(entry.Description ?? "-")}\"");
            if (receiptVoucher.BranchId.HasValue && newBranchId.HasValue && receiptVoucher.BranchId != newBranchId)
                changedFields.Add($"الفرع: #{receiptVoucher.BranchId} ← #{newBranchId}");

            if (changedFields.Any())
            {
                var summary = string.Join(" | ", changedFields);
                items.Add(new VoucherSyncItemDto(
                    "RV",
                    receiptVoucher.VoucherNumber,
                    entry.EntryNumber,
                    entry.EntryDate,
                    entry.Description,
                    oldAmount,
                    newAmount,
                    oldFee,
                    newFeeAmount,
                    changedFields,
                    summary));

                if (!dryRun)
                {
                    receiptVoucher.VoucherDate = entry.EntryDate;
                    receiptVoucher.Amount = newAmount;
                    receiptVoucher.FeeAmount = newFeeAmount;
                    receiptVoucher.FeeAccountId = newFeeAccountId;
                    if (cashDebitLines.Any())
                    {
                        receiptVoucher.CashAccountId = cashDebitLines.First().AccountId;
                        receiptVoucher.PaymentMethod = newPaymentMethod;
                    }
                    if (mainCreditLine != null)
                    {
                        if (!mainCreditLine.CustomerId.HasValue && receiptVoucher.CustomerId.HasValue && mainCreditLine.AccountId == receiptVoucher.FromAccountId)
                            mainCreditLine.CustomerId = receiptVoucher.CustomerId;
                        if (!mainCreditLine.EmployeeId.HasValue && receiptVoucher.EmployeeId.HasValue && mainCreditLine.AccountId == receiptVoucher.FromAccountId)
                            mainCreditLine.EmployeeId = receiptVoucher.EmployeeId;

                        receiptVoucher.FromAccountId = mainCreditLine.AccountId;
                        receiptVoucher.CustomerId = mainCreditLine.CustomerId ?? receiptVoucher.CustomerId;
                        receiptVoucher.EmployeeId = mainCreditLine.EmployeeId ?? receiptVoucher.EmployeeId;
                    }
                    receiptVoucher.Description = entry.Description;
                    receiptVoucher.CostCenter = entry.CostCenter;
                    receiptVoucher.BranchId = newBranchId;
                    receiptVoucher.JournalEntryId ??= entry.Id;
                    receiptVoucher.UpdatedAt = now;

                    if (receiptVoucher.OrderId.HasValue && Math.Abs(oldAmount - newAmount) > 0.01m)
                    {
                        var linkedOrder = await db.Orders.FindAsync(receiptVoucher.OrderId.Value);
                        if (linkedOrder != null)
                        {
                            linkedOrder.PaidAmount = Math.Clamp((linkedOrder.PaidAmount - oldAmount) + receiptVoucher.Amount, 0, linkedOrder.TotalAmount);
                            linkedOrder.PaymentStatus = linkedOrder.PaidAmount >= linkedOrder.TotalAmount - 0.01m
                                ? PaymentStatus.Paid
                                : (linkedOrder.PaidAmount > 0 ? PaymentStatus.PartiallyPaid : PaymentStatus.Pending);
                            linkedOrder.UpdatedAt = now;
                        }
                    }
                }
            }
        }

        return items;
    }
}
