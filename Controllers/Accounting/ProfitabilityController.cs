using Sportive.API.Attributes;
using Sportive.API.Utils;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using ClosedXML.Excel;
using Sportive.API.Data;
using Sportive.API.Models;
using Sportive.API.Extensions;

namespace Sportive.API.Controllers;

[ApiController]
[Route("api/[controller]")]
[RequirePermission(ModuleKeys.ReportsMain)]
public class ProfitabilityController : ControllerBase
{
    private readonly AppDbContext _db;
    public ProfitabilityController(AppDbContext db) => _db = db;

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

    private (DateTime From, DateTime To) ResolveBusinessDateRange(DateTime? fromDate, DateTime? toDate, bool defaultToMonthStart = false)
    {
        var bizToday = TimeHelper.GetBusinessDate(TimeHelper.GetEgyptTime());
        var endHour = TimeHelper.GetBusinessDayEndHour();
        var defaultFrom = defaultToMonthStart
            ? new DateTime(bizToday.Year, bizToday.Month, 1)
            : new DateTime(bizToday.Year, 1, 1);
        var from = (fromDate ?? defaultFrom).Date.AddHours(endHour);
        var to = (toDate ?? bizToday).Date.AddDays(1).AddHours(endHour).AddTicks(-1);
        return (from, to);
    }

