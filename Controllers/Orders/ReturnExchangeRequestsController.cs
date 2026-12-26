using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Sportive.API.Data;
using Sportive.API.DTOs;
using Sportive.API.Hubs;
using Sportive.API.Models;
using Sportive.API.Utils;

using Sportive.API.Services;
using Sportive.API.Services.Shipping;
using Sportive.API.Interfaces;

namespace Sportive.API.Controllers;

[ApiController]
[Route("api/orders")]
[Authorize]
public class ReturnExchangeRequestsController : ControllerBase
{
    private readonly AppDbContext _db;
    private readonly IHubContext<NotificationHub> _hubContext;
    private readonly ILogger<ReturnExchangeRequestsController> _logger;
    private readonly IAccountingService _accounting;
    private readonly INotificationService _notificationService;
    private readonly IInventoryService _inventory;
    private readonly ICustomerService _customerService;

    public ReturnExchangeRequestsController(
        AppDbContext db,
        IHubContext<NotificationHub> hubContext,
        ILogger<ReturnExchangeRequestsController> logger,
        IAccountingService accounting,
        INotificationService notificationService,
        IInventoryService inventory,
        ICustomerService customerService)
    {
        _db = db;
        _hubContext = hubContext;
        _logger = logger;
        _accounting = accounting;
        _notificationService = notificationService;
        _inventory = inventory;
        _customerService = customerService;
    }

    private static string GenerateOrderHash(string orderNumber)
    {
        using var hmac = new System.Security.Cryptography.HMACSHA256(System.Text.Encoding.UTF8.GetBytes("SportiveSecretInvoiceSaltKey2026"));
        var hashBytes = hmac.ComputeHash(System.Text.Encoding.UTF8.GetBytes($"invoice-{orderNumber}"));
        return Convert.ToHexString(hashBytes).ToLower().Substring(0, 10);
    }

    /// <summary>
    /// تقديم طلب استبدال أو استرجاع ذاتي بواسطة العميل
    /// </summary>
    /// <summary>
    /// تقديم طلب استبدال أو استرجاع أو حذف صنف بواسطة العميل (مسجل)
    /// </summary>
    [HttpPost("{orderId}/return-exchange-request")]
    public async Task<IActionResult> SubmitRequest(string orderId, [FromBody] CreateReturnExchangeRequestDto dto)
    {
        int.TryParse(orderId, out var idInt);

        var order = await _db.Orders
            .Include(o => o.Items)
            .FirstOrDefaultAsync(o => o.Id == idInt || o.OrderNumber == orderId);

        if (order == null) return NotFound("الطلب غير موجود.");

        var customer = await GetCurrentCustomerAsync() ?? await _db.Customers.FirstOrDefaultAsync(c => c.Id == order.CustomerId);
        int customerId = customer?.Id ?? order.CustomerId;

        return await ProcessItemDeletionOrRequestAsync(order, customerId, dto);
    }

    /// <summary>
    /// تقديم طلب استبدال أو حذف صنف عبر رابط الفاتورة العامة (زائر)
    /// </summary>
    [HttpPost("public-return-exchange-request")]
    [AllowAnonymous]
    public async Task<IActionResult> PublicSubmitRequest([FromQuery] string orderNumber, [FromQuery] string? hash, [FromQuery] string? phone, [FromBody] CreateReturnExchangeRequestDto dto)
    {
        if (string.IsNullOrWhiteSpace(orderNumber)) return BadRequest("رقم الطلب مطلوب.");

        var order = await _db.Orders
            .Include(o => o.Items)
            .Include(o => o.Customer)
            .FirstOrDefaultAsync(o => o.OrderNumber == orderNumber || o.Id.ToString() == orderNumber);

        if (order == null) return NotFound("الطلب غير موجود.");

        // Security check: verify hash or phone
        var expectedHash = GenerateOrderHash(order.OrderNumber);
        bool isHashValid = !string.IsNullOrEmpty(hash) && string.Equals(hash, expectedHash, StringComparison.OrdinalIgnoreCase);
        bool isPhoneValid = !string.IsNullOrEmpty(phone) && (
            order.Customer != null && order.Customer.Phone != null && order.Customer.Phone.EndsWith(phone.Trim())
        );

        if (!isHashValid && !isPhoneValid)
        {
            return Unauthorized("غير مصرح بالوصول لهذا الطلب. يرجى استخدام الرابط المرسل إليك أو تأكيد رقم الهاتف.");
        }

        return await ProcessItemDeletionOrRequestAsync(order, order.CustomerId, dto);
    }

    /// <summary>
    /// الاستعلام العام عن طلبات التعديل/الاستبدال النشطة بالفاتورة
    /// </summary>
    [HttpGet("public-status/{orderNumber}")]
    [AllowAnonymous]
    public async Task<IActionResult> GetPublicOrderStatus(string orderNumber, [FromQuery] string? hash, [FromQuery] string? phone)
    {
        var order = await _db.Orders.AsNoTracking().Include(o => o.Customer).FirstOrDefaultAsync(o => o.OrderNumber == orderNumber || o.Id.ToString() == orderNumber);
        if (order == null) return NotFound();

        // Security check: verify hash or phone
        var expectedHash = GenerateOrderHash(order.OrderNumber);
        bool isHashValid = !string.IsNullOrEmpty(hash) && string.Equals(hash, expectedHash, StringComparison.OrdinalIgnoreCase);
        bool isPhoneValid = !string.IsNullOrEmpty(phone) && (
            order.Customer != null && order.Customer.Phone != null && order.Customer.Phone.EndsWith(phone.Trim())
        );

        if (!isHashValid && !isPhoneValid)
        {
            return Unauthorized("غير مصرح بالوصول لهذا الطلب.");
        }

        var requests = await _db.ReturnExchangeRequests
            .AsNoTracking()
            .Include(r => r.Items)
                .ThenInclude(i => i.OrderItem)
            .Where(r => r.OrderId == order.Id)
            .OrderByDescending(r => r.CreatedAt)
            .ToListAsync();

        var response = requests.Select(MapToResponseDto).ToList();
        return Ok(response);
    }

