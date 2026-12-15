using Sportive.API.Attributes;
using Sportive.API.Utils;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Sportive.API.Data;
using Sportive.API.Models;
using Sportive.API.Interfaces;
using Sportive.API.Extensions;
using Sportive.API.Services;

namespace Sportive.API.Controllers;

/// <summary>
/// GET /api/dashboard/kpi
/// Ù…Ø¤Ø´Ø±Ø§Øª KPI Ù…ØªÙ‚Ø¯Ù…Ø© â€” Ø¯Ø§Ø´Ø¨ÙˆØ±Ø¯ Ø´Ø§Ù…Ù„
/// </summary>
[ApiController]
[Route("api/dashboard")]
[RequirePermission(ModuleKeys.Dashboard + "," + ModuleKeys.OnlineStore + "," + ModuleKeys.OnlineOrders + "," + ModuleKeys.OnlineAnalytics)]
public class DashboardKpiController : ControllerBase
{
    private readonly IDashboardService _dashboard;
    private readonly AppDbContext _db;

    public DashboardKpiController(IDashboardService dashboard, AppDbContext db)
    {
        _dashboard = dashboard;
        _db = db;
    }

    [HttpGet("stats")]
    public async Task<IActionResult> GetStats([FromQuery] OrderSource? source = null, [FromQuery] DateTime? fromDate = null, [FromQuery] DateTime? toDate = null, [FromQuery] int? filterBranchId = null)
    {
        bool canViewAll = await User.HasViewAllBranchesAsync(HttpContext);
        int? branchId = !canViewAll ? User.GetBranchId() : (filterBranchId > 0 ? filterBranchId : null);
        return Ok(await _dashboard.GetStatsAsync(source, fromDate, toDate, branchId));
    }

    [HttpGet("sales-chart")]
    public async Task<IActionResult> GetSalesChart([FromQuery] string period = "monthly", [FromQuery] DateTime? fromDate = null, [FromQuery] DateTime? toDate = null, [FromQuery] int? filterBranchId = null, [FromQuery] OrderSource? source = null)
    {
        bool canViewAll = await User.HasViewAllBranchesAsync(HttpContext);
        int? branchId = !canViewAll ? User.GetBranchId() : (filterBranchId > 0 ? filterBranchId : null);
        return Ok(await _dashboard.GetSalesChartAsync(period, fromDate, toDate, branchId, source));
    }

    [HttpGet("top-products")]
    public async Task<IActionResult> GetTopProductsList([FromQuery] int count = 10, [FromQuery] int? filterBranchId = null, [FromQuery] OrderSource? source = null)
    {
        bool canViewAll = await User.HasViewAllBranchesAsync(HttpContext);
        int? branchId = !canViewAll ? User.GetBranchId() : (filterBranchId > 0 ? filterBranchId : null);
        return Ok(await _dashboard.GetTopProductsAsync(count, branchId, source));
    }

    [HttpGet("order-status-stats")]
    public async Task<IActionResult> GetOrderStatusStats(
        [FromQuery] int? filterBranchId = null,
        [FromQuery] OrderSource? source = null,
        [FromQuery] DateTime? fromDate = null,
        [FromQuery] DateTime? toDate = null)
    {
        bool canViewAll = await User.HasViewAllBranchesAsync(HttpContext);
        int? branchId = !canViewAll ? User.GetBranchId() : (filterBranchId > 0 ? filterBranchId : null);
        return Ok(await _dashboard.GetOrderStatusStatsAsync(branchId, source, fromDate, toDate));
    }

    [HttpGet("recent-orders")]
    public async Task<IActionResult> GetRecentOrders([FromQuery] int count = 10, [FromQuery] int? filterBranchId = null, [FromQuery] OrderSource? source = null)
    {
        bool canViewAll = await User.HasViewAllBranchesAsync(HttpContext);
        int? branchId = !canViewAll ? User.GetBranchId() : (filterBranchId > 0 ? filterBranchId : null);
        return Ok(await _dashboard.GetRecentOrdersAsync(count, branchId, source));
    }

    [HttpGet("analytics-summary")]
    public async Task<IActionResult> GetAnalyticsSummary([FromQuery] int? filterBranchId = null, [FromQuery] OrderSource? source = null)
    {
        bool canViewAll = await User.HasViewAllBranchesAsync(HttpContext);
        int? branchId = !canViewAll ? User.GetBranchId() : (filterBranchId > 0 ? filterBranchId : null);
        return Ok(await _dashboard.GetAnalyticsSummaryAsync(branchId, source));
    }

    [HttpGet("export-sales")]
    public async Task<IActionResult> ExportSales([FromQuery] DateTime? from, [FromQuery] DateTime? to, [FromQuery] OrderSource? source = null, [FromQuery] int? filterBranchId = null)
    {
        bool canViewAll = await User.HasViewAllBranchesAsync(HttpContext);
        int? branchId = !canViewAll ? User.GetBranchId() : (filterBranchId > 0 ? filterBranchId : null);
        var csvBytes = await _dashboard.ExportSalesToCsvAsync(from, to, source, branchId);
        return File(csvBytes, "text/csv", $"sales-report-{TimeHelper.GetEgyptTime():yyyyMMdd}.csv");
    }

    [HttpGet("advanced-stats")]
    public async Task<IActionResult> GetAdvancedStats([FromQuery] int? filterBranchId = null, [FromQuery] OrderSource? source = null)
    {
        bool canViewAll = await User.HasViewAllBranchesAsync(HttpContext);
        int? branchId = !canViewAll ? User.GetBranchId() : (filterBranchId > 0 ? filterBranchId : null);
        return Ok(await _dashboard.GetAdvancedStatsAsync(branchId, source));
    }

    [HttpGet("staff-stats")]
    public async Task<IActionResult> GetStaffStats([FromQuery] string staffId, [FromQuery] int? filterBranchId = null)
    {
        bool canViewAll = await User.HasViewAllBranchesAsync(HttpContext);
        int? branchId = !canViewAll ? User.GetBranchId() : (filterBranchId > 0 ? filterBranchId : null);
        return Ok(await _dashboard.GetStaffStatsAsync(staffId, branchId));
    }

    // ✅ Compatibility Aliases
    [HttpGet("/api/analytics/admin-stats")]
    [ApiExplorerSettings(IgnoreApi = true)]
    public async Task<IActionResult> GetStatsAlias([FromQuery] OrderSource? source = null, [FromQuery] int? filterBranchId = null)
    {
        bool canViewAll = await User.HasViewAllBranchesAsync(HttpContext);
        int? branchId = !canViewAll ? User.GetBranchId() : (filterBranchId > 0 ? filterBranchId : null);
        return Ok(await _dashboard.GetStatsAsync(source, null, null, branchId));
    }

    [HttpGet("/api/analytics/summary")]
    [ApiExplorerSettings(IgnoreApi = true)]
    public async Task<IActionResult> GetAnalyticsSummaryAlias([FromQuery] int? filterBranchId = null)
    {
        bool canViewAll = await User.HasViewAllBranchesAsync(HttpContext);
        int? branchId = !canViewAll ? User.GetBranchId() : (filterBranchId > 0 ? filterBranchId : null);
        return Ok(await _dashboard.GetAnalyticsSummaryAsync(branchId));
    }

    [HttpPost("trigger-update")]
    public async Task<IActionResult> TriggerUpdate()
    {
        await _dashboard.TriggerLiveUpdateAsync();
        return Ok();
    }

    [HttpGet("kpi")]
    public async Task<IActionResult> GetKpi(
        [FromQuery] OrderSource? source = null,
        [FromQuery] DateTime? fromDate = null,
        [FromQuery] DateTime? toDate = null,
        [FromQuery] int? filterBranchId = null)
    {
        bool canViewAll = await User.HasViewAllBranchesAsync(HttpContext);
        int? branchId = !canViewAll ? User.GetBranchId() : (filterBranchId > 0 ? filterBranchId : null);
        return Ok(await _dashboard.GetKpiAsync(source, fromDate, toDate, branchId));
    }

    [HttpGet("store-visitors")]
    public async Task<IActionResult> GetStoreVisitors(
        [FromServices] IGoogleAnalyticsService ga4Service,
        [FromQuery] DateTime? startDate = null,
        [FromQuery] DateTime? endDate = null)
    {
        return Ok(await ga4Service.GetStoreVisitorsStatsAsync(startDate, endDate));
    }

    [HttpGet("facebook-campaigns")]
    public async Task<IActionResult> GetFacebookCampaigns(
        [FromServices] IFacebookCapiService facebookService,
        [FromQuery] string? adAccountId = null,
        [FromQuery] DateTime? startDate = null,
        [FromQuery] DateTime? endDate = null)
    {
        var result = await facebookService.GetAdAccountCampaignsAsync(adAccountId, startDate, endDate);
        return Ok(result);
    }

    [HttpGet("meta-match-quality")]
    public async Task<IActionResult> GetMetaMatchQuality(
        [FromServices] AppDbContext db,
        [FromQuery] DateTime? startDate = null,
        [FromQuery] DateTime? endDate = null)
    {
        var query = db.Orders.AsNoTracking()
            .Where(o => o.Source == OrderSource.Website && !o.OrderNumber.EndsWith("-RTN"));
        if (startDate.HasValue) query = query.Where(o => o.CreatedAt >= startDate.Value);
        if (endDate.HasValue)
        {
            var endInclusive = endDate.Value.Date.AddDays(1).AddTicks(-1);
            query = query.Where(o => o.CreatedAt <= endInclusive);
        }

        var totalOrders = await query.CountAsync();
        if (totalOrders == 0)
        {
            return Ok(new
            {
                totalOrders = 0,
                phoneMatchRate = "0.0%",
                cityMatchRate = "0.0%",
                nameMatchRate = "0.0%",
                emailMatchRate = "0.0%",
                emqScore = "0.0 / 10"
            });
        }

        var validPhoneCount = await query.CountAsync(o => o.Customer != null && o.Customer.PhoneEncrypted != null && o.Customer.PhoneEncrypted != "");
        var validCityCount = await query.CountAsync(o => o.DeliveryAddress != null && o.DeliveryAddress.City != null && o.DeliveryAddress.City != "");
        var validNameCount = await query.CountAsync(o => o.Customer != null && o.Customer.FullName != null && o.Customer.FullName != "");
        var validEmailCount = await query.CountAsync(o => o.Customer != null && o.Customer.EmailEncrypted != null && o.Customer.EmailEncrypted != "");

        double phonePct = Math.Round((double)validPhoneCount / totalOrders * 100, 1);
        double cityPct = Math.Round((double)validCityCount / totalOrders * 100, 1);
        double namePct = Math.Round((double)validNameCount / totalOrders * 100, 1);
        double emailPct = Math.Round((double)validEmailCount / totalOrders * 100, 1);

        double emq = Math.Round((phonePct * 0.45 + cityPct * 0.25 + namePct * 0.15 + emailPct * 0.15) / 10.0, 1);

        return Ok(new
        {
            totalOrders,
            phoneMatchRate = $"{phonePct:F1}%",
            cityMatchRate = $"{cityPct:F1}%",
            nameMatchRate = $"{namePct:F1}%",
            emailMatchRate = $"{emailPct:F1}%",
            emqScore = $"{emq:F1} / 10"
        });
    }