    // ======================================================================
    // GET /api/profitability/products
    // ======================================================================
    [HttpGet("products")]
    public async Task<IActionResult> GetProductProfitability(
        [FromQuery] DateTime? fromDate   = null,
        [FromQuery] DateTime? toDate     = null,
        [FromQuery] int?      categoryId = null,
        [FromQuery] int?      brandId    = null,
        [FromQuery] string?   color      = null,
        [FromQuery] string?   size       = null,
        [FromQuery] int?      productId  = null,
        [FromQuery] string?   sortBy     = "revenue",
        [FromQuery] bool      hasCost     = false,
        [FromQuery] bool      missingCost = false,
        [FromQuery] bool      excel      = false,
        [FromQuery] int?      branchId   = null)
    {
        // Ensure dates are parsed correctly and align with business day cutoff
        var (from, to) = ResolveBusinessDateRange(fromDate, toDate);
        var websiteBranchIds = await ResolveWebsiteBranchIdsAsync();

        int? isolatedBranchId = await User.HasViewAllBranchesAsync(HttpContext) ? branchId : User.GetBranchId();

        await _db.Database.OpenConnectionAsync();
        try
        {
        // 0. Fetch Period GL Figures directly from General Ledger for 100% reconciliation with Income Statement
        var glTargetAccCodes = new[] { "4101", "410101", "4102", "51101" };
        var glQuery = _db.JournalLines.AsNoTracking()
            .Where(l => l.JournalEntry.Status == JournalEntryStatus.Posted
                     && l.JournalEntry.ReversalOfId == null
                     && l.JournalEntry.EntryDate >= from
                     && l.JournalEntry.EntryDate <= to
                     && glTargetAccCodes.Contains(l.Account.Code));

        if (isolatedBranchId.HasValue)
        {
            if (websiteBranchIds.Contains(isolatedBranchId.Value))
                glQuery = glQuery.Where(l => (l.BranchId.HasValue && websiteBranchIds.Contains(l.BranchId.Value)) || l.CostCenter == OrderSource.Website || l.JournalEntry.CostCenter == OrderSource.Website);
            else
                glQuery = glQuery.Where(l => l.BranchId == isolatedBranchId.Value);
        }

        var glLinesSummary = await glQuery
            .GroupBy(l => l.Account.Code)
            .Select(g => new {
                Code = g.Key,
                Debit = g.Sum(l => l.Debit),
                Credit = g.Sum(l => l.Credit)
            })
            .ToListAsync();

        var glSales = glLinesSummary.Where(x => x.Code == "4101").Sum(x => x.Credit - x.Debit);
        var glDiscounts = glLinesSummary.Where(x => x.Code == "410101").Sum(x => x.Debit - x.Credit);
        var glReturns = glLinesSummary.Where(x => x.Code == "4102").Sum(x => x.Debit - x.Credit);
        var glCogs = glLinesSummary.Where(x => x.Code == "51101").Sum(x => x.Debit - x.Credit);
        var glNetRevenue = glSales - glDiscounts - glReturns;
        var glGrossProfit = glNetRevenue - glCogs;
        var glMargin = glNetRevenue > 0 ? Math.Round((glGrossProfit / glNetRevenue) * 100, 1) : 0m;

        // --- جلب مبيعات الأصناف للفترة للطلبات المرحلة accounting-posted ------------------
        var postedOrderIdsQ = _db.JournalEntries.AsNoTracking()
            .Where(j => j.Status == JournalEntryStatus.Posted
                     && j.ReversalOfId == null
                     && j.Type == JournalEntryType.SalesInvoice
                     && j.EntryDate >= from && j.EntryDate <= to
                     && j.OrderId.HasValue)
            .Select(j => j.OrderId!.Value);

        var itemsQ = _db.OrderItems
            .AsNoTracking()
            .Where(i => i.Order.Status != OrderStatus.Cancelled
                     && i.Order.Status != OrderStatus.Returned
                     && postedOrderIdsQ.Contains(i.OrderId)
                     && i.ProductId.HasValue
                     && i.Product != null);

        if (isolatedBranchId.HasValue)
        {
            if (websiteBranchIds.Contains(isolatedBranchId.Value))
                itemsQ = itemsQ.Where(i => i.Order.Source == OrderSource.Website || (i.Order.BranchId.HasValue && websiteBranchIds.Contains(i.Order.BranchId.Value)));
            else
                itemsQ = itemsQ.Where(i => i.Order.BranchId == isolatedBranchId.Value);
        }

        // Recursive Category Filter
        if (categoryId.HasValue)
        {
            var categoryIds = await FilterHelper.GetCategoryFamilyIds(_db, categoryId);
            itemsQ = itemsQ.Where(i => i.Product!.CategoryId.HasValue && categoryIds.Contains(i.Product.CategoryId.Value));
        }

        // Recursive Brand Filter
        if (brandId.HasValue)
        {
            var brandIds = await FilterHelper.GetBrandFamilyIds(_db, brandId);
            itemsQ = itemsQ.Where(i => i.Product!.BrandId.HasValue && brandIds.Contains(i.Product.BrandId.Value));
        }

        // Color/Size Filter
        if (!string.IsNullOrEmpty(color))
            itemsQ = itemsQ.Where(i => i.Product!.Variants.Any(v => v.Color == color || v.ColorAr == color));

        if (!string.IsNullOrEmpty(size))
            itemsQ = itemsQ.Where(i => i.Product!.Variants.Any(v => v.Size == size));

        // فلتر بمنتج محدد
        if (productId.HasValue)
            itemsQ = itemsQ.Where(i => i.ProductId == productId.Value);
            
        if (hasCost)
            itemsQ = itemsQ.Where(i => i.Product!.CostPrice.HasValue && i.Product.CostPrice > 0);
        if (missingCost)
            itemsQ = itemsQ.Where(i => !i.Product!.CostPrice.HasValue || i.Product.CostPrice <= 0);

        var items = await itemsQ
            .Select(i => new {
                i.OrderId,
                OrderNumber = i.Order.OrderNumber,
                ProductId = i.ProductId!.Value,
                i.Quantity,
                i.ReturnedQuantity,
                i.OriginalUnitPrice,
                i.UnitPrice,
                ProductNameAr = i.Product!.NameAr,
                ProductNameEn = i.Product!.NameEn,
                SKU = i.Product!.SKU,
                CategoryName = i.Product!.Category != null ? i.Product!.Category.NameAr : "",
                ListPrice = i.Product!.Price,
                DiscountPrice = i.Product!.DiscountPrice,
                CostPrice = i.Product!.CostPrice
            })
            .ToListAsync();

        var prodIds = items.Select(i => i.ProductId).Distinct().ToList();
        var mainImageMap = prodIds.Count == 0
            ? new Dictionary<int, string?>()
            : await _db.Products
                .AsNoTracking()
                .Where(p => prodIds.Contains(p.Id))
                .Select(p => new {
                    p.Id,
                    ImageUrl = p.Images.Where(img => img.IsMain).Select(img => img.ImageUrl).FirstOrDefault()
                })
                .ToDictionaryAsync(x => x.Id, x => x.ImageUrl);

        // 1. Resolve Account Mappings for Sales (4101), Discounts (410101), and COGS (51101)
        var maps = await _db.AccountSystemMappings.AsNoTracking().ToDictionaryAsync(m => m.Key.ToLower(), m => m.AccountId);
        
        var salesRevAccId = maps.GetValueOrDefault("salesaccountid") ?? maps.GetValueOrDefault("salesrevenueaccountid");
        if (!salesRevAccId.HasValue)
        {
            salesRevAccId = await _db.Accounts.AsNoTracking()
                .Where(a => a.Code == "4101" || a.Code.StartsWith("4101") || (a.NameAr != null && a.NameAr.Contains("إيرادات المبيعات")))
                .Select(a => (int?)a.Id)
                .FirstOrDefaultAsync();
        }

        var salesDiscAccId = maps.GetValueOrDefault("salesdiscountaccountid");
        if (!salesDiscAccId.HasValue)
        {
            salesDiscAccId = await _db.Accounts.AsNoTracking()
                .Where(a => a.Code == "410101" || a.Code.StartsWith("410101") || (a.NameAr != null && (a.NameAr.Contains("الخصم الممنوح") || a.NameAr.Contains("الخصم المسموح"))))
                .Select(a => (int?)a.Id)
                .FirstOrDefaultAsync();
        }

        var cogsAccId = maps.GetValueOrDefault("costofgoodssoldaccountid");
        if (!cogsAccId.HasValue)
        {
            cogsAccId = await _db.Accounts.AsNoTracking()
                .Where(a => a.Code == "51101" || a.Code.StartsWith("51101") || a.Code.StartsWith("511") || (a.NameAr != null && a.NameAr.Contains("تكلفة البضاعة")))
                .Select(a => (int?)a.Id)
                .FirstOrDefaultAsync();
        }

        // 2. Fetch posted GL entries from General Ledger for these orders (aggregated in SQL)
        var orderIds = items.Select(i => i.OrderId).Distinct().ToList();
        var orderNumbers = items.Select(i => i.OrderNumber).Where(r => !string.IsNullOrEmpty(r)).Distinct().ToList();

        var salesMapByOrderId = new Dictionary<int, decimal>();
        var salesMapByRef = new Dictionary<string, decimal>();
        var discMapByOrderId = new Dictionary<int, decimal>();
        var discMapByRef = new Dictionary<string, decimal>();
        var cogsMapByOrderId = new Dictionary<int, decimal>();
        var cogsMapByRef = new Dictionary<string, decimal>();

        var targetAccIds = new List<int>();
        if (salesRevAccId.HasValue) targetAccIds.Add(salesRevAccId.Value);
        if (salesDiscAccId.HasValue) targetAccIds.Add(salesDiscAccId.Value);
        if (cogsAccId.HasValue) targetAccIds.Add(cogsAccId.Value);

        if (targetAccIds.Any() && (orderIds.Count > 0 || orderNumbers.Count > 0))
        {
            var glLines = await _db.JournalLines.AsNoTracking()
                .Where(l => targetAccIds.Contains(l.AccountId)
                         && l.JournalEntry.Status == JournalEntryStatus.Posted
                         && l.JournalEntry.ReversalOfId == null
                         && l.JournalEntry.Type == JournalEntryType.SalesInvoice
                         && ((l.OrderId.HasValue && orderIds.Contains(l.OrderId.Value)) 
                             || (l.JournalEntry.OrderId.HasValue && orderIds.Contains(l.JournalEntry.OrderId.Value)) 
                             || (l.JournalEntry.Reference != null && orderNumbers.Contains(l.JournalEntry.Reference))))
                .GroupBy(l => new {
                    OrderId = l.OrderId ?? l.JournalEntry.OrderId ?? 0,
                    Ref = l.JournalEntry.Reference,
                    l.AccountId
                })
                .Select(g => new {
                    g.Key.OrderId,
                    g.Key.Ref,
                    g.Key.AccountId,
                    Debit = g.Sum(l => l.Debit),
                    Credit = g.Sum(l => l.Credit)
                })
                .ToListAsync();

            if (salesRevAccId.HasValue)
            {
                var revs = glLines.Where(x => x.AccountId == salesRevAccId.Value);
                salesMapByOrderId = revs.Where(x => x.OrderId > 0).GroupBy(x => x.OrderId).ToDictionary(g => g.Key, g => g.Sum(x => x.Credit - x.Debit));
                salesMapByRef = revs.Where(x => !string.IsNullOrEmpty(x.Ref)).GroupBy(x => x.Ref!).ToDictionary(g => g.Key, g => g.Sum(x => x.Credit - x.Debit));
            }

            if (salesDiscAccId.HasValue)
            {
                var discs = glLines.Where(x => x.AccountId == salesDiscAccId.Value);
                discMapByOrderId = discs.Where(x => x.OrderId > 0).GroupBy(x => x.OrderId).ToDictionary(g => g.Key, g => g.Sum(x => x.Debit - x.Credit));
                discMapByRef = discs.Where(x => !string.IsNullOrEmpty(x.Ref)).GroupBy(x => x.Ref!).ToDictionary(g => g.Key, g => g.Sum(x => x.Debit - x.Credit));
            }

            if (cogsAccId.HasValue)
            {
                var cogs = glLines.Where(x => x.AccountId == cogsAccId.Value);
                cogsMapByOrderId = cogs.Where(x => x.OrderId > 0).GroupBy(x => x.OrderId).ToDictionary(g => g.Key, g => g.Sum(x => x.Debit - x.Credit));
                cogsMapByRef = cogs.Where(x => !string.IsNullOrEmpty(x.Ref)).GroupBy(x => x.Ref!).ToDictionary(g => g.Key, g => g.Sum(x => x.Debit - x.Credit));
            }
        }

        // 3. Precompute Order-Level Accounting Financials via SQL GroupBy (eliminates downloading all OrderItems)
        var orderAggs = orderIds.Count == 0
            ? new()
            : await _db.OrderItems.AsNoTracking()
                .Where(x => orderIds.Contains(x.OrderId))
                .GroupBy(x => new { x.OrderId, x.Order.OrderNumber, x.Order.DiscountAmount, x.Order.LoyaltyDiscountAmount })
                .Select(g => new {
                    g.Key.OrderId,
                    g.Key.OrderNumber,
                    g.Key.DiscountAmount,
                    g.Key.LoyaltyDiscountAmount,
                    OrderGross = g.Sum(x => (decimal)x.Quantity * (x.OriginalUnitPrice > 0 ? x.OriginalUnitPrice : x.UnitPrice)),
                    OrderActual = g.Sum(x => x.TotalPrice),
                    OrderBaseCost = g.Sum(x => (decimal)x.Quantity * (x.Product != null ? (x.Product.CostPrice ?? 0m) : 0m))
                })
                .ToListAsync();

        var orderSummaryMap = new Dictionary<int, (decimal OrderGross, decimal OrderBaseCost, decimal PostedSales, decimal PostedDisc, decimal PostedCogs)>();

        foreach (var oa in orderAggs)
        {
            int oId = oa.OrderId;
            string refNum = oa.OrderNumber;

            decimal lineDiff = Math.Max(0, oa.OrderGross - oa.OrderActual);
            decimal unallocDisc = Math.Max(0, (oa.DiscountAmount + oa.LoyaltyDiscountAmount) - lineDiff);
            decimal calcDisc = lineDiff + unallocDisc;

            decimal postedSales = salesMapByOrderId.TryGetValue(oId, out var sVal) || (!string.IsNullOrEmpty(refNum) && salesMapByRef.TryGetValue(refNum, out sVal)) ? sVal : oa.OrderGross;
            decimal postedDisc = discMapByOrderId.TryGetValue(oId, out var dVal) || (!string.IsNullOrEmpty(refNum) && discMapByRef.TryGetValue(refNum, out dVal)) ? dVal : calcDisc;
            decimal postedCogs = cogsMapByOrderId.TryGetValue(oId, out var cVal) || (!string.IsNullOrEmpty(refNum) && cogsMapByRef.TryGetValue(refNum, out cVal)) ? cVal : oa.OrderBaseCost;

            orderSummaryMap[oId] = (oa.OrderGross, oa.OrderBaseCost, postedSales, postedDisc, postedCogs);
        }

        // --- تجميع حسب المنتج ----------------------------
        var grouped = items
            .GroupBy(i => i.ProductId)
            .Select(g =>
            {
                var firstItem = g.First();
                var mainImage = mainImageMap.GetValueOrDefault(g.Key);
                
                var netUnits = g.Sum(i => i.Quantity - i.ReturnedQuantity);
                if (netUnits < 0) netUnits = 0;

                decimal totalSales        = 0;
                decimal totalReturnsValue = 0;
                decimal totalDiscounts    = 0;
                decimal totalNetRevenue   = 0;
                decimal totalCost         = 0;

                foreach (var i in g)
                {
                    if (!orderSummaryMap.TryGetValue(i.OrderId, out var os)) continue;

                    decimal basePrice = i.OriginalUnitPrice > 0 ? i.OriginalUnitPrice : i.UnitPrice;
                    decimal itemGross = i.Quantity * basePrice;
                    decimal itemRetGross = i.ReturnedQuantity * basePrice;

                    totalSales += itemGross;
                    totalReturnsValue += itemRetGross;

                    decimal itemDisc = os.OrderGross > 0 ? (itemGross / os.OrderGross) * os.PostedDisc : 0;
                    totalDiscounts += itemDisc;

                    decimal itemCogs = i.Quantity * (i.CostPrice ?? 0m);

                    int netUnitsLine = Math.Max(0, i.Quantity - i.ReturnedQuantity);
                    decimal qtyFactor = i.Quantity > 0 ? (decimal)netUnitsLine / i.Quantity : 0;

                    totalNetRevenue += (itemGross - itemDisc) * qtyFactor;
                    totalCost += itemCogs * qtyFactor;
                }

                // Profit (keep cost/profit/margin null when product cost is missing so uncosted items don't inflate 100% margins)
                bool hasKnownCost = (firstItem.CostPrice.HasValue && firstItem.CostPrice.Value > 0) || totalCost > 0;
                decimal? finalTotalCost = hasKnownCost ? totalCost : null;
                decimal? grossProfit = hasKnownCost ? totalNetRevenue - totalCost : null;
                decimal? marginPct = hasKnownCost && totalNetRevenue > 0
                    ? Math.Round((grossProfit!.Value / totalNetRevenue) * 100, 1)
                    : (hasKnownCost ? 0m : null);

                return new ProductProfitRow(
                    ProductId:        g.Key,
                    ProductNameAr:    firstItem.ProductNameAr,
                    ProductNameEn:    firstItem.ProductNameEn ?? "",
                    SKU:              firstItem.SKU,
                    CategoryName:     firstItem.CategoryName,
                    Image:            mainImage,
                    ListPrice:        firstItem.ListPrice,
                    DiscountPrice:    firstItem.DiscountPrice,
                    CostPrice:        firstItem.CostPrice,
                    AvgSellingPrice:  netUnits > 0 ? Math.Round(totalNetRevenue / netUnits, 2) : 0,
                    UnitsSold:        g.Sum(i => i.Quantity),
                    ReturnedUnits:    g.Sum(i => i.ReturnedQuantity),
                    NetUnits:         netUnits,
                    TotalSales:       totalSales,
                    TotalReturns:     totalReturnsValue,
                    TotalDiscounts:   totalDiscounts,
                    NetRevenue:       totalNetRevenue,
                    TotalCost:        finalTotalCost,
                    GrossProfit:      grossProfit,
                    MarginPct:        marginPct,
                    OrderCount:       g.Select(i => i.OrderId).Distinct().Count()
                );
            })
            .ToList();

        // ترتيب
        grouped = sortBy switch
        {
            "margin"  => grouped.OrderByDescending(r => r.MarginPct ?? -999).ToList(),
            "units"   => grouped.OrderByDescending(r => r.NetUnits).ToList(),
            "profit"  => grouped.OrderByDescending(r => r.GrossProfit ?? -999).ToList(),
            _         => grouped.OrderByDescending(r => r.NetRevenue).ToList(),
        };

        // --- Summary --------------------------------------------------------
        bool isFiltered = categoryId.HasValue || brandId.HasValue || !string.IsNullOrEmpty(color) || !string.IsNullOrEmpty(size) || productId.HasValue || hasCost || missingCost;
        var withCost = grouped.Where(r => r.TotalCost.HasValue && r.MarginPct.HasValue).ToList();
        var filteredCostedRevenue = withCost.Sum(r => r.NetRevenue);
        var filteredCostedProfit = withCost.Sum(r => r.GrossProfit ?? 0);
        var summary = new
        {
            totalProducts    = grouped.Count,
            withCostCount    = withCost.Count,
            withoutCostCount = grouped.Count - withCost.Count,
            totalSales       = isFiltered ? grouped.Sum(r => r.TotalSales) : glSales,
            totalReturns     = isFiltered ? grouped.Sum(r => r.TotalReturns) : glReturns,
            totalDiscounts   = isFiltered ? grouped.Sum(r => r.TotalDiscounts) : glDiscounts,
            totalNetRevenue  = isFiltered ? grouped.Sum(r => r.NetRevenue) : glNetRevenue,
            totalCost        = isFiltered ? grouped.Sum(r => r.TotalCost ?? 0) : glCogs,
            totalGrossProfit = isFiltered ? filteredCostedProfit : glGrossProfit,
            overallMargin    = isFiltered
                ? (filteredCostedRevenue > 0 ? Math.Round(filteredCostedProfit / filteredCostedRevenue * 100, 1) : 0m)
                : glMargin,
            totalUnitsSold   = grouped.Sum(r => r.UnitsSold),
            totalReturned    = grouped.Sum(r => r.ReturnedUnits),
            // أعلى هامش ربح (فقط للأصناف ذات التكلفة المعلومة)
            topMarginProduct = withCost.OrderByDescending(r => r.MarginPct).FirstOrDefault()?.ProductNameAr,
            topMarginPct     = withCost.OrderByDescending(r => r.MarginPct).FirstOrDefault()?.MarginPct,
            // أقل هامش ربح (أو خسارة) (فقط للأصناف ذات التكلفة المعلومة)
            lowestMarginProduct = withCost.OrderBy(r => r.MarginPct).FirstOrDefault()?.ProductNameAr,
            lowestMarginPct     = withCost.OrderBy(r => r.MarginPct).FirstOrDefault()?.MarginPct,
        };

        if (excel) return ExcelProfitability(grouped, summary, from, to);

        return Ok(new { from, to, summary, products = grouped });
        }
        finally
        {
            await _db.Database.CloseConnectionAsync();
        }
    }

