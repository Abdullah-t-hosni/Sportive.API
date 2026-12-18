using Sportive.API.Attributes;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using ClosedXML.Excel;
using Sportive.API.Data;
using Sportive.API.Models;
using Sportive.API.DTOs;
using Sportive.API.Utils;
using Sportive.API.Services;
using Sportive.API.Interfaces;
using Sportive.API.Extensions;

using Microsoft.Extensions.DependencyInjection;

namespace Sportive.API.Controllers;

[ApiController]
[Route("api/[controller]")]
[RequirePermission(ModuleKeys.ReportsMain)]
public class FinancialReportsController : ControllerBase
{
    private readonly AppDbContext _db;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ITranslator _t;

    public FinancialReportsController(AppDbContext db, IServiceScopeFactory scopeFactory, ITranslator t)
    {
        _db = db;
        _scopeFactory = scopeFactory;
        _t = t;
    }

    private async Task<HashSet<int>> ResolveWebsiteBranchIdsAsync()
    {
        var ids = await _db.Branches
            .AsNoTracking()
            .Where(b => b.Name.Contains("متجر")
                     || b.Name.Contains("الموقع")
                     || b.Name.Contains("أونلاين")
                     || b.Name.Contains("اونلاين")
                     || b.Name.Contains("الويب")
                     || b.Name.ToLower().Contains("online")
                     || b.Name.ToLower().Contains("website"))
            .Select(b => b.Id)
            .ToListAsync();

        if (ids.Count == 0) ids.Add(5);
        return ids.ToHashSet();
    }

    private (DateTime From, DateTime To) ResolveBusinessDateRange(DateTime? fromDate, DateTime? toDate, bool defaultToYearStart = true)
    {
        var bizToday = TimeHelper.GetBusinessDate(TimeHelper.GetEgyptTime());
        var endHour = TimeHelper.GetBusinessDayEndHour();
        var defaultFrom = defaultToYearStart ? new DateTime(bizToday.Year, 1, 1) : bizToday;
        var from = (fromDate ?? defaultFrom).Date.AddHours(endHour);
        var to = (toDate ?? bizToday).Date.AddDays(1).AddHours(endHour).AddTicks(-1);
        return (from, to);
    }

    // 
    // SHARED: حساب أرصدة كل الحسابات في فترة زمنية
    private async Task<List<AccountBalance>> GetBalances(DateTime from, DateTime to, OrderSource? source = null, int? isolatedBranchId = null)
    {
        var accounts = await _db.Accounts
            .AsNoTracking()
            .OrderBy(a => a.Code)
            .ToListAsync();

        var websiteBranchIds = await ResolveWebsiteBranchIdsAsync();

        // 1. Consolidate period + opening movements into 1 Server-side GroupBy query
        var query = _db.JournalLines
            .AsNoTracking()
            .Where(l => l.JournalEntry.Status == JournalEntryStatus.Posted
                     && l.JournalEntry.ReversalOfId == null
                     && l.JournalEntry.EntryDate <= to);

        if (source.HasValue)
        {
            if (source.Value == OrderSource.Website)
            {
                query = query.Where(l => l.CostCenter == OrderSource.Website || (l.BranchId.HasValue && websiteBranchIds.Contains(l.BranchId.Value)));
            }
            else
            {
                query = query.Where(l => l.CostCenter == source.Value);
            }
        }

        if (isolatedBranchId.HasValue)
        {
            if (websiteBranchIds.Contains(isolatedBranchId.Value))
            {
                query = query.Where(l => (l.BranchId.HasValue && websiteBranchIds.Contains(l.BranchId.Value))
                                      || l.CostCenter == OrderSource.Website
                                      || l.JournalEntry.CostCenter == OrderSource.Website);
            }
            else
            {
                query = query.Where(l => l.BranchId == isolatedBranchId.Value);
            }
        }

        var groupedBalances = await query
            .GroupBy(l => l.AccountId)
            .Select(g => new
            {
                AccountId = g.Key,
                OpenDr    = g.Sum(l => l.JournalEntry.EntryDate < from ? l.Debit : 0m),
                OpenCr    = g.Sum(l => l.JournalEntry.EntryDate < from ? l.Credit : 0m),
                PeriodDr  = g.Sum(l => l.JournalEntry.EntryDate >= from ? l.Debit : 0m),
                PeriodCr  = g.Sum(l => l.JournalEntry.EntryDate >= from ? l.Credit : 0m)
            })
            .ToListAsync();

        // 3. Create dictionaries for fast lookup
        var periodDrMap = groupedBalances.ToDictionary(x => x.AccountId, x => x.PeriodDr);
        var periodCrMap = groupedBalances.ToDictionary(x => x.AccountId, x => x.PeriodCr);
        var openDrMap   = groupedBalances.ToDictionary(x => x.AccountId, x => x.OpenDr);
        var openCrMap   = groupedBalances.ToDictionary(x => x.AccountId, x => x.OpenCr);

        var accountDict = accounts.ToDictionary(a => a.Id);

        // 4. Initialize balance objects
        var balanceList = accounts.Select(a => {
            var nature = a.Nature;
            // Dynamically override contra-revenue accounts (e.g. Sales Discount starting with 410101 or containing "الخصم الممنوح"/"الخصم المسموح",
            // and Sales Returns starting with 4102 or 4103) to Debit nature so their natural debit balances are correctly calculated as positive numbers in reports.
            if (a.Code.StartsWith("410101") || a.Code.StartsWith("4102") || a.Code.StartsWith("4103") || 
                (a.NameAr != null && (a.NameAr.Contains("الخصم الممنوح") || a.NameAr.Contains("الخصم المسموح") || a.NameAr.Contains("مرتجع المبيعات"))) || 
                (a.NameEn != null && (a.NameEn.ToLower().Contains("allowed discount") || a.NameEn.ToLower().Contains("sales return") || a.NameEn.ToLower().Contains("sales discount"))))
            {
                nature = AccountNature.Debit;
            }

            int computedLevel = 1;
            var curr = a;
            var visited = new HashSet<int> { a.Id };
            while (curr.ParentId.HasValue && accountDict.TryGetValue(curr.ParentId.Value, out var p))
            {
                if (visited.Contains(p.Id))
                {
                    break; // Protect against circular parent-child loops
                }
                visited.Add(p.Id);
                computedLevel++;
                curr = p;
            }

            return new AccountBalance
            {
                Id           = a.Id,
                Code         = a.Code ?? "",
                NameAr       = a.NameAr ?? "",
                Type         = a.Type,
                Nature       = nature,
                ParentId     = a.ParentId,
                Level        = computedLevel,
                IsLeaf       = a.IsLeaf,
                IsActive     = a.IsActive,
                OpenDebit    = Math.Round((nature == AccountNature.Debit  ? a.OpeningBalance : 0) + openDrMap.GetValueOrDefault(a.Id, 0), 2),
                OpenCredit   = Math.Round((nature == AccountNature.Credit ? a.OpeningBalance : 0) + openCrMap.GetValueOrDefault(a.Id, 0), 2),
                PeriodDebit  = Math.Round(periodDrMap.GetValueOrDefault(a.Id, 0), 2),
                PeriodCredit = Math.Round(periodCrMap.GetValueOrDefault(a.Id, 0), 2)
            };
        }).ToList();

        // We sort by Level descending to mathematically guarantee that children are processed before their parents.
        // This is 100% stable and immune to database column drifts.
        var balanceDict = balanceList.ToDictionary(b => b.Id);
        var itemsToRollUp = balanceList.OrderByDescending(b => b.Level).ToList();
        
        foreach (var b in itemsToRollUp)
        {
            if (b.ParentId.HasValue && balanceDict.TryGetValue(b.ParentId.Value, out var parent))
            {
                parent.OpenDebit    = Math.Round(parent.OpenDebit + b.OpenDebit, 2);
                parent.OpenCredit   = Math.Round(parent.OpenCredit + b.OpenCredit, 2);
                parent.PeriodDebit  = Math.Round(parent.PeriodDebit + b.PeriodDebit, 2);
                parent.PeriodCredit = Math.Round(parent.PeriodCredit + b.PeriodCredit, 2);
            }
        }

        // 6. Calculate net balances
        foreach (var b in balanceList)
        {
            b.OpenBalance = Math.Round(b.Nature == AccountNature.Debit ? b.OpenDebit - b.OpenCredit : b.OpenCredit - b.OpenDebit, 2);
            var closingDr = Math.Round(b.OpenDebit + b.PeriodDebit, 2);
            var closingCr = Math.Round(b.OpenCredit + b.PeriodCredit, 2);
            b.ClosingBal = Math.Round(b.Nature == AccountNature.Debit ? closingDr - closingCr : closingCr - closingDr, 2);
            b.PeriodBal = Math.Round(b.Nature == AccountNature.Debit ? b.PeriodDebit - b.PeriodCredit : b.PeriodCredit - b.PeriodDebit, 2);
        }

        return balanceList;
    }

    // helper: مجموع نوع حسابات معين
    private static decimal SumType(List<AccountBalance> balances, AccountType type)
        => balances.Where(b => b.Type == type && b.IsLeaf).Sum(b => b.ClosingBal);

    // 1. ميزان المراجعة  GET /api/financialreports/trial-balance
    // 
    [HttpGet("trial-balance")]
    public async Task<IActionResult> TrialBalance(
        [FromQuery] DateTime? fromDate = null,
        [FromQuery] DateTime? toDate   = null,
        [FromQuery] OrderSource? source = null,
        [FromQuery] bool      excel    = false,
        [FromQuery] int?      branchId = null)
    {
        // 🕒 BUSINESS DAY OFFSET: Uses tenant's configured cutoff hour & business date.
        var (from, to) = ResolveBusinessDateRange(fromDate, toDate);

        int? isolatedBranchId = await User.HasViewAllBranchesAsync(HttpContext) ? branchId : User.GetBranchId();

        var balances = await GetBalances(from, to, source, isolatedBranchId);
        var rows = balances
            .OrderBy(b => b.Code)
            .Select(b => {
                // حساب الرصيد الافتتاحي (مدين/دائن) بناءً على الطبيعة والفرق
                decimal oDr = 0, oCr = 0;
                if (b.Nature == AccountNature.Debit) {
                    oDr = b.OpenBalance > 0 ? b.OpenBalance : 0;
                    oCr = b.OpenBalance < 0 ? -b.OpenBalance : 0;
                } else {
                    oCr = b.OpenBalance > 0 ? b.OpenBalance : 0;
                    oDr = b.OpenBalance < 0 ? -b.OpenBalance : 0;
                }

                // حساب الرصيد الختامي (مدين/دائن) بناءً على الطبيعة والفرق
                decimal cDr = 0, cCr = 0;
                if (b.Nature == AccountNature.Debit) {
                    cDr = b.ClosingBal > 0 ? b.ClosingBal : 0;
                    cCr = b.ClosingBal < 0 ? -b.ClosingBal : 0;
                } else {
                    cCr = b.ClosingBal > 0 ? b.ClosingBal : 0;
                    cDr = b.ClosingBal < 0 ? -b.ClosingBal : 0;
                }

                return new TrialBalanceRow(
                    b.Code, b.NameAr, b.Level,
                    oDr, oCr,
                    b.PeriodDebit, b.PeriodCredit,
                    cDr, cCr,
                    b.Id
                );
            }).ToList();

        if (excel)
        {
            return ExcelTrialBalance(rows, from, to);
        }

        // حساب الإجماليات من السطور الرئيسية (Level 1) لضمان المطابقة الكاملة مع ما يراه المستخدم
        var rootRows = rows.Where(r => r.Level == 1).ToList();

        return Ok(new {
            Version = "v2-deterministic-rollup",
            from, to, source,
            CostCenterLabel = source == OrderSource.Website ? _t.Get("SupplierPayments.Website") : (source == OrderSource.POS ? _t.Get("SupplierPayments.POS") : _t.Get("SupplierPayments.General")),
            rows,
            totalOpenDebit    = Math.Round(rootRows.Sum(r => r.OpenDebit), 2),
            totalOpenCredit   = Math.Round(rootRows.Sum(r => r.OpenCredit), 2),
            totalPeriodDebit  = Math.Round(rootRows.Sum(r => r.PeriodDebit), 2),
            totalPeriodCredit = Math.Round(rootRows.Sum(r => r.PeriodCredit), 2),
            totalClosingDebit = Math.Round(rootRows.Sum(r => r.ClosingDebit), 2),
            totalClosingCredit= Math.Round(rootRows.Sum(r => r.ClosingCredit), 2),
        });
    }