    [HttpGet("online-profit-and-carts")]
    public async Task<IActionResult> GetOnlineProfitAndCarts(
        [FromServices] AppDbContext db,
        [FromQuery] DateTime? startDate = null,
        [FromQuery] DateTime? endDate = null)
    {
        var ordersQuery = db.Orders.AsNoTracking()
            .Where(o => o.Source == OrderSource.Website && !o.OrderNumber.EndsWith("-RTN"));
        if (startDate.HasValue) ordersQuery = ordersQuery.Where(o => o.CreatedAt >= startDate.Value);
        if (endDate.HasValue)
        {
            var endInclusive = endDate.Value.Date.AddDays(1).AddTicks(-1);
            ordersQuery = ordersQuery.Where(o => o.CreatedAt <= endInclusive);
        }

        var validOrdersQuery = ordersQuery.Where(o =>
            o.Status != OrderStatus.Cancelled && o.Status != OrderStatus.Returned);

        var totalOrders = await validOrdersQuery.CountAsync();
        var totalRevenue = await validOrdersQuery.SumAsync(o => (decimal?)o.TotalAmount) ?? 0;

        // Calculate Real COGS from OrderItems & Product CostPrice (excluding returned quantities)
        var orderIds = await validOrdersQuery.Select(o => o.Id).ToListAsync();
        var orderItems = orderIds.Count == 0
            ? new List<dynamic>()
            : (await db.OrderItems.AsNoTracking()
                .Where(oi => orderIds.Contains(oi.OrderId))
                .Select(oi => new
                {
                    NetQty = oi.Quantity - oi.ReturnedQuantity,
                    CostPrice = oi.Product != null ? oi.Product.CostPrice : null
                })
                .ToListAsync()).Cast<dynamic>().ToList();

        decimal realCogs = 0m;
        int missingCostItemsCount = 0;
        foreach (var oi in orderItems)
        {
            int netQty = oi.NetQty > 0 ? (int)oi.NetQty : 0;
            decimal? cp = oi.CostPrice;
            if (cp.HasValue && cp.Value > 0)
                realCogs += netQty * cp.Value;
            else if (netQty > 0)
                missingCostItemsCount++;
        }

        // Calculate Real Shipping Cost paid to couriers (ActualDeliveryCost if recorded, else DeliveryFee)
        var shippingRows = await validOrdersQuery
            .Select(o => new { o.ActualDeliveryCost, o.DeliveryFee })
            .ToListAsync();
        decimal realShipping = shippingRows.Sum(o => o.ActualDeliveryCost > 0 ? o.ActualDeliveryCost : o.DeliveryFee);

        // Calculate Real Active Abandoned Carts from CartItems
        var abandonedCarts = await db.CartItems.AsNoTracking()
            .Where(c => c.Product != null)
            .GroupBy(c => c.CustomerId)
            .Select(g => new
            {
                CustomerId = g.Key,
                ItemCount = g.Sum(c => c.Quantity),
                PotentialRevenue = g.Sum(c => (decimal)c.Quantity * ((c.Product!.OnlineDiscountPrice ?? c.Product.OnlinePrice ?? c.Product.DiscountPrice ?? c.Product.Price) + (c.ProductVariant != null ? (c.ProductVariant.OnlinePriceAdjustment ?? c.ProductVariant.PriceAdjustment ?? 0m) : 0m)))
            })
            .ToListAsync();

        int abandonedCartsCount = abandonedCarts.Count;
        decimal abandonedPotentialRevenue = abandonedCarts.Sum(c => c.PotentialRevenue);

        // Real Recovered Carts from Customer tracking fields
        var recoveredQuery = db.Customers.AsNoTracking().Where(c => c.IsAbandonedCartRecovered);
        if (startDate.HasValue) recoveredQuery = recoveredQuery.Where(c => c.AbandonedCartRecoveredAt >= startDate.Value);
        if (endDate.HasValue)
        {
            var endInclusive = endDate.Value.Date.AddDays(1).AddTicks(-1);
            recoveredQuery = recoveredQuery.Where(c => c.AbandonedCartRecoveredAt <= endInclusive);
        }
        var recoveredList = await recoveredQuery
            .Select(c => new { c.AbandonedCartValue, c.AbandonedCartRecoveredOrderNumber })
            .ToListAsync();

        int recoveredCount = recoveredList.Count;
        decimal recoveredRevenue = recoveredList.Sum(c => c.AbandonedCartValue ?? 0m);
        double recoveryRate = (abandonedCartsCount + recoveredCount) > 0
            ? Math.Round((double)recoveredCount / (abandonedCartsCount + recoveredCount) * 100, 1)
            : 0.0;

        return Ok(new
        {
            totalOrders,
            totalRevenue,
            realCogs,
            missingCostItemsCount,
            realShipping,
            abandonedCartsCount,
            abandonedPotentialRevenue,
            recoveredCount,
            recoveredRevenue,
            recoveryRate = $"{recoveryRate:F1}%"
        });
    }