    // ======================================================================
    // GET /api/profitability/summary
    // ملخص سريع للداشبورد
    // ======================================================================
    [HttpGet("summary")]
    public async Task<IActionResult> GetSummary([FromQuery] DateTime? fromDate = null, [FromQuery] DateTime? toDate = null, [FromQuery] int? branchId = null)
    {
        var (from, to) = ResolveBusinessDateRange(fromDate, toDate, defaultToMonthStart: true);
        var websiteBranchIds = await ResolveWebsiteBranchIdsAsync();

        int? isolatedBranchId = await User.HasViewAllBranchesAsync(HttpContext) ? branchId : User.GetBranchId();

        var glTargetAccCodes = new[] { "4101", "410101", "4102", "51101" };
        var glQuery = _db.JournalLines.AsNoTracking()
            .Where(l => l.JournalEntry.Status == JournalEntryStatus.Posted
                     && l.JournalEntry.ReversalOfId == null
                     && l.JournalEntry.EntryDate >= from
                     && l.JournalEntry.EntryDate <= to
                     && glTargetAccCodes.Contains(l.Account.Code));

        if (isolatedBranchId.HasValue)
        {
            if (websiteBranchIds.Contains(isolatedBranchId.Value))
                glQuery = glQuery.Where(l => (l.BranchId.HasValue && websiteBranchIds.Contains(l.BranchId.Value)) || l.CostCenter == OrderSource.Website || l.JournalEntry.CostCenter == OrderSource.Website);
            else
                glQuery = glQuery.Where(l => l.BranchId == isolatedBranchId.Value);
        }

        var glLinesSummary = await glQuery
            .GroupBy(l => l.Account.Code)
            .Select(g => new {
                Code = g.Key,
                Debit = g.Sum(l => l.Debit),
                Credit = g.Sum(l => l.Credit)
            })
            .ToListAsync();

        var glSales = glLinesSummary.Where(x => x.Code == "4101").Sum(x => x.Credit - x.Debit);
        var glDiscounts = glLinesSummary.Where(x => x.Code == "410101").Sum(x => x.Debit - x.Credit);
        var glReturns = glLinesSummary.Where(x => x.Code == "4102").Sum(x => x.Debit - x.Credit);
        var glCogs = glLinesSummary.Where(x => x.Code == "51101").Sum(x => x.Debit - x.Credit);
        var glNetRevenue = glSales - glDiscounts - glReturns;
        var glGrossProfit = glNetRevenue - glCogs;
        var glMargin = glNetRevenue > 0 ? Math.Round((glGrossProfit / glNetRevenue) * 100, 1) : 0m;

        return Ok(new { totalRevenue = glNetRevenue, totalCost = glCogs, totalProfit = glGrossProfit, marginPct = glMargin, from, to });
    }