    // 2. قائمة الدخل   GET /api/financialreports/income-statement
    [HttpGet("income-statement")]
    public async Task<IActionResult> IncomeStatement(
        [FromQuery] DateTime? fromDate = null,
        [FromQuery] DateTime? toDate   = null,
        [FromQuery] OrderSource? source = null,
        [FromQuery] bool      excel    = false,
        [FromQuery] int?      branchId = null)
    {
        // 🕒 BUSINESS DAY OFFSET: Uses tenant's configured cutoff hour & business date.
        var (from, to) = ResolveBusinessDateRange(fromDate, toDate);

        int? isolatedBranchId = await User.HasViewAllBranchesAsync(HttpContext) ? branchId : User.GetBranchId();

        var balances = await GetBalances(from, to, source, isolatedBranchId);

        // الإيرادات:
        // • الحسابات ذات الطبيعة الدائنة (مبيعات) → قيمة موجبة
        // • الحسابات ذات الطبيعة المدينة (مرتجعات، خصومات ممنوحة) → قيمة سالبة (خصم من الإيراد)
        var revenues = balances
            .Where(b => (b.Type == AccountType.Revenue || b.Code.StartsWith("4")) && b.PeriodBal != 0)
            .OrderBy(b => b.Code)
            .Select(b => new IncomeRow(b.Code, b.NameAr, b.Level,
                b.Nature == AccountNature.Credit ? b.PeriodBal : -b.PeriodBal))
            .ToList();

        // المصاريف:
        // • الحسابات ذات الطبيعة المدينة (مصاريف عادية) → قيمة موجبة
        // • الحسابات ذات الطبيعة الدائنة (خصم مكتسب، إيرادات مقابل مصروف) → قيمة سالبة
        var expenses = balances
            .Where(b => (b.Type == AccountType.Expense || b.Code.StartsWith("5")) && !b.Code.StartsWith("4") && b.PeriodBal != 0)
            .OrderBy(b => b.Code)
            .Select(b => new IncomeRow(b.Code, b.NameAr, b.Level,
                b.Nature == AccountNature.Debit ? b.PeriodBal : -b.PeriodBal))
            .ToList();

        // الإجماليات من الحسابات الجذرية (Level 1) — PeriodBal هو الصافي بعد rollup
        var totalRevenues = balances.Where(b => (b.Type == AccountType.Revenue || b.Code.StartsWith("4")) && b.Level == 1).Sum(b => b.PeriodBal);
        var totalExpenses = balances.Where(b => (b.Type == AccountType.Expense || b.Code.StartsWith("5")) && !b.Code.StartsWith("4") && b.Level == 1).Sum(b => b.PeriodBal);
        var netProfit     = totalRevenues - totalExpenses;

        if (excel)
        {
            return ExcelIncomeStatement(revenues, expenses, totalRevenues, totalExpenses, netProfit, from, to);
        }

        return Ok(new {
            Version = "v2-deterministic-rollup",
            from, to, source,
            CostCenterLabel = source == OrderSource.Website ? _t.Get("SupplierPayments.Website") : (source == OrderSource.POS ? _t.Get("SupplierPayments.POS") : _t.Get("SupplierPayments.General")),
            revenues,
            expenses,
            totalRevenues,
            totalExpenses,
            netProfit,
            isProfit = netProfit >= 0
        });
    }

    // 3. الميزانية العمومية  GET /api/financialreports/balance-sheet
    // 
    [HttpGet("balance-sheet")]
    public async Task<IActionResult> BalanceSheet(
        [FromQuery] DateTime? toDate = null,
        [FromQuery] OrderSource? source = null,
        [FromQuery] bool      excel  = false,
        [FromQuery] int?      branchId = null)
    {
        // 🕒 BUSINESS DAY OFFSET: Uses tenant's configured cutoff hour & business date.
        var from = new DateTime(2000, 1, 1, TimeHelper.GetBusinessDayEndHour(), 0, 0);
        var (_, to) = ResolveBusinessDateRange(null, toDate);

        int? isolatedBranchId = await User.HasViewAllBranchesAsync(HttpContext) ? branchId : User.GetBranchId();

        var balances = await GetBalances(from, to, source, isolatedBranchId);

        // الأصول — طبيعة مدين (closingBal = Dr - Cr)
        var assets = balances
            .Where(b => b.Type == AccountType.Asset && b.ClosingBal != 0)
            .OrderBy(b => b.Code)
            .Select(b => new BalanceSheetRow(b.Code, b.NameAr, b.Level, b.ClosingBal))
            .ToList();

        var liabilities = balances
            .Where(b => b.Type == AccountType.Liability && b.ClosingBal != 0)
            .OrderBy(b => b.Code)
            .Select(b => new BalanceSheetRow(b.Code, b.NameAr, b.Level, b.ClosingBal))
            .ToList();

        var equity = balances
            .Where(b => b.Type == AccountType.Equity && b.ClosingBal != 0)
            .OrderBy(b => b.Code)
            .Select(b => new BalanceSheetRow(b.Code, b.NameAr, b.Level, b.ClosingBal))
            .ToList();

        // صافي الربح للفترة يضاف لحقوق الملكية ونظهره في القائمة للشفافية (reuse already computed balances!)
        var totalRev   = balances.Where(b => (b.Type == AccountType.Revenue || b.Code.StartsWith("4")) && b.Level == 1).Sum(b => b.ClosingBal);
        var totalExp   = balances.Where(b => (b.Type == AccountType.Expense || b.Code.StartsWith("5")) && !b.Code.StartsWith("4") && b.Level == 1).Sum(b => b.ClosingBal);
        var netProfit  = totalRev - totalExp;

        if (netProfit != 0)
        {
            equity.Add(new BalanceSheetRow("N/P", _t.Get("Reports.NetProfitLoss"), 1, netProfit));
        }

        var totalAssets      = balances.Where(b => b.Type == AccountType.Asset && b.Level == 1).Sum(b => b.ClosingBal);
        var totalLiabilities = balances.Where(b => b.Type == AccountType.Liability && b.Level == 1).Sum(b => b.ClosingBal);
        var totalEquity      = balances.Where(b => b.Type == AccountType.Equity && b.Level == 1).Sum(b => b.ClosingBal);
        var totalLiabEquity  = totalLiabilities + totalEquity + netProfit;

        if (excel)
        {
            return ExcelBalanceSheet(assets, liabilities, equity, netProfit,
                totalAssets, totalLiabilities, totalEquity, to);
        }

        return Ok(new {
            Version = "v2-deterministic-rollup",
            to, source,
            CostCenterLabel = source == OrderSource.Website ? _t.Get("SupplierPayments.Website") : (source == OrderSource.POS ? _t.Get("SupplierPayments.POS") : _t.Get("SupplierPayments.General")),
            assets, liabilities, equity, netProfit,
            totalAssets, totalLiabilities, totalEquity, totalLiabEquity,
            isBalanced = Math.Round(totalAssets, 2) == Math.Round(totalLiabEquity, 2)
        });
    }

    // 4. دفتر الأستاذ  GET /api/financialreports/ledger
    [HttpGet("ledger")]
    public async Task<IActionResult> Ledger(
        [FromQuery] int?      accountId  = null,
        [FromQuery] int?      customerId = null,
        [FromQuery] int?      supplierId = null,
        [FromQuery] int?      employeeId = null,
        [FromQuery] DateTime? fromDate   = null,
        [FromQuery] DateTime? toDate     = null,
        [FromQuery] string?   search     = null,
        [FromQuery] OrderSource? source  = null,
        [FromQuery] bool      excel      = false,
        [FromQuery] int?      branchId   = null)
    {
        var (from, to) = ResolveBusinessDateRange(fromDate, toDate);
        var websiteBranchIds = await ResolveWebsiteBranchIdsAsync();
 
        var q = _db.JournalLines
            .AsNoTracking()
            .Where(l => l.JournalEntry.Status == JournalEntryStatus.Posted
                     && l.JournalEntry.ReversalOfId == null
                     && l.JournalEntry.EntryDate >= from
                     && l.JournalEntry.EntryDate <= to);

        bool canViewAll = await User.HasViewAllBranchesAsync(HttpContext);
        int? effectiveBranchId = canViewAll ? branchId : User.GetBranchId();
        if (effectiveBranchId.HasValue)
        {
            if (websiteBranchIds.Contains(effectiveBranchId.Value))
                q = q.Where(l => (l.BranchId.HasValue && websiteBranchIds.Contains(l.BranchId.Value)) || l.CostCenter == OrderSource.Website || l.JournalEntry.CostCenter == OrderSource.Website);
            else
                q = q.Where(l => l.BranchId == effectiveBranchId.Value);
        }
 
        if (source.HasValue)
            q = q.Where(l => l.CostCenter == source.Value);

        if (!string.IsNullOrEmpty(search))
        {
            q = q.Where(l => (l.Description != null && l.Description.Contains(search))
                          || (l.JournalEntry.Description != null && l.JournalEntry.Description.Contains(search))
                          || (l.JournalEntry.Reference != null && l.JournalEntry.Reference.Contains(search)));
        }

        if (accountId.HasValue)
            q = q.Where(l => l.AccountId == accountId.Value);
        
        if (customerId.HasValue)
            q = q.Where(l => l.CustomerId == customerId.Value);
            
        if (supplierId.HasValue)
            q = q.Where(l => l.SupplierId == supplierId.Value);

        if (employeeId.HasValue)
            q = q.Where(l => l.EmployeeId == employeeId.Value);

        var lines = await q
            .OrderBy(l => l.JournalEntry.EntryDate)
            .ThenBy(l => l.JournalEntry.CreatedAt)
            .ThenBy(l => l.JournalEntryId)
            .ThenBy(l => l.Id)
            .Select(l => new
            {
                l.Id,
                l.AccountId,
                AccountCode = l.Account.Code,
                AccountName = l.Account.NameAr,
                l.JournalEntryId,
                EntryDate = l.JournalEntry.EntryDate,
                EntryCreatedAt = l.JournalEntry.CreatedAt,
                EntryNumber = l.JournalEntry.EntryNumber,
                EntryType = l.JournalEntry.Type,
                EntryDescription = l.JournalEntry.Description,
                LineDescription = l.Description,
                l.Debit,
                l.Credit,
                Reference = l.JournalEntry.Reference,
                OrderId = l.JournalEntry.OrderId,
                PurchaseInvoiceId = l.JournalEntry.PurchaseInvoiceId,
                SupplierName = l.Supplier != null ? l.Supplier.Name : null,
                CustomerName = l.Customer != null ? l.Customer.FullName : null,
                EmployeeName = l.Employee != null ? l.Employee.Name : null
            })
            .ToListAsync();

        // الرصيد الافتتاحي لكل حساب — consolidated into 1 GroupBy query instead of N+1 loop!
        var accountIds = lines.Select(l => l.AccountId).Distinct().ToList();
        var openingMap = new Dictionary<int, decimal>();

        var accountMap = accountIds.Count == 0
            ? new Dictionary<int, (AccountNature Nature, decimal OpeningBalance)>()
            : await _db.Accounts.AsNoTracking()
                .Where(a => accountIds.Contains(a.Id))
                .ToDictionaryAsync(a => a.Id, a => (a.Nature, a.OpeningBalance));

        if (accountIds.Count > 0)
        {
            var openQ = _db.JournalLines.AsNoTracking()
                .Where(l => accountIds.Contains(l.AccountId)
                         && l.JournalEntry.Status == JournalEntryStatus.Posted
                         && l.JournalEntry.ReversalOfId == null
                         && l.JournalEntry.EntryDate < from);

            if (effectiveBranchId.HasValue)
            {
                if (websiteBranchIds.Contains(effectiveBranchId.Value))
                    openQ = openQ.Where(l => (l.BranchId.HasValue && websiteBranchIds.Contains(l.BranchId.Value)) || l.CostCenter == OrderSource.Website || l.JournalEntry.CostCenter == OrderSource.Website);
                else
                    openQ = openQ.Where(l => l.BranchId == effectiveBranchId.Value);
            }

            var openSums = await openQ
                .GroupBy(l => l.AccountId)
                .Select(g => new { AccountId = g.Key, Dr = g.Sum(l => l.Debit), Cr = g.Sum(l => l.Credit) })
                .ToDictionaryAsync(x => x.AccountId, x => (x.Dr, x.Cr));

            foreach (var aId in accountIds)
            {
                if (!accountMap.TryGetValue(aId, out var acct)) continue;
                var sums = openSums.GetValueOrDefault(aId);
                var openDr = sums.Dr + (acct.Nature == AccountNature.Debit ? acct.OpeningBalance : 0m);
                var openCr = sums.Cr + (acct.Nature == AccountNature.Credit ? acct.OpeningBalance : 0m);
                openingMap[aId] = acct.Nature == AccountNature.Debit ? openDr - openCr : openCr - openDr;
            }
        }

        // بناء السجلات مع الرصيد المتراكم — مرتبة حسب التاريخ ثم رقم القيد
        var ledgerRows = new List<LedgerRow>(lines.Count);
        var balanceMap = new Dictionary<int, decimal>(openingMap);

        foreach (var line in lines)
        {
            if (!accountMap.TryGetValue(line.AccountId, out var acct)) continue;

            if (!balanceMap.ContainsKey(line.AccountId))
                balanceMap[line.AccountId] = 0;

            if (acct.Nature == AccountNature.Debit)
                balanceMap[line.AccountId] += line.Debit - line.Credit;
            else
                balanceMap[line.AccountId] += line.Credit - line.Debit;

            ledgerRows.Add(new LedgerRow(
                line.AccountId, line.AccountCode, line.AccountName,
                line.EntryDate, line.EntryNumber,
                line.EntryType.ToString(),
                line.EntryDescription ?? line.LineDescription ?? "",
                line.Debit, line.Credit, balanceMap[line.AccountId],
                line.Reference, line.JournalEntryId,
                line.EntryType == JournalEntryType.AssetDepreciation || line.EntryType == JournalEntryType.AssetDisposal
                    ? line.Reference
                    : (line.SupplierName ?? line.CustomerName ?? line.EmployeeName),
                line.OrderId, line.PurchaseInvoiceId,
                line.EntryCreatedAt
            ));
        }

        if (excel)
        {
            return ExcelLedger(ledgerRows, openingMap, from, to);
        }
      
        // تحسين: تجميع العملاء والموردين تحت حسابات رقابة إذا لم يكن هناك فلترة محددة
        var grouped = ledgerRows
            .GroupBy(r => {
                if (r.AccountCode.StartsWith("1107") && !customerId.HasValue)
                    return new { Id = 0, Code = "1107", Name = _t.Get("Reports.TotalCustomers") };
                if (r.AccountCode.StartsWith("2101") && !supplierId.HasValue)
                    return new { Id = 0, Code = "2101", Name = _t.Get("Reports.TotalSuppliers") };
                return new { Id = r.AccountId, Code = r.AccountCode, Name = r.AccountName };
            })
            .OrderBy(g => g.Key.Code)
            .Select(g => {
                // حساب الرصيد الافتتاحي المجمع
                decimal totalOpen = 0;
                if (g.Key.Id == 0) {
                    var ids = ledgerRows.Where(r => r.AccountCode.StartsWith(g.Key.Code)).Select(r => r.AccountId).Distinct();
                    totalOpen = ids.Sum(id => openingMap.GetValueOrDefault(id, 0));
                } else {
                    totalOpen = openingMap.GetValueOrDefault(g.Key.Id, 0);
                }

                return new {
                    AccountId = g.Key.Id,
                    AccountCode = g.Key.Code,
                    AccountName = g.Key.Name,
                    openingBalance = totalOpen,
                    rows = g.OrderBy(r => r.Date)
                            .ThenBy(r => r.CreatedAt ?? r.Date)
                            .ThenBy(r => r.JournalEntryId).ToList(),
                    closingBalance = g.OrderBy(r => r.Date)
                                      .ThenBy(r => r.CreatedAt ?? r.Date)
                                      .ThenBy(r => r.JournalEntryId).LastOrDefault()?.RunningBalance ?? 0
                };
            }).ToList();

        return Ok(new { from, to, source, CostCenterLabel = source == OrderSource.Website ? _t.Get("SupplierPayments.Website") : (source == OrderSource.POS ? _t.Get("SupplierPayments.POS") : _t.Get("SupplierPayments.General")), accounts = grouped });
    }