    [HttpGet("store-analytics")]
    public async Task<IActionResult> GetStoreAnalytics(
        [FromServices] AppDbContext db,
        [FromQuery] DateTime? startDate = null,
        [FromQuery] DateTime? endDate = null)
    {
        var baseQuery = db.Orders.AsNoTracking()
            .Where(o => o.Source == OrderSource.Website && !o.OrderNumber.EndsWith("-RTN"));

        if (startDate.HasValue)
            baseQuery = baseQuery.Where(o => o.CreatedAt >= startDate.Value.Date);

        if (endDate.HasValue)
        {
            var endInclusive = endDate.Value.Date.AddDays(1).AddTicks(-1);
            baseQuery = baseQuery.Where(o => o.CreatedAt <= endInclusive);
        }

        // Load lightweight projection of ALL matching online orders (no pagination!)
        var orders = await baseQuery
            .Select(o => new
            {
                o.Id,
                o.OrderNumber,
                o.CustomerId,
                CustomerName = o.Customer != null ? o.Customer.FullName : "",
                CustomerPhoneEncrypted = o.Customer != null ? o.Customer.PhoneEncrypted : null,
                o.Status,
                o.FulfillmentType,
                o.PaymentMethod,
                o.TotalAmount,
                o.DeliveryFee,
                o.ActualDeliveryCost,
                o.ReturnActualDeliveryCost,
                o.DiscountAmount,
                o.TemporalDiscount,
                o.PrepaidDiscount,
                o.LoyaltyDiscountAmount,
                o.CouponCode,
                o.CreatedAt,
                o.ActualDeliveryDate,
                o.BostaDeliveryId,
                o.ShippingType,
                City = o.DeliveryAddress != null ? o.DeliveryAddress.City : null
            })
            .ToListAsync();

        var totalOrders = orders.Count;
        var activeOrdersList = orders.Where(o => o.Status != OrderStatus.Cancelled && o.Status != OrderStatus.Returned).ToList();
        var deliveredOrdersList = orders.Where(o => o.Status == OrderStatus.Delivered).ToList();
        var cancelledOrdersCount = orders.Count(o => o.Status == OrderStatus.Cancelled);
        var returnedOrdersList = orders.Where(o =>
            o.Status == OrderStatus.Returned ||
            o.Status == OrderStatus.PartiallyReturned ||
            o.Status == OrderStatus.ReturnInShipping).ToList();

        decimal grossRevenue = activeOrdersList.Sum(o => o.TotalAmount);
        decimal deliveredRevenue = deliveredOrdersList.Sum(o => o.TotalAmount);
        decimal aov = activeOrdersList.Count > 0 ? Math.Round(grossRevenue / activeOrdersList.Count, 2) : 0m;
        double fulfillmentRate = totalOrders > 0 ? Math.Round((double)deliveredOrdersList.Count / totalOrders * 100, 1) : 0.0;
        int cancelAndReturnCount = orders.Count(o =>
            o.Status == OrderStatus.Cancelled ||
            o.Status == OrderStatus.Returned ||
            o.Status == OrderStatus.ReturnInShipping);
        double returnCancelRate = totalOrders > 0 ? Math.Round((double)cancelAndReturnCount / totalOrders * 100, 1) : 0.0;
        double cancelRate = totalOrders > 0 ? Math.Round((double)cancelledOrdersCount / totalOrders * 100, 1) : 0.0;
        double returnRate = totalOrders > 0 ? Math.Round((double)returnedOrdersList.Count / totalOrders * 100, 1) : 0.0;

        // 1. Hourly distribution (24 buckets)
        var hourlyCounts = new int[24];
        foreach (var o in orders)
        {
            int h = o.CreatedAt.Hour;
            if (h >= 0 && h < 24) hourlyCounts[h]++;
        }
        var hourlyDistribution = Enumerable.Range(0, 24)
            .Select(h => new { hour = $"{h:D2}:00", orders = hourlyCounts[h] })
            .ToList();

        int peakHour = 0;
        int peakHourOrders = 0;
        for (int h = 0; h < 24; h++)
        {
            if (hourlyCounts[h] > peakHourOrders)
            {
                peakHourOrders = hourlyCounts[h];
                peakHour = h;
            }
        }

        // 2. Status breakdown
        var statusBreakdown = orders
            .GroupBy(o => o.Status.ToString())
            .Select(g => new { status = g.Key, count = g.Count() })
            .OrderByDescending(x => x.count)
            .ToList();

        // 3. Payment methods breakdown (ALL methods, percentages sum cleanly)
        var paymentMethods = orders
            .GroupBy(o => o.PaymentMethod.ToString())
            .Select(g => new
            {
                method = g.Key,
                count = g.Count(),
                revenue = g.Sum(x => x.TotalAmount),
                pct = totalOrders > 0 ? Math.Round((double)g.Count() / totalOrders * 100, 1) : 0.0
            })
            .OrderByDescending(x => x.count)
            .ToList();

        // 4. Geographic breakdown & High-risk return governorates
        var govGroups = orders
            .GroupBy(o => string.IsNullOrWhiteSpace(o.City) ? "غير محدد" : o.City.Trim())
            .Select(g =>
            {
                int cnt = g.Count();
                int retCnt = g.Count(x => x.Status == OrderStatus.Returned || x.Status == OrderStatus.ReturnInShipping || x.Status == OrderStatus.PartiallyReturned);
                int delCnt = g.Count(x => x.Status == OrderStatus.Delivered);
                return new
                {
                    name = g.Key,
                    ordersCount = cnt,
                    revenue = g.Where(x => x.Status != OrderStatus.Cancelled && x.Status != OrderStatus.Returned).Sum(x => x.TotalAmount),
                    deliveredCount = delCnt,
                    returnedCount = retCnt,
                    returnRate = cnt > 0 ? Math.Round((double)retCnt / cnt * 100, 1) : 0.0
                };
            })
            .ToList();

        var topGovernorates = govGroups
            .OrderByDescending(g => g.revenue)
            .ThenByDescending(g => g.ordersCount)
            .Take(8)
            .ToList();

        var highRiskGovernorates = govGroups
            .Where(g => g.name != "غير محدد" && g.returnedCount > 0)
            .OrderByDescending(g => g.returnRate)
            .ThenByDescending(g => g.returnedCount)
            .Take(5)
            .ToList();

        // 5. Customer Repeat Purchase Analytics (Real across ALL orders in range)
        var customerGroups = activeOrdersList
            .Where(o => o.CustomerId > 0)
            .GroupBy(o => o.CustomerId)
            .Select(g =>
            {
                var orderedDates = g.Select(x => x.CreatedAt).OrderBy(d => d).ToList();
                double? avgGapDays = null;
                if (orderedDates.Count > 1)
                {
                    double totalGap = 0;
                    for (int i = 1; i < orderedDates.Count; i++)
                        totalGap += (orderedDates[i] - orderedDates[i - 1]).TotalDays;
                    avgGapDays = totalGap / (orderedDates.Count - 1);
                }

                var first = g.First();
                string? decryptedPhone = null;
                if (!string.IsNullOrEmpty(first.CustomerPhoneEncrypted))
                {
                    decryptedPhone = Customer.EncryptionHelper != null
                        ? Customer.EncryptionHelper.Decrypt(first.CustomerPhoneEncrypted)
                        : first.CustomerPhoneEncrypted;
                }

                return new
                {
                    customerId = g.Key,
                    name = string.IsNullOrWhiteSpace(first.CustomerName) ? "عميل أونلاين" : first.CustomerName,
                    phone = decryptedPhone ?? "",
                    ordersCount = g.Count(),
                    totalSpent = g.Sum(x => x.TotalAmount),
                    avgGapDays
                };
            })
            .ToList();

        int totalCustomers = customerGroups.Count;
        var repeatCustomers = customerGroups.Where(c => c.ordersCount > 1).ToList();
        double customerRepeatRate = totalCustomers > 0
            ? Math.Round((double)repeatCustomers.Count / totalCustomers * 100, 1)
            : 0.0;
        double avgOrdersPerCustomer = totalCustomers > 0
            ? Math.Round((double)activeOrdersList.Count / totalCustomers, 2)
            : 0.0;
        decimal avgRepeatCustomerLtv = repeatCustomers.Count > 0
            ? Math.Round(repeatCustomers.Average(c => c.totalSpent), 2)
            : (customerGroups.Count > 0 ? Math.Round(customerGroups.Average(c => c.totalSpent), 2) : 0m);
        var gapValues = repeatCustomers.Where(c => c.avgGapDays.HasValue).Select(c => c.avgGapDays!.Value).ToList();
        double? avgDaysBetweenOrders = gapValues.Count > 0 ? Math.Round(gapValues.Average(), 1) : null;

        var topRepeatCustomers = repeatCustomers
            .OrderByDescending(c => c.ordersCount)
            .ThenByDescending(c => c.totalSpent)
            .Take(5)
            .Select(c => new { c.name, c.phone, c.ordersCount, c.totalSpent })
            .ToList();

        // 6. Order Items for Product Analytics (Top Selling, True Reorder Rate, Cross-Sell, Real COGS, Categories)
        var activeOrderIds = activeOrdersList.Select(o => o.Id).ToList();
        var orderCustomerLookup = activeOrdersList.ToDictionary(o => o.Id, o => o.CustomerId);

        var orderItems = activeOrderIds.Count == 0
            ? new List<(int OrderId, int? ProductId, string NameAr, string NameEn, int NetQty, decimal TotalPrice, decimal? CostPrice, string CategoryAr, string? Size, string? Color)>()
            : (await db.OrderItems.AsNoTracking()
                .Where(oi => activeOrderIds.Contains(oi.OrderId))
                .Select(oi => new
                {
                    oi.OrderId,
                    oi.ProductId,
                    oi.ProductNameAr,
                    oi.ProductNameEn,
                    NetQty = oi.Quantity - oi.ReturnedQuantity,
                    oi.TotalPrice,
                    CostPrice = oi.Product != null ? oi.Product.CostPrice : null,
                    CategoryAr = oi.Product != null && oi.Product.Category != null ? oi.Product.Category.NameAr : "أخرى",
                    oi.Size,
                    oi.Color
                })
                .ToListAsync())
                .Select(x => (
                    x.OrderId,
                    x.ProductId,
                    NameAr: x.ProductNameAr,
                    NameEn: x.ProductNameEn,
                    NetQty: x.NetQty > 0 ? x.NetQty : 0,
                    x.TotalPrice,
                    x.CostPrice,
                    x.CategoryAr,
                    x.Size,
                    x.Color
                ))
                .ToList();

        // Top selling products
        var productSalesAgg = orderItems
            .Where(x => x.NetQty > 0)
            .GroupBy(x => x.ProductId.HasValue ? $"id:{x.ProductId}" : $"name:{x.NameAr}")
            .Select(g =>
            {
                var first = g.First();
                var buyerOrderSets = g
                    .Where(x => orderCustomerLookup.ContainsKey(x.OrderId) && orderCustomerLookup[x.OrderId] > 0)
                    .GroupBy(x => orderCustomerLookup[x.OrderId])
                    .Select(bg => bg.Select(x => x.OrderId).Distinct().Count())
                    .ToList();

                int totalBuyers = buyerOrderSets.Count;
                int repeatBuyers = buyerOrderSets.Count(ordCnt => ordCnt > 1);
                double pRepeatRate = totalBuyers > 0 ? Math.Round((double)repeatBuyers / totalBuyers * 100, 1) : 0.0;

                return new
                {
                    productId = first.ProductId,
                    nameAr = string.IsNullOrWhiteSpace(first.NameAr) ? first.NameEn : first.NameAr,
                    nameEn = string.IsNullOrWhiteSpace(first.NameEn) ? first.NameAr : first.NameEn,
                    totalUnits = g.Sum(x => x.NetQty),
                    totalRevenue = g.Sum(x => x.TotalPrice),
                    totalBuyers,
                    repeatBuyersCount = repeatBuyers,
                    repeatRate = pRepeatRate
                };
            })
            .ToList();

        var topProducts = productSalesAgg
            .OrderByDescending(p => p.totalUnits)
            .ThenByDescending(p => p.totalRevenue)
            .Take(8)
            .ToList();

        var topRepeatProducts = productSalesAgg
            .Where(p => p.repeatBuyersCount > 0)
            .OrderByDescending(p => p.repeatRate)
            .ThenByDescending(p => p.repeatBuyersCount)
            .ThenByDescending(p => p.totalUnits)
            .Take(5)
            .ToList();

        double overallProductRepeatRate = productSalesAgg.Count > 0
            ? Math.Round((double)productSalesAgg.Count(p => p.repeatBuyersCount > 0) / productSalesAgg.Count * 100, 1)
            : 0.0;

        // Real Cross-Sell Pairs (Categories or Products frequently bought together in the SAME order)
        var pairCounts = new Dictionary<string, (string First, string Second, int Count)>();
        foreach (var orderGroup in orderItems.Where(x => x.NetQty > 0).GroupBy(x => x.OrderId))
        {
            var distinctCats = orderGroup
                .Select(x => string.IsNullOrWhiteSpace(x.CategoryAr) ? x.NameAr : x.CategoryAr)
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Distinct()
                .OrderBy(s => s, StringComparer.Ordinal)
                .ToList();

            for (int i = 0; i < distinctCats.Count; i++)
            {
                for (int j = i + 1; j < distinctCats.Count; j++)
                {
                    var key = $"{distinctCats[i]}|||{distinctCats[j]}";
                    if (pairCounts.TryGetValue(key, out var existing))
                        pairCounts[key] = (existing.First, existing.Second, existing.Count + 1);
                    else
                        pairCounts[key] = (distinctCats[i], distinctCats[j], 1);
                }
            }
        }
        var crossSellPairs = pairCounts.Values
            .OrderByDescending(x => x.Count)
            .Take(3)
            .Select(x => new { first = x.First, second = x.Second, count = x.Count })
            .ToList();

        // Slow-Moving Products (Active products with stock > 0 and lowest online sales in period)
        var soldUnitsByProductId = productSalesAgg
            .Where(p => p.productId.HasValue)
            .ToDictionary(p => p.productId!.Value, p => p.totalUnits);

        var activeCatalog = await db.Products.AsNoTracking()
            .Where(p => p.Status == ProductStatus.Active && p.TotalStock > 0)
            .Select(p => new
            {
                p.Id,
                p.Slug,
                p.NameAr,
                p.NameEn,
                p.SKU,
                Price = p.OnlineDiscountPrice ?? p.OnlinePrice ?? p.DiscountPrice ?? p.Price,
                p.TotalStock,
                CategoryName = p.Category != null ? p.Category.NameAr : "عام"
            })
            .Take(300)
            .ToListAsync();

        var slowMovingProducts = activeCatalog
            .Select(p => new
            {
                id = p.Id,
                slug = p.Slug,
                name = string.IsNullOrWhiteSpace(p.NameAr) ? p.NameEn : p.NameAr,
                sku = p.SKU,
                price = p.Price,
                stock = p.TotalStock,
                sold = soldUnitsByProductId.TryGetValue(p.Id, out var s) ? s : 0,
                category = p.CategoryName
            })
            .OrderBy(p => p.sold)
            .ThenByDescending(p => p.stock)
            .Take(6)
            .ToList();

        // Category breakdown (real sales share by category)
        int totalUnitsSoldAll = orderItems.Sum(x => x.NetQty);
        var categoryBreakdown = orderItems
            .Where(x => x.NetQty > 0)
            .GroupBy(x => string.IsNullOrWhiteSpace(x.CategoryAr) ? "أخرى" : x.CategoryAr)
            .Select(g => new
            {
                name = g.Key,
                units = g.Sum(x => x.NetQty),
                revenue = g.Sum(x => x.TotalPrice),
                pct = totalUnitsSoldAll > 0 ? Math.Round((double)g.Sum(x => x.NetQty) / totalUnitsSoldAll * 100, 1) : 0.0
            })
            .OrderByDescending(x => x.units)
            .Take(5)
            .ToList();

        // 7. Shipping & Logistics Performance (Real)
        var deliveryOrders = orders.Where(o => o.FulfillmentType == FulfillmentType.Delivery && o.Status != OrderStatus.Cancelled).ToList();
        int totalShipments = deliveryOrders.Count;
        int shipDelivered = deliveryOrders.Count(o => o.Status == OrderStatus.Delivered);
        int shipInTransit = deliveryOrders.Count(o => o.Status == OrderStatus.OutForDelivery);
        int shipReturned = deliveryOrders.Count(o => o.Status == OrderStatus.Returned || o.Status == OrderStatus.ReturnInShipping || o.Status == OrderStatus.PartiallyReturned);

        var bostaOrders = deliveryOrders.Where(o => !string.IsNullOrEmpty(o.BostaDeliveryId) || string.Equals(o.ShippingType, "Bosta", StringComparison.OrdinalIgnoreCase)).ToList();
        int bostaTotal = bostaOrders.Count;

        // Real Delivery Speed by City (using ActualDeliveryDate or StatusHistory Delivered timestamp)
        var deliveredIds = deliveredOrdersList.Select(o => o.Id).ToList();
        var deliveredHistoryLookup = deliveredIds.Count == 0
            ? new Dictionary<int, DateTime>()
            : (await db.OrderStatusHistories.AsNoTracking()
                .Where(h => deliveredIds.Contains(h.OrderId) && h.Status == OrderStatus.Delivered)
                .GroupBy(h => h.OrderId)
                .Select(g => new { OrderId = g.Key, DeliveredAt = g.Max(x => x.CreatedAt) })
                .ToListAsync())
                .ToDictionary(x => x.OrderId, x => x.DeliveredAt);

        var deliverySpeedByCity = deliveredOrdersList
            .Select(o =>
            {
                DateTime? delAt = o.ActualDeliveryDate ?? (deliveredHistoryLookup.TryGetValue(o.Id, out var histDate) ? histDate : null);
                double? hours = delAt.HasValue && delAt.Value > o.CreatedAt
                    ? (delAt.Value - o.CreatedAt).TotalHours
                    : null;
                return new
                {
                    City = string.IsNullOrWhiteSpace(o.City) ? "غير محدد" : o.City.Trim(),
                    Hours = hours
                };
            })
            .Where(x => x.Hours.HasValue && x.Hours.Value > 0 && x.Hours.Value < 720) // sane range < 30 days
            .GroupBy(x => x.City)
            .Select(g => new
            {
                city = g.Key,
                ordersCount = g.Count(),
                avgHours = Math.Round(g.Average(x => x.Hours!.Value), 1)
            })
            .OrderByDescending(x => x.ordersCount)
            .Take(5)
            .ToList();

        // 8. Returns & COD Refusal Analytics (Real)
        var codOrders = orders.Where(o => o.PaymentMethod == PaymentMethod.Cash).ToList();
        int codRefusalCount = codOrders.Count(o => o.Status == OrderStatus.Returned || o.Status == OrderStatus.ReturnInShipping);
        double codRefusalRate = codOrders.Count > 0 ? Math.Round((double)codRefusalCount / codOrders.Count * 100, 1) : 0.0;

        decimal returnShippingLoss = returnedOrdersList.Sum(o =>
            (o.ReturnActualDeliveryCost ?? 0m) + (o.ActualDeliveryCost > 0 ? o.ActualDeliveryCost : o.DeliveryFee));

        var returnReqQuery = db.ReturnExchangeRequests.AsNoTracking()
            .Where(r => r.Order.Source == OrderSource.Website);
        if (startDate.HasValue) returnReqQuery = returnReqQuery.Where(r => r.CreatedAt >= startDate.Value.Date);
        if (endDate.HasValue)
        {
            var endInclusive = endDate.Value.Date.AddDays(1).AddTicks(-1);
            returnReqQuery = returnReqQuery.Where(r => r.CreatedAt <= endInclusive);
        }

        var returnReasonsRaw = await returnReqQuery
            .Select(r => new { r.Reason, r.Type })
            .ToListAsync();

        int totalReturnRequests = returnReasonsRaw.Count;
        var topReturnReasons = returnReasonsRaw
            .GroupBy(r => string.IsNullOrWhiteSpace(r.Reason) ? "غير محدد" : r.Reason.Trim())
            .Select(g => new
            {
                reason = g.Key,
                count = g.Count(),
                pct = totalReturnRequests > 0 ? Math.Round((double)g.Count() / totalReturnRequests * 100, 1) : 0.0
            })
            .OrderByDescending(x => x.count)
            .Take(5)
            .ToList();

        // 9. Net Profit & Real Expenses Breakdown (100% aligned on same activeOrdersList!)
        decimal realCogs = 0m;
        int missingCostItemsCount = 0;
        foreach (var oi in orderItems)
        {
            if (oi.NetQty <= 0) continue;
            if (oi.CostPrice.HasValue && oi.CostPrice.Value > 0)
                realCogs += oi.NetQty * oi.CostPrice.Value;
            else
                missingCostItemsCount++;
        }

        decimal shippingCost = activeOrdersList.Sum(o => o.ActualDeliveryCost > 0 ? o.ActualDeliveryCost : o.DeliveryFee);
        decimal collectedShippingFee = activeOrdersList.Sum(o => o.DeliveryFee);
        decimal discountsTotal = activeOrdersList.Sum(o => o.DiscountAmount + o.TemporalDiscount + o.PrepaidDiscount + o.LoyaltyDiscountAmount);
        decimal electronicPaymentVolume = activeOrdersList
            .Where(o => o.PaymentMethod == PaymentMethod.CreditCard || o.PaymentMethod == PaymentMethod.Bank || o.PaymentMethod == PaymentMethod.Vodafone || o.PaymentMethod == PaymentMethod.InstaPay)
            .Sum(o => o.TotalAmount);

        // 10. Abandoned Carts (Real + Top 5 Active Details with Phone)
        var abandonedCartsRaw = await db.CartItems.AsNoTracking()
            .Where(c => c.Product != null)
            .Select(c => new
            {
                c.CustomerId,
                CustomerName = c.Customer != null ? c.Customer.FullName : "عميل أونلاين",
                CustomerPhoneEncrypted = c.Customer != null ? c.Customer.PhoneEncrypted : null,
                c.Quantity,
                LineValue = (decimal)c.Quantity * ((c.Product!.OnlineDiscountPrice ?? c.Product.OnlinePrice ?? c.Product.DiscountPrice ?? c.Product.Price) + (c.ProductVariant != null ? (c.ProductVariant.OnlinePriceAdjustment ?? c.ProductVariant.PriceAdjustment ?? 0m) : 0m))
            })
            .ToListAsync();

        var abandonedCartsGrouped = abandonedCartsRaw
            .GroupBy(c => c.CustomerId)
            .Select(g =>
            {
                var first = g.First();
                string phone = "";
                if (!string.IsNullOrEmpty(first.CustomerPhoneEncrypted))
                {
                    phone = Customer.EncryptionHelper != null
                        ? Customer.EncryptionHelper.Decrypt(first.CustomerPhoneEncrypted)
                        : first.CustomerPhoneEncrypted;
                }
                return new
                {
                    customerId = g.Key,
                    customerName = string.IsNullOrWhiteSpace(first.CustomerName) ? "عميل أونلاين" : first.CustomerName,
                    phone,
                    itemsCount = g.Sum(x => x.Quantity),
                    cartValue = g.Sum(x => x.LineValue)
                };
            })
            .OrderByDescending(x => x.cartValue)
            .ToList();

        int activeAbandonedCount = abandonedCartsGrouped.Count;
        decimal activeAbandonedValue = abandonedCartsGrouped.Sum(c => c.cartValue);
        var topAbandonedCarts = abandonedCartsGrouped.Take(5).ToList();

        var remindersQuery = db.Customers.AsNoTracking().Where(c => c.AbandonedCartReminderSentAt != null);
        var recoveredQuery = db.Customers.AsNoTracking().Where(c => c.IsAbandonedCartRecovered);
        if (startDate.HasValue)
        {
            remindersQuery = remindersQuery.Where(c => c.AbandonedCartReminderSentAt >= startDate.Value.Date);
            recoveredQuery = recoveredQuery.Where(c => c.AbandonedCartRecoveredAt >= startDate.Value.Date);
        }
        if (endDate.HasValue)
        {
            var endInclusive = endDate.Value.Date.AddDays(1).AddTicks(-1);
            remindersQuery = remindersQuery.Where(c => c.AbandonedCartReminderSentAt <= endInclusive);
            recoveredQuery = recoveredQuery.Where(c => c.AbandonedCartRecoveredAt <= endInclusive);
        }

        int remindersSentCount = await remindersQuery.CountAsync();
        var recoveredList = await recoveredQuery.Select(c => new { c.AbandonedCartValue }).ToListAsync();
        int recoveredCount = recoveredList.Count;
        decimal recoveredRevenue = recoveredList.Sum(c => c.AbandonedCartValue ?? 0m);
        double recoveryRate = (activeAbandonedCount + recoveredCount) > 0
            ? Math.Round((double)recoveredCount / (activeAbandonedCount + recoveredCount) * 100, 1)
            : 0.0;

        // 11. Real Period-over-Period Comparison (only when a date range is selected)
        object? comparison = null;
        if (startDate.HasValue && endDate.HasValue)
        {
            var daysSpan = Math.Max(1, (endDate.Value.Date - startDate.Value.Date).Days + 1);
            var prevStart = startDate.Value.Date.AddDays(-daysSpan);
            var prevEnd = startDate.Value.Date.AddTicks(-1);

            var prevOrders = await db.Orders.AsNoTracking()
                .Where(o => o.Source == OrderSource.Website && !o.OrderNumber.EndsWith("-RTN") && o.CreatedAt >= prevStart && o.CreatedAt <= prevEnd)
                .Select(o => new { o.Status, o.TotalAmount })
                .ToListAsync();

            var prevTotal = prevOrders.Count;
            var prevActive = prevOrders.Where(o => o.Status != OrderStatus.Cancelled && o.Status != OrderStatus.Returned).ToList();
            var prevDelivered = prevOrders.Count(o => o.Status == OrderStatus.Delivered);
            var prevCancelRet = prevOrders.Count(o => o.Status == OrderStatus.Cancelled || o.Status == OrderStatus.Returned || o.Status == OrderStatus.ReturnInShipping);
            decimal prevRev = prevActive.Sum(o => o.TotalAmount);
            decimal prevAov = prevActive.Count > 0 ? Math.Round(prevRev / prevActive.Count, 2) : 0m;
            double prevFulfill = prevTotal > 0 ? Math.Round((double)prevDelivered / prevTotal * 100, 1) : 0.0;
            double prevCancelRetRate = prevTotal > 0 ? Math.Round((double)prevCancelRet / prevTotal * 100, 1) : 0.0;

            comparison = new
            {
                periodDays = daysSpan,
                revenueGrowthPct = GrowthPct(grossRevenue, prevRev),
                ordersGrowthPct = GrowthPct(activeOrdersList.Count, prevActive.Count),
                aovGrowthPct = GrowthPct(aov, prevAov),
                fulfillmentDiffPct = Math.Round(fulfillmentRate - prevFulfill, 1),
                returnCancelDiffPct = Math.Round(returnCancelRate - prevCancelRetRate, 1),
                prevRevenue = prevRev,
                prevActiveOrders = prevActive.Count
            };
        }

        // 12. Real Daily Sales & Orders Trend
        var dailySalesTrend = orders
            .GroupBy(o => o.CreatedAt.Date)
            .OrderBy(g => g.Key)
            .Select(g => new
            {
                date = g.Key.ToString("yyyy-MM-dd"),
                label = g.Key.ToString("dd/MM"),
                orders = g.Count(),
                activeOrders = g.Count(x => x.Status != OrderStatus.Cancelled && x.Status != OrderStatus.Returned),
                revenue = g.Where(x => x.Status != OrderStatus.Cancelled && x.Status != OrderStatus.Returned).Sum(x => x.TotalAmount),
                cancelled = g.Count(x => x.Status == OrderStatus.Cancelled),
                returned = g.Count(x => x.Status == OrderStatus.Returned || x.Status == OrderStatus.ReturnInShipping || x.Status == OrderStatus.PartiallyReturned)
            })
            .ToList();

        // 13. Real Weekday Performance (Sat -> Fri)
        var dayOrder = new[] { DayOfWeek.Saturday, DayOfWeek.Sunday, DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday };
        var dayLabelsAr = new Dictionary<DayOfWeek, string>
        {
            [DayOfWeek.Saturday] = "السبت",
            [DayOfWeek.Sunday] = "الأحد",
            [DayOfWeek.Monday] = "الاثنين",
            [DayOfWeek.Tuesday] = "الثلاثاء",
            [DayOfWeek.Wednesday] = "الأربعاء",
            [DayOfWeek.Thursday] = "الخميس",
            [DayOfWeek.Friday] = "الجمعة",
        };
        var weekdayDistribution = dayOrder.Select(d =>
        {
            var dayOrders = activeOrdersList.Where(o => o.CreatedAt.DayOfWeek == d).ToList();
            return new
            {
                day = d.ToString(),
                labelAr = dayLabelsAr[d],
                orders = dayOrders.Count,
                revenue = dayOrders.Sum(x => x.TotalAmount)
            };
        }).ToList();

        // 14. Real Coupon / Promo Code Performance
        var couponPerformance = activeOrdersList
            .Where(o => !string.IsNullOrWhiteSpace(o.CouponCode))
            .GroupBy(o => o.CouponCode!.Trim().ToUpperInvariant())
            .Select(g => new
            {
                code = g.Key,
                ordersCount = g.Count(),
                revenue = g.Sum(x => x.TotalAmount),
                totalDiscount = g.Sum(x => x.DiscountAmount)
            })
            .OrderByDescending(x => x.revenue)
            .Take(10)
            .ToList();

        // 15. Top Returned Products + Top Returned Sizes + High-Refusal COD Customers
        var allOrderIdsInPeriod = orders.Select(o => o.Id).ToList();
        var returnedOrderIdSet = new HashSet<int>(returnedOrdersList.Select(o => o.Id));
        var allPeriodItemsRaw = allOrderIdsInPeriod.Count == 0
            ? new List<(int OrderId, int? ProductId, string ProductNameAr, string ProductNameEn, int Quantity, int ReturnedQuantity, string? Slug, string? Size)>()
            : (await db.OrderItems.AsNoTracking()
                .Where(oi => allOrderIdsInPeriod.Contains(oi.OrderId))
                .Select(oi => new
                {
                    oi.OrderId,
                    oi.ProductId,
                    oi.ProductNameAr,
                    oi.ProductNameEn,
                    oi.Quantity,
                    oi.ReturnedQuantity,
                    Slug = oi.Product != null ? oi.Product.Slug : null,
                    oi.Size
                })
                .ToListAsync())
                .Select(x => (x.OrderId, x.ProductId, x.ProductNameAr, x.ProductNameEn, x.Quantity, x.ReturnedQuantity, x.Slug, x.Size))
                .ToList();

        var topReturnedProducts = allPeriodItemsRaw
            .GroupBy(x => x.ProductId.HasValue ? $"id:{x.ProductId}" : $"name:{x.ProductNameAr}")
            .Select(g =>
            {
                var first = g.First();
                int totalOrdered = g.Sum(x => x.Quantity);
                int returnedUnits = g.Sum(x => returnedOrderIdSet.Contains(x.OrderId) ? Math.Max(x.Quantity, x.ReturnedQuantity) : x.ReturnedQuantity);
                double retRate = totalOrdered > 0 ? Math.Round((double)returnedUnits / totalOrdered * 100, 1) : 0.0;
                return new
                {
                    productId = first.ProductId,
                    slug = first.Slug,
                    nameAr = string.IsNullOrWhiteSpace(first.ProductNameAr) ? first.ProductNameEn : first.ProductNameAr,
                    nameEn = string.IsNullOrWhiteSpace(first.ProductNameEn) ? first.ProductNameAr : first.ProductNameEn,
                    totalOrdered,
                    returnedUnits,
                    returnRate = retRate
                };
            })
            .Where(x => x.returnedUnits > 0)
            .OrderByDescending(x => x.returnedUnits)
            .ThenByDescending(x => x.returnRate)
            .Take(8)
            .ToList();

        var topReturnedSizes = allPeriodItemsRaw
            .Where(x => !string.IsNullOrWhiteSpace(x.Size))
            .GroupBy(x => x.Size!.Trim().ToUpperInvariant())
            .Select(g =>
            {
                int totalOrd = g.Sum(x => x.Quantity);
                int retQty = g.Sum(x => returnedOrderIdSet.Contains(x.OrderId) ? Math.Max(x.Quantity, x.ReturnedQuantity) : x.ReturnedQuantity);
                return new
                {
                    size = g.Key,
                    totalOrdered = totalOrd,
                    returnedUnits = retQty,
                    returnRate = totalOrd > 0 ? Math.Round((double)retQty / totalOrd * 100, 1) : 0.0
                };
            })
            .Where(x => x.returnedUnits > 0)
            .OrderByDescending(x => x.returnedUnits)
            .Take(8)
            .ToList();

        var highRefusalCustomers = orders
            .Where(o => o.CustomerId > 0)
            .GroupBy(o => o.CustomerId)
            .Select(g =>
            {
                int tot = g.Count();
                int refused = g.Count(x => x.Status == OrderStatus.Cancelled || x.Status == OrderStatus.Returned || x.Status == OrderStatus.ReturnInShipping);
                var first = g.First();
                string phone = "";
                if (!string.IsNullOrEmpty(first.CustomerPhoneEncrypted))
                {
                    phone = Customer.EncryptionHelper != null
                        ? Customer.EncryptionHelper.Decrypt(first.CustomerPhoneEncrypted)
                        : first.CustomerPhoneEncrypted;
                }
                return new
                {
                    name = string.IsNullOrWhiteSpace(first.CustomerName) ? "عميل أونلاين" : first.CustomerName,
                    phone,
                    totalOrders = tot,
                    refusedCount = refused,
                    refusalRate = tot > 0 ? Math.Round((double)refused / tot * 100, 1) : 0.0
                };
            })
            .Where(c => c.refusedCount >= 2)
            .OrderByDescending(c => c.refusedCount)
            .ThenByDescending(c => c.refusalRate)
            .Take(8)
            .ToList();

        // 15b. Product Profitability (Real Gross Profit = Revenue - COGS per product)
        var productProfitability = orderItems
            .Where(x => x.NetQty > 0)
            .GroupBy(x => x.ProductId.HasValue ? $"id:{x.ProductId}" : $"name:{x.NameAr}")
            .Select(g =>
            {
                var first = g.First();
                int units = g.Sum(x => x.NetQty);
                decimal rev = g.Sum(x => x.TotalPrice);
                decimal cogs = g.Sum(x => x.CostPrice.HasValue && x.CostPrice.Value > 0 ? x.NetQty * x.CostPrice.Value : 0m);
                bool hasCost = g.Any(x => x.CostPrice.HasValue && x.CostPrice.Value > 0);
                decimal profit = rev - cogs;
                double margin = rev > 0 ? Math.Round((double)(profit / rev) * 100, 1) : 0.0;
                return new
                {
                    productId = first.ProductId,
                    nameAr = string.IsNullOrWhiteSpace(first.NameAr) ? first.NameEn : first.NameAr,
                    nameEn = string.IsNullOrWhiteSpace(first.NameEn) ? first.NameAr : first.NameEn,
                    units,
                    revenue = rev,
                    cogs,
                    profit,
                    marginPct = margin,
                    hasCost
                };
            })
            .OrderByDescending(x => x.profit)
            .Take(10)
            .ToList();

        // 15c. Top Sizes & Colors Sold
        int totalSizedUnits = orderItems.Where(x => x.NetQty > 0 && !string.IsNullOrWhiteSpace(x.Size)).Sum(x => x.NetQty);
        var topSizes = orderItems
            .Where(x => x.NetQty > 0 && !string.IsNullOrWhiteSpace(x.Size))
            .GroupBy(x => x.Size!.Trim().ToUpperInvariant())
            .Select(g => new
            {
                size = g.Key,
                units = g.Sum(x => x.NetQty),
                pct = totalSizedUnits > 0 ? Math.Round((double)g.Sum(x => x.NetQty) / totalSizedUnits * 100, 1) : 0.0
            })
            .OrderByDescending(x => x.units)
            .Take(10)
            .ToList();

        int totalColoredUnits = orderItems.Where(x => x.NetQty > 0 && !string.IsNullOrWhiteSpace(x.Color)).Sum(x => x.NetQty);
        var topColors = orderItems
            .Where(x => x.NetQty > 0 && !string.IsNullOrWhiteSpace(x.Color))
            .GroupBy(x => x.Color!.Trim())
            .Select(g => new
            {
                color = g.Key,
                units = g.Sum(x => x.NetQty),
                pct = totalColoredUnits > 0 ? Math.Round((double)g.Sum(x => x.NetQty) / totalColoredUnits * 100, 1) : 0.0
            })
            .OrderByDescending(x => x.units)
            .Take(10)
            .ToList();

        // 15d. Order Value Buckets (for Free Shipping Threshold optimization)
        int actCnt = activeOrdersList.Count;
        int b1 = activeOrdersList.Count(o => o.TotalAmount < 500);
        int b2 = activeOrdersList.Count(o => o.TotalAmount >= 500 && o.TotalAmount < 1000);
        int b3 = activeOrdersList.Count(o => o.TotalAmount >= 1000 && o.TotalAmount < 2000);
        int b4 = activeOrdersList.Count(o => o.TotalAmount >= 2000);
        var orderValueBuckets = new[]
        {
            new { label = "< 500", count = b1, pct = actCnt > 0 ? Math.Round((double)b1 / actCnt * 100, 1) : 0.0 },
            new { label = "500 - 1,000", count = b2, pct = actCnt > 0 ? Math.Round((double)b2 / actCnt * 100, 1) : 0.0 },
            new { label = "1,000 - 2,000", count = b3, pct = actCnt > 0 ? Math.Round((double)b3 / actCnt * 100, 1) : 0.0 },
            new { label = "2,000+", count = b4, pct = actCnt > 0 ? Math.Round((double)b4 / actCnt * 100, 1) : 0.0 }
        };

        // 15e. Customer Segments (VIP / Repeat / One-Time / At-Risk > 60d) & New vs Returning Revenue
        var allCustomerHistory = await db.Orders.AsNoTracking()
            .Where(o => o.Source == OrderSource.Website && !o.OrderNumber.EndsWith("-RTN") && o.Status != OrderStatus.Cancelled && o.Status != OrderStatus.Returned && o.CustomerId > 0)
            .GroupBy(o => o.CustomerId)
            .Select(g => new
            {
                CustomerId = g.Key,
                OrderCount = g.Count(),
                FirstOrderAt = g.Min(x => x.CreatedAt),
                LastOrderAt = g.Max(x => x.CreatedAt)
            })
            .ToListAsync();

        var firstOrderLookup = allCustomerHistory.ToDictionary(x => x.CustomerId, x => x.FirstOrderAt);
        var nowUtc = DateTime.UtcNow;
        var customerSegments = new
        {
            vipCount = allCustomerHistory.Count(c => c.OrderCount >= 3),
            repeatCount = allCustomerHistory.Count(c => c.OrderCount == 2),
            oneTimeCount = allCustomerHistory.Count(c => c.OrderCount == 1),
            atRiskCount = allCustomerHistory.Count(c => (nowUtc - c.LastOrderAt).TotalDays > 60)
        };

        decimal newCustRev = 0m, retCustRev = 0m;
        int newCustOrders = 0, retCustOrders = 0;
        var periodStartCheck = startDate?.Date;
        foreach (var o in activeOrdersList)
        {
            bool isNew = !periodStartCheck.HasValue
                ? (!firstOrderLookup.TryGetValue(o.CustomerId, out var firstDt) || o.CreatedAt <= firstDt.AddMinutes(1))
                : (firstOrderLookup.TryGetValue(o.CustomerId, out var firstDt2) && firstDt2 >= periodStartCheck.Value);
            if (isNew) { newCustRev += o.TotalAmount; newCustOrders++; }
            else { retCustRev += o.TotalAmount; retCustOrders++; }
        }
        var newVsReturningRevenue = new
        {
            newRevenue = newCustRev,
            returningRevenue = retCustRev,
            newOrders = newCustOrders,
            returningOrders = retCustOrders,
            newPct = grossRevenue > 0 ? Math.Round((double)(newCustRev / grossRevenue) * 100, 1) : 0.0,
            returningPct = grossRevenue > 0 ? Math.Round((double)(retCustRev / grossRevenue) * 100, 1) : 0.0
        };

        // 16. Real Integrations Status from StoreInfo
        var storeInfo = await db.StoreInfo.AsNoTracking().FirstOrDefaultAsync(s => s.StoreConfigId == 1);

        return Ok(new
        {
            summary = new
            {
                totalOrders,
                activeOrders = activeOrdersList.Count,
                deliveredOrders = deliveredOrdersList.Count,
                cancelledOrders = cancelledOrdersCount,
                returnedOrders = returnedOrdersList.Count,
                totalUnitsSold = totalUnitsSoldAll,
                grossRevenue,
                deliveredRevenue,
                aov,
                fulfillmentRate,
                returnCancelRate,
                cancelRate,
                returnRate
            },
            comparison,
            dailySalesTrend,
            weekdayDistribution,
            couponPerformance,
            hourlyDistribution,
            peakHour = new
            {
                hour = peakHour,
                label = $"{peakHour:D2}:00",
                orders = peakHourOrders
            },
            statusBreakdown,
            paymentMethods,
            topGovernorates,
            customerRepeat = new
            {
                totalCustomers,
                repeatCustomersCount = repeatCustomers.Count,
                repeatRate = customerRepeatRate,
                avgOrdersPerCustomer,
                avgRepeatCustomerLtv,
                avgDaysBetweenOrders,
                topRepeatCustomers,
                segments = customerSegments,
                newVsReturning = newVsReturningRevenue
            },
            productRepeat = new
            {
                totalProducts = productSalesAgg.Count,
                overallProductRepeatRate,
                topRepeatProducts
            },
            topProducts,
            productProfitability,
            topSizes,
            topColors,
            orderValueBuckets,
            slowMovingProducts,
            crossSellPairs,
            categoryBreakdown,
            shippingPerformance = new
            {
                totalShipments,
                deliveredCount = shipDelivered,
                deliveredPct = totalShipments > 0 ? Math.Round((double)shipDelivered / totalShipments * 100, 1) : 0.0,
                inTransitCount = shipInTransit,
                inTransitPct = totalShipments > 0 ? Math.Round((double)shipInTransit / totalShipments * 100, 1) : 0.0,
                returnedCount = shipReturned,
                returnedPct = totalShipments > 0 ? Math.Round((double)shipReturned / totalShipments * 100, 1) : 0.0,
                bostaTotal,
                bostaDeliveredPct = bostaTotal > 0 ? Math.Round((double)bostaOrders.Count(o => o.Status == OrderStatus.Delivered) / bostaTotal * 100, 1) : 0.0,
                bostaInTransitPct = bostaTotal > 0 ? Math.Round((double)bostaOrders.Count(o => o.Status == OrderStatus.OutForDelivery) / bostaTotal * 100, 1) : 0.0,
                bostaReturnedPct = bostaTotal > 0 ? Math.Round((double)bostaOrders.Count(o => o.Status == OrderStatus.Returned || o.Status == OrderStatus.ReturnInShipping || o.Status == OrderStatus.PartiallyReturned) / bostaTotal * 100, 1) : 0.0,
                deliverySpeedByCity
            },
            returnsAnalytics = new
            {
                totalReturnRequests,
                returnOrdersCount = returnedOrdersList.Count,
                returnRate,
                codOrdersCount = codOrders.Count,
                codRefusalCount,
                codRefusalRate,
                returnShippingLoss,
                topReturnReasons,
                highRiskGovernorates,
                topReturnedProducts,
                topReturnedSizes,
                highRefusalCustomers
            },
            profitBreakdown = new
            {
                revenue = grossRevenue,
                ordersCount = activeOrdersList.Count,
                cogs = realCogs,
                missingCostItemsCount,
                shippingCost,
                collectedShippingFee,
                returnShippingLoss,
                discountsTotal,
                electronicPaymentVolume
            },
            abandonedCarts = new
            {
                activeAbandonedCount,
                activeAbandonedValue,
                remindersSentCount,
                recoveredCount,
                recoveredRevenue,
                recoveryRate,
                topAbandonedCarts
            },
            integrations = new
            {
                hasFacebookPixel = !string.IsNullOrWhiteSpace(storeInfo?.FacebookPixelId),
                facebookPixelId = storeInfo?.FacebookPixelId ?? "",
                hasFacebookCapi = !string.IsNullOrWhiteSpace(storeInfo?.FacebookCapiToken),
                facebookAdAccountId = storeInfo?.FacebookAdAccountId ?? "",
                hasTikTokPixel = !string.IsNullOrWhiteSpace(storeInfo?.TikTokPixelId),
                tikTokPixelId = storeInfo?.TikTokPixelId ?? "",
                hasGa4 = !string.IsNullOrWhiteSpace(storeInfo?.Ga4CredentialsJson),
                ga4PropertyId = storeInfo?.Ga4PropertyId ?? "",
                isWhatsAppStoreConnected = storeInfo?.IsWhatsAppStoreConnected ?? false
            }
        });
    }

