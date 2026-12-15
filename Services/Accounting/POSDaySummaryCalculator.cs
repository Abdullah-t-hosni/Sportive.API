using Microsoft.EntityFrameworkCore;
using Sportive.API.Data;
using Sportive.API.Models;
using Sportive.API.Utils;

namespace Sportive.API.Services;

public class POSDayCalculation
{
    public string Date { get; set; } = "";
    public DateTime BusinessDayFrom { get; set; }
    public DateTime BusinessDayTo { get; set; }
    public decimal GrossSales { get; set; }
    public decimal TotalDiscounts { get; set; }
    public decimal TotalReturns { get; set; }
    public decimal NetSales { get; set; }
    public decimal CashSales { get; set; }
    public decimal CardSales { get; set; }
    public decimal VodafoneSales { get; set; }
    public decimal InstapaySales { get; set; }
    public decimal WalletSales { get; set; }
    public decimal CreditSales { get; set; }
    public decimal CashReceipts { get; set; }
    public decimal Expenses { get; set; }
    public decimal SafeDrops { get; set; }
    public decimal ManualCashFlow { get; set; }
    public decimal PaymentVoucherDebits { get; set; }
    public decimal CashReturns { get; set; }
    public decimal NonCashExpenses { get; set; }
    public decimal NonCashDrops { get; set; }
    public decimal VodaExpenses { get; set; }
    public decimal InstaExpenses { get; set; }
    public decimal BankExpenses { get; set; }
    public decimal TotalDayExpectedCash { get; set; }
    public decimal ClosedExpectedCash { get; set; }
    public decimal ClosedActualCash { get; set; }
    public decimal ClosedVariance { get; set; }
    public decimal PreviousMaxStartingBalance { get; set; }
    public decimal RemainingExpectedCash { get; set; }
    public int ClosuresCount { get; set; }
    public int OrdersCount { get; set; }
    public int ReturnsCount { get; set; }
    public List<object> DrawerMovements { get; set; } = new();
    public object AccountIds { get; set; } = new();
}

public sealed record POSAccountContext(
    Dictionary<string, int?> Mappings,
    int? PosCashId,
    int? PosBankId,
    int? PosVodaId,
    int? PosInstaId,
    int? SalesId,
    int? DiscountId,
    int? ReturnId,
    int? MainCashId,
    int? CustomerId,
    int? ClosureAccountId,
    int EffectiveDrawerId,
    HashSet<int> PosAccountIds
);

/// <summary>
/// Single source of truth for POS daily sales, drawer cash flow, and expected cash calculations.
/// Shared by POSReportController and POSShiftClosuresController so shift closures always store
/// server-verified figures matching the POS daily summary.
/// </summary>
public static class POSDaySummaryCalculator
{
    public static async Task<POSAccountContext> LoadAccountContextAsync(AppDbContext db)
    {
        var mappings = await db.AccountSystemMappings
            .AsNoTracking()
            .ToDictionaryAsync(m => m.Key.ToLower(), m => m.AccountId);

        mappings.TryGetValue(MappingKeys.PosCash.ToLower(), out var posCashId);
        mappings.TryGetValue(MappingKeys.PosBank.ToLower(), out var posBankId);
        mappings.TryGetValue(MappingKeys.PosVodafone.ToLower(), out var posVodaId);
        mappings.TryGetValue(MappingKeys.PosInstaPay.ToLower(), out var posInstaId);
        mappings.TryGetValue(MappingKeys.Sales.ToLower(), out var salesId);
        mappings.TryGetValue(MappingKeys.SalesDiscount.ToLower(), out var discountId);
        mappings.TryGetValue(MappingKeys.SalesReturn.ToLower(), out var returnId);
        mappings.TryGetValue(MappingKeys.Cash.ToLower(), out var mainCashId);
        mappings.TryGetValue(MappingKeys.Customer.ToLower(), out var customerId);
        mappings.TryGetValue(MappingKeys.PosDailyClosure.ToLower(), out var closureAccountId);

        var effectiveDrawerId = (posCashId.HasValue && posCashId.Value != 0) ? posCashId.Value : (mainCashId ?? 0);
        var posAccountIds = await ResolveAllCashierAccountIdsAsync(db, posCashId, posBankId, posVodaId, posInstaId, effectiveDrawerId);

        return new POSAccountContext(
            mappings,
            posCashId,
            posBankId,
            posVodaId,
            posInstaId,
            salesId,
            discountId,
            returnId,
            mainCashId,
            customerId,
            closureAccountId,
            effectiveDrawerId,
            posAccountIds);
    }