    // 5. تشخيص الصحة المحاسبية (Accounting Health Check)
   
    [HttpGet("health-check")]
    public async Task<IActionResult> AccountingHealthCheck()
    {
        var unbalancedEntries = await _db.JournalEntries
            .Include(e => e.Lines)
            .OrderByDescending(e => e.EntryDate)
            .Select(e => new {
                e.Id, e.EntryNumber, e.EntryDate, e.Description, e.Type,
                TotalDebit = e.Lines.Sum(l => l.Debit),
                TotalCredit = e.Lines.Sum(l => l.Credit),
                Difference = Math.Abs(e.Lines.Sum(l => l.Debit) - e.Lines.Sum(l => l.Credit))
            })
            .Where(e => e.Difference > 0.009m)
            .Take(100)
            .ToListAsync();

        var inactiveAccountLines = await _db.JournalLines
            .Include(l => l.Account).Include(l => l.JournalEntry)
            .Where(l => l.Account != null && !l.Account.IsActive)
            .Select(l => new { l.Id, l.JournalEntryId, EntryNumber = l.JournalEntry.EntryNumber, AccountCode = l.Account.Code, AccountName = l.Account.NameAr, l.Debit, l.Credit })
            .Take(100).ToListAsync();

        var orphanLines = await _db.JournalLines
            .Include(l => l.JournalEntry)
            .Where(l => l.AccountId == 0 || l.Account == null)
            .Select(l => new { l.Id, l.JournalEntryId, EntryNumber = l.JournalEntry != null ? l.JournalEntry.EntryNumber : "N/A", l.Debit, l.Credit })
            .ToListAsync();

        return Ok(new { isHealthy = !unbalancedEntries.Any() && !inactiveAccountLines.Any() && !orphanLines.Any(), unbalancedEntries, inactiveAccountLines, orphanLines });
    }

    [HttpPost("heal-accounting")]
    public async Task<IActionResult> HealAccounting()
    {
        var fixedCount = 0;
        var inactiveLines = await _db.JournalLines.Include(l => l.Account).Where(l => l.Account != null && !l.Account.IsActive).ToListAsync();
        foreach (var line in inactiveLines)
        {
            var parent = await _db.Accounts.Where(a => a.Id == line.Account.ParentId && a.IsActive).FirstOrDefaultAsync();
            if (parent == null) {
                var codeRoot = line.Account.Code.Substring(0, 1);
                parent = await _db.Accounts.Where(a => a.Code.StartsWith(codeRoot) && a.Level == 1 && a.IsActive).FirstOrDefaultAsync();
            }
            if (parent != null) { line.AccountId = parent.Id; fixedCount++; }
        }
        if (fixedCount > 0) await _db.SaveChangesAsync();

        // 2. Sync Entity IDs (Ensure SupplierId/CustomerId/EmployeeId are set on relevant lines)
        using var scope = _scopeFactory.CreateScope();
        var core = scope.ServiceProvider.GetRequiredService<AccountingCoreService>();
        await core.SyncAllEntityIdsAsync();

        return Ok(new { message = _t.Get("Reports.HealSuccess", fixedCount.ToString()), fixedCount });
    }

    [HttpGet("account-statement")]
    public async Task<IActionResult> AccountStatement(
        [FromQuery] int?      accountId  = null,
        [FromQuery] int?      customerId = null,
        [FromQuery] int?      supplierId = null,
        [FromQuery] int?      employeeId = null,
        [FromQuery] DateTime? fromDate   = null,
        [FromQuery] DateTime? toDate     = null,
        [FromQuery] string?   search     = null,
        [FromQuery] OrderSource? source  = null,
        [FromQuery] bool      excel      = false,
        [FromQuery] int?      branchId   = null,
        [FromQuery] string?   sortBy     = null,
        [FromQuery] string?   sortDir    = null)
    {
        var (from, to) = ResolveBusinessDateRange(fromDate, toDate);
        var websiteBranchIds = await ResolveWebsiteBranchIdsAsync();

        int targetId = accountId ?? 0;
        
        // If accountId is missing but we have an entity ID, resolve the control account
        if (targetId == 0)
        {
            if (customerId.HasValue) 
                targetId = await _db.Accounts.Where(a => a.Code.StartsWith("1107")).Select(a => a.Id).FirstOrDefaultAsync();
            else if (supplierId.HasValue)
                targetId = await _db.Accounts.Where(a => a.Code.StartsWith("2101")).Select(a => a.Id).FirstOrDefaultAsync();
            else if (employeeId.HasValue)
                targetId = await _db.Accounts.Where(a => a.Code.StartsWith("2102") || a.Code.StartsWith("2103") || a.Code.StartsWith("1105") || a.Code.StartsWith("1108")).Select(a => a.Id).FirstOrDefaultAsync();
        }

        if (targetId == 0)
        {
            return BadRequest(new { message = _t.Get("Reports.SelectAccountOrEntity") });
        }

        var acct = await _db.Accounts.AsNoTracking().FirstOrDefaultAsync(a => a.Id == targetId);
        if (acct == null)
        {
            return NotFound(new { message = _t.Get("Reports.AccountNotFound") });
        }

        var targetAccountIds = new List<int> { targetId };
        if (!acct.IsLeaf)
        {
            targetAccountIds = await _db.Accounts.AsNoTracking().Where(a => a.Code.StartsWith(acct.Code)).Select(a => a.Id).ToListAsync();
        }

        if (employeeId.HasValue)
        {
            var emp = await _db.Employees.AsNoTracking().FirstOrDefaultAsync(e => e.Id == employeeId.Value);
            var empRelatedCodes = new List<string> { "2102", "1105", "2103" };
            var empRelatedAccIds = await _db.Accounts.AsNoTracking()
                .Where(a => empRelatedCodes.Any(c => a.Code.StartsWith(c)))
                .Select(a => a.Id)
                .ToListAsync();

            if (emp?.AccountId.HasValue == true)
            {
                empRelatedAccIds.Add(emp.AccountId.Value);
            }

            targetAccountIds = empRelatedAccIds.Distinct().ToList();
        }

 
        var openQ = _db.JournalLines.AsNoTracking()
            .Where(l => l.JournalEntry.Status == JournalEntryStatus.Posted
                     && l.JournalEntry.ReversalOfId == null
                     && l.JournalEntry.EntryDate < from);
  
        if (source.HasValue) openQ = openQ.Where(l => l.CostCenter == source.Value);

        bool canViewAll = await User.HasViewAllBranchesAsync(HttpContext);
        int? isolatedBranchId = !canViewAll ? User.GetBranchId() : null;
        if (!canViewAll)
        {
            if (isolatedBranchId.HasValue)
            {
                if (websiteBranchIds.Contains(isolatedBranchId.Value))
                    openQ = openQ.Where(l => (l.BranchId.HasValue && websiteBranchIds.Contains(l.BranchId.Value)) || l.CostCenter == OrderSource.Website || l.JournalEntry.CostCenter == OrderSource.Website);
                else
                    openQ = openQ.Where(l => l.BranchId == isolatedBranchId.Value);
            }
        }
        else if (branchId.HasValue) 
        {
            if (websiteBranchIds.Contains(branchId.Value))
                openQ = openQ.Where(l => (l.BranchId.HasValue && websiteBranchIds.Contains(l.BranchId.Value)) || l.CostCenter == OrderSource.Website || l.JournalEntry.CostCenter == OrderSource.Website);
            else
                openQ = openQ.Where(l => l.BranchId == branchId.Value);
        }
        
        if (customerId.HasValue)
        {
            openQ = openQ.Where(l => l.CustomerId == customerId && targetAccountIds.Contains(l.AccountId));
        }
        else if (supplierId.HasValue)
        {
            openQ = openQ.Where(l => l.SupplierId == supplierId && targetAccountIds.Contains(l.AccountId));
        }
        else if (employeeId.HasValue)
        {
            openQ = openQ.Where(l => l.EmployeeId == employeeId && targetAccountIds.Contains(l.AccountId));
        }
        else
        {
            openQ = openQ.Where(l => targetAccountIds.Contains(l.AccountId));
        }
 
        var openTotals = await openQ
            .GroupBy(_ => 1)
            .Select(g => new { Dr = g.Sum(l => l.Debit), Cr = g.Sum(l => l.Credit) })
            .FirstOrDefaultAsync();
        var openDr = openTotals?.Dr ?? 0m;
        var openCr = openTotals?.Cr ?? 0m;
        
        var openBal = acct.Nature == AccountNature.Debit ? openDr - openCr : openCr - openDr;

        if (acct.Code.Length > 4)
        {
            openBal += acct.OpeningBalance;
        }
        else if (!customerId.HasValue && !supplierId.HasValue && !employeeId.HasValue)
        {
            var openingSum = await _db.Accounts.AsNoTracking().Where(a => a.Code.StartsWith(acct.Code))
                .SumAsync(a => (decimal?)a.OpeningBalance) ?? 0;
            openBal += openingSum;
        }

        var q = _db.JournalLines.AsNoTracking()
            .Where(l => l.JournalEntry.Status == JournalEntryStatus.Posted
                     && l.JournalEntry.ReversalOfId == null
                     && l.JournalEntry.EntryDate >= from
                     && l.JournalEntry.EntryDate <= to);

        if (!canViewAll)
        {
            if (isolatedBranchId.HasValue)
            {
                if (websiteBranchIds.Contains(isolatedBranchId.Value))
                    q = q.Where(l => (l.BranchId.HasValue && websiteBranchIds.Contains(l.BranchId.Value)) || l.CostCenter == OrderSource.Website || l.JournalEntry.CostCenter == OrderSource.Website);
                else
                    q = q.Where(l => l.BranchId == isolatedBranchId.Value);
            }
        }
        else if (branchId.HasValue) 
        {
            if (websiteBranchIds.Contains(branchId.Value))
                q = q.Where(l => (l.BranchId.HasValue && websiteBranchIds.Contains(l.BranchId.Value)) || l.CostCenter == OrderSource.Website || l.JournalEntry.CostCenter == OrderSource.Website);
            else
                q = q.Where(l => l.BranchId == branchId.Value);
        }

        if (customerId.HasValue)
        {
            q = q.Where(l => l.CustomerId == customerId && targetAccountIds.Contains(l.AccountId));
        }
        else if (supplierId.HasValue)
        {
            q = q.Where(l => l.SupplierId == supplierId && targetAccountIds.Contains(l.AccountId));
        }
        else if (employeeId.HasValue)
        {
            q = q.Where(l => l.EmployeeId == employeeId && targetAccountIds.Contains(l.AccountId));
        }
        else
        {
            q = q.Where(l => targetAccountIds.Contains(l.AccountId));
        }

        if (source.HasValue) q = q.Where(l => l.CostCenter == source.Value);

        if (!string.IsNullOrEmpty(search)) q = q.Where(l => (l.Description != null && l.Description.Contains(search)) || (l.JournalEntry.Description != null && l.JournalEntry.Description.Contains(search)));

        var desc = sortDir?.Equals("desc", StringComparison.OrdinalIgnoreCase) == true;
        var orderedQ = sortBy?.ToLower() == "createdat"
            ? q.OrderBy(l => l.JournalEntry.CreatedAt)
               .ThenBy(l => l.JournalEntry.EntryDate)
               .ThenBy(l => l.JournalEntryId)
               .ThenBy(l => l.Id)
            : q.OrderBy(l => l.JournalEntry.EntryDate)
               .ThenBy(l => l.JournalEntry.CreatedAt)
               .ThenBy(l => l.JournalEntryId)
               .ThenBy(l => l.Id);

        var periodLines = await orderedQ
            .Select(l => new
            {
                l.JournalEntryId,
                EntryDate = l.JournalEntry.EntryDate,
                EntryNumber = l.JournalEntry.EntryNumber,
                EntryType = l.JournalEntry.Type,
                EntryDescription = l.JournalEntry.Description,
                LineDescription = l.Description,
                l.Debit,
                l.Credit,
                Reference = l.JournalEntry.Reference,
                OrderId = l.JournalEntry.OrderId,
                PurchaseInvoiceId = l.JournalEntry.PurchaseInvoiceId,
                EntryCreatedAt = l.JournalEntry.CreatedAt,
                SupplierName = l.Supplier != null ? l.Supplier.Name : null,
                CustomerName = l.Customer != null ? l.Customer.FullName : null,
                EmployeeName = l.Employee != null ? l.Employee.Name : null,
                BranchName = l.Branch != null ? l.Branch.Name : null
            })
            .ToListAsync();

        var runBal = openBal;
        var rows = periodLines.Select(l => {
            if (acct.Nature == AccountNature.Debit) runBal += l.Debit - l.Credit; else runBal += l.Credit - l.Debit;
            return new LedgerRow(targetId, acct.Code, acct.NameAr, l.EntryDate, l.EntryNumber, l.EntryType.ToString(), l.EntryDescription ?? l.LineDescription ?? "", l.Debit, l.Credit, runBal, l.Reference, l.JournalEntryId, 
                l.EntryType == JournalEntryType.AssetDepreciation || l.EntryType == JournalEntryType.AssetDisposal 
                    ? l.Reference 
                    : (l.SupplierName ?? l.CustomerName ?? l.EmployeeName ?? l.BranchName ?? "فرع المسلة"),
                l.OrderId, l.PurchaseInvoiceId,
                l.EntryCreatedAt);
        }).ToList();

        if (desc)
        {
            rows.Reverse();
        }

        if (excel)
        {
            return ExcelAccountStatement(acct, rows, openBal, from, to);
        }
        
        return Ok(new { from, to, source, CostCenterLabel = source == OrderSource.Website ? _t.Get("SupplierPayments.Website") : (source == OrderSource.POS ? _t.Get("SupplierPayments.POS") : _t.Get("SupplierPayments.General")), account = new { acct.Id, acct.Code, acct.NameAr, Nature = acct.Nature.ToString() }, openingBalance = openBal, rows, totalDebit = rows.Sum(r => r.Debit), totalCredit = rows.Sum(r => r.Credit), closingBalance = rows.LastOrDefault()?.RunningBalance ?? openBal });
    }