    // ======================================================================
    // EXCEL EXPORT
    // ======================================================================
    private IActionResult ExcelProfitability(
        List<ProductProfitRow> rows, dynamic summary, DateTime from, DateTime to)
    {
        using var wb = new XLWorkbook();

        // --- Sheet 1: تفاصيل المنتجات ----------------------------
        var ws = wb.Worksheets.Add("ربحية المنتجات");
        ws.RightToLeft = true;

        // Title
        ws.Cell(1, 1).Value = $"تقرير ربحية المنتجات — من {from:yyyy-MM-dd} إلى {to:yyyy-MM-dd}";
        ws.Cell(1, 1).Style.Font.Bold     = true;
        ws.Cell(1, 1).Style.Font.FontSize = 13;
        ws.Range(1, 1, 1, 12).Merge();

        // Headers
        string[] h = {
            "اسم المنتج", "SKU", "الفئة",
            "سعر الجمهور", "سعر التكلفة",
            "وحدات مباعة", "وحدات مرتجعة", "صافي الوحدات",
            "إجمالي المبيعات", "المرتجعات", "الخصومات", "صافي الإيراد",
            "التكلفة الإجمالية", "إجمالي الربح", "هامش الربح %"
        };
        for (int c = 0; c < h.Length; c++)
        {
            var cell = ws.Cell(2, c + 1);
            cell.Value = h[c];
            cell.Style.Font.Bold = true;
            cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#0f3460");
            cell.Style.Font.FontColor       = XLColor.White;
            cell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
        }

        int r = 3;
        foreach (var row in rows)
        {
            ws.Cell(r,  1).Value = row.ProductNameAr;
            ws.Cell(r,  2).Value = row.SKU;
            ws.Cell(r,  3).Value = row.CategoryName;
            ws.Cell(r,  4).Value = row.ListPrice;
            ws.Cell(r,  5).Value = row.CostPrice.HasValue ? (XLCellValue)row.CostPrice.Value : (XLCellValue)"-";
            ws.Cell(r,  6).Value = row.UnitsSold;
            ws.Cell(r,  7).Value = row.ReturnedUnits;
            ws.Cell(r,  8).Value = row.NetUnits;
            ws.Cell(r,  9).Value = row.TotalSales;
            ws.Cell(r, 10).Value = row.TotalReturns;
            ws.Cell(r, 11).Value = row.TotalDiscounts;
            ws.Cell(r, 12).Value = row.NetRevenue;
            ws.Cell(r, 13).Value = row.TotalCost.HasValue ? (XLCellValue)row.TotalCost.Value : (XLCellValue)"-";
            ws.Cell(r, 14).Value = row.GrossProfit.HasValue ? (XLCellValue)row.GrossProfit.Value : (XLCellValue)"-";
            ws.Cell(r, 15).Value = row.MarginPct.HasValue ? (XLCellValue)row.MarginPct.Value : (XLCellValue)"-";

            // تنسيق الأرقام
            foreach (int col in new[] { 4, 5, 9, 10, 11, 12, 13, 14 })
                if (ws.Cell(r, col).Value.IsNumber)
                    ws.Cell(r, col).Style.NumberFormat.Format = "#,##0.00";

            if (ws.Cell(r, 15).Value.IsNumber)
                ws.Cell(r, 15).Style.NumberFormat.Format = "0.0\"%\"";

            // تلوين حسب الهامش
            if (row.MarginPct.HasValue)
            {
                var bg = row.MarginPct.Value >= 30 ? XLColor.FromHtml("#e8f5e9")
                       : row.MarginPct.Value >= 10 ? XLColor.FromHtml("#fff8e1")
                       : XLColor.FromHtml("#ffebee");
                ws.Cell(r, 15).Style.Fill.BackgroundColor = bg;
            }
            r++;
        }

        // Totals row
        ws.Cell(r, 1).Value = "الإجمالي";
        ws.Cell(r, 1).Style.Font.Bold = true;
        ws.Cell(r, 9).Value = rows.Sum(x => x.TotalSales);
        ws.Cell(r, 10).Value = rows.Sum(x => x.TotalReturns);
        ws.Cell(r, 11).Value = rows.Sum(x => x.TotalDiscounts);
        ws.Cell(r, 12).Value = rows.Sum(x => x.NetRevenue);
        ws.Cell(r, 13).Value = rows.Sum(x => x.TotalCost ?? 0);
        ws.Cell(r, 14).Value = rows.Sum(x => x.GrossProfit ?? 0);
        for (int col = 9; col <= 15; col++)
        {
            ws.Cell(r, col).Style.Font.Bold = true;
            if (col < 15) ws.Cell(r, col).Style.NumberFormat.Format = "#,##0.00";
        }
        ws.Row(r).Style.Fill.BackgroundColor = XLColor.FromHtml("#e8f5e9");
        if (r > 3) ws.Range(2, 1, r - 1, h.Length).SetAutoFilter();

        ws.Columns().AdjustToContents();

        // --- Sheet 2: الملخص التنفيذي ----------------------------
        var ws2 = wb.Worksheets.Add("الملخص التنفيذي");
        ws2.RightToLeft = true;

        ws2.Cell(1, 1).Value = "الملخص التنفيذي";
        ws2.Cell(1, 1).Style.Font.Bold = true;
        ws2.Cell(1, 1).Style.Font.FontSize = 14;

        var summaryRows = new (string Label, object Value)[]
        {
            ("إجمالي المبيعات (بداية)",  (decimal)summary.totalSales),
            ("إجمالي المرتجعات",         (decimal)summary.totalReturns),
            ("إجمالي الخصومات",          (decimal)summary.totalDiscounts),
            ("إجمالي الإيرادات الصافية", (decimal)summary.totalNetRevenue),
            ("إجمالي التكاليف",           (decimal)summary.totalCost),
            ("إجمالي الربح الإجمالي",    (decimal)summary.totalGrossProfit),
            ("هامش الربح الإجمالي %",    (decimal)summary.overallMargin),
            ("إجمالي الوحدات المباعة",   (int)summary.totalUnitsSold),
            ("إجمالي المرتجعات (وحدات)", (int)summary.totalReturned),
            ("منتجات بسعر تكلفة",        (int)summary.withCostCount),
            ("منتجات بدون سعر تكلفة",   (int)summary.withoutCostCount),
        };

        int sr = 3;
        foreach (var (label, val) in summaryRows)
        {
            ws2.Cell(sr, 1).Value = label;
            ws2.Cell(sr, 2).Value = XLCellValue.FromObject(val);
            if (val is decimal d && (label.Contains("إيراد") || label.Contains("تكلف") || label.Contains("ربح")))
                ws2.Cell(sr, 2).Style.NumberFormat.Format = "#,##0.00";
            if (label.Contains("%"))
                ws2.Cell(sr, 2).Style.NumberFormat.Format = "0.0\"%\"";
            sr++;
        }
        ws2.Columns().AdjustToContents();

        return ExcelFile(wb, $"profitability_{from:yyyyMMdd}_{to:yyyyMMdd}.xlsx");
    }