    public static async Task<POSDayCalculation> ComputeDaySummaryAsync(
        AppDbContext db,
        DateTime parsedDate,
        int? resolvedBranchId,
        string? stationId,
        POSAccountContext? existingContext = null)
    {
        var ctx = existingContext ?? await LoadAccountContextAsync(db);
        return await ComputeDayCalculationAsync(db, parsedDate, resolvedBranchId, stationId, ctx);
    }

    public static async Task<POSDayCalculation> ComputeDayCalculationAsync(
        AppDbContext db,
        DateTime parsedDate,
        int? resolvedBranchId,
        string? stationId,
        POSAccountContext ctx)
    {
        var dateStr = parsedDate.ToString("yyyy-MM-dd");

        var from = parsedDate.Date.AddHours(TimeHelper.GetBusinessDayEndHour());
        var to = parsedDate.Date.AddDays(1).AddHours(TimeHelper.GetBusinessDayEndHour()).AddTicks(-1);

        var ordersQuery = db.Orders
            .AsNoTracking()
            .Include(o => o.Payments)
            .Where(o => o.Source == OrderSource.POS
                     && o.CreatedAt >= from
                     && o.CreatedAt <= to
                     && o.Status != OrderStatus.Cancelled);

        if (resolvedBranchId.HasValue)
        {
            ordersQuery = ordersQuery.Where(o => o.BranchId == resolvedBranchId.Value);
        }

        var orders = await ordersQuery
            .OrderBy(o => o.CreatedAt)
            .ToListAsync();

        var curDate = parsedDate.Date;
        var nextDate = parsedDate.Date.AddDays(1);

        var journalQuery = db.JournalEntries
            .AsNoTracking()
            .Include(j => j.Lines).ThenInclude(l => l.Account)
            .Where(j => (
                         (j.EntryDate >= from && j.EntryDate <= to)
                         || (j.EntryDate.Date == curDate && j.EntryDate.Hour == 0 && j.EntryDate.Minute == 0 && j.EntryDate.Second == 0)
                        )
                     && !(j.EntryDate.Date == nextDate && j.EntryDate.Hour == 0 && j.EntryDate.Minute == 0 && j.EntryDate.Second == 0)
                     && j.Status == JournalEntryStatus.Posted);

        if (resolvedBranchId.HasValue)
        {
            journalQuery = journalQuery.Where(j => j.Lines.Any(l =>
                l.BranchId == resolvedBranchId.Value
                || (l.Account != null && l.Account.BranchId == resolvedBranchId.Value)
                || (l.BranchId == null && (ctx.PosAccountIds.Contains(l.AccountId) || j.CostCenter == OrderSource.POS))
            ));
        }

        var journalEntries = await journalQuery
            .OrderBy(j => j.EntryDate).ThenBy(j => j.Id)
            .ToListAsync();

        var posEntries = journalEntries.Where(j =>
            j.CostCenter == OrderSource.POS
            || (j.Reference != null && j.Reference.StartsWith("POS-"))
            || j.Lines.Any(l => IsPosCollectionAccountLine(l, ctx.PosAccountIds))
        ).ToList();

        decimal grossSales = 0;
        decimal cashSales = 0;
        decimal cardSales = 0;
        decimal vodafoneSales = 0;
        decimal instapaySales = 0;
        decimal walletSales = 0;
        decimal creditSales = 0;
        decimal totalDiscounts = 0;

        foreach (var o in orders)
        {
            var oTotal = o.TotalAmount;
            grossSales += oTotal;
            totalDiscounts += o.DiscountAmount;

            var pm = o.PaymentMethod.ToString().ToLower();
            var isCreditPm = (pm.Contains("credit") && !pm.Contains("creditcard")) || pm.Contains("ajel") || pm.Contains("debt") || pm.Contains("آجل") || pm.Contains("مديونية");

            var hasPaymentsCredit = o.Payments != null && o.Payments.Any(p =>
                ((p.Method.ToString().ToLower().Contains("credit") && !p.Method.ToString().ToLower().Contains("creditcard")) || p.Method.ToString().Contains("آجل")) &&
                p.Amount > 1.00m
            );

            var isPaid = o.PaymentStatus == PaymentStatus.Paid;
            var paidAmt = isPaid ? oTotal : o.PaidAmount;

            if (o.Payments != null && o.Payments.Any())
            {
                decimal paidThroughMethods = 0;
                foreach (var p in o.Payments)
                {
                    var m = p.Method.ToString().ToLower();
                    var amt = p.Amount;
                    if (m.Contains("customerbalance") || m == "9")
                    {
                        walletSales += amt;
                        paidThroughMethods += amt;
                    }
                    else if (m.Contains("cash") || m == "1")
                    {
                        cashSales += amt;
                        paidThroughMethods += amt;
                    }
                    else if (m.Contains("bank") || m.Contains("card") || m.Contains("visa") || m.Contains("network") || m.Contains("mada") || m == "2" || m == "6" || m == "10" || m == "11")
                    {
                        cardSales += amt;
                        paidThroughMethods += amt;
                    }
                    else if (m.Contains("vodafone") || m == "3")
                    {
                        vodafoneSales += amt;
                        paidThroughMethods += amt;
                    }
                    else if (m.Contains("instapay") || m == "4")
                    {
                        instapaySales += amt;
                        paidThroughMethods += amt;
                    }
                    else if (m.Contains("credit") || m.Contains("ajel") || m == "5")
                    {
                        creditSales += amt;
                        paidThroughMethods += amt;
                    }
                    else
                    {
                        cashSales += amt;
                        paidThroughMethods += amt;
                    }
                }
                if (paidThroughMethods == 0 && isCreditPm)
                {
                    creditSales += oTotal;
                }
            }
            else
            {
                if (isCreditPm || hasPaymentsCredit)
                    creditSales += Math.Max(0, oTotal - paidAmt) > 0 ? Math.Max(0, oTotal - paidAmt) : oTotal;
                else
                    cashSales += paidAmt;
            }
        }

        decimal totalReturns = 0;
        decimal expenses = 0;
        decimal safeDrops = 0;
        decimal cashReceipts = 0;
        decimal cashReturns = 0;
        decimal manualCashFlow = 0;
        decimal paymentVoucherDebits = 0;
        decimal nonCashExpenses = 0;
        decimal nonCashDrops = 0;
        decimal vodaExpenses = 0;
        decimal instaExpenses = 0;
        decimal bankExpenses = 0;

        foreach (var j in posEntries)
        {
            var type = j.Type.ToString();
            var isReturn = type == "SalesReturn"
                        || (j.Reference != null && (j.Reference.Contains("RTN") || j.Reference.Contains("PRT")));
            var isExpense = type == "PaymentVoucher"
                         || type == "PurchaseInvoice"
                         || type == "SupplierPayment"
                         || type == "Payroll"
                         || type == "AdvancePayment"
                         || (j.Reference != null && (j.Reference.StartsWith("PINV-") || j.Reference.StartsWith("PUR-") || j.Reference.StartsWith("SP-") || j.Reference.StartsWith("PV-") || j.Reference.Contains("-PAY-") || j.Reference.StartsWith("ADV-")));
            var isReceipt = type == "ReceiptVoucher";
            var isManual = (type == "Manual" || type == "General" || type == "Adjustment") && !isExpense && !isReceipt && !isReturn;

            foreach (var l in j.Lines)
            {
                var aid = l.AccountId;
                var debit = l.Debit;
                var credit = l.Credit;
                var acc = l.Account;
                var accCode = acc?.Code ?? "";
                var accNameAr = acc?.NameAr ?? "";

                var isPhysicalCashAcc = !((accCode == "110102" || accCode.StartsWith("110102"))
                                       || (accCode == "110103" || accCode.StartsWith("110103"))
                                       || (accCode == "110104" || accCode.StartsWith("110104"))
                                       || (accCode == "110105" || accCode.StartsWith("110105"))
                                       || (accCode == "110106" || accCode.StartsWith("110106"))
                                       || accNameAr.Contains("الخزينة الرئيسية")
                                       || accNameAr.Contains("خزينة رئيسية")
                                       || accNameAr.Contains("نقدية الحسابات")
                                       || accNameAr.Contains("حسابات"))
                                     && ((ctx.EffectiveDrawerId != 0 && aid == ctx.EffectiveDrawerId)
                                      || (ctx.PosCashId.HasValue && ctx.PosCashId.Value != 0 && aid == ctx.PosCashId.Value)
                                      || accCode == "110101"
                                      || accCode.StartsWith("110101")
                                      || accNameAr.Contains("نقدية الكاشير")
                                      || accNameAr.Contains("صندوق الكاشير")
                                      || accNameAr.Contains("درج الكاشير"));

                if (isReturn && aid == ctx.ReturnId && debit > 0)
                    totalReturns += debit;

                if (isExpense && credit > 0 && (isPhysicalCashAcc || ctx.PosAccountIds.Contains(aid)))
                {
                    var debitedLine = j.Lines.FirstOrDefault(line => line.Debit > 0);
                    if (isPhysicalCashAcc)
                    {
                        if (IsTransferToSafeOrBank(debitedLine, aid, ctx, includePosElectronic: true))
                            safeDrops += credit;
                        else
                            expenses += credit;
                    }
                    else
                    {
                        if (IsTransferToSafeOrBank(debitedLine, aid, ctx, includePosElectronic: true))
                            nonCashDrops += credit;
                        else
                        {
                            nonCashExpenses += credit;
                            if (aid == ctx.PosVodaId) vodaExpenses += credit;
                            else if (aid == ctx.PosInstaId) instaExpenses += credit;
                            else if (aid == ctx.PosBankId) bankExpenses += credit;
                        }
                    }
                }
                else if (isManual && credit > 0 && (isPhysicalCashAcc || ctx.PosAccountIds.Contains(aid)))
                {
                    if (string.IsNullOrEmpty(j.Reference) || !j.Reference.StartsWith("SHIFT-CLOSE-", StringComparison.OrdinalIgnoreCase))
                    {
                        var debitedLine = j.Lines.FirstOrDefault(line => line.Debit > 0);
                        if (isPhysicalCashAcc)
                        {
                            if (IsTransferToSafeOrBank(debitedLine, aid, ctx, includePosElectronic: false))
                                safeDrops += credit;
                            else
                                manualCashFlow -= credit;
                        }
                        else
                        {
                            if (IsTransferToSafeOrBank(debitedLine, aid, ctx, includePosElectronic: false))
                                nonCashDrops += credit;
                            else
                            {
                                nonCashExpenses += credit;
                                if (aid == ctx.PosVodaId) vodaExpenses += credit;
                                else if (aid == ctx.PosInstaId) instaExpenses += credit;
                                else if (aid == ctx.PosBankId) bankExpenses += credit;
                            }
                        }
                    }
                }

                if (isExpense && isPhysicalCashAcc && debit > 0)
                    paymentVoucherDebits += debit;

                if (isReturn && isPhysicalCashAcc && credit > 0)
                    cashReturns += credit;

                if (isReceipt && isPhysicalCashAcc && debit > 0)
                    cashReceipts += debit;

                if (isManual && isPhysicalCashAcc && debit > 0)
                {
                    if (string.IsNullOrEmpty(j.Reference) || !j.Reference.StartsWith("SHIFT-CLOSE-", StringComparison.OrdinalIgnoreCase))
                    {
                        manualCashFlow += debit;
                    }
                }
            }
        }

        var netSales = grossSales - totalDiscounts - totalReturns;
        var totalDayExpectedCash = cashSales + cashReceipts + paymentVoucherDebits + manualCashFlow - expenses - safeDrops - cashReturns;

        var closuresQuery = db.POSShiftClosures.AsNoTracking().Where(c => c.ClosureDate == dateStr);
        if (resolvedBranchId.HasValue)
        {
            closuresQuery = closuresQuery.Where(c => c.BranchId == resolvedBranchId.Value);
        }
        var shiftClosures = await closuresQuery.ToListAsync();
        var closedExpectedCash = shiftClosures.Sum(c => c.ExpectedCash);
        var closedActualCash = shiftClosures.Sum(c => c.ActualCash);
        var closedVariance = shiftClosures.Sum(c => c.Variance);
        var previousMaxStartingBalance = shiftClosures.Count > 0 ? shiftClosures.Max(c => c.StartingBalance) : 0m;
        var remainingExpectedCash = totalDayExpectedCash - closedExpectedCash;

        var drawerMovements = posEntries
            .Where(j => j.Type != JournalEntryType.SalesInvoice)
            .SelectMany(j => j.Lines
                .Where(l => IsPosCollectionAccountLine(l, ctx.PosAccountIds, excludeBankAccountName: false))
                .Select(l =>
                {
                    var nameAr = l.Account?.NameAr ?? l.Account?.NameEn ?? "";
                    if (string.IsNullOrWhiteSpace(nameAr))
                    {
                        var isCashAcc = (l.AccountId == ctx.EffectiveDrawerId || (ctx.PosCashId.HasValue && l.AccountId == ctx.PosCashId.Value) || (l.Account?.Code?.StartsWith("1101") ?? false));
                        nameAr = isCashAcc ? "نقدية الكاشير" : "حساب تحصيل كاشير";
                    }

                    var isCash = (l.AccountId == ctx.EffectiveDrawerId
                                || (ctx.PosCashId.HasValue && l.AccountId == ctx.PosCashId.Value)
                                || ((l.Account?.Code == "110101" || (l.Account?.Code?.StartsWith("110101") ?? false))
                                    && l.Account?.Code != "110102" && !(l.Account?.Code?.StartsWith("110102") ?? false)
                                    && l.Account?.Code != "110103" && !(l.Account?.Code?.StartsWith("110103") ?? false)
                                    && !nameAr.Contains("الخزينة الرئيسية") && !nameAr.Contains("حسابات"))
                                || nameAr.Contains("نقدية الكاشير") || nameAr.Contains("درج الكاشير") || nameAr.Contains("صندوق الكاشير"));

                    var lineDesc = l.Description ?? "";
                    var entryDesc = j.Description ?? "";
                    var displayDesc = (!string.IsNullOrWhiteSpace(entryDesc) && (string.IsNullOrWhiteSpace(lineDesc) || lineDesc.StartsWith("صرف من حساب") || lineDesc.StartsWith("إيداع في حساب") || lineDesc.StartsWith("تحصيل إلى")))
                        ? entryDesc
                        : (!string.IsNullOrWhiteSpace(lineDesc) ? lineDesc : entryDesc);

                    return (object)new
                    {
                        reference = j.Reference,
                        description = displayDesc,
                        amount = l.Debit - l.Credit,
                        date = j.EntryDate,
                        type = j.Type.ToString(),
                        isCash = isCash,
                        accountName = nameAr,
                        entryId = j.Id
                    };
                }))
            .ToList();

        var ordersCount = orders.Count(o => o.Status != OrderStatus.Returned);
        var returnsCount = orders.Count(o => o.Status == OrderStatus.Returned);

        return new POSDayCalculation
        {
            Date = dateStr,
            BusinessDayFrom = from,
            BusinessDayTo = to,
            GrossSales = grossSales,
            TotalDiscounts = totalDiscounts,
            TotalReturns = totalReturns,
            NetSales = netSales,
            CashSales = cashSales,
            CardSales = cardSales,
            VodafoneSales = vodafoneSales,
            InstapaySales = instapaySales,
            WalletSales = walletSales,
            CreditSales = creditSales,
            CashReceipts = cashReceipts,
            Expenses = expenses,
            SafeDrops = safeDrops,
            ManualCashFlow = manualCashFlow,
            PaymentVoucherDebits = paymentVoucherDebits,
            CashReturns = cashReturns,
            NonCashExpenses = nonCashExpenses,
            NonCashDrops = nonCashDrops,
            VodaExpenses = vodaExpenses,
            InstaExpenses = instaExpenses,
            BankExpenses = bankExpenses,
            TotalDayExpectedCash = totalDayExpectedCash,
            ClosedExpectedCash = closedExpectedCash,
            ClosedActualCash = closedActualCash,
            ClosedVariance = closedVariance,
            PreviousMaxStartingBalance = previousMaxStartingBalance,
            RemainingExpectedCash = remainingExpectedCash,
            ClosuresCount = shiftClosures.Count,
            OrdersCount = ordersCount,
            ReturnsCount = returnsCount,
            DrawerMovements = drawerMovements,
            AccountIds = new
            {
                posCash = ctx.EffectiveDrawerId,
                posBank = ctx.PosBankId,
                posVodafone = ctx.PosVodaId,
                posInstapay = ctx.PosInstaId,
                sales = ctx.SalesId,
                discount = ctx.DiscountId,
                @return = ctx.ReturnId,
                customer = ctx.CustomerId,
                posDailyClosure = ctx.ClosureAccountId
            }
        };
    }

