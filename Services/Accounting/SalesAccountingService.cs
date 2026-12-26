using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Sportive.API.Data;
using Sportive.API.Models;
using Sportive.API.Utils;
using Sportive.API.Interfaces;
using Sportive.API.DTOs;
using MK = Sportive.API.Utils.MappingKeys;

namespace Sportive.API.Services;

/// <summary>
/// خدمة مخصصة لقيود المبيعات: فواتير البيع + المرتجعات
/// تعتمد على AccountingCoreService للـ helpers المشتركة
/// </summary>
public class SalesAccountingService
{
    private readonly AppDbContext _db;
    private readonly AccountingCoreService _core;
    private readonly ILogger<SalesAccountingService> _logger;
    private readonly ITranslator _t;

    public SalesAccountingService(
        AppDbContext db,
        AccountingCoreService core,
        ILogger<SalesAccountingService> logger,
        ITranslator t)
    {
        _db   = db;
        _core = core;
        _logger = logger;
        _t = t;
    }

    // ══════════════════════════════════════════════════════
    // فاتورة مبيعات — Invoice
    // â•â•â•â•â•â•â•â•â•â•â•â•â•â•â•â•â•â•â•â•â•â•â•â•â•â•â•â•â•â•â•â•â•â•â•â•â•â•â•â•â•â•â•â•â•â•â•â•â•â•â•â•â•â•
    public async Task PostSalesOrderAsync(Order order, DateTime? overrideDate = null)
    {
        if (order.Customer == null && order.CustomerId > 0)
        {
            var found = await _db.Customers.AsNoTracking().FirstOrDefaultAsync(c => c.Id == order.CustomerId);
            if (found != null) order.Customer = found;
        }

        if (order.Items == null || !order.Items.Any())
        {
            try { await _db.Entry(order).Collection(o => o.Items).LoadAsync(); } catch { }
        }

        if (order.DeliveryAddress == null)
        {
            try { await _db.Entry(order).Reference(o => o.DeliveryAddress).LoadAsync(); } catch { }
        }

        var store  = await _db.StoreInfo.FirstOrDefaultAsync(s => s.StoreConfigId == 1);
        var vatRate = (store?.VatRatePercent ?? 0) / 100m;

        var mapDict = await _core.GetSafeSystemMappingsAsync();

        string salesRevAcct  = $"ID:{await _core.GetRequiredMappedAccountAsync(MK.Sales, mapDict)}";
        string salesDiscAcct = $"ID:{await _core.GetRequiredMappedAccountAsync(MK.SalesDiscount, mapDict)}";
        string inventoryAcct = $"ID:{await _core.GetRequiredMappedAccountAsync(MK.Inventory, mapDict)}";
        string cogsAcct      = $"ID:{await _core.GetRequiredMappedAccountAsync(MK.COGS, mapDict)}";

        // ── Employee (Sales Person) ──────────────────────────
        int? employeeId = null;
        if (!string.IsNullOrEmpty(order.SalesPersonId))
        {
            // 1. Check if it's a direct Employee ID (numeric)
            if (int.TryParse(order.SalesPersonId, out int parsedId))
            {
                employeeId = parsedId;
            }
            else 
            {
                // 2. Try direct AppUserId link
                employeeId = await _db.Employees
                    .Where(e => e.AppUserId == order.SalesPersonId)
                    .Select(e => (int?)e.Id)
                    .FirstOrDefaultAsync();

                // 3. Fallback: Try matching by Email if user has one
                if (employeeId == null)
                {
                    var user = await _db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == order.SalesPersonId);
                    if (user != null && !string.IsNullOrEmpty(user.Email))
                    {
                        employeeId = await _db.Employees
                            .Where(e => e.Email == user.Email)
                            .Select(e => (int?)e.Id)
                            .FirstOrDefaultAsync();
                    }
                }
            }
        }

        // ── Customer Account ─────────────────────────────────
        string receivablesAcct;
        if (order.Customer?.MainAccountId != null)
        {
            receivablesAcct = $"ID:{order.Customer.MainAccountId}";
        }
        else
        {
            receivablesAcct = $"ID:{await _core.GetRequiredMappedAccountAsync(MK.Customer, mapDict)}";
        }

        string deliveryRevAcct = !string.IsNullOrEmpty(store?.DeliveryRevenueAccountId)
            ? $"ID:{store.DeliveryRevenueAccountId}"
            : $"ID:{await _core.GetRequiredMappedAccountAsync(MK.DeliveryRevenue, mapDict)}";

        string vatAcct = !string.IsNullOrEmpty(store?.StoreVatAccountId)
            ? $"ID:{store.StoreVatAccountId}"
            : $"ID:{await _core.GetRequiredMappedAccountAsync(MK.VatOutput, mapDict)}";

        var lines = new List<(string code, decimal debit, decimal credit, string desc)>();

        // ── 1. Credits: Revenue + VAT + Delivery ─────────────
        decimal totalOriginalNetRevenue = 0;
        decimal totalActualVatAmount    = 0;
        decimal totalNetDiscount        = 0;
        decimal totalGrossDiscount      = 0;

        if (order.Items != null && order.Items.Any())
        {
            foreach (var item in order.Items)
            {
                decimal rate = (item.VatRateApplied ?? 0) / 100m;
                
                // Original Gross & Net
                decimal itemOriginalTotal = item.OriginalUnitPrice * item.Quantity;
                decimal itemOriginalNet   = item.HasTax 
                    ? Math.Round(itemOriginalTotal / (1 + rate), 2)
                    : itemOriginalTotal;
                
                // Actual Gross & Net (After discount)
                decimal itemActualTotal   = item.TotalPrice;
                decimal itemActualNet     = item.HasTax
                    ? Math.Round(itemActualTotal / (1 + rate), 2)
                    : itemActualTotal;

                totalOriginalNetRevenue += itemOriginalNet;
                totalActualVatAmount    += item.ItemVatAmount;
                totalNetDiscount        += (itemOriginalNet - itemActualNet);
                totalGrossDiscount      += (itemOriginalTotal - itemActualTotal);
            }
        }
        else
        {
            // Fallback for items-less orders (unlikely in new flow)
            totalOriginalNetRevenue = Math.Round(order.SubTotal / (1 + vatRate), 2);
            totalActualVatAmount    = order.SubTotal - totalOriginalNetRevenue;
        }

        lines.Add((salesRevAcct, 0, totalOriginalNetRevenue, _t.Get("Accounting.SalesRevenueDesc", order.OrderNumber)));
        
        if (totalActualVatAmount > 0)
            lines.Add((vatAcct, 0, totalActualVatAmount, _t.Get("Accounting.SalesTaxDesc", store?.VatRatePercent ?? 0, order.OrderNumber)));
        
        if (order.DeliveryFee > 0)
        {
            lines.Add((deliveryRevAcct, 0, order.DeliveryFee, _t.Get("Accounting.DeliveryRevenueDesc", order.OrderNumber)));
        }
        else if (order.FulfillmentType == FulfillmentType.Delivery && !string.IsNullOrEmpty(order.DeliveryAddress?.City))
        {
            // ✅ Free Shipping Logic: record as revenue vs discount
            // ✅ Optimized: load only active zones with non-zero fees, then match in memory
            //    (avoids full ToListAsync() on every invoice — only zones with IsActive=true and Fee>0)
            var city = order.DeliveryAddress.City.Trim().ToLower();
            var activeZones = await _db.ShippingZones
                .AsNoTracking()
                .Where(z => z.IsActive && z.Fee > 0)
                .Select(z => new { z.Fee, z.Governorates })
                .ToListAsync();
            var matchedZone = activeZones.FirstOrDefault(z => z.Governorates != null && z.Governorates.ToLower().Split(',').Any(g => g.Trim() == city));

            if (matchedZone != null && matchedZone.Fee > 0)
            {
                lines.Add((deliveryRevAcct, 0, matchedZone.Fee, _t.Get("Accounting.FreeShippingRevenueDesc", order.OrderNumber)));
                lines.Add((salesDiscAcct, matchedZone.Fee, 0, _t.Get("Accounting.FreeShippingDiscountDesc", order.OrderNumber)));
            }
        }

        // ── 2. Debits: Discount + Cash/Credit Routing ─────────
        
        // Manual/Coupon discount handling
        decimal manualNetDisc = 0;
        if (order.DiscountAmount > 0)
        {
             // If order has a global discount (manual), we net-ify it to keep math perfect
             manualNetDisc = Math.Round(order.DiscountAmount / (1 + vatRate), 2);
             lines.Add((salesDiscAcct, manualNetDisc, 0, _t.Get("Accounting.ManualDiscountDesc", order.OrderNumber, order.DiscountAmount)));
        }

        // Prepaid payment discount handling
        decimal prepaidNetDisc = 0;
        if (order.PrepaidDiscount > 0)
        {
             prepaidNetDisc = Math.Round(order.PrepaidDiscount / (1 + vatRate), 2);
             lines.Add((salesDiscAcct, prepaidNetDisc, 0, $"خصم الدفع الإلكتروني المسبق لطلب #{order.OrderNumber} ({order.PrepaidDiscount} ج.م)"));
        }

        // Loyalty points discount handling
        decimal loyaltyNetDisc = 0;
        if (order.LoyaltyDiscountAmount > 0)
        {
             loyaltyNetDisc = Math.Round(order.LoyaltyDiscountAmount / (1 + vatRate), 2);
             lines.Add((salesDiscAcct, loyaltyNetDisc, 0, $"خصم نقاط الولاء لفاتورة #{order.OrderNumber} ({order.LoyaltyPointsRedeemed} نقطة)"));
        }

        // Fix: Subtract manualNetDisc, prepaidNetDisc and loyaltyNetDisc from totalNetDiscount to prevent double-counting distributed global discounts
        decimal remainingPromoDisc = Math.Round(totalNetDiscount - manualNetDisc - prepaidNetDisc - loyaltyNetDisc, 2);
        if (remainingPromoDisc > 0.05m)
        {
            lines.Add((salesDiscAcct, remainingPromoDisc, 0, _t.Get("Accounting.OfferDiscountDesc", order.OrderNumber, totalGrossDiscount)));
        }

        // ✅ ROBUSTNESS: Ensure payments are loaded and fresh
        if (order.Payments == null || !order.Payments.Any())
        {
            await _db.Entry(order).Collection(o => o.Payments).LoadAsync();
        }