    private static FileStreamResult ExcelFile(XLWorkbook wb, string name)
    {
        var s = new MemoryStream();
        Sportive.API.Utils.ExcelThemeHelper.ApplyElegantTheme(wb);
        wb.SaveAs(s); s.Position = 0;
        return new FileStreamResult(s,
            "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet")
            { FileDownloadName = name };
    }

    private static bool IsSoldItem(OrderItem? item)
    {
        if (item == null) return false;
        return item.UnitPrice > 0 && item.TotalPrice > 0 && item.Quantity > 0;
    }

// ======================================================================
    // GET /api/profitability/suppliers
    // ======================================================================
    [HttpGet("suppliers")]
    public async Task<IActionResult> GetSupplierProfitability(
        [FromQuery] DateTime? fromDate   = null,
        [FromQuery] DateTime? toDate     = null,
        [FromQuery] int?      supplierId = null,
        [FromQuery] int?      branchId   = null,
        [FromQuery] string?   sortBy     = "profit",
        [FromQuery] bool      excel      = false)
    {
        var (from, to) = ResolveBusinessDateRange(fromDate, toDate);
        var websiteBranchIds = await ResolveWebsiteBranchIdsAsync();
        int? isolatedBranchId = await User.HasViewAllBranchesAsync(HttpContext) ? branchId : User.GetBranchId();
        var startRange = from;
        var endRange   = to;

        await _db.Database.OpenConnectionAsync();
        try
        {
        // 1. Fetch product-to-supplier mapping and unit purchase costs from PurchaseInvoiceItems
        var purchaseItemsQuery = _db.PurchaseInvoiceItems
            .AsNoTracking()
            .Where(pii => pii.ProductId.HasValue && pii.Invoice.Status != PurchaseInvoiceStatus.Cancelled);

        if (supplierId.HasValue)
        {
            purchaseItemsQuery = purchaseItemsQuery.Where(pii => pii.Invoice.SupplierId == supplierId.Value);
        }

        var rawPurchaseMap = await purchaseItemsQuery
            .OrderByDescending(pii => pii.Invoice.InvoiceDate)
            .Select(pii => new {
                ProductId = pii.ProductId!.Value,
                SupplierId = pii.Invoice.SupplierId,
                UnitCost = pii.UnitCost
            })
            .ToListAsync();

        // Map (SupplierId, ProductId) -> latest unit purchase cost from that supplier's purchase invoice
        var supplierProductCostDict = new Dictionary<(int SupplierId, int ProductId), decimal>();
        foreach (var p in rawPurchaseMap)
        {
            var key = (p.SupplierId, p.ProductId);
            if (!supplierProductCostDict.ContainsKey(key))
            {
                supplierProductCostDict[key] = p.UnitCost;
            }
        }

        var productSupplierMap = supplierId.HasValue
            ? rawPurchaseMap.Select(m => new { m.ProductId, m.SupplierId }).Distinct().ToList()
            : rawPurchaseMap.GroupBy(m => m.ProductId).Select(g => g.First()).Select(m => new { m.ProductId, m.SupplierId }).ToList();

        var relevantProductIds = productSupplierMap.Select(m => m.ProductId).Distinct().ToList();

        // 2. Query sales orders containing items of these products in the date range using flat projection (avoids Order.Items Cartesian join)
        var itemsQ = _db.OrderItems
            .AsNoTracking()
            .Where(i => i.Order.Status != OrderStatus.Cancelled
                     && i.Order.Status != OrderStatus.Returned
                     && i.Order.CreatedAt >= startRange
                     && i.Order.CreatedAt <= endRange
                     && i.ProductId.HasValue
                     && relevantProductIds.Contains(i.ProductId.Value)
                     && i.UnitPrice > 0
                     && i.TotalPrice > 0
                     && i.Quantity > 0);

        if (isolatedBranchId.HasValue)
        {
            if (websiteBranchIds.Contains(isolatedBranchId.Value))
                itemsQ = itemsQ.Where(i => i.Order.Source == OrderSource.Website || (i.Order.BranchId.HasValue && websiteBranchIds.Contains(i.Order.BranchId.Value)));
            else
                itemsQ = itemsQ.Where(i => i.Order.BranchId == isolatedBranchId.Value);
        }

        var items = relevantProductIds.Count == 0
            ? new()
            : await itemsQ
                .Select(i => new {
                    i.OrderId,
                    ProductId = i.ProductId!.Value,
                    i.Quantity,
                    i.ReturnedQuantity,
                    i.UnitPrice,
                    i.TotalPrice,
                    i.ProductNameAr,
                    i.SKU,
                    OrderNumber = i.Order.OrderNumber,
                    OrderCreatedAt = i.Order.CreatedAt,
                    CustomerName = i.Order.Customer != null
                        ? i.Order.Customer.FullName
                        : (!string.IsNullOrEmpty(i.Order.SalesPersonId) ? "POS Walk-in" : "عميل نقدي"),
                    OrderSource = i.Order.Source,
                    OrderDiscountAmount = i.Order.DiscountAmount,
                    OrderTemporalDiscount = i.Order.TemporalDiscount,
                    OrderLoyaltyDiscountAmount = i.Order.LoyaltyDiscountAmount,
                    ProdNameAr = i.Product != null ? i.Product.NameAr : null,
                    ProdNameEn = i.Product != null ? i.Product.NameEn : null,
                    ProdSKU = i.Product != null ? i.Product.SKU : null,
                    ProdCostPrice = i.Product != null ? i.Product.CostPrice : null
                })
                .ToListAsync();

        var soldOrderIds = items.Select(i => i.OrderId).Distinct().ToList();
        var orderSoldTotals = soldOrderIds.Count == 0
            ? new Dictionary<int, decimal>()
            : await _db.OrderItems
                .AsNoTracking()
                .Where(x => soldOrderIds.Contains(x.OrderId) && x.UnitPrice > 0 && x.TotalPrice > 0 && x.Quantity > 0)
                .GroupBy(x => x.OrderId)
                .Select(g => new { OrderId = g.Key, Total = g.Sum(x => x.TotalPrice) })
                .ToDictionaryAsync(x => x.OrderId, x => x.Total);

        // Fetch purchases amount and discounts in period per supplier (subtracting purchase returns)
        var purchasesQ = _db.PurchaseInvoices
            .AsNoTracking()
            .Where(pi => pi.InvoiceDate >= startRange && pi.InvoiceDate <= endRange && pi.Status != PurchaseInvoiceStatus.Cancelled);
        if (isolatedBranchId.HasValue)
            purchasesQ = purchasesQ.Where(pi => pi.BranchId == isolatedBranchId.Value);

        var purchasesInPeriodData = await purchasesQ
            .GroupBy(pi => pi.SupplierId)
            .Select(g => new { 
                SupplierId = g.Key, 
                TotalPurchases = g.Sum(pi => pi.TotalAmount),
                TotalDiscount = g.Sum(pi => pi.DiscountAmount)
            })
            .ToListAsync();

        var returnsQ = _db.PurchaseReturns
            .AsNoTracking()
            .Where(r => r.ReturnDate >= startRange && r.ReturnDate <= endRange);
        if (isolatedBranchId.HasValue)
            returnsQ = returnsQ.Where(r => r.BranchId == isolatedBranchId.Value || (r.Invoice != null && r.Invoice.BranchId == isolatedBranchId.Value));

        var purchaseReturnsBySupplier = await returnsQ
            .GroupBy(r => r.SupplierId)
            .Select(g => new { SupplierId = g.Key, ReturnedTotal = g.Sum(r => r.TotalAmount) })
            .ToDictionaryAsync(x => x.SupplierId, x => x.ReturnedTotal);

        var purchasesInPeriod = purchasesInPeriodData.ToDictionary(
            x => x.SupplierId,
            x => x.TotalPurchases - purchaseReturnsBySupplier.GetValueOrDefault(x.SupplierId, 0m));
        var piDiscounts = purchasesInPeriodData.ToDictionary(x => x.SupplierId, x => x.TotalDiscount);

        // Fetch manual/settlement journal entry discounts for suppliers (Account 420102 / PurchaseDiscount)
        var mappedDiscountAcctId = await _db.AccountSystemMappings
            .AsNoTracking()
            .Where(m => m.Key == MappingKeys.PurchaseDiscount)
            .Select(m => (int?)m.AccountId)
            .FirstOrDefaultAsync();

        var discountAccountIds = await _db.Accounts
            .AsNoTracking()
            .Where(a => a.Code == "420102" || a.NameAr.Contains("خصم مكتسب") || (mappedDiscountAcctId.HasValue && a.Id == mappedDiscountAcctId.Value))
            .Select(a => a.Id)
            .ToListAsync();

        var journalDiscountsQ = _db.JournalLines
            .AsNoTracking()
            .Where(jl => discountAccountIds.Contains(jl.AccountId)
                      && jl.JournalEntry.EntryDate >= startRange
                      && jl.JournalEntry.EntryDate <= endRange
                      && jl.JournalEntry.Status == JournalEntryStatus.Posted
                      && jl.JournalEntry.ReversalOfId == null
                      && jl.JournalEntry.Type != JournalEntryType.PurchaseInvoice
                      && jl.JournalEntry.Type != JournalEntryType.PurchaseReturn);
        if (isolatedBranchId.HasValue)
            journalDiscountsQ = journalDiscountsQ.Where(jl => jl.BranchId == isolatedBranchId.Value);

        var journalDiscountsRaw = discountAccountIds.Count == 0
            ? new()
            : await journalDiscountsQ
                .Select(jl => new {
                    jl.JournalEntryId,
                    DirectSupplierId = jl.SupplierId,
                    Amount = jl.Credit - jl.Debit
                })
                .ToListAsync();

        var entriesNeedingSupplier = journalDiscountsRaw.Where(j => !j.DirectSupplierId.HasValue).Select(j => j.JournalEntryId).Distinct().ToList();
        var siblingSuppliers = entriesNeedingSupplier.Any()
            ? await _db.JournalLines
                .AsNoTracking()
                .Where(jl => entriesNeedingSupplier.Contains(jl.JournalEntryId) && jl.SupplierId.HasValue)
                .GroupBy(jl => jl.JournalEntryId)
                .Select(g => new { EntryId = g.Key, SupplierId = g.First().SupplierId!.Value })
                .ToDictionaryAsync(x => x.EntryId, x => x.SupplierId)
            : new Dictionary<int, int>();

        var journalDiscountsBySupplier = new Dictionary<int, decimal>();
        foreach (var jd in journalDiscountsRaw)
        {
            var sId = jd.DirectSupplierId ?? siblingSuppliers.GetValueOrDefault(jd.JournalEntryId);
            if (sId > 0)
            {
                journalDiscountsBySupplier[sId] = journalDiscountsBySupplier.GetValueOrDefault(sId, 0m) + jd.Amount;
            }
        }

        // Fetch supplier entities (include all relevant suppliers)
        var targetSupplierIds = productSupplierMap.Select(m => m.SupplierId)
            .Union(purchasesInPeriod.Keys)
            .Union(journalDiscountsBySupplier.Keys)
            .Distinct()
            .ToList();

        var suppliers = targetSupplierIds.Count == 0
            ? new Dictionary<int, (string Name, string? CompanyName, string? Phone, decimal Balance)>()
            : await _db.Suppliers
                .AsNoTracking()
                .Where(s => targetSupplierIds.Contains(s.Id))
                .Select(s => new { s.Id, s.Name, s.CompanyName, Phone = (string?)s.Phone, s.Balance })
                .ToDictionaryAsync(s => s.Id, s => (s.Name, s.CompanyName, s.Phone, s.Balance));

        // 3. Compute profitability per supplier based on sales invoices
        var supplierRows = new List<SupplierProfitRow>();

        foreach (var suppId in targetSupplierIds)
        {
            if (!suppliers.TryGetValue(suppId, out var supp)) continue;

            var suppProdIdSet = productSupplierMap
                .Where(m => m.SupplierId == suppId)
                .Select(m => m.ProductId)
                .ToHashSet();

            var suppItems = items.Where(i => suppProdIdSet.Contains(i.ProductId)).ToList();

            // A. Compute Sales Invoices Breakdown for this Supplier
            var orderGroups = suppItems.GroupBy(i => i.OrderId);
            var supplierInvoices = orderGroups.Select(og =>
            {
                var firstItem = og.First();
                var orderId = og.Key;
                var orderNumber = firstItem.OrderNumber;
                var orderDate = firstItem.OrderCreatedAt;
                var customerName = firstItem.CustomerName;
                var source = firstItem.OrderSource == OrderSource.POS ? "POS" : "Website";

                decimal invSales = 0;
                decimal invDiscounts = 0;
                decimal invNetRev = 0;
                decimal invCost = 0;
                var itemNames = new List<string>();

                var orderSoldItemsTotal = orderSoldTotals.GetValueOrDefault(orderId, 0m);
                decimal orderTotalDiscount = firstItem.OrderDiscountAmount + firstItem.OrderTemporalDiscount + firstItem.OrderLoyaltyDiscountAmount;

                foreach (var i in og)
                {
                    var netQty = i.Quantity - i.ReturnedQuantity;
                    if (netQty < 0) netQty = 0;

                    var lineSubtotal = i.TotalPrice;
                    decimal lineOrderDiscountShare = 0;
                    if (orderSoldItemsTotal > 0 && orderTotalDiscount > 0)
                    {
                        var ratio = lineSubtotal / orderSoldItemsTotal;
                        lineOrderDiscountShare = ratio * orderTotalDiscount;
                    }

                    decimal qtyFactor = i.Quantity > 0 ? (decimal)netQty / i.Quantity : 0;
                    var netRevLine = (lineSubtotal * qtyFactor) - (lineOrderDiscountShare * qtyFactor);
                    invSales += lineSubtotal;
                    invDiscounts += lineOrderDiscountShare * qtyFactor;
                    invNetRev += netRevLine;

                    // Purchase invoice unit cost from this supplier
                    decimal unitCost = 0;
                    if (supplierProductCostDict.TryGetValue((suppId, i.ProductId), out var sCost) && sCost > 0)
                    {
                        unitCost = sCost;
                    }
                    else if (i.ProdCostPrice.HasValue)
                    {
                        unitCost = i.ProdCostPrice.Value;
                    }

                    invCost += unitCost * netQty;

                    var pName = i.ProdNameAr ?? i.ProdNameEn ?? (!string.IsNullOrEmpty(i.ProductNameAr) ? i.ProductNameAr : $"#{i.ProductId}");
                    if (netQty > 0)
                    {
                        itemNames.Add($"{pName} ({netQty})");
                    }
                }

                var invProfit = invNetRev - invCost;
                var invMargin = invNetRev > 0 ? Math.Round((invProfit / invNetRev) * 100, 1) : 0m;

                return new SupplierInvoiceProfitDetail(
                    OrderId: orderId,
                    OrderNumber: orderNumber,
                    Date: orderDate,
                    CustomerName: customerName,
                    Source: source,
                    ItemsCount: og.Count(),
                    ItemsSummary: string.Join("، ", itemNames.Take(3)) + (itemNames.Count > 3 ? $" (+{itemNames.Count - 3})" : ""),
                    TotalSales: invSales,
                    TotalDiscounts: invDiscounts,
                    NetRevenue: invNetRev,
                    TotalCost: invCost,
                    GrossProfit: invProfit,
                    MarginPct: invMargin
                );
            })
            .OrderByDescending(inv => inv.Date)
            .ToList();

            // B. Compute Products Breakdown for this Supplier
            var productGroups = suppItems.GroupBy(i => i.ProductId);
            var relevantProfits = productGroups.Select(g =>
            {
                int prodId = g.Key;
                var firstProd = g.First();
                var netUnits = g.Sum(i => i.Quantity - i.ReturnedQuantity);
                if (netUnits < 0) netUnits = 0;

                decimal totalNetRevenue = 0;
                decimal totalItemDiscount = 0;
                decimal totalSales = g.Sum(i => i.TotalPrice);
                decimal totalReturnsValue = g.Sum(i => i.ReturnedQuantity * i.UnitPrice);

                decimal unitCost = 0;
                if (supplierProductCostDict.TryGetValue((suppId, prodId), out var sCost) && sCost > 0)
                {
                    unitCost = sCost;
                }
                else if (firstProd.ProdCostPrice.HasValue)
                {
                    unitCost = firstProd.ProdCostPrice.Value;
                }

                foreach (var i in g)
                {
                    var lineNetQty = (i.Quantity - i.ReturnedQuantity);
                    if (lineNetQty <= 0) continue;

                    var lineSubtotal = i.TotalPrice;
                    var orderSoldItemsTotal = orderSoldTotals.GetValueOrDefault(i.OrderId, 0m);
                    decimal lineOrderDiscountShare = 0;
                    if (orderSoldItemsTotal > 0 && i.OrderDiscountAmount > 0)
                    {
                        var ratio = lineSubtotal / orderSoldItemsTotal;
                        lineOrderDiscountShare = ratio * i.OrderDiscountAmount;
                    }

                    decimal qtyFactor = (decimal)lineNetQty / i.Quantity;
                    totalNetRevenue += (lineSubtotal * qtyFactor) - (lineOrderDiscountShare * qtyFactor);
                    totalItemDiscount += (lineOrderDiscountShare * qtyFactor);
                }

                decimal totalCost = unitCost * netUnits;
                var grossProfit = totalNetRevenue - totalCost;
                var marginPct = totalNetRevenue > 0 ? Math.Round((grossProfit / totalNetRevenue) * 100, 1) : 0m;

                return new SupplierProductProfitDetail(
                    ProductId: prodId,
                    ProductName: !string.IsNullOrEmpty(firstProd.ProdNameAr) ? firstProd.ProdNameAr : (!string.IsNullOrEmpty(firstProd.ProdNameEn) ? firstProd.ProdNameEn : (!string.IsNullOrEmpty(firstProd.ProductNameAr) ? firstProd.ProductNameAr : $"Product #{prodId}")),
                    Sku: firstProd.ProdSKU ?? firstProd.SKU,
                    UnitsSold: g.Sum(i => i.Quantity),
                    ReturnedUnits: g.Sum(i => i.ReturnedQuantity),
                    NetUnits: netUnits,
                    TotalSales: totalSales,
                    TotalReturns: totalReturnsValue,
                    TotalDiscounts: totalItemDiscount,
                    NetRevenue: totalNetRevenue,
                    TotalCost: totalCost,
                    GrossProfit: grossProfit,
                    MarginPct: marginPct
                );
            })
            .OrderByDescending(p => p.GrossProfit)
            .ToList();

            // C. Totals for this Supplier
            int unitsSold = relevantProfits.Sum(p => p.UnitsSold);
            int returnedUnits = relevantProfits.Sum(p => p.ReturnedUnits);
            int netUnits = relevantProfits.Sum(p => p.NetUnits);
            decimal totalSales = relevantProfits.Sum(p => p.TotalSales);
            decimal totalReturns = relevantProfits.Sum(p => p.TotalReturns);
            decimal totalDiscounts = relevantProfits.Sum(p => p.TotalDiscounts);
            decimal netRevenue = relevantProfits.Sum(p => p.NetRevenue);
            decimal totalCost = relevantProfits.Sum(p => p.TotalCost);
            decimal earnedDiscount = piDiscounts.GetValueOrDefault(suppId, 0m) + journalDiscountsBySupplier.GetValueOrDefault(suppId, 0m);
            decimal grossProfit = netRevenue - (totalCost - earnedDiscount);
            decimal marginPct = netRevenue > 0 ? Math.Round((grossProfit / netRevenue) * 100, 1) : 0m;
            decimal purchasesPeriod = purchasesInPeriod.GetValueOrDefault(suppId, 0m);
            decimal currentBalance = supp.Balance;
            decimal? sellThroughRate = purchasesPeriod > 0 ? Math.Round((totalCost / purchasesPeriod) * 100, 1) : null;

            supplierRows.Add(new SupplierProfitRow(
                SupplierId: suppId,
                SupplierName: supp.Name,
                CompanyName: supp.CompanyName ?? "",
                Phone: supp.Phone ?? "",
                ProductsCount: suppProdIdSet.Count,
                UnitsSold: unitsSold,
                ReturnedUnits: returnedUnits,
                NetUnits: netUnits,
                TotalSales: totalSales,
                TotalReturns: totalReturns,
                TotalDiscounts: totalDiscounts,
                NetRevenue: netRevenue,
                TotalCost: totalCost,
                EarnedDiscount: earnedDiscount,
                GrossProfit: grossProfit,
                MarginPct: marginPct,
                PurchasesInPeriod: purchasesPeriod,
                CurrentBalance: currentBalance,
                SellThroughRate: sellThroughRate,
                Products: relevantProfits,
                Invoices: supplierInvoices
            ));
        }

        // Sorting
        supplierRows = sortBy switch
        {
            "revenue" => supplierRows.OrderByDescending(r => r.NetRevenue).ToList(),
            "margin"  => supplierRows.OrderByDescending(r => r.MarginPct).ToList(),
            "units"   => supplierRows.OrderByDescending(r => r.NetUnits).ToList(),
            _         => supplierRows.OrderByDescending(r => r.GrossProfit).ToList(),
        };

        var summary = new
        {
            totalSuppliers    = supplierRows.Count,
            totalSales        = supplierRows.Sum(r => r.TotalSales),
            totalReturns      = supplierRows.Sum(r => r.TotalReturns),
            totalDiscounts    = supplierRows.Sum(r => r.TotalDiscounts),
            totalNetRevenue   = supplierRows.Sum(r => r.NetRevenue),
            totalCost         = supplierRows.Sum(r => r.TotalCost),
            totalEarnedDiscount = supplierRows.Sum(r => r.EarnedDiscount),
            totalGrossProfit  = supplierRows.Sum(r => r.GrossProfit),
            overallMargin     = supplierRows.Sum(r => r.NetRevenue) > 0
                ? Math.Round(supplierRows.Sum(r => r.GrossProfit) / supplierRows.Sum(r => r.NetRevenue) * 100, 1)
                : 0m,
            totalUnitsSold    = supplierRows.Sum(r => r.UnitsSold),
            totalReturned     = supplierRows.Sum(r => r.ReturnedUnits),
            totalPurchases    = supplierRows.Sum(r => r.PurchasesInPeriod),
            topProfitSupplier = supplierRows.OrderByDescending(r => r.GrossProfit).FirstOrDefault()?.SupplierName,
            topProfitValue    = supplierRows.OrderByDescending(r => r.GrossProfit).FirstOrDefault()?.GrossProfit,
            topMarginSupplier = supplierRows.Where(r => r.NetRevenue > 0).OrderByDescending(r => r.MarginPct).FirstOrDefault()?.SupplierName,
            topMarginPct      = supplierRows.Where(r => r.NetRevenue > 0).OrderByDescending(r => r.MarginPct).FirstOrDefault()?.MarginPct,
        };

        if (excel) return ExcelSupplierProfitability(supplierRows, summary, from, to);

        return Ok(new { from, to, summary, suppliers = supplierRows });
        }
        finally
        {
            await _db.Database.CloseConnectionAsync();
        }
    }