    private static bool IsPosCollectionAccountLine(JournalLine l, HashSet<int> posAccountIds, bool excludeBankAccountName = true)
    {
        var aid = l.AccountId;
        var acc = l.Account;
        var code = acc?.Code ?? "";
        var nameAr = acc?.NameAr ?? "";
        var nameEn = (acc?.NameEn ?? "").ToUpper();

        if (code.StartsWith("1105") || code.StartsWith("1107")) return false;
        if (nameAr.Contains("عملاء") || nameAr.Contains("عميل") || nameEn.Contains("CUSTOMER")) return false;
        if (nameAr.Contains("موردين") || nameAr.Contains("مورد") || nameEn.Contains("SUPPLIER")) return false;

        if (code == "110102" || code.StartsWith("110102") ||
            code == "110103" || code.StartsWith("110103") ||
            code == "110104" || code.StartsWith("110104") ||
            code == "110105" || code.StartsWith("110105") ||
            code == "110106" || code.StartsWith("110106") ||
            code == "110302" || code.StartsWith("110302") ||
            code == "110304" || code.StartsWith("110304") ||
            code == "110305" || code.StartsWith("110305") ||
            code == "110306" || code.StartsWith("110306") ||
            nameAr.Contains("الخزينة الرئيسية") || nameAr.Contains("خزينة رئيسية") || nameAr.Contains("نقدية الحسابات") || nameAr.Contains("حسابات") || nameAr.Contains("الموقع"))
            return false;

        if (posAccountIds.Contains(aid)) return true;

        if (excludeBankAccountName && (nameAr.Contains("حساب البنك") || (nameAr.Contains("بنك") && !nameAr.Contains("شبكات") && !nameAr.Contains("نقاط"))))
            return false;

        if (nameAr.Contains("نقدية الكاشير") || nameAr.Contains("صندوق الكاشير") || nameAr.Contains("درج الكاشير")) return true;
        if (nameAr.Contains("فودافون") && !nameAr.Contains("الموقع") && !nameAr.Contains("الحسابات")) return true;
        if ((nameAr.Contains("انستا") || nameAr.Contains("إنستا") || nameEn.Contains("INSTAPAY")) && !nameAr.Contains("الموقع") && !nameAr.Contains("الحسابات")) return true;
        if (nameAr.Contains("شبكات") || nameAr.Contains("شبكة") || nameAr.Contains("تحصيل") || nameAr.Contains("نقاط")) return true;

        if (code == "110101" || code.StartsWith("110101") ||
            code == "110202" || code.StartsWith("110202") ||
            code == "110301" || code.StartsWith("110301") ||
            code == "110303" || code.StartsWith("110303") ||
            code == "110601" || code.StartsWith("110601"))
            return true;

        return false;
    }