    // 6. قائمة التدفقات النقدية  GET /api/financialreports/cash-flow

    [HttpGet("cash-flow")]
    public async Task<IActionResult> CashFlow(
        [FromQuery] DateTime? fromDate = null,
        [FromQuery] DateTime? toDate   = null,
        [FromQuery] OrderSource? source = null,
        [FromQuery] bool      excel    = false,
        [FromQuery] int?      branchId = null,
        [FromQuery] bool      separateFinancing = false)
    {
        var (from, to) = ResolveBusinessDateRange(fromDate, toDate);
        var websiteBranchIds = await ResolveWebsiteBranchIdsAsync();

        bool canViewAll = await User.HasViewAllBranchesAsync(HttpContext);
        if (!canViewAll)
        {
            int? isolatedBranchId = User.GetBranchId();
            if (isolatedBranchId.HasValue) branchId = isolatedBranchId.Value;
        }
        var isWebsiteBranchFilter = branchId.HasValue && websiteBranchIds.Contains(branchId.Value);

        // حسابات النقدية وما في حكمها الحقيقية:
        // 1101 (الخزائن والصناديق)، 1102 (البنوك والشبكات)، 1103 (المحافظ الإلكترونية: فودافون كاش، إنستاباي)
        // مع استبعاد الحسابات غير النقدية مثل فروق الجرد والعجز والزيادة
        var cashAccountsQuery = _db.Accounts.AsNoTracking()
            .Where(a => a.IsLeaf && (a.Code.StartsWith("1101") || a.Code.StartsWith("1102") || a.Code.StartsWith("1103")));

        if (branchId.HasValue)
        {
            cashAccountsQuery = cashAccountsQuery.Where(a => a.BranchId == branchId.Value || a.BranchId == null);
        }

        var cashAccounts = await cashAccountsQuery.ToListAsync();
        cashAccounts = cashAccounts.Where(a =>
            a.Code != "110104" && // استبعاد العجز والزيادة (ليس نقدية)
            a.Code != "110106" && // استبعاد فرق جرد المخزون (ليس نقدية)
            !a.NameAr.Contains("عجز") &&
            !a.NameAr.Contains("جرد")
        ).ToList();

        var cashIds = cashAccounts.Select(a => a.Id).ToHashSet();

        // استعلام قيود الفترة المرتبطة بالنقدية
        var cashLinesQuery = _db.JournalLines.AsNoTracking()
            .Where(l => l.JournalEntry.Status == JournalEntryStatus.Posted
                     && l.JournalEntry.ReversalOfId == null
                     && l.JournalEntry.EntryDate >= from
                     && l.JournalEntry.EntryDate <= to
                     && cashIds.Contains(l.AccountId));

        if (branchId.HasValue)
        {
            if (isWebsiteBranchFilter)
                cashLinesQuery = cashLinesQuery.Where(l => (l.BranchId.HasValue && websiteBranchIds.Contains(l.BranchId.Value)) || l.CostCenter == OrderSource.Website || l.JournalEntry.CostCenter == OrderSource.Website);
            else
                cashLinesQuery = cashLinesQuery.Where(l => l.BranchId == branchId.Value);
        }

        if (source.HasValue)
            cashLinesQuery = cashLinesQuery.Where(l => l.CostCenter == source.Value);

        var cashEntryIdsQ = cashLinesQuery.Select(l => l.JournalEntryId).Distinct();

        // جلب القيود المحاسبية المعنية بكامل أطرافها (flat projection -> group in C# instead of nested GroupBy collection projection)
        var rawPeriodLines = await _db.JournalLines.AsNoTracking()
            .Where(l => cashEntryIdsQ.Contains(l.JournalEntryId))
            .Select(l => new
            {
                l.JournalEntryId,
                EntryDate = l.JournalEntry.EntryDate,
                EntryNumber = l.JournalEntry.EntryNumber,
                EntryType = l.JournalEntry.Type,
                EntryDescription = l.JournalEntry.Description,
                l.AccountId,
                l.Account.Code,
                l.Account.NameAr,
                l.Account.Type,
                l.Debit,
                l.Credit,
                l.Description,
                l.BranchId,
                l.CostCenter
            })
            .ToListAsync();

        var entriesInPeriod = rawPeriodLines
            .GroupBy(l => l.JournalEntryId)
            .Select(g =>
            {
                var first = g.First();
                return new
                {
                    EntryId = g.Key,
                    first.EntryDate,
                    first.EntryNumber,
                    first.EntryType,
                    Description = first.EntryDescription,
                    Lines = g.Select(l => new
                    {
                        l.AccountId,
                        l.Code,
                        l.NameAr,
                        l.Type,
                        l.Debit,
                        l.Credit,
                        l.Description,
                        l.BranchId,
                        l.CostCenter
                    }).ToList()
                };
            })
            .ToList();

        decimal operating = 0, investing = 0, financing = 0;
        var opItems = new List<CashFlowItem>();
        var invItems = new List<CashFlowItem>();
        var finItems = new List<CashFlowItem>();

        foreach (var entry in entriesInPeriod)
        {
            var cashLinesInEntry = entry.Lines.Where(l => cashIds.Contains(l.AccountId)).ToList();
            if (branchId.HasValue)
            {
                cashLinesInEntry = isWebsiteBranchFilter
                    ? cashLinesInEntry.Where(l => (l.BranchId.HasValue && websiteBranchIds.Contains(l.BranchId.Value)) || l.CostCenter == OrderSource.Website).ToList()
                    : cashLinesInEntry.Where(l => l.BranchId == branchId.Value).ToList();
            }
            if (source.HasValue) cashLinesInEntry = cashLinesInEntry.Where(l => l.CostCenter == source.Value).ToList();

            var netCash = cashLinesInEntry.Sum(l => l.Debit - l.Credit);

            // التحويلات الداخلية بين الحسابات النقدية يكون صافيها صفراً وبالتالي لا تؤثر على التدفق النقدي
            if (Math.Abs(netCash) < 0.001m) continue;

            // 1. فواتير المبيعات: التدفق النقدي هو المقبوضات النقدية الفعلية من المبيعات (بدون تحميل تكلفة البضاعة أو المخزون غير النقدي)
            if (entry.EntryType == JournalEntryType.SalesInvoice || (int)entry.EntryType == 2)
            {
                var item = new CashFlowItem(
                    entry.EntryDate,
                    entry.EntryNumber,
                    entry.Description ?? "مبيعات نقدية",
                    "مبيعات نقدية",
                    netCash
                );
                operating += netCash;
                opItems.Add(item);
                continue;
            }

            // 2. مردودات المبيعات: التدفق النقدي هو المبالغ المردودة نقداً للعملاء (بدون تحميل حركة المخزون غير النقدية)
            if (entry.EntryType == JournalEntryType.SalesReturn || (int)entry.EntryType == 3)
            {
                var item = new CashFlowItem(
                    entry.EntryDate,
                    entry.EntryNumber,
                    entry.Description ?? "مردودات مبيعات نقدية",
                    "مردودات مبيعات نقدية",
                    netCash
                );
                operating += netCash;
                opItems.Add(item);
                continue;
            }

            // 3. باقي القيود (سندات الصرف والقبض والقيود اليومية ومشتريات الأصول):
            // نأخذ الأطراف المقابلة غير النقدية مع استبعاد حركات المخزون وتكلفة البضاعة التي قد تظهر عرضاً
            var validCounterparts = entry.Lines
                .Where(l => !cashIds.Contains(l.AccountId) 
                         && !l.Code.StartsWith("1106") 
                         && !l.Code.StartsWith("51101")
                         && !l.Code.StartsWith("410101"))
                .ToList();

            if (!validCounterparts.Any())
            {
                var item = new CashFlowItem(
                    entry.EntryDate,
                    entry.EntryNumber,
                    entry.Description ?? "حركات نقدية متنوعة",
                    entry.Description ?? "حركات نقدية تشغيلية متنوعة",
                    netCash
                );
                operating += netCash;
                opItems.Add(item);
                continue;
            }

            var netSign = Math.Sign(netCash);
            var sameSignCounterparts = validCounterparts.Where(l => Math.Sign(l.Credit - l.Debit) == netSign).ToList();
            var allocationList = sameSignCounterparts.Any() ? sameSignCounterparts : validCounterparts;
            var totalRawFlow = allocationList.Sum(l => l.Credit - l.Debit);

            foreach (var nc in allocationList)
            {
                var rawFlow = nc.Credit - nc.Debit;
                if (Math.Abs(rawFlow) < 0.001m) continue;

                // توزيع netCash بنسبة الأطراف الموافقة لاتجاه التدفق لضمان عدم انقلاب الإشارة عند تعدد الأطراف
                var flowAmount = Math.Abs(totalRawFlow) > 0.001m
                    ? netCash * (rawFlow / totalRawFlow)
                    : 0m;

                var item = new CashFlowItem(
                    entry.EntryDate,
                    entry.EntryNumber,
                    nc.Description ?? entry.Description ?? "",
                    nc.NameAr,
                    flowAmount
                );

                if (nc.Code.StartsWith("12")) // تدفقات استثمارية: أصول ثابتة (التغير في الأصول)
                {
                    investing += flowAmount;
                    invItems.Add(item);
                }
                else if (separateFinancing && (nc.Type == AccountType.Equity || nc.Code.StartsWith("22") || nc.Code.StartsWith("3105") || nc.Code.StartsWith("3205") || nc.NameAr.Contains("جاري") || nc.NameAr.Contains("شريك")))
                {
                    // تدفقات تمويلية: جاري الشركاء، مساهمين، قروض وسلف، جمعيات، حقوق الملكية (في حال تفعيل العرض المنفصل)
                    financing += flowAmount;
                    finItems.Add(item);
                }
                else
                {
                    // أنشطة تشغيلية: تشمل كافة العمليات، الموردين، المصاريف، المبيعات، ومسحوبات وإيداعات الشركاء والجمعيات
                    operating += flowAmount;
                    opItems.Add(item);
                }
            }
        }

        // الرصيد الافتتاحي والنهائي للنقدية — 1 consolidated GroupBy query instead of 2 * N sequential SumAsync queries!
        var cashBalancesQuery = _db.JournalLines.AsNoTracking()
            .Where(l => cashIds.Contains(l.AccountId)
                     && l.JournalEntry.Status == JournalEntryStatus.Posted
                     && l.JournalEntry.ReversalOfId == null
                     && l.JournalEntry.EntryDate <= to);
        if (branchId.HasValue)
        {
            if (isWebsiteBranchFilter)
                cashBalancesQuery = cashBalancesQuery.Where(l => (l.BranchId.HasValue && websiteBranchIds.Contains(l.BranchId.Value)) || l.CostCenter == OrderSource.Website || l.JournalEntry.CostCenter == OrderSource.Website);
            else
                cashBalancesQuery = cashBalancesQuery.Where(l => l.BranchId == branchId.Value);
        }

        var cashBalancesByAccount = await cashBalancesQuery
            .GroupBy(l => l.AccountId)
            .Select(g => new
            {
                AccountId = g.Key,
                OpenNet = g.Sum(l => l.JournalEntry.EntryDate < from ? (l.Debit - l.Credit) : 0m),
                ClosingNet = g.Sum(l => l.Debit - l.Credit)
            })
            .ToDictionaryAsync(x => x.AccountId, x => (x.OpenNet, x.ClosingNet));

        var openCash = 0m;
        var actualClosingBalance = 0m;
        var cashBreakdown = new List<object>();

        foreach (var ca in cashAccounts)
        {
            var mv = cashBalancesByAccount.GetValueOrDefault(ca.Id);
            decimal openingContrib = (!branchId.HasValue || ca.BranchId == branchId.Value) ? ca.OpeningBalance : 0m;

            openCash += openingContrib + mv.OpenNet;

            decimal accBal = openingContrib + mv.ClosingNet;
            actualClosingBalance += accBal;

            if (accBal != 0 || ca.Code == "110101" || ca.Code == "110103" || ca.Code == "110201" || ca.Code.StartsWith("1103"))
            {
                string cat = ca.Code.StartsWith("1102") ? "bank" : (ca.Code.StartsWith("1103") ? "wallet" : "safe");
                cashBreakdown.Add(new {
                    id = ca.Id,
                    code = ca.Code,
                    name = ca.NameAr,
                    balance = accBal,
                    category = cat
                });
            }
        }

        var netCashFlow = operating + investing + financing;

        if (excel)
        {
            return ExcelCashFlow(opItems, invItems, finItems, openCash, from, to);
        }

        return Ok(new {
            from, to, source,
            openingCashBalance = openCash,
            operatingActivities = new { items = opItems, total = operating },
            investingActivities = new { items = invItems, total = investing },
            financingActivities = new { items = finItems, total = financing },
            netCashFlow,
            closingCashBalance = actualClosingBalance,
            cashBreakdown
        });
    }

   
    // EXCEL EXPORTS
  