    private async Task<IActionResult> ProcessItemDeletionOrRequestAsync(Order order, int customerId, CreateReturnExchangeRequestDto dto)
    {
        bool isDelete = string.Equals(dto.Type, "Delete", StringComparison.OrdinalIgnoreCase);
        bool isAdd = string.Equals(dto.Type, "Add", StringComparison.OrdinalIgnoreCase) || string.Equals(dto.Type, "AddProduct", StringComparison.OrdinalIgnoreCase);
        bool isExchange = string.Equals(dto.Type, "Exchange", StringComparison.OrdinalIgnoreCase);

        // 1. Validation Rules
        if (order.Status == OrderStatus.Cancelled || order.Status == OrderStatus.Returned)
        {
            return BadRequest("لا يمكن تقديم طلبات استبدال أو استرجاع أو إضافة على طلب ملغى أو مرجع بالكامل.");
        }

        if (isDelete || isAdd)
        {
            var disallowedStatuses = new[] { OrderStatus.OutForDelivery, OrderStatus.Delivered, OrderStatus.Cancelled, OrderStatus.Returned, OrderStatus.ReturnInShipping, OrderStatus.CourierCompensated };
            if (disallowedStatuses.Contains(order.Status))
            {
                return BadRequest("لا يمكن حذف أو إضافة أصناف مباشرة للفاتورة بعد شحن الطلب أو تسليمه.");
            }
            if (order.PaymentStatus == PaymentStatus.Paid || order.PaymentStatus == PaymentStatus.PartiallyPaid || order.PaidAmount > 0.01m)
            {
                return BadRequest("لا يمكن تعديل أصناف طلب مدفوع أو مدفوع جزئياً مباشرةً. يرجى التواصل مع خدمة العملاء لتعديل الفاتورة.");
            }
        }
        else if (isExchange || string.Equals(dto.Type, "Return", StringComparison.OrdinalIgnoreCase))
        {
            if (order.Status == OrderStatus.Delivered)
            {
                // الأدمن والمدير يقدروا يعملوا مرتجع في أي وقت بدون قيد المدة
                bool isAdminUser = User.IsInRole("SuperAdmin") || User.IsInRole("Admin") || User.IsInRole("Manager");
                if (!isAdminUser)
                {
                    var baseDate = (order.UpdatedAt.HasValue && order.UpdatedAt.Value > order.CreatedAt) ? order.UpdatedAt.Value : order.CreatedAt;
                    var diffDays = (TimeHelper.GetEgyptTime() - baseDate).TotalDays;
                    if (diffDays > 14)
                    {
                        return BadRequest("تجاوزت الفترة المسموحة لطلب الاستبدال أو الاسترجاع (14 يوماً من تاريخ الاستلام).");
                    }
                }
            }
        }

        if (dto.Items == null || !dto.Items.Any())
        {
            return BadRequest("يرجى اختيار صنف واحد على الأقل.");
        }

        // 2. DIRECT ADD PRODUCT LOGIC (إضافة صنف جديد للفاتورة فوراً مثل الحذف + إشعار وتحديث قيد ومخزن)
        if (isAdd)
        {
            var addedItemsNotes = new List<string>();

            foreach (var itemDto in dto.Items)
            {
                Product? product = null;
                ProductVariant? variant = null;

                if (itemDto.ProductVariantId.HasValue && itemDto.ProductVariantId.Value > 0)
                {
                    variant = await _db.ProductVariants
                        .Include(v => v.Product)
                        .FirstOrDefaultAsync(v => v.Id == itemDto.ProductVariantId.Value);
                    if (variant != null) product = variant.Product;
                }

                if (product == null && itemDto.ProductId.HasValue && itemDto.ProductId.Value > 0)
                {
                    product = await _db.Products
                        .Include(p => p.Variants)
                        .FirstOrDefaultAsync(p => p.Id == itemDto.ProductId.Value);
                }

                if (product == null && itemDto.OrderItemId > 0)
                {
                    product = await _db.Products
                        .Include(p => p.Variants)
                        .FirstOrDefaultAsync(p => p.Id == itemDto.OrderItemId);
                }

                // Fallback: search product by name in ReplacementNote if product still null
                if (product == null && !string.IsNullOrWhiteSpace(itemDto.ReplacementNote))
                {
                    var note = itemDto.ReplacementNote;
                    var cleanTitle = note.Replace("بديل:", "").Replace("إضافة:", "").Split('(')[0].Trim();
                    if (!string.IsNullOrWhiteSpace(cleanTitle))
                    {
                        product = await _db.Products
                            .Include(p => p.Variants)
                            .FirstOrDefaultAsync(p => p.NameAr.Contains(cleanTitle) || p.NameEn.Contains(cleanTitle));
                    }
                }

                if (product == null) continue;

                int qtyToAdd = Math.Max(1, itemDto.Quantity);
                string size = itemDto.Size ?? "";
                string color = itemDto.Color ?? "";

                // Parse size & color from ReplacementNote if passed as string formatted e.g. "بديل: اسم (لون: أحمر | مقاس: L)"
                if (string.IsNullOrEmpty(size) || string.IsNullOrEmpty(color))
                {
                    if (!string.IsNullOrWhiteSpace(itemDto.ReplacementNote))
                    {
                        var note = itemDto.ReplacementNote;
                        if (string.IsNullOrEmpty(color) && note.Contains("لون:"))
                        {
                            var afterColor = note.Substring(note.IndexOf("لون:") + 4);
                            color = afterColor.Split(new[] { '|', ')' }, StringSplitOptions.RemoveEmptyEntries)[0].Trim();
                        }
                        if (string.IsNullOrEmpty(size) && note.Contains("مقاس:"))
                        {
                            var afterSize = note.Substring(note.IndexOf("مقاس:") + 5);
                            size = afterSize.Split(new[] { '|', ')' }, StringSplitOptions.RemoveEmptyEntries)[0].Trim();
                        }
                    }
                }

                if (variant == null && product.Variants != null && product.Variants.Any())
                {
                    variant = product.Variants.FirstOrDefault(v => 
                        (string.IsNullOrEmpty(size) || v.Size == size) &&
                        (string.IsNullOrEmpty(color) || v.ColorAr == color || v.Color == color));

                    if (variant == null)
                    {
                        variant = product.Variants.FirstOrDefault();
                    }
                }

                // Log Inventory Movement & Stock Deduction
                await _inventory.LogMovementAsync(
                    type: InventoryMovementType.Sale,
                    quantity: -qtyToAdd,
                    productId: product.Id,
                    variantId: variant?.Id,
                    reference: order.OrderNumber,
                    note: $"Customer added item to order #{order.OrderNumber}",
                    userId: User?.FindFirst(ClaimTypes.NameIdentifier)?.Value,
                    unitCost: product.CostPrice ?? 0,
                    costCenter: order.Source,
                    autoSave: false,
                    warehouseId: order.WarehouseId
                );

                if (order.Source == OrderSource.Website && variant != null && variant.MaxOnlineStock.HasValue)
                {
                    variant.MaxOnlineStock = Math.Max(0, variant.MaxOnlineStock.Value - qtyToAdd);
                }

                decimal unitPrice = (order.Source == OrderSource.Website && product.OnlineDiscountPrice.HasValue && product.OnlineDiscountPrice.Value > 0)
                    ? product.OnlineDiscountPrice.Value
                    : ((product.DiscountPrice.HasValue && product.DiscountPrice.Value > 0) ? product.DiscountPrice.Value : (order.Source == OrderSource.Website && product.OnlinePrice.HasValue && product.OnlinePrice.Value > 0 ? product.OnlinePrice.Value : product.Price));
                decimal originalPrice = (order.Source == OrderSource.Website && product.OnlinePrice.HasValue && product.OnlinePrice.Value > 0)
                    ? product.OnlinePrice.Value
                    : product.Price;
                if (product.HasTax && !product.IsTaxInclusive && product.VatRate.HasValue && product.VatRate.Value > 0)
                {
                    originalPrice = Math.Round(originalPrice * (1 + product.VatRate.Value / 100m), 2);
                    unitPrice = Math.Round(unitPrice * (1 + product.VatRate.Value / 100m), 2);
                }

                var existingItem = order.Items.FirstOrDefault(i => 
                    i.ProductId == product.Id && 
                    ((variant != null && i.ProductVariantId == variant.Id) || (variant == null && i.Size == size && i.Color == color)));

                if (existingItem != null)
                {
                    existingItem.Quantity += qtyToAdd;
                    existingItem.TotalPrice = Math.Round(existingItem.Quantity * existingItem.UnitPrice, 2);
                    decimal origPerUnit = existingItem.OriginalUnitPrice > 0 ? existingItem.OriginalUnitPrice : existingItem.UnitPrice;
                    existingItem.DiscountAmount = Math.Max(0m, Math.Round((origPerUnit - existingItem.UnitPrice) * existingItem.Quantity, 2));
                    if (product.HasTax && product.VatRate.HasValue && product.VatRate.Value > 0)
                    {
                        var rate = product.VatRate.Value / 100m;
                        existingItem.ItemVatAmount = Math.Round(existingItem.TotalPrice - (existingItem.TotalPrice / (1 + rate)), 2);
                    }
                }
                else
                {
                    var itemTotal = Math.Round(qtyToAdd * unitPrice, 2);
                    decimal lineDiscount = Math.Max(0m, Math.Round((originalPrice - unitPrice) * qtyToAdd, 2));
                    decimal itemVat = 0m;
                    if (product.HasTax && product.VatRate.HasValue && product.VatRate.Value > 0)
                    {
                        var rate = product.VatRate.Value / 100m;
                        itemVat = Math.Round(itemTotal - (itemTotal / (1 + rate)), 2);
                    }

                    var newItem = new OrderItem
                    {
                        OrderId = order.Id,
                        ProductId = product.Id,
                        ProductVariantId = variant?.Id,
                        ProductNameAr = product.NameAr,
                        ProductNameEn = product.NameEn,
                        SKU = !string.IsNullOrWhiteSpace(product.SKU) ? product.SKU : "",
                        Size = !string.IsNullOrWhiteSpace(size) ? size : (variant?.Size ?? ""),
                        Color = !string.IsNullOrWhiteSpace(color) ? color : (variant?.ColorAr ?? variant?.Color ?? ""),
                        Quantity = qtyToAdd,
                        UnitPrice = unitPrice,
                        OriginalUnitPrice = originalPrice,
                        DiscountAmount = lineDiscount,
                        TotalPrice = itemTotal,
                        HasTax = product.HasTax,
                        VatRateApplied = product.VatRate,
                        ItemVatAmount = itemVat,
                        CreatedAt = TimeHelper.GetEgyptTime()
                    };
                    order.Items.Add(newItem);
                }

                string itemTitle = !string.IsNullOrWhiteSpace(product.NameAr) ? product.NameAr : product.NameEn;
                addedItemsNotes.Add($"{itemTitle} - {color} {size} (كمية: {qtyToAdd})");
            }

            if (!addedItemsNotes.Any())
            {
                return BadRequest("تعذر تحديد المنتج المراد إضافته.");
            }

            // Recalculate order totals consistently with OrderService (TotalPrice is VAT-inclusive)
            decimal subTotalOriginal = order.Items.Sum(i => (i.OriginalUnitPrice > 0 ? i.OriginalUnitPrice : i.UnitPrice) * i.Quantity);
            decimal itemsActualTotal = order.Items.Sum(i => i.TotalPrice);
            decimal totalVat = order.Items.Sum(i => i.ItemVatAmount);

            order.SubTotal = Math.Round(subTotalOriginal, 2);
            order.TotalVatAmount = Math.Round(totalVat, 2);
            order.TemporalDiscount = Math.Max(0m, Math.Round(subTotalOriginal - itemsActualTotal, 2));
            order.TotalAmount = Math.Max(0m, Math.Round(itemsActualTotal + order.DeliveryFee - order.DiscountAmount - order.LoyaltyDiscountAmount - order.PrepaidDiscount, 2));
            order.UpdatedAt = TimeHelper.GetEgyptTime();
            order.AdminNotes = (order.AdminNotes ?? "") + $" | [إضافة منتجات بواسطة العميل: {string.Join(", ", addedItemsNotes)} بتاريخ {TimeHelper.GetEgyptTime():yyyy-MM-dd HH:mm}]";

            await _db.SaveChangesAsync();

            // 🔄 SMART UPDATE ACCOUNTING JOURNAL ENTRY IN-PLACE
            try
            {
                await _accounting.PostSalesOrderAsync(order);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to update accounting journal entry for order product addition {OrderNo}", order.OrderNumber);
            }

            // 🔔 Send Admin Notification & Broadcast SignalR live events
            try
            {
                if (_notificationService != null)
                {
                    await _notificationService.SendAsync(
                        null,
                        "إضافة صنف جديد للفاتورة ➕",
                        "Item Added to Order Invoice",
                        $"قام العميل بإضافة أصناف جديدة للفاتورة رقم #{order.OrderNumber}: {string.Join(", ", addedItemsNotes)} (الإجمالي الجديد: {order.TotalAmount:N2} ج.م)",
                        $"Customer added items to order #{order.OrderNumber}: {string.Join(", ", addedItemsNotes)}",
                        "OnlineOrder",
                        order.Id
                    );
                }
            }
            catch { }

            try
            {
                await _hubContext.Clients.All.SendAsync("DashboardUpdate", new { type = "OrderUpdated", id = order.Id });
                await _hubContext.Clients.All.SendAsync("DashboardUpdated", new { type = "OrderUpdated", id = order.Id });
            }
            catch { }

            return Ok(new { 
                message = "تمت إضافة الصنف للفاتورة وتحديث الإجمالي والمخزن والقيد المحاسبي فوراً 🌟", 
                isAddedDirectly = true,
                newTotal = order.TotalAmount,
                orderStatus = order.Status.ToString()
            });
        }

        // 3. DIRECT DELETION LOGIC (بدون موافقة آدمن - فورياً لطلب العميل)
        if (isDelete)
        {
            var deletedItemsNotes = new List<string>();

            foreach (var itemDto in dto.Items)
            {
                var orderItem = order.Items.FirstOrDefault(i => i.Id == itemDto.OrderItemId || i.ProductId == itemDto.OrderItemId);
                if (orderItem != null)
                {
                    int qtyToRemove = itemDto.Quantity > 0 ? Math.Min(itemDto.Quantity, orderItem.Quantity) : orderItem.Quantity;

                    // Restock inventory via InventoryService audit trail
                    await _inventory.LogMovementAsync(
                        type: InventoryMovementType.ReturnIn,
                        quantity: qtyToRemove,
                        productId: orderItem.ProductId,
                        variantId: orderItem.ProductVariantId,
                        reference: order.OrderNumber,
                        note: $"Customer deleted item from order #{order.OrderNumber}",
                        userId: User?.FindFirst(ClaimTypes.NameIdentifier)?.Value,
                        unitCost: (await _db.Products.FindAsync(orderItem.ProductId))?.CostPrice ?? 0,
                        costCenter: order.Source,
                        autoSave: false,
                        warehouseId: order.WarehouseId
                    );

                    if (order.Source == OrderSource.Website && orderItem.ProductVariantId.HasValue)
                    {
                        var delVar = await _db.ProductVariants.FindAsync(orderItem.ProductVariantId.Value);
                        if (delVar?.MaxOnlineStock != null)
                        {
                            delVar.MaxOnlineStock += qtyToRemove;
                        }
                    }

                    orderItem.Quantity -= qtyToRemove;
                    string itemTitle = !string.IsNullOrWhiteSpace(orderItem.ProductNameAr) ? orderItem.ProductNameAr : orderItem.ProductNameEn;
                    deletedItemsNotes.Add($"{itemTitle} (كمية: {qtyToRemove})");

                    if (orderItem.Quantity <= 0)
                    {
                        _db.OrderItems.Remove(orderItem);
                    }
                    else
                    {
                        orderItem.TotalPrice = Math.Round(orderItem.Quantity * orderItem.UnitPrice, 2);
                        decimal origPerUnit = orderItem.OriginalUnitPrice > 0 ? orderItem.OriginalUnitPrice : orderItem.UnitPrice;
                        orderItem.DiscountAmount = Math.Max(0m, Math.Round((origPerUnit - orderItem.UnitPrice) * orderItem.Quantity, 2));
                        if (orderItem.HasTax && orderItem.VatRateApplied.HasValue && orderItem.VatRateApplied.Value > 0)
                        {
                            var rate = orderItem.VatRateApplied.Value / 100m;
                            orderItem.ItemVatAmount = Math.Round(orderItem.TotalPrice - (orderItem.TotalPrice / (1 + rate)), 2);
                        }
                    }
                }
            }

            // Recalculate financial totals accurately (consistent with OrderService)
            var remainingItems = order.Items.Where(i => _db.Entry(i).State != EntityState.Deleted && i.Quantity > 0).ToList();
            decimal oldSubtotal = order.SubTotal > 0 ? order.SubTotal : remainingItems.Sum(i => (i.OriginalUnitPrice > 0 ? i.OriginalUnitPrice : i.UnitPrice) * i.Quantity);
            decimal subTotalOriginal = remainingItems.Sum(i => (i.OriginalUnitPrice > 0 ? i.OriginalUnitPrice : i.UnitPrice) * i.Quantity);
            decimal itemsActualTotal = remainingItems.Sum(i => i.TotalPrice);
            decimal totalVat = remainingItems.Sum(i => i.ItemVatAmount);

            // Proportional discount adjustment
            if (oldSubtotal > 0 && order.DiscountAmount > 0)
            {
                decimal ratio = Math.Min(1m, subTotalOriginal / oldSubtotal);
                order.DiscountAmount = Math.Round(order.DiscountAmount * ratio, 2);
            }
            else if (itemsActualTotal < order.DiscountAmount)
            {
                order.DiscountAmount = itemsActualTotal;
            }

            order.SubTotal = Math.Round(subTotalOriginal, 2);
            order.TotalVatAmount = Math.Round(totalVat, 2);
            order.TemporalDiscount = Math.Max(0m, Math.Round(subTotalOriginal - itemsActualTotal, 2));
            order.TotalAmount = Math.Max(0m, Math.Round(itemsActualTotal + order.DeliveryFee - order.DiscountAmount - order.LoyaltyDiscountAmount - order.PrepaidDiscount, 2));
            order.UpdatedAt = TimeHelper.GetEgyptTime();

            if (!remainingItems.Any())
            {
                order.Status = OrderStatus.Cancelled;
                order.AdminNotes = (order.AdminNotes ?? "") + $" | [إلغاء الطلب بحذف جميع الأصناف بواسطة العميل بتاريخ {TimeHelper.GetEgyptTime():yyyy-MM-dd HH:mm}]";

                // Restore coupon usage & cancel linked installments on full cancellation
                if (!string.IsNullOrEmpty(order.CouponCode))
                {
                    var coupon = await _db.Coupons.FirstOrDefaultAsync(c => c.Code.ToUpper() == order.CouponCode.ToUpper());
                    if (coupon != null && coupon.CurrentUsageCount > 0)
                        coupon.CurrentUsageCount--;
                }
                var linkedInstallments = await _db.CustomerInstallments
                    .Where(i => i.OrderId == order.Id && i.Status != InstallmentStatus.Cancelled)
                    .ToListAsync();
                foreach (var inst in linkedInstallments)
                {
                    inst.Status = InstallmentStatus.Cancelled;
                    inst.UpdatedAt = TimeHelper.GetEgyptTime();
                }
            }
            else
            {
                order.AdminNotes = (order.AdminNotes ?? "") + $" | [حذف أصناف بواسطة العميل: {string.Join(", ", deletedItemsNotes)} بتاريخ {TimeHelper.GetEgyptTime():yyyy-MM-dd HH:mm}]";
            }

            await _db.SaveChangesAsync();

            // 🔄 SMART UPDATE ACCOUNTING JOURNAL ENTRY IN-PLACE (تحديث القيد تلقائياً بدون تكرار)
            try
            {
                if (remainingItems.Any())
                {
                    await _accounting.PostSalesOrderAsync(order);
                }
                else
                {
                    var existingEntry = await _db.JournalEntries
                        .FirstOrDefaultAsync(e => (e.Type == JournalEntryType.SalesInvoice || e.Type == JournalEntryType.Sales) && e.Reference == order.OrderNumber);
                    if (existingEntry != null && existingEntry.Status != JournalEntryStatus.Reversed)
                    {
                        await _accounting.ReverseEntryAsync(existingEntry.Id, $"إلغاء الفاتورة رقم {order.OrderNumber} بحذف جميع الأصناف");
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to update accounting journal entry for order deletion {OrderNo}", order.OrderNumber);
            }

            // 🔔 Send Admin Notification & Broadcast SignalR live events
            try
            {
                if (_notificationService != null)
                {
                    await _notificationService.SendAsync(
                        null,
                        "حذف صنف من فاتورة ⚠️",
                        "Item Deleted from Order",
                        $"قام العميل بحذف أصناف من الفاتورة رقم #{order.OrderNumber}: {string.Join(", ", deletedItemsNotes)}",
                        $"Customer deleted items from order #{order.OrderNumber}: {string.Join(", ", deletedItemsNotes)}",
                        "OnlineOrder",
                        order.Id
                    );
                }
            }
            catch { }

            try
            {
                await _hubContext.Clients.All.SendAsync("DashboardUpdate", new { type = "OrderUpdated", id = order.Id });
                await _hubContext.Clients.All.SendAsync("DashboardUpdated", new { type = "OrderUpdated", id = order.Id });
            }
            catch { }

            return Ok(new { 
                message = remainingItems.Any() ? "تم حذف الصنف من الفاتورة وتحديث الإجمالي والمخزن والقيد المحاسبي فوراً 🌟" : "تم حذف جميع الأصناف وإلغاء الفاتورة بنجاح.", 
                isDeletedDirectly = true,
                newTotal = order.TotalAmount,
                orderStatus = order.Status.ToString()
            });
        }

        // 3. EXCHANGE / RETURN REQUEST (يحتاج مراجعة الإدارة)
        // 🛡️ DEDUPLICATION GUARD 1: Prevent returns if all items in this order are already returned
        if (order.Items.All(i => i.ReturnedQuantity >= i.Quantity))
        {
            return BadRequest("جميع أصناف هذا الطلب تم استرجاعها وإعادتها للمخزن بالفعل مسبقاً.");
        }

        // 🛡️ DEDUPLICATION GUARD 2: Prevent concurrent duplicate requests for the same order
        var activeRequests = await _db.ReturnExchangeRequests
            .AsNoTracking()
            .Where(r => r.OrderId == order.Id && (r.Status == ReturnExchangeStatus.Pending || r.Status == ReturnExchangeStatus.Approved))
            .ToListAsync();

        if (activeRequests.Any())
        {
            var activeIds = string.Join(", #", activeRequests.Select(r => r.Id));
            return BadRequest($"يوجد طلب استرجاع/استبدال نشط بالفعل برقم (#{activeIds}) قيد المعالجة لهذا الطلب. لا يمكن تقديم طلب مكرر لنفس الفاتورة حتى يتم إنهاء أو إلغاء الطلب القائم.");
        }

        var reqType = isExchange ? ReturnExchangeType.Exchange : ReturnExchangeType.Return;
        var request = new ReturnExchangeRequest
        {
            OrderId = order.Id,
            CustomerId = customerId,
            Type = reqType,
            Status = ReturnExchangeStatus.Pending,
            Reason = dto.Reason ?? "طلب تعديل / استبدال صنف",
            CustomerNotes = dto.CustomerNotes,
            CreatedAt = TimeHelper.GetEgyptTime()
        };

        foreach (var itemDto in dto.Items)
        {
            var orderItem = order.Items.FirstOrDefault(i => 
                i.Id == itemDto.OrderItemId || 
                (i.ProductId.HasValue && i.ProductId.Value == itemDto.OrderItemId) ||
                (i.ProductVariantId.HasValue && i.ProductVariantId.Value == itemDto.OrderItemId)
            );

            if (orderItem != null)
            {
                int maxAvailable = Math.Max(0, orderItem.Quantity - orderItem.ReturnedQuantity);
                if (maxAvailable <= 0) continue;

                int validQty = itemDto.Quantity > 0 ? Math.Min(itemDto.Quantity, maxAvailable) : 1;
                validQty = Math.Min(validQty, maxAvailable);

                request.Items.Add(new ReturnExchangeRequestItem
                {
                    OrderItemId = orderItem.Id,
                    Quantity = validQty,
                    ReplacementNote = !string.IsNullOrWhiteSpace(itemDto.ReplacementNote) ? itemDto.ReplacementNote : dto.CustomerNotes,
                    ReplacementProductId = itemDto.ProductId,
                    ReplacementVariantId = itemDto.ProductVariantId,
                    ReplacementSize = itemDto.Size,
                    ReplacementColor = itemDto.Color,
                    CreatedAt = TimeHelper.GetEgyptTime()
                });
            }
        }

        if (!request.Items.Any())
        {
            return BadRequest("لا توجد أصناف قابلة للاسترجاع أو الاستبدال في هذا الطلب (جميع الأصناف المحددة مسترجعة مسبقاً).");
        }

        _db.ReturnExchangeRequests.Add(request);
        await _db.SaveChangesAsync();

        // 🔔 Send Admin Notification & SignalR updates
        try
        {
            if (_notificationService != null)
            {
                string typeLabel = reqType == ReturnExchangeType.Exchange ? "استبدال" : "استرجاع";
                var custObj = await _db.Customers.AsNoTracking().FirstOrDefaultAsync(c => c.Id == customerId);
                string custName = custObj != null && !string.IsNullOrWhiteSpace(custObj.FullName) ? custObj.FullName : "عميل المتجر";
                
                await _notificationService.SendAsync(
                    null,
                    $"طلب {typeLabel} جديد 🔄",
                    $"New {reqType} Request",
                    $"قام العميل ({custName}) بتقديم طلب {typeLabel} جديد للفاتورة رقم #{order.OrderNumber}",
                    $"Customer ({custName}) submitted a {reqType} request for order #{order.OrderNumber}",
                    "ReturnExchangeRequest",
                    request.Id
                );
            }
        }
        catch { }

        try
        {
            await _hubContext.Clients.All.SendAsync("DashboardUpdate", new { type = "ReturnExchangeRequest", id = request.Id });
            await _hubContext.Clients.All.SendAsync("DashboardUpdated", new { type = "ReturnExchangeRequest", id = request.Id });
        }
        catch { }

        return Ok(new { 
            message = "تم تقديم طلب الاستبدال بنجاح وسيتم مراجعته والتواصل معكم من الإدارة. ⏳", 
            requestId = request.Id,
            isDeletedDirectly = false 
        });
    }

    /// <summary>
    /// استعراض الطلبات الخاصة بالعميل الحالي
    /// </summary>
    [HttpGet("my-return-exchange-requests")]
    public async Task<IActionResult> GetMyRequests()
    {
        var customer = await GetCurrentCustomerAsync();
        int customerId = customer?.Id ?? 0;

        var customerIdClaim = User.FindFirst("CustomerId")?.Value;
        if (int.TryParse(customerIdClaim, out var cClaimId) && cClaimId > 0)
        {
            if (customerId == 0) customerId = cClaimId;
        }

        var requests = await _db.ReturnExchangeRequests
            .AsNoTracking()
            .Include(r => r.Order)
            .Include(r => r.Items)
                .ThenInclude(i => i.OrderItem)
            .Where(r => r.CustomerId == customerId || (r.Order != null && r.Order.CustomerId == customerId))
            .OrderByDescending(r => r.CreatedAt)
            .ToListAsync();

        var response = requests.Select(MapToResponseDto).ToList();
        return Ok(response);
    }

    private async Task<Customer?> GetCurrentCustomerAsync()
    {
        // 1. Direct CustomerId Claim from JWT Token
        var customerIdClaim = User.FindFirst("CustomerId")?.Value;
        if (!string.IsNullOrEmpty(customerIdClaim) && int.TryParse(customerIdClaim, out var cId))
        {
            var cust = await _db.Customers.FirstOrDefaultAsync(c => c.Id == cId);
            if (cust != null) return cust;
        }

        // 2. Fallback lookup by NameIdentifier / Email Claim
        var userIdStr = User.FindFirstValue(ClaimTypes.NameIdentifier);
        var userEmail = User.FindFirstValue(ClaimTypes.Email);

        if (!string.IsNullOrEmpty(userEmail))
        {
            var custByEmail = await _db.Customers.FirstOrDefaultAsync(c => c.Email == userEmail);
            if (custByEmail != null) return custByEmail;
        }

        if (!string.IsNullOrEmpty(userIdStr))
        {
            var custByUserId = await _db.Customers.FirstOrDefaultAsync(c => c.Email == userIdStr);
            if (custByUserId != null) return custByUserId;
        }

        return null;
    }

    /// <summary>
    /// استعراض جميع الطلبات للإدارة
    /// </summary>
    [HttpGet("admin-return-exchange-requests")]
    public async Task<IActionResult> GetAdminRequests([FromQuery] ReturnExchangeRequestListFilterDto filter)
    {
        var query = _db.ReturnExchangeRequests
            .AsNoTracking()
            .AsSplitQuery()
            .Include(r => r.Order)
                .ThenInclude(o => o.Customer)
            .Include(r => r.Customer)
            .Include(r => r.Items)
                .ThenInclude(i => i.OrderItem)
            .AsQueryable();

        if (!string.IsNullOrEmpty(filter.Type) && filter.Type != "all")
        {
            if (Enum.TryParse<ReturnExchangeType>(filter.Type, true, out var parsedType))
            {
                query = query.Where(r => r.Type == parsedType);
            }
        }

        if (filter.ActiveOnly)
        {
            query = query.Where(r => r.Status == ReturnExchangeStatus.Pending || r.Status == ReturnExchangeStatus.Approved);
        }
        else if (!string.IsNullOrEmpty(filter.Status) && filter.Status != "all")
        {
            if (Enum.TryParse<ReturnExchangeStatus>(filter.Status, true, out var parsedStatus))
            {
                query = query.Where(r => r.Status == parsedStatus);
            }
        }

        if (!string.IsNullOrEmpty(filter.Search))
        {
            var s = filter.Search.Trim().ToLower();
            var searchHash = Customer.EncryptionHelper?.ComputeSearchHash(filter.Search.Trim()) ?? "";
            var matchingCustomerIds = await _customerService.SearchCustomerIdsAsync(filter.Search.Trim());

            query = query.Where(r =>
                (r.Order != null && r.Order.OrderNumber.ToLower().Contains(s)) ||
                (r.Customer != null && r.Customer.FullName != null && r.Customer.FullName.ToLower().Contains(s)) ||
                (!string.IsNullOrEmpty(searchHash) && r.Customer != null && r.Customer.PhoneHash == searchHash) ||
                (matchingCustomerIds.Count > 0 && r.CustomerId != null && matchingCustomerIds.Contains(r.CustomerId.Value)) ||
                (r.Reason != null && r.Reason.ToLower().Contains(s)) ||
                (r.CustomerNotes != null && r.CustomerNotes.ToLower().Contains(s)) ||
                r.OrderId.ToString() == s ||
                r.Id.ToString() == s);
        }

        var summary = new ReturnExchangeRequestSummaryDto
        {
            Total = await query.CountAsync(),
            Pending = await query.CountAsync(r => r.Status == ReturnExchangeStatus.Pending),
            Exchanges = await query.CountAsync(r => r.Type == ReturnExchangeType.Exchange),
            Returns = await query.CountAsync(r => r.Type == ReturnExchangeType.Return)
        };

        var orderedQuery = query.OrderByDescending(r => r.CreatedAt);
        List<ReturnExchangeRequest> allList;
        if (filter.PageSize.HasValue && filter.PageSize.Value > 0)
        {
            int pageSize = Math.Clamp(filter.PageSize.Value, 1, 2000);
            int page = Math.Max(1, filter.Page ?? 1);
            allList = await orderedQuery.Skip((page - 1) * pageSize).Take(pageSize).ToListAsync();
        }
        else
        {
            allList = await orderedQuery.ToListAsync();
        }

        var responseItems = allList.Select(MapToResponseDto).ToList();

        return Ok(new ReturnExchangeRequestsPagedResultDto
        {
            Items = responseItems,
            Summary = summary
        });
    }

    private sealed class ResolvedReplacementInfo
    {
        public Product Product { get; set; } = null!;
        public ProductVariant? Variant { get; set; }
        public string? Color { get; set; }
        public string? Size { get; set; }
        public decimal OriginalUnitPrice { get; set; }
        public decimal FinalUnitPrice { get; set; }
    }

    private async Task<ResolvedReplacementInfo?> ResolveReplacementProductAsync(ReturnExchangeRequestItem reqItem, OrderItem orderItem, OrderSource orderSource = OrderSource.Website)
    {
        Product? searchedProduct = null;
        ProductVariant? matchedVariant = null;
        string? requestedColor = reqItem.ReplacementColor;
        string? requestedSize = reqItem.ReplacementSize;

        if (reqItem.ReplacementVariantId.HasValue && reqItem.ReplacementVariantId.Value > 0)
        {
            matchedVariant = await _db.ProductVariants
                .Include(v => v.Product)
                .FirstOrDefaultAsync(v => v.Id == reqItem.ReplacementVariantId.Value);
            if (matchedVariant != null)
            {
                searchedProduct = matchedVariant.Product;
            }
        }

        if (searchedProduct == null && reqItem.ReplacementProductId.HasValue && reqItem.ReplacementProductId.Value > 0)
        {
            searchedProduct = await _db.Products
                .Include(p => p.Variants)
                .FirstOrDefaultAsync(p => p.Id == reqItem.ReplacementProductId.Value);
        }

        string productNamePart = string.Empty;
        if (!string.IsNullOrWhiteSpace(reqItem.ReplacementNote))
        {
            string note = reqItem.ReplacementNote.Trim();
            productNamePart = note;

            if (productNamePart.StartsWith("بديل:"))
                productNamePart = productNamePart.Substring("بديل:".Length).Trim();
            else if (productNamePart.StartsWith("استبدال بمنتج:"))
                productNamePart = productNamePart.Substring("استبدال بمنتج:".Length).Trim();
            else if (productNamePart.StartsWith("استبدال بـ"))
                productNamePart = productNamePart.Substring("استبدال بـ".Length).Trim();
            else if (productNamePart.StartsWith("استبدال منتج:"))
                productNamePart = productNamePart.Substring("استبدال منتج:".Length).Trim();

            int parenIdx = productNamePart.IndexOf('(');
            if (parenIdx >= 0)
            {
                string detailsPart = productNamePart.Substring(parenIdx + 1).Replace(")", "").Trim();
                productNamePart = productNamePart.Substring(0, parenIdx).Trim();

                foreach (var d in detailsPart.Split('|'))
                {
                    var trimmed = d.Trim();
                    if (string.IsNullOrEmpty(requestedColor) && trimmed.StartsWith("لون:"))
                        requestedColor = trimmed.Substring("لون:".Length).Trim();
                    else if (string.IsNullOrEmpty(requestedColor) && trimmed.StartsWith("بلون:"))
                        requestedColor = trimmed.Substring("بلون:".Length).Trim();
                    else if (string.IsNullOrEmpty(requestedSize) && trimmed.StartsWith("مقاس:"))
                        requestedSize = trimmed.Substring("مقاس:".Length).Trim();
                    else if (string.IsNullOrEmpty(requestedSize) && trimmed.StartsWith("بمقاس:"))
                        requestedSize = trimmed.Substring("بمقاس:".Length).Trim();
                }
            }
        }

        if (searchedProduct == null && !string.IsNullOrWhiteSpace(productNamePart))
        {
            searchedProduct = await _db.Products
                .Include(p => p.Variants)
                .FirstOrDefaultAsync(p => p.NameAr == productNamePart || p.NameEn == productNamePart ||
                                          (productNamePart.Length > 3 && p.NameAr.Contains(productNamePart)) ||
                                          (p.NameAr.Length > 3 && productNamePart.Contains(p.NameAr)));
        }

        if (searchedProduct == null && orderItem.ProductId.HasValue)
        {
            searchedProduct = await _db.Products
                .Include(p => p.Variants)
                .FirstOrDefaultAsync(p => p.Id == orderItem.ProductId.Value);
        }

        if (searchedProduct == null) return null;

        if (matchedVariant == null && searchedProduct.Variants != null && searchedProduct.Variants.Any())
        {
            matchedVariant = searchedProduct.Variants.FirstOrDefault(v =>
                (!string.IsNullOrEmpty(requestedColor) && ((v.ColorAr != null && v.ColorAr.Equals(requestedColor, StringComparison.OrdinalIgnoreCase)) || (v.Color != null && v.Color.Equals(requestedColor, StringComparison.OrdinalIgnoreCase)))) &&
                (!string.IsNullOrEmpty(requestedSize) && v.Size != null && v.Size.Equals(requestedSize, StringComparison.OrdinalIgnoreCase))
            ) ?? searchedProduct.Variants.FirstOrDefault(v =>
                (!string.IsNullOrEmpty(requestedColor) && ((v.ColorAr != null && v.ColorAr.Equals(requestedColor, StringComparison.OrdinalIgnoreCase)) || (v.Color != null && v.Color.Equals(requestedColor, StringComparison.OrdinalIgnoreCase)))) ||
                (!string.IsNullOrEmpty(requestedSize) && v.Size != null && v.Size.Equals(requestedSize, StringComparison.OrdinalIgnoreCase))
            ) ?? searchedProduct.Variants.FirstOrDefault();
        }

        var now = TimeHelper.GetEgyptTime();
        bool isOnlineOrder = orderSource != OrderSource.POS;
        var activeDiscount = await _db.ProductDiscounts
            .AsNoTracking()
            .Where(x => (x.ProductId == searchedProduct.Id ||
                         (searchedProduct.CategoryId != null && x.CategoryId == searchedProduct.CategoryId) ||
                         (searchedProduct.BrandId != null && x.BrandId == searchedProduct.BrandId) ||
                         (x.ProductId == null && x.CategoryId == null && x.BrandId == null))
                    && x.IsActive && x.ValidFrom <= now && x.ValidTo >= now)
            .Where(x => x.ApplyTo == DiscountApplyTo.All || x.ApplyTo == (isOnlineOrder ? DiscountApplyTo.Store : DiscountApplyTo.POS))
            .OrderByDescending(x => x.ProductId != null ? 4 : (x.CategoryId != null ? 3 : (x.BrandId != null ? 2 : 1)))
            .FirstOrDefaultAsync();

        decimal basePrice = (isOnlineOrder && searchedProduct.OnlinePrice.HasValue && searchedProduct.OnlinePrice.Value > 0)
            ? searchedProduct.OnlinePrice.Value
            : searchedProduct.Price;

        decimal? channelDiscount = isOnlineOrder
            ? ((searchedProduct.OnlineDiscountPrice.HasValue && searchedProduct.OnlineDiscountPrice.Value > 0)
                ? searchedProduct.OnlineDiscountPrice
                : ((searchedProduct.OnlinePrice.HasValue && searchedProduct.OnlinePrice.Value > 0) ? null : searchedProduct.DiscountPrice))
            : searchedProduct.DiscountPrice;

        decimal effectiveDiscountPrice = (channelDiscount.HasValue && channelDiscount.Value > 0 && channelDiscount.Value < basePrice)
            ? channelDiscount.Value
            : basePrice;

        if (activeDiscount != null)
        {
            if (activeDiscount.DiscountType == DiscountType.Percentage && activeDiscount.DiscountValue > 0)
            {
                decimal calculatedDisc = basePrice * (1 - activeDiscount.DiscountValue / 100m);
                if (calculatedDisc < effectiveDiscountPrice) effectiveDiscountPrice = calculatedDisc;
            }
            else if (activeDiscount.DiscountType == DiscountType.FixedAmount && activeDiscount.DiscountValue > 0)
            {
                decimal calculatedDisc = Math.Max(0, basePrice - activeDiscount.DiscountValue);
                if (calculatedDisc < effectiveDiscountPrice) effectiveDiscountPrice = calculatedDisc;
            }
        }

        decimal variantAdj = (isOnlineOrder && matchedVariant?.OnlinePriceAdjustment.HasValue == true)
            ? matchedVariant.OnlinePriceAdjustment.Value
            : (matchedVariant?.PriceAdjustment ?? 0);
        return new ResolvedReplacementInfo
        {
            Product = searchedProduct,
            Variant = matchedVariant,
            Color = matchedVariant != null ? (!string.IsNullOrEmpty(matchedVariant.ColorAr) ? matchedVariant.ColorAr : matchedVariant.Color ?? requestedColor) : requestedColor,
            Size = matchedVariant?.Size ?? requestedSize,
            OriginalUnitPrice = basePrice + variantAdj,
            FinalUnitPrice = effectiveDiscountPrice + variantAdj
        };
    }

    private async Task<string> GenerateExchangeOrderNumberAsync(string baseOrderNumber)
    {
        string candidate = $"{baseOrderNumber}-EX";
        int suffix = 2;
        while (await _db.Orders.AsNoTracking().AnyAsync(o => o.OrderNumber == candidate))
        {
            candidate = $"{baseOrderNumber}-EX{suffix}";
            suffix++;
        }
        return candidate;
    }

    /// <summary>
    /// موافقة الإدارة على طلب الاستبدال — يدعم 3 مسارات ذكية حسب حالة الطلب الأصلي:
    /// 1) قبل الشحن: تعديل مباشر على نفس الأوردر
    /// 2) خرج للتوصيل (OutForDelivery): تحويل الأصلي لمرتجع شحن + إنشاء أوردر بديل جديد Pending
    /// 3) تم التسليم (Delivered): الإبقاء على الأصلي + إنشاء أوردر استبدال بوسطة (type: 30) بفرق السعر + الشحن
    /// </summary>
    [HttpPost("return-exchange-requests/{requestId}/approve-exchange")]
    public async Task<IActionResult> ApproveExchange(int requestId, [FromBody] ApproveExchangeRequestDto? dto = null)
    {
        var req = await _db.ReturnExchangeRequests
            .Include(r => r.Order)
                .ThenInclude(o => o.Items)
                    .ThenInclude(oi => oi.Product)
            .Include(r => r.Items)
                .ThenInclude(i => i.OrderItem)
                    .ThenInclude(oi => oi!.Product)
            .FirstOrDefaultAsync(r => r.Id == requestId);

        if (req == null) return NotFound("الطلب غير موجود.");
        if (req.Type != ReturnExchangeType.Exchange) return BadRequest("هذا الطلب ليس طلب استبدال.");
        if (req.Status == ReturnExchangeStatus.Rejected) return BadRequest("هذا الطلب مرفوض مسبقاً.");
        if (req.Status != ReturnExchangeStatus.Pending) return BadRequest("تمت معالجة طلب الاستبدال هذا مسبقاً.");
        if (req.Order == null) return BadRequest("الطلب الأصلي غير موجود.");

        var now = TimeHelper.GetEgyptTime();
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "system";
        var userName = User.FindFirstValue(ClaimTypes.Name) ?? "System";
        int? targetWarehouseId = req.Order.WarehouseId;
        if (!targetWarehouseId.HasValue || targetWarehouseId.Value == 0)
        {
            targetWarehouseId = await _db.Warehouses.Where(w => w.IsActive).Select(w => (int?)w.Id).FirstOrDefaultAsync();
        }

        bool isPreShipment = req.Order.Status == OrderStatus.Pending ||
                             req.Order.Status == OrderStatus.Confirmed ||
                             req.Order.Status == OrderStatus.Processing ||
                             req.Order.Status == OrderStatus.ReadyForPickup;

        bool isOutForDelivery = req.Order.Status == OrderStatus.OutForDelivery ||
                                req.Order.Status == OrderStatus.ReturnInShipping;

        // =========================================================================
        // PATH 1: PRE-SHIPMENT (تعديل مباشر على نفس الأوردر قبل الشحن)
        // =========================================================================
        if (isPreShipment)
        {
            decimal oldVal = 0;
            decimal newVal = 0;

            foreach (var reqItem in req.Items)
            {
                var orderItem = reqItem.OrderItem;
                if (orderItem == null) continue;

                var resolved = await ResolveReplacementProductAsync(reqItem, orderItem, req.Order.Source);
                if (resolved == null) continue;

                oldVal += orderItem.UnitPrice * reqItem.Quantity;
                newVal += resolved.FinalUnitPrice * reqItem.Quantity;

                // 1. Restock old item via InventoryService audit trail
                if (_inventory != null)
                {
                    await _inventory.LogMovementAsync(
                        InventoryMovementType.ReturnIn,
                        reqItem.Quantity,
                        orderItem.ProductId,
                        orderItem.ProductVariantId,
                        req.Order.OrderNumber,
                        $"استبدال قبل الشحن (إعادة القديم) - طلب #{req.Id}",
                        userId,
                        orderItem.Product?.CostPrice ?? 0,
                        req.Order.Source,
                        autoSave: false,
                        warehouseId: targetWarehouseId
                    );
                }
                if (req.Order.Source == OrderSource.Website && orderItem.ProductVariantId.HasValue)
                {
                    var oldVar = await _db.ProductVariants.FindAsync(orderItem.ProductVariantId.Value);
                    if (oldVar?.MaxOnlineStock != null) oldVar.MaxOnlineStock += reqItem.Quantity;
                }

                // 2. Deduct new replacement item via InventoryService audit trail
                if (_inventory != null)
                {
                    await _inventory.LogMovementAsync(
                        InventoryMovementType.Sale,
                        -reqItem.Quantity,
                        resolved.Product.Id,
                        resolved.Variant?.Id,
                        req.Order.OrderNumber,
                        $"استبدال قبل الشحن (صرف البديل) - طلب #{req.Id}",
                        userId,
                        resolved.Product.CostPrice ?? 0,
                        req.Order.Source,
                        autoSave: false,
                        warehouseId: targetWarehouseId
                    );
                }
                if (req.Order.Source == OrderSource.Website && resolved.Variant != null && resolved.Variant.MaxOnlineStock.HasValue)
                {
                    resolved.Variant.MaxOnlineStock = Math.Max(0, resolved.Variant.MaxOnlineStock.Value - reqItem.Quantity);
                }

                // 3. Update OrderItem in-place
                orderItem.ProductId = resolved.Product.Id;
                orderItem.ProductVariantId = resolved.Variant?.Id;
                orderItem.ProductNameAr = resolved.Product.NameAr;
                orderItem.ProductNameEn = !string.IsNullOrEmpty(resolved.Product.NameEn) ? resolved.Product.NameEn : resolved.Product.NameAr;
                orderItem.SKU = resolved.Product.SKU;
                orderItem.Color = resolved.Color;
                orderItem.Size = resolved.Size;
                orderItem.OriginalUnitPrice = resolved.OriginalUnitPrice;
                orderItem.UnitPrice = resolved.FinalUnitPrice;
                orderItem.DiscountAmount = Math.Max(0, (resolved.OriginalUnitPrice - resolved.FinalUnitPrice) * orderItem.Quantity);
                orderItem.TotalPrice = resolved.FinalUnitPrice * orderItem.Quantity;
                if (orderItem.HasTax && orderItem.VatRateApplied.HasValue && orderItem.VatRateApplied.Value > 0)
                {
                    orderItem.ItemVatAmount = Math.Round((orderItem.TotalPrice * orderItem.VatRateApplied.Value) / 100m, 2);
                }
            }

            decimal subTotal = req.Order.Items.Sum(i => (i.OriginalUnitPrice > 0 ? i.OriginalUnitPrice : i.UnitPrice) * i.Quantity);
            decimal itemDiscounts = req.Order.Items.Sum(i => i.DiscountAmount);
            decimal totalVat = req.Order.Items.Sum(i => i.ItemVatAmount);

            req.Order.SubTotal = subTotal;
            req.Order.TemporalDiscount = itemDiscounts;
            req.Order.TotalVatAmount = totalVat;
            req.Order.TotalAmount = Math.Max(0, subTotal - req.Order.DiscountAmount - req.Order.TemporalDiscount + req.Order.DeliveryFee + totalVat);
            req.Order.AdminNotes = (req.Order.AdminNotes ?? "") + $" | [تم تنفيذ الاستبدال قبل الشحن #{req.Id}]";
            req.Order.UpdatedAt = now;

            req.ExchangeMode = "InPlace";
            req.PriceDifference = newVal - oldVal;
            req.ExchangeShippingFee = 0;
            req.Status = ReturnExchangeStatus.Completed;
            req.AdminNotes = $"[استبدال قبل الشحن — تم تحديث الصنف بالفاتورة والمخزن مباشرة بتاريخ {now:yyyy-MM-dd HH:mm}]" + (!string.IsNullOrWhiteSpace(dto?.AdminNotes) ? $" | {dto.AdminNotes}" : "");

            await _db.SaveChangesAsync();

            if (_accounting != null)
            {
                try { await _accounting.PostSalesOrderAsync(req.Order); }
                catch (Exception ex) { _logger.LogError(ex, "Failed to sync sales journal entry for order #{OrderNumber}", req.Order.OrderNumber); }
            }

            await SendExchangeApprovedNotificationsAsync(req, $"تمت الموافقة على طلب الاستبدال للفاتورة #{req.Order.OrderNumber} وتحديث الفاتورة بنجاح.");

            return Ok(new
            {
                message = "تمت الموافقة على الاستبدال وتحديث الفاتورة والمخزن بنجاح 🌟",
                exchangeMode = req.ExchangeMode,
                priceDifference = req.PriceDifference
            });
        }

        // =========================================================================
        // PATH 2: OUT FOR DELIVERY (خرج للتوصيل والعميل لم يستلم وطلب استبدال)
        // تحويل الأوردر الأصلي لمرتجع لدى الشحن + إنشاء أوردر بديل جديد Pending
        // =========================================================================
        if (isOutForDelivery)
        {
            string newOrderNumber = await GenerateExchangeOrderNumberAsync(req.Order.OrderNumber);
            decimal failedDeliveryFee = dto?.ChargeFailedDeliveryShipping == true ? req.Order.DeliveryFee : 0m;
            decimal newDeliveryFee = (dto?.CustomExchangeShippingFee ?? req.Order.DeliveryFee) + failedDeliveryFee;

            var replacementLookup = req.Items.ToDictionary(i => i.OrderItemId, i => i);
            var newOrderItems = new List<OrderItem>();
            decimal oldExchangedValue = 0m;
            decimal newExchangedValue = 0m;

            foreach (var origItem in req.Order.Items)
            {
                if (replacementLookup.TryGetValue(origItem.Id, out var reqItem))
                {
                    var resolved = await ResolveReplacementProductAsync(reqItem, origItem, req.Order.Source);
                    if (resolved != null)
                    {
                        oldExchangedValue += origItem.UnitPrice * reqItem.Quantity;
                        newExchangedValue += resolved.FinalUnitPrice * reqItem.Quantity;

                        decimal lineTotal = resolved.FinalUnitPrice * reqItem.Quantity;
                        decimal lineDisc = Math.Max(0, (resolved.OriginalUnitPrice - resolved.FinalUnitPrice) * reqItem.Quantity);
                        decimal lineVat = (resolved.Product.HasTax && resolved.Product.VatRate.HasValue && resolved.Product.VatRate.Value > 0)
                            ? Math.Round((lineTotal * resolved.Product.VatRate.Value) / 100m, 2)
                            : 0m;

                        newOrderItems.Add(new OrderItem
                        {
                            ProductId = resolved.Product.Id,
                            ProductVariantId = resolved.Variant?.Id,
                            ProductNameAr = resolved.Product.NameAr,
                            ProductNameEn = !string.IsNullOrEmpty(resolved.Product.NameEn) ? resolved.Product.NameEn : resolved.Product.NameAr,
                            SKU = resolved.Product.SKU,
                            Color = resolved.Color,
                            Size = resolved.Size,
                            Quantity = reqItem.Quantity,
                            OriginalUnitPrice = resolved.OriginalUnitPrice,
                            UnitPrice = resolved.FinalUnitPrice,
                            DiscountAmount = lineDisc,
                            TotalPrice = lineTotal,
                            HasTax = resolved.Product.HasTax,
                            VatRateApplied = resolved.Product.VatRate,
                            ItemVatAmount = lineVat,
                            CreatedAt = now
                        });

                        // If only part of the quantity was exchanged, keep the remaining qty of the original item on the new order
                        int remainingOrigQty = origItem.Quantity - reqItem.Quantity;
                        if (remainingOrigQty > 0)
                        {
                            newOrderItems.Add(CloneOrderItemForNewOrder(origItem, remainingOrigQty, now));
                        }
                        continue;
                    }
                }

                // Non-exchanged item from the same unreceived order -> include in the new replacement order
                newOrderItems.Add(CloneOrderItemForNewOrder(origItem, origItem.Quantity, now));
            }

            decimal newSubTotal = newOrderItems.Sum(i => (i.OriginalUnitPrice > 0 ? i.OriginalUnitPrice : i.UnitPrice) * i.Quantity);
            decimal newItemDiscounts = newOrderItems.Sum(i => i.DiscountAmount);
            decimal newTotalVat = newOrderItems.Sum(i => i.ItemVatAmount);
            decimal newTotalAmount = Math.Max(0, newSubTotal + newDeliveryFee - req.Order.DiscountAmount - newItemDiscounts - req.Order.LoyaltyDiscountAmount - req.Order.PrepaidDiscount);
            decimal transferredPaid = Math.Min(req.Order.PaidAmount, newTotalAmount);

            var replacementOrder = new Order
            {
                OrderNumber = newOrderNumber,
                CustomerId = req.Order.CustomerId,
                Status = OrderStatus.Pending,
                FulfillmentType = req.Order.FulfillmentType,
                PaymentMethod = transferredPaid >= newTotalAmount ? req.Order.PaymentMethod : PaymentMethod.Cash,
                PaymentStatus = transferredPaid >= newTotalAmount ? PaymentStatus.Paid : (transferredPaid > 0 ? PaymentStatus.PartiallyPaid : PaymentStatus.Pending),
                Source = req.Order.Source,
                DeliveryAddressId = req.Order.DeliveryAddressId,
                DeliveryFee = newDeliveryFee,
                DeliveryNotes = req.Order.DeliveryNotes,
                CustomerNotes = req.Order.CustomerNotes,
                SubTotal = newSubTotal,
                DiscountAmount = req.Order.DiscountAmount,
                CouponCode = req.Order.CouponCode,
                TemporalDiscount = newItemDiscounts,
                LoyaltyDiscountAmount = req.Order.LoyaltyDiscountAmount,
                PrepaidDiscount = req.Order.PrepaidDiscount,
                TotalVatAmount = newTotalVat,
                TotalAmount = newTotalAmount,
                PaidAmount = transferredPaid,
                BranchId = req.Order.BranchId,
                WarehouseId = targetWarehouseId,
                SalesPersonId = req.Order.SalesPersonId,
                ParentOrderId = req.Order.Id,
                ParentOrderNumber = req.Order.OrderNumber,
                IsExchangeOrder = false, // شحنة SEND عادية لأن الشحنة القديمة مع بوسطة بالفعل (RTO)
                AdminNotes = $"[أوردر بديل عن شحنة قيد التوصيل #{req.Order.OrderNumber} - طلب استبدال #{req.Id}]" + (transferredPaid > 0 ? $" | تم تحويل مبلغ مدفوع مسبقاً {transferredPaid:N2} ج.م" : ""),
                CreatedAt = now,
                UpdatedAt = now,
                Items = newOrderItems
            };

            replacementOrder.StatusHistory.Add(new OrderStatusHistory
            {
                Status = OrderStatus.Pending,
                Note = $"تم إنشاء أوردر بديل تلقائياً لطلب الاستبدال #{req.Id} (الأصل #{req.Order.OrderNumber} مرتجع لدى الشحن)",
                ChangedByUserId = userId,
                ChangedByName = userName,
                CreatedAt = now
            });

            _db.Orders.Add(replacementOrder);

            // Deduct stock for the new replacement order items (OLD items are NOT restocked until warehouse receives RTO!)
            foreach (var ni in newOrderItems)
            {
                if (_inventory != null)
                {
                    var prodCost = ni.ProductId.HasValue ? ((await _db.Products.AsNoTracking().FirstOrDefaultAsync(p => p.Id == ni.ProductId.Value))?.CostPrice ?? 0) : 0;
                    await _inventory.LogMovementAsync(
                        InventoryMovementType.Sale,
                        -ni.Quantity,
                        ni.ProductId,
                        ni.ProductVariantId,
                        newOrderNumber,
                        $"صرف أصناف أوردر استبدال #{newOrderNumber} (بدلاً من #{req.Order.OrderNumber})",
                        userId,
                        prodCost,
                        replacementOrder.Source,
                        autoSave: false,
                        warehouseId: targetWarehouseId
                    );
                }
                if (replacementOrder.Source == OrderSource.Website && ni.ProductVariantId.HasValue)
                {
                    var v = await _db.ProductVariants.FindAsync(ni.ProductVariantId.Value);
                    if (v?.MaxOnlineStock != null) v.MaxOnlineStock = Math.Max(0, v.MaxOnlineStock.Value - ni.Quantity);
                }
            }

            // Move original order to ReturnInShipping (awaiting physical return from courier)
            if (req.Order.Status != OrderStatus.ReturnInShipping)
            {
                req.Order.Status = OrderStatus.ReturnInShipping;
                req.Order.UpdatedAt = now;
                req.Order.AdminNotes = (req.Order.AdminNotes ?? "") + $" | [تحويل لمرتجع شحن لإنشاء أوردر بديل #{newOrderNumber} - طلب #{req.Id}]";
                req.Order.StatusHistory.Add(new OrderStatusHistory
                {
                    OrderId = req.Order.Id,
                    Status = OrderStatus.ReturnInShipping,
                    Note = $"تم طلب استبدال أثناء التوصيل (#{req.Id}) — الشحنة الأصلية مرتجع لدى الشحن، وتم إنشاء الأوردر البديل #{newOrderNumber}",
                    ChangedByUserId = userId,
                    ChangedByName = userName,
                    CreatedAt = now
                });
            }

            await _db.SaveChangesAsync();

            req.ExchangeMode = "OutForDeliverySplit";
            req.ExchangeOrderId = replacementOrder.Id;
            req.ExchangeOrderNumber = replacementOrder.OrderNumber;
            req.PriceDifference = newExchangedValue - oldExchangedValue;
            req.ExchangeShippingFee = newDeliveryFee;
            req.Status = ReturnExchangeStatus.Approved; // بانتظار وصول الشحنة القديمة للمخزن
            req.AdminNotes = $"[استبدال أثناء التوصيل — تم تحويل #{req.Order.OrderNumber} لمرتجع شحن وإنشاء أوردر بديل #{replacementOrder.OrderNumber} بحالة قيد الانتظار بتاريخ {now:yyyy-MM-dd HH:mm}]" + (!string.IsNullOrWhiteSpace(dto?.AdminNotes) ? $" | {dto.AdminNotes}" : "");

            await _db.SaveChangesAsync();

            if (_accounting != null)
            {
                try { await _accounting.PostSalesOrderAsync(replacementOrder); }
                catch (Exception ex) { _logger.LogError(ex, "Failed to post sales entry for replacement order #{OrderNumber}", replacementOrder.OrderNumber); }
            }

            await SendExchangeApprovedNotificationsAsync(req, $"تم قبول طلب الاستبدال وإنشاء طلبك البديل رقم #{replacementOrder.OrderNumber} وسيتم التواصل معك لتأكيد الشحن.");

            return Ok(new
            {
                message = $"تم تحويل الطلب الأصلي #{req.Order.OrderNumber} إلى (مرتجع لدى الشحن) وإنشاء الأوردر البديل #{replacementOrder.OrderNumber} بحالة قيد الانتظار بنجاح 🚚",
                exchangeMode = req.ExchangeMode,
                exchangeOrderId = replacementOrder.Id,
                exchangeOrderNumber = replacementOrder.OrderNumber,
                priceDifference = req.PriceDifference,
                exchangeShippingFee = req.ExchangeShippingFee
            });
        }

        // =========================================================================
        // PATH 3: DELIVERED (العميل استلم الطلب فعلاً ثم طلب استبدال)
        // الإبقاء على الأوردر الأصلي Delivered + إنشاء أوردر استبدال بوسطة (type: 30) بفرق السعر + الشحن
        // =========================================================================
        {
            string exchangeOrderNumber = await GenerateExchangeOrderNumberAsync(req.Order.OrderNumber);

            bool isDefectOrWrong = req.Reason?.Contains("عيب تصنيع") == true ||
                                   req.Reason?.Contains("صنف خطأ") == true ||
                                   req.Reason?.Contains("Manufacturing", StringComparison.OrdinalIgnoreCase) == true ||
                                   req.Reason?.Contains("Wrong Item", StringComparison.OrdinalIgnoreCase) == true;

            bool chargeShipping = dto?.ChargeExchangeShipping ?? !isDefectOrWrong;
            decimal exchangeShippingFee = chargeShipping ? (dto?.CustomExchangeShippingFee ?? req.Order.DeliveryFee) : 0m;

            var exchangeItems = new List<OrderItem>();
            var oldItemsDescParts = new List<string>();
            decimal oldItemsValue = 0m;
            decimal newItemsValue = 0m;

            foreach (var reqItem in req.Items)
            {
                var orderItem = reqItem.OrderItem;
                if (orderItem == null) continue;

                var resolved = await ResolveReplacementProductAsync(reqItem, orderItem, req.Order.Source);
                if (resolved == null) continue;

                oldItemsValue += orderItem.UnitPrice * reqItem.Quantity;
                newItemsValue += resolved.FinalUnitPrice * reqItem.Quantity;

                string oldMeta = string.Join(" / ", new[] { orderItem.Color, orderItem.Size }.Where(s => !string.IsNullOrWhiteSpace(s)));
                oldItemsDescParts.Add($"{reqItem.Quantity}x {orderItem.ProductNameAr}" + (!string.IsNullOrEmpty(oldMeta) ? $" ({oldMeta})" : ""));

                decimal lineTotal = resolved.FinalUnitPrice * reqItem.Quantity;
                decimal lineDisc = Math.Max(0, (resolved.OriginalUnitPrice - resolved.FinalUnitPrice) * reqItem.Quantity);
                decimal lineVat = (resolved.Product.HasTax && resolved.Product.VatRate.HasValue && resolved.Product.VatRate.Value > 0)
                    ? Math.Round((lineTotal * resolved.Product.VatRate.Value) / 100m, 2)
                    : 0m;

                exchangeItems.Add(new OrderItem
                {
                    ProductId = resolved.Product.Id,
                    ProductVariantId = resolved.Variant?.Id,
                    ProductNameAr = resolved.Product.NameAr,
                    ProductNameEn = !string.IsNullOrEmpty(resolved.Product.NameEn) ? resolved.Product.NameEn : resolved.Product.NameAr,
                    SKU = resolved.Product.SKU,
                    Color = resolved.Color,
                    Size = resolved.Size,
                    Quantity = reqItem.Quantity,
                    OriginalUnitPrice = resolved.OriginalUnitPrice,
                    UnitPrice = resolved.FinalUnitPrice,
                    DiscountAmount = lineDisc,
                    TotalPrice = lineTotal,
                    HasTax = resolved.Product.HasTax,
                    VatRateApplied = resolved.Product.VatRate,
                    ItemVatAmount = lineVat,
                    CreatedAt = now
                });
            }

            if (!exchangeItems.Any())
            {
                return BadRequest("تعذر تحديد الأصناف البديلة لطلب الاستبدال.");
            }

            decimal priceDiff = newItemsValue - oldItemsValue;
            decimal exSubTotal = exchangeItems.Sum(i => (i.OriginalUnitPrice > 0 ? i.OriginalUnitPrice : i.UnitPrice) * i.Quantity);
            decimal exItemDiscounts = exchangeItems.Sum(i => i.DiscountAmount);
            decimal exTotalVat = exchangeItems.Sum(i => i.ItemVatAmount);
            decimal exTotalAmount = Math.Max(0, exSubTotal - exItemDiscounts + exchangeShippingFee + exTotalVat);

            // Credit the old item's value as PaidAmount so RemainingAmount == COD to collect (PriceDiff + ExchangeShipping)
            decimal creditFromOldItem = Math.Min(oldItemsValue, exTotalAmount);
            decimal codToCollect = Math.Max(0, exTotalAmount - creditFromOldItem);
            decimal excessCustomerCredit = Math.Max(0, oldItemsValue - exTotalAmount);

            string returnDesc = "استلام من العميل: " + string.Join(" + ", oldItemsDescParts);

            var exchangeOrder = new Order
            {
                OrderNumber = exchangeOrderNumber,
                CustomerId = req.Order.CustomerId,
                Status = OrderStatus.Confirmed,
                FulfillmentType = req.Order.FulfillmentType,
                PaymentMethod = codToCollect > 0 ? PaymentMethod.Cash : PaymentMethod.CustomerBalance,
                PaymentStatus = codToCollect <= 0 ? PaymentStatus.Paid : PaymentStatus.PartiallyPaid,
                Source = req.Order.Source,
                DeliveryAddressId = req.Order.DeliveryAddressId,
                DeliveryFee = exchangeShippingFee,
                DeliveryNotes = $"شحنة استبدال للأوردر #{req.Order.OrderNumber} | {returnDesc}",
                CustomerNotes = req.Order.CustomerNotes,
                SubTotal = exSubTotal,
                DiscountAmount = 0,
                TemporalDiscount = exItemDiscounts,
                TotalVatAmount = exTotalVat,
                TotalAmount = exTotalAmount,
                PaidAmount = creditFromOldItem,
                BranchId = req.Order.BranchId,
                WarehouseId = targetWarehouseId,
                SalesPersonId = req.Order.SalesPersonId,
                ParentOrderId = req.Order.Id,
                ParentOrderNumber = req.Order.OrderNumber,
                IsExchangeOrder = true, // شحنة استبدال بوسطة (type: 30)
                ExchangeReturnDescription = returnDesc,
                AdminNotes = $"[أوردر استبدال بوسطة للأصل #{req.Order.OrderNumber} - طلب #{req.Id} | فرق السعر: {priceDiff:N2} | شحن الاستبدال: {exchangeShippingFee:N2} | تحصيل COD: {codToCollect:N2}]" +
                             (excessCustomerCredit > 0 ? $" | [رصيد متبقي لصالح العميل: {excessCustomerCredit:N2} ج.م]" : ""),
                CreatedAt = now,
                UpdatedAt = now,
                Items = exchangeItems
            };

            exchangeOrder.StatusHistory.Add(new OrderStatusHistory
            {
                Status = OrderStatus.Confirmed,
                Note = $"تم إنشاء أوردر استبدال (Bosta Exchange) لطلب الاستبدال #{req.Id} عن الفاتورة #{req.Order.OrderNumber}",
                ChangedByUserId = userId,
                ChangedByName = userName,
                CreatedAt = now
            });

            _db.Orders.Add(exchangeOrder);

            // Deduct ONLY the new replacement items (OLD items are NOT restocked until received at warehouse!)
            foreach (var ei in exchangeItems)
            {
                if (_inventory != null)
                {
                    var prodCost = ei.ProductId.HasValue ? ((await _db.Products.AsNoTracking().FirstOrDefaultAsync(p => p.Id == ei.ProductId.Value))?.CostPrice ?? 0) : 0;
                    await _inventory.LogMovementAsync(
                        InventoryMovementType.Sale,
                        -ei.Quantity,
                        ei.ProductId,
                        ei.ProductVariantId,
                        exchangeOrderNumber,
                        $"صرف بديل استبدال #{exchangeOrderNumber} (عن #{req.Order.OrderNumber})",
                        userId,
                        prodCost,
                        exchangeOrder.Source,
                        autoSave: false,
                        warehouseId: targetWarehouseId
                    );
                }
                if (exchangeOrder.Source == OrderSource.Website && ei.ProductVariantId.HasValue)
                {
                    var v = await _db.ProductVariants.FindAsync(ei.ProductVariantId.Value);
                    if (v?.MaxOnlineStock != null) v.MaxOnlineStock = Math.Max(0, v.MaxOnlineStock.Value - ei.Quantity);
                }
            }

            // Log timeline note on original Delivered order without altering its status or financial totals
            req.Order.AdminNotes = (req.Order.AdminNotes ?? "") + $" | [تم إنشاء أوردر استبدال #{exchangeOrderNumber} لطلب #{req.Id}]";
            req.Order.UpdatedAt = now;

            await _db.SaveChangesAsync();

            req.ExchangeMode = "DeliveredExchange";
            req.ExchangeOrderId = exchangeOrder.Id;
            req.ExchangeOrderNumber = exchangeOrder.OrderNumber;
            req.PriceDifference = priceDiff;
            req.ExchangeShippingFee = exchangeShippingFee;
            req.Status = ReturnExchangeStatus.Approved; // بانتظار استلام القطعة القديمة بالمخزن من المندوب
            req.AdminNotes = $"[استبدال بعد التسليم — تم إنشاء أوردر استبدال بوسطة #{exchangeOrder.OrderNumber} (COD: {codToCollect:N2} ج.م) بتاريخ {now:yyyy-MM-dd HH:mm}. بانتظار وصول القطعة القديمة للمخزن]" + (!string.IsNullOrWhiteSpace(dto?.AdminNotes) ? $" | {dto.AdminNotes}" : "");

            await _db.SaveChangesAsync();

            if (_accounting != null)
            {
                try { await _accounting.PostSalesOrderAsync(exchangeOrder); }
                catch (Exception ex) { _logger.LogError(ex, "Failed to post sales entry for exchange order #{OrderNumber}", exchangeOrder.OrderNumber); }
            }

            await SendExchangeApprovedNotificationsAsync(req, $"تمت الموافقة على طلب الاستبدال للفاتورة #{req.Order.OrderNumber} وتم تجهيز شحنة الاستبدال رقم #{exchangeOrder.OrderNumber}.");

            return Ok(new
            {
                message = $"تم إنشاء أوردر استبدال بوسطة #{exchangeOrder.OrderNumber} بنجاح (المطلوب تحصيله COD: {codToCollect:N2} ج.م). سيتم إعادة القطعة القديمة للمخزن عند تأكيد وصولها 🔄",
                exchangeMode = req.ExchangeMode,
                exchangeOrderId = exchangeOrder.Id,
                exchangeOrderNumber = exchangeOrder.OrderNumber,
                priceDifference = req.PriceDifference,
                exchangeShippingFee = req.ExchangeShippingFee,
                codToCollect
            });
        }
    }

    private static OrderItem CloneOrderItemForNewOrder(OrderItem src, int qty, DateTime now)
    {
        decimal unitPrice = src.UnitPrice;
        decimal origUnit = src.OriginalUnitPrice > 0 ? src.OriginalUnitPrice : src.UnitPrice;
        decimal lineTotal = unitPrice * qty;
        decimal lineDisc = Math.Max(0, (origUnit - unitPrice) * qty);
        decimal lineVat = (src.HasTax && src.VatRateApplied.HasValue && src.VatRateApplied.Value > 0)
            ? Math.Round((lineTotal * src.VatRateApplied.Value) / 100m, 2)
            : 0m;

        return new OrderItem
        {
            ProductId = src.ProductId,
            ProductVariantId = src.ProductVariantId,
            ProductNameAr = src.ProductNameAr,
            ProductNameEn = src.ProductNameEn,
            SKU = src.SKU,
            Size = src.Size,
            Color = src.Color,
            Quantity = qty,
            OriginalUnitPrice = origUnit,
            UnitPrice = unitPrice,
            DiscountAmount = lineDisc,
            TotalPrice = lineTotal,
            HasTax = src.HasTax,
            VatRateApplied = src.VatRateApplied,
            ItemVatAmount = lineVat,
            CreatedAt = now
        };
    }

    private async Task SendExchangeApprovedNotificationsAsync(ReturnExchangeRequest req, string arMessage)
    {
        try
        {
            if (_notificationService != null)
            {
                var custForNotif = await _db.Customers.AsNoTracking().FirstOrDefaultAsync(c => c.Id == req.CustomerId);
                var custAppUserId = custForNotif?.AppUserId;
                if (!string.IsNullOrEmpty(custAppUserId))
                {
                    await _notificationService.SendAsync(
                        custAppUserId,
                        "تمت الموافقة على طلب الاستبدال 🎉",
                        "Exchange Request Approved",
                        arMessage,
                        $"Your exchange request for order #{req.Order?.OrderNumber} has been approved.",
                        "CustomerOrder",
                        req.ExchangeOrderId ?? req.OrderId
                    );
                }
            }
        }
        catch { }

        try
        {
            await _hubContext.Clients.All.SendAsync("DashboardUpdate", new { type = "OrderUpdated", id = req.OrderId });
            await _hubContext.Clients.All.SendAsync("DashboardUpdated", new { type = "OrderUpdated", id = req.OrderId });
        }
        catch { }
    }

    /// <summary>
    /// موافقة تمهيدية من الإدارة على طلب الاسترجاع (في انتظار الشحن للمخزن)
    /// </summary>
    [HttpPost("return-exchange-requests/{requestId}/approve-return")]
    public async Task<IActionResult> ApproveReturn(int requestId)
    {
        var req = await _db.ReturnExchangeRequests
            .Include(r => r.Order)
                .ThenInclude(o => o.Items)
                    .ThenInclude(oi => oi.Product)
            .Include(r => r.Items)
                .ThenInclude(i => i.OrderItem)
                    .ThenInclude(oi => oi!.Product)
            .FirstOrDefaultAsync(r => r.Id == requestId);
            
        if (req == null) return NotFound("الطلب غير موجود.");
        if (req.Type != ReturnExchangeType.Return) return BadRequest("هذا الطلب ليس طلب استرجاع.");
        if (req.Status != ReturnExchangeStatus.Pending) return BadRequest("الطلب ليس في حالة قيد الانتظار.");

        req.Status = ReturnExchangeStatus.Approved;
        req.AdminNotes = $"[موافقة تمهيدية - بانتظار استلام المرتجع بالمخزن {TimeHelper.GetEgyptTime():yyyy-MM-dd HH:mm}]";

        // تحديث حالة الطلب لـ "مرتجع لدى شركة الشحن"
        if (req.Order != null)
        {
            var now = TimeHelper.GetEgyptTime();
            req.Order.UpdatedAt = now;
            if (req.Order.Status != OrderStatus.ReturnInShipping)
            {
                req.Order.Status = OrderStatus.ReturnInShipping;
                req.Order.StatusHistory.Add(new OrderStatusHistory
                {
                    OrderId = req.Order.Id,
                    Status = OrderStatus.ReturnInShipping,
                    Note = $"تم الموافقة المبدئية على المرتجع، الشحنة الآن مرتجع لدى شركة الشحن (طلب #{req.Id})",
                    ChangedByUserId = User.FindFirstValue(System.Security.Claims.ClaimTypes.NameIdentifier) ?? "system",
                    ChangedByName = User.FindFirstValue(System.Security.Claims.ClaimTypes.Name) ?? "System",
                    CreatedAt = now
                });
            }
        }

        // 3. Generate Full / Partial Accounting Entry for Sales Return in General Ledger (Courier Virtual Warehouse)
        try
        {
            if (_accounting != null && req.Order != null)
            {
                bool isReturnedFromCourier = req.Order.Source != OrderSource.POS && req.Order.Status >= OrderStatus.OutForDelivery;
                bool isManufacturingDefect = req.Reason?.Contains("عيب تصنيع") == true || req.Reason?.Contains("صنف خطأ") == true || req.Reason?.Contains("Manufacturing") == true || req.Reason?.Contains("Wrong Item") == true;
                bool chargeReturnShipping = isReturnedFromCourier && !isManufacturingDefect;
                decimal returnShippingFee = chargeReturnShipping ? req.Order.DeliveryFee : 0;

                decimal totalRefundValue = 0;
                var returnedOrderItemsForAccounting = new List<OrderItem>();
                foreach (var reqItem in req.Items)
                {
                    if (reqItem.OrderItem != null)
                    {
                        var orig = reqItem.OrderItem;
                        int qty = Math.Max(1, reqItem.Quantity);
                        totalRefundValue += (orig.UnitPrice * qty);
                        returnedOrderItemsForAccounting.Add(new OrderItem
                        {
                            Id = orig.Id,
                            OrderId = orig.OrderId,
                            ProductId = orig.ProductId,
                            ProductVariantId = orig.ProductVariantId,
                            ProductNameAr = orig.ProductNameAr,
                            ProductNameEn = orig.ProductNameEn,
                            Quantity = qty,
                            UnitPrice = orig.UnitPrice,
                            OriginalUnitPrice = orig.OriginalUnitPrice,
                            DiscountAmount = orig.DiscountAmount,
                            TotalPrice = qty * orig.UnitPrice,
                            HasTax = orig.HasTax,
                            VatRateApplied = orig.VatRateApplied,
                            ItemVatAmount = orig.HasTax && orig.VatRateApplied.HasValue ? (qty * orig.UnitPrice * orig.VatRateApplied.Value / 100m) : 0m,
                            Product = orig.Product
                        });
                    }
                }

                bool isFullReturn = req.Order.Items.All(i => i.Quantity <= req.Items.Where(ri => ri.OrderItemId == i.Id).Sum(ri => ri.Quantity) + i.ReturnedQuantity);

                if (isFullReturn)
                {
                    await _accounting.PostSalesReturnAsync(req.Order, null, req.RefundShipping, chargeReturnShipping, returnShippingFee, isReturnedFromCourier);
                }
                else if (returnedOrderItemsForAccounting.Any())
                {
                    await _accounting.PostPartialSalesReturnAsync(
                        req.Order,
                        returnedOrderItemsForAccounting,
                        totalRefundValue,
                        null,
                        req.Order.Source != OrderSource.POS,
                        $"{req.Order.OrderNumber}-RTN-{req.Id}",
                        TimeHelper.GetEgyptTime(),
                        chargeReturnShipping,
                        returnShippingFee,
                        isReturnedFromCourier
                    );
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to post return accounting entry for request #{RequestId} on order #{OrderNumber}", req.Id, req.Order?.OrderNumber);
        }

        await _db.SaveChangesAsync();

        try
        {
            await _hubContext.Clients.All.SendAsync("DashboardUpdate", new { type = "OrderUpdated", id = req.OrderId });
            await _hubContext.Clients.All.SendAsync("DashboardUpdated", new { type = "ReturnExchangeRequest", id = req.Id });
        }
        catch { }

        return Ok(new { message = "تمت الموافقة المبدئية وتم إنشاء القيد. في انتظار وصول المنتجات للمخزن." });
    }

    /// <summary>
    /// تأكيد وصول الشحنة والمرتجع إلى المخزن (التأثير المخزني والمحاسبي المباشر)
    /// </summary>
    [HttpPost("return-exchange-requests/{requestId}/confirm-warehouse-receipt")]
    public async Task<IActionResult> ConfirmWarehouseReceipt(int requestId, [FromBody] ConfirmWarehouseReceiptDto dto)
    {
        var req = await _db.ReturnExchangeRequests
            .Include(r => r.Order)
                .ThenInclude(o => o.Items)
                    .ThenInclude(oi => oi.Product)
            .Include(r => r.Items)
                .ThenInclude(i => i.OrderItem)
                    .ThenInclude(oi => oi!.Product)
            .FirstOrDefaultAsync(r => r.Id == requestId);

        if (req == null) return NotFound("الطلب غير موجود.");
        if (req.Status == ReturnExchangeStatus.ReceivedAtWarehouse || req.Status == ReturnExchangeStatus.Completed)
        {
            return BadRequest("تم تأكيد استلام هذا الطلب بالمخزن مسبقاً.");
        }

        bool isExchangeReceipt = req.Type == ReturnExchangeType.Exchange;
        bool isDeliveredExchange = isExchangeReceipt && string.Equals(req.ExchangeMode, "DeliveredExchange", StringComparison.OrdinalIgnoreCase);
        bool isOutForDeliverySplit = isExchangeReceipt && string.Equals(req.ExchangeMode, "OutForDeliverySplit", StringComparison.OrdinalIgnoreCase);

        req.Status = isExchangeReceipt ? ReturnExchangeStatus.Completed : ReturnExchangeStatus.ReceivedAtWarehouse;
        req.ReceivedAtWarehouseAt = TimeHelper.GetEgyptTime();
        req.RefundAccountId = dto.RefundAccountId;
        req.RefundShipping = dto.RefundShipping ?? false;
        if (dto.IsDamaged)
        {
            req.AdminNotes = (req.AdminNotes ?? "") + " | [القطعة المستلمة تالفة]";
        }
        if (!string.IsNullOrEmpty(dto.AdminNotes))
        {
            req.AdminNotes = (req.AdminNotes ?? "") + $" | {dto.AdminNotes}";
        }

        decimal totalRefundValue = 0;
        int totalRestockedQty = 0;

        bool isDamagedFlag = dto.IsDamaged ||
                             req.Reason?.Contains("تالف", StringComparison.OrdinalIgnoreCase) == true ||
                             req.Reason?.Contains("damaged", StringComparison.OrdinalIgnoreCase) == true ||
                             req.AdminNotes?.Contains("تالف", StringComparison.OrdinalIgnoreCase) == true ||
                             req.AdminNotes?.Contains("damaged", StringComparison.OrdinalIgnoreCase) == true;

        // Build list of (OrderItem, QtyToRestock):
        // For OutForDeliverySplit, the ENTIRE unreceived original shipment returned from courier (RTO), so restock all unreturned items on the original order.
        var itemsToRestock = new List<(OrderItem OrderItem, int RequestedQty)>();
        if (isOutForDeliverySplit && req.Order != null)
        {
            foreach (var oi in req.Order.Items)
            {
                int rem = Math.Max(0, oi.Quantity - oi.ReturnedQuantity);
                if (rem > 0) itemsToRestock.Add((oi, rem));
            }
        }
        else
        {
            foreach (var reqItem in req.Items)
            {
                if (reqItem.OrderItem != null)
                {
                    itemsToRestock.Add((reqItem.OrderItem, reqItem.Quantity));
                }
            }
        }

        // 1. Restock items in inventory & update ReturnedQuantity + Log Movement
        foreach (var (orderItem, requestedQty) in itemsToRestock)
        {
            // 🛡️ DEDUPLICATION & STOCK INTEGRITY GUARD:
            // Cap to remaining unreturned quantity to make duplicate restocks impossible
            int remainingReturnable = Math.Max(0, orderItem.Quantity - orderItem.ReturnedQuantity);
            if (remainingReturnable <= 0)
            {
                _logger.LogWarning("Skip duplicate restock for OrderItem {OrderItemId} on Request {RequestId}. Already returned {Returned}/{Total}",
                    orderItem.Id, req.Id, orderItem.ReturnedQuantity, orderItem.Quantity);
                continue;
            }

            int qtyToRestock = Math.Min(requestedQty, remainingReturnable);
            if (qtyToRestock <= 0) continue;

            orderItem.ReturnedQuantity += qtyToRestock;
            totalRefundValue += (orderItem.UnitPrice * qtyToRestock);
            totalRestockedQty += qtyToRestock;

            if (_inventory != null)
            {
                string movementNote = isExchangeReceipt
                    ? $"استلام قطعة استبدال بالمخزن - طلب استبدال #{req.Id}"
                    : $"مرتجع شحنة بالمخزن - طلب استرجاع #{req.Id}";

                await _inventory.LogMovementAsync(
                    InventoryMovementType.ReturnIn,
                    qtyToRestock,
                    orderItem.ProductId,
                    orderItem.ProductVariantId,
                    req.Order.OrderNumber,
                    movementNote,
                    User.FindFirstValue(ClaimTypes.NameIdentifier),
                    0,
                    req.Order.Source,
                    false,
                    true,
                    true,
                    warehouseId: req.Order.WarehouseId,
                    isDamaged: isDamagedFlag
                );
            }
            else
            {
                if (orderItem.ProductVariantId.HasValue)
                {
                    var variant = await _db.ProductVariants.FirstOrDefaultAsync(v => v.Id == orderItem.ProductVariantId.Value);
                    if (variant != null) variant.StockQuantity += qtyToRestock;
                }
                else if (orderItem.ProductId.HasValue)
                {
                    var product = await _db.Products.FirstOrDefaultAsync(p => p.Id == orderItem.ProductId.Value);
                    if (product != null) product.TotalStock += qtyToRestock;
                }
            }

            if (req.Order.Source == OrderSource.Website && !isDamagedFlag && orderItem.ProductVariantId.HasValue)
            {
                var quotaVar = await _db.ProductVariants.FirstOrDefaultAsync(v => v.Id == orderItem.ProductVariantId.Value);
                if (quotaVar?.MaxOnlineStock != null)
                {
                    quotaVar.MaxOnlineStock += qtyToRestock;
                }
            }
        }

        // 🛡️ If all items were already restocked previously (e.g. duplicate return request confirmed)
        if (totalRestockedQty == 0 && req.Items.Any())
        {
            req.Status = ReturnExchangeStatus.ReceivedAtWarehouse;
            req.ReceivedAtWarehouseAt = TimeHelper.GetEgyptTime();
            req.AdminNotes = (req.AdminNotes ?? "") + " | [تنبيه أمان]: تم تخطي إضافة المخزون والقيود نظراً لأن الأصناف تم إرجاعها مسبقاً بالكامل.";
            if (req.Order != null)
            {
                bool alreadyFullReturn = req.Order.Items.All(i => i.ReturnedQuantity >= i.Quantity);
                var expectedStatus = alreadyFullReturn ? OrderStatus.Returned : OrderStatus.PartiallyReturned;
                if (req.Order.Status != OrderStatus.Returned && req.Order.Status != OrderStatus.PartiallyReturned)
                {
                    req.Order.Status = expectedStatus;
                }
                req.Order.UpdatedAt = TimeHelper.GetEgyptTime();
            }
            await _db.SaveChangesAsync();
            try
            {
                await _hubContext.Clients.All.SendAsync("DashboardUpdate", new { type = "OrderUpdated", id = req.OrderId });
                await _hubContext.Clients.All.SendAsync("DashboardUpdated", new { type = "ReturnExchangeRequest", id = req.Id });
            }
            catch { }
            return Ok(new { message = "تم تأكيد استلام الطلب، وتم تخطي تكرار حركات المخزون والقيود المحاسبية لأن الأصناف مسترجعة مسبقاً." });
        }

        // Calculate courier and shipping fee statuses before modifying the status
        bool isReturnedFromCourier = req.Order.Source != OrderSource.POS && req.Order.Status >= OrderStatus.OutForDelivery;
        bool isManufacturingDefect = req.Reason?.Contains("عيب تصنيع") == true || req.Reason?.Contains("صنف خطأ") == true || req.Reason?.Contains("Manufacturing") == true || req.Reason?.Contains("Wrong Item") == true;
        bool chargeReturnShipping = isReturnedFromCourier && !isManufacturingDefect;
        decimal returnShippingFee = chargeReturnShipping ? req.Order.DeliveryFee : 0;

        // 2. Check Order Return Status (Full vs Partial) & Log Status History Timeline
        var confirmNow = TimeHelper.GetEgyptTime();
        bool isFullReturn = req.Order.Items.All(i => i.ReturnedQuantity >= i.Quantity);
        var targetStatus = isFullReturn ? OrderStatus.Returned : OrderStatus.PartiallyReturned;

        bool parentAlreadyDeliverySettled = req.Order.IsSettledWithCourier;
        if (parentAlreadyDeliverySettled)
        {
            // إنشاء / تحديث فاتورة تسوية مرتجع منفصلة برقم (OrderNumber-RTN) فقط إذا كانت تسوية التوصيل قد أُغلقت مسبقاً
            // أما إذا كانت تسوية المرتجع قد أُغلقت أيضاً على الطلب الأصلي، فنُغلق سجل -RTN مباشرة حتى لا يظهر في الانتظار
            bool parentReturnAlreadySettled = req.Order.IsReturnSettledWithCourier;

            string rtnOrderNumber = $"{req.Order.OrderNumber}-RTN";
            var existingRtn = await _db.Orders.FirstOrDefaultAsync(o => o.OrderNumber == rtnOrderNumber);
            if (existingRtn == null)
            {
                var rtnOrder = new Order
                {
                    OrderNumber = rtnOrderNumber,
                    CustomerId = req.Order.CustomerId,
                    Source = req.Order.Source,
                    ShippingCompanyId = req.Order.ShippingCompanyId,
                    ShippingCarrierName = req.Order.ShippingCarrierName,
                    ShippingType = req.Order.ShippingType,
                    ShippingTrackingNumber = req.Order.ShippingTrackingNumber,
                    BostaTrackingNumber = req.Order.BostaTrackingNumber,
                    Status = targetStatus,
                    PaymentMethod = req.Order.PaymentMethod,
                    PaymentStatus = req.Order.PaymentStatus,
                    TotalAmount = 0,
                    DeliveryFee = returnShippingFee > 0 ? returnShippingFee : req.Order.DeliveryFee,
                    ActualDeliveryCost = req.Order.ActualDeliveryCost > 0 ? req.Order.ActualDeliveryCost : req.Order.DeliveryFee,
                    BranchId = req.Order.BranchId,
                    WarehouseId = req.Order.WarehouseId,
                    CreatedAt = confirmNow,
                    UpdatedAt = confirmNow,
                    IsSettledWithCourier = false,
                    AdminNotes = $"فاتورة تسوية مرتجع لشحنة #{req.Order.OrderNumber} (طلب استرجاع #{req.Id})"
                };
                if (parentReturnAlreadySettled)
                    CourierSettlementRepairHelper.SyncChildRtnFromSettledParent(rtnOrder, req.Order, confirmNow);
                _db.Orders.Add(rtnOrder);
            }
            else
            {
                existingRtn.Status = targetStatus;
                existingRtn.UpdatedAt = confirmNow;
                if (parentReturnAlreadySettled)
                {
                    CourierSettlementRepairHelper.SyncChildRtnFromSettledParent(existingRtn, req.Order, confirmNow);
                }
                else if (existingRtn.IsSettledWithCourier && req.Order.IsSettledWithCourier && !req.Order.IsReturnSettledWithCourier)
                {
                    req.Order.IsReturnSettledWithCourier = true;
                    req.Order.ReturnCourierSettlementDate ??= existingRtn.CourierSettlementDate;
                    req.Order.ReturnCourierSettlementReference ??= !string.IsNullOrEmpty(existingRtn.CourierSettlementReference)
                        ? $"RTN-CHILD:{existingRtn.CourierSettlementReference}"
                        : null;
                }
            }
        }

        // Always update parent order status & timestamp — EXCEPT for DeliveredExchange where original Delivered order stays Delivered
        if (isDeliveredExchange)
        {
            req.Order.UpdatedAt = confirmNow;
            req.Order.StatusHistory.Add(new OrderStatusHistory
            {
                OrderId = req.OrderId,
                Status = req.Order.Status,
                Note = $"[استبدال مكتمل]: تم استلام القطعة القديمة بالمخزن وإعادتها للمخزون (طلب استبدال #{req.Id} - أوردر بديل #{req.ExchangeOrderNumber})",
                ChangedByUserId = User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "system",
                ChangedByName = User.FindFirstValue(ClaimTypes.Name) ?? "System",
                CreatedAt = confirmNow
            });
        }
        else
        {
            req.Order.Status = targetStatus;
            req.Order.UpdatedAt = confirmNow;

            req.Order.StatusHistory.Add(new OrderStatusHistory
            {
                OrderId = req.OrderId,
                Status = targetStatus,
                Note = isFullReturn 
                    ? $"[مرتجع كامل]: تم تأكيد استلام الشحنة وإعادة الأصناف للمخزن (طلب #{req.Id})" 
                    : $"[مرتجع جزئي]: تم تأكيد استلام المرتجع بالمخزن (طلب #{req.Id})",
                ChangedByUserId = User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "system",
                ChangedByName = User.FindFirstValue(ClaimTypes.Name) ?? "System",
                CreatedAt = confirmNow
            });
        }

        // 3. Generate Warehouse Receipt from Courier & Manual Refund Payment Entry
        try
        {
            if (_accounting != null && req.Order != null)
            {
                var returnedOrderItemsForAccounting = new List<OrderItem>();
                foreach (var reqItem in req.Items)
                {
                    if (reqItem.OrderItem != null)
                    {
                        var orig = reqItem.OrderItem;
                        int qty = Math.Max(1, reqItem.Quantity);
                        returnedOrderItemsForAccounting.Add(new OrderItem
                        {
                            Id = orig.Id,
                            OrderId = orig.OrderId,
                            ProductId = orig.ProductId,
                            ProductVariantId = orig.ProductVariantId,
                            Quantity = qty,
                            UnitPrice = orig.UnitPrice,
                            OriginalUnitPrice = orig.OriginalUnitPrice,
                            DiscountAmount = orig.DiscountAmount,
                            TotalPrice = qty * orig.UnitPrice,
                            HasTax = orig.HasTax,
                            VatRateApplied = orig.VatRateApplied,
                            ItemVatAmount = orig.HasTax && orig.VatRateApplied.HasValue ? (qty * orig.UnitPrice * orig.VatRateApplied.Value / 100m) : 0m,
                            Product = orig.Product
                        });
                    }
                }

                if (isReturnedFromCourier)
                {
                    await _accounting.PostWarehouseReceiptFromCourierAsync(
                        req.Order,
                        req.Id,
                        isFullReturn ? null : returnedOrderItemsForAccounting
                    );
                }

                // 🛡️ ENSURE SALES RETURN ACCOUNTING: Post Sales Return entry if not already posted in ApproveReturn
                string expectedPartialRef = $"{req.Order.OrderNumber}-RTN-{req.Id}";
                var hasSalesReturn = isFullReturn
                    ? await _db.JournalEntries.AnyAsync(e =>
                        e.OrderId == req.OrderId &&
                        (e.Type == JournalEntryType.SalesReturn || (e.Reference != null && e.Reference.StartsWith(req.Order.OrderNumber + "-RTN"))) &&
                        e.Status != JournalEntryStatus.Reversed)
                    : await _db.JournalEntries.AnyAsync(e =>
                        e.OrderId == req.OrderId &&
                        e.Reference == expectedPartialRef &&
                        e.Status != JournalEntryStatus.Reversed);

                if (!hasSalesReturn)
                {
                    if (isFullReturn)
                    {
                        await _accounting.PostSalesReturnAsync(req.Order, null, req.RefundShipping, chargeReturnShipping, returnShippingFee, isReturnedFromCourier);
                    }
                    else if (returnedOrderItemsForAccounting.Any())
                    {
                        await _accounting.PostPartialSalesReturnAsync(
                            req.Order,
                            returnedOrderItemsForAccounting,
                            totalRefundValue,
                            null,
                            req.Order.Source != OrderSource.POS,
                            $"{req.Order.OrderNumber}-RTN-{req.Id}",
                            TimeHelper.GetEgyptTime(),
                            chargeReturnShipping,
                            returnShippingFee,
                            isReturnedFromCourier
                        );
                    }
                }

                // Generate Accounting Entry for Refund Payment to Customer (strictly via AccountingCoreService)
                decimal netRefundToPay = totalRefundValue;
                if (chargeReturnShipping) netRefundToPay -= returnShippingFee;
                if (dto.RefundShipping == true) netRefundToPay += req.Order.DeliveryFee;

                if (dto.RefundAccountId.HasValue && netRefundToPay > 0)
                {
                    await _accounting.PostReturnCashRefundAsync(
                        req.Order,
                        req.Id,
                        dto.RefundAccountId.Value,
                        netRefundToPay,
                        dto.RefundShipping == true
                    );
                }

                // ─────────────────────────────────────────────────────────────
                // 🛡️ منع ازدواجية مصروف الشحن:
                // مصاريف شركة الشحن تُثبت من شيت تسوية الشحن (SETTLE-EXP) فقط،
                // وإلغاء إيراد التوصيل لعدم الاستلام يتم عبر SETTLE-UNCOLLECTED أو refundShipping الصريح.
                // لذلك تم إيقاف PostCourierReturnShippingFeeAsync هنا لمنع تسجيل المصروف مرتين أو قلب رصيد العميل دائن في الاستبدال والمرتجع الجزئي.
                // ─────────────────────────────────────────────────────────────


            } // end if (_accounting != null)
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to post return accounting entry for request #{RequestId} on order #{OrderNumber}", req.Id, req.Order?.OrderNumber);
        }

        await _db.SaveChangesAsync();

        try
        {
            await _hubContext.Clients.All.SendAsync("DashboardUpdate", new { type = "OrderUpdated", id = req.OrderId });
            await _hubContext.Clients.All.SendAsync("DashboardUpdated", new { type = "ReturnExchangeRequest", id = req.Id });
        }
        catch { }

        return Ok(new
        {
            message = "تم تأكيد وصول المرتجع للمخزن وتحديث المخزون والقيد المحاسبي بنجاح.",
            refundAmount = totalRefundValue,
            orderStatus = req.Order?.Status.ToString()
        });
    }

    /// <summary>
    /// رفض طلب الاستبدال أو الاسترجاع
    /// </summary>
    [HttpPost("return-exchange-requests/{requestId}/reject")]
    public async Task<IActionResult> RejectRequest(int requestId, [FromBody] RejectReturnExchangeRequestDto dto)
    {
        var req = await _db.ReturnExchangeRequests
            .Include(r => r.Order)
            .FirstOrDefaultAsync(r => r.Id == requestId);
        if (req == null) return NotFound("الطلب غير موجود.");

        var oldReqStatus = req.Status;
        req.Status = ReturnExchangeStatus.Rejected;
        req.RejectionReason = dto?.Reason ?? "مرفوض من قبل الإدارة";

        // إذا كان الطلب قد تم قبوله سابقاً، نعكس تأثيره المحاسبي ونعيد حالة الأوردر لحالته السابقة قبل المرتجع (بدلاً من Pending)
        if (oldReqStatus == ReturnExchangeStatus.Approved && req.Order != null)
        {
            bool hasOtherApprovedReq = await _db.ReturnExchangeRequests
                .AnyAsync(r => r.Id != req.Id && r.OrderId == req.Order.Id && r.Status == ReturnExchangeStatus.Approved);

            if (req.Order.Status == OrderStatus.ReturnInShipping && !hasOtherApprovedReq)
            {
                var prevStatus = await _db.OrderStatusHistories
                    .AsNoTracking()
                    .Where(h => h.OrderId == req.Order.Id &&
                                h.Status != OrderStatus.ReturnInShipping &&
                                h.Status != OrderStatus.Returned &&
                                h.Status != OrderStatus.PartiallyReturned)
                    .OrderByDescending(h => h.CreatedAt)
                    .ThenByDescending(h => h.Id)
                    .Select(h => (OrderStatus?)h.Status)
                    .FirstOrDefaultAsync();

                var targetRestoreStatus = prevStatus ?? (req.Order.ActualDeliveryDate.HasValue ? OrderStatus.Delivered : OrderStatus.OutForDelivery);
                var now = TimeHelper.GetEgyptTime();
                req.Order.Status = targetRestoreStatus;
                req.Order.UpdatedAt = now;

                var actorId = User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "System";
                var actorName = User.FindFirstValue(ClaimTypes.Name) ?? actorId;
                _db.OrderStatusHistories.Add(new OrderStatusHistory
                {
                    OrderId = req.Order.Id,
                    Status = targetRestoreStatus,
                    Note = $"تم رفض طلب الاسترجاع/الاستبدال #{req.Id} وإعادة حالة الطلب لحالته السابقة",
                    ChangedByUserId = actorId,
                    ChangedByName = actorName,
                    CreatedAt = now
                });
            }

            // 🛡️ Only remove the SalesReturn journal entry belonging to THIS rejected request (never wipe unrelated prior partial returns!)
            string specificReqRef = $"{req.Order.OrderNumber}-RTN-{req.Id}";
            string fullReturnRef = $"{req.Order.OrderNumber}-RTN";
            bool hasOtherConfirmedReturns = await _db.ReturnExchangeRequests
                .AnyAsync(r => r.Id != req.Id && r.OrderId == req.Order.Id &&
                               (r.Status == ReturnExchangeStatus.Approved || r.Status == ReturnExchangeStatus.ReceivedAtWarehouse || r.Status == ReturnExchangeStatus.Completed));

            var returnEntries = await _db.JournalEntries
                .Include(e => e.Lines)
                .Where(e => e.Type == JournalEntryType.SalesReturn &&
                            e.OrderId == req.Order.Id &&
                            (e.Reference == specificReqRef || (!hasOtherConfirmedReturns && e.Reference == fullReturnRef)))
                .ToListAsync();

            if (returnEntries.Any())
            {
                _db.JournalLines.RemoveRange(returnEntries.SelectMany(e => e.Lines));
                _db.JournalEntries.RemoveRange(returnEntries);
            }
        }

        await _db.SaveChangesAsync();
        return Ok(new { message = "تم رفض الطلب." });
    }

    /// <summary>
    /// إعادة مزامنة وتوليد قيد المحاسبة وحركة المخزون لطلب مرتجع مؤكد سابقاً
    /// </summary>
    [HttpPost("reprocess-return-request/{requestId}")]
    [Authorize(Policy = "AdminOnly")]
    public async Task<IActionResult> ReprocessReturnRequest(int requestId)
    {
        var req = await _db.ReturnExchangeRequests
            .Include(r => r.Order)
                .ThenInclude(o => o.Items)
                    .ThenInclude(oi => oi.Product)
            .Include(r => r.Items)
                .ThenInclude(i => i.OrderItem)
                    .ThenInclude(oi => oi!.Product)
            .FirstOrDefaultAsync(r => r.Id == requestId);

        if (req == null) return NotFound("طلب المرتجع غير موجود.");

        decimal totalRefundValue = 0;
        foreach (var reqItem in req.Items)
        {
            var orderItem = reqItem.OrderItem;
            if (orderItem != null)
            {
                // 🛡️ Prevent duplicate movements during resync
                bool movementAlreadyLogged = await _db.InventoryMovements
                    .AsNoTracking()
                    .AnyAsync(m => m.Reference == req.Order.OrderNumber && m.Type == InventoryMovementType.ReturnIn && m.Note.Contains($"#{req.Id}"));

                if (movementAlreadyLogged)
                {
                    totalRefundValue += (orderItem.UnitPrice * reqItem.Quantity);
                    continue;
                }

                int remainingReturnable = Math.Max(0, orderItem.Quantity - orderItem.ReturnedQuantity);
                int qtyToRestock = Math.Min(reqItem.Quantity, remainingReturnable);
                if (qtyToRestock <= 0) continue;

                totalRefundValue += (orderItem.UnitPrice * qtyToRestock);

                if (_inventory != null && req.Order != null)
                {
                    await _inventory.LogMovementAsync(
                        InventoryMovementType.ReturnIn,
                        qtyToRestock,
                        orderItem.ProductId,
                        orderItem.ProductVariantId,
                        req.Order.OrderNumber,
                        $"إعادة مزامنة مرتجع بالمخزن - طلب #{req.Id}",
                        User.FindFirstValue(ClaimTypes.NameIdentifier),
                        0,
                        req.Order.Source,
                        false,
                        true,
                        true,
                        warehouseId: req.Order.WarehouseId
                    );
                }
            }
        }

        req.Status = ReturnExchangeStatus.Completed;

        bool isFullReturn = req.Order != null && req.Order.Items.All(i => i.ReturnedQuantity >= i.Quantity);
        if (req.Order != null)
        {
            // Calculate before status changes
            bool isReturnedFromCourier = req.Order.Source != OrderSource.POS && req.Order.Status >= OrderStatus.OutForDelivery && req.Order.Status != OrderStatus.Delivered;
            bool isManufacturingDefect = req.Reason?.Contains("عيب تصنيع") == true || req.Reason?.Contains("صنف خطأ") == true || req.Reason?.Contains("Manufacturing") == true || req.Reason?.Contains("Wrong Item") == true;
            bool chargeReturnShipping = isReturnedFromCourier && !isManufacturingDefect;
            decimal returnShippingFee = chargeReturnShipping ? req.Order.DeliveryFee : 0;

            req.Order.Status = isFullReturn ? OrderStatus.Returned : OrderStatus.PartiallyReturned;

            if (!isFullReturn && req.Order.PaymentMethod != PaymentMethod.Credit)
            {
                decimal returnedVal = req.Order.Items.Sum(i => i.UnitPrice * i.ReturnedQuantity);
                req.Order.PaidAmount = Math.Max(0, req.Order.TotalAmount - returnedVal);
                req.Order.PaymentStatus = PaymentStatus.Paid;
            }

            bool hasHistory = await _db.OrderStatusHistories.AnyAsync(h => h.OrderId == req.OrderId && (h.Status == OrderStatus.Returned || h.Status == OrderStatus.PartiallyReturned));
            if (!hasHistory)
            {
                req.Order.StatusHistory.Add(new OrderStatusHistory
                {
                    OrderId = req.OrderId,
                    Status = req.Order.Status,
                    Note = isFullReturn 
                        ? $"[مرتجع كامل]: تم تأكيد استلام الشحنة وإعادة الأصناف للمخزن (طلب استرجاع #{req.Id})" 
                        : $"[مرتجع جزئي]: تم تأكيد استلام المرتجع بالمخزن (طلب استرجاع #{req.Id})",
                    ChangedByUserId = User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "system",
                    ChangedByName = User.FindFirstValue(ClaimTypes.Name) ?? "System",
                    CreatedAt = TimeHelper.GetEgyptTime()
                });
            }

            try
            {
                if (_accounting != null)
                {
                    var returnedOrderItemsForAccounting = new List<OrderItem>();
                    foreach (var reqItem in req.Items)
                    {
                        if (reqItem.OrderItem != null)
                        {
                            var orig = reqItem.OrderItem;
                            int qty = Math.Max(1, reqItem.Quantity);
                            returnedOrderItemsForAccounting.Add(new OrderItem
                            {
                                Id = orig.Id,
                                OrderId = orig.OrderId,
                                ProductId = orig.ProductId,
                                ProductVariantId = orig.ProductVariantId,
                                ProductNameAr = orig.ProductNameAr,
                                ProductNameEn = orig.ProductNameEn,
                                Quantity = qty,
                                UnitPrice = orig.UnitPrice,
                                OriginalUnitPrice = orig.OriginalUnitPrice,
                                DiscountAmount = orig.DiscountAmount,
                                TotalPrice = qty * orig.UnitPrice,
                                HasTax = orig.HasTax,
                                VatRateApplied = orig.VatRateApplied,
                                ItemVatAmount = orig.HasTax && orig.VatRateApplied.HasValue ? (qty * orig.UnitPrice * orig.VatRateApplied.Value / 100m) : 0m,
                                Product = orig.Product
                            });
                        }
                    }

                    if (isFullReturn)
                    {
                        await _accounting.PostSalesReturnAsync(req.Order, null, req.RefundShipping, chargeReturnShipping, returnShippingFee, isReturnedFromCourier);
                    }
                    else if (returnedOrderItemsForAccounting.Any())
                    {
                        await _accounting.PostPartialSalesReturnAsync(
                            req.Order,
                            returnedOrderItemsForAccounting,
                            totalRefundValue,
                            null,
                            req.Order.Source != OrderSource.POS,
                            $"{req.Order.OrderNumber}-RTN-{req.Id}",
                            TimeHelper.GetEgyptTime(),
                            chargeReturnShipping,
                            returnShippingFee,
                            isReturnedFromCourier
                        );
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to reprocess return accounting entry for request #{RequestId}", req.Id);
            }
        }

        await _db.SaveChangesAsync();
        return Ok(new { message = $"تمت إعادة مزامنة القيد اليومي وحركة المخزون لطلب المرتجع #{requestId} بنجاح." });
    }

    private static ReturnExchangeRequestResponseDto MapToResponseDto(ReturnExchangeRequest r)
    {
        var itemSummaries = r.Items.Select(i =>
        {
            var pName = i.OrderItem != null ? i.OrderItem.ProductNameAr : "منتج";
            var colorStr = i.OrderItem != null && !string.IsNullOrEmpty(i.OrderItem.Color) ? $" (اللون الحالي: {i.OrderItem.Color})" : "";
            var sizeStr = i.OrderItem != null && !string.IsNullOrEmpty(i.OrderItem.Size) ? $" (المقاس الحالي: {i.OrderItem.Size})" : "";
            var noteStr = !string.IsNullOrWhiteSpace(i.ReplacementNote) ? $" ➔ [البديل المطلوب: {i.ReplacementNote}]" : "";
            return $"{pName}{colorStr}{sizeStr} × {i.Quantity}{noteStr}";
        });

        return new ReturnExchangeRequestResponseDto
        {
            Id = r.Id,
            OrderId = r.OrderId,
            OrderNumber = r.Order != null ? r.Order.OrderNumber : "",
            CustomerId = r.CustomerId ?? r.Order?.CustomerId ?? 0,
            CustomerName = r.Customer != null && !string.IsNullOrWhiteSpace(r.Customer.FullName) 
                ? r.Customer.FullName 
                : (r.Order?.Customer != null && !string.IsNullOrWhiteSpace(r.Order.Customer.FullName) 
                    ? r.Order.Customer.FullName 
                    : "عميل"),
            CustomerPhone = r.Customer != null && !string.IsNullOrWhiteSpace(r.Customer.Phone) 
                ? r.Customer.Phone 
                : (r.Order?.Customer != null && !string.IsNullOrWhiteSpace(r.Order.Customer.Phone) 
                    ? r.Order.Customer.Phone 
                    : ""),
            Type = r.Type.ToString(),
            Status = r.Status.ToString(),
            Reason = r.Reason,
            CustomerNotes = r.CustomerNotes,
            AdminNotes = r.AdminNotes,
            RejectionReason = r.RejectionReason,
            ItemSummary = string.Join(" | ", itemSummaries),
            CreatedAt = r.CreatedAt,
            ReceivedAtWarehouseAt = r.ReceivedAtWarehouseAt,
            OrderStatus = r.Order != null ? r.Order.Status.ToString() : null,
            OrderDeliveryFee = r.Order?.DeliveryFee ?? 0,
            ExchangeOrderId = r.ExchangeOrderId,
            ExchangeOrderNumber = r.ExchangeOrderNumber,
            ExchangeMode = r.ExchangeMode,
            PriceDifference = r.PriceDifference,
            ExchangeShippingFee = r.ExchangeShippingFee,
            Items = r.Items.Select(i => new ReturnExchangeRequestItemResponseDto
            {
                Id = i.Id,
                OrderItemId = i.OrderItemId,
                ProductName = i.OrderItem != null ? i.OrderItem.ProductNameAr : "",
                Size = i.OrderItem?.Size,
                Color = i.OrderItem?.Color,
                Quantity = i.Quantity,
                UnitPrice = i.OrderItem?.UnitPrice ?? 0,
                TotalPrice = (i.OrderItem?.UnitPrice ?? 0) * i.Quantity,
                ReplacementNote = i.ReplacementNote
            }).ToList()
        };
    }
}