    [HttpGet("store-analytics/export")]
    public async Task<IActionResult> ExportStoreAnalytics(
        [FromServices] AppDbContext db,
        [FromQuery] DateTime? startDate = null,
        [FromQuery] DateTime? endDate = null)
    {
        var actionResult = await GetStoreAnalytics(db, startDate, endDate) as OkObjectResult;
        if (actionResult?.Value == null) return BadRequest("No data available");

        var json = System.Text.Json.JsonSerializer.Serialize(actionResult.Value);
        var root = System.Text.Json.JsonDocument.Parse(json).RootElement;

        using var wb = new ClosedXML.Excel.XLWorkbook();

        // 1. Summary & P&L
        var ws1 = wb.Worksheets.Add("الملخص والأرباح");
        ws1.RightToLeft = true;
        ws1.Range("A1:B1").Merge().Value = $"تقرير تحليلات المتجر الشامل ({startDate?.ToString("yyyy-MM-dd") ?? "الكل"} → {endDate?.ToString("yyyy-MM-dd") ?? "اليوم"})";
        ws1.Range("A1:B1").Style.Font.Bold = true;
        ws1.Range("A1:B1").Style.Fill.BackgroundColor = ClosedXML.Excel.XLColor.FromHtml("#4F46E5");
        ws1.Range("A1:B1").Style.Font.FontColor = ClosedXML.Excel.XLColor.White;

        var sum = root.GetProperty("summary");
        var prof = root.GetProperty("profitBreakdown");
        var summaryRows = new (string K, string V)[]
        {
            ("إجمالي الطلبات", sum.GetProperty("totalOrders").ToString()),
            ("الطلبات الفعالة", sum.GetProperty("activeOrders").ToString()),
            ("الطلبات المسلمة", sum.GetProperty("deliveredOrders").ToString()),
            ("الطلبات الملغية", sum.GetProperty("cancelledOrders").ToString()),
            ("الطلبات المرتجعة", sum.GetProperty("returnedOrders").ToString()),
            ("إجمالي القطع المباعة", sum.GetProperty("totalUnitsSold").ToString()),
            ("صافي الإيرادات الفعالة", sum.GetProperty("grossRevenue").ToString()),
            ("متوسط السلة (AOV)", sum.GetProperty("aov").ToString()),
            ("نسبة التسليم %", sum.GetProperty("fulfillmentRate").ToString() + "%"),
            ("نسبة الإلغاء والمرتجع %", sum.GetProperty("returnCancelRate").ToString() + "%"),
            ("تكلفة البضاعة المباعة (COGS)", prof.GetProperty("cogs").ToString()),
            ("تكلفة الشحن الفعلية", prof.GetProperty("shippingCost").ToString()),
            ("خسارة شحن المرتجعات", prof.GetProperty("returnShippingLoss").ToString()),
            ("إجمالي الخصومات والكوبونات", prof.GetProperty("discountsTotal").ToString()),
        };
        for (int i = 0; i < summaryRows.Length; i++)
        {
            ws1.Cell(i + 3, 1).Value = summaryRows[i].K;
            ws1.Cell(i + 3, 2).Value = summaryRows[i].V;
        }
        ws1.Range($"A3:A{summaryRows.Length + 2}").Style.Font.Bold = true;
        ws1.Columns().AdjustToContents();

        // 2. Daily Sales Trend
        var ws2 = wb.Worksheets.Add("المبيعات اليومية");
        ws2.RightToLeft = true;
        ws2.Cell("A1").Value = "التاريخ"; ws2.Cell("B1").Value = "الطلبات"; ws2.Cell("C1").Value = "الفعالة";
        ws2.Cell("D1").Value = "الإيرادات"; ws2.Cell("E1").Value = "الملغية"; ws2.Cell("F1").Value = "المرتجعة";
        ws2.Range("A1:F1").Style.Font.Bold = true;
        int r = 2;
        foreach (var d in root.GetProperty("dailySalesTrend").EnumerateArray())
        {
            ws2.Cell(r, 1).Value = d.GetProperty("date").GetString();
            ws2.Cell(r, 2).Value = d.GetProperty("orders").GetInt32();
            ws2.Cell(r, 3).Value = d.GetProperty("activeOrders").GetInt32();
            ws2.Cell(r, 4).Value = d.GetProperty("revenue").GetDecimal();
            ws2.Cell(r, 5).Value = d.GetProperty("cancelled").GetInt32();
            ws2.Cell(r, 6).Value = d.GetProperty("returned").GetInt32();
            r++;
        }
        ws2.Columns().AdjustToContents();

        // 3. Product Profitability
        var ws3 = wb.Worksheets.Add("ربحية المنتجات");
        ws3.RightToLeft = true;
        ws3.Cell("A1").Value = "المنتج"; ws3.Cell("B1").Value = "القطع"; ws3.Cell("C1").Value = "الإيرادات";
        ws3.Cell("D1").Value = "التكلفة"; ws3.Cell("E1").Value = "الربح"; ws3.Cell("F1").Value = "الهامش %";
        ws3.Range("A1:F1").Style.Font.Bold = true;
        r = 2;
        foreach (var p in root.GetProperty("productProfitability").EnumerateArray())
        {
            ws3.Cell(r, 1).Value = p.GetProperty("nameAr").GetString();
            ws3.Cell(r, 2).Value = p.GetProperty("units").GetInt32();
            ws3.Cell(r, 3).Value = p.GetProperty("revenue").GetDecimal();
            ws3.Cell(r, 4).Value = p.GetProperty("cogs").GetDecimal();
            ws3.Cell(r, 5).Value = p.GetProperty("profit").GetDecimal();
            ws3.Cell(r, 6).Value = p.GetProperty("marginPct").GetDouble() + "%";
            r++;
        }
        ws3.Columns().AdjustToContents();

        // 4. Sizes & Colors
        var ws4 = wb.Worksheets.Add("المقاسات والألوان");
        ws4.RightToLeft = true;
        ws4.Cell("A1").Value = "المقاس"; ws4.Cell("B1").Value = "القطع"; ws4.Cell("C1").Value = "النسبة %";
        ws4.Cell("E1").Value = "اللون"; ws4.Cell("F1").Value = "القطع"; ws4.Cell("G1").Value = "النسبة %";
        ws4.Range("A1:G1").Style.Font.Bold = true;
        r = 2;
        foreach (var s in root.GetProperty("topSizes").EnumerateArray())
        {
            ws4.Cell(r, 1).Value = s.GetProperty("size").GetString();
            ws4.Cell(r, 2).Value = s.GetProperty("units").GetInt32();
            ws4.Cell(r, 3).Value = s.GetProperty("pct").GetDouble() + "%";
            r++;
        }
        r = 2;
        foreach (var c in root.GetProperty("topColors").EnumerateArray())
        {
            ws4.Cell(r, 5).Value = c.GetProperty("color").GetString();
            ws4.Cell(r, 6).Value = c.GetProperty("units").GetInt32();
            ws4.Cell(r, 7).Value = c.GetProperty("pct").GetDouble() + "%";
            r++;
        }
        ws4.Columns().AdjustToContents();

        // 5. Governorates
        var ws5 = wb.Worksheets.Add("المحافظات");
        ws5.RightToLeft = true;
        ws5.Cell("A1").Value = "المحافظة"; ws5.Cell("B1").Value = "الطلبات"; ws5.Cell("C1").Value = "الإيرادات"; ws5.Cell("D1").Value = "نسبة المرتجع %";
        ws5.Range("A1:D1").Style.Font.Bold = true;
        r = 2;
        foreach (var g in root.GetProperty("topGovernorates").EnumerateArray())
        {
            ws5.Cell(r, 1).Value = g.GetProperty("name").GetString();
            ws5.Cell(r, 2).Value = g.GetProperty("ordersCount").GetInt32();
            ws5.Cell(r, 3).Value = g.GetProperty("revenue").GetDecimal();
            ws5.Cell(r, 4).Value = g.GetProperty("returnRate").GetDouble() + "%";
            r++;
        }
        ws5.Columns().AdjustToContents();

        // 6. Returns & High-Refusal
        var ws6 = wb.Worksheets.Add("المرتجعات والمخاطر");
        ws6.RightToLeft = true;
        ws6.Cell("A1").Value = "المنتج المرتجع"; ws6.Cell("B1").Value = "المطلوب"; ws6.Cell("C1").Value = "المرتجع"; ws6.Cell("D1").Value = "النسبة %";
        ws6.Range("A1:D1").Style.Font.Bold = true;
        r = 2;
        foreach (var p in root.GetProperty("returnsAnalytics").GetProperty("topReturnedProducts").EnumerateArray())
        {
            ws6.Cell(r, 1).Value = p.GetProperty("nameAr").GetString();
            ws6.Cell(r, 2).Value = p.GetProperty("totalOrdered").GetInt32();
            ws6.Cell(r, 3).Value = p.GetProperty("returnedUnits").GetInt32();
            ws6.Cell(r, 4).Value = p.GetProperty("returnRate").GetDouble() + "%";
            r++;
        }
        ws6.Columns().AdjustToContents();

        // 7. Coupons
        var ws7 = wb.Worksheets.Add("الكوبونات");
        ws7.RightToLeft = true;
        ws7.Cell("A1").Value = "الكود"; ws7.Cell("B1").Value = "الطلبات"; ws7.Cell("C1").Value = "المبيعات"; ws7.Cell("D1").Value = "إجمالي الخصم";
        ws7.Range("A1:D1").Style.Font.Bold = true;
        r = 2;
        foreach (var cp in root.GetProperty("couponPerformance").EnumerateArray())
        {
            ws7.Cell(r, 1).Value = cp.GetProperty("code").GetString();
            ws7.Cell(r, 2).Value = cp.GetProperty("ordersCount").GetInt32();
            ws7.Cell(r, 3).Value = cp.GetProperty("revenue").GetDecimal();
            ws7.Cell(r, 4).Value = cp.GetProperty("totalDiscount").GetDecimal();
            r++;
        }
        ws7.Columns().AdjustToContents();

        using var ms = new System.IO.MemoryStream();
        wb.SaveAs(ms);
        string tag = startDate?.ToString("yyyy-MM-dd") ?? "all";
        return File(ms.ToArray(), "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", $"FullStoreAnalytics_{tag}.xlsx");
    }