    private IActionResult ExcelSupplierProfitability(
        List<SupplierProfitRow> rows, dynamic summary, DateTime from, DateTime to)
    {
        using var wb = new XLWorkbook();

        var ws = wb.Worksheets.Add("ربحية الموردين");
        ws.RightToLeft = true;

        ws.Cell(1, 1).Value = $"تقرير ربحية الموردين — من {from:yyyy-MM-dd} إلى {to:yyyy-MM-dd}";
        ws.Cell(1, 1).Style.Font.Bold     = true;
        ws.Cell(1, 1).Style.Font.FontSize = 13;
        ws.Range(1, 1, 1, 16).Merge();

        string[] h = {
            "اسم المورد", "الشركة", "الهاتف", "عدد الأصناف",
            "قطع مباعة", "قطع مرتجعة", "صافي القطع",
            "إجمالي المبيعات", "المرتجعات", "الخصومات", "صافي الإيراد",
            "التكلفة", "الخصم المكتسب", "إجمالي الربح", "هامش الربح %", "مشتريات الفترة"
        };
        for (int c = 0; c < h.Length; c++)
        {
            var cell = ws.Cell(2, c + 1);
            cell.Value = h[c];
            cell.Style.Font.Bold = true;
            cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#0f3460");
            cell.Style.Font.FontColor       = XLColor.White;
            cell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
        }

        int r = 3;
        foreach (var row in rows)
        {
            ws.Cell(r,  1).Value = row.SupplierName;
            ws.Cell(r,  2).Value = row.CompanyName;
            ws.Cell(r,  3).Value = row.Phone;
            ws.Cell(r,  4).Value = row.ProductsCount;
            ws.Cell(r,  5).Value = row.UnitsSold;
            ws.Cell(r,  6).Value = row.ReturnedUnits;
            ws.Cell(r,  7).Value = row.NetUnits;
            ws.Cell(r,  8).Value = row.TotalSales;
            ws.Cell(r,  9).Value = row.TotalReturns;
            ws.Cell(r, 10).Value = row.TotalDiscounts;
            ws.Cell(r, 11).Value = row.NetRevenue;
            ws.Cell(r, 12).Value = row.TotalCost;
            ws.Cell(r, 13).Value = row.EarnedDiscount;
            ws.Cell(r, 14).Value = row.GrossProfit;
            ws.Cell(r, 15).Value = row.MarginPct;
            ws.Cell(r, 16).Value = row.PurchasesInPeriod;

            foreach (int col in new[] { 8, 9, 10, 11, 12, 13, 14, 16 })
                if (ws.Cell(r, col).Value.IsNumber)
                    ws.Cell(r, col).Style.NumberFormat.Format = "#,##0.00";

            if (ws.Cell(r, 15).Value.IsNumber)
                ws.Cell(r, 15).Style.NumberFormat.Format = "0.0\"%\"";

            if (row.MarginPct >= 30)
                ws.Cell(r, 15).Style.Fill.BackgroundColor = XLColor.FromHtml("#e8f5e9");
            else if (row.MarginPct >= 10)
                ws.Cell(r, 15).Style.Fill.BackgroundColor = XLColor.FromHtml("#fff8e1");
            else
                ws.Cell(r, 15).Style.Fill.BackgroundColor = XLColor.FromHtml("#ffebee");

            r++;
        }

        // Totals row
        ws.Cell(r, 1).Value = "الإجمالي";
        ws.Cell(r, 1).Style.Font.Bold = true;
        ws.Cell(r, 5).Value = rows.Sum(x => x.UnitsSold);
        ws.Cell(r, 6).Value = rows.Sum(x => x.ReturnedUnits);
        ws.Cell(r, 7).Value = rows.Sum(x => x.NetUnits);
        ws.Cell(r, 8).Value = rows.Sum(x => x.TotalSales);
        ws.Cell(r, 9).Value = rows.Sum(x => x.TotalReturns);
        ws.Cell(r, 10).Value = rows.Sum(x => x.TotalDiscounts);
        ws.Cell(r, 11).Value = rows.Sum(x => x.NetRevenue);
        ws.Cell(r, 12).Value = rows.Sum(x => x.TotalCost);
        ws.Cell(r, 13).Value = rows.Sum(x => x.EarnedDiscount);
        var totalExcelNetRev = rows.Sum(x => x.NetRevenue);
        var totalExcelProfit = rows.Sum(x => x.GrossProfit);
        ws.Cell(r, 14).Value = totalExcelProfit;
        ws.Cell(r, 15).Value = totalExcelNetRev > 0 ? Math.Round((totalExcelProfit / totalExcelNetRev) * 100, 1) : 0m;
        ws.Cell(r, 15).Style.NumberFormat.Format = "0.0\"%\"";
        ws.Cell(r, 16).Value = rows.Sum(x => x.PurchasesInPeriod);
        for (int col = 5; col <= 16; col++)
        {
            ws.Cell(r, col).Style.Font.Bold = true;
            if (col >= 8 && col != 15) ws.Cell(r, col).Style.NumberFormat.Format = "#,##0.00";
        }
        ws.Row(r).Style.Fill.BackgroundColor = XLColor.FromHtml("#e8f5e9");
        if (r > 3) ws.Range(2, 1, r - 1, h.Length).SetAutoFilter();

        ws.Columns().AdjustToContents();

        return ExcelFile(wb, $"supplier_profitability_{from:yyyyMMdd}_{to:yyyyMMdd}.xlsx");
    }

    }