    private static bool IsTransferToSafeOrBank(JournalLine? debitedLine, int sourceAccountId, POSAccountContext ctx, bool includePosElectronic)
    {
        if (debitedLine?.Account == null) return false;
        var destAccountId = debitedLine.AccountId;
        var destCode = debitedLine.Account.Code ?? "";
        var destName = debitedLine.Account.NameAr ?? "";

        return (ctx.ClosureAccountId.HasValue && destAccountId == ctx.ClosureAccountId.Value)
            || destAccountId == ctx.MainCashId
            || (includePosElectronic && destAccountId != sourceAccountId && (destAccountId == ctx.PosBankId || destAccountId == ctx.PosVodaId || destAccountId == ctx.PosInstaId))
            || destCode == "110102" || destCode.StartsWith("110102")
            || destCode == "110103" || destCode.StartsWith("110103")
            || destCode == "110201" || destCode.StartsWith("110201")
            || destCode == "110305" || destCode.StartsWith("110305")
            || destCode == "110306" || destCode.StartsWith("110306")
            || destName.Contains("الخزينة الرئيسية")
            || destName.Contains("خزينة رئيسية")
            || destName.Contains("نقدية الحسابات")
            || destName.Contains("حسابات")
            || destName.Contains("جاري الشركاء")
            || destName.Contains("جاري شريك");
    }

