using System.Security.Claims;
using Sportive.API.Attributes;
using Sportive.API.Utils;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Sportive.API.Data;
using Sportive.API.DTOs;
using Sportive.API.Interfaces;
using Sportive.API.Models;
using Sportive.API.Services;

using System;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Hangfire;
using Microsoft.Extensions.Caching.Memory;
using Sportive.API.Extensions;

namespace Sportive.API.Controllers;
using Microsoft.AspNetCore.SignalR;
using Sportive.API.Hubs;
using Sportive.API.Interfaces;

[ApiController]
[Route("api/[controller]")]
[Authorize]
public class OrdersController : ControllerBase
{
    private readonly IOrderService _orderService;
    private readonly IPdfService _pdfService;
    private readonly AppDbContext _db;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<OrdersController> _logger;
    private readonly IAuditService _audit;
    private readonly ITranslator _translator;
    private readonly IMemoryCache _cache;
    private readonly IHubContext<NotificationHub> _hubContext;
    private readonly ITenantContext _tenantContext;
    private readonly Sportive.API.Services.Loyalty.ILoyaltyService _loyaltyService;
    private readonly ICustomerService _customerService;
    private static readonly HttpClient _bostaHttpClient = new HttpClient(new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(15)
    })
    {
        Timeout = TimeSpan.FromSeconds(3)
    };

    public OrdersController(
        IOrderService orderService, 
        IPdfService pdfService, 
        AppDbContext db, 
        IServiceScopeFactory scopeFactory, 
        ILogger<OrdersController> logger, 
        IAuditService audit, 
        ITranslator translator, 
        IMemoryCache cache, 
        IHubContext<NotificationHub> hubContext, 
        ITenantContext tenantContext,
        Sportive.API.Services.Loyalty.ILoyaltyService loyaltyService,
        ICustomerService customerService)
    {
        _orderService = orderService;
        _pdfService   = pdfService;
        _db           = db;
        _scopeFactory = scopeFactory;
        _logger       = logger;
        _audit        = audit;
        _translator   = translator;
        _cache        = cache;
        _hubContext   = hubContext;
        _tenantContext = tenantContext;
        _loyaltyService = loyaltyService;
        _customerService = customerService;
    }

    [HttpGet]
    [RequirePermission(ModuleKeys.Orders + "," + ModuleKeys.OrdersMain + "," + ModuleKeys.OnlineStore + "," + ModuleKeys.OnlineOrders)]
    [AllowPosAccess]
    public async Task<ActionResult<PaginatedResult<OrderSummaryDto>>> GetOrders(
        [FromQuery] int page = 1, [FromQuery] int pageSize = 12,
        [FromQuery] OrderStatus? status = null, [FromQuery] string? search = null,
        [FromQuery] int? customerId = null, [FromQuery] DateTime? fromDate = null,
        [FromQuery] DateTime? toDate = null, [FromQuery] string? salesPersonId = null,
        [FromQuery] OrderSource? source = null, [FromQuery] PaymentMethod? paymentMethod = null,
        [FromQuery] string? orderBy = null, [FromQuery] bool descending = false,
        [FromQuery] int? branchId = null, [FromQuery] int? warehouseId = null,
        [FromQuery] FulfillmentType? fulfillmentType = null)
    {
        pageSize = Math.Clamp(pageSize, 1, 10000);

        bool canViewAll = await User.HasViewAllBranchesAsync(HttpContext);
        int? isolatedBranchId = canViewAll ? branchId : User.GetBranchId();

        var result = await _orderService.GetOrdersAsync(page, pageSize, status, search, customerId, fromDate, toDate, salesPersonId, source, paymentMethod, orderBy, descending, isolatedBranchId, warehouseId, fulfillmentType);
        return Ok(result);
    }

    [HttpPost("online-query")]
    [RequirePermission(ModuleKeys.Orders + "," + ModuleKeys.OrdersMain + "," + ModuleKeys.OnlineStore + "," + ModuleKeys.OnlineOrders)]
    [AllowPosAccess]
    public async Task<ActionResult<PaginatedResult<OrderSummaryDto>>> QueryOnlineStoreOrders([FromBody] OnlineOrderQueryRequest request)
    {
        request ??= new OnlineOrderQueryRequest();
        bool canViewAll = await User.HasViewAllBranchesAsync(HttpContext);
        int? isolatedBranchId = canViewAll ? request.BranchId : User.GetBranchId();

        var result = await _orderService.QueryOnlineStoreOrdersAsync(request, isolatedBranchId);
        return Ok(result);
    }

    [HttpPost("online-dashboard-summary")]
    [RequirePermission(ModuleKeys.Orders + "," + ModuleKeys.OrdersMain + "," + ModuleKeys.OnlineStore + "," + ModuleKeys.OnlineOrders)]
    [AllowPosAccess]
    public async Task<ActionResult<OnlineStoreDashboardSummaryDto>> GetOnlineStoreDashboardSummary([FromBody] OnlineOrderQueryRequest request)
    {
        request ??= new OnlineOrderQueryRequest();
        bool canViewAll = await User.HasViewAllBranchesAsync(HttpContext);
        int? isolatedBranchId = canViewAll ? request.BranchId : User.GetBranchId();

        var result = await _orderService.GetOnlineStoreDashboardSummaryAsync(request, isolatedBranchId);
        return Ok(result);
    }

    [HttpPost("online-filter-facets")]
    [RequirePermission(ModuleKeys.Orders + "," + ModuleKeys.OrdersMain + "," + ModuleKeys.OnlineStore + "," + ModuleKeys.OnlineOrders)]
    [AllowPosAccess]
    public async Task<ActionResult<OnlineOrderFacetResponse>> GetOnlineStoreFilterFacets([FromBody] OnlineOrderFacetRequest request)
    {
        request ??= new OnlineOrderFacetRequest();
        request.Filter ??= new OnlineOrderQueryRequest();
        bool canViewAll = await User.HasViewAllBranchesAsync(HttpContext);
        int? isolatedBranchId = canViewAll ? request.Filter.BranchId : User.GetBranchId();

        var result = await _orderService.GetOnlineStoreFilterFacetsAsync(request, isolatedBranchId);
        return Ok(result);
    }

    [HttpGet("store-pickups")]
    [AllowPosAccess]
    public async Task<ActionResult<List<StorePickupOrderDto>>> GetStorePickupOrders(
        [FromQuery] string? status = null,
        [FromQuery] string? search = null)
    {
        var query = _db.Orders
            .AsSplitQuery()
            .Include(o => o.Customer)
            .Include(o => o.Branch)
            .Include(o => o.Items)
                .ThenInclude(i => i.Product)
                    .ThenInclude(p => p!.Images)
            .Include(o => o.Items)
                .ThenInclude(i => i.ProductVariant)
            .Where(o => o.Source == OrderSource.Website && 
                        !o.OrderNumber.StartsWith("POS") &&
                        (o.FulfillmentType == FulfillmentType.Pickup || 
                         (o.CustomerNotes != null && o.CustomerNotes.Contains("استلام من الفرع"))))
            .AsNoTracking();

        if (!string.IsNullOrEmpty(status))
        {
            if (status.Equals("ready", StringComparison.OrdinalIgnoreCase))
            {
                query = query.Where(o => o.Status == OrderStatus.ReadyForPickup);
            }
            else if (status.Equals("delivered", StringComparison.OrdinalIgnoreCase))
            {
                query = query.Where(o => o.Status == OrderStatus.Delivered);
            }
            else if (!status.Equals("all", StringComparison.OrdinalIgnoreCase) && Enum.TryParse<OrderStatus>(status, true, out var parsedStatus))
            {
                query = query.Where(o => o.Status == parsedStatus);
            }
        }
        else
        {
            query = query.Where(o => o.Status == OrderStatus.ReadyForPickup || o.Status == OrderStatus.Processing || o.Status == OrderStatus.Confirmed);
        }

        if (!string.IsNullOrEmpty(search))
        {
            search = search.Trim().TrimStart('#').Trim();
            var isNumeric = int.TryParse(search, out var numId);
            var matchingCustomerIds = await _customerService.SearchCustomerIdsAsync(search);
            if (matchingCustomerIds.Count > 0)
            {
                query = query.Where(o => o.OrderNumber.Contains(search) || 
                                         (isNumeric && o.Id == numId) ||
                                         (o.Customer != null && o.Customer.FullName.Contains(search)) || 
                                         matchingCustomerIds.Contains(o.CustomerId));
            }
            else
            {
                query = query.Where(o => o.OrderNumber.Contains(search) || 
                                         (isNumeric && o.Id == numId) ||
                                         (o.Customer != null && o.Customer.FullName.Contains(search)));
            }
        }

        var orders = await query
            .OrderByDescending(o => o.CreatedAt)
            .Take(60)
            .ToListAsync();

        var dtos = orders.Select(o => new StorePickupOrderDto(
            o.Id,
            o.OrderNumber,
            o.Customer != null ? o.Customer.FullName : "عميل موقع",
            o.Customer != null ? (o.Customer.Phone ?? "") : "",
            o.Status.ToString(),
            o.FulfillmentType.ToString(),
            o.PaymentMethod.ToString(),
            o.PaymentStatus.ToString(),
            o.TotalAmount,
            o.PaidAmount,
            o.CreatedAt,
            o.PickupScheduledAt,
            o.CustomerNotes,
            o.Branch != null ? o.Branch.Name : "المسله",
            o.Items.Select(i => new StorePickupItemDto(
                i.Id,
                !string.IsNullOrEmpty(i.ProductNameAr) ? i.ProductNameAr : (!string.IsNullOrEmpty(i.ProductNameEn) ? i.ProductNameEn : (i.Product != null ? (i.Product.NameAr ?? i.Product.NameEn ?? "صنف") : "صنف")),
                i.SKU,
                i.Size ?? i.ProductVariant?.Size,
                i.Color ?? i.ProductVariant?.ColorAr ?? i.ProductVariant?.Color,
                i.Quantity,
                i.UnitPrice,
                i.TotalPrice > 0 ? i.TotalPrice : (i.UnitPrice * i.Quantity),
                i.ProductVariant?.ImageUrl ?? i.Product?.Images?.FirstOrDefault()?.ImageUrl
            )).ToList(),
            o.Customer != null ? o.Customer.SecondaryPhone : null
        )).ToList();

        return Ok(dtos);
    }

    private static bool _returnedBarcodeTableEnsured = false;

    private async Task EnsureReturnedBarcodeTableAsync()
    {
        if (_returnedBarcodeTableEnsured) return;
        try
        {
            await _db.Database.ExecuteSqlRawAsync(@"
                CREATE TABLE IF NOT EXISTS ReturnedBarcodePrints (
                    OrderItemId INT NOT NULL PRIMARY KEY,
                    OrderId INT NOT NULL,
                    PrintedAt DATETIME NOT NULL
                );");
            _returnedBarcodeTableEnsured = true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not ensure ReturnedBarcodePrints table.");
        }
    }

    [HttpGet("returned-barcode-items")]
    [RequirePermission(ModuleKeys.Orders + "," + ModuleKeys.OrdersMain + "," + ModuleKeys.OnlineStore + "," + ModuleKeys.OnlineOrders + "," + ModuleKeys.Barcode)]
    [AllowPosAccess]
    public async Task<IActionResult> GetReturnedBarcodeItems()
    {
        await EnsureReturnedBarcodeTableAsync();

        var printedIds = new HashSet<int>();
        try
        {
            var rawIds = await _db.Database
                .SqlQueryRaw<int>("SELECT OrderItemId AS Value FROM ReturnedBarcodePrints")
                .ToListAsync();
            printedIds = rawIds.ToHashSet();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to read ReturnedBarcodePrints");
        }

        var ordersQuery = _db.Orders
            .AsSplitQuery()
            .AsNoTracking()
            .Include(o => o.Customer)
            .Include(o => o.Items)
                .ThenInclude(i => i.Product)
                    .ThenInclude(p => p!.Images)
            .Include(o => o.Items)
                .ThenInclude(i => i.ProductVariant)
            .Where(o => o.Source == OrderSource.Website &&
                        !o.OrderNumber.StartsWith("POS") &&
                        !o.OrderNumber.EndsWith("-RTN") &&
                        (o.Status == OrderStatus.Returned || o.Status == OrderStatus.PartiallyReturned));

        // Filter out orders whose items are all already printed at SQL level to avoid loading hundreds of historical orders into RAM
        if (printedIds.Count > 0)
        {
            ordersQuery = ordersQuery.Where(o => o.Items.Any(i => !printedIds.Contains(i.Id)));
        }

        var orders = await ordersQuery
            .OrderByDescending(o => o.UpdatedAt ?? o.CreatedAt)
            .Take(200)
            .ToListAsync();

        var result = new List<object>();

        foreach (var o in orders)
        {
            if (o.Items == null || o.Items.Count == 0) continue;

            bool hasExplicitPartialQty = o.Items.Any(x => x.ReturnedQuantity > 0);

            foreach (var i in o.Items)
            {
                if (printedIds.Contains(i.Id)) continue;

                int retQty = 0;
                if (o.Status == OrderStatus.PartiallyReturned)
                {
                    if (hasExplicitPartialQty)
                    {
                        if (i.ReturnedQuantity <= 0) continue;
                        retQty = i.ReturnedQuantity;
                    }
                    else
                    {
                        retQty = i.Quantity;
                    }
                }
                else
                {
                    retQty = i.ReturnedQuantity > 0 ? i.ReturnedQuantity : i.Quantity;
                }

                if (retQty <= 0) continue;

                var product = i.Product;
                var variant = i.ProductVariant;
                var sku = !string.IsNullOrWhiteSpace(product?.SKU) ? product!.SKU : (i.SKU ?? "");

                decimal origBase = product != null ? product.Price : i.UnitPrice;
                decimal itemBase = product != null
                    ? ((product.DiscountPrice.HasValue && product.DiscountPrice.Value > 0) ? product.DiscountPrice.Value : product.Price)
                    : i.UnitPrice;

                decimal origOnline = product != null
                    ? ((product.OnlinePrice.HasValue && product.OnlinePrice.Value > 0) ? product.OnlinePrice.Value : product.Price)
                    : i.UnitPrice;
                decimal itemOnline = product != null
                    ? ((product.OnlineDiscountPrice.HasValue && product.OnlineDiscountPrice.Value > 0) ? product.OnlineDiscountPrice.Value : origOnline)
                    : i.UnitPrice;

                decimal adj = variant?.PriceAdjustment ?? 0m;
                decimal onlineAdj = variant?.OnlinePriceAdjustment ?? adj;

                var size = !string.IsNullOrWhiteSpace(i.Size) ? i.Size : variant?.Size;
                var color = !string.IsNullOrWhiteSpace(i.Color) ? i.Color : (variant?.ColorAr ?? variant?.Color);

                var productNameAr = !string.IsNullOrWhiteSpace(product?.NameAr)
                    ? product!.NameAr
                    : (!string.IsNullOrWhiteSpace(i.ProductNameAr) ? i.ProductNameAr : (i.ProductNameEn ?? "منتج"));
                var productNameEn = !string.IsNullOrWhiteSpace(product?.NameEn)
                    ? product!.NameEn
                    : (!string.IsNullOrWhiteSpace(i.ProductNameEn) ? i.ProductNameEn : productNameAr);

                var imageUrl = variant?.ImageUrl
                    ?? product?.Images?.FirstOrDefault(img => img.IsMain)?.ImageUrl
                    ?? product?.Images?.FirstOrDefault()?.ImageUrl;

                result.Add(new
                {
                    orderItemId = i.Id,
                    orderId = o.Id,
                    orderNumber = o.OrderNumber,
                    orderStatus = o.Status.ToString(),
                    customerName = o.Customer != null ? o.Customer.FullName : "عميل موقع",
                    customerPhone = o.Customer != null ? (o.Customer.Phone ?? "") : "",
                    createdAt = o.CreatedAt,
                    returnedAt = o.UpdatedAt ?? o.CreatedAt,
                    productId = i.ProductId,
                    productVariantId = i.ProductVariantId,
                    productNameAr,
                    productNameEn,
                    sku,
                    code = sku,
                    size,
                    color,
                    returnedQuantity = retQty,
                    orderQuantity = i.Quantity,
                    unitPrice = i.UnitPrice,
                    price = itemBase + adj,
                    originalPrice = origBase + adj,
                    onlinePrice = itemOnline + onlineAdj,
                    originalOnlinePrice = origOnline + onlineAdj,
                    imageUrl
                });
            }
        }

        return Ok(result);
    }

    [HttpPost("returned-barcode-items/mark-printed")]
    [RequirePermission(ModuleKeys.Orders + "," + ModuleKeys.OrdersMain + "," + ModuleKeys.OnlineStore + "," + ModuleKeys.OnlineOrders + "," + ModuleKeys.Barcode)]
    [AllowPosAccess]
    public async Task<IActionResult> MarkReturnedBarcodeItemsPrinted([FromBody] MarkReturnedBarcodeItemsPrintedDto dto)
    {
        if (dto?.OrderItemIds == null || dto.OrderItemIds.Count == 0)
            return Ok(new { success = true, count = 0 });

        await EnsureReturnedBarcodeTableAsync();

        var now = TimeHelper.GetEgyptTime();
        int count = 0;
        foreach (var itemId in dto.OrderItemIds.Where(id => id > 0).Distinct())
        {
            try
            {
                await _db.Database.ExecuteSqlInterpolatedAsync(
                    $"INSERT IGNORE INTO ReturnedBarcodePrints (OrderItemId, OrderId, PrintedAt) VALUES ({itemId}, 0, {now})");
                count++;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to mark OrderItemId {ItemId} as printed", itemId);
            }
        }

        return Ok(new { success = true, count });
    }

    [HttpGet("{id:int}")]
    public async Task<ActionResult<OrderDetailDto>> GetOrder(int id)
    {
        var order = await _orderService.GetOrderByIdAsync(id);
        if (order == null) return NotFound();

        if (!await IsOwnerOrStaffAsync(order.Customer.Id))
            return Forbid();

        return Ok(order);
    }

    [RequirePermission(ModuleKeys.Orders, requireEdit: true)]
    [HttpPost("{orderId}/items/{itemId}/mark-review-requested")]
    public async Task<IActionResult> MarkReviewRequested(int orderId, int itemId)
    {
        var result = await _orderService.MarkReviewRequestedAsync(orderId, itemId);
        if (!result) return NotFound();
        return Ok();
    }

    [RequirePermission(ModuleKeys.Orders, requireEdit: true)]
    [HttpPost("{id}/mark-review-requested")]
    public async Task<IActionResult> MarkOrderReviewRequested(int id)
    {
        var order = await _db.Orders.FirstOrDefaultAsync(o => o.Id == id);
        if (order == null) return NotFound();

        order.HasReviewRequested = true;
        order.ReviewRequestedAt = DateTime.UtcNow;

        var items = await _db.OrderItems.Where(i => i.OrderId == id).ToListAsync();
        foreach (var item in items)
        {
            item.ReviewRequested = true;
        }

        await _db.SaveChangesAsync();
        return Ok(new { success = true, hasReviewRequested = true });
    }

    [HttpGet("my")]
    public async Task<ActionResult<PaginatedResult<OrderSummaryDto>>> GetMyOrders([FromQuery] int page = 1, [FromQuery] int pageSize = 10)
    {
        var customerIdStr = User.FindFirst("CustomerId")?.Value;
        if (string.IsNullOrEmpty(customerIdStr)) return BadRequest(_translator.Get("Orders.NoCustomerProfile"));
        
        var result = await _orderService.GetCustomerOrdersAsync(int.Parse(customerIdStr), page, pageSize);
        return Ok(result);
    }
    
    private async Task<bool> IsOwnerOrStaffAsync(int customerId)
    {
        if (User.IsInRole("SuperAdmin") || User.IsInRole("Admin") || User.IsInRole("Manager") || User.IsInRole("Staff") || User.IsInRole("Cashier"))
            return true;

        var userId = User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        if (!string.IsNullOrEmpty(userId))
        {
            var permissionService = HttpContext.RequestServices.GetRequiredService<IPermissionService>();
            if (await permissionService.HasPosAccessAsync(userId))
                return true;

            if (await permissionService.CanViewAsync(userId, new[] { ModuleKeys.Orders, ModuleKeys.OrdersMain, ModuleKeys.OnlineStore, ModuleKeys.OnlineOrders }))
                return true;
        }

        var currentCustomerId = User.FindFirst("CustomerId")?.Value;
        return currentCustomerId != null && int.Parse(currentCustomerId) == customerId;
    }

    [HttpPost]
    [AllowAnonymous]
    public async Task<ActionResult<OrderDetailDto>> CreateOrder([FromBody] CreateOrderDto dto, [FromQuery] int? customerId = null)
    {
        var claimCustomerIdStr = User.FindFirst("CustomerId")?.Value;
        bool isStaffCaller =
            User.IsInRole("Admin") ||
            User.IsInRole("Staff") ||
            User.IsInRole("Cashier") ||
            User.IsInRole("Manager") ||
            User.IsInRole("SuperAdmin") ||
            User.HasClaim(c => c.Type == "Permission");
        bool hasExplicitGuestInfo = !string.IsNullOrWhiteSpace(dto.CustomerPhone) && !string.IsNullOrWhiteSpace(dto.CustomerName);

        int? finalCustomerId = null;
        if (isStaffCaller || customerId.HasValue || hasExplicitGuestInfo)
        {
            // Staff creating an order on behalf of a customer (or explicit customerId / guest info):
            // Never overwrite with the logged-in staff user's own CustomerId JWT claim.
            finalCustomerId = customerId;
        }
        else if (!string.IsNullOrEmpty(claimCustomerIdStr) && int.TryParse(claimCustomerIdStr, out var parsedId))
        {
            finalCustomerId = parsedId;
        }

        var order = await _orderService.CreateOrderAsync(finalCustomerId, dto);
        
        if (order.IsDuplicate)
        {
            _logger.LogInformation("Idempotency Guard: Order #{OrderNumber} is an existing duplicate request. Returning without re-triggering print or messaging events.", order.OrderNumber);
            return Ok(order);
        }
        
        try 
        { 
            string auditUserId = User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "";
            string auditUserName = User.FindFirstValue(ClaimTypes.Name) ?? "";
            if (string.IsNullOrEmpty(auditUserId))
            {
                if (order.Customer != null)
                {
                    auditUserName = $"{order.Customer.FullName} ({order.Customer.Phone})";
                    auditUserId = $"Guest-{order.Customer.Id}";
                }
                else
                {
                    auditUserName = "Guest Customer";
                    auditUserId = "Guest";
                }
            }
            await _audit.LogAsync("CreateOrder", "Order", order.Id.ToString(), $"Created new order #{order.OrderNumber} (Online)", auditUserId, auditUserName); 
        } 
        catch { }

        // Trigger Auto-Print Notification to Admins
        try
        {
            if (order.Source != "POS" && order.Source != "1")
            {
                var prefix = _tenantContext.CurrentTenant?.Slug?.ToLowerInvariant() ?? "global";
                await _hubContext.Clients.Group($"{prefix}_All").SendAsync("ReceiveNewOrderToPrint", order.Id);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to send SignalR print notification for order {OrderId}", order.Id);
        }

        // ⚡ Run CAPI and WhatsApp in background to keep CreateOrder HTTP request lightning-fast (< 500ms)
        var orderId = order.Id;
        var clientIp = GetClientIpAddress();
        var clientUa = Request.Headers["User-Agent"].ToString();
        var clientReferer = Request.Headers["Referer"].ToString();
        var clientFbp = dto.Fbp ?? Request.Cookies["_fbp"];
        var clientFbc = dto.Fbc ?? Request.Cookies["_fbc"];

        _ = Task.Run(async () =>
        {
            try
            {
                using var scope = _scopeFactory.CreateScope();
                var scopedDb = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var capi = scope.ServiceProvider.GetService<IFacebookCapiService>();
                var waService = scope.ServiceProvider.GetService<IWaMeService>();
                var waApi = scope.ServiceProvider.GetService<IWhatsAppApiService>();

                var fullOrder = await scopedDb.Orders
                    .AsNoTracking()
                    .Include(o => o.Customer)
                    .Include(o => o.Items)
                    .FirstOrDefaultAsync(o => o.Id == orderId);

                if (fullOrder == null) return;

                // 1. Facebook CAPI Event
                if (capi != null)
                {
                    try
                    {
                        await capi.SendPurchaseEventAsync(fullOrder, clientIp, clientUa, clientFbp, clientFbc, clientReferer);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Background CAPI invoke failed for order {OrderId}", orderId);
                    }
                }

                // WhatsApp confirmation is handled centrally in OrderService.SendOrderNotificationsAsync
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Background post-order tasks failed for order {OrderId}", orderId);
            }
        });

        return CreatedAtAction(nameof(GetOrder), new { id = order.Id }, order);
    }

    [HttpPost("recalculate-guest-shipping")]
    [RequirePermission(ModuleKeys.Orders)]
    public async Task<IActionResult> RecalculateGuestShipping()
    {
        var cutoffDate = Utils.TimeHelper.GetEgyptTime().AddDays(-2);
        var orders = await _db.Orders
            .Include(o => o.DeliveryAddress)
            .Where(o => o.Source == OrderSource.Website 
                     && o.FulfillmentType == FulfillmentType.Delivery 
                     && o.DeliveryAddressId != null
                     && o.CreatedAt >= cutoffDate)
            .ToListAsync();

        var zones = await _db.ShippingZones.Where(z => z.IsActive).ToListAsync();
        var store = await _db.StoreInfo.FirstOrDefaultAsync();

        int updatedCount = 0;
        foreach (var order in orders)
        {
            if (order.DeliveryAddress != null && !string.IsNullOrEmpty(order.DeliveryAddress.City))
            {
                var city = order.DeliveryAddress.City.Trim().ToLower();
                var districtStr = !string.IsNullOrWhiteSpace(order.DeliveryAddress.District)
                    ? $"{city} - {order.DeliveryAddress.District.Trim().ToLower()}"
                    : city;

                // Same matching as order creation: exact district first, then governorate
                var matched = zones.FirstOrDefault(z => z.Governorates.ToLower().Split(',').Any(g => g.Trim() == districtStr))
                           ?? zones.FirstOrDefault(z => z.Governorates.ToLower().Split(',').Any(g => g.Trim() == city));
                
                decimal fee = matched?.Fee ?? store?.FixedDeliveryFee ?? 50;
                decimal? threshold = (matched?.FreeThreshold.HasValue == true && matched.FreeThreshold.Value > 0)
                    ? matched.FreeThreshold.Value
                    : (store?.FreeDeliveryAt ?? 2000);
                
                // Free shipping threshold is evaluated on the net items total AFTER all discounts
                decimal effectiveSub = Math.Max(0, order.SubTotal - order.DiscountAmount - order.TemporalDiscount - order.LoyaltyDiscountAmount);
                decimal correctFee = (threshold.HasValue && threshold.Value > 0 && effectiveSub >= threshold.Value) ? 0 : fee;
                if (correctFee != order.DeliveryFee)
                {
                    order.DeliveryFee = correctFee;
                    order.TotalAmount = Math.Max(0, order.SubTotal + order.DeliveryFee - order.DiscountAmount - order.TemporalDiscount - order.LoyaltyDiscountAmount);
                    updatedCount++;
                }
            }
        }

        if (updatedCount > 0)
        {
            await _db.SaveChangesAsync();
        }

        return Ok(new { message = $"Successfully updated {updatedCount} orders.", updatedCount });
    }

    [HttpPost("pos")]
    [RequirePermission(ModuleKeys.Orders)]
    [AllowPosAccess]
    public async Task<ActionResult<OrderDetailDto>> CreatePosOrder([FromBody] CreatePOSOrderDto posDto)
    {
        if (posDto == null || posDto.Items == null || !posDto.Items.Any())
            return BadRequest(_translator.Get("Orders.MinOneItem"));

        // ✅ Discount Limit Validation
        var cashierIdForValidation = posDto.PosEmployeeId ?? User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        if (!string.IsNullOrEmpty(cashierIdForValidation) && posDto.DiscountAmount > 0)
        {
            var cashierUser = await _db.Users.FindAsync(cashierIdForValidation);
            if (cashierUser != null)
            {
                var roleIds = await _db.UserRoles.Where(ur => ur.UserId == cashierIdForValidation).Select(ur => ur.RoleId).ToListAsync();
                var isSuper = await _db.Roles.AnyAsync(r => roleIds.Contains(r.Id) && (r.Name == AppRoles.SuperAdmin || r.Name == AppRoles.Admin || r.Name == AppRoles.Manager));
                if (!isSuper)
                {
                    decimal maxPercentage = cashierUser.MaxDiscountPercentage ?? 100;
                    decimal maxAmount = cashierUser.MaxDiscountAmount ?? 999999;
                    
                    var discountPercentage = posDto.Subtotal > 0 ? (posDto.DiscountAmount / posDto.Subtotal) * 100 : 0;
                    
                    if (posDto.DiscountAmount > maxAmount)
                        return BadRequest($"عفواً، لا يمكنك منح خصم إضافي يتجاوز {maxAmount} {(_db.StoreInfo.FirstOrDefault()?.CurrencySymbol ?? "EGP")}.");
                        
                    if (discountPercentage > maxPercentage)
                        return BadRequest($"عفواً، لا يمكنك منح خصم إضافي يتجاوز النسبة المسموحة {maxPercentage}%.");
                }
            }
        }

        // ✅ Strong Idempotency: التحقق من وجود الطلب بمفتاح الأوفلاين الفريد لمنع تكرار المزامنة نهائياً
        if (!string.IsNullOrEmpty(posDto.OfflineRef))
        {
            var existingOrder = await _db.Orders
                .FirstOrDefaultAsync(o => (o.AdminNotes != null && o.AdminNotes.Contains($"[OfflineRef: {posDto.OfflineRef}]")) ||
                                          (o.CustomerNotes != null && o.CustomerNotes.Contains($"[OfflineRef: {posDto.OfflineRef}]")));
            if (existingOrder != null)
            {
                _logger.LogWarning("[Idempotency] Order with OfflineRef {OfflineRef} already exists. Returning existing order {OrderId}", posDto.OfflineRef, existingOrder.Id);
                var orderDetail = await _orderService.GetOrderByIdAsync(existingOrder.Id);
                return Ok(orderDetail);
            }
        }

        // ✅ Idempotency Guard (Short-term cache): منع تكرار الطلب خلال 10 ثواني من نفس الكاشير بنفس الإجمالي ونفس الأصناف
        // إذا كان الطلب قادماً من الأوفلاين بمفتاح OfflineRef فريد، يُربط الكاش بالمفتاح الأوفلاين لمنع حظر الفواتير المتشابهة أثناء المزامنة
        var cashierId = posDto.PosEmployeeId ?? User.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? "anonymous";
        var itemsKey  = string.Join("|", posDto.Items.Select(i => $"{i.ProductId}:{i.ProductVariantId}:{i.Quantity}").OrderBy(x => x));
        var idempotencyKey = string.IsNullOrEmpty(posDto.OfflineRef)
            ? $"pos_order:{cashierId}:{posDto.TotalAmount}:{posDto.CustomerId}:{itemsKey}"
            : $"pos_order_off:{posDto.OfflineRef}";

        if (_cache.TryGetValue(idempotencyKey, out _))
        {
            _logger.LogWarning("[Idempotency] Duplicate POS order blocked for cashier={Cashier} total={Total} offlineRef={OfflineRef}", cashierId, posDto.TotalAmount, posDto.OfflineRef);
            return Conflict(_translator.Get("Orders.DuplicateOrderBlocked") ?? "تم حجب طلب مكرر. الفاتورة السابقة تمت بنجاح.");
        }

        // تسجيل المفتاح لمدة 10 ثواني لمنع التكرار
        _cache.Set(idempotencyKey, true, TimeSpan.FromSeconds(10));

        var systemNote = string.IsNullOrEmpty(posDto.OfflineRef)
            ? "POS Sale"
            : $"POS Sale [OfflineRef: {posDto.OfflineRef}]";

        var combinedAdminNote = string.IsNullOrWhiteSpace(posDto.Note)
            ? systemNote
            : $"{systemNote} - {posDto.Note.Trim()}";

        var dto = new CreateOrderDto(
            FulfillmentType: FulfillmentType.Pickup,
            PaymentMethod: (PaymentMethod)posDto.PaymentMethod,
            DeliveryAddressId: null,
            PickupScheduledAt: null,
            CustomerNotes: null,
            CouponCode: posDto.CouponCode,
            SalesPersonId: posDto.PosEmployeeId ?? User.FindFirst(ClaimTypes.NameIdentifier)?.Value,
            Source: (OrderSource)posDto.OrderSource,
            Items: posDto.Items.Select(i => new CreateOrderItemDto(i.ProductId, i.ProductVariantId, i.Quantity, i.UnitPrice, i.TotalPrice, i.HasTax, i.VatRate, i.Size, i.Color)).ToList(),
            CustomerPhone: posDto.CustomerPhone,
            CustomerName: posDto.CustomerName,
            Note: combinedAdminNote,
            DiscountAmount: posDto.DiscountAmount,
            TemporalDiscount: posDto.TemporalDiscount,
            SubTotal: posDto.Subtotal,
            Payments: posDto.Payments,
            PaidAmount: posDto.PaidAmount,
            AttachmentUrl: posDto.AttachmentUrl,
            AttachmentPublicId: posDto.AttachmentPublicId,
            BranchId: User.GetBranchId() ?? posDto.BranchId,
            WarehouseId: User.GetWarehouseId() ?? posDto.WarehouseId,
            LoyaltyPointsToRedeem: posDto.LoyaltyPointsToRedeem,
            LoyaltyDiscountAmount: posDto.LoyaltyDiscountAmount
        );

        var order = await _orderService.CreateOrderAsync(posDto.CustomerId, dto);
        if (order == null) return StatusCode(500, _translator.Get("Orders.CreationFailed"));
        
        // ✅ Process Loyalty Points (Redemption & Earning)
        decimal earnedLoyaltyPoints = 0;
        decimal currentLoyaltyBalance = 0;
        if (posDto.CustomerId.HasValue)
        {
            try
            {
                if (posDto.LoyaltyPointsToRedeem.HasValue && posDto.LoyaltyPointsToRedeem.Value > 0)
                {
                    await _loyaltyService.ProcessOrderRedemptionAsync(
                        order.Id,
                        posDto.CustomerId.Value,
                        posDto.LoyaltyPointsToRedeem.Value,
                        posDto.LoyaltyDiscountAmount ?? 0,
                        order.OrderNumber
                    );
                }

                // ✅ Do not award loyalty points for Credit (آجل) or CostPrice (سعر التكلفة) orders
                bool isCreditOrCost = posDto.PaymentMethod == PaymentMethod.Credit ||
                                      posDto.PaymentMethod == PaymentMethod.CostPrice ||
                                      string.Equals(order.PaymentMethod, nameof(PaymentMethod.Credit), StringComparison.OrdinalIgnoreCase) ||
                                      string.Equals(order.PaymentMethod, nameof(PaymentMethod.CostPrice), StringComparison.OrdinalIgnoreCase) ||
                                      (order.AdminNotes != null && order.AdminNotes.Contains("[CostSale]"));

                decimal eligibleLoyaltyAmount = 0;
                if (!isCreditOrCost)
                {
                    if (posDto.PaymentMethod == PaymentMethod.Mixed ||
                        string.Equals(order.PaymentMethod, nameof(PaymentMethod.Mixed), StringComparison.OrdinalIgnoreCase))
                    {
                        // In mixed payments, only the collected cash portion earns loyalty points
                        eligibleLoyaltyAmount = Math.Max(0, Math.Min(order.PaidAmount, order.TotalAmount));
                    }
                    else
                    {
                        eligibleLoyaltyAmount = order.TotalAmount;
                    }
                }

                if (eligibleLoyaltyAmount > 0)
                {
                    var (pts, _) = await _loyaltyService.ProcessOrderEarnedPointsAsync(
                        order.Id,
                        posDto.CustomerId.Value,
                        eligibleLoyaltyAmount,
                        order.OrderNumber
                    );
                    earnedLoyaltyPoints = pts;
                }

                var cust = await _db.Customers.FindAsync(posDto.CustomerId.Value);
                currentLoyaltyBalance = cust?.LoyaltyPointsBalance ?? 0;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Non-critical error processing loyalty for POS order {OrderId}", order.Id);
            }
        }

        order = order with
        {
            LoyaltyPointsRedeemed = posDto.LoyaltyPointsToRedeem ?? 0,
            LoyaltyDiscountAmount = posDto.LoyaltyDiscountAmount ?? 0,
            LoyaltyPointsEarned = earnedLoyaltyPoints,
            CustomerLoyaltyBalance = currentLoyaltyBalance
        };

        try { await _audit.LogAsync("CreatePosOrder", "Order", order.Id.ToString(), $"Created POS order #{order.OrderNumber} (Total: {order.TotalAmount}, LoyaltyEarned: {earnedLoyaltyPoints})", User.FindFirstValue(ClaimTypes.NameIdentifier), User.FindFirstValue(ClaimTypes.Name)); } catch { }

        return CreatedAtAction(nameof(GetOrder), new { id = order.Id }, order);
    }

    [HttpPatch("{id:int}/status")]
    [AllowPosAccess]
    [RequirePermission(ModuleKeys.Orders + "," + ModuleKeys.OrdersMain + "," + ModuleKeys.OnlineStore + "," + ModuleKeys.OnlineOrders)]
    public async Task<ActionResult<OrderDetailDto>> UpdateStatus(int id, [FromBody] UpdateOrderStatusDto dto)
    {
        try
        {
            var userId = User.FindFirst(ClaimTypes.NameIdentifier)?.Value!;
            var order = await _orderService.UpdateOrderStatusAsync(id, dto, userId);
            return Ok(order);
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(new { message = ex.Message });
        }
        catch (KeyNotFoundException ex)
        {
            return NotFound(new { message = ex.Message });
        }
    }

    [HttpPatch("{id}/cancel")]
    public async Task<ActionResult<OrderDetailDto>> CancelOrderCustomer(int id, [FromBody] CancelOrderDto? body = null)
    {
        var order = await _orderService.GetOrderByIdAsync(id);
        if (order == null) return NotFound();

        // Must be the owner of the order
        var customerIdStr = User.FindFirst("CustomerId")?.Value;
        if (string.IsNullOrEmpty(customerIdStr) || order.Customer.Id.ToString() != customerIdStr)
            return Forbid();

        // Cannot cancel if out for delivery, delivered, returned, or already cancelled
        if (order.Status == OrderStatus.OutForDelivery.ToString() || order.Status == OrderStatus.Delivered.ToString() || 
            order.Status == OrderStatus.Returned.ToString() || order.Status == OrderStatus.PartiallyReturned.ToString() || 
            order.Status == OrderStatus.Cancelled.ToString())
        {
            return BadRequest(_translator.Get("Orders.CannotCancelShipped") ?? "عذراً، لا يمكن إلغاء الطلب في هذه المرحلة.");
        }

        var userId = User.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? "customer_" + customerIdStr;

        var reason = !string.IsNullOrWhiteSpace(body?.Reason)
            ? $"تم إلغاء الطلب من قبل العميل عبر الموقع. سبب الإلغاء: {body.Reason.Trim()}"
            : "تم إلغاء الطلب من قبل العميل عبر الموقع";
        
        var dto = new UpdateOrderStatusDto(OrderStatus.Cancelled, reason);
        
        var updatedOrder = await _orderService.UpdateOrderStatusAsync(id, dto, userId);
        return Ok(updatedOrder);
    }


    [HttpPut("{id}")]
    [RequirePermission(ModuleKeys.OrdersEdit + "," + ModuleKeys.Orders + "," + ModuleKeys.OrdersMain)]
    public async Task<ActionResult<OrderDetailDto>> UpdateOrder(int id, [FromBody] UpdateOrderDto dto)
    {
        var existingOrderSnap = await _db.Orders.AsNoTracking()
            .Where(o => o.Id == id)
            .Select(o => new { o.TotalAmount, ItemsCount = o.Items.Count })
            .FirstOrDefaultAsync();
        var oldTotal = existingOrderSnap?.TotalAmount ?? 0m;
        var oldItemsCount = existingOrderSnap?.ItemsCount ?? 0;

        var userId = User.FindFirst(ClaimTypes.NameIdentifier)?.Value!;
        var order = await _orderService.UpdateOrderAsync(id, dto, userId);
        
        await _audit.LogAsync("UpdateOrder", "Order", id.ToString(), $"Order {order.OrderNumber} updated by admin", userId, User.FindFirstValue(ClaimTypes.Name));
        try
        {
            var notifySvc = HttpContext?.RequestServices.GetService<INotificationService>();
            if (notifySvc != null)
            {
                var actor = User.FindFirstValue(ClaimTypes.Name) ?? "موظف";
                var newItemsCount = order.Items?.Count ?? 0;
                await notifySvc.SendAsync(
                    null,
                    $"تعديل فاتورة / طلب #{order.OrderNumber}",
                    $"Order / Invoice Edited #{order.OrderNumber}",
                    $"قام {actor} بتعديل الطلب/الفاتورة #{order.OrderNumber} (الإجمالي: {oldTotal:N2} ← {order.TotalAmount:N2} ج.م | الأصناف: {oldItemsCount} ← {newItemsCount}).",
                    $"{actor} edited order/invoice #{order.OrderNumber} (Total: {oldTotal:N2} -> {order.TotalAmount:N2} | Items: {oldItemsCount} -> {newItemsCount}).",
                    type: "Edit",
                    orderId: order.Id,
                    excludeUserId: userId
                );
            }
        }
        catch { /* non-critical */ }

        return Ok(order);
    }

    [HttpPatch("{id}/note")]
    [RequirePermission(ModuleKeys.OrdersEdit + "," + ModuleKeys.Orders + "," + ModuleKeys.OrdersMain)]
    public async Task<IActionResult> UpdateAdminNote(int id, [FromBody] UpdateOrderAdminNoteDto dto)
    {
        var order = await _db.Orders.FirstOrDefaultAsync(o => o.Id == id);
        if (order == null) return NotFound();

        order.AdminNotes = dto.Note;
        order.UpdatedAt  = TimeHelper.GetEgyptTime();
        await _db.SaveChangesAsync();
        try { await _audit.LogAsync("UpdateAdminNote", "Order", id.ToString(), $"Updated admin note for order #{order.OrderNumber}", User.FindFirstValue(ClaimTypes.NameIdentifier), User.FindFirstValue(ClaimTypes.Name)); } catch { }

        return Ok(new { note = order.AdminNotes });
    }

    [HttpPatch("{id}/date")]
    [RequirePermission(ModuleKeys.OrdersEdit + "," + ModuleKeys.Orders + "," + ModuleKeys.OrdersMain)]
    public async Task<IActionResult> UpdateDate(int id, [FromBody] UpdateOrderDateDto dto)
    {
        var order = await _db.Orders.FirstOrDefaultAsync(o => o.Id == id);
        if (order == null) return NotFound();

        var oldDate = order.CreatedAt;
        order.CreatedAt = dto.CreatedAt;
        order.UpdatedAt = TimeHelper.GetEgyptTime();

        // ✅ SYNC ACCOUNTING: Update all Journal Entries associated with this order
        var journalEntries = await _db.JournalEntries
            .Where(e => e.OrderId == id || e.Reference == order.OrderNumber)
            .ToListAsync();

        foreach (var entry in journalEntries)
        {
            entry.EntryDate = TimeHelper.GetEgyptBusinessDayDate(dto.CreatedAt);
            entry.CreatedAt = dto.CreatedAt;
        }

        // ✅ SYNC VOUCHERS: Update any Receipt/Payment vouchers linked to this order
        var vouchers = await _db.ReceiptVouchers.Where(v => v.OrderId == id).ToListAsync();
        foreach (var v in vouchers)
        {
            v.VoucherDate = TimeHelper.GetEgyptBusinessDayDate(dto.CreatedAt);
            v.CreatedAt   = dto.CreatedAt;
        }

        await _db.SaveChangesAsync();
        
        await _audit.LogAsync("UpdateOrderDate", "Order", id.ToString(), $"Order {order.OrderNumber} date changed from {oldDate} to {dto.CreatedAt}", User.FindFirstValue(ClaimTypes.NameIdentifier), User.FindFirstValue(ClaimTypes.Name));
        await EditNotificationHelper.TryNotifyAsync(HttpContext, User, $"تعديل تاريخ فاتورة #{order.OrderNumber}", $"Order Date Edited #{order.OrderNumber}", $"تعديل تاريخ الفاتورة/الطلب #{order.OrderNumber}", $"edited date of order #{order.OrderNumber}", order.Id, $"/admin/orders?viewId={order.Id}");

        return Ok(new { createdAt = order.CreatedAt });
    }

    [HttpGet("{id}/pdf")]
    public async Task<IActionResult> GetOrderPdf(int id)
    {
        var order = await _orderService.GetOrderByIdAsync(id);
        if (order == null) return NotFound();

        if (!await IsOwnerOrStaffAsync(order.Customer.Id))
            return Forbid();

        var pdfBytes = await _pdfService.GenerateOrderPdfAsync(order);
        return File(pdfBytes, "application/pdf", $"Order-{order.OrderNumber}.pdf");
    }

    [HttpGet("public-invoice/{orderNumber}")]
    [AllowAnonymous]
    public async Task<IActionResult> GetPublicOrderPdf(string orderNumber, [FromQuery] string hash)
    {
        if (string.IsNullOrEmpty(hash))
            return BadRequest(new { message = "Hash is required." });

        var expectedHash = GenerateOrderHash(orderNumber);
        var clientHash = hash.ToLower();
        if (clientHash.Length > 10) clientHash = clientHash.Substring(0, 10);
        if (expectedHash != clientHash)
            return Unauthorized(new { message = "Invalid hash signature." });

        var order = await _db.Orders
            .Include(o => o.Customer)
            .Include(o => o.Items)
            .FirstOrDefaultAsync(o => o.OrderNumber == orderNumber);

        if (order == null) return NotFound(_translator.Get("Orders.InvoiceNotFound"));

        var dto = await _orderService.GetOrderByIdAsync(order.Id);
        if (dto == null) return NotFound(_translator.Get("Orders.InvoiceDetailsNotFound"));

        var pdfBytes = await _pdfService.GenerateOrderPdfAsync(dto);
        return File(pdfBytes, "application/pdf", $"Invoice-{orderNumber}.pdf");
    }

    [AllowAnonymous]
    [HttpGet("public-data/{orderNumber}")]
    public async Task<IActionResult> GetPublicOrderData(string orderNumber, [FromQuery] string hash)
    {
        if (string.IsNullOrEmpty(hash))
            return BadRequest(new { message = "Hash is required." });

        var expectedHash = GenerateOrderHash(orderNumber);
        var clientHash = hash.ToLower();
        if (clientHash.Length > 10) clientHash = clientHash.Substring(0, 10);
        if (expectedHash != clientHash)
            return Unauthorized(new { message = "Invalid hash signature." });

        var order = await _db.Orders
            .Include(o => o.Customer)
            .FirstOrDefaultAsync(o => o.OrderNumber == orderNumber);

        if (order == null) return NotFound(_translator.Get("Orders.InvoiceNotFound"));

        var dto = await _orderService.GetOrderByIdAsync(order.Id);
        if (dto == null) return NotFound(_translator.Get("Orders.InvoiceDetailsNotFound"));

        return Ok(dto);
    }

    private static string GenerateOrderHash(string orderNumber)
    {
        using var hmac = new System.Security.Cryptography.HMACSHA256(System.Text.Encoding.UTF8.GetBytes("SportiveSecretInvoiceSaltKey2026"));
        var hashBytes = hmac.ComputeHash(System.Text.Encoding.UTF8.GetBytes($"invoice-{orderNumber}"));
        return Convert.ToHexString(hashBytes).ToLower().Substring(0, 10);
    }

    [HttpPatch("{id}/payment-status")]
    [RequirePermission(ModuleKeys.OrdersEdit + "," + ModuleKeys.Orders + "," + ModuleKeys.OrdersMain)]
    public async Task<IActionResult> UpdatePaymentStatus(int id, [FromBody] UpdatePaymentStatusDto dto)
    {
        var order = await _db.Orders.Include(o => o.Customer).FirstOrDefaultAsync(o => o.Id == id);
        if (order == null) return NotFound();

        var oldStatus = order.PaymentStatus;
        order.PaymentStatus = dto.PaymentStatus;
        order.UpdatedAt     = TimeHelper.GetEgyptTime();

        // ✅ IMPORTANT: Sync the numerical PaidAmount when status moves to Paid
        if (dto.PaymentStatus == PaymentStatus.Paid)
        {
            var accountSets = await PartnerLedgerHelper.ResolvePartnerAccountSetsAsync(_db);
            var custAccIds = accountSets.CustomerAccountIds.ToList();

            var currentVouchersSum = await _db.JournalLines
                .Where(l => l.OrderId == id && l.Credit > 0
                         && l.JournalEntry.Status != JournalEntryStatus.Reversed
                         && l.JournalEntry.Type != JournalEntryType.SalesReturn)
                .Where(l => custAccIds.Count > 0
                    ? custAccIds.Contains(l.AccountId)
                    : (l.Account.Code != null && l.Account.Code.StartsWith("1107")))
                .SumAsync(l => (decimal?)l.Credit) ?? 0m;

            if (currentVouchersSum < order.TotalAmount)
            {
                order.PaidAmount = order.TotalAmount;
            }
        }
        else if (oldStatus == PaymentStatus.Paid && (dto.PaymentStatus == PaymentStatus.Pending || dto.PaymentStatus == PaymentStatus.Failed))
        {
            // 🔄 Revert auto -PMT entry if reverting payment status back to Pending/Failed, and resync PaidAmount from remaining manual vouchers
            var autoPmtEntries = await _db.JournalEntries
                .Include(e => e.Lines)
                .Where(e => e.OrderId == id && e.Type == JournalEntryType.ReceiptVoucher && e.Reference == order.OrderNumber + "-PMT")
                .ToListAsync();
            if (autoPmtEntries.Any())
            {
                _db.JournalLines.RemoveRange(autoPmtEntries.SelectMany(e => e.Lines));
                _db.JournalEntries.RemoveRange(autoPmtEntries);
            }
            var manualVouchersSum = await _db.ReceiptVouchers
                .Where(v => v.OrderId == id)
                .SumAsync(v => (decimal?)v.Amount) ?? 0m;
            order.PaidAmount = Math.Round(manualVouchersSum, 2);
            if (order.PaidAmount > 0.01m && order.PaidAmount < order.TotalAmount - 0.01m)
                order.PaymentStatus = PaymentStatus.PartiallyPaid;
        }

        if (dto.PaymentStatus == PaymentStatus.Paid && oldStatus != PaymentStatus.Paid)
        {
            BackgroundJob.Enqueue<IAccountingService>(a => a.PostOrderPaymentByIdAsync(id));
        }

        if (!string.IsNullOrEmpty(dto.Note))
        {
            var changedUserId = dto.PerformedByEmployeeId?.ToString() ?? User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
            string? changedUserName = null;
            if (dto.PerformedByEmployeeId.HasValue)
            {
                changedUserName = (await _db.Employees.AsNoTracking().FirstOrDefaultAsync(e => e.Id == dto.PerformedByEmployeeId.Value))?.Name;
            }
            if (string.IsNullOrEmpty(changedUserName))
            {
                changedUserName = User.FindFirst(ClaimTypes.Name)?.Value;
            }

            _db.OrderStatusHistories.Add(new OrderStatusHistory
            {
                OrderId          = id,
                Status           = order.Status,
                Note             = _translator.Get("Orders.PaymentStatusUpdateNote", dto.PaymentStatus, dto.Note),
                ChangedByUserId  = changedUserId,
                ChangedByName    = changedUserName,
                CreatedAt        = TimeHelper.GetEgyptTime()
            });
        }

        // 💳 SYNC INSTALLMENT STATUS ON PAYMENT STATUS CHANGE
        if (dto.PaymentStatus == PaymentStatus.Paid)
        {
            var linkedInstallments = await _db.CustomerInstallments
                .Where(i => i.OrderId == id && i.Status != InstallmentStatus.Paid && i.Status != InstallmentStatus.Cancelled)
                .ToListAsync();
            foreach (var inst in linkedInstallments)
            {
                inst.PaidAmount = inst.TotalAmount;
                inst.Status = InstallmentStatus.Paid;
                inst.UpdatedAt = TimeHelper.GetEgyptTime();
            }
        }
        else if (oldStatus == PaymentStatus.Paid && dto.PaymentStatus != PaymentStatus.Paid)
        {
            var linkedInstallments = await _db.CustomerInstallments
                .Where(i => i.OrderId == id && i.Status == InstallmentStatus.Paid)
                .ToListAsync();
            foreach (var inst in linkedInstallments)
            {
                inst.PaidAmount = 0;
                inst.Status = inst.DueDate < DateTime.Today ? InstallmentStatus.Overdue : InstallmentStatus.Pending;
                inst.UpdatedAt = TimeHelper.GetEgyptTime();
            }
        }

        await _db.SaveChangesAsync();
        try { await _audit.LogAsync("UpdatePaymentStatus", "Order", id.ToString(), $"Updated payment status for order #{order.OrderNumber} to {dto.PaymentStatus}", User.FindFirstValue(ClaimTypes.NameIdentifier), User.FindFirstValue(ClaimTypes.Name)); } catch { }
        await EditNotificationHelper.TryNotifyAsync(HttpContext, User, $"تعديل حالة الدفع #{order.OrderNumber}", $"Payment Status Edited #{order.OrderNumber}", $"تعديل حالة الدفع للطلب #{order.OrderNumber} إلى {dto.PaymentStatus}", $"updated payment status of order #{order.OrderNumber} to {dto.PaymentStatus}", order.Id, $"/admin/orders?viewId={order.Id}");
        return Ok(new { paymentStatus = order.PaymentStatus.ToString() });
    }

    /// <summary>
    /// استعلام الفواتير غير المطبوعة (لصالح برنامج الطباعة التلقائي Sportive Print Agent عند عودته أونلاين)
    /// </summary>
    [HttpGet("unprinted")]
    [AllowAnonymous]
    public async Task<IActionResult> GetUnprintedOrders()
    {
        var pendingStatuses = new[] { OrderStatus.Pending, OrderStatus.Confirmed, OrderStatus.Processing, OrderStatus.ReadyForPickup };

        var unprintedOrders = await _db.Orders
            .AsNoTracking()
            .Include(o => o.Customer)
            .Include(o => o.Items)
            .Where(o => !o.IsPrinted && pendingStatuses.Contains(o.Status) && o.Source != OrderSource.POS)
            .OrderBy(o => o.CreatedAt)
            .Take(50)
            .Select(o => new {
                id = o.Id,
                orderNumber = o.OrderNumber,
                createdAt = o.CreatedAt,
                customerName = o.Customer != null ? o.Customer.FullName : "",
                customerPhone = o.Customer != null ? o.Customer.Phone : "",
                totalAmount = o.TotalAmount,
                status = o.Status.ToString(),
                itemCount = o.Items.Count
            })
            .ToListAsync();

        return Ok(unprintedOrders);
    }

    /// <summary>
    /// تأكيد طباعة الفاتورة بواسطة برنامج الطباعة Sportive Print Agent
    /// </summary>
    [HttpPost("{id}/mark-printed")]
    [AllowAnonymous]
    public async Task<IActionResult> MarkOrderAsPrinted(int id)
    {
        var order = await _db.Orders.FirstOrDefaultAsync(o => o.Id == id);
        if (order == null) return NotFound("الفاتورة غير موجودة.");

        order.IsPrinted = true;
        order.PrintedAt = TimeHelper.GetEgyptTime();
        await _db.SaveChangesAsync();

        return Ok(new { message = "تم تعليم الفاتورة كمطبوعة بنجاح.", orderId = id, isPrinted = true });
    }

    [HttpDelete("{id}")]
    [RequirePermission(ModuleKeys.OrdersDelete + "," + ModuleKeys.OrdersMain + ".edit", requireEdit: true)]
    public async Task<IActionResult> Delete(int id)
    {
        var order = await _db.Orders
            .Include(o => o.Items)
            .Include(o => o.Customer)
            .FirstOrDefaultAsync(o => o.Id == id);

        if (order == null) return NotFound();

        // 1. Guard against deleting orders with returns, active courier returns, compensation, or courier settlements
        if (order.Status == OrderStatus.Returned || order.Status == OrderStatus.PartiallyReturned || order.Status == OrderStatus.ReturnInShipping)
        {
            return BadRequest("لا يمكن حذف فاتورة تحتوي على مرتجع جزئي أو كلي أو مرتجع لدى شركة الشحن. يرجى إلغاء المرتجع أولاً.");
        }
        if (order.IsSettledWithCourier || order.IsReturnSettledWithCourier)
        {
            return BadRequest("لا يمكن حذف طلب تمت تسويته مع شركة الشحن. يرجى فك التسوية أولاً من شاشة تسويات شركات الشحن.");
        }
        if (order.Status == OrderStatus.CourierCompensated)
        {
            return BadRequest("لا يمكن حذف طلب مغلق كتعويض شحن.");
        }

        var strategy = _db.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async () =>
        {
            await using var tx = await _db.Database.BeginTransactionAsync();
            try
            {

        var inventory = HttpContext.RequestServices.GetRequiredService<IInventoryService>();

        // Identify damaged warehouse ID so movements into Damaged Warehouse do not corrupt sellable stock on delete
        var damagedWarehouseId = await _db.Warehouses
            .AsNoTracking()
            .Where(w => w.Name == "مخزن التوالف")
            .Select(w => (int?)w.Id)
            .FirstOrDefaultAsync();

        // Remove original inventory movements instead of creating adjustments (so it looks like it never existed)
        var relatedMovements = await _db.InventoryMovements
            .Where(m => m.Reference == order.OrderNumber)
            .ToListAsync();

        if (relatedMovements.Any())
        {
            _db.InventoryMovements.RemoveRange(relatedMovements);
            
            // 🐛 FIX: Accurately revert the net effect of the deleted movements to prevent double-restoration
            // Exclude Damaged Warehouse movements from sellable StockQuantity/TotalStock (InventoryService never added them there!)
            var sellableMovements = relatedMovements
                .Where(m => !damagedWarehouseId.HasValue || m.WarehouseId != damagedWarehouseId.Value)
                .ToList();

            var netVariantQty = sellableMovements
                .Where(m => m.ProductVariantId.HasValue)
                .GroupBy(m => m.ProductVariantId!.Value)
                .ToDictionary(g => g.Key, g => g.Sum(m => (int)m.Quantity));
                
            var netProductQty = sellableMovements
                .Where(m => m.ProductId.HasValue)
                .GroupBy(m => m.ProductId!.Value)
                .ToDictionary(g => g.Key, g => g.Sum(m => (int)m.Quantity));

            var netWarehouseQty = relatedMovements
                .Where(m => m.ProductVariantId.HasValue && m.WarehouseId.HasValue)
                .GroupBy(m => new { ProductVariantId = m.ProductVariantId!.Value, WarehouseId = m.WarehouseId!.Value })
                .ToDictionary(g => g.Key, g => g.Sum(m => (int)m.Quantity));

            // Restore Product TotalStock
            foreach (var kvp in netProductQty)
            {
                if (kvp.Value == 0) continue; // No net change

                var product = await _db.Products.FindAsync(kvp.Key);
                if (product != null)
                {
                    product.TotalStock -= kvp.Value; // Since movement was negative for a sale, we subtract the negative to add it back
                    product.UpdatedAt = TimeHelper.GetEgyptTime();
                    
                    if (product.Status == ProductStatus.OutOfStock && product.TotalStock > 0)
                    {
                        product.Status = ProductStatus.Active;
                    }
                }
            }

            // Restore Variant Stock
            foreach (var kvp in netVariantQty)
            {
                if (kvp.Value == 0) continue;

                var variant = await _db.ProductVariants.FindAsync(kvp.Key);
                if (variant != null)
                {
                    variant.StockQuantity -= kvp.Value;
                    if (order.Source == OrderSource.Website && variant.MaxOnlineStock.HasValue)
                    {
                        variant.MaxOnlineStock = Math.Max(0, variant.MaxOnlineStock.Value - kvp.Value);
                    }
                    variant.UpdatedAt = TimeHelper.GetEgyptTime();
                }
            }

            // Restore Warehouse Stock
            foreach (var kvp in netWarehouseQty)
            {
                if (kvp.Value == 0) continue;

                var warehouseStock = await _db.ProductWarehouseStocks
                    .FirstOrDefaultAsync(w => w.ProductVariantId == kvp.Key.ProductVariantId && w.WarehouseId == kvp.Key.WarehouseId);
                
                if (warehouseStock != null)
                {
                    warehouseStock.Quantity -= kvp.Value;
                    warehouseStock.UpdatedAt = TimeHelper.GetEgyptTime();
                }
            }
        }

        // Clean up linked receipt vouchers and their associated journal entries
        var linkedReceiptVouchers = await _db.ReceiptVouchers.Where(v => v.OrderId == id).ToListAsync();
        foreach (var voucher in linkedReceiptVouchers)
        {
            var voucherEntries = await _db.JournalEntries
                .Include(e => e.Lines)
                .Where(e => e.Type == JournalEntryType.ReceiptVoucher && e.Reference == voucher.VoucherNumber)
                .ToListAsync();

            foreach (var voucherEntry in voucherEntries)
            {
                var childReversals = await _db.JournalEntries
                    .Include(j => j.Lines)
                    .Where(j => j.ReversalOfId == voucherEntry.Id)
                    .ToListAsync();
                foreach (var child in childReversals)
                {
                    _db.JournalLines.RemoveRange(child.Lines);
                }
                _db.JournalEntries.RemoveRange(childReversals);

                _db.JournalLines.RemoveRange(voucherEntry.Lines);
                _db.JournalEntries.Remove(voucherEntry);
            }
            _db.ReceiptVouchers.Remove(voucher);
        }

        // Clean up direct journal entries of the order itself (Sales Invoice, direct Payment/Receipt Vouchers, Reversals, etc.)
        var relatedEntries = await _db.JournalEntries
            .Include(e => e.Lines)
            .Where(e => e.OrderId == id || e.Reference == order.OrderNumber || e.Reference == order.OrderNumber + "-RFD")
            .ToListAsync();

        foreach (var entry in relatedEntries)
        {
            if (_db.Entry(entry).State == EntityState.Deleted || _db.Entry(entry).State == EntityState.Detached)
                continue;

            var childReversals = await _db.JournalEntries
                .Include(j => j.Lines)
                .Where(j => j.ReversalOfId == entry.Id)
                .ToListAsync();
            foreach (var child in childReversals)
            {
                if (_db.Entry(child).State != EntityState.Deleted && _db.Entry(child).State != EntityState.Detached)
                {
                    _db.JournalLines.RemoveRange(child.Lines);
                }
            }
            _db.JournalEntries.RemoveRange(childReversals.Where(c => _db.Entry(c).State != EntityState.Deleted && _db.Entry(c).State != EntityState.Detached));

            _db.JournalLines.RemoveRange(entry.Lines);
            _db.JournalEntries.Remove(entry);
        }

        // Restore coupon usage count
        if (!string.IsNullOrEmpty(order.CouponCode))
        {
            var coupon = await _db.Coupons.FirstOrDefaultAsync(c => c.Code.ToUpper() == order.CouponCode.ToUpper());
            if (coupon != null && coupon.CurrentUsageCount > 0)
            {
                coupon.CurrentUsageCount--;
            }
        }

        // Clean up installments
        var linkedInstallments = await _db.CustomerInstallments
            .Include(i => i.Payments)
            .Where(i => i.OrderId == id)
            .ToListAsync();
        foreach (var inst in linkedInstallments)
        {
            _db.InstallmentPayments.RemoveRange(inst.Payments);
        }
        _db.CustomerInstallments.RemoveRange(linkedInstallments);

        // 3. Nullify OrderId on all remaining entities to prevent foreign key violations (absolute safety guard)
        var remainingJournalEntries = await _db.JournalEntries.Where(e => e.OrderId == id).ToListAsync();
        foreach (var entry in remainingJournalEntries)
        {
            if (_db.Entry(entry).State != EntityState.Deleted && _db.Entry(entry).State != EntityState.Detached)
            {
                entry.OrderId = null;
            }
        }

        var remainingReceiptVouchers = await _db.ReceiptVouchers.Where(v => v.OrderId == id).ToListAsync();
        foreach (var voucher in remainingReceiptVouchers)
        {
            if (_db.Entry(voucher).State != EntityState.Deleted && _db.Entry(voucher).State != EntityState.Detached)
            {
                voucher.OrderId = null;
            }
        }

        var remainingJournalLines = await _db.JournalLines.Where(l => l.OrderId == id).ToListAsync();
        foreach (var line in remainingJournalLines)
        {
            if (_db.Entry(line).State != EntityState.Deleted && _db.Entry(line).State != EntityState.Detached)
            {
                line.OrderId = null;
            }
        }

        var remainingNotifications = await _db.Notifications.Where(n => n.OrderId == id).ToListAsync();
        foreach (var notification in remainingNotifications)
        {
            if (_db.Entry(notification).State != EntityState.Deleted && _db.Entry(notification).State != EntityState.Detached)
            {
                notification.OrderId = null;
            }
        }

        var remainingInstallments = await _db.CustomerInstallments.Where(i => i.OrderId == id).ToListAsync();
        foreach (var inst in remainingInstallments)
        {
            if (_db.Entry(inst).State != EntityState.Deleted && _db.Entry(inst).State != EntityState.Detached)
            {
                inst.OrderId = null;
            }
        }

        // Clean up loyalty points & transactions for the deleted order
        try
        {
            await _loyaltyService.ProcessOrderDeletionAsync(order.Id, order.CustomerId, order.OrderNumber);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error processing loyalty points removal for deleted order {OrderId}", id);
        }

        // Remove order and save changes atomically inside transaction
        _db.Orders.Remove(order);
        await _db.SaveChangesAsync();
        await tx.CommitAsync();
            }
            catch
            {
                await tx.RollbackAsync();
                throw;
            }
        });

        // Log audit
        await _audit.LogAsync("DeleteOrder", "Order", id.ToString(), $"Order {order.OrderNumber} deleted with its journal entries", User.FindFirstValue(ClaimTypes.NameIdentifier), User.FindFirstValue(ClaimTypes.Name));

        // Recalculate and sync customer balances
        try
        {
            Hangfire.BackgroundJob.Enqueue<IAccountingService>(a => a.SyncEntityBalancesAsync());
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error syncing entity balances after deleting order {OrderId}", id);
        }

        return NoContent();
    }

    [HttpPost("{id}/upload-eta")]
    public async Task<ActionResult> UploadToEta(int id, [FromServices] Sportive.API.Services.ETA.IEtaIntegrationService etaIntegrationService)
    {
        try
        {
            var result = await etaIntegrationService.UploadOrderToEtaAsync(id);
            return Ok(new { message = "Successfully uploaded to ETA", receiptId = result });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error uploading order {OrderId} to ETA", id);
            return BadRequest(new { message = ex.Message });
        }
    }

    [HttpPost("{id}/partial-return")]
    [RequirePermission(ModuleKeys.Orders)]
    [AllowPosAccess]
    public async Task<ActionResult<OrderDetailDto>> PostPartialReturn(int id, [FromBody] PartialReturnDto dto)
    {
        var userId = User.FindFirst(ClaimTypes.NameIdentifier)?.Value!;
        var order = await _orderService.ProcessPartialReturnAsync(id, dto, userId);
        
        try { await _audit.LogAsync("PartialReturn", "Order", id.ToString(), $"Processed partial return for order #{order.OrderNumber}", userId, User.FindFirstValue(ClaimTypes.Name)); } catch { }

        return Ok(order);
    }

    [HttpPost("{id}/convert-to-cost")]
    [RequirePermission(ModuleKeys.PosSellAtCost, requireEdit: true)]
    public async Task<ActionResult<OrderDetailDto>> ConvertToCost(int id, [FromBody] ConvertToCostDto dto)
    {
        var userId = User.FindFirst(ClaimTypes.NameIdentifier)?.Value!;
        var order = await _orderService.ConvertToCostAsync(id, dto.RefundMethod, userId);
        
        try { await _audit.LogAsync("ConvertToCost", "Order", id.ToString(), $"Converted order #{order.OrderNumber} to cost price", userId, User.FindFirstValue(ClaimTypes.Name)); } catch { }

        return Ok(order);
    }

    [HttpPost("{id}/revert-from-cost")]
    [RequirePermission(ModuleKeys.PosSellAtCost, requireEdit: true)]
    public async Task<ActionResult<OrderDetailDto>> RevertFromCost(int id)
    {
        var userId = User.FindFirst(ClaimTypes.NameIdentifier)?.Value!;
        var order = await _orderService.RevertFromCostAsync(id, userId);
        
        try { await _audit.LogAsync("RevertFromCost", "Order", id.ToString(), $"Reverted order #{order.OrderNumber} back to normal price", userId, User.FindFirstValue(ClaimTypes.Name)); } catch { }

        return Ok(order);
    }


    [HttpPost("direct-return")]
    [RequirePermission(ModuleKeys.Orders)]
    [AllowPosAccess]
    public async Task<IActionResult> PostDirectReturn([FromBody] DirectReturnDto dto)
    {
        var userId = User.FindFirst(ClaimTypes.NameIdentifier)?.Value!;
        var returnNumber = await _orderService.ProcessDirectReturnAsync(dto, userId);
        
        try { await _audit.LogAsync("DirectReturn", "Order", null, $"Processed direct return #{returnNumber}", userId, User.FindFirstValue(ClaimTypes.Name)); } catch { }

        return Ok(new { message = _translator.Get("Orders.DirectReturnSuccess"), returnNumber });
    }

    [HttpPost("returns/{reference}/update")]
    [RequirePermission(ModuleKeys.Orders)]
    [AllowPosAccess]
    public async Task<IActionResult> UpdateSalesReturn(string reference, [FromBody] UpdateSalesReturnDto dto)
    {
        var userId = User.FindFirst(ClaimTypes.NameIdentifier)?.Value!;
        await _orderService.UpdateSalesReturnAsync(reference, dto, userId);
        await EditNotificationHelper.TryNotifyAsync(HttpContext, User, $"تعديل مرتجع مبيعات #{reference}", $"Sales Return Edited #{reference}", $"تعديل مرتجع المبيعات #{reference}", $"edited sales return #{reference}", null, "/admin/returns");
        return Ok(new { message = "Sales return updated successfully." });
    }

    [HttpPatch("{id}/redistribute-payments")]
    [RequirePermission(ModuleKeys.Orders)]
    [AllowPosAccess]
    public async Task<IActionResult> RedistributePayments(int id, [FromBody] RedistributePaymentsDto dto)
    {
        if (dto == null || dto.Payments == null || !dto.Payments.Any())
            return BadRequest(_translator.Get("Orders.MinOneItem"));

        var order = await _db.Orders
            .Include(o => o.Payments)
            .Include(o => o.Customer)
            .FirstOrDefaultAsync(o => o.Id == id);
        if (order == null) return NotFound();

        // ── 🔴 Fix 1: منع إعادة التوزيع على فواتير مُلغاة أو مُرتجعة أو غير POS ──
        if (order.Source != OrderSource.POS)
            return BadRequest("إعادة توزيع طرق الدفع مخصصة لفواتير نقاط البيع (POS) فقط. لطلبات المتجر الإلكتروني يرجى استخدام (تسجيل دفعة) أو سندات القبض المستقلة لمنع ازدواجية القيود.");
        if (order.Status == OrderStatus.Cancelled || order.Status == OrderStatus.Returned)
            return BadRequest(_translator.Get("Orders.CannotRedistributeOnStatus") ?? "لا يمكن إعادة توزيع المبالغ على فاتورة ملغاة أو مرتجعة");

        var newTotal = dto.Payments.Sum(p => p.Amount);
        if (Math.Abs(newTotal - order.TotalAmount) > 0.1m)
            return BadRequest(_translator.Get("Orders.TotalAmountMismatch") ?? "إجمالي المبالغ يجب أن يساوي إجمالي الفاتورة");

        var accounting = HttpContext.RequestServices.GetRequiredService<IAccountingService>();
        var accountingCore = HttpContext.RequestServices.GetRequiredService<AccountingCoreService>();

        var oldPaidAmount = order.PaidAmount;
        var oldPaymentSummary = order.Payments.Any()
            ? string.Join(" + ", order.Payments.Select(p => $"{p.Method}: {p.Amount:N2}"))
            : $"{order.PaymentMethod}: {oldPaidAmount:N2}";

        // ── تحديث OrderPayments ──
        _db.OrderPayments.RemoveRange(order.Payments);
        foreach (var p in dto.Payments)
        {
            order.Payments.Add(new OrderPayment
            {
                Method    = p.Method,
                Amount    = p.Amount,
                Reference = p.Reference,
                Notes     = p.Notes,
                IsPosted  = true
            });
        }

        // ── تحديث PaidAmount على الـ Order (المبالغ المسددة فعلاً تستبعد الآجل) ──
        order.PaidAmount = dto.Payments
            .Where(p => p.Method != PaymentMethod.Credit)
            .Sum(p => p.Amount);

        // ── تحديث PaymentStatus على الـ Order ──
        if (order.PaidAmount >= order.TotalAmount - 0.1m)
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

        // ── تحديث PaymentMethod على الـ Order ──
        if (dto.Payments.Count == 1)
            order.PaymentMethod = dto.Payments.First().Method;
        else if (dto.Payments.Count > 1)
            order.PaymentMethod = PaymentMethod.Mixed;

        // ── ⚡ PERF: جلب الـ mappings مرة واحدة فقط ──
        var mapDict = await accountingCore.GetSafeSystemMappingsAsync();

        // ── جلب IDs الحسابات الحقيقية من الـ mappings (مرة واحدة بدل N queries) ──
        var mappedAccountIds = new HashSet<int>();
        var methodToAccountId = new Dictionary<PaymentMethod, int>();
        foreach (var pm in new[] { PaymentMethod.Cash, PaymentMethod.Bank, PaymentMethod.CreditCard, PaymentMethod.Vodafone, PaymentMethod.InstaPay })
        {
            try
            {
                var code = await accountingCore.GetMappedCashAccountAsync(pm, order.Source, mapDict);
                int? accId = null;
                if (code.StartsWith("ID:", StringComparison.OrdinalIgnoreCase) && int.TryParse(code.Substring(3), out var parsedId))
                    accId = parsedId;
                else
                {
                    var acc = await _db.Accounts.Where(a => a.Code == code).Select(a => (int?)a.Id).FirstOrDefaultAsync();
                    accId = acc;
                }
                if (accId.HasValue)
                {
                    mappedAccountIds.Add(accId.Value);
                    methodToAccountId[pm] = accId.Value;
                }
            }
            catch { /* method not mapped — skip */ }
        }

        // ── جلب حساب العملاء للطلب ──
        int receivablesAccountId;
        if (order.Customer?.MainAccountId != null)
        {
            receivablesAccountId = order.Customer.MainAccountId.Value;
        }
        else
        {
            receivablesAccountId = await accountingCore.GetRequiredMappedAccountAsync(MappingKeys.Customer, mapDict);
        }

        // ── بحث عن قيد المبيعات الخاص بالطلب تحديداً ──
        var journalEntry = await _db.JournalEntries
            .Include(e => e.Lines).ThenInclude(l => l.Account)
            .FirstOrDefaultAsync(e => (e.OrderId == id || e.Reference == order.OrderNumber) && e.Type == JournalEntryType.SalesInvoice);

        if (journalEntry != null)
        {
            // حذف سطور الدفع السابقة وسطور المديونية لتعديلها بشكل متوازن
            var paymentLines = journalEntry.Lines
                .Where(l => l.Debit > 0 && (mappedAccountIds.Contains(l.AccountId) || l.AccountId == receivablesAccountId))
                .ToList();

            if (!paymentLines.Any())
            {
                // Fallback: لو لم نجد السطور باستخدام الـ IDs الحقيقية، نبحث بكود "110" أو "1107" أو "1105"
                paymentLines = journalEntry.Lines
                    .Where(l => l.Debit > 0 && l.Account != null &&
                                (l.Account.Code?.StartsWith("110") == true || l.Account.Code?.StartsWith("1107") == true || l.Account.Code?.StartsWith("1105") == true))
                    .ToList();
            }

            foreach (var line in paymentLines)
                _db.JournalLines.Remove(line);

            // إضافة سطور الدفع الجديدة (بدون DB queries إضافية — كل شئ من الـ cache)
            foreach (var p in dto.Payments)
            {
                if (p.Method == PaymentMethod.Credit)
                    continue; // الآجل يُحسب من المديونية المتبقية تلقائياً بالأسفل

                if (p.Method == PaymentMethod.CustomerBalance)
                {
                    journalEntry.Lines.Add(new JournalLine
                    {
                        AccountId   = receivablesAccountId,
                        Debit       = p.Amount,
                        Credit      = 0,
                        Description = "تسديد باستخدام رصيد العميل المتاح",
                        OrderId     = order.Id,
                        CustomerId  = order.CustomerId,
                        CostCenter  = order.Source,
                        CreatedAt   = TimeHelper.GetEgyptTime(),
                        BranchId    = order.BranchId
                    });
                }
                else
                {
                    // ⚡ استخدام الـ cache بدل DB query جديدة
                    if (!methodToAccountId.TryGetValue(p.Method, out var accountId))
                        return BadRequest($"الحساب المرتبط بطريقة الدفع {p.Method} غير موجود في الإعدادات");

                    journalEntry.Lines.Add(new JournalLine
                    {
                        AccountId   = accountId,
                        Debit       = p.Amount,
                        Credit      = 0,
                        Description = $"تعديل طريقة دفع - {p.Method}",
                        OrderId     = order.Id,
                        CustomerId  = order.CustomerId,
                        CostCenter  = order.Source,
                        CreatedAt   = TimeHelper.GetEgyptTime(),
                        BranchId    = order.BranchId
                    });
                }
            }

            // إضافة سطر المديونية المتبقية (الآجل الفعلي) ليتوازن القيد تماماً
            var remainingDebt = Math.Round(order.TotalAmount - order.PaidAmount, 2);
            if (remainingDebt > 0.01m)
            {
                journalEntry.Lines.Add(new JournalLine
                {
                    AccountId   = receivablesAccountId,
                    Debit       = remainingDebt,
                    Credit      = 0,
                    Description = $"إثبات مديونية الطلب المتبقية - {order.OrderNumber}",
                    OrderId     = order.Id,
                    CustomerId  = order.CustomerId,
                    CostCenter  = order.Source,
                    CreatedAt   = TimeHelper.GetEgyptTime(),
                    BranchId    = order.BranchId
                });
            }
        }
        else
        {
            _logger.LogWarning("[RedistributePayments] No sales invoice journal entry found for OrderId={Id} OrderNumber={Num}. Payments updated in DB only.",
                id, order.OrderNumber);
        }

        var paymentSummary = string.Join(" + ", dto.Payments.Select(p => $"{p.Method}: {p.Amount:N2}"));
        var redistributorId = User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "System";
        var redistributorName = User.FindFirstValue(ClaimTypes.Name) ?? redistributorId;
        _db.OrderStatusHistories.Add(new OrderStatusHistory
        {
            OrderId = order.Id,
            Status = order.Status,
            Note = $"[إعادة توزيع الدفعات]: {oldPaymentSummary} ← {paymentSummary} | المدفوع: {oldPaidAmount:N2} ← {order.PaidAmount:N2} ج.م",
            ChangedByUserId = redistributorId,
            ChangedByName = redistributorName,
            CreatedAt = TimeHelper.GetEgyptTime()
        });

        await _db.SaveChangesAsync();

        if (order.Source != OrderSource.POS && order.PaidAmount > oldPaidAmount + 0.01m)
        {
            WhatsAppSecretHelper.EnqueueOrderPaymentWhatsAppAsync(
                _scopeFactory,
                _logger,
                order.Id,
                order.PaidAmount - oldPaidAmount,
                order.PaymentMethod.ToString());
        }

        try
        {
            Hangfire.BackgroundJob.Enqueue<IAccountingService>(a => a.SyncEntityBalancesAsync());
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[RedistributePayments] Failed to enqueue balance sync for order {OrderId} — operation still succeeded.", id);
        }

        await _audit.LogAsync("RedistributePayments", "Order", id.ToString(),
            $"Order {order.OrderNumber} payments redistributed by cashier", 
            User.FindFirstValue(ClaimTypes.NameIdentifier), 
            User.FindFirstValue(ClaimTypes.Name));
        await EditNotificationHelper.TryNotifyAsync(HttpContext, User, $"تعديل توزيع دفعات #{order.OrderNumber}", $"Order Payments Redistributed #{order.OrderNumber}", $"إعادة توزيع طرق الدفع للطلب #{order.OrderNumber}", $"redistributed payments for order #{order.OrderNumber}", order.Id, $"/admin/orders?viewId={order.Id}");

        return Ok(new { 
            message = _translator.Get("Orders.PaymentsRedistributed") ?? "تم إعادة توزيع المبالغ بنجاح",
            journalUpdated = journalEntry != null
        });
    }

    [HttpPost("{id}/record-payment")]
    [RequirePermission(ModuleKeys.OrdersEdit + "," + ModuleKeys.Orders + "," + ModuleKeys.OrdersMain + "," + ModuleKeys.OnlineOrders + "," + ModuleKeys.OnlineStore + "," + ModuleKeys.OnlineWhatsapp)]
    [AllowPosAccess]
    public async Task<IActionResult> RecordOrderPayment(int id, [FromBody] RecordOrderPaymentDto dto)
    {
        if (dto == null || dto.Amount <= 0)
            return BadRequest(new { message = "يرجى إدخال مبلغ صحيح أكبر من صفر." });

        if (dto.PaymentMethod == PaymentMethod.Credit || dto.PaymentMethod == PaymentMethod.CustomerBalance || dto.PaymentMethod == PaymentMethod.CostPrice)
            return BadRequest(new { message = "يرجى اختيار وسيلة دفع فعلية (إنستاباي / فودافون كاش / نقدي / بنكي)." });

        var order = await _db.Orders
            .Include(o => o.Customer)
            .Include(o => o.Payments)
            .FirstOrDefaultAsync(o => o.Id == id);
        if (order == null) return NotFound();

        if (order.Status == OrderStatus.Cancelled || order.Status == OrderStatus.Returned)
            return BadRequest(new { message = "لا يمكن تسجيل دفعة على طلب ملغي أو مرتجع." });

        var remaining = Math.Max(0m, Math.Round(order.TotalAmount - order.PaidAmount, 2));
        if (dto.Amount > remaining + 0.01m)
            return BadRequest(new { message = $"المبلغ المدفوع ({dto.Amount:N2}) يتجاوز المتبقي على الطلب ({remaining:N2})." });

        var accounting = HttpContext.RequestServices.GetRequiredService<IAccountingService>();
        var accountingCore = HttpContext.RequestServices.GetRequiredService<AccountingCoreService>();
        var seq = HttpContext.RequestServices.GetRequiredService<SequenceService>();

        var mapDict = await accountingCore.GetSafeSystemMappingsAsync();
        string mappedCode = await accountingCore.GetMappedCashAccountAsync(dto.PaymentMethod, order.Source, mapDict);
        int? cashAccountId = null;
        if (mappedCode.StartsWith("ID:", StringComparison.OrdinalIgnoreCase) && int.TryParse(mappedCode.Substring(3), out var parsedCashId))
        {
            cashAccountId = parsedCashId;
        }
        else
        {
            cashAccountId = await _db.Accounts.AsNoTracking().Where(a => a.Code == mappedCode).Select(a => (int?)a.Id).FirstOrDefaultAsync();
        }
        if (!cashAccountId.HasValue || cashAccountId.Value <= 0)
            return BadRequest(new { message = $"الحساب المرتبط بطريقة الدفع {dto.PaymentMethod} غير مهيأ في إعدادات الحسابات." });

        int fromAccountId = order.Customer?.MainAccountId ?? await accountingCore.GetRequiredMappedAccountAsync(MappingKeys.Customer, mapDict);
        var fromAccount = await _db.Accounts.FindAsync(fromAccountId);

        var now = TimeHelper.GetEgyptTime();
        var vNo = await seq.NextAsync("RV");
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        var userName = User.FindFirstValue(ClaimTypes.Name) ?? User.FindFirstValue("FullName") ?? "Staff";

        var newRemaining = Math.Max(0m, Math.Round(order.TotalAmount - (order.PaidAmount + dto.Amount), 2));
        var desc = string.IsNullOrWhiteSpace(dto.Note)
            ? $"تحصيل دفعة ({dto.PaymentMethod}) على الطلب #{order.OrderNumber} | المتبقي: {newRemaining:N2} ج.م"
            : $"{dto.Note.Trim()} - طلب #{order.OrderNumber}";

        var voucherMethod = dto.PaymentMethod switch
        {
            PaymentMethod.InstaPay => VoucherPaymentMethod.InstaPay,
            PaymentMethod.Vodafone => VoucherPaymentMethod.Vodafone,
            PaymentMethod.Bank or PaymentMethod.CreditCard => VoucherPaymentMethod.BankTransfer,
            _ => VoucherPaymentMethod.Cash
        };

        var voucher = new ReceiptVoucher
        {
            VoucherNumber = vNo,
            VoucherDate = now,
            Amount = dto.Amount,
            CashAccountId = cashAccountId.Value,
            FromAccountId = fromAccountId,
            CustomerId = order.CustomerId,
            PaymentMethod = voucherMethod,
            Description = desc,
            AttachmentUrl = dto.AttachmentUrl,
            CostCenter = order.Source,
            BranchId = order.BranchId,
            CreatedByUserId = userId,
            CreatedAt = now,
            OrderId = order.Id
        };
        if (fromAccount != null) voucher.FromAccount = fromAccount;
        _db.ReceiptVouchers.Add(voucher);

        order.Payments.Add(new OrderPayment
        {
            OrderId = order.Id,
            Method = dto.PaymentMethod,
            Amount = Math.Round(dto.Amount, 2),
            Reference = voucher.VoucherNumber,
            Notes = dto.Note,
            IsPosted = true,
            CreatedAt = now
        });

        var wasUnpaid = order.PaidAmount <= 0.01m;
        order.PaidAmount = Math.Round(order.PaidAmount + dto.Amount, 2);
        order.PaymentStatus = order.PaidAmount >= order.TotalAmount - 0.01m
            ? PaymentStatus.Paid
            : PaymentStatus.PartiallyPaid;
        // 🛡️ Keep PaymentMethod as Cash/Mixed if this is only a partial deposit on a COD order so Delivered properly marks the COD remainder as collected!
        if (order.PaymentStatus == PaymentStatus.Paid && (wasUnpaid || order.PaymentMethod == PaymentMethod.Cash || order.PaymentMethod == PaymentMethod.Credit))
        {
            order.PaymentMethod = dto.PaymentMethod;
        }
        else if (order.PaymentStatus == PaymentStatus.PartiallyPaid && order.PaymentMethod == PaymentMethod.Credit)
        {
            order.PaymentMethod = dto.PaymentMethod;
        }
        if (!string.IsNullOrWhiteSpace(dto.AttachmentUrl) && string.IsNullOrWhiteSpace(order.AttachmentUrl))
        {
            order.AttachmentUrl = dto.AttachmentUrl;
        }
        order.UpdatedAt = now;

        _db.OrderStatusHistories.Add(new OrderStatusHistory
        {
            OrderId = order.Id,
            Status = order.Status,
            Note = $"استلام دفعة بقيمة {dto.Amount:N2} ج.م ({dto.PaymentMethod}) — المدفوع: {order.PaidAmount:N2} | المتبقي: {newRemaining:N2} ج.م",
            ChangedByUserId = userId,
            ChangedByName = userName,
            CreatedAt = now
        });

        await _db.SaveChangesAsync();

        try { await accounting.PostReceiptVoucherAsync(voucher, order.Id); } catch { /* voucher persisted */ }
        try { BackgroundJob.Enqueue<IAccountingService>(a => a.SyncEntityBalancesAsync()); } catch { }
        try
        {
            await _audit.LogAsync("RecordOrderPayment", "Order", id.ToString(),
                $"Recorded payment of {dto.Amount:N2} ({dto.PaymentMethod}) for order #{order.OrderNumber}. Paid: {order.PaidAmount:N2}, Remaining: {newRemaining:N2}",
                userId, userName);
        }
        catch { }

        await EditNotificationHelper.TryNotifyAsync(
            HttpContext, User,
            $"تحصيل دفعة #{order.OrderNumber}",
            $"Payment Collected #{order.OrderNumber}",
            $"تم تحصيل {dto.Amount:N2} ج.م على الطلب #{order.OrderNumber} (المتبقي: {newRemaining:N2} ج.م)",
            $"collected {dto.Amount:N2} on order #{order.OrderNumber} (remaining {newRemaining:N2})",
            order.Id, $"/admin/orders?viewId={order.Id}");

        WhatsAppSecretHelper.EnqueueOrderPaymentWhatsAppAsync(
            _scopeFactory, _logger, order.Id, dto.Amount, dto.PaymentMethod.ToString());

        return Ok(new
        {
            voucherNumber = voucher.VoucherNumber,
            amount = voucher.Amount,
            paidAmount = order.PaidAmount,
            remainingAmount = newRemaining,
            paymentStatus = order.PaymentStatus.ToString(),
            message = "تم تسجيل الدفعة وإرسال إشعار الواتساب للعميل بنجاح."
        });
    }


    // POST /api/orders/{id}/archive 
    // POST /api/orders/{id}/unarchive 
    // POST /api/orders/archive-batch 
    // GET  /api/orders/archived 
    [HttpPost("{id}/archive")]
    [RequirePermission(ModuleKeys.Orders, requireEdit: true)]
    public async Task<IActionResult> Archive(int id)
    {
        var order = await _db.Orders.FindAsync(id);
        if (order == null) return NotFound();
        order.IsArchived = true;
        order.ArchivedAt = TimeHelper.GetEgyptTime();
        await _db.SaveChangesAsync();
        try { await _audit.LogAsync("ArchiveOrder", "Order", id.ToString(), $"Archived order #{order.OrderNumber}", User.FindFirstValue(ClaimTypes.NameIdentifier), User.FindFirstValue(ClaimTypes.Name)); } catch { }
        return Ok(new { message = _translator.Get("Orders.Archived") });
    }

    [HttpPost("{id}/unarchive")]
    [RequirePermission(ModuleKeys.Orders, requireEdit: true)]
    public async Task<IActionResult> Unarchive(int id)
    {
        var order = await _db.Orders.FindAsync(id);
        if (order == null) return NotFound();
        order.IsArchived = false;
        order.ArchivedAt = null;
        await _db.SaveChangesAsync();
        try { await _audit.LogAsync("UnarchiveOrder", "Order", id.ToString(), $"Unarchived order #{order.OrderNumber}", User.FindFirstValue(ClaimTypes.NameIdentifier), User.FindFirstValue(ClaimTypes.Name)); } catch { }
        return Ok(new { message = _translator.Get("Orders.Unarchived") });
    }

    [HttpPost("{id}/close-courier-compensation")]
    [RequirePermission(ModuleKeys.Orders, requireEdit: true)]
    public async Task<IActionResult> CloseCourierCompensation(int id, [FromBody] CloseCourierCompensationDto dto)
    {
        try
        {
            var userId = User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "System";
            var updated = await _orderService.CloseCourierCompensationAsync(id, dto, userId);
            try
            {
                await _audit.LogAsync("CloseCourierCompensation", "Order", id.ToString(),
                    $"Closed order #{updated.OrderNumber} as CourierCompensated (Comp={dto.CompensationAmount}, InSettlement={dto.IsInSettlement})",
                    userId, User.FindFirstValue(ClaimTypes.Name));
            }
            catch { }
            return Ok(updated);
        }
        catch (KeyNotFoundException ex)
        {
            return NotFound(new { message = ex.Message });
        }
        catch (Exception ex)
        {
            return BadRequest(new { message = ex.Message });
        }
    }

    [HttpPost("archive-batch")]
    [RequirePermission(ModuleKeys.Orders, requireEdit: true)]
    public async Task<IActionResult> ArchiveBatch([FromBody] ArchiveBatchDto dto)
    {
        if (dto.Ids == null || dto.Ids.Length == 0)
            return BadRequest(new { message = _translator.Get("Orders.NoIdsProvided") });

        var shouldArchive = dto.Archive ?? true;
        var orders = await _db.Orders
            .Where(o => dto.Ids.Contains(o.Id) && o.IsArchived != shouldArchive)
            .ToListAsync();

        var now = TimeHelper.GetEgyptTime();
        foreach (var o in orders)
        {
            o.IsArchived = shouldArchive;
            o.ArchivedAt = shouldArchive ? now : null;
        }
        await _db.SaveChangesAsync();
        try { await _audit.LogAsync("ArchiveBatchOrder", "Order", "", $"Batch archived/unarchived {orders.Count} orders. Status: {shouldArchive}", User.FindFirstValue(ClaimTypes.NameIdentifier), User.FindFirstValue(ClaimTypes.Name)); } catch { }
        return Ok(new { processed = orders.Count, archived = shouldArchive });
    }

    [HttpPost("repost-missing-journals")]
    [RequirePermission(ModuleKeys.Orders)]
    public async Task<IActionResult> RepostMissingJournals([FromServices] IBackfillService backfill)
    {
        var res = await backfill.PostMissingOrdersAsync();
        return Ok(new { message = $"تم إنشاء قيود مبيعات أوتوماتيكية لعدد {res.Success} طلب من إجمالي {res.Total} طلبات مفقودة.", res.Total, res.Success, res.Failed, res.Errors });
    }

    [HttpPost("repost-journal-by-number/{orderNumber}")]
    [RequirePermission(ModuleKeys.Orders)]
    public async Task<IActionResult> RepostJournalByNumber(string orderNumber, [FromServices] IAccountingService accounting)
    {
        var order = await _db.Orders
            .Include(o => o.Items)
            .Include(o => o.Customer)
            .Include(o => o.Payments)
            .FirstOrDefaultAsync(o => o.OrderNumber == orderNumber);

        if (order == null)
            return NotFound("الطلب غير موجود.");

        await accounting.PostSalesOrderAsync(order);
        if (order.PaidAmount > 0)
        {
            try { await accounting.PostOrderPaymentAsync(order); } catch { }
        }

        return Ok(new { message = $"تم إنشاء وتأكيد قيد المبيعات بنجاح للطلب {order.OrderNumber}." });
    }

    [HttpGet("archived")]
    [RequirePermission(ModuleKeys.Orders)]
    [AllowPosAccess]
    public async Task<IActionResult> GetArchived(
        [FromQuery] string?   search   = null,
        [FromQuery] DateTime? fromDate = null,
        [FromQuery] DateTime? toDate   = null,
        [FromQuery] int page           = 1,
        [FromQuery] int pageSize       = 20)
    {
        pageSize = Math.Clamp(pageSize, 1, 100);
        var from = fromDate?.Date;
        var to   = toDate?.Date.AddDays(1).AddTicks(-1);

        var q = _db.Orders.AsNoTracking().Where(o => o.IsArchived).Include(o => o.Customer).AsQueryable();
        if (from.HasValue) q = q.Where(o => o.ArchivedAt >= from);
        if (to.HasValue)   q = q.Where(o => o.ArchivedAt <= to);
        if (!string.IsNullOrEmpty(search))
        {
            var s = search.Trim().TrimStart('#').Trim();
            var isNumeric = int.TryParse(s, out var numId);
            var matchingCustomerIds = await _customerService.SearchCustomerIdsAsync(s);
            if (matchingCustomerIds.Count > 0)
            {
                q = q.Where(o => o.OrderNumber.Contains(s)
                               || (isNumeric && o.Id == numId)
                               || (o.Customer != null && o.Customer.FullName.Contains(s))
                               || matchingCustomerIds.Contains(o.CustomerId));
            }
            else
            {
                q = q.Where(o => o.OrderNumber.Contains(s)
                               || (isNumeric && o.Id == numId)
                               || (o.Customer != null && o.Customer.FullName.Contains(s)));
            }
        }

        var total = await q.CountAsync();
        var items = await q.OrderByDescending(o => o.ArchivedAt).Skip((page - 1) * pageSize).Take(pageSize)
            .Select(o => new {
                o.Id, o.OrderNumber,
                Status = o.Status.ToString(),
                o.TotalAmount, o.PaidAmount, o.CreatedAt, o.ArchivedAt,
                CustomerId = o.CustomerId,
                CustomerName  = o.Customer != null ? o.Customer.FullName : null,
                CustomerPhone = o.Customer != null ? o.Customer.Phone    : null,
            }).ToListAsync();

        return Ok(new { items, totalCount = total, totalPages = (int)Math.Ceiling((double)total / pageSize), page, pageSize });
    }

    private string GetClientIpAddress()
    {
        // 1. Cloudflare connecting IP
        if (Request.Headers.TryGetValue("CF-Connecting-IP", out var cfIp))
        {
            return cfIp.ToString();
        }

        // 2. X-Forwarded-For (load balancer proxies)
        if (Request.Headers.TryGetValue("X-Forwarded-For", out var forwardedIps))
        {
            var ipList = forwardedIps.ToString();
            if (!string.IsNullOrWhiteSpace(ipList))
            {
                var firstIp = ipList.Split(',').FirstOrDefault()?.Trim();
                if (!string.IsNullOrWhiteSpace(firstIp))
                {
                    return firstIp;
                }
            }
        }

        return HttpContext.Connection.RemoteIpAddress?.ToString() ?? "";
    }

    [HttpPost("draft-cart")]
    [AllowAnonymous]
    public async Task<IActionResult> SaveDraftCart([FromBody] GuestDraftCartDto dto)
    {
        if (dto == null || string.IsNullOrWhiteSpace(dto.Phone) || string.IsNullOrWhiteSpace(dto.Name))
        {
            return BadRequest("Name and phone are required.");
        }

        var phone = dto.Phone.Trim();
        var name = dto.Name.Trim();

        // 1. Get or create Customer
        var phoneHash = Sportive.API.Models.Customer.EncryptionHelper?.ComputeSearchHash(phone) ?? phone;
        var generatedEmail = $"{phone}@sportive.com";
        var emailHash = Sportive.API.Models.Customer.EncryptionHelper?.ComputeSearchHash(generatedEmail) ?? generatedEmail;

        var customer = await _db.Customers.FirstOrDefaultAsync(c => c.PhoneHash == phoneHash || c.EmailHash == emailHash);
        if (customer == null)
        {
            customer = new Customer
            {
                FullName = name,
                Phone = phone,
                Email = generatedEmail,
                CreatedAt = TimeHelper.GetEgyptTime(),
                IsActive = true
            };
            _db.Customers.Add(customer);
            await _db.SaveChangesAsync();
        }

        // 2. Clear existing cart items
        var oldItems = await _db.CartItems.Where(c => c.CustomerId == customer.Id).ToListAsync();
        _db.CartItems.RemoveRange(oldItems);

        // 3. Add new cart items
        if (dto.Items != null && dto.Items.Any())
        {
            foreach (var item in dto.Items)
            {
                if (item.Quantity <= 0) continue;
                _db.CartItems.Add(new CartItem
                {
                    CustomerId = customer.Id,
                    ProductId = item.ProductId,
                    ProductVariantId = item.ProductVariantId > 0 ? item.ProductVariantId : null,
                    Quantity = item.Quantity,
                    CreatedAt = TimeHelper.GetEgyptTime()
                });
            }
        }

        await _db.SaveChangesAsync();
        return Ok(new { success = true });
    }

    
    public class GuestDraftCartDto
    {
        public string Name { get; set; } = string.Empty;
        public string Phone { get; set; } = string.Empty;
        public List<GuestDraftCartItemDto> Items { get; set; } = new();
    }

    public class GuestDraftCartItemDto
    {
        public int ProductId { get; set; }
        public int? ProductVariantId { get; set; }
        public int Quantity { get; set; }
    }

    public class GenerateCartCouponDto
    {
        public string DiscountType { get; set; } = "Percentage"; // "Percentage" or "FixedAmount"
        public decimal DiscountValue { get; set; } = 10;
        public int ValidityHours { get; set; } = 48;
    }

    public class LogReminderDto
    {
        public string? CouponCode { get; set; }
    }

    [HttpPost("abandoned-carts/{customerId}/generate-coupon")]
    [RequirePermission(ModuleKeys.ReportsMain + "," + ModuleKeys.Dashboard)]
    public async Task<IActionResult> GenerateAbandonedCartCoupon(int customerId, [FromBody] GenerateCartCouponDto dto)
    {
        var customer = await _db.Customers.FirstOrDefaultAsync(c => c.Id == customerId);
        if (customer == null) return NotFound("Customer not found");

        // Generate a unique coupon code
        var randomSuffix = Guid.NewGuid().ToString("N").Substring(0, 5).ToUpper();
        var prefix = dto.DiscountType == "Percentage" ? $"GIFT{(int)dto.DiscountValue}" : "GIFT";
        var couponCode = $"{prefix}-{randomSuffix}";

        // Save Coupon
        var coupon = new Coupon
        {
            Code = couponCode,
            DescriptionAr = $"خصم سلة متروكة للعميل {customer.FullName}",
            DescriptionEn = $"Abandoned cart discount for {customer.FullName}",
            DiscountType = dto.DiscountType == "FixedAmount" ? DiscountType.FixedAmount : DiscountType.Percentage,
            DiscountValue = dto.DiscountValue,
            MaxUsageCount = 1,
            CurrentUsageCount = 0,
            ExpiresAt = TimeHelper.GetEgyptTime().AddHours(dto.ValidityHours),
            IsActive = true
        };

        _db.Coupons.Add(coupon);

        // Update Customer Abandoned Cart state
        customer.AbandonedCartCouponCode = couponCode;
        customer.IsAbandonedCartRecovered = false;
        
        // Calculate current cart value
        var cartItems = await _db.CartItems.AsNoTracking()
            .Include(c => c.Product)
            .Include(c => c.ProductVariant)
            .Where(c => c.CustomerId == customerId && c.Product != null)
            .ToListAsync();
        
        decimal cartValue = cartItems.Sum(c => (decimal)c.Quantity * ((c.Product?.Price ?? 0) + (c.ProductVariant?.PriceAdjustment ?? 0)));
        customer.AbandonedCartValue = cartValue;

        await _db.SaveChangesAsync();

        return Ok(new {
            couponCode = coupon.Code,
            discountValue = coupon.DiscountValue,
            discountType = coupon.DiscountType.ToString(),
            expiresAt = coupon.ExpiresAt
        });
    }

    [HttpPost("abandoned-carts/{customerId}/log-reminder")]
    [RequirePermission(ModuleKeys.ReportsMain + "," + ModuleKeys.Dashboard)]
    public async Task<IActionResult> LogAbandonedCartReminder(int customerId, [FromBody] LogReminderDto dto)
    {
        var customer = await _db.Customers.FirstOrDefaultAsync(c => c.Id == customerId);
        if (customer == null) return NotFound("Customer not found");

        customer.AbandonedCartReminderSentAt = TimeHelper.GetEgyptTime();
        if (!string.IsNullOrEmpty(dto.CouponCode))
        {
            customer.AbandonedCartCouponCode = dto.CouponCode;
        }

        // Calculate current cart value
        var cartItems = await _db.CartItems.AsNoTracking()
            .Include(c => c.Product)
            .Include(c => c.ProductVariant)
            .Where(c => c.CustomerId == customerId && c.Product != null)
            .ToListAsync();
        
        decimal cartValue = cartItems.Sum(c => (decimal)c.Quantity * ((c.Product?.Price ?? 0) + (c.ProductVariant?.PriceAdjustment ?? 0)));
        customer.AbandonedCartValue = cartValue;
        customer.IsAbandonedCartRecovered = false;

        await _db.SaveChangesAsync();
        return Ok(new { success = true });
    }

    [HttpPatch("{id}/bosta-shipment")]
    [RequirePermission(ModuleKeys.Orders + "," + ModuleKeys.OrdersMain + "," + ModuleKeys.OnlineStore + "," + ModuleKeys.OnlineOrders)]
    public async Task<IActionResult> UpdateBostaShipment(int id, [FromBody] UpdateBostaShipmentDto dto)
    {
        var order = await _db.Orders.Include(o => o.Customer).FirstOrDefaultAsync(o => o.Id == id);
        if (order == null) return NotFound();

        bool isNewTracking = string.IsNullOrWhiteSpace(order.BostaTrackingNumber) && !string.IsNullOrWhiteSpace(dto.BostaTrackingNumber);

        order.BostaDeliveryId = dto.BostaDeliveryId;
        order.BostaTrackingNumber = dto.BostaTrackingNumber;
        order.BostaShipmentStatus = dto.BostaShipmentStatus;
        order.BostaAwbUrl = dto.BostaAwbUrl;

        order.ShippingCarrierName = dto.ShippingCarrierName ?? order.ShippingCarrierName;
        order.ShippingTrackingNumber = dto.ShippingTrackingNumber ?? order.ShippingTrackingNumber;
        order.ShippingType = dto.ShippingType ?? order.ShippingType;
        order.ShippingCompanyId = dto.ShippingCompanyId ?? order.ShippingCompanyId;

        await _db.SaveChangesAsync();

        if (!string.IsNullOrWhiteSpace(order.BostaTrackingNumber) || !string.IsNullOrWhiteSpace(order.BostaDeliveryId))
        {
            try
            {
                await Sportive.API.Controllers.WhatsAppChatController.SyncChatStatusForCustomerAsync(_db, order.CustomerId, "shipped", "BostaShipment");
            }
            catch { }
        }

        if (isNewTracking && order.Source != OrderSource.POS && order.Customer != null)
        {
            var orderNo = order.OrderNumber;
            var trackingNo = order.BostaTrackingNumber!.Trim();
            var custPhone = order.Customer.Phone;
            var custSecPhone = order.Customer.SecondaryPhone;
            var custName = order.Customer.FullName ?? "عميلنا العزيز";
            _ = Task.Run(async () =>
            {
                try
                {
                    using var scope = _scopeFactory.CreateScope();
                    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                    var waApi = scope.ServiceProvider.GetRequiredService<IWhatsAppApiService>();
                    var storeSettings = await db.StoreInfo.AsNoTracking().FirstOrDefaultAsync(s => s.StoreConfigId == 1);
                    var storeCountry = CountryPricingHelper.ResolveTenantCountry(storeSettings);
                    var targetPhone = PhoneNumberHelper.ResolveCustomerWhatsAppPhone(custPhone, custSecPhone, storeCountry);
                    if (!string.IsNullOrEmpty(targetPhone))
                    {
                        var trackUrl = $"https://bosta.co/tracking-shipments?shipmentNumber={Uri.EscapeDataString(trackingNo)}";
                        var msg = $"أهلاً {custName}، تم شحن طلبك رقم #{orderNo} عبر شركة بوسطة 🚚\nرقم التتبع: {trackingNo}\nرابط متابعة الشحنة:\n{trackUrl}";
                        await waApi.SendWhatsAppMessageAsync(targetPhone, msg, false);
                    }
                }
                catch { }
            });
        }

        try
        {
            string userId = User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "";
            string userName = User.FindFirstValue(ClaimTypes.Name) ?? "";
            await _audit.LogAsync("UpdateBostaShipment", "Order", id.ToString(), $"Updated Bosta Shipment Tracking #{dto.BostaTrackingNumber}", userId, userName);
        }
        catch { }

        return Ok(new { message = "Bosta shipment tracking info updated successfully", orderId = id, trackingNumber = order.BostaTrackingNumber });
    }

    [HttpGet("{id}/bosta-awb")]
    [AllowAnonymous]
    public async Task<IActionResult> GetBostaAwb(int id)
    {
        var order = await _db.Orders.FirstOrDefaultAsync(o => o.Id == id);
        if (order == null || string.IsNullOrEmpty(order.BostaDeliveryId))
            return NotFound("Order or Bosta Delivery ID not found.");

        var storeSettings = await _db.StoreInfo.AsNoTracking().FirstOrDefaultAsync(s => s.StoreConfigId == 1);
        var orderCompany = order.ShippingCompanyId.HasValue
            ? await _db.ShippingCompanies.AsNoTracking().FirstOrDefaultAsync(c => c.Id == order.ShippingCompanyId.Value)
            : null;

        string? apiKey = !string.IsNullOrWhiteSpace(orderCompany?.ApiKey)
            ? orderCompany.ApiKey
            : storeSettings?.BostaApiKey;
        bool useSandbox = !string.IsNullOrWhiteSpace(orderCompany?.ApiKey)
            ? orderCompany.UseSandbox
            : (storeSettings?.BostaUseSandbox ?? false);

        if (string.IsNullOrEmpty(apiKey))
            return BadRequest("Bosta API Key is not configured.");

        string baseUrl = useSandbox ? "https://stg-api.bosta.co" : "https://api.bosta.co";
        using var client = new System.Net.Http.HttpClient();
        client.DefaultRequestHeaders.Add("Authorization", apiKey);

        var response = await client.GetAsync($"{baseUrl}/api/v2/deliveries/awb/{order.BostaDeliveryId}");
        if (!response.IsSuccessStatusCode)
        {
            var errorContent = await response.Content.ReadAsStringAsync();
            return StatusCode((int)response.StatusCode, $"Failed to fetch AWB PDF from Bosta. Status: {response.StatusCode}. Details: {errorContent}");
        }

        var pdfBytes = await response.Content.ReadAsByteArrayAsync();
        return File(pdfBytes, "application/pdf", $"bosta-awb-{order.OrderNumber}.pdf");
    }

    /// <summary>
    /// مزامنة ومعالجة القيود المحاسبية للطلبات السابقة المسلمة تلقائياً (Delivered / Unsettled)
    /// GET/POST /api/orders/accounting/reconcile-delivered
    /// </summary>
    [HttpGet("accounting/reconcile-delivered")]
    [HttpPost("accounting/reconcile-delivered")]
    [Authorize(Roles = "Admin,SuperAdmin")]
    public async Task<IActionResult> ReconcileDeliveredOrdersAccounting([FromQuery] int? daysLimit = null)
    {
        var accounting = HttpContext.RequestServices.GetRequiredService<IAccountingService>();
        
        var query = _db.Orders
            .AsSplitQuery()
            .Include(o => o.Customer)
            .Include(o => o.Payments)
            .Where(o => o.Status == OrderStatus.Delivered && !o.IsSettledWithCourier && o.Source != OrderSource.POS);

        if (daysLimit.HasValue && daysLimit.Value > 0)
        {
            var limitDate = TimeHelper.GetEgyptTime().AddDays(-daysLimit.Value);
            query = query.Where(o => o.CreatedAt >= limitDate);
        }

        var deliveredOrders = await query.ToListAsync();

        // Get existing DELV-CUST entries
        var existingRefs = await _db.JournalEntries
            .Where(e => e.Reference != null && e.Reference.StartsWith("DELV-CUST-") && e.Status == JournalEntryStatus.Posted)
            .Select(e => e.Reference!)
            .ToListAsync();

        int createdCount = 0;
        int skippedCount = 0;
        var errorOrders = new List<string>();

        foreach (var order in deliveredOrders)
        {
            var expectedRef = $"DELV-CUST-{order.OrderNumber}";
            if (existingRefs.Contains(expectedRef))
            {
                skippedCount++;
                continue;
            }

            try
            {
                await accounting.PostSuccessfulDeliveryAccountingAsync(order);
                createdCount++;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[Reconciliation] Failed to post delivery accounting for order #{OrderNumber}", order.OrderNumber);
                errorOrders.Add(order.OrderNumber);
            }
        }

        return Ok(new {
            success = true,
            totalChecked = deliveredOrders.Count,
            entriesCreated = createdCount,
            alreadyUpToDate = skippedCount,
            errors = errorOrders,
            message = $"تمت المزامنة بنجاح: تم إنشاء {createdCount} قيد نقل مديونية، و {skippedCount} طلب كان محدثاً مسبقاً."
        });
    }

    


    /// <summary>
    /// مؤشر نسبة الاستلام المزدوج للعميل (سجل المتجر الداخلي + سجل شبكة بوسطة)
    /// GET /api/orders/customer-delivery-stats?phone=...&customerId=...
    /// </summary>
    [HttpGet("customer-delivery-stats")]
    public async Task<IActionResult> GetCustomerDeliveryStats([FromQuery] string? phone, [FromQuery] int? customerId)
    {
        if (string.IsNullOrWhiteSpace(phone) && !customerId.HasValue)
            return BadRequest("Phone or CustomerId is required.");

        var cleanPhone = (phone ?? "").Trim();
        if (cleanPhone.StartsWith("+2")) cleanPhone = cleanPhone.Substring(2);
        if (cleanPhone.StartsWith("20") && cleanPhone.Length > 10) cleanPhone = cleanPhone.Substring(2);
        var phoneSuffix = cleanPhone.Length >= 9 ? cleanPhone.Substring(cleanPhone.Length - 9) : cleanPhone;

        string cacheKey = $"cust_delivery_stats_v3_{phoneSuffix}_{customerId}";
        if (_cache.TryGetValue(cacheKey, out object? cached) && cached != null)
        {
            return Ok(cached);
        }

        // 1. Internal Store Stats
        var storeOrdersQuery = _db.Orders.AsNoTracking();
        if (customerId.HasValue && customerId.Value > 0)
        {
            storeOrdersQuery = storeOrdersQuery.Where(o => o.CustomerId == customerId.Value);
        }
        else if (!string.IsNullOrEmpty(phoneSuffix) && phoneSuffix.Length >= 7)
        {
            storeOrdersQuery = storeOrdersQuery.Where(o => o.Customer != null && o.Customer.Phone != null && (o.Customer.Phone.EndsWith(phoneSuffix) || o.Customer.Phone.Contains(phoneSuffix)));
        }
        else
        {
            return BadRequest("Valid Phone or CustomerId is required.");
        }

        var storeOrders = await storeOrdersQuery
            .OrderByDescending(o => o.Id)
            .Take(50)
            .Select(o => new { 
                o.Id, 
                o.Status, 
                o.TotalAmount,
                o.BostaDeliveryId,
                o.BostaTrackingNumber,
                o.BostaShipmentStatus,
                o.ShippingType,
                o.ShippingCarrierName
            })
            .ToListAsync();

        int storeTotal = storeOrders.Count;
        int storeDelivered = storeOrders.Count(o => o.Status == OrderStatus.Delivered);
        int storeReturned = storeOrders.Count(o => o.Status == OrderStatus.Returned || o.Status == OrderStatus.PartiallyReturned || o.Status == OrderStatus.ReturnInShipping);
        int storeInTransit = storeOrders.Count(o => o.Status == OrderStatus.OutForDelivery);
        int storeCancelled = storeOrders.Count(o => o.Status == OrderStatus.Cancelled);

        decimal? storeRate = null;
        int completedShipments = storeDelivered + storeReturned;
        if (completedShipments > 0)
        {
            storeRate = Math.Round((decimal)storeDelivered / completedShipments * 100m, 1);
        }

        string storeBadge = "new";
        if (completedShipments == 0 && storeInTransit > 0)
        {
            storeBadge = "in_transit";
        }
        else if (completedShipments > 0)
        {
            if (storeRate >= 85m) storeBadge = "trusted";
            else if (storeRate >= 60m) storeBadge = "normal";
            else storeBadge = "risky";
        }

        // 2. Bosta Deliverability Stats (via Bosta API & Internal Bosta Shipments)
        var storeSettings = await _db.StoreInfo.AsNoTracking().FirstOrDefaultAsync(x => x.StoreConfigId == 1)
                         ?? await _db.StoreInfo.AsNoTracking().FirstOrDefaultAsync();

        bool isBostaConfigured = storeSettings != null && !string.IsNullOrEmpty(storeSettings.BostaApiKey);

        // Calculate store orders shipped with Bosta
        var bostaStoreOrders = storeOrders.Where(o => 
            !string.IsNullOrEmpty(o.BostaDeliveryId) || 
            !string.IsNullOrEmpty(o.BostaTrackingNumber) || 
            (o.ShippingCarrierName != null && o.ShippingCarrierName.Contains("بوسطة")) ||
            (o.ShippingType != null && o.ShippingType.Equals("Bosta", StringComparison.OrdinalIgnoreCase))
        ).ToList();

        int bTotal = bostaStoreOrders.Count;
        int bDelivered = bostaStoreOrders.Count(o => o.Status == OrderStatus.Delivered);
        int bReturned = bostaStoreOrders.Count(o => o.Status == OrderStatus.Returned || o.Status == OrderStatus.PartiallyReturned || o.Status == OrderStatus.ReturnInShipping);
        int bTransit = bostaStoreOrders.Count(o => o.Status == OrderStatus.OutForDelivery);

        if (isBostaConfigured && !string.IsNullOrEmpty(phoneSuffix))
        {
            try
            {
                string baseUrl = storeSettings!.BostaUseSandbox ? "https://stg-api.bosta.co" : "https://api.bosta.co";
                var searchPayload = System.Text.Json.JsonSerializer.Serialize(new { phone = cleanPhone });
                using var request = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/v2/deliveries/search")
                {
                    Content = new StringContent(searchPayload, System.Text.Encoding.UTF8, "application/json")
                };
                request.Headers.Add("Authorization", storeSettings.BostaApiKey);
                var bostaRes = await _bostaHttpClient.SendAsync(request);

                if (bostaRes.IsSuccessStatusCode)
                {
                    var json = await bostaRes.Content.ReadAsStringAsync();
                    using var doc = System.Text.Json.JsonDocument.Parse(json);
                    if (doc.RootElement.TryGetProperty("data", out var dataEl) && dataEl.TryGetProperty("deliveries", out var delArray))
                    {
                        int apiMatchedCount = 0;
                        int apiDelivered = 0;
                        int apiReturned = 0;
                        int apiTransit = 0;

                        foreach (var d in delArray.EnumerateArray())
                        {
                            // CRITICAL: Filter each delivery by receiver phone!
                            string rPhone = "";
                            if (d.TryGetProperty("receiver", out var recEl))
                            {
                                if (recEl.TryGetProperty("phone", out var pEl)) rPhone = pEl.GetString() ?? "";
                                if (string.IsNullOrEmpty(rPhone) && recEl.TryGetProperty("secPhone", out var spEl)) rPhone = spEl.GetString() ?? "";
                            }

                            var cleanRPhone = rPhone.Replace("+2", "").Replace(" ", "").Trim();
                            if (string.IsNullOrEmpty(cleanRPhone) || (!cleanRPhone.EndsWith(phoneSuffix) && !cleanRPhone.Contains(phoneSuffix)))
                            {
                                // Does NOT belong to this customer - skip!
                                continue;
                            }

                            apiMatchedCount++;
                            string stateVal = "";
                            if (d.TryGetProperty("state", out var stateEl))
                            {
                                if (stateEl.TryGetProperty("value", out var valEl))
                                    stateVal = valEl.GetString() ?? "";
                            }
                            else if (d.TryGetProperty("status", out var statEl))
                            {
                                stateVal = statEl.GetString() ?? "";
                            }

                            var sLower = stateVal.ToLower();
                            if (sLower.Contains("deliver")) apiDelivered++;
                            else if (sLower.Contains("return") || sLower.Contains("cancel") || sLower.Contains("exception") || sLower.Contains("terminat")) apiReturned++;
                            else if (sLower.Contains("transit") || sLower.Contains("out") || sLower.Contains("pending") || sLower.Contains("route")) apiTransit++;
                        }

                        if (apiMatchedCount > 0)
                        {
                            bTotal = Math.Max(bTotal, apiMatchedCount);
                            bDelivered = Math.Max(bDelivered, apiDelivered);
                            bReturned = Math.Max(bReturned, apiReturned);
                            bTransit = Math.Max(bTransit, apiTransit);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to query Bosta API for phone {Phone}", phoneSuffix);
            }
        }

        decimal? bRate = null;
        int bCompleted = bDelivered + bReturned;
        if (bCompleted > 0)
        {
            bRate = Math.Round((decimal)bDelivered / bCompleted * 100m, 1);
        }

        string bBadge = "no_data";
        string bRisk = "low";
        if (bCompleted > 0)
        {
            if (bRate >= 85m) { bBadge = "trusted"; bRisk = "low"; }
            else if (bRate >= 60m) { bBadge = "normal"; bRisk = "medium"; }
            else { bBadge = "risky"; bRisk = "high"; }
        }

        var bostaStats = new
        {
            available = isBostaConfigured,
            connected = isBostaConfigured,
            totalShipments = bTotal,
            delivered = bDelivered,
            returned = bReturned,
            inTransit = bTransit,
            rate = bRate,
            badge = bBadge,
            riskLevel = bRisk
        };

        var result = new
        {
            phone = phoneSuffix,
            store = new
            {
                total = storeTotal,
                delivered = storeDelivered,
                returned = storeReturned,
                inTransit = storeInTransit,
                cancelled = storeCancelled,
                rate = storeRate,
                badge = storeBadge
            },
            bosta = bostaStats
        };

        _cache.Set(cacheKey, result, TimeSpan.FromMinutes(30));
        return Ok(result);
    }

    /// <summary>
    /// GET /api/orders/customer-orders?customerId=...&phone=...&name=...
    /// جلب كامل طلبات العميل لعرضها في بروفيل العميل بغض النظر عن فلاتر لوحة التحكم الحالية
    /// </summary>
    [HttpGet("customer-orders")]
    [RequirePermission(ModuleKeys.Orders + "," + ModuleKeys.OrdersMain + "," + ModuleKeys.OnlineStore + "," + ModuleKeys.OnlineOrders)]
    public async Task<IActionResult> GetCustomerOrders([FromQuery] int? customerId, [FromQuery] string? phone, [FromQuery] string? name)
    {
        if (!customerId.HasValue && string.IsNullOrWhiteSpace(phone) && string.IsNullOrWhiteSpace(name))
            return BadRequest("CustomerId, Phone or Name is required.");

        var query = _db.Orders
            .AsNoTracking()
            .Include(o => o.Customer)
            .Include(o => o.Items)
            .Where(o => !o.OrderNumber.EndsWith("-RTN"))
            .AsQueryable();

        // 1. Resolve Customer ID if missing but phone is provided
        int? targetCustomerId = customerId;
        if (!targetCustomerId.HasValue && !string.IsNullOrWhiteSpace(phone))
        {
            var phoneIds = await _customerService.GetCustomerIdsByPhoneAsync(phone);
            if (phoneIds.Count > 0)
            {
                targetCustomerId = phoneIds[0];
            }
            else
            {
                var cleanPhone = phone.Trim().Replace(" ", "").Replace("-", "");
                var pHash = Customer.EncryptionHelper?.ComputeSearchHash(cleanPhone) ?? cleanPhone;
                string intlPhone = cleanPhone.StartsWith("0") ? "2" + cleanPhone : cleanPhone.StartsWith("2") ? cleanPhone : "2" + cleanPhone;
                var pHashIntl = Customer.EncryptionHelper?.ComputeSearchHash(intlPhone) ?? intlPhone;

                var cust = await _db.Customers
                    .AsNoTracking()
                    .Where(c => c.PhoneHash == pHash || c.PhoneHash == pHashIntl)
                    .Select(c => (int?)c.Id)
                    .FirstOrDefaultAsync();

                if (cust.HasValue) targetCustomerId = cust.Value;
            }
        }

        if (targetCustomerId.HasValue && targetCustomerId.Value > 0)
        {
            query = query.Where(o => o.CustomerId == targetCustomerId.Value);
        }
        else if (!string.IsNullOrWhiteSpace(phone))
        {
            var cleanPhone = phone.Trim().Replace(" ", "").Replace("-", "");
            var pHash = Customer.EncryptionHelper?.ComputeSearchHash(cleanPhone) ?? cleanPhone;
            string intlPhone = cleanPhone.StartsWith("0") ? "2" + cleanPhone : cleanPhone.StartsWith("2") ? cleanPhone : "2" + cleanPhone;
            var pHashIntl = Customer.EncryptionHelper?.ComputeSearchHash(intlPhone) ?? intlPhone;
            query = query.Where(o => o.Customer != null && (o.Customer.PhoneHash == pHash || o.Customer.PhoneHash == pHashIntl));
        }
        else if (!string.IsNullOrWhiteSpace(name))
        {
            var sName = name.Trim();
            query = query.Where(o => o.Customer != null && o.Customer.FullName == sName);
        }

        var orders = await query
            .OrderByDescending(o => o.CreatedAt)
            .Take(100)
            .Select(o => new
            {
                id = o.Id,
                orderNumber = o.OrderNumber,
                status = o.Status.ToString(),
                createdAt = o.CreatedAt,
                totalAmount = o.TotalAmount,
                returnedAmount = _db.JournalLines
                    .Where(l => l.OrderId == o.Id && l.JournalEntry.Type == JournalEntryType.SalesReturn)
                    .Sum(l => (decimal?)l.Debit) ?? 0,
                itemCount = o.Items.Count,
                itemsCount = o.Items.Count,
                customerId = o.CustomerId,
                customerName = o.Customer != null ? o.Customer.FullName : "",
                customerPhone = o.Customer != null ? o.Customer.Phone : "",
                bostaShipmentStatus = o.BostaShipmentStatus,
                bostaTrackingNumber = o.BostaTrackingNumber,
                bostaAwbUrl = o.BostaAwbUrl,
                bostaDeliveryId = o.BostaDeliveryId
            })
            .ToListAsync();

        return Ok(orders);
    }

}

public record ArchiveBatchDto(int[] Ids, bool? Archive = true);

public record MarkReturnedBarcodeItemsPrintedDto(List<int> OrderItemIds);

public class RedistributePaymentsDto
{
    public List<PaymentItemDto> Payments { get; set; } = new List<PaymentItemDto>();
}

public class PaymentItemDto
{
    public PaymentMethod Method { get; set; }
    public decimal Amount { get; set; }
    public string? Reference { get; set; }
    public string? Notes { get; set; }
}

public class ConvertToCostDto
{
    public string RefundMethod { get; set; } = "credit"; // "cash" | "credit"
}

public record RecordOrderPaymentDto(
    decimal Amount,
    PaymentMethod PaymentMethod,
    string? Note = null,
    string? AttachmentUrl = null
);