        // 🔑 NON-POS PAYMENTS: Website and Admin orders are ALWAYS
        // settled via a SEPARATE ReceiptVoucher (PMT entry) either at Confirmed or Delivered.
        // The SalesInvoice must ALWAYS record the full amount as Debit Customer (receivable debt),
        // regardless of PaidAmount or Payments collection. Embedding cash debits here would cause
        // a double-debit on the cash account when combined with the PMT entry.
        bool isNonPosOrder = order.Source != OrderSource.POS;

        decimal handledPaidAmt = 0;
        var payments = isNonPosOrder
            ? new List<OrderPayment>()  // Always treat as unpaid in SalesInvoice; PMT handles settlement
            : (order.Payments?.Where(p => p.Amount > 0 && p.Method != PaymentMethod.Credit).ToList()
               ?? new List<OrderPayment>());

        if (payments.Any())
        {
            foreach (var p in payments)
            {
                if (p.Method == PaymentMethod.CustomerBalance)
                {
                    // CustomerBalance: Customer uses their stored credit balance to pay.
                    // This is debited directly to the Receivables account (1103), reducing the customer's credit balance.
                    // We do NOT debit POS Cash, to avoid introducing phantom cash in the shift/daily closing.
                    lines.Add((receivablesAcct, p.Amount, 0, "تسديد باستخدام رصيد العميل المتاح"));
                    handledPaidAmt += p.Amount;
                }
                else
                {
                    var cashAcct = await _core.GetMappedCashAccountAsync(p.Method, order.Source, mapDict);
                    string methodLabel = _core.GetMethodLabel(p.Method);
                    lines.Add((cashAcct, p.Amount, 0, _t.Get("Accounting.CollectionDesc", methodLabel, order.OrderNumber)));
                    handledPaidAmt += p.Amount;
                }
            }
        }
        else if (!isNonPosOrder)
        {
            // Legacy Note Parsing Fallback (Only for older orders)
            var splits = _core.ParseMixedPayments(order.AdminNotes);
            if (splits.Count > 0)
            {
                foreach (var (m, v) in splits)
                {
                    var cashAcct = await _core.GetMappedCashAccountAsync(m, order.Source, mapDict);
                    lines.Add((cashAcct, v, 0, _t.Get("Accounting.CollectionDesc", _core.GetMethodLabel(m), order.OrderNumber)));
                    handledPaidAmt += v;
                }
            }
            else if (order.PaymentMethod != PaymentMethod.Credit && order.PaidAmount > 0)
            {
                if (order.PaymentMethod == PaymentMethod.CustomerBalance)
                {
                    lines.Add((receivablesAcct, order.PaidAmount, 0, "تسديد باستخدام رصيد العميل المتاح"));
                }
                else
                {
                    var cashAcct = await _core.GetMappedCashAccountAsync(order.PaymentMethod, order.Source, mapDict);
                    decimal payAmt = order.PaidAmount;
                    lines.Add((cashAcct, payAmt, 0, _t.Get("Accounting.CollectionDesc", _core.GetMethodLabel(order.PaymentMethod), order.OrderNumber)));
                }
                handledPaidAmt = order.PaidAmount;
            }
        }

        // ⚠️ STRICT VALIDATION: No silent adjustments or magic fixes.
        // For website digital payments, handledPaidAmt is intentionally 0 (settled via separate PMT entry).
        decimal expectedHandled = isNonPosOrder ? 0 : order.PaidAmount;
        if (Math.Abs(handledPaidAmt - expectedHandled) > 0.01m)
        {
            throw new InvalidOperationException(_t.Get("Accounting.PaymentMismatchError", order.PaidAmount, handledPaidAmt));
        }

        // Remaining debt → Receivables
        // For website digital payments: full amount is always receivable (settled via PMT entry separately)
        var remainingDebt = isNonPosOrder
            ? Math.Round(order.TotalAmount, 2)
            : Math.Round(order.TotalAmount - handledPaidAmt, 2);

        if (Math.Abs(remainingDebt) > 0.01m)
            lines.Add((receivablesAcct, remainingDebt, 0, _t.Get("Accounting.DebtRecognitionDesc", order.OrderNumber)));

        // ── 2.5 Final Balancing Check ────────────────────────
        decimal sumDr = lines.Sum(l => l.debit);
        decimal sumCr = lines.Sum(l => l.credit);
        decimal diff = Math.Round(sumDr - sumCr, 2);
        
        if (Math.Abs(diff) > 0.001m)
        {
            if (diff < 0)
            {
                // Debits are less than Credits: route any unallocated order discount/rounding difference to Sales Discount debit
                // Skip the free-shipping coverage line so it always matches the shipping revenue line cleanly
                decimal missingDebit = Math.Abs(diff);
                string freeShipDesc = _t.Get("Accounting.FreeShippingDiscountDesc", order.OrderNumber);
                var discLineIdx = lines.FindIndex(l => l.code == salesDiscAcct && l.desc != freeShipDesc);
                if (discLineIdx != -1)
                {
                    var target = lines[discLineIdx];
                    lines[discLineIdx] = (target.code, target.debit + missingDebit, target.credit, target.desc);
                }
                else
                {
                    lines.Add((salesDiscAcct, missingDebit, 0, _t.Get("Accounting.OfferDiscountDesc", order.OrderNumber, missingDebit)));
                }
            }
            else if (diff > 0)
            {
                var revLineIdx = lines.FindIndex(l => l.code == salesRevAcct);
                if (revLineIdx != -1)
                {
                    var target = lines[revLineIdx];
                    lines[revLineIdx] = (target.code, target.debit, target.credit + diff, target.desc);
                }
                else
                {
                    lines.Add((salesRevAcct, 0, diff, _t.Get("Accounting.SalesRevenueDesc", order.OrderNumber)));
                }
            }
        }

        // ── 3. COGS / Inventory (FIFO-aware with fallback to Product.CostPrice) ──
        decimal totalCost = await CalculateOrderCogsFromFifoAsync(order, order.Items);

        if (totalCost > 0)
        {
            lines.Add((cogsAcct,      totalCost, 0,         _t.Get("Accounting.CogsDesc", order.OrderNumber)));
            lines.Add((inventoryAcct, 0,         totalCost, _t.Get("Accounting.InventoryOutDesc", order.OrderNumber)));
        }