    public static async Task<HashSet<int>> ResolveAllCashierAccountIdsAsync(
        AppDbContext db,
        int? posCashId,
        int? posBankId,
        int? posVodaId,
        int? posInstaId,
        int effectiveDrawerId)
    {
        var posAccountIds = new HashSet<int>(
            new[] { (int?)effectiveDrawerId, posBankId, posVodaId, posInstaId }
                .Where(x => x.HasValue && x.Value != 0)
                .Select(x => x!.Value));

        var allCashierAccountIds = await db.Accounts.AsNoTracking()
            .Where(a =>
                (((a.Code == "110101" || a.Code.StartsWith("110101"))
                  || a.NameAr.Contains("نقدية الكاشير")
                  || a.NameAr.Contains("صندوق الكاشير")
                  || a.NameAr.Contains("درج الكاشير"))
                 && a.Code != "110102" && !a.Code.StartsWith("110102")
                 && a.Code != "110103" && !a.Code.StartsWith("110103")
                 && a.Code != "110104" && !a.Code.StartsWith("110104")
                 && a.Code != "110105" && !a.Code.StartsWith("110105")
                 && a.Code != "110106" && !a.Code.StartsWith("110106")
                 && !a.NameAr.Contains("نقدية الحسابات")
                 && !a.NameAr.Contains("حسابات")
                 && !a.NameAr.Contains("الخزينة الرئيسية"))
                ||
                (((a.NameAr.Contains("فودافون") && !a.NameAr.Contains("الموقع") && !a.NameAr.Contains("الحسابات"))
                  || a.Code == "110301" || a.Code.StartsWith("110301"))
                 && !a.Code.StartsWith("110302") && !a.Code.StartsWith("110306")
                 && !a.Code.StartsWith("1105") && !a.Code.StartsWith("1107"))
                ||
                ((((a.NameAr.Contains("انستا") || a.NameAr.Contains("إنستا") || (a.NameEn != null && a.NameEn.ToUpper().Contains("INSTAPAY"))) && !a.NameAr.Contains("الموقع") && !a.NameAr.Contains("الحسابات"))
                  || a.Code == "110303" || a.Code.StartsWith("110303"))
                 && !a.Code.StartsWith("110304") && !a.Code.StartsWith("110305")
                 && !a.Code.StartsWith("1105") && !a.Code.StartsWith("1107"))
                ||
                (((a.NameAr.Contains("شبكات") || a.NameAr.Contains("شبكة") || a.NameAr.Contains("نقاط بيع") || a.NameAr.Contains("نقاط البيع") || a.NameAr.Contains("POS"))
                  || a.Code == "110202" || a.Code.StartsWith("110202"))
                 && !a.Code.StartsWith("110201") && !a.Code.StartsWith("1105") && !a.Code.StartsWith("1107"))
            )
            .Select(a => a.Id)
            .ToListAsync();

        foreach (var cId in allCashierAccountIds)
        {
            posAccountIds.Add(cId);
        }

        return posAccountIds;
    }
}