    private IActionResult ExcelTrialBalance(List<TrialBalanceRow> rows, DateTime from, DateTime to)
    {
        using var wb = new XLWorkbook();
        var ws = wb.Worksheets.Add("ميزان المراجعة");
        ws.RightToLeft = true;

        ws.Cell(1, 1).Value = $"ميزان المراجعة — من {from:yyyy-MM-dd} إلى {to:yyyy-MM-dd}";
        ws.Cell(1, 1).Style.Font.Bold = true; ws.Cell(1, 1).Style.Font.FontSize = 13;
        ws.Range(1, 1, 1, 9).Merge();

        string[] hdrs = { "الكود","اسم الحساب","مدين افتتاحي","دائن افتتاحي","مدين الفترة","دائن الفترة","مدين الختامي","دائن الختامي" };
        for (int c = 0; c < hdrs.Length; c++)
        {
            var cell = ws.Cell(2, c + 1);
            cell.Value = hdrs[c];
            cell.Style.Font.Bold = true;
            cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#0f3460");
            cell.Style.Font.FontColor = XLColor.White;
            cell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
        }

        int r = 3;
        foreach (var row in rows)
        {
            ws.Cell(r, 1).Value = row.Code;
            ws.Cell(r, 2).Value = row.NameAr;
            ws.Cell(r, 3).Value = row.OpenDebit;
            ws.Cell(r, 4).Value = row.OpenCredit;
            ws.Cell(r, 5).Value = row.PeriodDebit;
            ws.Cell(r, 6).Value = row.PeriodCredit;
            ws.Cell(r, 7).Value = row.ClosingDebit;
            ws.Cell(r, 8).Value = row.ClosingCredit;
            for (int c = 3; c <= 8; c++) ws.Cell(r, c).Style.NumberFormat.Format = "#,##0.00";
            if (row.Level == 1) ws.Row(r).Style.Font.Bold = true;
            r++;
        }

        // Totals
        ws.Cell(r, 2).Value = "الإجمالي";
        ws.Cell(r, 2).Style.Font.Bold = true;
        
        var leafRows = rows.Where(x => x.Level == 1).ToList();
        ws.Cell(r, 3).Value = leafRows.Sum(x => x.OpenDebit);
        ws.Cell(r, 4).Value = leafRows.Sum(x => x.OpenCredit);
        ws.Cell(r, 5).Value = leafRows.Sum(x => x.PeriodDebit);
        ws.Cell(r, 6).Value = leafRows.Sum(x => x.PeriodCredit);
        ws.Cell(r, 7).Value = leafRows.Sum(x => x.ClosingDebit);
        ws.Cell(r, 8).Value = leafRows.Sum(x => x.ClosingCredit);

        for (int c = 3; c <= 8; c++)
        {
            ws.Cell(r, c).Style.Font.Bold = true;
            ws.Cell(r, c).Style.NumberFormat.Format = "#,##0.00";
            ws.Cell(r, c).Style.Fill.BackgroundColor = XLColor.FromHtml("#e8f5e9");
        }

        ws.Columns().AdjustToContents();
        return ExcelResult(wb, $"trial_balance_{from:yyyyMMdd}_{to:yyyyMMdd}.xlsx");
    }

    private IActionResult ExcelIncomeStatement(
        List<IncomeRow> revenues, List<IncomeRow> expenses,
        decimal totalRev, decimal totalExp, decimal netProfit,
        DateTime from, DateTime to)
    {
        using var wb = new XLWorkbook();
        var ws = wb.Worksheets.Add("Ù‚Ø§Ø¦Ù…Ø© Ø§Ù„Ø¯Ø®Ù„");
        ws.RightToLeft = true;

        ws.Cell(1, 1).Value = $"Ù‚Ø§Ø¦Ù…Ø© Ø§Ù„Ø¯Ø®Ù„ â€” Ù…Ù† {from:yyyy-MM-dd} Ø¥Ù„Ù‰ {to:yyyy-MM-dd}";
        ws.Cell(1, 1).Style.Font.Bold = true; ws.Cell(1, 1).Style.Font.FontSize = 13;
        ws.Range(1, 1, 1, 3).Merge();

        void WriteSection(string title, IEnumerable<IncomeRow> items, decimal total, int startRow, XLColor color)
        {
            ws.Cell(startRow, 1).Value = title;
            ws.Cell(startRow, 1).Style.Font.Bold = true;
            ws.Cell(startRow, 1).Style.Fill.BackgroundColor = color;
            int r = startRow + 1;
            foreach (var item in items)
            {
                ws.Cell(r, 1).Value = item.Code;
                ws.Cell(r, 2).Value = item.NameAr;
                ws.Cell(r, 3).Value = item.Amount;
                ws.Cell(r, 3).Style.NumberFormat.Format = "#,##0.00";
                r++;
            }
            ws.Cell(r, 2).Value = "Total Revenues";
            ws.Cell(r, 2).Style.Font.Bold = true;
            ws.Cell(r, 3).Value = total;
            ws.Cell(r, 3).Style.Font.Bold = true;
            ws.Cell(r, 3).Style.NumberFormat.Format = "#,##0.00";
        }

        WriteSection("Revenues" , revenues, totalRev, 2, XLColor.FromHtml("#e8f5e9"));
        int expStart = revenues.Count + 4;
        WriteSection("Expenses", expenses, totalExp, expStart, XLColor.FromHtml("#fce4ec"));

        int netRow = expStart + expenses.Count + 3;
        ws.Cell(netRow, 2).Value = netProfit >= 0 ? "Profit" : "Loss";
        ws.Cell(netRow, 2).Style.Font.Bold = true; ws.Cell(netRow, 2).Style.Font.FontSize = 12;
        ws.Cell(netRow, 3).Value = Math.Abs(netProfit);
        ws.Cell(netRow, 3).Style.Font.Bold = true;
        ws.Cell(netRow, 3).Style.NumberFormat.Format = "#,##0.00";
        ws.Cell(netRow, 3).Style.Font.FontColor = netProfit >= 0 ? XLColor.Green : XLColor.Red;

        ws.Columns().AdjustToContents();
        return ExcelResult(wb, $"income_statement_{from:yyyyMMdd}_{to:yyyyMMdd}.xlsx");
    }

    private IActionResult ExcelBalanceSheet(
        List<BalanceSheetRow> assets, List<BalanceSheetRow> liabilities, List<BalanceSheetRow> equity,
        decimal netProfit, decimal totalAssets, decimal totalLiabilities, decimal totalEquity, DateTime to)
    {
        using var wb = new XLWorkbook();
        var ws = wb.Worksheets.Add("Balance Sheet");
        ws.RightToLeft = true;

        ws.Cell(1, 1).Value = $"Balance Sheet - {to:yyyy-MM-dd}";
        ws.Cell(1, 1).Style.Font.Bold = true; ws.Cell(1, 1).Style.Font.FontSize = 13;
        ws.Range(1, 1, 1, 4).Merge();

        int r = 2;
        void Section(string title, IEnumerable<BalanceSheetRow> items, decimal total, XLColor bg)
        {
            ws.Cell(r, 1).Value = title; ws.Cell(r, 1).Style.Font.Bold = true;
            ws.Cell(r, 1).Style.Fill.BackgroundColor = bg;
            ws.Range(r, 1, r, 3).Merge(); r++;
            foreach (var item in items)
            {
                ws.Cell(r, 1).Value = item.Code;
                ws.Cell(r, 2).Value = new string(' ', (item.Level - 1) * 3) + item.NameAr;
                ws.Cell(r, 3).Value = item.Amount;
                ws.Cell(r, 3).Style.NumberFormat.Format = "#,##0.00";
                r++;
            }
            ws.Cell(r, 2).Value = $"Total {title}"; ws.Cell(r, 2).Style.Font.Bold = true;
            ws.Cell(r, 3).Value = total; ws.Cell(r, 3).Style.Font.Bold = true;
            ws.Cell(r, 3).Style.NumberFormat.Format = "#,##0.00";
            r += 2;
        }

        Section("Assets",       assets,      totalAssets,      XLColor.FromHtml("#e3f2fd"));
        Section("Liabilities",   liabilities, totalLiabilities, XLColor.FromHtml("#fce4ec"));
        Section("Equity", equity,      totalEquity,      XLColor.FromHtml("#f3e5f5"));

        ws.Cell(r, 2).Value = "Profit / Loss"; ws.Cell(r, 3).Value = netProfit;
        ws.Cell(r, 3).Style.NumberFormat.Format = "General"; r++;
        ws.Cell(r, 2).Value = "Total Liabilities and Equity"; ws.Cell(r, 2).Style.Font.Bold = true;
        ws.Cell(r, 3).Value = totalLiabilities + totalEquity; ws.Cell(r, 3).Style.Font.Bold = true;
        ws.Cell(r, 3).Style.NumberFormat.Format = "General";

        ws.Columns().AdjustToContents();
        return ExcelResult(wb, $"balance_sheet_{to:yyyyMMdd}.xlsx");
    }