    [HttpGet("store-visitors/export")]
    public async Task<IActionResult> GetStoreVisitorsExport(
        [FromServices] IGoogleAnalyticsService ga4Service,
        [FromQuery] DateTime? startDate = null,
        [FromQuery] DateTime? endDate = null)
    {
        var data = await ga4Service.GetStoreVisitorsStatsAsync(startDate, endDate);
        // data is an anonymous object, so we'll serialize/deserialize to a known structure or use reflection.
        var json = System.Text.Json.JsonSerializer.Serialize(data);
        var stats = System.Text.Json.JsonDocument.Parse(json).RootElement;

        using var workbook = new ClosedXML.Excel.XLWorkbook();
        
        // --- Sheet 1: Overview ---
        var ws1 = workbook.Worksheets.Add("نظرة عامة");
        ws1.RightToLeft = true;

        ws1.Range("A1:D1").Merge().Value = "تقرير تحليلات جوجل GA4 الشامل (Overview)";
        ws1.Range("A1:D1").Style.Font.Bold = true;
        ws1.Range("A1:D1").Style.Font.FontSize = 15;
        ws1.Range("A1:D1").Style.Font.FontColor = ClosedXML.Excel.XLColor.White;
        ws1.Range("A1:D1").Style.Fill.BackgroundColor = ClosedXML.Excel.XLColor.FromHtml("#4F46E5");
        ws1.Range("A1:D1").Style.Alignment.Horizontal = ClosedXML.Excel.XLAlignmentHorizontalValues.Center;

        var overviewRows = new (string Label, object Val)[]
        {
            ("الزوار النشطين الآن", stats.GetProperty("activeUsers").GetInt32()),
            ("إجمالي زوار الفترة", stats.GetProperty("totalUsers").GetInt64()),
            ("الزوار الجدد", stats.GetProperty("newUsers").GetInt64()),
            ("إجمالي الجلسات", stats.GetProperty("sessions").GetInt64()),
            ("مشاهدات الصفحات", stats.GetProperty("screenPageViews").GetInt64()),
            ("متوسط الصفحات لكل جلسة", stats.GetProperty("pagesPerSession").GetDouble()),
            ("متوسط مدة الجلسة", stats.GetProperty("sessionDuration").GetString() ?? "00:00"),
            ("معدل التفاعل (Engagement Rate)", stats.GetProperty("engagementRate").GetString() ?? "0%"),
            ("معدل الارتداد (Bounce Rate)", stats.GetProperty("bounceRate").GetString() ?? "0%"),
            ("نسبة الجوال", stats.GetProperty("devices").GetProperty("mobile").GetString() ?? "0%"),
            ("نسبة الكمبيوتر", stats.GetProperty("devices").GetProperty("desktop").GetString() ?? "0%"),
        };
        for (int i = 0; i < overviewRows.Length; i++)
        {
            ws1.Cell(i + 3, 1).Value = overviewRows[i].Label;
            ws1.Cell(i + 3, 2).Value = overviewRows[i].Val?.ToString();
        }
        ws1.Range($"A3:A{overviewRows.Length + 2}").Style.Font.Bold = true;
        ws1.Range($"A3:A{overviewRows.Length + 2}").Style.Fill.BackgroundColor = ClosedXML.Excel.XLColor.FromHtml("#EEF2FF");
        ws1.Columns().AdjustToContents();

        // --- Sheet 2: Daily Trend ---
        var wsTrend = workbook.Worksheets.Add("الترند اليومي");
        wsTrend.RightToLeft = true;
        wsTrend.Cell("A1").Value = "التاريخ";
        wsTrend.Cell("B1").Value = "الزوار";
        wsTrend.Cell("C1").Value = "الجلسات";
        wsTrend.Cell("D1").Value = "مشاهدات الصفحات";
        wsTrend.Range("A1:D1").Style.Font.Bold = true;
        wsTrend.Range("A1:D1").Style.Fill.BackgroundColor = ClosedXML.Excel.XLColor.FromHtml("#0EA5E9");
        wsTrend.Range("A1:D1").Style.Font.FontColor = ClosedXML.Excel.XLColor.White;
        int row = 2;
        foreach (var d in stats.GetProperty("dailyTrend").EnumerateArray())
        {
            wsTrend.Cell(row, 1).Value = d.GetProperty("date").GetString();
            wsTrend.Cell(row, 2).Value = d.GetProperty("users").GetInt64();
            wsTrend.Cell(row, 3).Value = d.GetProperty("sessions").GetInt64();
            wsTrend.Cell(row, 4).Value = d.GetProperty("views").GetInt64();
            row++;
        }
        wsTrend.Columns().AdjustToContents();

        // --- Sheet 3: Top Pages & Products ---
        var ws2 = workbook.Worksheets.Add("الصفحات والمنتجات");
        ws2.RightToLeft = true;
        ws2.Cell("A1").Value = "الصفحة";
        ws2.Cell("B1").Value = "الرابط";
        ws2.Cell("C1").Value = "المشاهدات";
        ws2.Cell("D1").Value = "الزوار";
        ws2.Cell("E1").Value = "متوسط المدة";
        ws2.Cell("F1").Value = "الارتداد";
        ws2.Range("A1:F1").Style.Font.Bold = true;
        ws2.Range("A1:F1").Style.Fill.BackgroundColor = ClosedXML.Excel.XLColor.FromHtml("#D97706");
        ws2.Range("A1:F1").Style.Font.FontColor = ClosedXML.Excel.XLColor.White;

        row = 2;
        foreach (var page in stats.GetProperty("topPages").EnumerateArray())
        {
            ws2.Cell(row, 1).Value = page.GetProperty("title").GetString();
            ws2.Cell(row, 2).Value = page.GetProperty("path").GetString();
            ws2.Cell(row, 3).Value = page.GetProperty("views").GetInt64();
            ws2.Cell(row, 4).Value = page.GetProperty("users").GetInt64();
            ws2.Cell(row, 5).Value = page.GetProperty("avgDuration").GetString();
            ws2.Cell(row, 6).Value = page.GetProperty("bounceRate").GetString();
            row++;
        }

        row += 2;
        ws2.Cell(row, 1).Value = "المنتجات الأكثر مشاهدة";
        ws2.Range(row, 1, row, 5).Merge();
        ws2.Range(row, 1, row, 5).Style.Font.Bold = true;
        ws2.Range(row, 1, row, 5).Style.Fill.BackgroundColor = ClosedXML.Excel.XLColor.FromHtml("#4F46E5");
        ws2.Range(row, 1, row, 5).Style.Font.FontColor = ClosedXML.Excel.XLColor.White;
        row++;
        ws2.Cell(row, 1).Value = "المنتج";
        ws2.Cell(row, 2).Value = "الرابط";
        ws2.Cell(row, 3).Value = "المشاهدات";
        ws2.Cell(row, 4).Value = "الزوار";
        ws2.Cell(row, 5).Value = "الارتداد";
        ws2.Range(row, 1, row, 5).Style.Font.Bold = true;
        row++;
        foreach (var prod in stats.GetProperty("topProducts").EnumerateArray())
        {
            ws2.Cell(row, 1).Value = prod.GetProperty("name").GetString();
            ws2.Cell(row, 2).Value = prod.GetProperty("path").GetString();
            ws2.Cell(row, 3).Value = prod.GetProperty("views").GetInt64();
            ws2.Cell(row, 4).Value = prod.GetProperty("users").GetInt64();
            ws2.Cell(row, 5).Value = prod.GetProperty("bounceRate").GetString();
            row++;
        }
        ws2.Columns().AdjustToContents();

        // --- Sheet 4: Traffic Sources ---
        var wsSrc = workbook.Worksheets.Add("مصادر الزيارات");
        wsSrc.RightToLeft = true;
        wsSrc.Cell("A1").Value = "المصدر";
        wsSrc.Cell("B1").Value = "الزوار";
        wsSrc.Cell("C1").Value = "الجلسات";
        wsSrc.Cell("D1").Value = "النسبة";
        wsSrc.Cell("E1").Value = "معدل التفاعل";
        wsSrc.Range("A1:E1").Style.Font.Bold = true;
        wsSrc.Range("A1:E1").Style.Fill.BackgroundColor = ClosedXML.Excel.XLColor.FromHtml("#10B981");
        wsSrc.Range("A1:E1").Style.Font.FontColor = ClosedXML.Excel.XLColor.White;
        row = 2;
        foreach (var s in stats.GetProperty("trafficSources").EnumerateArray())
        {
            wsSrc.Cell(row, 1).Value = s.GetProperty("name").GetString();
            wsSrc.Cell(row, 2).Value = s.GetProperty("users").GetInt64();
            wsSrc.Cell(row, 3).Value = s.GetProperty("sessions").GetInt64();
            wsSrc.Cell(row, 4).Value = s.GetProperty("percent").GetString();
            wsSrc.Cell(row, 5).Value = s.GetProperty("engagementRate").GetString();
            row++;
        }
        wsSrc.Columns().AdjustToContents();

        // --- Sheet 5: Demographics ---
        var ws3 = workbook.Worksheets.Add("المواقع الجغرافية");
        ws3.RightToLeft = true;
        ws3.Cell("A1").Value = "المدينة";
        ws3.Cell("B1").Value = "الدولة";
        ws3.Cell("C1").Value = "الزوار";
        ws3.Cell("D1").Value = "الجلسات";
        ws3.Cell("E1").Value = "معدل التفاعل";
        ws3.Range("A1:E1").Style.Font.Bold = true;
        ws3.Range("A1:E1").Style.Fill.BackgroundColor = ClosedXML.Excel.XLColor.FromHtml("#8B5CF6");
        ws3.Range("A1:E1").Style.Font.FontColor = ClosedXML.Excel.XLColor.White;
        row = 2;
        foreach (var city in stats.GetProperty("cities").EnumerateArray())
        {
            ws3.Cell(row, 1).Value = city.GetProperty("name").GetString();
            ws3.Cell(row, 2).Value = city.GetProperty("country").GetString();
            ws3.Cell(row, 3).Value = city.GetProperty("users").GetInt64();
            ws3.Cell(row, 4).Value = city.GetProperty("sessions").GetInt64();
            ws3.Cell(row, 5).Value = city.GetProperty("engagementRate").GetString();
            row++;
        }
        ws3.Columns().AdjustToContents();

        // --- Sheet 6: Search Terms ---
        var wsSearch = workbook.Worksheets.Add("البحث الداخلي");
        wsSearch.RightToLeft = true;
        wsSearch.Cell("A1").Value = "كلمة البحث";
        wsSearch.Cell("B1").Value = "عدد مرات البحث";
        wsSearch.Range("A1:B1").Style.Font.Bold = true;
        wsSearch.Range("A1:B1").Style.Fill.BackgroundColor = ClosedXML.Excel.XLColor.FromHtml("#F59E0B");
        wsSearch.Range("A1:B1").Style.Font.FontColor = ClosedXML.Excel.XLColor.White;
        row = 2;
        foreach (var st in stats.GetProperty("searchTerms").EnumerateArray())
        {
            wsSearch.Cell(row, 1).Value = st.GetProperty("term").GetString();
            wsSearch.Cell(row, 2).Value = st.GetProperty("count").GetInt64();
            row++;
        }
        wsSearch.Columns().AdjustToContents();

        using var stream = new System.IO.MemoryStream();
        workbook.SaveAs(stream);
        var content = stream.ToArray();

        string dateStr = startDate?.ToString("yyyy-MM-dd") ?? "30days";
        return File(content, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", $"StoreAnalytics_GA4_{dateStr}.xlsx");
    }

    private static decimal GrowthPct(decimal current, decimal previous) =>
        previous == 0 ? (current > 0 ? 100 : 0) :
        Math.Round((current - previous) / previous * 100, 1);
}