// --- Report DTO -------------------------------------------------------
public record ProductProfitRow(
    int      ProductId,
    string   ProductNameAr,
    string   ProductNameEn,
    string   SKU,
    string   CategoryName,
    string?  Image,
    decimal  ListPrice,
    decimal? DiscountPrice,
    decimal? CostPrice,
    decimal  AvgSellingPrice,
    int      UnitsSold,
    int      ReturnedUnits,
    int      NetUnits,
    decimal  TotalSales,
    decimal  TotalReturns,
    decimal  TotalDiscounts,
    decimal  NetRevenue,
    decimal? TotalCost,
    decimal? GrossProfit,
    decimal? MarginPct,
    int      OrderCount
);

public record SupplierProductProfitDetail(
    int ProductId,
    string ProductName,
    string? Sku,
    int UnitsSold,
    int ReturnedUnits,
    int NetUnits,
    decimal TotalSales,
    decimal TotalReturns,
    decimal TotalDiscounts,
    decimal NetRevenue,
    decimal TotalCost,
    decimal GrossProfit,
    decimal MarginPct
);

public record SupplierInvoiceProfitDetail(
    int OrderId,
    string OrderNumber,
    DateTime Date,
    string CustomerName,
    string Source,
    int ItemsCount,
    string ItemsSummary,
    decimal TotalSales,
    decimal TotalDiscounts,
    decimal NetRevenue,
    decimal TotalCost,
    decimal GrossProfit,
    decimal MarginPct
);

public record SupplierProfitRow(
    int     SupplierId,
    string  SupplierName,
    string  CompanyName,
    string  Phone,
    int     ProductsCount,
    int     UnitsSold,
    int     ReturnedUnits,
    int     NetUnits,
    decimal TotalSales,
    decimal TotalReturns,
    decimal TotalDiscounts,
    decimal NetRevenue,
    decimal TotalCost,
    decimal EarnedDiscount,
    decimal GrossProfit,
    decimal MarginPct,
    decimal PurchasesInPeriod,
    decimal CurrentBalance = 0,
    decimal? SellThroughRate = null,
    List<SupplierProductProfitDetail>? Products = null,
    List<SupplierInvoiceProfitDetail>? Invoices = null
);