    private IActionResult ExcelLedger(List<LedgerRow> rows, Dictionary<int, decimal> openMap, DateTime from, DateTime to)
    {
        using var wb = new XLWorkbook();
        var ws = wb.Worksheets.Add("ledger");
        ws.RightToLeft = true;

        string[] hdrs = { "Code","Account Name","Date","Entry","Name","Notes","Debit","Credit","Balance" };
        for (int c = 0; c < hdrs.Length; c++)
        {
            var cell = ws.Cell(1, c+1); cell.Value = hdrs[c];
            cell.Style.Font.Bold = true;
            cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#1a237e");
            cell.Style.Font.FontColor = XLColor.White;
        }
        int r = 2;
        foreach (var row in rows)
        {
            ws.Cell(r,1).Value = row.AccountCode;
            ws.Cell(r,2).Value = row.AccountName;
            ws.Cell(r,3).Value = row.Date.ToString("yyyy-MM-dd");
            ws.Cell(r,4).Value = row.EntryNumber;
            ws.Cell(r,5).Value = row.PartnerName ?? "-";
            ws.Cell(r,6).Value = row.Description;
            ws.Cell(r,7).Value = row.Debit;
            ws.Cell(r,8).Value = row.Credit;
            ws.Cell(r,9).Value = row.RunningBalance;
            ws.Cell(r,7).Style.NumberFormat.Format = "General";
            ws.Cell(r,8).Style.NumberFormat.Format = "General";
            ws.Cell(r,9).Style.NumberFormat.Format = "General";
            r++;
        }
        if (r > 2) ws.Range(1, 1, r - 1, hdrs.Length).SetAutoFilter();
        ws.Columns().AdjustToContents();
        return ExcelResult(wb, $"ledger_{from:yyyyMMdd}_{to:yyyyMMdd}.xlsx");
    }

    private IActionResult ExcelAccountStatement(Account acct, List<LedgerRow> rows, decimal openBal, DateTime from, DateTime to)
    {
        using var wb = new XLWorkbook();
        var ws = wb.Worksheets.Add("account-statement");
        ws.RightToLeft = true;

        ws.Cell(1,1).Value = $"Account Statement: {acct.Code} - {acct.NameAr}";
        ws.Cell(1,1).Style.Font.Bold = true; ws.Cell(1,1).Style.Font.FontSize = 13;
        ws.Range(1,1,1,5).Merge();
        ws.Cell(2,1).Value = $"From {from:yyyy-MM-dd} To {to:yyyy-MM-dd}";
        ws.Cell(2,1).Style.Font.FontColor = XLColor.Gray;

        bool isClosuresAccount = acct.NameAr.Contains("تقفيلات") || (acct.NameEn != null && acct.NameEn.ToLower().Contains("closure"));
        string nameHeader = isClosuresAccount ? "Branch" : "Name";
        string[] hdrs = { "Posting Date", "Creation Date", "Entry", nameHeader, "Notes", "Debit", "Credit", "Balance" };
        for (int c = 0; c < hdrs.Length; c++) { ws.Cell(3, c + 1).Value = hdrs[c]; ws.Cell(3, c + 1).Style.Font.Bold = true; }

        ws.Cell(4, 5).Value = "Opening Balance"; ws.Cell(4, 8).Value = openBal;
        ws.Cell(4, 8).Style.NumberFormat.Format = "General";

        int r = 5;
        foreach (var row in rows)
        {
            ws.Cell(r, 1).Value = row.Date.ToString("yyyy-MM-dd HH:mm");
            ws.Cell(r, 2).Value = row.CreatedAt?.ToString("yyyy-MM-dd HH:mm") ?? "-";
            ws.Cell(r, 3).Value = row.EntryNumber;
            ws.Cell(r, 4).Value = row.PartnerName ?? "-";
            ws.Cell(r, 5).Value = row.Description;
            ws.Cell(r, 6).Value = row.Debit;
            ws.Cell(r, 7).Value = row.Credit;
            ws.Cell(r, 8).Value = row.RunningBalance;
            ws.Cell(r, 6).Style.NumberFormat.Format = "General";
            ws.Cell(r, 7).Style.NumberFormat.Format = "General";
            ws.Cell(r, 8).Style.NumberFormat.Format = "General";
            r++;
        }
        ws.Cell(r, 5).Value = "Total"; ws.Cell(r, 5).Style.Font.Bold = true;
        ws.Cell(r, 6).Value = rows.Sum(x => x.Debit); ws.Cell(r, 6).Style.Font.Bold = true;
        ws.Cell(r, 7).Value = rows.Sum(x => x.Credit); ws.Cell(r, 7).Style.Font.Bold = true;
        ws.Cell(r, 6).Style.NumberFormat.Format = "#,##0.00";
        ws.Cell(r, 7).Style.NumberFormat.Format = "#,##0.00";
        if (r > 4) ws.Range(3, 1, r - 1, hdrs.Length).SetAutoFilter();

        ws.Columns().AdjustToContents();
        return ExcelResult(wb, $"account_statement_{acct.Code}_{from:yyyyMMdd}.xlsx");
    }

    private IActionResult ExcelCashFlow(List<CashFlowItem> op, List<CashFlowItem> inv, List<CashFlowItem> fin, decimal openBal, DateTime from, DateTime to)
    {
        using var wb = new XLWorkbook();
        var ws = wb.Worksheets.Add("cash-flow");
        ws.RightToLeft = true;

        ws.Cell(1,1).Value = $"Cash Flow - {from:yyyy-MM-dd} to {to:yyyy-MM-dd}";
        ws.Cell(1,1).Style.Font.Bold = true; ws.Cell(1,1).Style.Font.FontSize = 13;

        int r = 3;
        ws.Cell(r, 1).Value = "Opening Balance"; 
        ws.Cell(r, 3).Value = openBal; ws.Cell(r, 3).Style.NumberFormat.Format = "General";
        r += 2;

        void AddSection(string title, List<CashFlowItem> items, XLColor color)
        {
            ws.Cell(r, 1).Value = title; ws.Cell(r, 1).Style.Font.Bold = true;
            ws.Cell(r, 1).Style.Fill.BackgroundColor = color;
            ws.Range(r, 1, r, 3).Merge(); r++;
            foreach (var item in items)
            {
                ws.Cell(r, 1).Value = item.Date.ToString("yyyy-MM-dd");
                ws.Cell(r, 2).Value = item.Account;
                ws.Cell(r, 3).Value = item.Amount;
                ws.Cell(r, 3).Style.NumberFormat.Format = "General";
                r++;
            }
            ws.Cell(r, 2).Value = $" {title}"; ws.Cell(r, 2).Style.Font.Bold = true;
            ws.Cell(r, 3).Value = items.Sum(x => x.Amount); ws.Cell(r, 3).Style.Font.Bold = true;
            ws.Cell(r, 3).Style.NumberFormat.Format = "General";
            r += 2;
        }

        AddSection("التغير في الأنشطة التشغيلية", op,  XLColor.FromHtml("#e8f5e9"));
        AddSection("التغير في الأصول (الأنشطة الاستثمارية)", inv, XLColor.FromHtml("#fff3e0"));
        if (fin.Any())
        {
            AddSection("الأنشطة التمويلية", fin, XLColor.FromHtml("#e1f5fe"));
        }

        ws.Cell(r, 2).Value = "صافي التغير في النقدية (صافي التدفق)"; ws.Cell(r, 2).Style.Font.Bold = true;
        ws.Cell(r, 3).Value = op.Sum(x => x.Amount) + inv.Sum(x => x.Amount) + fin.Sum(x => x.Amount);
        ws.Cell(r, 3).Style.Font.Bold = true; ws.Cell(r, 3).Style.NumberFormat.Format = "#,##0.00";
        r++;
        ws.Cell(r, 2).Value = "إجمالي السيولة النقدية المتاحة نهاية الفترة"; ws.Cell(r, 2).Style.Font.Bold = true;
        ws.Cell(r, 3).Value = openBal + op.Sum(x => x.Amount) + inv.Sum(x => x.Amount) + fin.Sum(x => x.Amount);
        ws.Cell(r, 3).Style.Font.Bold = true; ws.Cell(r, 3).Style.NumberFormat.Format = "#,##0.00";

        ws.Columns().AdjustToContents();
        return ExcelResult(wb, $"cash_flow_{from:yyyyMMdd}.xlsx");
    }

    private IActionResult ExcelEmployeeStatement(Employee emp, List<EmployeeStatementRowDto> rows, decimal openBal, DateTime from, DateTime to)
    {
        using var wb = new XLWorkbook();
        var ws = wb.Worksheets.Add("employee-statement");
        ws.RightToLeft = true;

        ws.Cell(1,1).Value = $"Statement: {emp.EmployeeNumber} - {emp.Name}";
        ws.Cell(1,1).Style.Font.Bold = true; ws.Cell(1,1).Style.Font.FontSize = 13;
        ws.Range(1,1,1,6).Merge();
        ws.Cell(2,1).Value = $"From {from:yyyy-MM-dd} To {to:yyyy-MM-dd}";
        ws.Cell(2,1).Style.Font.FontColor = XLColor.Gray;

        string[] hdrs = { "Date","Creation Date","Entry","Type","Description","Debit","Credit","Balance" };
        for (int c = 0; c < hdrs.Length; c++) { ws.Cell(3,c+1).Value = hdrs[c]; ws.Cell(3,c+1).Style.Font.Bold = true; }

        ws.Cell(4,5).Value = "Opening Balance"; ws.Cell(4,8).Value = openBal;
        ws.Cell(4,8).Style.NumberFormat.Format = "General";

        int r = 5;
        foreach (var row in rows)
        {
            ws.Cell(r,1).Value = row.Date.ToString("yyyy-MM-dd");
            ws.Cell(r,2).Value = row.CreatedAt?.ToString("yyyy-MM-dd HH:mm:ss") ?? "";
            ws.Cell(r,3).Value = row.Reference;
            ws.Cell(r,4).Value = row.Type;
            ws.Cell(r,5).Value = row.Description;
            ws.Cell(r,6).Value = row.Debit;
            ws.Cell(r,7).Value = row.Credit;
            ws.Cell(r,8).Value = row.Balance;
            ws.Cell(r,6).Style.NumberFormat.Format = "General";
            ws.Cell(r,7).Style.NumberFormat.Format = "General";
            ws.Cell(r,8).Style.NumberFormat.Format = "General";
            r++;
        }
        ws.Cell(r,5).Value = "Total"; ws.Cell(r,5).Style.Font.Bold = true;
        ws.Cell(r,6).Value = rows.Sum(x=>x.Debit); ws.Cell(r,6).Style.Font.Bold = true;
        ws.Cell(r,7).Value = rows.Sum(x=>x.Credit); ws.Cell(r,7).Style.Font.Bold = true;
        ws.Cell(r,6).Style.NumberFormat.Format = "General";
        ws.Cell(r,7).Style.NumberFormat.Format = "General";
        ws.Cell(r,8).Style.NumberFormat.Format = "General";
        if (r > 4) ws.Range(3, 1, r - 1, hdrs.Length).SetAutoFilter();

        ws.Columns().AdjustToContents();
        return ExcelResult(wb, $"employee_statement_{emp.EmployeeNumber}_{from:yyyyMMdd}.xlsx");
    }

    private static FileStreamResult ExcelResult(XLWorkbook wb, string filename)
    {
        var stream = new MemoryStream();
        Sportive.API.Utils.ExcelThemeHelper.ApplyElegantTheme(wb);
        wb.SaveAs(stream); stream.Position = 0;
        return new FileStreamResult(stream,
            "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet")
        { FileDownloadName = filename };
    }

    
    // 7.  GET /api/financialreports/employee-statement
    