        var entryDate = overrideDate ?? TimeHelper.GetEgyptBusinessDayDate(order.CreatedAt);
        var entry = await _core.PostEntryAsync(
            type:        JournalEntryType.SalesInvoice,
            reference:   order.OrderNumber,
            description: _t.Get("Accounting.SalesEntryMainDesc", order.OrderNumber, order.Customer?.FullName ?? ""),
            date:        entryDate,
            lines:       lines,
            orderId:     order.Id,
            customerId:  order.CustomerId,
            source:      order.Source,
            employeeId:  employeeId,
            createdAt:   entryDate
        );
    }

    public async Task PostSalesReturnAsync(Order order, int? refundAccountId = null, bool refundShipping = false, bool chargeReturnShipping = false, decimal returnShippingFee = 0, bool isReturnedFromCourier = false, DateTime? overrideDate = null)
    {
        // ── 1. تأكد من تحميل العناصر والمنتجات ──
        if (order.Items == null || !order.Items.Any())
            try { await _db.Entry(order).Collection(o => o.Items).LoadAsync(); } catch { }

        if (order.Items != null && order.Items.Any(i => i.Product == null))
        {
            try
            {
                var productIds = order.Items.Where(i => i.ProductId.HasValue)
                                            .Select(i => i.ProductId!.Value).Distinct().ToList();
                var products = await _db.Products.AsNoTracking()
                                        .Where(p => productIds.Contains(p.Id)).ToListAsync();
                foreach (var item in order.Items)
                    item.Product ??= products.FirstOrDefault(p => p.Id == item.ProductId);
            }
            catch { }
        }

        // ── 2. جلب الحسابات المحاسبية ──
        var mapDict = await _core.GetSafeSystemMappingsAsync();
        var store   = await _db.StoreInfo.FirstOrDefaultAsync(s => s.StoreConfigId == 1);

        string salesReturnAcct = $"ID:{await _core.GetRequiredMappedAccountAsync(MK.SalesReturn,   mapDict)}";
        string salesDiscAcct   = $"ID:{await _core.GetRequiredMappedAccountAsync(MK.SalesDiscount, mapDict)}";
        string cogsAcct        = $"ID:{await _core.GetRequiredMappedAccountAsync(MK.COGS,          mapDict)}";
        string inventoryAcct   = $"ID:{await _core.GetRequiredMappedAccountAsync(MK.Inventory,     mapDict)}";
        string deliveryRevAcct = !string.IsNullOrEmpty(store?.DeliveryRevenueAccountId)
            ? $"ID:{store.DeliveryRevenueAccountId}"
            : $"ID:{await _core.GetRequiredMappedAccountAsync(MK.DeliveryRevenue, mapDict)}";
        string receivablesAcct = order.Customer?.MainAccountId != null
            ? $"ID:{order.Customer.MainAccountId}"
            : $"ID:{await _core.GetRequiredMappedAccountAsync(MK.Customer, mapDict)}";

        // ── 3. حساب الأرقام من الأصناف ──
        decimal totalGrossReturn = 0; // السعر الأصلي قبل الخصم  → مدين: مرتجع مبيعات
        decimal totalNetDiscount = 0; // قيمة الخصم الممنوح       → دائن: إلغاء الخصم
        decimal totalNetReturn   = 0; // صافي قيمة البضاعة        → دائن: العملاء
        decimal totalVatReturn   = 0; // الضريبة المضافة           → مدين ثم دائن
        decimal totalCostReturn  = 0; // تكلفة البضاعة             → مدين: مخزن / دائن: COGS

        if (order.Items != null)
        {
            foreach (var item in order.Items)
            {
                decimal rate = (item.VatRateApplied ?? 0) / 100m;
                decimal originalNet = item.HasTax
                    ? Math.Round((item.OriginalUnitPrice * item.Quantity) / (1 + rate), 2)
                    : item.OriginalUnitPrice * item.Quantity;
                decimal actualNet = item.HasTax
                    ? Math.Round(item.TotalPrice / (1 + rate), 2)
                    : item.TotalPrice;

                totalGrossReturn += originalNet;
                totalNetDiscount += originalNet - actualNet;
                totalNetReturn   += actualNet;
                totalVatReturn   += item.ItemVatAmount;
            }
            totalCostReturn = await CalculateOrderCogsFromFifoAsync(order, order.Items);
        }

        // ── 4. بناء القيد المتوازن رياضياً ──
        //
        // مدين  مرتجع مبيعات        = totalGrossReturn
        // مدين  ضريبة المخرجات      = totalVatReturn          [إن وجدت]
        // مدين  إيراد الشحن (إلغاء) = deliveryFeeToRefund     [refundShipping]
        // مدين  مخزن الشحن/الرئيسي  = totalCostReturn
        // ──────────────────────────────────────────
        // دائن  الخصم الممنوح        = totalNetDiscount        [إن وجد]
        // دائن  العملاء (استرداد)    = totalNetReturn + totalVatReturn + deliveryFeeToRefund
        // دائن  تكلفة البضاعة COGS   = totalCostReturn
        //
        // الإجمالان متساويان دائماً (هوية رياضية) ✓

        var lines = new List<(string code, decimal debit, decimal credit, string desc)>();

        // [ مدين ] مرتجع مبيعات (بالسعر الأصلي قبل الخصم)
        if (totalGrossReturn > 0)
            lines.Add((salesReturnAcct, totalGrossReturn, 0,
                _t.Get("Accounting.SalesReturnDesc", order.OrderNumber)));

        // [ مدين ] ضريبة المخرجات
        if (totalVatReturn > 0)
        {
            string vatAcct = !string.IsNullOrEmpty(store?.StoreVatAccountId)
                ? $"ID:{store.StoreVatAccountId}"
                : $"ID:{await _core.GetRequiredMappedAccountAsync(MK.VatOutput, mapDict)}";
            lines.Add((vatAcct, totalVatReturn, 0,
                _t.Get("Accounting.SalesReturnTaxDesc", order.OrderNumber)));
        }

        // [ مدين ] إلغاء إيراد الشحن (إذا كان المفروض يُرد الشحن للعميل - مثلاً عيب تصنيع)
        decimal deliveryFeeToRefund = 0;
        if (refundShipping && order.DeliveryFee > 0)
        {
            deliveryFeeToRefund = order.DeliveryFee;
            lines.Add((deliveryRevAcct, deliveryFeeToRefund, 0,
                $"إلغاء إيراد الشحن - طلب #{order.OrderNumber}"));
        }

        // [ مدين ] مخزن شركة الشحن أو المخزن الرئيسي (ترجع البضاعة للمخزن)
        if (totalCostReturn > 0)
        {
            string returnInventoryAcct = inventoryAcct;
            if (isReturnedFromCourier &&
                mapDict.TryGetValue(MK.CourierInventory.ToLower(), out var courierInvId) &&
                courierInvId.HasValue)
            {
                returnInventoryAcct = $"ID:{courierInvId.Value}";
            }
            lines.Add((returnInventoryAcct, totalCostReturn, 0,
                _t.Get("Accounting.InventoryInDesc")));
        }

        // [ دائن ] إلغاء الخصم الممنوح أصلاً
        if (totalNetDiscount > 0)
            lines.Add((salesDiscAcct, 0, totalNetDiscount,
                $"إلغاء خصم مبيعات مرتجع - طلب #{order.OrderNumber}"));

        // [ دائن ] إلغاء الخصومات على مستوى الطلب (الدفع الإلكتروني المسبق + الكوبون + نقاط الولاء) بالكامل في المرتجع الكامل
        decimal fullOrderActualItemsTotal = order.Items?.Sum(i => i.TotalPrice) ?? totalNetReturn;
        decimal orderLevelDiscountGap = Math.Max(0, Math.Round(fullOrderActualItemsTotal + order.DeliveryFee - order.TotalAmount, 2));

        decimal prepaidDiscToCancel = (order.PrepaidDiscount > 0 && totalNetReturn > 0)
            ? Math.Min(totalNetReturn, Math.Round(order.PrepaidDiscount, 2))
            : 0;
        if (prepaidDiscToCancel > 0)
        {
            lines.Add((salesDiscAcct, 0, prepaidDiscToCancel,
                $"إلغاء خصم الدفع الإلكتروني المسبق - مرتجع طلب #{order.OrderNumber}"));
            totalNetReturn = Math.Round(totalNetReturn - prepaidDiscToCancel, 2);
        }

        decimal loyaltyDiscToCancel = (order.LoyaltyDiscountAmount > 0 && totalNetReturn > 0)
            ? Math.Min(totalNetReturn, Math.Min(Math.Round(order.LoyaltyDiscountAmount, 2), Math.Max(0, orderLevelDiscountGap - prepaidDiscToCancel)))
            : 0;
        if (loyaltyDiscToCancel > 0)
        {
            lines.Add((salesDiscAcct, 0, loyaltyDiscToCancel,
                $"إلغاء خصم نقاط الولاء - مرتجع طلب #{order.OrderNumber}"));
            totalNetReturn = Math.Round(totalNetReturn - loyaltyDiscToCancel, 2);
        }

        decimal couponDiscToCancel = (order.DiscountAmount > 0 && totalNetReturn > 0)
            ? Math.Min(totalNetReturn, Math.Min(Math.Round(order.DiscountAmount, 2), Math.Max(0, orderLevelDiscountGap - prepaidDiscToCancel - loyaltyDiscToCancel)))
            : 0;
        if (couponDiscToCancel > 0)
        {
            lines.Add((salesDiscAcct, 0, couponDiscToCancel,
                $"إلغاء كوبون/خصم يدوي - مرتجع طلب #{order.OrderNumber}"));
            totalNetReturn = Math.Round(totalNetReturn - couponDiscToCancel, 2);
        }

        // [ دائن ] العملاء - صافي قيمة البضاعة المرتجعة (يُحسب في رصيد العميل)
        decimal customerCreditAmount = Math.Round(totalNetReturn + totalVatReturn + deliveryFeeToRefund, 2);
        if (customerCreditAmount > 0)
            lines.Add((receivablesAcct, 0, customerCreditAmount,
                _t.Get("Accounting.SalesReturnDebtReductionDesc", order.Customer?.FullName ?? order.OrderNumber)));

        // [ دائن ] عكس تكلفة البضاعة المباعة (COGS)
        if (totalCostReturn > 0)
            lines.Add((cogsAcct, 0, totalCostReturn,
                _t.Get("Accounting.COGSReturnDesc")));

        // ── 5. تسجيل القيد ──
        await _core.PostEntryAsync(
            type:        JournalEntryType.SalesReturn,
            reference:   order.OrderNumber + "-RTN",
            description: _t.Get("Accounting.SalesReturnMainDesc", order.OrderNumber, order.Customer?.FullName ?? ""),
            date:        overrideDate ?? TimeHelper.GetEgyptTime(),
            lines:       lines,
            orderId:     order.Id,
            customerId:  order.CustomerId,
            source:      order.Source,
            createdAt:   overrideDate ?? TimeHelper.GetEgyptTime()
        );
    }

    public async Task PostPartialSalesReturnAsync(Order order, List<OrderItem> returnedItems, decimal refundAmount, int? refundAccountId = null, bool refundToStoreCredit = false, string? overrideReference = null, DateTime? overrideDate = null, bool chargeReturnShipping = false, decimal returnShippingFee = 0, bool isReturnedFromCourier = false)
    {
        if (order.Customer == null && order.CustomerId > 0)
        {
            var found = await _db.Customers.AsNoTracking().FirstOrDefaultAsync(c => c.Id == order.CustomerId);
            if (found != null) order.Customer = found;
        }

        var reference = overrideReference ?? $"{order.OrderNumber}-PRT-{TimeHelper.GetEgyptTime().Ticks.ToString().Substring(10)}";
        var entryDate = overrideDate ?? TimeHelper.GetEgyptTime();

        var mapDict = await _core.GetSafeSystemMappingsAsync();
        var store = await _db.StoreInfo.FirstOrDefaultAsync(s => s.StoreConfigId == 1);

        string salesReturnAcct = $"ID:{await _core.GetRequiredMappedAccountAsync(MK.SalesReturn,    mapDict)}";
        string salesDiscAcct   = $"ID:{await _core.GetRequiredMappedAccountAsync(MK.SalesDiscount,  mapDict)}";
        string deliveryRevAcct = !string.IsNullOrEmpty(store?.DeliveryRevenueAccountId)
            ? $"ID:{store.DeliveryRevenueAccountId}"
            : $"ID:{await _core.GetRequiredMappedAccountAsync(MK.DeliveryRevenue, mapDict)}";
        
        string receivablesAcct;
        if (order.Customer?.MainAccountId != null)
            receivablesAcct = $"ID:{order.Customer.MainAccountId}";
        else
            receivablesAcct = $"ID:{await _core.GetRequiredMappedAccountAsync(MK.Customer, mapDict)}";

        string inventoryAcct   = $"ID:{await _core.GetRequiredMappedAccountAsync(MK.Inventory,      mapDict)}";
        string cogsAcct        = $"ID:{await _core.GetRequiredMappedAccountAsync(MK.COGS,           mapDict)}";

        var lines = new List<(string code, decimal debit, decimal credit, string desc)>();

        decimal totalGrossReturn = 0;
        decimal totalNetDiscount = 0;
        decimal totalNetReturn  = 0;
        decimal totalVatReturn  = 0;
        decimal totalCostReturn = 0;

        // Ensure Product navigation (for CostPrice) is loaded for all returned items so COGS/Inventory reversal is never skipped
        var missingProductIds = returnedItems
            .Where(i => i.Product == null && i.ProductId.HasValue)
            .Select(i => i.ProductId!.Value)
            .Distinct()
            .ToList();
        if (missingProductIds.Any())
        {
            var productsMap = await _db.Products.AsNoTracking()
                .Where(p => missingProductIds.Contains(p.Id))
                .ToDictionaryAsync(p => p.Id);
            foreach (var item in returnedItems)
            {
                if (item.Product == null && item.ProductId.HasValue && productsMap.TryGetValue(item.ProductId.Value, out var prod))
                {
                    item.Product = prod;
                }
            }
        }

        foreach (var item in returnedItems)
        {
            decimal rate = (item.VatRateApplied ?? 0) / 100m;
            decimal origPrice = item.OriginalUnitPrice > 0 ? item.OriginalUnitPrice : (item.UnitPrice > 0 ? item.UnitPrice : (item.Quantity > 0 ? item.TotalPrice / item.Quantity : 0));
            decimal itemActualTotal   = item.TotalPrice;
            decimal itemOriginalTotal = Math.Max(itemActualTotal, origPrice * item.Quantity);
            decimal itemOriginalNet   = item.HasTax ? Math.Round(itemOriginalTotal / (1 + rate), 2) : itemOriginalTotal;
            decimal itemActualNet     = item.HasTax ? Math.Round(itemActualTotal / (1 + rate), 2) : itemActualTotal;

            if (itemOriginalNet < itemActualNet) itemOriginalNet = itemActualNet;

            totalGrossReturn += itemOriginalNet;
            totalNetDiscount += (itemOriginalNet - itemActualNet);
            totalNetReturn   += itemActualNet;
            totalVatReturn   += item.ItemVatAmount;
        }
        totalCostReturn = await CalculateOrderCogsFromFifoAsync(order, returnedItems);

        if (totalGrossReturn > 0)
        {
            lines.Add((salesReturnAcct, totalGrossReturn, 0, _t.Get("Accounting.PartialReturnNetDesc", order.OrderNumber)));
        }
        else if (totalNetReturn > 0)
        {
            lines.Add((salesReturnAcct, totalNetReturn, 0, _t.Get("Accounting.PartialReturnNetDesc", order.OrderNumber)));
        }

        if (totalNetDiscount > 0)
        {
            lines.Add((salesDiscAcct, 0, totalNetDiscount, $"إلغاء خصم مبيعات مرتجع - طلب #{order.OrderNumber}"));
        }

        // 🎯 إلغاء الخصومات على مستوى الطلب (الدفع المسبق + نقاط الولاء + الكوبون) بنسبة الأصناف المرتجعة من إجمالي الطلب
        decimal totalProportionalOrderDisc = 0;
        if ((order.PrepaidDiscount > 0 || order.LoyaltyDiscountAmount > 0 || order.DiscountAmount > 0) && totalNetReturn > 0)
        {
            if (order.Items == null || !order.Items.Any())
                try { await _db.Entry(order).Collection(o => o.Items).LoadAsync(); } catch { }

            decimal orderActualItemsTotal = order.Items?.Sum(i => i.TotalPrice) ?? 0;
            decimal returnedActualItemsTotal = returnedItems.Sum(i => i.TotalPrice);
            if (orderActualItemsTotal > 0 && returnedActualItemsTotal > 0)
            {
                decimal ratio = returnedActualItemsTotal / orderActualItemsTotal;
                decimal orderLevelGap = Math.Max(0, Math.Round(orderActualItemsTotal + order.DeliveryFee - order.TotalAmount, 2));
                decimal remainingNetCap = totalNetReturn;

                decimal propPrepaid = order.PrepaidDiscount > 0
                    ? Math.Min(remainingNetCap, Math.Min(order.PrepaidDiscount, Math.Round(order.PrepaidDiscount * ratio, 2)))
                    : 0;
                if (propPrepaid > 0)
                {
                    lines.Add((salesDiscAcct, 0, propPrepaid, $"إلغاء خصم الدفع الإلكتروني المسبق (نسبة المرتجع) - طلب #{order.OrderNumber}"));
                    totalProportionalOrderDisc += propPrepaid;
                    remainingNetCap = Math.Max(0, remainingNetCap - propPrepaid);
                }

                decimal effectiveOrderLoyalty = Math.Min(order.LoyaltyDiscountAmount, Math.Max(0, orderLevelGap - order.PrepaidDiscount));
                decimal propLoyalty = effectiveOrderLoyalty > 0
                    ? Math.Min(remainingNetCap, Math.Min(effectiveOrderLoyalty, Math.Round(effectiveOrderLoyalty * ratio, 2)))
                    : 0;
                if (propLoyalty > 0)
                {
                    lines.Add((salesDiscAcct, 0, propLoyalty, $"إلغاء خصم نقاط الولاء (نسبة المرتجع) - طلب #{order.OrderNumber}"));
                    totalProportionalOrderDisc += propLoyalty;
                    remainingNetCap = Math.Max(0, remainingNetCap - propLoyalty);
                }

                decimal effectiveOrderCoupon = Math.Min(order.DiscountAmount, Math.Max(0, orderLevelGap - order.PrepaidDiscount - effectiveOrderLoyalty));
                decimal propCoupon = effectiveOrderCoupon > 0
                    ? Math.Min(remainingNetCap, Math.Min(effectiveOrderCoupon, Math.Round(effectiveOrderCoupon * ratio, 2)))
                    : 0;
                if (propCoupon > 0)
                {
                    lines.Add((salesDiscAcct, 0, propCoupon, $"إلغاء كوبون/خصم يدوي (نسبة المرتجع) - طلب #{order.OrderNumber}"));
                    totalProportionalOrderDisc += propCoupon;
                }
            }
        }

        if (totalProportionalOrderDisc > 0)
        {
            // Adjust caller-provided refundAmount if it did not already deduct proportional order-level discounts
            decimal rawRefundBeforeOrderDisc = Math.Round(totalNetReturn + totalVatReturn, 2);
            if (Math.Abs(refundAmount - rawRefundBeforeOrderDisc) <= 0.05m)
            {
                refundAmount = Math.Max(0, Math.Round(refundAmount - totalProportionalOrderDisc, 2));
            }
        }

        if (totalVatReturn > 0)
        {
            string vatAcct = !string.IsNullOrEmpty(store?.StoreVatAccountId)
                ? $"ID:{store.StoreVatAccountId}"
                : $"ID:{await _core.GetRequiredMappedAccountAsync(MK.VatOutput, mapDict)}";
            lines.Add((vatAcct, totalVatReturn, 0, _t.Get("Accounting.PartialReturnTaxCancelDesc", order.OrderNumber)));
        }

        decimal totalRefundValue = totalNetReturn + totalVatReturn; // Excludes shipping for partial returns

        // 🎯 طلبات المتجر الإلكتروني (Online Store / Website):
        // في طلبات المتجر (وخاصة بعد التسليم)، المرتجع لا يتم صرفه نقداً من درج نقدية الموقع
        // بل يُثبت كاستحقاق ورصيد في حساب العميل (ذمم مدينة - العملاء)
        // ما لم يتم تحديد حساب صرف محدد (RefundAccountId).
        if (order.Source != OrderSource.POS && !refundAccountId.HasValue)
        {
            refundToStoreCredit = true;
        }

        // ✅ ROBUST MULTI-RETURN DEBT LOGIC:
        // We calculate how much of the original debt is still "remaining" after previous returns.
        // This prevents the system from "forgetting" previous debt reductions and over-crediting the customer.
        int receivablesAcctId = int.Parse(receivablesAcct.Replace("ID:", ""));
        decimal alreadySettledDebt = await _db.JournalLines
            .Where(l => l.JournalEntry.OrderId == order.Id 
                     && l.JournalEntry.Type == JournalEntryType.SalesReturn 
                     && l.AccountId == receivablesAcctId)
            .SumAsync(l => l.Credit);

        decimal originalDebt = Math.Round(order.TotalAmount - order.PaidAmount, 2);
        decimal currentRemainingDebt = Math.Max(0, originalDebt - alreadySettledDebt);

        decimal amountToCustomerCredit;
        decimal amountToCashRefund;

        if (refundToStoreCredit)
        {
            amountToCustomerCredit = refundAmount;
            amountToCashRefund = 0;
        }
        else
        {
            decimal amountToCustomerCreditRaw = Math.Min(currentRemainingDebt, refundAmount);
            amountToCustomerCredit = amountToCustomerCreditRaw;
            amountToCashRefund = Math.Round(refundAmount - amountToCustomerCreditRaw, 2);
        }

        if (amountToCashRefund > 0)
        {
            string cashId;
            if (order.PaymentMethod == PaymentMethod.CustomerBalance)
            {
                cashId = receivablesAcct;
            }
            else
            {
                cashId = refundAccountId.HasValue
                    ? $"ID:{refundAccountId.Value}"
                    : await _core.GetMappedCashAccountAsync(order.PaymentMethod, order.Source, mapDict);
            }
            lines.Add((cashId, 0, amountToCashRefund, _t.Get("Accounting.PartialReturnCashRefundDesc", _core.GetMethodLabel(order.PaymentMethod), order.OrderNumber)));
        }

        if (amountToCustomerCredit > 0)
        {
            lines.Add((receivablesAcct, 0, amountToCustomerCredit, _t.Get("Accounting.PartialReturnDebtReductionDesc", order.OrderNumber)));
        }

        if (totalCostReturn > 0)
        {
            string returnInventoryAcct = inventoryAcct;
            if (isReturnedFromCourier &&
                mapDict.TryGetValue(MK.CourierInventory.ToLower(), out var courierInvId) &&
                courierInvId.HasValue)
            {
                returnInventoryAcct = $"ID:{courierInvId.Value}";
            }

            lines.Add((returnInventoryAcct, totalCostReturn, 0,              _t.Get("Accounting.PartialInventoryInDesc")));
            lines.Add((cogsAcct,      0,               totalCostReturn, _t.Get("Accounting.PartialCogsReductionDesc")));
        }

        await _core.PostEntryAsync(
            type:        JournalEntryType.SalesReturn,
            reference:   reference,
            description: _t.Get("Accounting.PartialReturnUnifiedMainDesc", order.OrderNumber, returnedItems.Count),
            date:        entryDate,
            lines:       lines,
            orderId:     order.Id,
            customerId:  order.CustomerId,
            source:      order.Source,
            createdAt:   entryDate
        );
    }

    public async Task PostDirectSalesReturnAsync(DirectReturnDto dto, string returnNumber, decimal totalCost, DateTime? overrideDate = null)
    {
        var mapDict = await _core.GetSafeSystemMappingsAsync();
        var store   = await _db.StoreInfo.FirstOrDefaultAsync(s => s.StoreConfigId == 1);

        string salesReturnAcct = $"ID:{await _core.GetRequiredMappedAccountAsync(MK.SalesReturn, mapDict)}";
        string inventoryAcct   = $"ID:{await _core.GetRequiredMappedAccountAsync(MK.Inventory,   mapDict)}";
        string cogsAcct        = $"ID:{await _core.GetRequiredMappedAccountAsync(MK.COGS,        mapDict)}";

        string receivablesAcct;
        if (dto.CustomerId.HasValue)
        {
            var customer = await _db.Customers.FindAsync(dto.CustomerId.Value);
            if (customer?.MainAccountId != null)
                receivablesAcct = $"ID:{customer.MainAccountId}";
            else
                receivablesAcct = $"ID:{await _core.GetRequiredMappedAccountAsync(MK.Customer, mapDict)}";
        }
        else
        {
            receivablesAcct = $"ID:{await _core.GetRequiredMappedAccountAsync(MK.Customer, mapDict)}";
        }

        var lines = new List<(string code, decimal debit, decimal credit, string desc)>();

        decimal totalGrossAmount = 0;
        decimal totalVatAmount   = 0;

        foreach (var item in dto.Items)
        {
            var itemTotal = item.UnitPrice * item.Quantity;
            totalGrossAmount += itemTotal;

            if (item.HasTax)
            {
                var rate = (item.VatRate ?? store?.VatRatePercent ?? 0) / 100m;
                var net = Math.Round(itemTotal / (1 + rate), 2);
                totalVatAmount += (itemTotal - net);
            }
        }

        decimal totalNetReturn = totalGrossAmount - totalVatAmount;

        lines.Add((salesReturnAcct, totalNetReturn, 0, _t.Get("Accounting.DirectReturnNetDesc", returnNumber)));
        if (totalVatAmount > 0)
        {
            string vatAcct = !string.IsNullOrEmpty(store?.StoreVatAccountId)
                ? $"ID:{store.StoreVatAccountId}"
                : $"ID:{await _core.GetRequiredMappedAccountAsync(MK.VatOutput, mapDict)}";
            lines.Add((vatAcct, totalVatAmount, 0, _t.Get("Accounting.DirectReturnTaxDesc", returnNumber)));
        }

        if ((dto.RefundMethod == PaymentMethod.Credit || dto.RefundMethod == PaymentMethod.CustomerBalance) && dto.CustomerId.HasValue)
        {
            lines.Add((receivablesAcct, 0, totalGrossAmount, _t.Get("Accounting.DirectReturnCreditDesc", dto.CustomerName ?? dto.CustomerId.Value.ToString())));
        }
        else
        {
            string cashId = dto.RefundAccountId.HasValue
                ? $"ID:{dto.RefundAccountId.Value}"
                : await _core.GetMappedCashAccountAsync(dto.RefundMethod, OrderSource.POS, mapDict);

            string methodLabel = _core.GetMethodLabel(dto.RefundMethod);
            lines.Add((cashId, 0, totalGrossAmount, _t.Get("Accounting.DirectReturnCashDesc", methodLabel, returnNumber)));
        }

        if (totalCost > 0)
        {
            lines.Add((inventoryAcct, totalCost, 0,         _t.Get("Accounting.DirectInventoryInDesc")));
            lines.Add((cogsAcct,      0,         totalCost, _t.Get("Accounting.DirectCogsReductionDesc")));
        }

        var entryDate = overrideDate ?? TimeHelper.GetEgyptTime();

        await _core.PostEntryAsync(
            type:        JournalEntryType.SalesReturn,
            reference:   returnNumber,
            description: _t.Get("Accounting.DirectReturnMainDesc", returnNumber, dto.CustomerName ?? ""),
            date:        entryDate,
            lines:       lines,
            customerId:  dto.CustomerId,
            source:      OrderSource.POS,
            createdAt:   entryDate
        );
    }

    public async Task PostCostPriceAdjustmentAsync(Order order, decimal originalTotalAmount, decimal originalVatAmount, string refundMethod)
    {
        if (order.Customer == null && order.CustomerId > 0)
        {
            var found = await _db.Customers.AsNoTracking().FirstOrDefaultAsync(c => c.Id == order.CustomerId);
            if (found != null) order.Customer = found;
        }

        var mapDict = await _core.GetSafeSystemMappingsAsync();

        string salesReturnAcct = $"ID:{await _core.GetRequiredMappedAccountAsync(MK.SalesReturn,    mapDict)}";
        string receivablesAcct = order.Customer?.MainAccountId != null
            ? $"ID:{order.Customer.MainAccountId}"
            : $"ID:{await _core.GetRequiredMappedAccountAsync(MK.Customer, mapDict)}";

        var lines = new List<(string code, decimal debit, decimal credit, string desc)>();

        decimal difference = originalTotalAmount - order.TotalAmount;
        decimal vatDiff = originalVatAmount - order.TotalVatAmount;
        decimal netDiff = difference - vatDiff;

        lines.Add((salesReturnAcct, netDiff, 0, $"تخفيض المبيعات لتعديل التكلفة - فاتورة {order.OrderNumber}"));

        if (vatDiff > 0)
        {
            string vatAcct = $"ID:{await _core.GetRequiredMappedAccountAsync(MK.VatOutput, mapDict)}";
            lines.Add((vatAcct, vatDiff, 0, $"تخفيض ضريبة المبيعات لتعديل التكلفة - فاتورة {order.OrderNumber}"));
        }

        if (refundMethod == "cash")
        {
            decimal unpaidDebt = Math.Max(0, originalTotalAmount - order.PaidAmount);
            decimal amountToReceivables = Math.Min(unpaidDebt, difference);
            decimal amountToCash = difference - amountToReceivables;

            if (amountToReceivables > 0)
            {
                lines.Add((receivablesAcct, 0, amountToReceivables, $"تخفيض مديونية العميل لتعديل التكلفة - فاتورة {order.OrderNumber}"));
            }

            if (amountToCash > 0)
            {
                string cashId;
                if (order.PaymentMethod == PaymentMethod.CustomerBalance)
                {
                    cashId = receivablesAcct;
                }
                else
                {
                    cashId = await _core.GetMappedCashAccountAsync(order.PaymentMethod, order.Source, mapDict);
                }
                lines.Add((cashId, 0, amountToCash, $"استرداد لفرق التكلفة - فاتورة {order.OrderNumber}"));
            }
        }
        else // refundMethod == "credit"
        {
            lines.Add((receivablesAcct, 0, difference, $"إضافة فرق تعديل التكلفة لرصيد الحساب - فاتورة {order.OrderNumber}"));
        }

        var suffix = TimeHelper.GetEgyptTime().Ticks.ToString().Substring(10);
        var reference = $"{order.OrderNumber}-CST-{suffix}";

        await _core.PostEntryAsync(
            type:        JournalEntryType.SalesReturn,
            reference:   reference,
            description: $"تعديل الفاتورة رقم {order.OrderNumber} لسعر التكلفة",
            date:        TimeHelper.GetEgyptTime(),
            lines:       lines,
            orderId:     order.Id,
            customerId:  order.CustomerId,
            source:      order.Source
        );
    }

    /// <summary>
    /// قيد المرتجع (لشركة الشحن) - يطابق الصورة 8
    /// </summary>
    public async Task PostCourierReturnShippingFeeAsync(Order order, int? returnRequestId = null)
    {
        if (!order.ShippingCompanyId.HasValue || order.DeliveryFee <= 0)
            return;

        var reference = returnRequestId.HasValue ? $"{order.OrderNumber}-SHP-RTN-{returnRequestId}" : $"{order.OrderNumber}-SHP-RTN";
        if (await _core.EntryExistsAsync(JournalEntryType.Manual, reference))
            return;

        if (order.ShippingCompany == null && order.ShippingCompanyId.HasValue)
        {
            order.ShippingCompany = await _db.ShippingCompanies
                .AsNoTracking()
                .FirstOrDefaultAsync(c => c.Id == order.ShippingCompanyId.Value);
        }

        if (order.ShippingCompany?.AccountId == null)
            return;

        if (order.Customer == null && order.CustomerId > 0)
        {
            order.Customer = await _db.Customers
                .AsNoTracking()
                .FirstOrDefaultAsync(c => c.Id == order.CustomerId) ?? new Customer();
        }

        var mapDict = await _core.GetSafeSystemMappingsAsync();
        string customerAcct = order.Customer?.MainAccountId != null
            ? $"ID:{order.Customer.MainAccountId}"
            : $"ID:{await _core.GetRequiredMappedAccountAsync(MK.Customer, mapDict)}";
            
        var store = await _db.StoreInfo.FirstOrDefaultAsync(s => s.StoreConfigId == 1);
        string deliveryRevAcct = !string.IsNullOrEmpty(store?.DeliveryRevenueAccountId)
            ? $"ID:{store.DeliveryRevenueAccountId}"
            : $"ID:{await _core.GetRequiredMappedAccountAsync(MK.DeliveryRevenue, mapDict)}";
            
        string deliveryExpAcct = !string.IsNullOrEmpty(store?.DeliveryAccountId)
            ? $"ID:{store.DeliveryAccountId}"
            : $"ID:{await _core.GetRequiredMappedAccountAsync(MK.DeliveryExpense, mapDict)}";

        string courierAcct = $"ID:{order.ShippingCompany.AccountId}";
        
        decimal shippingFee = order.DeliveryFee;
        // In return cases, we might charge the courier's actual cost, but usually the system uses ActualDeliveryCost, fallback to DeliveryFee
        decimal courierCost = order.ActualDeliveryCost > 0 ? order.ActualDeliveryCost : order.DeliveryFee; 
        
        var postingDate = TimeHelper.GetEgyptTime();

        var lines = new List<(string code, decimal debit, decimal credit, string desc)>
        {
            // 1. مدين: إيراد خدمة توصيل / دائن: عميل (بإجمالي قيمة الشحن لإلغاء الإيراد الوهمي وإسقاطه من العميل)
            (deliveryRevAcct, shippingFee, 0,           $"إلغاء إيراد الشحن لعدم التسليم - فاتورة #{order.OrderNumber}"),
            (customerAcct,    0,           shippingFee, $"إسقاط مديونية الشحن لعدم التسليم - فاتورة #{order.OrderNumber}"),
            
            // 2. مدين: مصروف شحن وتوصيل / دائن: شركة الشحن (قيمة تكلفة الشحن المستحقة للشركة نظير المحاولة)
            (deliveryExpAcct, courierCost, 0,           $"مصاريف شحن مرتجع - {order.ShippingCompany.NameAr} | فاتورة #{order.OrderNumber}"),
            (courierAcct,     0,           courierCost, $"استحقاق مصاريف شحن لشركة - {order.ShippingCompany.NameAr} | فاتورة #{order.OrderNumber}")
        };

        await _core.PostEntryAsync(
            type:        JournalEntryType.Manual,
            reference:   reference,
            description: $"قيد شحن مرتجع — {order.ShippingCompany.NameAr} | {(returnRequestId.HasValue ? $"طلب #{returnRequestId} | " : "")}فاتورة #{order.OrderNumber}",
            date:        TimeHelper.GetEgyptBusinessDayDate(postingDate),
            lines:       lines,
            orderId:     order.Id,
            customerId:  order.CustomerId,
            source:      order.Source,
            createdAt:   postingDate
        );
    }

    /// <summary>
    /// قيد تسليم الأوردر ونقل المديونية من العميل إلى شركة الشحن (بوسطة) فور تحول حالة الطلب إلى Delivered
    /// </summary>
    public async Task PostSuccessfulDeliveryAccountingAsync(Order order)
    {
        if (order == null || order.Source == OrderSource.POS) return;

        // Digital payments & CustomerBalance (exchanges paid from credit) were already settled at order confirmation/creation
        // UNLESS only a partial amount was paid (PaidAmount < TotalAmount and PaymentStatus != Paid)
        bool isPrepaidOrBalance = order.PaymentMethod == PaymentMethod.Vodafone ||
                                  order.PaymentMethod == PaymentMethod.InstaPay ||
                                  order.PaymentMethod == PaymentMethod.CreditCard ||
                                  order.PaymentMethod == PaymentMethod.Bank ||
                                  order.PaymentMethod == PaymentMethod.CustomerBalance;

        if (isPrepaidOrBalance && (order.PaymentStatus == PaymentStatus.Paid || order.PaidAmount >= order.TotalAmount))
            return;

        decimal amountToCollect = (order.PaidAmount > 0 && order.PaidAmount < order.TotalAmount)
            ? Math.Max(0m, Math.Round(order.TotalAmount - order.PaidAmount, 2))
            : (isPrepaidOrBalance ? Math.Max(0m, Math.Round(order.TotalAmount - order.PaidAmount, 2)) : order.TotalAmount);
        if (amountToCollect <= 0) return;

        // 1. Find Shipping Company strictly from Order
        ShippingCompany? company = null;
        if (order.ShippingCompanyId.HasValue && order.ShippingCompanyId.Value > 0)
        {
            company = await _db.ShippingCompanies.FindAsync(order.ShippingCompanyId.Value);
        }
        else if (!string.IsNullOrEmpty(order.BostaTrackingNumber) || !string.IsNullOrEmpty(order.BostaDeliveryId))
        {
            company = await _db.ShippingCompanies
                .OrderBy(c => c.Id)
                .FirstOrDefaultAsync(c => c.IsActive && c.IntegrationType == ShippingIntegrationType.Bosta);
        }
        else if (!string.IsNullOrEmpty(order.ShippingCarrierName))
        {
            company = await _db.ShippingCompanies.FirstOrDefaultAsync(c => c.IsActive && 
                (c.NameAr.Contains(order.ShippingCarrierName) || (c.NameEn != null && c.NameEn.Contains(order.ShippingCarrierName))));
        }

        // If the order does NOT belong to any shipping company (e.g. manual in-house delivery / pickup / no carrier), skip!
        if (company == null || !company.AccountId.HasValue)
        {
            return;
        }

        // Guard against manual Delivered updates on Bosta orders whose waybill is still Created / unconfirmed by Bosta.
        // If Bosta actually delivers later (via Webhook or Excel settlement), DELV-CUST or SETTLE-CUST will post at that time.
        if (company.IntegrationType == ShippingIntegrationType.Bosta &&
            (string.IsNullOrWhiteSpace(order.BostaShipmentStatus) ||
             order.BostaShipmentStatus.Trim().Equals("Created", StringComparison.OrdinalIgnoreCase)))
        {
            _logger.LogInformation(
                "[Accounting] Skipping automatic DELV-CUST transfer for Bosta Order #{OrderNumber} because BostaShipmentStatus is '{BostaStatus}'.",
                order.OrderNumber, order.BostaShipmentStatus ?? "null");
            return;
        }

        // 2. Ensure customer is loaded
        if (order.Customer == null && order.CustomerId > 0)
        {
            order.Customer = await _db.Customers.FindAsync(order.CustomerId);
        }

        var mapDict = await _core.GetSafeSystemMappingsAsync();
        var defaultCustomerAcctId = await _core.GetRequiredMappedAccountAsync(MK.Customer, mapDict);
        string customerAcct = order.Customer?.MainAccountId != null 
            ? $"ID:{order.Customer.MainAccountId}" 
            : $"ID:{defaultCustomerAcctId}";

        string companyAcct = $"ID:{company.AccountId.Value}";

        // 3. Prevent duplicate entries
        if (order.IsSettledWithCourier)
        {
            _logger.LogInformation("[Accounting] Order #{OrderNumber} is already settled with courier. Skipping delivery transfer.", order.OrderNumber);
            return;
        }

        var refNo = $"DELV-CUST-{order.OrderNumber}";
        var alreadyExists = await _db.JournalEntries.AnyAsync(e => 
            (e.Reference == refNo || 
             (e.OrderId == order.Id && e.Reference != null && (e.Reference.StartsWith("DELV-CUST-") || e.Reference.StartsWith("SETTLE-CUST-")))) &&
            e.Status == JournalEntryStatus.Posted);

        if (alreadyExists)
        {
            _logger.LogInformation("[Accounting] Delivery transfer or settlement entry already exists for Order #{OrderNumber}.", order.OrderNumber);
            return;
        }

        var lines = new List<(string code, decimal debit, decimal credit, string desc)>
        {
            (companyAcct, amountToCollect, 0, $"تحصيل مديونية طلب #{order.OrderNumber} طرف شركة الشحن ({company.NameAr})"),
            (customerAcct, 0, amountToCollect, $"إقفال مديونية طلب #{order.OrderNumber} - تم التوصيل")
        };

        var entryDate = order.ActualDeliveryDate ?? TimeHelper.GetEgyptTime();

        await _core.PostEntryAsync(
            type:        JournalEntryType.Manual,
            reference:   refNo,
            description: $"قيد تحصيل ونقل مديونية طلب #{order.OrderNumber} إلى شركة الشحن ({company.NameAr})",
            date:        TimeHelper.GetEgyptBusinessDayDate(entryDate),
            lines:       lines,
            orderId:     order.Id,
            customerId:  order.CustomerId,
            source:      order.Source,
            createdAt:   TimeHelper.GetEgyptTime(),
            branchId:    order.BranchId
        );

        _logger.LogInformation("[Accounting] Posted delivery transfer entry for Order #{OrderNumber}: {Amount} EGP from Customer to {Company}", 
            order.OrderNumber, amountToCollect, company.NameAr);
    }

    public async Task PostWarehouseReceiptFromCourierAsync(Order order, int returnRequestId, List<OrderItem>? returnedItems = null)
    {
        // ── 1. تحديد الأصناف المرتجعة وتحميل المنتجات لحساب التكلفة بدقة ──
        List<OrderItem> itemsToTransfer;
        if (returnedItems != null && returnedItems.Any())
        {
            itemsToTransfer = returnedItems;
        }
        else
        {
            if (order.Items == null || !order.Items.Any())
                try { await _db.Entry(order).Collection(o => o.Items).LoadAsync(); } catch { }
            itemsToTransfer = order.Items?.ToList() ?? new List<OrderItem>();
        }

        if (itemsToTransfer.Any(i => i.Product == null))
        {
            try
            {
                var productIds = itemsToTransfer.Where(i => i.ProductId.HasValue)
                                                .Select(i => i.ProductId!.Value).Distinct().ToList();
                var products = await _db.Products.AsNoTracking()
                                        .Where(p => productIds.Contains(p.Id)).ToListAsync();
                foreach (var item in itemsToTransfer)
                    item.Product ??= products.FirstOrDefault(p => p.Id == item.ProductId);
            }
            catch { }
        }

        // ── 2. حساب تكلفة المخزون الراجع (للأصناف المرتجعة فقط في المرتجع الجزئي — FIFO) ──
        decimal totalCostReturn = await CalculateOrderCogsFromFifoAsync(order, itemsToTransfer);

        if (totalCostReturn <= 0) return; // No cost to transfer

        // ── 3. جلب الحسابات ──
        var mapDict = await _core.GetSafeSystemMappingsAsync();
        string inventoryAcct = $"ID:{await _core.GetRequiredMappedAccountAsync(MK.Inventory, mapDict)}";
        
        if (!mapDict.TryGetValue(MK.CourierInventory.ToLower(), out var courierInvId) || !courierInvId.HasValue)
        {
            _logger.LogWarning("[Accounting] CourierInventory account not mapped, cannot post warehouse receipt transfer for order #{OrderNumber}", order.OrderNumber);
            return;
        }
        string courierInventoryAcct = $"ID:{courierInvId.Value}";

        var lines = new List<(string code, decimal debit, decimal credit, string desc)>();

        // [ مدين ] المخزن الرئيسي (Inventory)
        lines.Add((inventoryAcct, totalCostReturn, 0,
            $"إثبات استلام مخزون من شركة الشحن - طلب #{order.OrderNumber}"));

        // [ دائن ] مخزن شركة الشحن (Courier Inventory)
        lines.Add((courierInventoryAcct, 0, totalCostReturn,
            $"صرف مخزون من شركة الشحن للمخزن الرئيسي - طلب #{order.OrderNumber}"));

        // ── 4. تسجيل القيد ──
        await _core.PostEntryAsync(
            type:        JournalEntryType.Manual,
            reference:   $"{order.OrderNumber}-WH-RTN-{returnRequestId}",
            description: $"قيد استلام مخزون من شركة الشحن لطلب #{order.OrderNumber} - استرجاع #{returnRequestId}",
            date:        TimeHelper.GetEgyptBusinessDayDate(TimeHelper.GetEgyptTime()),
            lines:       lines,
            orderId:     order.Id,
            customerId:  order.CustomerId,
            source:      order.Source,
            createdAt:   TimeHelper.GetEgyptTime()
        );

        _logger.LogInformation("[Accounting] Posted Warehouse Receipt from Courier entry for Order #{OrderNumber}", order.OrderNumber);
    }

    /// <summary>
    /// يحسب تكلفة البضاعة المباعة (COGS) من طبقات الـ FIFO المسجلة في InventoryMovements لهذا الطلب
    /// مع الرجوع إلى Product.CostPrice فقط عند عدم وجود حركة بيع مسعّرة.
    /// </summary>
    private async Task<decimal> CalculateOrderCogsFromFifoAsync(Order order, IEnumerable<OrderItem>? items)
    {
        var itemList = items?.Where(i => i.Quantity > 0).ToList();
        if (itemList == null || !itemList.Any()) return 0m;

        var saleMovements = !string.IsNullOrWhiteSpace(order.OrderNumber)
            ? await _db.InventoryMovements
                .AsNoTracking()
                .Where(m => m.Reference == order.OrderNumber && m.Type == InventoryMovementType.Sale && m.Quantity < 0 && m.UnitCost > 0)
                .Select(m => new { m.ProductId, m.ProductVariantId, Qty = Math.Abs(m.Quantity), m.UnitCost })
                .ToListAsync()
            : new();

        var fifoUnitCostByKey = saleMovements
            .GroupBy(m => (m.ProductId, m.ProductVariantId))
            .ToDictionary(
                g => g.Key,
                g => {
                    var totalQty = g.Sum(x => x.Qty);
                    return totalQty > 0 ? g.Sum(x => x.Qty * x.UnitCost) / totalQty : 0m;
                });

        var fifoUnitCostByProduct = saleMovements
            .Where(m => m.ProductId.HasValue)
            .GroupBy(m => m.ProductId!.Value)
            .ToDictionary(
                g => g.Key,
                g => {
                    var totalQty = g.Sum(x => x.Qty);
                    return totalQty > 0 ? g.Sum(x => x.Qty * x.UnitCost) / totalQty : 0m;
                });

        var productIds = itemList.Where(i => i.ProductId.HasValue).Select(i => i.ProductId!.Value).Distinct().ToList();
        var fallbackCosts = productIds.Any()
            ? await _db.Products.AsNoTracking()
                .Where(p => productIds.Contains(p.Id))
                .ToDictionaryAsync(p => p.Id, p => p.CostPrice ?? 0m)
            : new Dictionary<int, decimal>();

        decimal totalCost = 0m;
        foreach (var item in itemList)
        {
            decimal unitCost = 0m;
            if (fifoUnitCostByKey.TryGetValue((item.ProductId, item.ProductVariantId), out var exactFifo) && exactFifo > 0)
                unitCost = exactFifo;
            else if (item.ProductId.HasValue && fifoUnitCostByProduct.TryGetValue(item.ProductId.Value, out var prodFifo) && prodFifo > 0)
                unitCost = prodFifo;
            else if (item.Product?.CostPrice > 0)
                unitCost = item.Product.CostPrice.Value;
            else if (item.ProductId.HasValue && fallbackCosts.TryGetValue(item.ProductId.Value, out var fb))
                unitCost = fb;

            totalCost += unitCost * item.Quantity;
        }

        return Math.Round(totalCost, 2);
    }

    /// <summary>
    /// قيد رد المبلغ النقدي للعميل عند تأكيد استلام المرتجع بالمخزن (يمر رسمياً عبر AccountingCoreService.PostEntryAsync)
    /// </summary>
    public async Task PostReturnCashRefundAsync(Order order, int returnRequestId, int refundAccountId, decimal netRefundToPay, bool refundShipping)
    {
        if (order == null || refundAccountId <= 0 || netRefundToPay <= 0) return;

        var refundAccount = await _db.Accounts.AsNoTracking().FirstOrDefaultAsync(a => a.Id == refundAccountId && a.IsActive && a.AllowPosting);
        if (refundAccount == null) return;

        if (order.Customer == null && order.CustomerId > 0)
            order.Customer = await _db.Customers.AsNoTracking().FirstOrDefaultAsync(c => c.Id == order.CustomerId);

        var mapDict = await _core.GetSafeSystemMappingsAsync();
        string customerAcct = order.Customer?.MainAccountId != null
            ? $"ID:{order.Customer.MainAccountId}"
            : $"ID:{await _core.GetRequiredMappedAccountAsync(MK.Customer, mapDict)}";

        var lines = new List<(string code, decimal debit, decimal credit, string desc)>
        {
            (customerAcct, Math.Round(netRefundToPay, 2), 0m, $"رد مبلغ للعميل لمرتجع فاتورة #{order.OrderNumber} - طلب #{returnRequestId}"),
            ($"ID:{refundAccount.Id}", 0m, Math.Round(netRefundToPay, 2), $"صرف رد مبلغ للعميل ({refundAccount.NameAr}) - فاتورة #{order.OrderNumber}")
        };

        // إذا شمل الرد استرجاع مصاريف الشحن ولم تكن قد أُلغيت مسبقاً في قيد المرتجع، نعكس إيراد الشحن مقابل العميل بشكل متزن
        if (refundShipping && order.DeliveryFee > 0)
        {
            var store = await _db.StoreInfo.AsNoTracking().FirstOrDefaultAsync(s => s.StoreConfigId == 1);
            string deliveryRevAcct = !string.IsNullOrEmpty(store?.DeliveryRevenueAccountId)
                ? $"ID:{store.DeliveryRevenueAccountId}"
                : $"ID:{await _core.GetRequiredMappedAccountAsync(MK.DeliveryRevenue, mapDict)}";

            int delRevId = int.TryParse(deliveryRevAcct.Replace("ID:", ""), out var parsedDelId) ? parsedDelId : 0;
            bool alreadyReversedDelivery = delRevId > 0 && await _db.JournalLines
                .AnyAsync(l => l.JournalEntry.OrderId == order.Id
                            && l.JournalEntry.Status != JournalEntryStatus.Reversed
                            && l.AccountId == delRevId
                            && l.Debit > 0);

            if (!alreadyReversedDelivery)
            {
                decimal fee = Math.Round(order.DeliveryFee, 2);
                lines.Add((deliveryRevAcct, fee, 0m, $"إلغاء إيراد شحن مسترد - فاتورة #{order.OrderNumber}"));
                lines.Add((customerAcct, 0m, fee, $"إثبات استرداد مصاريف شحن للعميل - فاتورة #{order.OrderNumber}"));
            }
        }

        var now = TimeHelper.GetEgyptTime();
        await _core.PostEntryAsync(
            type:        JournalEntryType.PaymentVoucher,
            reference:   $"{order.OrderNumber}-RFD-{returnRequestId}",
            description: $"رد مبلغ للعميل لمرتجع فاتورة #{order.OrderNumber} - طلب #{returnRequestId}",
            date:        TimeHelper.GetEgyptBusinessDayDate(now),
            lines:       lines,
            orderId:     order.Id,
            customerId:  order.CustomerId,
            source:      order.Source,
            createdAt:   now,
            branchId:    order.BranchId
        );
    }

    /// <summary>
    /// قيد متكامل ومتزن لإغلاق شحنة تعويض / فقدان لدى شركة الشحن (CourierCompensated) بدون إرجاع للمخزن:
    /// - يقفل رصيد العميل أو رصيد شركة الشحن أو مخزن الشحن الوسيط (CourierInventory) بحسب المرحلة التي وصل لها الطلب
    /// - يثبت مبلغ التعويض في البنك/الخزنة (أو على شركة الشحن لحين التحصيل في شيت التسوية/التعويضات)
    /// - يثبت صافي الخسارة في حساب خسائر الشحن ومفقودات التوصيل (52210)
    /// </summary>
    public async Task PostCourierCompensationAccountingAsync(
        Order order,
        decimal compensationAmount,
        decimal lossAmount,
        bool isInSettlement,
        int? compensationAccountId,
        string note,
        string? userId)
    {
        if (order == null) return;

        var reference = $"{order.OrderNumber}-COMP";
        var now = TimeHelper.GetEgyptTime();

        if (order.Customer == null && order.CustomerId > 0)
            order.Customer = await _db.Customers.AsNoTracking().FirstOrDefaultAsync(c => c.Id == order.CustomerId);

        if (order.ShippingCompany == null && order.ShippingCompanyId.HasValue)
            order.ShippingCompany = await _db.ShippingCompanies.AsNoTracking().FirstOrDefaultAsync(c => c.Id == order.ShippingCompanyId.Value);

        if (order.ShippingCompany == null && (!string.IsNullOrEmpty(order.BostaDeliveryId) || !string.IsNullOrEmpty(order.BostaTrackingNumber)))
        {
            order.ShippingCompany = await _db.ShippingCompanies.AsNoTracking()
                .OrderBy(c => c.Id)
                .FirstOrDefaultAsync(c => c.IsActive && c.IntegrationType == ShippingIntegrationType.Bosta);
        }

        var mapDict = await _core.GetSafeSystemMappingsAsync();
        var store = await _db.StoreInfo.AsNoTracking().FirstOrDefaultAsync(s => s.StoreConfigId == 1);

        int customerAcctId = order.Customer?.MainAccountId ?? await _core.GetRequiredMappedAccountAsync(MK.Customer, mapDict);
        string customerAcct = $"ID:{customerAcctId}";
        int lossAcctId = await _core.ResolveCourierLossAccountIdAsync();
        string lossAcct = $"ID:{lossAcctId}";
        string deliveryRevAcct = !string.IsNullOrEmpty(store?.DeliveryRevenueAccountId)
            ? $"ID:{store.DeliveryRevenueAccountId}"
            : $"ID:{await _core.GetRequiredMappedAccountAsync(MK.DeliveryRevenue, mapDict)}";
        int delRevAcctId = int.TryParse(deliveryRevAcct.Replace("ID:", ""), out var parsedDelId) ? parsedDelId : 0;

        string? courierAcct = order.ShippingCompany?.AccountId.HasValue == true
            ? $"ID:{order.ShippingCompany.AccountId.Value}"
            : null;

        // التحصيل: إما مباشرة في الخزنة/البنك (لو خارج التسوية وتحدد حساب) أو مديونية على شركة الشحن لحين ورود شيت التعويضات/التسوية
        string? compTargetAcct = (!isInSettlement && compensationAccountId.HasValue && compensationAccountId.Value > 0)
            ? $"ID:{compensationAccountId.Value}"
            : courierAcct;

        decimal compAmt = Math.Round(Math.Max(0m, compensationAmount), 2);
        var lines = new List<(string code, decimal debit, decimal credit, string desc)>();

        // 1) فحص الوضع المحاسبي الحالي للطلب (هل عليه رصيد في CourierInventory؟ هل عليه رصيد عميل؟ هل نُقلت مديونيته لشركة الشحن؟)
        int? courierInvAcctId = mapDict.TryGetValue(MK.CourierInventory.ToLower(), out var ciId) && ciId.HasValue ? ciId.Value : null;
        decimal courierInvNet = 0m;
        if (courierInvAcctId.HasValue)
        {
            courierInvNet = await _db.JournalLines
                .AsNoTracking()
                .Where(l => l.JournalEntry.OrderId == order.Id
                         && l.JournalEntry.Status != JournalEntryStatus.Reversed
                         && l.JournalEntry.Reference != reference
                         && l.AccountId == courierInvAcctId.Value)
                .SumAsync(l => (decimal?)l.Debit - (decimal?)l.Credit) ?? 0m;
            courierInvNet = Math.Round(Math.Max(0m, courierInvNet), 2);
        }

        decimal customerNet = await _db.JournalLines
            .AsNoTracking()
            .Where(l => l.JournalEntry.OrderId == order.Id
                     && l.JournalEntry.Status != JournalEntryStatus.Reversed
                     && l.JournalEntry.Reference != reference
                     && l.AccountId == customerAcctId)
            .SumAsync(l => (decimal?)l.Debit - (decimal?)l.Credit) ?? 0m;
        customerNet = Math.Round(Math.Max(0m, customerNet), 2);

        decimal courierDebtNet = 0m;
        if (order.ShippingCompany?.AccountId.HasValue == true)
        {
            int cAccId = order.ShippingCompany.AccountId.Value;
            courierDebtNet = await _db.JournalLines
                .AsNoTracking()
                .Where(l => l.JournalEntry.OrderId == order.Id
                         && l.JournalEntry.Status != JournalEntryStatus.Reversed
                         && l.JournalEntry.Reference != reference
                         && l.AccountId == cAccId)
                .SumAsync(l => (decimal?)l.Debit - (decimal?)l.Credit) ?? 0m;
            courierDebtNet = Math.Round(Math.Max(0m, courierDebtNet), 2);
        }

        // 2) إلغاء إيراد التوصيل غير المحصّل إذا كان العميل لا يزال مديناً ولم يُعكس إيراد التوصيل من قبل
        if (customerNet > 0.01m && order.DeliveryFee > 0 && delRevAcctId > 0)
        {
            bool delRevAlreadyReversed = await _db.JournalLines
                .AsNoTracking()
                .AnyAsync(l => l.JournalEntry.OrderId == order.Id
                            && l.JournalEntry.Status != JournalEntryStatus.Reversed
                            && l.JournalEntry.Reference != reference
                            && l.AccountId == delRevAcctId
                            && l.Debit > 0);
            if (!delRevAlreadyReversed)
            {
                decimal cancelFee = Math.Min(customerNet, Math.Round(order.DeliveryFee, 2));
                if (cancelFee > 0)
                {
                    lines.Add((deliveryRevAcct, cancelFee, 0m, $"إلغاء إيراد توصيل لشحنة تعويض/مفقودة #{order.OrderNumber}"));
                    lines.Add((customerAcct, 0m, cancelFee, $"إسقاط رسوم التوصيل عن العميل - تعويض #{order.OrderNumber}"));
                    customerNet = Math.Round(customerNet - cancelFee, 2);
                }
            }
        }

        // 3) اختيار السيناريو المحاسبي المطابق لرصيد الدفتر الفعلي:
        if (courierInvNet > 0.01m && courierInvAcctId.HasValue)
        {
            // سيناريو أ: الطلب كان ReturnInShipping (تم قيد المرتجع بالفعل وبقي أصل البضاعة معلقاً في CourierInventory)
            // نقفل CourierInventory لأنه لن يعود للمخزن، ونثبت التعويض والفرق في خسائر الشحن
            lines.Add(($"ID:{courierInvAcctId.Value}", 0m, courierInvNet, $"إقفال بضاعة مفقودة/مرفوضة من عهدة شركة الشحن - طلب #{order.OrderNumber}"));

            if (compAmt > 0 && !string.IsNullOrEmpty(compTargetAcct))
            {
                lines.Add((compTargetAcct, compAmt, 0m, $"إثبات تعويض شركة الشحن - طلب #{order.OrderNumber}"));
            }

            decimal diff = Math.Round(courierInvNet - (compAmt > 0 && !string.IsNullOrEmpty(compTargetAcct) ? compAmt : 0m), 2);
            if (diff > 0.01m)
                lines.Add((lossAcct, diff, 0m, $"خسارة فقد/تلف شحنة (التكلفة ناقص التعويض) - طلب #{order.OrderNumber}"));
            else if (diff < -0.01m)
                lines.Add((lossAcct, 0m, Math.Abs(diff), $"فائض تعويض شحن عن التكلفة - طلب #{order.OrderNumber}"));

            // إقفال أي رصيد متبقي ضئيل على العميل إن وجد
            if (customerNet > 0.01m)
            {
                lines.Add((lossAcct, customerNet, 0m, $"تسوية رصيد متبقي على عميل لشحنة تعويض #{order.OrderNumber}"));
                lines.Add((customerAcct, 0m, customerNet, $"إقفال رصيد العميل - شحنة تعويض #{order.OrderNumber}"));
            }
        }
        else if (courierDebtNet > 0.01m && !string.IsNullOrEmpty(courierAcct))
        {
            // سيناريو ج: المديونية كانت قد انتقلت مسبقاً لشركة الشحن (DELV-CUST)
            if (!isInSettlement && compensationAccountId.HasValue && compensationAccountId.Value > 0)
            {
                // تم تحصيل التعويض مباشرة في الخزنة/البنك وإقفال باقي رصيد شركة الشحن كخسارة شحن
                lines.Add((courierAcct, 0m, courierDebtNet, $"إقفال مديونية شركة الشحن بالتعويض - طلب #{order.OrderNumber}"));
                if (compAmt > 0)
                    lines.Add(($"ID:{compensationAccountId.Value}", compAmt, 0m, $"تحصيل تعويض شركة الشحن - طلب #{order.OrderNumber}"));

                decimal shortfall = Math.Round(courierDebtNet - compAmt, 2);
                if (shortfall > 0.01m)
                    lines.Add((lossAcct, shortfall, 0m, $"خسارة فرق تعويض شركة الشحن - طلب #{order.OrderNumber}"));
                else if (shortfall < -0.01m)
                    lines.Add((lossAcct, 0m, Math.Abs(shortfall), $"زيادة تعويض شركة الشحن - طلب #{order.OrderNumber}"));
            }
            else
            {
                // التعويض ضمن التسوية/شيت تعويضات قادم: نخفض مديونية شركة الشحن من courierDebtNet إلى compAmt ونثبت الفرق خسارة
                decimal shortfall = Math.Round(courierDebtNet - compAmt, 2);
                if (shortfall > 0.01m)
                {
                    lines.Add((lossAcct, shortfall, 0m, $"خسارة فرق تعويض شركة الشحن - طلب #{order.OrderNumber}"));
                    lines.Add((courierAcct, 0m, shortfall, $"تخفيض مديونية شركة الشحن بقيمة الخسارة - طلب #{order.OrderNumber}"));
                }
                else if (shortfall < -0.01m)
                {
                    lines.Add((courierAcct, Math.Abs(shortfall), 0m, $"إثبات زيادة تعويض مستحق على شركة الشحن - طلب #{order.OrderNumber}"));
                    lines.Add((lossAcct, 0m, Math.Abs(shortfall), $"زيادة تعويض شحن - طلب #{order.OrderNumber}"));
                }
            }
        }
        else if (customerNet > 0.01m)
        {
            // سيناريو ب: الطلب كان OutForDelivery / Confirmed (المديونية ما زالت على العميل ولم يُسجّل SalesReturn ولا DELV-CUST)
            lines.Add((customerAcct, 0m, customerNet, $"إقفال مديونية العميل لعدم الاستلام وتحويلها لتعويض شحن - طلب #{order.OrderNumber}"));

            decimal postedComp = (compAmt > 0 && !string.IsNullOrEmpty(compTargetAcct)) ? compAmt : 0m;
            if (postedComp > 0)
            {
                lines.Add((compTargetAcct!, postedComp, 0m, $"إثبات تعويض شركة الشحن - طلب #{order.OrderNumber}"));
            }

            decimal diff = Math.Round(customerNet - postedComp, 2);
            if (diff > 0.01m)
                lines.Add((lossAcct, diff, 0m, $"خسارة فقد/تلف شحنة (الفرق غير المعوّض) - طلب #{order.OrderNumber}"));
            else if (diff < -0.01m)
                lines.Add((lossAcct, 0m, Math.Abs(diff), $"فائض تعويض شحن - طلب #{order.OrderNumber}"));
        }
        else if (compAmt > 0 && !string.IsNullOrEmpty(compTargetAcct))
        {
            // سيناريو احتياطي: لا يوجد رصيد عميل ولا مخزن شحن ولا مديونية شحن (مثلاً طلب مدفوع مسبقاً وتم تعويضه)
            lines.Add((compTargetAcct, compAmt, 0m, $"تحصيل/إثبات تعويض شحنة - طلب #{order.OrderNumber}"));
            lines.Add((lossAcct, 0m, compAmt, $"تعويض شحنة مفقودة/تالفة - طلب #{order.OrderNumber}"));
        }

        if (!lines.Any()) return;

        await _core.PostEntryAsync(
            type:        JournalEntryType.Manual,
            reference:   reference,
            description: $"قيد إغلاق تعويض/خسارة شحن لطلب #{order.OrderNumber} — {note}",
            date:        TimeHelper.GetEgyptBusinessDayDate(now),
            lines:       lines,
            orderId:     order.Id,
            customerId:  order.CustomerId,
            source:      order.Source,
            createdAt:   now,
            branchId:    order.BranchId
        );
    }
}