    [HttpGet("employee-statement")]
    public async Task<IActionResult> EmployeeStatement(
        [FromQuery] int       employeeId,
        [FromQuery] DateTime? fromDate  = null,
        [FromQuery] DateTime? toDate    = null,
        [FromQuery] bool      excel     = false,
        [FromQuery] int?      branchId  = null)
    {
        var (from, to) = ResolveBusinessDateRange(fromDate, toDate);
        bool canViewAll = await User.HasViewAllBranchesAsync(HttpContext);
        int? effectiveBranchId = canViewAll ? branchId : User.GetBranchId();

        var emp = await _db.Employees.AsNoTracking().Include(e => e.Account).FirstOrDefaultAsync(e => e.Id == employeeId);
        if (emp == null) return NotFound(new { message = "Employee not found" });
        var jeLinesQuery = _db.JournalLines
            .AsNoTracking()
            .Include(l => l.JournalEntry)
            .Include(l => l.Account)
            .Where(l => l.EmployeeId == employeeId
                     && l.JournalEntry.Status == JournalEntryStatus.Posted
                     && l.JournalEntry.ReversalOfId == null
                     && l.JournalEntry.EntryDate >= from
                     && l.JournalEntry.EntryDate <= to);
        if (effectiveBranchId.HasValue)
            jeLinesQuery = jeLinesQuery.Where(l => l.BranchId == effectiveBranchId.Value);

        var jeLines = await jeLinesQuery
            .OrderBy(l => l.JournalEntry.EntryDate)
            .ThenBy(l => l.JournalEntry.CreatedAt)
            .ThenBy(l => l.JournalEntryId)
            .ThenBy(l => l.Id)
            .ToListAsync();

        var openBalQuery = _db.JournalLines
            .AsNoTracking()
            .Where(l => l.EmployeeId == employeeId
                     && l.JournalEntry.Status == JournalEntryStatus.Posted
                     && l.JournalEntry.ReversalOfId == null
                     && l.JournalEntry.EntryDate < from);
        if (effectiveBranchId.HasValue)
            openBalQuery = openBalQuery.Where(l => l.BranchId == effectiveBranchId.Value);

        var openBal = await openBalQuery
            .SumAsync(l => (decimal?)(l.Debit - l.Credit)) ?? 0m;

        var advancesList = await _db.EmployeeAdvances
            .AsNoTracking()
            .Where(a => a.EmployeeId == employeeId)
            .ToDictionaryAsync(a => a.AdvanceNumber, a => new { a.Reason, a.Notes });

        var bonusesList = await _db.EmployeeBonuses
            .AsNoTracking()
            .Where(b => b.EmployeeId == employeeId)
            .ToDictionaryAsync(b => b.BonusNumber, b => new { b.Reason, b.Notes });

        var deductionsList = await _db.EmployeeDeductions
            .AsNoTracking()
            .Where(d => d.EmployeeId == employeeId)
            .ToDictionaryAsync(d => d.DeductionNumber, d => new { d.Reason, d.Notes });

        var runBal = openBal;
        var rows   = new List<EmployeeStatementRowDto>();

        foreach (var l in jeLines)
        {
            runBal += l.Debit - l.Credit;

            string detailDesc = "";
            var refNo = l.JournalEntry.Reference ?? "";
            if (refNo.StartsWith("ADV-") && advancesList.TryGetValue(refNo, out var advInfo))
            {
                var parts = new List<string>();
                if (!string.IsNullOrEmpty(advInfo.Reason)) parts.Add(advInfo.Reason);
                if (!string.IsNullOrEmpty(advInfo.Notes)) parts.Add(advInfo.Notes);
                detailDesc = parts.Count > 0 ? $" ({string.Join(" - ", parts)})" : "";
            }
            else if (refNo.StartsWith("BON-") && bonusesList.TryGetValue(refNo, out var bonInfo))
            {
                var parts = new List<string>();
                if (!string.IsNullOrEmpty(bonInfo.Reason)) parts.Add(bonInfo.Reason);
                if (!string.IsNullOrEmpty(bonInfo.Notes)) parts.Add(bonInfo.Notes);
                detailDesc = parts.Count > 0 ? $" ({string.Join(" - ", parts)})" : "";
            }
            else if (refNo.StartsWith("DED-") && deductionsList.TryGetValue(refNo, out var dedInfo))
            {
                var parts = new List<string>();
                if (!string.IsNullOrEmpty(dedInfo.Reason)) parts.Add(dedInfo.Reason);
                if (!string.IsNullOrEmpty(dedInfo.Notes)) parts.Add(dedInfo.Notes);
                detailDesc = parts.Count > 0 ? $" ({string.Join(" - ", parts)})" : "";
            }

            var mainDesc = l.Description ?? l.JournalEntry.Description ?? "";
            if ((mainDesc.StartsWith("سند صرف") || mainDesc.StartsWith("سند قبض") || mainDesc.StartsWith("Payment Voucher") || mainDesc.StartsWith("Receipt Voucher")) 
                && !string.IsNullOrEmpty(l.JournalEntry.Description))
            {
                mainDesc = l.JournalEntry.Description;
            }

            var finalDesc = mainDesc + detailDesc;

            rows.Add(new EmployeeStatementRowDto(
                l.JournalEntry.EntryDate,
                l.JournalEntry.EntryNumber,
                l.JournalEntry.Type.ToString(),
                finalDesc,
                l.Debit,
                l.Credit,
                runBal,
                JournalEntryId: l.JournalEntryId,
                CreatedAt: l.JournalEntry.CreatedAt
            ));
        }


        var advances = await _db.EmployeeAdvances
            .Where(a => a.EmployeeId == employeeId && a.AdvanceDate >= from && a.AdvanceDate <= to)
            .OrderBy(a => a.AdvanceDate)
            .Select(a => new { a.AdvanceDate, a.AdvanceNumber, a.Amount, a.Status, a.Reason })
            .ToListAsync();

        var bonuses = await _db.EmployeeBonuses
            .Where(b => b.EmployeeId == employeeId && b.BonusDate >= from && b.BonusDate <= to)
            .OrderBy(b => b.BonusDate)
            .Select(b => new { b.BonusDate, b.BonusNumber, b.Amount, b.BonusType, b.Reason })
            .ToListAsync();

        var deductions = await _db.EmployeeDeductions
            .Where(d => d.EmployeeId == employeeId && d.DeductionDate >= from && d.DeductionDate <= to)
            .OrderBy(d => d.DeductionDate)
            .Select(d => new { d.DeductionDate, d.DeductionNumber, d.Amount, d.DeductionType, d.Reason })
            .ToListAsync();

        var payrollItems = await _db.PayrollItems
            .Include(i => i.PayrollRun)
            .Where(i => i.EmployeeId == employeeId
                     && i.PayrollRun.Status == PayrollStatus.Posted
                     && i.PayrollRun.PeriodYear * 100 + i.PayrollRun.PeriodMonth
                        >= from.Year * 100 + from.Month
                     && i.PayrollRun.PeriodYear * 100 + i.PayrollRun.PeriodMonth
                        <= to.Year * 100 + to.Month)
            .OrderBy(i => i.PayrollRun.PeriodYear).ThenBy(i => i.PayrollRun.PeriodMonth)
            .Select(i => new {
                i.PayrollRun.PeriodYear, i.PayrollRun.PeriodMonth,
                i.PayrollRun.PayrollNumber,
                i.BasicSalary, i.BonusAmount, i.DeductionAmount,
                i.AdvanceDeducted, NetPayable = i.BasicSalary + i.BonusAmount - i.DeductionAmount - i.AdvanceDeducted
            })
            .ToListAsync();

        if (excel)
        {
            return ExcelEmployeeStatement(emp, rows, openBal, from, to);
        }

        var statementRows = rows.Concat(payrollItems.Select(p => new EmployeeStatementRowDto(
            new DateTime(p.PeriodYear, p.PeriodMonth, 1),
            p.PayrollNumber,
            "Payroll",
            $"Salary - {p.PeriodMonth}/{p.PeriodYear}",
            0,
            p.NetPayable,
            0,
            p.PeriodYear,
            p.PeriodMonth,
            p.PayrollNumber,
            p.NetPayable
        ))).OrderBy(r => r.Date)
          .ThenBy(r => r.JournalEntryId ?? 0)
          .ToList();

        // Calculate running balance across combined journal + payroll rows
        decimal currentBal = openBal;
        for (int idx = 0; idx < statementRows.Count; idx++)
        {
            var row = statementRows[idx];
            currentBal += (row.Debit - row.Credit);
            statementRows[idx] = row with { Balance = currentBal };
        }

        return Ok(new EmployeeStatementDto(
            emp.Id, emp.Name, emp.EmployeeNumber, emp.JobTitle, emp.Account?.NameAr ??  "Employee Advances Account",
            from, to, openBal, statementRows,
            statementRows.Sum(r => r.Debit),
            statementRows.Sum(r => r.Credit),
            currentBal
        ));
    }

 
    // VAT Report  GET /api/financialreports/vat-report
   
  
    [HttpGet("vat-report")]
    public async Task<IActionResult> VatReport(
        [FromQuery] DateTime? fromDate = null,
        [FromQuery] DateTime? toDate   = null,
        [FromQuery] int?      branchId = null)
    {
        var (from, to) = ResolveBusinessDateRange(fromDate, toDate);
        bool canViewAll = await User.HasViewAllBranchesAsync(HttpContext);
        int? isolatedBranchId = canViewAll ? branchId : User.GetBranchId();
        var websiteBranchIds = await ResolveWebsiteBranchIdsAsync();
        bool isWebsiteBranch = isolatedBranchId.HasValue && websiteBranchIds.Contains(isolatedBranchId.Value);

        var configuredVatRate = await _db.StoreInfo
            .AsNoTracking()
            .Select(s => (decimal?)s.VatRatePercent)
            .FirstOrDefaultAsync() ?? 14m;
        if (configuredVatRate <= 0) configuredVatRate = 14m;
        var vatRateDecimal = configuredVatRate / 100m;

        // 1. Fetch system mappings to resolve VAT and Sales Return accounts
        var mappings = await _db.AccountSystemMappings
            .AsNoTracking()
            .ToDictionaryAsync(m => m.Key, m => m.AccountId, StringComparer.OrdinalIgnoreCase);

        mappings.TryGetValue(MappingKeys.VatOutput, out var vatOutputId);
        mappings.TryGetValue(MappingKeys.VatInput, out var vatInputId);
        mappings.TryGetValue(MappingKeys.SalesReturn, out var salesReturnAccountId);

        // ==========================================
        // SALES GRID CALCULATIONS (المبيعات)
        // ==========================================

        // Query aggregated OrderItems totals directly in SQL instead of loading all 12k+ rows
        var salesItemsQ = _db.OrderItems
            .AsNoTracking()
            .Where(oi => oi.Order.CreatedAt >= from && oi.Order.CreatedAt <= to
                      && oi.Order.Status != OrderStatus.Cancelled);

        if (isolatedBranchId.HasValue)
        {
            salesItemsQ = isWebsiteBranch
                ? salesItemsQ.Where(oi => oi.Order.Source == OrderSource.Website || (oi.Order.BranchId.HasValue && websiteBranchIds.Contains(oi.Order.BranchId.Value)))
                : salesItemsQ.Where(oi => oi.Order.BranchId == isolatedBranchId.Value);
        }

        var salesAgg = await salesItemsQ
            .GroupBy(_ => 1)
            .Select(g => new
            {
                Vat14Net  = g.Sum(oi => oi.HasTax && oi.VatRateApplied > 0 ? (oi.TotalPrice - oi.ItemVatAmount) : 0m),
                Vat14Tax  = g.Sum(oi => oi.HasTax && oi.VatRateApplied > 0 ? oi.ItemVatAmount : 0m),
                ZeroNet   = g.Sum(oi => oi.HasTax && (oi.VatRateApplied == 0 || oi.ItemVatAmount == 0) ? oi.TotalPrice : 0m),
                ExemptNet = g.Sum(oi => !oi.HasTax ? oi.TotalPrice : 0m)
            })
            .FirstOrDefaultAsync();

        decimal salesVat14Net = salesAgg?.Vat14Net ?? 0m;
        decimal salesVat14Tax = salesAgg?.Vat14Tax ?? 0m;
        decimal salesZeroNet = salesAgg?.ZeroNet ?? 0m;
        decimal salesExemptNet = salesAgg?.ExemptNet ?? 0m;

        // Fetch Sales Returns Adjustments (Net) from SalesReturn account lines in the period
        decimal returnedSalesVat14Net = 0;
        decimal returnedSalesZeroNet = 0;
        decimal returnedSalesExemptNet = 0;

        if (salesReturnAccountId.HasValue)
        {
            var salesReturnLinesQ = _db.JournalLines
                .AsNoTracking()
                .Where(l => l.AccountId == salesReturnAccountId.Value
                         && l.JournalEntry.Status == JournalEntryStatus.Posted
                         && l.JournalEntry.ReversalOfId == null
                         && l.JournalEntry.EntryDate >= from
                         && l.JournalEntry.EntryDate <= to);
            if (isolatedBranchId.HasValue)
            {
                salesReturnLinesQ = isWebsiteBranch
                    ? salesReturnLinesQ.Where(l => (l.BranchId.HasValue && websiteBranchIds.Contains(l.BranchId.Value)) || l.CostCenter == OrderSource.Website || l.JournalEntry.CostCenter == OrderSource.Website)
                    : salesReturnLinesQ.Where(l => l.BranchId == isolatedBranchId.Value);
            }

            var salesReturnLines = await salesReturnLinesQ
                .Select(l => new
                {
                    l.Debit,
                    l.Credit,
                    OrderId = l.JournalEntry.OrderId
                })
                .ToListAsync();

            // Extract OrderIds for return entries to determine correct tax brackets dynamically
            var orderIds = salesReturnLines
                .Where(l => l.OrderId.HasValue)
                .Select(l => l.OrderId!.Value)
                .Distinct()
                .ToList();

            var orderItemsGrouped = orderIds.Count == 0
                ? new Dictionary<int, (bool AllNoTax, bool AllZero)>()
                : (await _db.OrderItems
                    .AsNoTracking()
                    .Where(oi => orderIds.Contains(oi.OrderId))
                    .GroupBy(oi => oi.OrderId)
                    .Select(g => new
                    {
                        OrderId = g.Key,
                        AllNoTax = g.All(oi => !oi.HasTax),
                        AllZero  = g.All(oi => oi.HasTax && (oi.VatRateApplied == 0 || oi.ItemVatAmount == 0))
                    })
                    .ToListAsync())
                    .ToDictionary(x => x.OrderId, x => (x.AllNoTax, x.AllZero));

            foreach (var l in salesReturnLines)
            {
                var netAmount = l.Debit - l.Credit;
                if (l.OrderId.HasValue && orderItemsGrouped.TryGetValue(l.OrderId.Value, out var taxInfo))
                {
                    if (taxInfo.AllNoTax)
                    {
                        returnedSalesExemptNet += netAmount;
                    }
                    else if (taxInfo.AllZero)
                    {
                        returnedSalesZeroNet += netAmount;
                    }
                    else
                    {
                        if (salesVat14Net == 0)
                            returnedSalesZeroNet += netAmount;
                        else
                            returnedSalesVat14Net += netAmount;
                    }
                }
                else
                {
                    if (salesVat14Net == 0)
                        returnedSalesZeroNet += netAmount;
                    else
                        returnedSalesVat14Net += netAmount;
                }
            }
        }

        // Fetch Sales Returns VAT (to subtract from Tax Accrued)
        decimal returnedSalesVat14Tax = 0;
        if (vatOutputId.HasValue)
        {
            var vatOutQ = _db.JournalLines
                .AsNoTracking()
                .Where(l => l.AccountId == vatOutputId.Value
                         && l.JournalEntry.Status == JournalEntryStatus.Posted
                         && l.JournalEntry.ReversalOfId == null
                         && l.JournalEntry.EntryDate >= from
                         && l.JournalEntry.EntryDate <= to
                         && l.JournalEntry.Type == JournalEntryType.SalesReturn);
            if (isolatedBranchId.HasValue)
            {
                vatOutQ = isWebsiteBranch
                    ? vatOutQ.Where(l => (l.BranchId.HasValue && websiteBranchIds.Contains(l.BranchId.Value)) || l.CostCenter == OrderSource.Website || l.JournalEntry.CostCenter == OrderSource.Website)
                    : vatOutQ.Where(l => l.BranchId == isolatedBranchId.Value);
            }
            returnedSalesVat14Tax = await vatOutQ
                .SumAsync(l => (decimal?)(l.Debit - l.Credit)) ?? 0m;
        }

        // Fetch Manual Journal Entries for Sales VAT (Disabled per request - only allowed in Purchases)
        decimal manualSalesNet = 0;
        decimal manualSalesTax = 0;

        // Build Sales Rows
        var salesVat14Row = new VatRowDto(Math.Round(salesVat14Net, 2), Math.Round(-returnedSalesVat14Net, 2), Math.Round(salesVat14Tax - returnedSalesVat14Tax, 2));
        var salesZeroRow = new VatRowDto(Math.Round(salesZeroNet, 2), Math.Round(-returnedSalesZeroNet, 2), 0.00m);
        var salesExemptRow = new VatRowDto(Math.Round(salesExemptNet, 2), Math.Round(-returnedSalesExemptNet, 2), 0.00m);
        var salesManualRow = new VatRowDto(Math.Round(manualSalesNet, 2), 0.00m, Math.Round(manualSalesTax, 2));
        
        var salesTotalRow = new VatRowDto(
            Math.Round(salesVat14Row.Net + salesZeroRow.Net + salesExemptRow.Net + salesManualRow.Net, 2),
            Math.Round(salesVat14Row.Adjustment + salesZeroRow.Adjustment + salesExemptRow.Adjustment + salesManualRow.Adjustment, 2),
            Math.Round(salesVat14Row.Tax + salesZeroRow.Tax + salesExemptRow.Tax + salesManualRow.Tax, 2)
        );

        var salesGrid = new VatGridDto(salesVat14Row, salesZeroRow, salesExemptRow, salesManualRow, salesTotalRow);

        // ==========================================
        // PURCHASES GRID CALCULATIONS (المشتريات)
        // ==========================================

        // Query aggregated PurchaseInvoiceItems totals directly in SQL
        var purchaseItemsQ = _db.PurchaseInvoiceItems
            .AsNoTracking()
            .Where(pi => pi.Invoice.InvoiceDate >= from && pi.Invoice.InvoiceDate <= to
                      && pi.Invoice.Status != PurchaseInvoiceStatus.Cancelled);
        if (isolatedBranchId.HasValue)
        {
            purchaseItemsQ = purchaseItemsQ.Where(pi => pi.Invoice.BranchId == isolatedBranchId.Value);
        }

        var purchaseAgg = await purchaseItemsQ
            .GroupBy(_ => 1)
            .Select(g => new
            {
                Vat14Net = g.Sum(pi => pi.TaxRate > 0
                    ? (pi.IsTaxInclusive ? (pi.TotalCost / (1m + (pi.TaxRate / 100m))) : pi.TotalCost)
                    : 0m),
                Vat14Tax = g.Sum(pi => pi.TaxRate > 0
                    ? (pi.IsTaxInclusive ? (pi.TotalCost - (pi.TotalCost / (1m + (pi.TaxRate / 100m)))) : (pi.TotalCost * (pi.TaxRate / 100m)))
                    : 0m),
                ZeroNet  = g.Sum(pi => pi.TaxRate <= 0 ? pi.TotalCost : 0m)
            })
            .FirstOrDefaultAsync();

        decimal purchaseVat14Net = purchaseAgg?.Vat14Net ?? 0m;
        decimal purchaseVat14Tax = purchaseAgg?.Vat14Tax ?? 0m;
        decimal purchaseZeroNet = purchaseAgg?.ZeroNet ?? 0m;
        decimal purchaseExemptNet = 0;

        // Fetch Purchase Returns from PurchaseReturns table with projected item details
        var purchaseReturnsQ = _db.PurchaseReturns
            .AsNoTracking()
            .Where(r => r.ReturnDate >= from && r.ReturnDate <= to);
        if (isolatedBranchId.HasValue)
        {
            purchaseReturnsQ = purchaseReturnsQ.Where(r => r.BranchId == isolatedBranchId.Value || (r.Invoice != null && r.Invoice.BranchId == isolatedBranchId.Value));
        }

        var purchaseReturns = await purchaseReturnsQ
            .Select(r => new
            {
                r.TaxAmount,
                r.TotalAmount,
                Items = r.Items.Select(ri => new
                {
                    ri.TotalCost,
                    HasInvoiceItem = ri.InvoiceItem != null,
                    InvoiceTaxRate = ri.InvoiceItem != null ? ri.InvoiceItem.TaxRate : 0m,
                    InvoiceTaxInclusive = ri.InvoiceItem != null && ri.InvoiceItem.IsTaxInclusive
                }).ToList()
            })
            .ToListAsync();

        decimal returnedPurchaseVat14Net = 0;
        decimal returnedPurchaseVat14Tax = 0;
        decimal returnedPurchaseZeroNet = 0;
        decimal returnedPurchaseExemptNet = 0;

        foreach (var r in purchaseReturns)
        {
            foreach (var item in r.Items)
            {
                decimal rate = item.HasInvoiceItem ? item.InvoiceTaxRate : (r.TaxAmount > 0 ? configuredVatRate : 0m);
                bool hasTax = item.HasInvoiceItem ? (item.InvoiceTaxRate > 0) : (r.TaxAmount > 0);
                
                decimal itemNet = item.TotalCost;
                decimal itemTax = 0;

                if (hasTax)
                {
                    if (item.HasInvoiceItem && item.InvoiceTaxInclusive)
                    {
                        var baseCost = item.TotalCost / (1 + (rate / 100));
                        itemTax = item.TotalCost - baseCost;
                        itemNet = baseCost;
                    }
                    else
                    {
                        itemTax = item.TotalCost * (rate / 100);
                        itemNet = item.TotalCost;
                    }

                    returnedPurchaseVat14Net += itemNet;
                    returnedPurchaseVat14Tax += itemTax;
                }
                else
                {
                    returnedPurchaseZeroNet += itemNet;
                }
            }

            if (r.Items.Count == 0)
            {
                if (r.TaxAmount > 0)
                {
                    returnedPurchaseVat14Net += (r.TotalAmount - r.TaxAmount);
                    returnedPurchaseVat14Tax += r.TaxAmount;
                }
                else
                {
                    returnedPurchaseZeroNet += r.TotalAmount;
                }
            }
        }

        // Fetch Manual Journal Entries for Purchase VAT
        decimal manualPurchaseNet = 0;
        decimal manualPurchaseTax = 0;

        if (vatInputId.HasValue)
        {
            var manualVatQ = _db.JournalLines
                .AsNoTracking()
                .Where(l => l.AccountId == vatInputId.Value
                         && l.JournalEntry.Status == JournalEntryStatus.Posted
                         && l.JournalEntry.ReversalOfId == null
                         && l.JournalEntry.EntryDate >= from
                         && l.JournalEntry.EntryDate <= to
                         && l.OrderId == null && l.JournalEntry.OrderId == null
                         && l.PurchaseInvoiceId == null && l.JournalEntry.PurchaseInvoiceId == null);
            if (isolatedBranchId.HasValue)
            {
                manualVatQ = isWebsiteBranch
                    ? manualVatQ.Where(l => (l.BranchId.HasValue && websiteBranchIds.Contains(l.BranchId.Value)) || l.CostCenter == OrderSource.Website || l.JournalEntry.CostCenter == OrderSource.Website)
                    : manualVatQ.Where(l => l.BranchId == isolatedBranchId.Value);
            }

            var manualVatAmounts = await manualVatQ
                .Select(l => l.Debit - l.Credit)
                .ToListAsync();

            foreach (var vatAmount in manualVatAmounts)
            {
                if (vatAmount == 0) continue;

                decimal netAmount = Math.Round(vatAmount / vatRateDecimal, 2);
                manualPurchaseNet += netAmount;
                manualPurchaseTax += vatAmount;
            }
        }

        // Build Purchases Rows
        var purchaseVat14Row = new VatRowDto(Math.Round(purchaseVat14Net, 2), Math.Round(-returnedPurchaseVat14Net, 2), Math.Round(purchaseVat14Tax - returnedPurchaseVat14Tax, 2));
        var purchaseZeroRow = new VatRowDto(Math.Round(purchaseZeroNet, 2), Math.Round(-returnedPurchaseZeroNet, 2), 0.00m);
        var purchaseExemptRow = new VatRowDto(Math.Round(purchaseExemptNet, 2), Math.Round(-returnedPurchaseExemptNet, 2), 0.00m);
        var purchaseManualRow = new VatRowDto(Math.Round(manualPurchaseNet, 2), 0.00m, Math.Round(manualPurchaseTax, 2));

        var purchaseTotalRow = new VatRowDto(
            Math.Round(purchaseVat14Row.Net + purchaseZeroRow.Net + purchaseExemptRow.Net + purchaseManualRow.Net, 2),
            Math.Round(purchaseVat14Row.Adjustment + purchaseZeroRow.Adjustment + purchaseExemptRow.Adjustment + purchaseManualRow.Adjustment, 2),
            Math.Round(purchaseVat14Row.Tax + purchaseZeroRow.Tax + purchaseExemptRow.Tax + purchaseManualRow.Tax, 2)
        );

        var purchasesGrid = new VatGridDto(purchaseVat14Row, purchaseZeroRow, purchaseExemptRow, purchaseManualRow, purchaseTotalRow);

        // ==========================================
        // REPORT SUMMARY
        // ==========================================
        var netVatPosition = salesTotalRow.Tax - purchaseTotalRow.Tax;

        return Ok(new {
            from, to,
            vatRatePercent = configuredVatRate,
            salesGrid,
            purchasesGrid,
            summary = new {
                outputVat   = Math.Round(salesTotalRow.Tax, 2),
                inputVat    = Math.Round(purchaseTotalRow.Tax, 2),
                netPosition = Math.Round(netVatPosition, 2),
                status      = netVatPosition > 0 ? "payable" : netVatPosition < 0 ? "refundable" : "zero"
            }
        });
    }
}

// Internal models (not exposed to DB)
internal class AccountBalance
{
    public int           Id           { get; set; }
    public string        Code         { get; set; } = "";
    public string        NameAr       { get; set; } = "";
    public AccountType   Type         { get; set; }
    public AccountNature Nature       { get; set; }
    public int?          ParentId     { get; set; }
    public int           Level        { get; set; }
    public bool          IsLeaf       { get; set; }
    public bool          IsActive     { get; set; }
    public decimal       OpenDebit    { get; set; }
    public decimal       OpenCredit   { get; set; }
    public decimal       OpenBalance  { get; set; }
    public decimal       PeriodDebit  { get; set; }
    public decimal       PeriodCredit { get; set; }
    public decimal       PeriodBal    { get; set; }
    public decimal       ClosingBal   { get; set; }
}

//  Report DTOs 
public record TrialBalanceRow(
    string Code, string NameAr, int Level,
    decimal OpenDebit, decimal OpenCredit,
    decimal PeriodDebit, decimal PeriodCredit,
    decimal ClosingDebit, decimal ClosingCredit,
    int? AccountId = null);

public record IncomeRow(string Code, string NameAr, int Level, decimal Amount);
public record BalanceSheetRow(string Code, string NameAr, int Level, decimal Amount);
public record LedgerRow(
    int AccountId, string AccountCode, string AccountName,
    DateTime Date, string EntryNumber, string EntryType, string Description,
    decimal Debit, decimal Credit, decimal RunningBalance,
    string? Reference = null, int JournalEntryId = 0,
    string? PartnerName = null,
    int? OrderId = null,
    int? PurchaseId = null,
    DateTime? CreatedAt = null);
public record CashFlowItem(DateTime Date, string EntryNumber, string Description, string Account, decimal Amount);

public record VatRowDto(decimal Net, decimal Adjustment, decimal Tax);
public record VatGridDto(VatRowDto Vat14, VatRowDto Zero, VatRowDto Exempt, VatRowDto Manual, VatRowDto Total);


