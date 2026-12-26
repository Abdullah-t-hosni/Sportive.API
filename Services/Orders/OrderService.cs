using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Sportive.API.Data;
using Sportive.API.DTOs;
using Sportive.API.Interfaces;
using Sportive.API.Models;
using Sportive.API.Utils;
using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Hangfire;

namespace Sportive.API.Services;

public class OrderService : IOrderService
{
    private static readonly ConcurrentDictionary<int, SemaphoreSlim> _orderStatusLocks = new();
    private readonly AppDbContext _db;
    private readonly INotificationService _notificationService;
    private readonly IEmailService _emailService;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IInventoryService _inventory;
    private readonly IConfiguration _config;
    private readonly ICustomerService _customerService;
    private readonly IAccountingService _accounting;
    private readonly ILogger<OrderService> _logger;
    private readonly SequenceService _seq;
    private readonly ITranslator _t;
    private readonly IBackgroundJobClient _backgroundJobs;
    private readonly IDashboardEventService _dashboardEvents;
    private readonly EncryptionHelper _encryptionHelper;
    private readonly ITaxIntegrationService _taxIntegrationService;
    private readonly Sportive.API.Services.Loyalty.ILoyaltyService _loyaltyService;

    public OrderService(
        AppDbContext db,
        INotificationService notificationService,
        IEmailService emailService,
        IServiceScopeFactory scopeFactory,
        IInventoryService inventory,
        IConfiguration config,
        ICustomerService customerService,
        IAccountingService accounting,
        ILogger<OrderService> logger,
        SequenceService seq,
        ITranslator t,
        IBackgroundJobClient backgroundJobs,
        IDashboardEventService dashboardEvents,
        EncryptionHelper encryptionHelper,
        ITaxIntegrationService taxIntegrationService,
        Sportive.API.Services.Loyalty.ILoyaltyService loyaltyService)
    {
        _db = db;
        _notificationService = notificationService;
        _emailService = emailService;
        _scopeFactory = scopeFactory;
        _inventory = inventory;
        _config = config;
        _customerService = customerService;
        _accounting = accounting;
        _logger = logger;
        _seq = seq;
        _t = t;
        _backgroundJobs = backgroundJobs;
        _dashboardEvents = dashboardEvents;
        _encryptionHelper = encryptionHelper;
        _taxIntegrationService = taxIntegrationService;
        _loyaltyService = loyaltyService;
    }

    public async Task<PaginatedResult<OrderSummaryDto>> GetOrdersAsync(
        int page, int pageSize, OrderStatus? status = null, string? search = null,
        int? customerId = null, DateTime? fromDate = null, DateTime? toDate = null, string? salesPersonId = null, OrderSource? source = null, PaymentMethod? paymentMethod = null,
        string? orderBy = null, bool descending = false, int? branchId = null, int? warehouseId = null, FulfillmentType? fulfillmentType = null)
    {
        pageSize = Math.Clamp(pageSize, 1, 10000);
        var query = _db.Orders
            .AsNoTracking();

        if (status.HasValue)
        {
            if (status.Value == OrderStatus.Returned)
                query = query.Where(o => o.Status == OrderStatus.Returned || o.Status == OrderStatus.PartiallyReturned);
            else
                query = query.Where(o => o.Status == status.Value);
        }
        if (fulfillmentType.HasValue) query = query.Where(o => o.FulfillmentType == fulfillmentType.Value);
        if (source.HasValue) query = query.Where(o => o.Source == source.Value);
        if (paymentMethod.HasValue) query = query.Where(o => o.PaymentMethod == paymentMethod.Value);
        if (customerId.HasValue) query = query.Where(o => o.CustomerId == customerId.Value);
        bool isReturnStatusFilter = status.HasValue && (status.Value == OrderStatus.Returned || status.Value == OrderStatus.PartiallyReturned || status.Value == OrderStatus.ReturnInShipping);
        // 🕒 BUSINESS DAY OFFSET: The day ends at 2 AM.
        if (fromDate.HasValue)
        {
            var startDate = fromDate.Value.Date.AddHours(TimeHelper.GetBusinessDayEndHour());
            if (isReturnStatusFilter)
            {
                query = query.Where(o => (o.StatusHistory.Where(h => h.Status == o.Status).Max(h => (DateTime?)h.CreatedAt) ?? o.UpdatedAt ?? o.CreatedAt) >= startDate);
            }
            else
            {
                query = query.Where(o => o.CreatedAt >= startDate);
            }
        }
        if (toDate.HasValue) 
        {
            var endOfBusinessDay = toDate.Value.Date.AddDays(1).AddHours(TimeHelper.GetBusinessDayEndHour()).AddTicks(-1);
            if (isReturnStatusFilter)
            {
                query = query.Where(o => (o.StatusHistory.Where(h => h.Status == o.Status).Max(h => (DateTime?)h.CreatedAt) ?? o.UpdatedAt ?? o.CreatedAt) <= endOfBusinessDay);
            }
            else
            {
                query = query.Where(o => o.CreatedAt <= endOfBusinessDay);
            }
        }
        if (!string.IsNullOrEmpty(salesPersonId)) query = query.Where(o => o.SalesPersonId == salesPersonId);
        if (branchId.HasValue) query = query.Where(o => o.BranchId == branchId.Value);
        if (warehouseId.HasValue) query = query.Where(o => o.WarehouseId == warehouseId.Value);

        if (!string.IsNullOrWhiteSpace(search))
        {
            var s = search.Trim().TrimStart('#').Trim();
            var isNumeric = int.TryParse(s, out var numericId);
            var phoneHash = _encryptionHelper.ComputeSearchHash(s);
            var matchingCustomerIds = await _customerService.SearchCustomerIdsAsync(s);

            if (matchingCustomerIds.Count > 0)
            {
                query = query.Where(o =>
                    o.OrderNumber.Contains(s) ||
                    (isNumeric && o.Id == numericId) ||
                    (o.Customer != null && o.Customer.FullName.Contains(s)) ||
                    (o.Customer != null && o.Customer.PhoneHash != null && o.Customer.PhoneHash == phoneHash) ||
                    matchingCustomerIds.Contains(o.CustomerId));
            }
            else
            {
                query = query.Where(o =>
                    o.OrderNumber.Contains(s) ||
                    (isNumeric && o.Id == numericId) ||
                    (o.Customer != null && o.Customer.FullName.Contains(s)) ||
                    (o.Customer != null && o.Customer.PhoneHash != null && o.Customer.PhoneHash == phoneHash));
            }
        }

        // 🚫 Hide courier settlement dummy return orders (-RTN) from normal orders listing
        // unless specifically requested by typing -RTN in the search box
        if (string.IsNullOrWhiteSpace(search) || !search.Trim().EndsWith("-RTN", StringComparison.OrdinalIgnoreCase))
        {
            query = query.Where(o => !o.OrderNumber.EndsWith("-RTN"));
        }

        var total = await query.CountAsync();

        if (!string.IsNullOrEmpty(orderBy) && orderBy.Equals("updatedAt", StringComparison.OrdinalIgnoreCase))
        {
            query = descending 
                ? query.OrderByDescending(o => o.StatusHistory.Where(h => h.Status == o.Status).Max(h => (DateTime?)h.CreatedAt) ?? o.UpdatedAt ?? o.CreatedAt)
                : query.OrderBy(o => o.StatusHistory.Where(h => h.Status == o.Status).Max(h => (DateTime?)h.CreatedAt) ?? o.UpdatedAt ?? o.CreatedAt);
        }
        else if (isReturnStatusFilter)
        {
            query = query.OrderByDescending(o => o.StatusHistory.Where(h => h.Status == o.Status).Max(h => (DateTime?)h.CreatedAt) ?? o.UpdatedAt ?? o.CreatedAt);
        }
        else
        {
            query = query.OrderByDescending(o => o.CreatedAt);
        }

        var items = (await ProjectOrderSummary(
            query.Skip((page - 1) * pageSize).Take(pageSize)
        ).ToListAsync())
        .Select(item => string.IsNullOrWhiteSpace(item.OrderNumber) ? item : item with { ShareHash = GenerateOrderHash(item.OrderNumber) })
        .ToList();

        return new PaginatedResult<OrderSummaryDto>(items, total, page, pageSize, (int)Math.Ceiling(total / (double)pageSize));
    }

    private static IQueryable<OrderSummaryDto> ProjectOrderSummary(IQueryable<Order> query)
    {
        return query.Select(o => new OrderSummaryDto(
            o.Id,
            o.OrderNumber,
            o.Customer.FullName,
            o.Customer.Phone ?? "",
            o.Status.ToString(),
            o.FulfillmentType.ToString(),
            o.TotalAmount,
            (o.Source == OrderSource.Website && o.PaymentMethod == PaymentMethod.Cash && o.PaymentStatus == PaymentStatus.Pending && o.Status != OrderStatus.Delivered && o.Status != OrderStatus.PartiallyReturned) ? 0 : o.PaidAmount,
            o.CreatedAt,
            o.Items.Count,
            o.Source.ToString(),
            o.PaymentMethod.ToString(),
            o.PaymentStatus.ToString(),
            o.CustomerId,
            o.AdminNotes,
            o.CouponCode,
            o.Payments.Select(p => new OrderDetailPaymentDto(p.Method.ToString(), p.Amount, null, null, p.CreatedAt)).ToList(),
            o.Items.Sum(i => (decimal?)i.ReturnedQuantity * i.UnitPrice) ?? 0,
            o.SalesPersonId,
            o.DiscountAmount,
            o.TemporalDiscount,
            o.UpdatedAt,
            o.TaxAuthorityQrCode,
            o.DeliveryAddress != null ? o.DeliveryAddress.City : (o.FulfillmentType == FulfillmentType.Pickup ? "استلام من الفرع" : null),
            o.JournalEntries.Where(j => j.Type == JournalEntryType.SalesInvoice && j.Status != JournalEntryStatus.Reversed).Select(j => (int?)j.Id).FirstOrDefault(),
            o.Items.Any(i => i.ReviewRequested), // HasReviewRequested column added via startup migration
            o.StatusHistory.Where(h => h.Status == o.Status).OrderByDescending(h => h.CreatedAt).Select(h => (DateTime?)h.CreatedAt).FirstOrDefault() ?? o.UpdatedAt ?? o.CreatedAt,
            o.StatusHistory.OrderByDescending(h => h.CreatedAt).Select(h => new OrderStatusHistoryDto(h.Status.ToString(), h.Note, h.CreatedAt, h.ChangedByName)).ToList(),
            o.LoyaltyDiscountAmount,
            o.LoyaltyPointsRedeemed,
            o.DeliveryFee,
            o.SubTotal,
            o.PrepaidDiscount,
            o.Customer != null ? o.Customer.SecondaryPhone : null,
            null,
            o.CourierCompensationAmount,
            o.CourierLossAmount,
            o.CourierCompensationInSettlement
        ));
    }

    public async Task<OrderDetailDto?> GetOrderByIdAsync(int id)
    {
        var o = await _db.Orders
            .AsNoTracking()
            .AsSplitQuery()
            .Include(o => o.Customer)
            .Include(o => o.DeliveryAddress)
            .Include(o => o.Items)
                .ThenInclude(i => i.Product!)
                    .ThenInclude(p => p.Images)
            .Include(o => o.Items)
                .ThenInclude(i => i.ProductVariant!)
            .Include(o => o.StatusHistory)
            .Include(o => o.Payments) // ✅ Added
            .Include(o => o.JournalEntries)
            .FirstOrDefaultAsync(o => o.Id == id);

        if (o == null) return null;

        var customerId = o.CustomerId;
        var customerDto = o.Customer != null 
            ? new CustomerBasicDto(o.Customer.Id, o.Customer.FullName, o.Customer.Email, o.Customer.Phone, o.Customer.FixedDiscount, SecondaryPhone: o.Customer.SecondaryPhone)
            : new CustomerBasicDto(customerId, _t.Get("Orders.UnknownCustomer"), "", "");

        var salesPersonName = "";
        if (!string.IsNullOrEmpty(o.SalesPersonId))
        {
            if (int.TryParse(o.SalesPersonId, out var empId))
            {
                var emp = await _db.Employees.AsNoTracking().FirstOrDefaultAsync(e => e.Id == empId);
                salesPersonName = emp?.Name ?? "";
            }
            
            if (string.IsNullOrEmpty(salesPersonName))
            {
                var sp = await _db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == o.SalesPersonId);
                salesPersonName = sp?.FullName ?? "";
            }

            if (string.IsNullOrEmpty(salesPersonName))
            {
                var emp = await _db.Employees.AsNoTracking().FirstOrDefaultAsync(e => e.AppUserId == o.SalesPersonId);
                salesPersonName = emp?.Name ?? "";
            }

            if (string.IsNullOrEmpty(salesPersonName))
            {
                salesPersonName = await _db.AuditLogs.AsNoTracking()
                    .Where(a => a.UserId == o.SalesPersonId && !string.IsNullOrEmpty(a.UserName))
                    .OrderByDescending(a => a.CreatedAt)
                    .Select(a => a.UserName)
                    .FirstOrDefaultAsync() ?? "";
            }
        }

        // 💡 SMART FINANCE: Calculate actual paid amount from Receipt Voucher Journal Entries (exclude Sales Invoices and Sales Returns)
        // Use a safe query that handles null accounts or missing lines
        var paidAmountQuery = _db.JournalLines
            .Where(l => l.OrderId == id && l.Credit > 0 && l.JournalEntry.Type != JournalEntryType.SalesReturn && l.JournalEntry.Type != JournalEntryType.SalesInvoice);
            
        var paidAmount = await paidAmountQuery
            .Where(l => l.Account.Code != null && l.Account.Code.StartsWith("1107"))
            .SumAsync(l => l.Credit);

        decimal effectivePaidAmount;
        if (o.Source == OrderSource.Website && o.PaymentMethod == PaymentMethod.Cash && o.PaymentStatus == PaymentStatus.Pending && o.Status != OrderStatus.Delivered && o.Status != OrderStatus.PartiallyReturned)
        {
            effectivePaidAmount = paidAmount;
        }
        else
        {
            effectivePaidAmount = Math.Max(o.PaidAmount, paidAmount);
        }

        var itemDtos = o.Items.Select(i => {
            string? itemSize = !string.IsNullOrWhiteSpace(i.Size) ? i.Size : i.ProductVariant?.Size;
            string? itemColor = !string.IsNullOrWhiteSpace(i.Color) 
                ? i.Color 
                : (!string.IsNullOrWhiteSpace(i.ProductVariant?.ColorAr) 
                    ? i.ProductVariant.ColorAr 
                    : (!string.IsNullOrWhiteSpace(i.ProductVariant?.Color) 
                        ? i.ProductVariant.Color 
                        : i.Product?.Images?.FirstOrDefault(img => !string.IsNullOrEmpty(img.ColorAr))?.ColorAr));

            string? itemSku = !string.IsNullOrWhiteSpace(i.SKU) ? i.SKU : (i.Product?.SKU ?? "");

            // 🎯 Match color image specifically for this variant/color if available
            string? matchedImageUrl = i.ProductVariant?.ImageUrl;
            if (string.IsNullOrWhiteSpace(matchedImageUrl) && !string.IsNullOrWhiteSpace(itemColor) && i.Product?.Images != null)
            {
                matchedImageUrl = i.Product.Images
                    .FirstOrDefault(img => !string.IsNullOrEmpty(img.ColorAr) && 
                        (img.ColorAr.Trim().Equals(itemColor.Trim(), StringComparison.OrdinalIgnoreCase) ||
                         itemColor.Trim().Contains(img.ColorAr.Trim()) ||
                         img.ColorAr.Trim().Contains(itemColor.Trim())))?.ImageUrl;
            }
            if (string.IsNullOrWhiteSpace(matchedImageUrl))
            {
                matchedImageUrl = i.Product?.Images?.FirstOrDefault(img => img.IsMain)?.ImageUrl 
                    ?? i.Product?.Images?.FirstOrDefault()?.ImageUrl ?? "";
            }

            return new OrderItemDto(
                i.Id, i.ProductId, i.ProductVariantId, i.ProductNameAr, i.ProductNameEn, itemSku,
                matchedImageUrl,
                i.Product?.Slug,
                itemSize, itemColor, i.Quantity, i.UnitPrice, i.TotalPrice,
                i.OriginalUnitPrice, i.DiscountAmount,
                i.HasTax, i.VatRateApplied, i.ItemVatAmount, i.ReturnedQuantity, i.ReviewRequested
            );
        }).ToList();

        // 💡 FETCH HISTORY WITH NAMES
        var historyDtos = new List<OrderStatusHistoryDto>();
        var allUsers = await _db.Users.AsNoTracking().Select(u => new { u.Id, u.FullName }).ToListAsync();
        var allEmps = await _db.Employees.AsNoTracking().Select(e => new { e.Id, e.Name, e.AppUserId }).ToListAsync();

        foreach (var h in o.StatusHistory.OrderByDescending(h => h.CreatedAt))
        {
            string? name = h.ChangedByName;
            if (string.IsNullOrEmpty(name) && !string.IsNullOrEmpty(h.ChangedByUserId))
            {
                if (h.ChangedByUserId.Equals("system", StringComparison.OrdinalIgnoreCase) || h.ChangedByUserId.Equals("system-fix", StringComparison.OrdinalIgnoreCase))
                {
                    name = "النظام";
                }
                else if (h.ChangedByUserId.Equals("BostaWebhook", StringComparison.OrdinalIgnoreCase))
                {
                    name = "شركة الشحن (بوسطة)";
                }
                else
                {
                    name = allUsers.FirstOrDefault(u => u.Id == h.ChangedByUserId)?.FullName;
                    if (string.IsNullOrEmpty(name) && int.TryParse(h.ChangedByUserId, out var eid))
                    {
                        name = allEmps.FirstOrDefault(e => e.Id == eid)?.Name;
                    }
                    if (string.IsNullOrEmpty(name))
                    {
                        name = allEmps.FirstOrDefault(e => e.AppUserId == h.ChangedByUserId)?.Name;
                    }
                    if (string.IsNullOrEmpty(name))
                    {
                        name = await _db.AuditLogs.AsNoTracking()
                            .Where(a => a.UserId == h.ChangedByUserId && !string.IsNullOrEmpty(a.UserName))
                            .OrderByDescending(a => a.CreatedAt)
                            .Select(a => a.UserName)
                            .FirstOrDefaultAsync();
                    }
                }
            }
            if (string.IsNullOrEmpty(name) && h.Note != null && (h.Note.Contains(_t.Get("Orders.StatusCreated")) || h.Note.Contains("Order Created")))
            {
                name = salesPersonName;
            }
            historyDtos.Add(new OrderStatusHistoryDto(h.Status.ToString(), h.Note, h.CreatedAt, name));
        }

        // ✅ Populate Payments from Order.Payments
        var payments = o.Payments.Select(p => new OrderDetailPaymentDto(
            p.Method.ToString(),
            p.Amount,
            p.Reference,
            p.Notes,
            p.CreatedAt
        )).ToList();

        // 💡 SMART FINANCE: Also include payments made via Receipt Vouchers for this order
        var vouchers = await _db.ReceiptVouchers
            .Where(v => v.OrderId == id && v.JournalEntryId != null)
            .Select(v => new OrderDetailPaymentDto(
                v.PaymentMethod.ToString(),
                v.Amount,
                v.VoucherNumber,
                v.Description,
                v.VoucherDate
            ))
            .ToListAsync();

        payments.AddRange(vouchers);

        return new OrderDetailDto(
            o.Id,
            o.OrderNumber,
            customerDto,
            o.Status.ToString(),
            o.FulfillmentType.ToString(),
            o.PaymentMethod.ToString(),
            o.PaymentStatus.ToString(),
            o.DeliveryAddress != null ? new AddressDto(
                o.DeliveryAddress.Id, o.DeliveryAddress.TitleAr, o.DeliveryAddress.TitleEn,
                o.DeliveryAddress.Street, o.DeliveryAddress.City, o.DeliveryAddress.District,
                o.DeliveryAddress.BuildingNo, o.DeliveryAddress.Floor, o.DeliveryAddress.ApartmentNo,
                o.DeliveryAddress.IsDefault) : null,
            o.PickupScheduledAt,
            o.SubTotal,
            o.DiscountAmount,
            o.TemporalDiscount,
            o.DeliveryFee,
            o.TotalAmount,
            o.CustomerNotes,
            o.AdminNotes,
            o.CreatedAt,
            itemDtos,
            historyDtos,
            payments, 
            salesPersonName,
            null, 
            0, 
            effectivePaidAmount, 
            o.Source.ToString(),
            o.AttachmentUrl, 
            o.AttachmentPublicId,
            o.CouponCode,
            GenerateOrderHash(o.OrderNumber),
            o.TaxAuthorityQrCode,
            o.JournalEntries.Where(j => j.Type == JournalEntryType.SalesInvoice && j.Status != JournalEntryStatus.Reversed).Select(j => (int?)j.Id).FirstOrDefault(),
            o.BostaDeliveryId,
            o.BostaTrackingNumber,
            o.BostaShipmentStatus,
            o.BostaAwbUrl,
            o.ShippingCarrierName,
            o.ShippingTrackingNumber,
            o.ShippingType,
            null,
            false,
            o.LoyaltyPointsRedeemed,
            o.LoyaltyDiscountAmount,
            o.LoyaltyPointsEarned,
            o.Customer?.LoyaltyPointsBalance ?? 0,
            o.PrepaidDiscount,
            o.Customer?.SecondaryPhone,
            o.ParentOrderId,
            o.ParentOrderNumber,
            o.IsExchangeOrder,
            o.ExchangeReturnDescription,
            o.CourierCompensationAmount,
            o.CourierLossAmount,
            o.CourierCompensationInSettlement
        );
    }

    private static string GenerateOrderHash(string orderNumber)
    {
        using var hmac = new System.Security.Cryptography.HMACSHA256(System.Text.Encoding.UTF8.GetBytes("SportiveSecretInvoiceSaltKey2026"));
        var hashBytes = hmac.ComputeHash(System.Text.Encoding.UTF8.GetBytes($"invoice-{orderNumber}"));
        return Convert.ToHexString(hashBytes).ToLower().Substring(0, 10);
    }

    public async Task<PaginatedResult<OrderSummaryDto>> GetCustomerOrdersAsync(int customerId, int page, int pageSize)
    {
        return await GetOrdersAsync(page, pageSize, customerId: customerId, paymentMethod: null);
    }

    public async Task<OrderDetailDto> CreateOrderAsync(int? customerId, CreateOrderDto dto)
    {
        using var activity = Sportive.API.Utils.Telemetry.ActivitySource.StartActivity("Create Order");
        if (activity != null)
        {
            activity.SetTag("order.source", dto.Source.ToString());
            activity.SetTag("customer.id", customerId?.ToString() ?? "Guest");
        }

        if (customerId.HasValue && (customerId.Value <= 0 || !await _db.Customers.AnyAsync(c => c.Id == customerId.Value)))
        {
            customerId = null;
        }

        var store = await _db.StoreInfo.FirstOrDefaultAsync(s => s.StoreConfigId == 1);

        Order? order = null;

        var strategy = _db.Database.CreateExecutionStrategy();
        var result = await strategy.ExecuteAsync(async () =>
        {
            await using var tx = await _db.Database.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted);
            try
            {
                var now = TimeHelper.GetEgyptTime();
                // 1. Handle Customer
                if (!customerId.HasValue)
                {
                    var phone = string.IsNullOrEmpty(dto.CustomerPhone) ? "0000000000" : dto.CustomerPhone;
                    
                    // 🛡️ RACE CONDITION PROTECTION:
                    // If multiple requests for the same new phone number come in simultaneously, 
                    // Serializable transaction helps, but we also catch DbUpdateException for safety.
                    try
                    {
                        var generatedEmail = $"{phone}@sportive.com";
                        var phoneHash = _encryptionHelper.ComputeSearchHash(phone);
                        var emailHash = _encryptionHelper.ComputeSearchHash(generatedEmail);
                        var existing = await _db.Customers.FirstOrDefaultAsync(c => c.PhoneHash == phoneHash || c.EmailHash == emailHash);

                        if (existing != null)
                        {
                            customerId = existing.Id;
                            // 🛡️ AUTO-HEAL: If existing customer had a single character or invalid name, and a valid full name is supplied in the order, update it!
                            if (!string.IsNullOrWhiteSpace(dto.CustomerName))
                            {
                                var check = Sportive.API.Utils.NameValidator.ValidateCustomerName(dto.CustomerName);
                                if (check.IsValid && (string.IsNullOrWhiteSpace(existing.FullName) || existing.FullName.Trim().Length < 4 || !existing.FullName.Trim().Contains(' ')))
                                {
                                    existing.FullName = dto.CustomerName.Trim();
                                    existing.UpdatedAt = now;
                                }
                            }
                            // Ensure account exists
                            await _customerService.EnsureCustomerAccountAsync(customerId.Value);
                        }
                        else
                        {
                            // Create new guest or walk-in customer
                            var newCust = new Customer
                            {
                                FullName = dto.CustomerName ?? (phone == "0000000000" ? "Walk-in Customer" : "Online Guest"),
                                Phone = phone,
                                Email = generatedEmail,
                                CreatedAt = now,
                                IsActive = true
                            };
                            _db.Customers.Add(newCust);
                            await _db.SaveChangesAsync(); // Try to save here to catch conflict early
                            customerId = newCust.Id;
                            await _customerService.EnsureCustomerAccountAsync(customerId.Value);
                        }
                    }
                    catch (DbUpdateException)
                    {
                        // 🛡️ Fallback: If SaveChanges failed, someone else might have just created this customer.
                        // Refresh the context and try to find them.
                        _db.ChangeTracker.Clear();
                        var fallbackEmail = $"{phone}@sportive.com";
                        var phoneHash = _encryptionHelper.ComputeSearchHash(phone);
                        var fallbackEmailHash = _encryptionHelper.ComputeSearchHash(fallbackEmail);
                        var resolved = await _db.Customers.FirstOrDefaultAsync(c => c.PhoneHash == phoneHash || c.EmailHash == fallbackEmailHash);
                        if (resolved != null) customerId = resolved.Id;
                        else throw; // If still not found, rethrow the original exception
                    }
                }

                if (!customerId.HasValue) throw new ArgumentException(_t.Get("Auth.IdentifierRequired"));

                // 🛡️ BLOCK DISABLED/INACTIVE CUSTOMERS FROM ORDERING
                var targetCustomer = await _db.Customers.FindAsync(customerId.Value);
                if (targetCustomer != null && !targetCustomer.IsActive)
                {
                    var disabledMsg = _t.Get("Orders.CustomerAccountDisabled");
                    if (string.IsNullOrWhiteSpace(disabledMsg) || disabledMsg == "Orders.CustomerAccountDisabled")
                    {
                        disabledMsg = "حساب العميل معطل ومحظور من إتمام الطلبات. يرجى مراجعة إدارة المتجر.";
                    }
                    throw new InvalidOperationException(disabledMsg);
                }

                // If guest address is provided (or top-level address fields sent), save it to the customer account and get Address ID
                int? finalDeliveryAddressId = dto.DeliveryAddressId;
                var effectiveGuestAddress = dto.GuestAddress;
                if (effectiveGuestAddress == null && (!string.IsNullOrEmpty(dto.Address) || !string.IsNullOrEmpty(dto.ShippingAddress)))
                {
                    effectiveGuestAddress = new CreateAddressDto(
                        "عنوان التوصيل",
                        "Delivery Address",
                        dto.Address ?? dto.ShippingAddress ?? "عنوان عميل",
                        dto.Governorate ?? dto.City ?? "القاهرة",
                        dto.City,
                        null, null, null, null, null, null
                    );
                }

                if (effectiveGuestAddress != null && customerId.HasValue)
                {
                    var addedAddr = await _customerService.AddAddressAsync(customerId.Value, effectiveGuestAddress);
                    finalDeliveryAddressId = addedAddr.Id;
                }

                if (dto.Source == OrderSource.POS && string.IsNullOrEmpty(dto.SalesPersonId))
                {
                    throw new ArgumentException(_t.Get("Orders.SellerRequired"));
                }

                // 🔎 CREDIT POLICY: No credit for anonymous customers
                bool isCreditOrder = dto.PaymentMethod == PaymentMethod.Credit || (dto.Payments != null && dto.Payments.Any(p => p.Method == PaymentMethod.Credit));
                if (isCreditOrder)
                {
                    if (targetCustomer == null || 
                        targetCustomer.FullName == "Walk-in Customer" || 
                        targetCustomer.Phone == "0000000000" || 
                        string.IsNullOrEmpty(targetCustomer.Phone))
                    {
                        throw new ArgumentException(_t.Get("Orders.CreditPolicyViolation"));
                    }
                }

                 var actualSource = ((int)dto.Source == 0) ? OrderSource.Website : dto.Source;

                // 🛡️ ANTI-DUPLICATE / IDEMPOTENCY GUARD:
                // Prevent duplicate website orders from the same customer within 120 seconds.
                // If a pending website order with the same items or total exists, return it instead of creating a new one.
                if (actualSource == OrderSource.Website && customerId.HasValue)
                {
                    var duplicateWindow = now.AddSeconds(-120);
                    var recentWebsiteOrder = await _db.Orders
                        .Include(o => o.Items)
                        .Where(o => o.CustomerId == customerId.Value &&
                                    o.Source == OrderSource.Website &&
                                    o.Status == OrderStatus.Pending &&
                                    o.CreatedAt >= duplicateWindow)
                        .OrderByDescending(o => o.CreatedAt)
                        .FirstOrDefaultAsync();

                    if (recentWebsiteOrder != null)
                    {
                        bool isDuplicate = false;
                        if (dto.Items != null && dto.Items.Any() && recentWebsiteOrder.Items.Any())
                        {
                            var newItemsSummary = dto.Items
                                .GroupBy(i => new { i.ProductId, VariantId = i.ProductVariantId ?? 0 })
                                .Select(g => $"{g.Key.ProductId}:{g.Key.VariantId}:{g.Sum(x => x.Quantity)}")
                                .OrderBy(s => s)
                                .ToList();

                            var existingItemsSummary = recentWebsiteOrder.Items
                                .GroupBy(i => new { i.ProductId, VariantId = i.ProductVariantId ?? 0 })
                                .Select(g => $"{g.Key.ProductId}:{g.Key.VariantId}:{g.Sum(x => x.Quantity)}")
                                .OrderBy(s => s)
                                .ToList();

                            isDuplicate = newItemsSummary.SequenceEqual(existingItemsSummary);
                        }
                        else if (dto.SubTotal.HasValue && Math.Abs(recentWebsiteOrder.SubTotal - dto.SubTotal.Value) < 1)
                        {
                            isDuplicate = true;
                        }

                        if (isDuplicate)
                        {
                            bool needsSave = false;
                            if (finalDeliveryAddressId.HasValue && recentWebsiteOrder.DeliveryAddressId != finalDeliveryAddressId.Value)
                            {
                                recentWebsiteOrder.DeliveryAddressId = finalDeliveryAddressId.Value;
                                needsSave = true;
                            }
                            if (!string.IsNullOrWhiteSpace(dto.CustomerNotes) && recentWebsiteOrder.CustomerNotes != dto.CustomerNotes)
                            {
                                recentWebsiteOrder.CustomerNotes = dto.CustomerNotes;
                                needsSave = true;
                            }
                            if (needsSave)
                            {
                                await _db.SaveChangesAsync();
                            }

                            await tx.CommitAsync();
                            _logger.LogWarning("Idempotency guard: Duplicate website order detected for CustomerId {CustomerId} within 120s. Returning existing Order #{OrderNumber}", customerId.Value, recentWebsiteOrder.OrderNumber);
                            var existingDto = await GetOrderByIdAsync(recentWebsiteOrder.Id);
                            return existingDto! with { IsDuplicate = true };
                        }
                    }
                }

                int? branchIdToUse = dto.BranchId;
                int? warehouseIdToUse = dto.WarehouseId;

                if (!branchIdToUse.HasValue)
                {
                    if (actualSource == OrderSource.Website && store?.WebsiteBranchId.HasValue == true)
                    {
                        branchIdToUse = store.WebsiteBranchId.Value;
                    }

                    if (!branchIdToUse.HasValue)
                    {
                        var defaultBranch = await _db.Branches.FirstOrDefaultAsync(b => b.Name == "الفرع الرئيسي" || b.IsActive);
                        if (defaultBranch != null) branchIdToUse = defaultBranch.Id;
                    }
                }

                if (!warehouseIdToUse.HasValue)
                {
                    if (actualSource == OrderSource.Website && store?.WebsiteWarehouseId.HasValue == true)
                    {
                        warehouseIdToUse = store.WebsiteWarehouseId.Value;
                    }
                    else
                    {
                        var defaultWarehouse = await _db.Warehouses.FirstOrDefaultAsync(w => w.Name == "المخزن الرئيسي" || w.IsActive);
                        if (defaultWarehouse != null) warehouseIdToUse = defaultWarehouse.Id;
                    }
                }

                order = new Order
                {
                    CustomerId = customerId.Value,
                    OrderNumber = await GenerateOrderNumberAsync(actualSource),
                    Status = actualSource == OrderSource.POS ? OrderStatus.Delivered : OrderStatus.Pending,
                    FulfillmentType = ((int)dto.FulfillmentType == 0) ? FulfillmentType.Delivery : dto.FulfillmentType,
                    PaymentMethod = dto.PaymentMethod,
                    PaymentStatus = (actualSource == OrderSource.POS && (dto.PaymentMethod != PaymentMethod.Credit && dto.PaymentMethod != (PaymentMethod)7)) ? PaymentStatus.Paid : PaymentStatus.Pending,
                    DeliveryAddressId = (finalDeliveryAddressId.HasValue && finalDeliveryAddressId.Value > 0) 
                                         ? (await _db.Addresses.AnyAsync(a => a.Id == finalDeliveryAddressId.Value && a.CustomerId == customerId.Value) ? finalDeliveryAddressId : null) 
                                         : null,
                    PickupScheduledAt = dto.PickupScheduledAt,
                    CustomerNotes = dto.CustomerNotes,
                    CouponCode = dto.CouponCode,
                    SalesPersonId = dto.SalesPersonId,
                    Source = actualSource,
                    AdminNotes = dto.Note,
                    DiscountAmount = 0,
                    TemporalDiscount = 0,
                    LoyaltyPointsRedeemed = dto.LoyaltyPointsToRedeem ?? 0,
                    LoyaltyDiscountAmount = dto.LoyaltyDiscountAmount ?? 0,
                    AttachmentUrl = dto.AttachmentUrl,
                    AttachmentPublicId = dto.AttachmentPublicId,
                    BranchId = branchIdToUse,
                    WarehouseId = warehouseIdToUse,
                    CreatedAt = now
                };

                var activeDiscounts = await _db.ProductDiscounts
                    .AsNoTracking()
                    .Where(d => d.IsActive && d.ValidFrom <= now && d.ValidTo >= now)
                    .Where(d => d.ApplyTo == DiscountApplyTo.All || 
                               (actualSource == OrderSource.POS && d.ApplyTo == DiscountApplyTo.POS) ||
                               (actualSource == OrderSource.Website && d.ApplyTo == DiscountApplyTo.Store))
                    .ToListAsync();

                var specialOffers = await _db.SpecialOffers
                    .Where(o => o.IsActive && o.ValidFrom <= now && o.ValidTo >= now)
                    .Where(o => o.ApplyTo == DiscountApplyTo.All || 
                               (actualSource == OrderSource.POS && o.ApplyTo == DiscountApplyTo.POS) ||
                               (actualSource == OrderSource.Website && o.ApplyTo == DiscountApplyTo.Store))
                    .ToListAsync();

                // ⚡ Preload category tree to avoid N+1 inside discount loops
                var allCategories = await _db.Categories.AsNoTracking().ToDictionaryAsync(c => c.Id, c => c.ParentId);

                // 3. Handle Items
                var websiteQuotaToDeduct = new Dictionary<int, int>();
                if (dto.Items != null && dto.Items.Any())
                {
                    // ⚡ Preload all products for this order to avoid N+1 query
                    var productIds = dto.Items.Select(i => i.ProductId).Distinct().ToList();
                    var productsDict = await _db.Products.Include(p => p.Variants).Where(p => productIds.Contains(p.Id)).ToDictionaryAsync(p => p.Id);

                    // 🎁 DETECT BUNDLE OFFERS IN ORDER
                    var bundlePctDiscounts = new Dictionary<int, decimal>();

                    foreach (var p in productsDict.Values)
                    {
                        if (!string.IsNullOrWhiteSpace(p.BundleProductIds) && p.BundleDiscountType > 0 && p.BundleDiscountValue > 0)
                        {
                            var bConfigs = ProductService.ParseBundleConfigs(p.BundleProductIds, p.LinkedProductId);
                            if (bConfigs.Any() && bConfigs.All(cfg => dto.Items.Where(x => x.ProductId == cfg.ProductId).Sum(x => x.Quantity) >= cfg.Quantity))
                            {
                                var allGroup = bConfigs.Select(c => c.ProductId).Append(p.Id).Distinct().ToList();

                                if (p.BundleDiscountType == 1) // Percentage
                                {
                                    foreach (var gid in allGroup)
                                    {
                                        if (!bundlePctDiscounts.ContainsKey(gid))
                                            bundlePctDiscounts[gid] = p.BundleDiscountValue;
                                    }
                                }
                                else if (p.BundleDiscountType == 2) // Fixed amount: distribute proportionately to bundle items
                                {
                                    decimal bundleCombinedTotal = 0;
                                    foreach (var gid in allGroup)
                                    {
                                        if (productsDict.TryGetValue(gid, out var gp))
                                        {
                                            decimal gpPrice = (gp.OnlineDiscountPrice.HasValue && gp.OnlineDiscountPrice > 0)
                                                ? gp.OnlineDiscountPrice.Value
                                                : (gp.OnlinePrice.HasValue && gp.OnlinePrice > 0 ? gp.OnlinePrice.Value : gp.Price);
                                            var cfg = bConfigs.FirstOrDefault(c => c.ProductId == gid);
                                            int qty = cfg != null ? cfg.Quantity : 1;
                                            bundleCombinedTotal += (gpPrice * qty);
                                        }
                                    }

                                    if (bundleCombinedTotal > 0)
                                    {
                                        decimal effectivePct = Math.Min(100m, (p.BundleDiscountValue / bundleCombinedTotal) * 100m);
                                        foreach (var gid in allGroup)
                                        {
                                            if (!bundlePctDiscounts.ContainsKey(gid))
                                                bundlePctDiscounts[gid] = effectivePct;
                                        }
                                    }
                                }
                            }
                        }
                    }

                    bool isCostSale = dto.Note != null && dto.Note.Contains("[CostSale]");

                    foreach (var item in dto.Items)
                    {
                        if (!productsDict.TryGetValue(item.ProductId, out var product)) continue;

                        var variant = item.ProductVariantId.HasValue 
                            ? product.Variants.FirstOrDefault(v => v.Id == item.ProductVariantId)
                            : null;

                        if (product.Variants.Any(v => v.IsActive) && variant == null)
                        {
                            throw new ArgumentException($"يجب تحديد المقاس واللون للمنتج '{product.NameAr}' لإتمام الطلب.");
                        }

                        if (actualSource == OrderSource.Website && variant != null && !variant.IsActive)
                        {
                            throw new ArgumentException($"المقاس واللون المحدد للمنتج '{product.NameAr}' غير متاح حالياً بالمتجر.");
                        }

                        bool isWebsite = actualSource == OrderSource.Website;
                        decimal basePrice = (isWebsite && product.OnlinePrice.HasValue && product.OnlinePrice > 0)
                            ? product.OnlinePrice.Value
                            : product.Price;

                        decimal variantAdjustment = (isWebsite && variant?.OnlinePriceAdjustment.HasValue == true)
                            ? variant.OnlinePriceAdjustment.Value
                            : (variant?.PriceAdjustment ?? 0);

                        decimal originalUnitPrice = basePrice + variantAdjustment;

                        // ✅ FIX: If the product is tax-exclusive, scale up the original price
                        // so it matches the POS frontend which calculates totals inclusively.
                        if (product.HasTax && !product.IsTaxInclusive)
                        {
                            var appliedRate = product.VatRate ?? store?.VatRatePercent ?? 0;
                            originalUnitPrice = originalUnitPrice * (1 + (appliedRate / 100m));
                        }

                        decimal unitPrice;
                        if (actualSource == OrderSource.POS)
                        {
                            unitPrice = item.UnitPrice;
                        }
                        else
                        {
                            // 🔍 RECURSIVE DISCOUNT LOOKUP: Product -> Category Tree -> Brand
                            var disc = activeDiscounts.FirstOrDefault(d => d.ProductId == product.Id);
                            int? effectiveCatId = item.CategoryId ?? product.CategoryId;
                            if (disc == null)
                            {
                                int? currentCatId = effectiveCatId;
                                while (currentCatId.HasValue && disc == null)
                                {
                                    int lookupId = currentCatId.Value;
                                    disc = activeDiscounts.FirstOrDefault(d => d.CategoryId == lookupId);
                                    if (disc == null)
                                    {
                                        currentCatId = allCategories.GetValueOrDefault(lookupId);
                                    }
                                }
                            }
                            if (disc == null && product.BrandId.HasValue) disc = activeDiscounts.FirstOrDefault(d => d.BrandId.HasValue && d.BrandId.Value == product.BrandId.Value);
                            
                            // Strict Offers Page Resolution: Product -> Category Tree -> Brand
                            // Products ONLY receive discounts if they, their category, or their brand are explicitly targeted in the Offers Page.

                            if (disc != null && IsCategoryExcluded(disc.ExcludedCategoryIds, effectiveCatId, allCategories))
                            {
                                disc = null;
                            }

                            // 1. Determine the individual selling price of the piece (preserving piece discounts)
                            decimal pieceSellingPrice;
                            if (disc != null && item.Quantity >= disc.MinQty)
                            {
                                pieceSellingPrice = disc.DiscountType == DiscountType.Percentage 
                                    ? Math.Round(originalUnitPrice - (originalUnitPrice * disc.DiscountValue / 100), 2)
                                    : Math.Round(originalUnitPrice - disc.DiscountValue, 2);
                            }
                            else if (isWebsite && product.OnlineDiscountPrice.HasValue && product.OnlineDiscountPrice > 0)
                            {
                                pieceSellingPrice = product.OnlineDiscountPrice.Value + variantAdjustment;
                            }
                            else if (product.DiscountPrice > 0)
                            {
                                pieceSellingPrice = product.DiscountPrice.Value + variantAdjustment;
                            }
                            else
                            {
                                pieceSellingPrice = originalUnitPrice;
                            }

                            // 2. 🎁 Apply Bundle Extra Discount ON TOP OF pieceSellingPrice (Preserves item discounts!)
                            unitPrice = pieceSellingPrice;
                            if (bundlePctDiscounts.TryGetValue(product.Id, out var bPct) && bPct > 0)
                            {
                                unitPrice = Math.Round(pieceSellingPrice - (pieceSellingPrice * bPct / 100m), 2);
                            }
                        }
                        
                        var orderItem = new OrderItem
                        {
                            ProductId = item.ProductId,
                            Product = product,
                            ProductVariantId = item.ProductVariantId,
                            ProductNameAr = product.NameAr,
                            ProductNameEn = product.NameEn,
                            SKU = product.SKU,
                            Size = !string.IsNullOrWhiteSpace(item.Size) ? item.Size : variant?.Size,
                            Color = !string.IsNullOrWhiteSpace(item.Color) ? item.Color : (!string.IsNullOrWhiteSpace(variant?.ColorAr) ? variant.ColorAr : variant?.Color),
                            Quantity = item.Quantity,
                            UnitPrice = unitPrice,
                            OriginalUnitPrice = isCostSale ? unitPrice : originalUnitPrice,
                            DiscountAmount = isCostSale ? 0 : (originalUnitPrice - unitPrice) * item.Quantity,
                            TotalPrice = (actualSource == OrderSource.POS) ? item.TotalPrice : (unitPrice * item.Quantity),
                            HasTax = item.HasTax ?? product.HasTax,
                            VatRateApplied = item.VatRate ?? product.VatRate ?? (store?.VatRatePercent ?? 0),
                            CreatedAt = TimeHelper.GetEgyptTime()
                        };

                        if (orderItem.HasTax)
                        {
                            var rate = (orderItem.VatRateApplied ?? 0) / 100m;
                            decimal net = Math.Round(orderItem.TotalPrice / (1 + rate), 2);
                            orderItem.ItemVatAmount = orderItem.TotalPrice - net;
                            order.TotalVatAmount += orderItem.ItemVatAmount;
                        }

                        var totalRequested = dto.Items
                            .Where(x => x.ProductId == item.ProductId && x.ProductVariantId == item.ProductVariantId)
                            .Sum(x => x.Quantity);

                        var rawStock = variant?.StockQuantity ?? (product.TotalStock);
                        var availableStock = GetEffectiveOnlineStock(rawStock, variant, actualSource);
                        if (store != null && !store.AllowBackorders && totalRequested > availableStock)
                        {
                            throw new ArgumentException(
                                actualSource == OrderSource.POS
                                ? _t.Get("Orders.StockUnavailable", totalRequested, product.NameAr, availableStock)
                                : _t.Get("Orders.StockUnavailable", totalRequested, product.NameAr, availableStock));
                        }

                        if (actualSource == OrderSource.Website && variant?.MaxOnlineStock != null)
                        {
                            websiteQuotaToDeduct[variant.Id] = websiteQuotaToDeduct.GetValueOrDefault(variant.Id) + item.Quantity;
                        }

                        order.Items.Add(orderItem);
                        order.SubTotal += (orderItem.OriginalUnitPrice * orderItem.Quantity);
                        order.TemporalDiscount += orderItem.DiscountAmount;

                        await _inventory.LogMovementAsync(
                            InventoryMovementType.Sale,
                            -item.Quantity,
                            item.ProductId,
                            item.ProductVariantId,
                            order.OrderNumber,
                            _t.Get("Orders.StatusCreated"),
                            order.SalesPersonId,
                            0, // unitCost fallback
                            order.Source,
                            autoSave: false,
                            warehouseId: warehouseIdToUse
                        );
                    }
                }
                else
                {
                    var cartItems = await _db.CartItems.Include(c => c.Product).ThenInclude(p => p!.Variants)
                        .Include(c => c.ProductVariant)
                        .Where(c => c.CustomerId == customerId.Value).ToListAsync();
                    
                    if (!cartItems.Any()) throw new ArgumentException(_t.Get("Orders.CartEmpty"));

                    // 🎁 DETECT BUNDLE OFFERS IN CART
                    var cartProductIds = cartItems.Where(c => c.Product != null && c.ProductId.HasValue).Select(c => c.ProductId!.Value).Distinct().ToHashSet();
                    var cartBundlePctDiscounts = new Dictionary<int, decimal>();

                    foreach (var ci in cartItems)
                    {
                        if (ci.Product != null && !string.IsNullOrWhiteSpace(ci.Product.BundleProductIds) && ci.Product.BundleDiscountType > 0 && ci.Product.BundleDiscountValue > 0)
                        {
                            var bConfigs = ProductService.ParseBundleConfigs(ci.Product.BundleProductIds, ci.Product.LinkedProductId);
                            if (bConfigs.Any() && bConfigs.All(cfg => cartItems.Where(x => x.ProductId == cfg.ProductId).Sum(x => x.Quantity) >= cfg.Quantity))
                            {
                                var allGroup = bConfigs.Select(c => c.ProductId).Append(ci.Product.Id).Distinct().ToList();

                                if (ci.Product.BundleDiscountType == 1) // Percentage
                                {
                                    foreach (var gid in allGroup)
                                    {
                                        if (!cartBundlePctDiscounts.ContainsKey(gid))
                                            cartBundlePctDiscounts[gid] = ci.Product.BundleDiscountValue;
                                    }
                                }
                                else if (ci.Product.BundleDiscountType == 2) // Fixed amount: distribute proportionately to bundle items
                                {
                                    decimal bundleCombinedTotal = 0;
                                    foreach (var gid in allGroup)
                                    {
                                        var gp = cartItems.FirstOrDefault(x => x.ProductId == gid)?.Product;
                                        if (gp != null)
                                        {
                                            decimal gpPrice = (gp.OnlineDiscountPrice.HasValue && gp.OnlineDiscountPrice > 0)
                                                ? gp.OnlineDiscountPrice.Value
                                                : (gp.OnlinePrice.HasValue && gp.OnlinePrice > 0 ? gp.OnlinePrice.Value : gp.Price);
                                            var cfg = bConfigs.FirstOrDefault(c => c.ProductId == gid);
                                            int qty = cfg != null ? cfg.Quantity : 1;
                                            bundleCombinedTotal += (gpPrice * qty);
                                        }
                                    }

                                    if (bundleCombinedTotal > 0)
                                    {
                                        decimal effectivePct = Math.Min(100m, (ci.Product.BundleDiscountValue / bundleCombinedTotal) * 100m);
                                        foreach (var gid in allGroup)
                                        {
                                            if (!cartBundlePctDiscounts.ContainsKey(gid))
                                                cartBundlePctDiscounts[gid] = effectivePct;
                                        }
                                    }
                                }
                            }
                        }
                    }

                    foreach (var ci in cartItems)
                    {
                    if (ci.Product == null) continue;
                    if (ci.ProductVariant != null && !ci.ProductVariant.IsActive)
                    {
                        throw new ArgumentException($"المقاس واللون المحدد للمنتج '{ci.Product.NameAr}' غير متاح حالياً بالمتجر.");
                    }
                    var totalRequested = cartItems
                        .Where(x => x.ProductId == ci.ProductId && x.ProductVariantId == ci.ProductVariantId)
                        .Sum(x => x.Quantity);

                    var rawStock = ci.ProductVariant?.StockQuantity ?? ci.Product.TotalStock;
                    var availableStock = GetEffectiveOnlineStock(rawStock, ci.ProductVariant, actualSource);
                    if (store != null && !store.AllowBackorders && totalRequested > availableStock)
                    {
                        throw new ArgumentException(_t.Get("Orders.StockUnavailable", totalRequested, ci.Product.NameAr, availableStock));
                    }

                    if (actualSource == OrderSource.Website && ci.ProductVariant?.MaxOnlineStock != null)
                    {
                        websiteQuotaToDeduct[ci.ProductVariant.Id] = websiteQuotaToDeduct.GetValueOrDefault(ci.ProductVariant.Id) + ci.Quantity;
                    }

                        decimal basePrice = (ci.Product.OnlinePrice.HasValue && ci.Product.OnlinePrice > 0)
                            ? ci.Product.OnlinePrice.Value
                            : ci.Product.Price;

                        decimal variantAdjustment = (ci.ProductVariant?.OnlinePriceAdjustment.HasValue == true)
                            ? ci.ProductVariant.OnlinePriceAdjustment.Value
                            : (ci.ProductVariant?.PriceAdjustment ?? 0);

                        decimal originalUnitPrice = basePrice + variantAdjustment;

                            // 🔍 RECURSIVE DISCOUNT LOOKUP: Product -> Category Tree -> Brand
                            var disc = activeDiscounts.FirstOrDefault(d => d.ProductId == ci.ProductId);
                            if (disc == null)
                            {
                                int? currentCatId = ci.Product.CategoryId;
                                while (currentCatId.HasValue && disc == null)
                                {
                                    int lookupId = currentCatId.Value;
                                    disc = activeDiscounts.FirstOrDefault(d => d.CategoryId == lookupId);
                                    if (disc == null)
                                    {
                                        currentCatId = allCategories.GetValueOrDefault(lookupId);
                                    }
                                }
                            }
                            if (disc == null && ci.Product.BrandId.HasValue) disc = activeDiscounts.FirstOrDefault(d => d.BrandId.HasValue && d.BrandId.Value == ci.Product.BrandId.Value);
                            
                            // Strict Offers Page Resolution: Product -> Category Tree -> Brand
                            // Products ONLY receive discounts if they, their category, or their brand are explicitly targeted in the Offers Page.

                            // 1. Determine the individual selling price of the piece (preserving piece discounts)
                            decimal pieceSellingPrice;
                            if (disc != null && ci.Quantity >= disc.MinQty)
                            {
                                pieceSellingPrice = disc.DiscountType == DiscountType.Percentage 
                                    ? Math.Round(originalUnitPrice - (originalUnitPrice * disc.DiscountValue / 100), 2)
                                    : Math.Round(originalUnitPrice - disc.DiscountValue, 2);
                            }
                            else if (ci.Product.OnlineDiscountPrice.HasValue && ci.Product.OnlineDiscountPrice > 0)
                            {
                                pieceSellingPrice = ci.Product.OnlineDiscountPrice.Value + variantAdjustment;
                            }
                            else if (ci.Product.DiscountPrice > 0)
                            {
                                pieceSellingPrice = ci.Product.DiscountPrice.Value + variantAdjustment;
                            }
                            else
                            {
                                pieceSellingPrice = originalUnitPrice;
                            }

                            // 2. 🎁 Apply Bundle Extra Discount ON TOP OF pieceSellingPrice (Preserves item discounts!)
                            decimal unitPrice = pieceSellingPrice;
                            if (ci.ProductId.HasValue && cartBundlePctDiscounts.TryGetValue(ci.ProductId.Value, out var cbPct) && cbPct > 0)
                            {
                                unitPrice = Math.Round(pieceSellingPrice - (pieceSellingPrice * cbPct / 100m), 2);
                            }
                        
                        var orderItem = new OrderItem
                        {
                            ProductId = ci.ProductId,
                            Product = ci.Product, // Preserve for special offers logic
                            ProductVariantId = ci.ProductVariantId,
                            ProductNameAr = ci.Product.NameAr,
                            ProductNameEn = ci.Product.NameEn,
                            SKU = ci.Product.SKU,
                            Size = ci.ProductVariant?.Size,
                            Color = ci.ProductVariant?.Color,
                            Quantity = ci.Quantity,
                            UnitPrice = unitPrice,
                            OriginalUnitPrice = originalUnitPrice,
                            DiscountAmount = (originalUnitPrice - unitPrice) * ci.Quantity,
                            TotalPrice = unitPrice * ci.Quantity,
                            HasTax = ci.Product.HasTax,
                            VatRateApplied = ci.Product.VatRate ?? (store?.VatRatePercent ?? 14),
                            CreatedAt = TimeHelper.GetEgyptTime()
                        };

                        if (orderItem.HasTax)
                        {
                            var rate = (orderItem.VatRateApplied ?? 14) / 100m;
                            decimal net = Math.Round(orderItem.TotalPrice / (1 + rate), 2);
                            orderItem.ItemVatAmount = orderItem.TotalPrice - net;
                            order.TotalVatAmount += orderItem.ItemVatAmount;
                        }

                        order.Items.Add(orderItem);
                        order.SubTotal += (orderItem.OriginalUnitPrice * orderItem.Quantity);
                        order.TemporalDiscount += orderItem.DiscountAmount;

                        await _inventory.LogMovementAsync(
                            InventoryMovementType.Sale,
                            -ci.Quantity,
                            ci.ProductId,
                            ci.ProductVariantId,
                            order.OrderNumber,
                            _t.Get("Orders.StatusCreated"),
                            null,
                            0, // unitCost fallback
                            order.Source,
                            autoSave: false,
                            warehouseId: warehouseIdToUse
                        );
                        
                        _db.CartItems.Remove(ci);
                    }
                }

                // ✅ Deduct limited Website online allocation atomically inside the transaction
                if (actualSource == OrderSource.Website && websiteQuotaToDeduct.Count > 0)
                {
                    bool allowBackorders = store?.AllowBackorders == true;
                    foreach (var kv in websiteQuotaToDeduct)
                    {
                        await AdjustWebsiteQuotaAsync(kv.Key, -kv.Value, enforceNonNegative: true, allowBackorders: allowBackorders);
                    }
                }

                // ✅ FIX: مسح السلة دايماً بعد أي طلب Website — سواء جه من dto.Items أو من السلة مباشرة
                if (order.Source == OrderSource.Website && customerId.HasValue)
                {
                    var remainingCart = await _db.CartItems
                        .Where(c => c.CustomerId == customerId.Value)
                        .ToListAsync();
                    if (remainingCart.Any())
                        _db.CartItems.RemoveRange(remainingCart);
                }

                decimal? deliveryThreshold = store?.FreeDeliveryAt ?? 2000;
                // Base zone/fixed fee. The free-shipping threshold is applied later, AFTER all discounts.
                decimal baseDeliveryFee = 0;
                if (order.Source == OrderSource.Website && order.FulfillmentType == FulfillmentType.Delivery)
                {
                    decimal fee = store?.FixedDeliveryFee ?? 50;

                    if (order.DeliveryAddressId.HasValue)
                    {
                        var addr = await _db.Addresses.AsNoTracking().FirstOrDefaultAsync(a => a.Id == order.DeliveryAddressId.Value);
                        if (addr != null && !string.IsNullOrEmpty(addr.City))
                        {
                            var city = addr.City.Trim().ToLower();
                            var districtStr = !string.IsNullOrWhiteSpace(addr.District) 
                                ? $"{city} - {addr.District.Trim().ToLower()}" 
                                : city;

                            var zones = await _db.ShippingZones.AsNoTracking()
                                .Where(z => z.IsActive)
                                .ToListAsync();
                            
                            // 1. Try to match the exact district first (e.g. "الفيوم - ابشواي")
                            var matched = zones.FirstOrDefault(z => z.Governorates.ToLower().Split(',').Any(g => g.Trim() == districtStr));
                            
                            // 2. If no exact district match, fallback to just the city (Governorate) match (e.g. "الفيوم")
                            if (matched == null)
                            {
                                matched = zones.FirstOrDefault(z => z.Governorates.ToLower().Split(',').Any(g => g.Trim() == city));
                            }

                            if (matched != null)
                            {
                                fee = matched.Fee;
                                if (matched.FreeThreshold.HasValue && matched.FreeThreshold.Value > 0)
                                {
                                    deliveryThreshold = matched.FreeThreshold.Value;
                                }
                            }
                        }
                    }
                    else if (dto.GuestAddress != null && !string.IsNullOrEmpty(dto.GuestAddress.City))
                    {
                        var city = dto.GuestAddress.City.Trim().ToLower();
                        var districtStr = !string.IsNullOrWhiteSpace(dto.GuestAddress.District) 
                            ? $"{city} - {dto.GuestAddress.District.Trim().ToLower()}" 
                            : city;

                        var zones = await _db.ShippingZones.AsNoTracking()
                            .Where(z => z.IsActive)
                            .ToListAsync();
                        
                        var matched = zones.FirstOrDefault(z => z.Governorates.ToLower().Split(',').Any(g => g.Trim() == districtStr));
                        if (matched == null)
                        {
                            matched = zones.FirstOrDefault(z => z.Governorates.ToLower().Split(',').Any(g => g.Trim() == city));
                        }

                        if (matched != null)
                        {
                            fee = matched.Fee;
                            if (matched.FreeThreshold.HasValue && matched.FreeThreshold.Value > 0)
                            {
                                deliveryThreshold = matched.FreeThreshold.Value;
                            }
                        }
                    }

                    baseDeliveryFee = fee;
                    order.DeliveryFee = fee; // threshold re-evaluated after discounts below
                }

                // 🎁 NEW: Special Bundle/Quantity Offers Logic (Multi-offer priority & unit tracking)
                if (specialOffers.Any())
                {
                    // Sort offers by priority: specific category/brand first (narrower before broader), then highest discount %, then bundle size
                    var sortedOffers = specialOffers
                        .OrderByDescending(o =>
                        {
                            int score = 0;
                            var catCount = !string.IsNullOrWhiteSpace(o.EligibleCategoryIds) 
                                ? o.EligibleCategoryIds.Split(',', StringSplitOptions.RemoveEmptyEntries).Length 
                                : 0;
                            var brandCount = !string.IsNullOrWhiteSpace(o.EligibleBrandIds) 
                                ? o.EligibleBrandIds.Split(',', StringSplitOptions.RemoveEmptyEntries).Length 
                                : 0;

                            if (catCount > 0) score += 2000;
                            if (brandCount > 0) score += 1000;
                            if (catCount > 0) score += Math.Max(0, 100 - catCount * 5);

                            decimal pct = o.IsFullDiscount ? 100 : o.DiscountPercentage;
                            score += (int)(pct * 2);
                            score += o.ThresholdQuantity + (o.FreeQuantity ?? 0);
                            return score;
                        })
                        .ToList();

                    // Expand order items into individual tracked units
                    var itemPool = order.Items
                        .SelectMany((item, itemIdx) =>
                            Enumerable.Range(0, item.Quantity)
                                .Select(k => new
                                {
                                    Uid = $"{itemIdx}_{k}",
                                    Item = item,
                                    UnitPrice = item.UnitPrice
                                }))
                        .ToList();

                    foreach (var offer in sortedOffers)
                    {
                        // 🎯 Filter unconsumed items eligible for this specific offer (Categories/Brands)
                        var eligibleUnits = itemPool
                            .Where(u => {
                                var p = u.Item.Product;
                                bool matchCategory = string.IsNullOrWhiteSpace(offer.EligibleCategoryIds);
                                if (!matchCategory && p != null)
                                {
                                    var eligibleIds = offer.EligibleCategoryIds!.Split(new[] { ',', ';', ' ', '[', ']', '"' }, StringSplitOptions.RemoveEmptyEntries)
                                        .Select(s => int.TryParse(s.Trim(), out int id) ? id : 0)
                                        .Where(id => id > 0)
                                        .ToHashSet();
                                    
                                    int? currentCatId = p.CategoryId;
                                    while (currentCatId.HasValue)
                                    {
                                        if (eligibleIds.Contains(currentCatId.Value))
                                        {
                                            matchCategory = true;
                                            break;
                                        }
                                        currentCatId = allCategories.GetValueOrDefault(currentCatId.Value);
                                    }
                                }
                                
                                bool matchBrand = string.IsNullOrWhiteSpace(offer.EligibleBrandIds);
                                if (!matchBrand && p != null && p.BrandId.HasValue)
                                {
                                    var eligibleBrands = offer.EligibleBrandIds!.Split(new[] { ',', ';', ' ', '[', ']', '"' }, StringSplitOptions.RemoveEmptyEntries)
                                        .Select(s => s.Trim())
                                        .ToHashSet();
                                    matchBrand = eligibleBrands.Contains(p.BrandId.Value.ToString());
                                }
                                
                                return matchCategory && matchBrand;
                            })
                            .ToList();

                        int threshold = Math.Max(1, offer.ThresholdQuantity);
                        int freeQty = offer.FreeQuantity ?? 0;
                        decimal discPercentage = offer.IsFullDiscount ? 100 : offer.DiscountPercentage;

                        if (freeQty > 0)
                        {
                            // 🔄 REPEATING BUNDLE LOGIC (e.g. Buy 2 get 2 free -> Bundle of 4)
                            int bundleSize = threshold + freeQty;
                            int numBundles = bundleSize > 0 ? eligibleUnits.Count / bundleSize : 0;

                            if (numBundles > 0)
                            {
                                int totalDiscountedCount = numBundles * freeQty;
                                int totalUnitsInBundles = numBundles * bundleSize;

                                // Sort by UnitPrice ascending (cheapest units get the discount)
                                var sortedEligible = eligibleUnits.OrderBy(u => u.UnitPrice).ToList();
                                var unitsInBundles = sortedEligible.Take(totalUnitsInBundles).ToList();
                                var discountedUnits = unitsInBundles.Take(totalDiscountedCount).ToList();

                                var consumedUids = new HashSet<string>();
                                decimal offerDiscount = 0;

                                foreach (var unit in discountedUnits)
                                {
                                    decimal discountPerPiece = Math.Round(unit.UnitPrice * (discPercentage / 100m), 2);
                                    unit.Item.TotalPrice -= discountPerPiece;
                                    unit.Item.DiscountAmount += discountPerPiece;

                                    if (unit.Item.HasTax)
                                    {
                                        var rate = (unit.Item.VatRateApplied ?? 14) / 100m;
                                        decimal newNet = Math.Round(unit.Item.TotalPrice / (1 + rate), 2);
                                        decimal oldVat = unit.Item.ItemVatAmount;
                                        unit.Item.ItemVatAmount = unit.Item.TotalPrice - newNet;
                                        order.TotalVatAmount += (unit.Item.ItemVatAmount - oldVat);
                                    }

                                    offerDiscount += discountPerPiece;
                                }

                                foreach (var unit in unitsInBundles)
                                {
                                    consumedUids.Add(unit.Uid);
                                }

                                order.TemporalDiscount += Math.Round(offerDiscount, 2);
                                itemPool.RemoveAll(u => consumedUids.Contains(u.Uid));
                            }
                        }
                        else if (eligibleUnits.Count > offer.ThresholdQuantity)
                        {
                            // 📈 SIMPLE THRESHOLD LOGIC (Everything after piece X is discounted)
                            int countToDiscount = eligibleUnits.Count - offer.ThresholdQuantity;
                            var sortedEligible = eligibleUnits.OrderBy(u => u.UnitPrice).ToList();
                            var discountedUnits = sortedEligible.Take(countToDiscount).ToList();
                            var consumedUids = new HashSet<string>();
                            decimal offerDiscount = 0;

                            foreach (var unit in discountedUnits)
                            {
                                decimal discountPerPiece = Math.Round(unit.UnitPrice * (discPercentage / 100m), 2);
                                unit.Item.TotalPrice -= discountPerPiece;
                                unit.Item.DiscountAmount += discountPerPiece;

                                if (unit.Item.HasTax)
                                {
                                    var rate = (unit.Item.VatRateApplied ?? 14) / 100m;
                                    decimal newNet = Math.Round(unit.Item.TotalPrice / (1 + rate), 2);
                                    decimal oldVat = unit.Item.ItemVatAmount;
                                    unit.Item.ItemVatAmount = unit.Item.TotalPrice - newNet;
                                    order.TotalVatAmount += (unit.Item.ItemVatAmount - oldVat);
                                }

                                offerDiscount += discountPerPiece;
                            }

                            foreach (var unit in sortedEligible)
                            {
                                consumedUids.Add(unit.Uid);
                            }

                            order.TemporalDiscount += Math.Round(offerDiscount, 2);
                            itemPool.RemoveAll(u => consumedUids.Contains(u.Uid));
                        }
                    }
                }

                // 💎 Loyalty Points Discount
                if (order.LoyaltyDiscountAmount > 0)
                {
                    if (order.TemporalDiscount >= order.LoyaltyDiscountAmount)
                    {
                        order.TemporalDiscount -= order.LoyaltyDiscountAmount;
                    }
                }

                // 🛡️ Priority Logic: Temporal Discount (Offers) > Manual/Coupon Discount
                if (order.TemporalDiscount > 0)
                {
                    order.DiscountAmount = 0;
                    order.CouponCode = null;
                }
                else
                {
                    order.DiscountAmount += (dto.DiscountAmount ?? 0);
                }

                // 🎁 Prepaid Payment Discount (Vodafone / InstaPay) - STRICTLY Online Website Store Orders ONLY!
                if (order.Source == OrderSource.Website && store != null && store.EnablePrepaidDiscount && store.PrepaidDiscountPercentage > 0 &&
                    (order.PaymentMethod == PaymentMethod.Vodafone || order.PaymentMethod == PaymentMethod.InstaPay))
                {
                    decimal netItemsSubtotal = Math.Max(0, order.SubTotal - order.DiscountAmount - order.TemporalDiscount - order.LoyaltyDiscountAmount);
                    if (netItemsSubtotal > 0)
                    {
                        order.PrepaidDiscount = Math.Round(netItemsSubtotal * (store.PrepaidDiscountPercentage / 100m), 2);
                    }
                }
                else
                {
                    order.PrepaidDiscount = 0;
                }

                // 🚀 Free Shipping is evaluated on the NET items total AFTER all discounts
                // (product/bundle discounts, special offers, coupon and loyalty). Shipping itself is excluded.
                if (order.Source == OrderSource.Website && order.FulfillmentType == FulfillmentType.Delivery)
                {
                    decimal effectiveNetItems = Math.Max(0, order.SubTotal - order.TemporalDiscount - order.DiscountAmount - order.LoyaltyDiscountAmount - order.PrepaidDiscount);
                    bool qualifiesForFree = deliveryThreshold.HasValue && deliveryThreshold.Value > 0 && effectiveNetItems >= deliveryThreshold.Value;
                    order.DeliveryFee = qualifiesForFree ? 0 : baseDeliveryFee;
                }

                order.TotalAmount = Math.Max(0, order.SubTotal + order.DeliveryFee - order.DiscountAmount - order.TemporalDiscount - order.LoyaltyDiscountAmount - order.PrepaidDiscount);

                // 💡 Initial Paid Amount calculation for POS Mixed payments & Structured Payment Table
                if (order.Source == OrderSource.POS)
                {
                    if (dto.Payments != null && dto.Payments.Any())
                    {
                        // ✅ PRO WAY: Use structured payments from DTO
                        decimal totalPaid = 0;
                        foreach (var p in dto.Payments)
                        {
                            if (p.Amount <= 0 || p.Method == PaymentMethod.Credit) continue;
                            
                            totalPaid += p.Amount;
                            order.Payments.Add(new OrderPayment 
                            { 
                                Method = p.Method, 
                                Amount = p.Amount, 
                                CreatedAt = now 
                            });
                        }
                        
                        // 💎 STRICT VALUATION: PaidAmount must ONLY be the sum of REAL (Non-Credit) payments
                        order.PaidAmount = totalPaid;

                        // 📝 SMART NOTES: Append payment breakdown to AdminNotes for easier visibility
                        if (dto.Payments.Count > 1 || (dto.Payments.Any(p => p.Method == PaymentMethod.Credit)))
                        {
                            var breakdown = string.Join(" | ", dto.Payments.Select(p => $"{p.Method}: {p.Amount}"));
                            order.AdminNotes = string.IsNullOrEmpty(order.AdminNotes) ? breakdown : $"{order.AdminNotes} | {breakdown}";
                        }
                        
                        if (order.PaidAmount > order.TotalAmount + 0.1m)
                            throw new ArgumentException(_t.Get("Orders.OverpaidError", order.PaidAmount, order.TotalAmount));

                        // Set status based on total paid vs total amount
                        if (order.PaidAmount >= order.TotalAmount - 0.01m) 
                            order.PaymentStatus = PaymentStatus.Paid;
                        else
                            order.PaymentStatus = PaymentStatus.Pending;
                    }
                    else if (order.PaymentMethod != PaymentMethod.Credit && order.PaymentMethod != (PaymentMethod)7)
                    {
                        if (order.Source != OrderSource.POS && order.PaymentMethod == PaymentMethod.Cash)
                        {
                            order.PaidAmount = 0;
                            order.PaymentStatus = PaymentStatus.Pending;
                        }
                        else
                        {
                            order.PaidAmount = order.TotalAmount;
                            order.PaymentStatus = PaymentStatus.Paid;
                            // Single payment method - record it
                            order.Payments.Add(new OrderPayment 
                            { 
                                Method = order.PaymentMethod, 
                                Amount = order.TotalAmount, 
                                CreatedAt = now 
                            });
                        }
                    }
                    else if (order.PaymentMethod == (PaymentMethod)7 && !string.IsNullOrEmpty(dto.Note))
                    {
                        // 🔄 FALLBACK: Parse JSON from Note (Legacy Support)
                        try 
                        {
                            using var doc = JsonDocument.Parse(dto.Note);
                            var root = doc.RootElement;
                            JsonElement mixedProps;
                            if (root.TryGetProperty("mixed", out mixedProps)) { } 
                            else if (root.TryGetProperty("amounts", out mixedProps)) { }
                            else { mixedProps = root; }
                            
                            decimal totalPaid = 0;
                            foreach (var prop in mixedProps.EnumerateObject()) 
                            {
                                var pmName = prop.Name.ToLower();
                                if (new[] { "credit", "remaining", "deferred", "debt", "change", "date" }.Contains(pmName)) continue;
                                
                                if (decimal.TryParse(prop.Value.ToString(), out decimal val) && val > 0) 
                                {
                                    totalPaid += val;
                                    var method = pmName switch {
                                        "cash" => PaymentMethod.Cash,
                                        "bank" => PaymentMethod.Bank,
                                        "visa" or "creditcard" or "fawry" => PaymentMethod.CreditCard,
                                        "vodafone" => PaymentMethod.Vodafone,
                                        "instapay" => PaymentMethod.InstaPay,
                                        _ => (PaymentMethod?)null
                                    };
                                    
                                    if (method.HasValue)
                                    {
                                        order.Payments.Add(new OrderPayment 
                                        { 
                                            Method = method.Value, 
                                            Amount = val, 
                                            CreatedAt = now 
                                        });
                                    }
                                }
                            }
                            order.PaidAmount = totalPaid;
                            if (order.PaidAmount >= order.TotalAmount) order.PaymentStatus = PaymentStatus.Paid;
                        } 
                        catch (Exception ex) 
                        { 
                            _logger.LogWarning(ex, "Failed to parse mixed payment JSON during order creation for {OrderNum}", order.OrderNumber);
                        }
                    }
                }
                else if (order.Source == OrderSource.Website && (order.PaymentMethod == PaymentMethod.Vodafone || order.PaymentMethod == PaymentMethod.InstaPay))
                {
                    // For website digital payments that are "Pending" initially but will be "Paid" on confirmation
                    // We can track them here or when confirmed.
                }

                // 4. Validate Business Rules/Settings
                var orderProductsTotal = Math.Max(0, order.SubTotal - order.DiscountAmount - order.TemporalDiscount);
                if (order.Source == OrderSource.Website && store != null && store.MinOrderAmount.HasValue && store.MinOrderAmount > 0 && orderProductsTotal < store.MinOrderAmount.Value)
                {
                    var minMethodsStr = store.MinOrderPaymentMethods;
                    var minMethodsList = !string.IsNullOrWhiteSpace(minMethodsStr)
                        ? minMethodsStr.Split(',').Select(m => m.Trim()).ToList()
                        : new List<string> { "Cash", "Vodafone", "InstaPay", "CreditCard", "Bank", "Credit" };

                    string currentMethodStr = order.PaymentMethod.ToString();
                    if (minMethodsList.Contains(currentMethodStr, StringComparer.OrdinalIgnoreCase))
                    {
                        throw new ArgumentException(_t.Get("Orders.MinAmountError", store.MinOrderAmount.Value, orderProductsTotal));
                    }
                }

                if (store != null && !store.AllowBackorders)
                {
                     // Stock specifically already checked for each item, but we double-check here if it was a website order with no stock
                }
                _db.Orders.Add(order);
                var createdByName = await ResolveUserNameAsync(dto.SalesPersonId);
                order.StatusHistory.Add(new OrderStatusHistory { 
                    Status = order.Status, 
                    CreatedAt = TimeHelper.GetEgyptTime(), 
                    Note = _t.Get("Orders.StatusCreated"),
                    ChangedByUserId = dto.SalesPersonId,
                    ChangedByName = createdByName
                });

                // 🏷️ MARK ABANDONED CART AS RECOVERED
                var dbCustomer = await _db.Customers.FirstOrDefaultAsync(c => c.Id == order.CustomerId);
                if (dbCustomer != null && dbCustomer.AbandonedCartReminderSentAt.HasValue && !dbCustomer.IsAbandonedCartRecovered)
                {
                    dbCustomer.IsAbandonedCartRecovered = true;
                    dbCustomer.AbandonedCartRecoveredAt = TimeHelper.GetEgyptTime();
                    dbCustomer.AbandonedCartRecoveredOrderNumber = order.OrderNumber;
                }

                if (isCreditOrder)
                {
                    decimal creditAmount = order.TotalAmount - order.PaidAmount;
                    if (creditAmount > 0)
                    {
                        var installment = new CustomerInstallment
                        {
                            CustomerId = order.CustomerId,
                            Order = order,
                            TotalAmount = creditAmount,
                            PaidAmount = 0,
                            DueDate = now.AddDays(30),
                            Note = $"قسط تلقائي للفاتورة رقم {order.OrderNumber} (Auto installment for order {order.OrderNumber})",
                            Status = InstallmentStatus.Pending,
                            CreatedAt = now
                        };
                        _db.CustomerInstallments.Add(installment);
                    }
                }

                // ✅ UPDATE COUPON USAGE (عند تأكيد العميل للطلب مباشرة)
                if (!string.IsNullOrEmpty(order.CouponCode))
                {
                    var coupon = await _db.Coupons.FirstOrDefaultAsync(c => c.Code.ToUpper() == order.CouponCode.ToUpper());
                    if (coupon != null)
                    {
                        if (coupon.MaxUsageCount.HasValue && coupon.CurrentUsageCount >= coupon.MaxUsageCount)
                            throw new ArgumentException(_t.Get("Orders.CouponLimitReached"));

                        coupon.CurrentUsageCount++;
                    }
                }

                // ⚡ Outbox Trigger: Save event in the same transaction
                _dashboardEvents.NotifyTransactionOccurred(order.CreatedAt);

                // 🇸🇦 Process ZATCA/ETA Taxes locally before save
                await _taxIntegrationService.ProcessOrderTaxesAsync(order);

                await _db.SaveChangesAsync();

                // 💳 CUSTOMER BALANCE DEDUCTION: When paying via stored balance, we must
                // update the customer's TotalSales immediately to reflect the new order.
                // We do NOT update TotalPaid because no new cash was received (it consumes existing balance).
                if (order.PaymentMethod == PaymentMethod.CustomerBalance && order.PaidAmount > 0)
                {
                    var custToUpdate = await _db.Customers.FindAsync(customerId.Value);
                    if (custToUpdate != null)
                    {
                        custToUpdate.TotalSales += order.TotalAmount;
                        await _db.SaveChangesAsync();
                    }
                }

                // 💳 ATOMIC ACCOUNTING: Post to ledger BEFORE committing the transaction
                // This ensures order and accounting are 1:1 and either both succeed or both fail.
                await _accounting.PostSalesOrderAsync(order);

                await tx.CommitAsync();

                // ⚡ Immediate Wake-up: Trigger outbox processing now
                _dashboardEvents.TriggerImmediateProcessing();

                return (await GetOrderByIdAsync(order.Id))!;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Atomic order creation failed for {OrderNo}", order?.OrderNumber);
                await tx.RollbackAsync(); 
                throw; 
            }
        });

        // ✅ Background tasks: bypass Hangfire to avoid MySQL lock contention / timeouts on Hostinger during critical checkout flow
        _ = Task.Run(async () =>
        {
            try
            {
                using var scope = _scopeFactory.CreateScope();
                var customerService = scope.ServiceProvider.GetRequiredService<ICustomerService>();
                await customerService.EvaluateCustomerCategoryAsync(customerId.GetValueOrDefault());
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Background customer category evaluation failed for {CustomerId}", customerId);
            }
        });

        _ = Task.Run(async () =>
        {
            try
            {
                await SendOrderNotificationsAsync(result.Id);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Background order notification failed for order {OrderId}", result.Id);
            }
        });

        return result;
    }


    public async Task<OrderDetailDto> UpdateOrderAsync(int orderId, UpdateOrderDto dto, string updatedByUserId)
    {
        var order = await _db.Orders
            .Include(o => o.Items)
            .Include(o => o.Payments)
            .Include(o => o.StatusHistory)
            .Include(o => o.Customer)
            .Include(o => o.DeliveryAddress)
            .FirstOrDefaultAsync(o => o.Id == orderId);

        if (order == null) throw new KeyNotFoundException(_t.Get("Orders.NotFound"));

        // 🛡️ SETTLEMENT & COMPENSATION LOCK: Never allow editing orders already settled with courier or closed as compensation
        if (order.IsSettledWithCourier || order.IsReturnSettledWithCourier)
            throw new InvalidOperationException("لا يمكن تعديل طلب تمت تسويته مع شركة الشحن. يرجى فك التسوية أولاً من شاشة تسويات الشحن.");
        if (order.Status == OrderStatus.CourierCompensated)
            throw new InvalidOperationException("لا يمكن تعديل طلب مغلق كتعويض شحن.");

        var strategy = _db.Database.CreateExecutionStrategy();
        var result = await strategy.ExecuteAsync(async () =>
        {
            await using var tx = await _db.Database.BeginTransactionAsync();
            try
            {
                var now = TimeHelper.GetEgyptTime();
                var store = await _db.StoreInfo.FirstOrDefaultAsync(s => s.StoreConfigId == 1);

                // Snapshot old order state for rich change tracking in audit history
                decimal snapshotOldTotal = order.TotalAmount;
                decimal snapshotOldDiscount = order.DiscountAmount;
                decimal snapshotOldPrepaidDiscount = order.PrepaidDiscount;
                decimal snapshotOldDeliveryFee = order.DeliveryFee;
                PaymentMethod snapshotOldPaymentMethod = order.PaymentMethod;
                decimal snapshotOldPaid = order.PaidAmount;
                string? snapshotOldCity = order.DeliveryAddress?.City;
                int snapshotOldCustomerId = order.CustomerId;

                // 1. CALCULATE DIFFS FOR INVENTORY (Smart Variant & Option Matching)
                var dtoVariantMap = new Dictionary<CreateOrderItemDto, int>();
                foreach (var dtoItem in dto.Items.Where(i => i.ProductId > 0))
                {
                    int vId = dtoItem.ProductVariantId ?? 0;
                    if (vId == 0 && (!string.IsNullOrWhiteSpace(dtoItem.Size) || !string.IsNullOrWhiteSpace(dtoItem.Color)))
                    {
                        var normSize = (dtoItem.Size ?? "").Trim().ToLower();
                        var normColor = (dtoItem.Color ?? "").Trim().ToLower();
                        var matched = await _db.ProductVariants
                            .FirstOrDefaultAsync(v => v.ProductId == dtoItem.ProductId &&
                                ((v.Size ?? "").Trim().ToLower() == normSize || (string.IsNullOrEmpty(normSize) && string.IsNullOrEmpty(v.Size))) &&
                                (((v.Color ?? "").Trim().ToLower() == normColor || (v.ColorAr ?? "").Trim().ToLower() == normColor) || (string.IsNullOrEmpty(normColor) && string.IsNullOrEmpty(v.Color))));
                        if (matched != null)
                        {
                            vId = matched.Id;
                        }
                    }
                    dtoVariantMap[dtoItem] = vId;
                }

                var oldVariantMap = new Dictionary<OrderItem, int>();
                foreach (var oldItem in order.Items.Where(i => i.ProductId > 0))
                {
                    int vId = oldItem.ProductVariantId ?? 0;
                    if (vId == 0 && (!string.IsNullOrWhiteSpace(oldItem.Size) || !string.IsNullOrWhiteSpace(oldItem.Color)))
                    {
                        var normSize = (oldItem.Size ?? "").Trim().ToLower();
                        var normColor = (oldItem.Color ?? "").Trim().ToLower();
                        var matched = await _db.ProductVariants
                            .FirstOrDefaultAsync(v => v.ProductId == oldItem.ProductId &&
                                ((v.Size ?? "").Trim().ToLower() == normSize || (string.IsNullOrEmpty(normSize) && string.IsNullOrEmpty(v.Size))) &&
                                (((v.Color ?? "").Trim().ToLower() == normColor || (v.ColorAr ?? "").Trim().ToLower() == normColor) || (string.IsNullOrEmpty(normColor) && string.IsNullOrEmpty(v.Color))));
                        if (matched != null)
                        {
                            vId = matched.Id;
                        }
                    }
                    oldVariantMap[oldItem] = vId;
                }

                var oldItemSummary = order.Items
                    .Where(i => i.ProductId > 0)
                    .GroupBy(i => {
                        int vId = oldVariantMap.GetValueOrDefault(i);
                        return new { ProductId = (int)i.ProductId!, VariantId = vId, Size = vId > 0 ? "" : (i.Size ?? "").Trim().ToLower(), Color = vId > 0 ? "" : (i.Color ?? "").Trim().ToLower() };
                    })
                    .ToDictionary(g => g.Key, g => g.Sum(x => x.Quantity));

                var newItemSummary = dto.Items
                    .Where(i => i.ProductId > 0)
                    .GroupBy(i => {
                        int vId = dtoVariantMap.GetValueOrDefault(i);
                        return new { ProductId = (int)i.ProductId, VariantId = vId, Size = vId > 0 ? "" : (i.Size ?? "").Trim().ToLower(), Color = vId > 0 ? "" : (i.Color ?? "").Trim().ToLower() };
                    })
                    .ToDictionary(g => g.Key, g => g.Sum(x => x.Quantity));

                var allKeys = oldItemSummary.Keys.Union(newItemSummary.Keys).Distinct().ToList();

                // 2. STOCK VALIDATION (For positive diffs only)
                foreach (var key in allKeys)
                {
                    int diff = newItemSummary.GetValueOrDefault(key) - oldItemSummary.GetValueOrDefault(key);
                    if (diff > 0)
                    {
                        if (key.VariantId > 0)
                        {
                            var variantStock = await _db.ProductVariants
                                .Where(v => v.Id == key.VariantId)
                                .Select(v => new { v.StockQuantity, v.Size, v.ColorAr, v.Color, Product = v.Product != null ? v.Product.NameAr : "" })
                                .FirstOrDefaultAsync();

                            if (variantStock != null && variantStock.StockQuantity < diff)
                            {
                                throw new InvalidOperationException($"لا يمكن تعديل الفاتورة: الكمية المطلوبة الإضافية ({diff}) من '{variantStock.Product}' (مقاس {variantStock.Size} / {variantStock.ColorAr ?? variantStock.Color}) تتجاوز المخزون المتاح ({variantStock.StockQuantity}).");
                            }
                        }
                        else
                        {
                            var productStock = await _db.Products
                                .Where(p => p.Id == key.ProductId)
                                .Select(p => new { p.TotalStock, p.NameAr })
                                .FirstOrDefaultAsync();

                            if (productStock != null && productStock.TotalStock < diff)
                            {
                                throw new InvalidOperationException($"لا يمكن تعديل الفاتورة: الكمية المطلوبة الإضافية ({diff}) من '{productStock.NameAr}' تتجاوز المخزون المتاح ({productStock.TotalStock}).");
                            }
                        }
                    }
                }

                // 3. LOG INVENTORY MOVEMENTS (Diffs only)
                foreach (var key in allKeys)
                {
                    int diff = newItemSummary.GetValueOrDefault(key) - oldItemSummary.GetValueOrDefault(key);
                    if (diff > 0)
                    {
                        await _inventory.LogMovementAsync(InventoryMovementType.Sale, -diff, key.ProductId, key.VariantId == 0 ? (int?)null : key.VariantId, order.OrderNumber, "Order Edited (Item Added or Increased)", updatedByUserId, 0, order.Source, false, true, warehouseId: order.WarehouseId);
                        if (order.Source == OrderSource.Website && key.VariantId > 0)
                        {
                            await AdjustWebsiteQuotaAsync(key.VariantId, -diff);
                        }
                    }
                    else if (diff < 0)
                    {
                        await _inventory.LogMovementAsync(InventoryMovementType.Adjustment, -diff, key.ProductId, key.VariantId == 0 ? (int?)null : key.VariantId, order.OrderNumber, "Order Edited (Item Removed or Decreased)", updatedByUserId, 0, order.Source, false, true, warehouseId: order.WarehouseId);
                        if (order.Source == OrderSource.Website && key.VariantId > 0)
                        {
                            await AdjustWebsiteQuotaAsync(key.VariantId, -diff);
                        }
                    }
                }

                // 3.5. CLEAR OLD PAYMENTS (Will be recreated below)
                _db.OrderPayments.RemoveRange(order.Payments);
                order.Payments.Clear();

                // 4. UPDATE CUSTOMER IF CHANGED
                if (dto.CustomerId.HasValue && dto.CustomerId != order.CustomerId)
                {
                    order.CustomerId = dto.CustomerId.Value;
                }

                // 5. UPDATE ORDER ITEMS 
                var productIds = dto.Items.Select(i => i.ProductId).Union(order.Items.Select(i => i.ProductId ?? 0)).Where(id => id > 0).Distinct().ToList();
                var productsDict = await _db.Products.Include(p => p.Variants).Where(p => productIds.Contains(p.Id)).ToDictionaryAsync(p => p.Id);
                
                var diffLines = new List<string>();
                foreach (var key in allKeys)
                {
                    int oldQty = oldItemSummary.GetValueOrDefault(key);
                    int newQty = newItemSummary.GetValueOrDefault(key);
                    if (oldQty != newQty)
                    {
                        string prodName = "منتج";
                        if (productsDict.TryGetValue(key.ProductId, out var p))
                        {
                            prodName = p.NameAr;
                            if (key.VariantId > 0)
                            {
                                var variant = p.Variants.FirstOrDefault(v => v.Id == key.VariantId);
                                if (variant != null) prodName += $" ({variant.Size} / {variant.ColorAr ?? variant.Color})";
                            }
                        }
                        
                        if (oldQty == 0) diffLines.Add($"إضافة [{prodName}] (كمية: {newQty})");
                        else if (newQty == 0) diffLines.Add($"حذف [{prodName}]");
                        else diffLines.Add($"كمية [{prodName}]: من {oldQty} إلى {newQty}");
                    }
                }
                bool isCostSale = (dto.AdminNotes != null && dto.AdminNotes.Contains("[CostSale]")) || 
                                  order.PaymentMethod == PaymentMethod.CostPrice || 
                                  dto.PaymentMethod == PaymentMethod.CostPrice;
                order.SubTotal = 0;
                order.TemporalDiscount = 0;
                order.TotalVatAmount = 0;

                var existingItemsPool = order.Items.ToList(); 

                foreach (var itemDto in dto.Items)
                {
                    if (!productsDict.TryGetValue(itemDto.ProductId, out var product)) continue;

                    int dtoVId = dtoVariantMap.GetValueOrDefault(itemDto);
                    var variant = (dtoVId > 0)
                        ? product.Variants.FirstOrDefault(v => v.Id == dtoVId)
                        : (itemDto.ProductVariantId.HasValue ? product.Variants.FirstOrDefault(v => v.Id == itemDto.ProductVariantId) : null);

                    var existingItemForPrice = order.Items.FirstOrDefault(i => i.ProductId == itemDto.ProductId && (i.ProductVariantId == itemDto.ProductVariantId || (dtoVId > 0 && oldVariantMap.GetValueOrDefault(i) == dtoVId)));
                    
                    bool isWebsiteOrder = order.Source == OrderSource.Website;
                    decimal basePrice = (isWebsiteOrder && product.OnlinePrice.HasValue && product.OnlinePrice > 0)
                        ? product.OnlinePrice.Value
                        : product.Price;

                    decimal variantAdjustment = (isWebsiteOrder && variant?.OnlinePriceAdjustment.HasValue == true)
                        ? variant.OnlinePriceAdjustment.Value
                        : (variant?.PriceAdjustment ?? 0);

                    decimal catalogPrice = basePrice + variantAdjustment;

                    decimal originalUnitPrice;
                    if (isCostSale)
                    {
                        originalUnitPrice = itemDto.UnitPrice;
                    }
                    else if (itemDto.OriginalUnitPrice.HasValue && itemDto.OriginalUnitPrice.Value >= itemDto.UnitPrice)
                    {
                        originalUnitPrice = itemDto.OriginalUnitPrice.Value;
                    }
                    else if (existingItemForPrice != null)
                    {
                        originalUnitPrice = Math.Max(existingItemForPrice.OriginalUnitPrice, itemDto.UnitPrice);
                    }
                    else
                    {
                        originalUnitPrice = Math.Max(catalogPrice, itemDto.UnitPrice);
                    }

                    decimal discountAmount = isCostSale ? 0 : Math.Max(0, (originalUnitPrice - itemDto.UnitPrice) * itemDto.Quantity);
                    decimal totalPrice = itemDto.TotalPrice > 0 ? itemDto.TotalPrice : (itemDto.UnitPrice * itemDto.Quantity);
                    bool hasTax = itemDto.HasTax ?? product.HasTax;
                    decimal vatRateApplied = itemDto.VatRate ?? product.VatRate ?? (store?.VatRatePercent ?? 14);

                    var existingItem = existingItemsPool.FirstOrDefault(i => i.ProductId == itemDto.ProductId && (i.ProductVariantId == itemDto.ProductVariantId || (dtoVId > 0 && oldVariantMap.GetValueOrDefault(i) == dtoVId)));
                    
                    if (existingItem != null)
                    {
                        // Allow reducing quantity or resetting returnedQuantity if reduced below returnedQuantity
                        if (itemDto.Quantity < existingItem.ReturnedQuantity)
                        {
                            existingItem.ReturnedQuantity = itemDto.Quantity;
                        }
                        
                        // Update existing item
                        existingItem.Quantity = itemDto.Quantity;
                        existingItem.UnitPrice = itemDto.UnitPrice;
                        existingItem.OriginalUnitPrice = originalUnitPrice;
                        existingItem.DiscountAmount = discountAmount;
                        existingItem.TotalPrice = totalPrice;
                        existingItem.HasTax = hasTax;
                        existingItem.VatRateApplied = vatRateApplied;
                        existingItem.ProductNameAr = product.NameAr;
                        existingItem.ProductNameEn = product.NameEn;
                        existingItem.SKU = product.SKU;
                        existingItem.Size = variant?.Size;
                        existingItem.Color = variant?.Color;

                        if (existingItem.HasTax)
                        {
                            var rate = (existingItem.VatRateApplied ?? 14) / 100m;
                            decimal net = Math.Round(existingItem.TotalPrice / (1 + rate), 2);
                            existingItem.ItemVatAmount = existingItem.TotalPrice - net;
                            order.TotalVatAmount += existingItem.ItemVatAmount;
                        }

                        order.SubTotal += (existingItem.OriginalUnitPrice * existingItem.Quantity);
                        order.TemporalDiscount += existingItem.DiscountAmount;
                        
                        existingItemsPool.Remove(existingItem);
                    }
                    else
                    {
                        var orderItem = new OrderItem
                        {
                            ProductId = itemDto.ProductId,
                            ProductVariantId = itemDto.ProductVariantId,
                            ProductNameAr = product.NameAr,
                            ProductNameEn = product.NameEn,
                            SKU = product.SKU,
                            Size = variant?.Size,
                            Color = variant?.Color,
                            Quantity = itemDto.Quantity,
                            UnitPrice = itemDto.UnitPrice,
                            OriginalUnitPrice = originalUnitPrice,
                            DiscountAmount = discountAmount,
                            TotalPrice = totalPrice,
                            HasTax = hasTax,
                            VatRateApplied = vatRateApplied,
                            CreatedAt = now
                        };

                        if (orderItem.HasTax)
                        {
                            var rate = (orderItem.VatRateApplied ?? 14) / 100m;
                            decimal net = Math.Round(orderItem.TotalPrice / (1 + rate), 2);
                            orderItem.ItemVatAmount = orderItem.TotalPrice - net;
                            order.TotalVatAmount += orderItem.ItemVatAmount;
                        }

                        order.Items.Add(orderItem);
                        order.SubTotal += (orderItem.OriginalUnitPrice * orderItem.Quantity);
                        order.TemporalDiscount += orderItem.DiscountAmount;
                    }
                }

                // Remove the ones that finished
                foreach (var itemToRemove in existingItemsPool)
                {
                    itemToRemove.ReturnedQuantity = 0;
                    order.Items.Remove(itemToRemove);
                    _db.OrderItems.Remove(itemToRemove);
                }

                // Recalculate Order Status if items were updated or un-returned
                if (order.Items.All(i => i.ReturnedQuantity == 0))
                {
                    if (order.Status == OrderStatus.Returned || order.Status == OrderStatus.PartiallyReturned)
                    {
                        order.Status = OrderStatus.Delivered;
                        order.ActualDeliveryDate ??= TimeHelper.GetEgyptTime();
                    }
                }
                else if (order.Items.Any(i => i.ReturnedQuantity > 0) && order.Items.Any(i => i.ReturnedQuantity < i.Quantity))
                {
                    order.Status = OrderStatus.PartiallyReturned;
                }

                order.DiscountAmount = dto.DiscountAmount;
                order.AdminNotes = dto.AdminNotes;
                if (dto.CustomerNotes != null)
                    order.CustomerNotes = dto.CustomerNotes;
                order.SalesPersonId = dto.SalesPersonId == "" ? null : (dto.SalesPersonId ?? order.SalesPersonId);
                if (dto.DeliveryFee.HasValue)
                    order.DeliveryFee = dto.DeliveryFee.Value;

                // UPDATE DELIVERY ADDRESS if provided
                if (!string.IsNullOrWhiteSpace(dto.ShippingAddress) || !string.IsNullOrWhiteSpace(dto.Governorate) || !string.IsNullOrWhiteSpace(dto.District))
                {
                    if (order.DeliveryAddress == null)
                    {
                        var newAddress = new Address
                        {
                            CustomerId = order.CustomerId,
                            TitleAr = "عنوان التوصيل",
                            TitleEn = "Shipping Address",
                            City = !string.IsNullOrWhiteSpace(dto.Governorate) ? dto.Governorate : "القاهرة",
                            District = dto.District,
                            Street = dto.ShippingAddress ?? "",
                            CreatedAt = now
                        };
                        _db.Addresses.Add(newAddress);
                        order.DeliveryAddress = newAddress;
                    }
                    else
                    {
                        if (!string.IsNullOrWhiteSpace(dto.Governorate)) order.DeliveryAddress.City = dto.Governorate;
                        if (dto.District != null) order.DeliveryAddress.District = dto.District;
                        if (!string.IsNullOrWhiteSpace(dto.ShippingAddress)) order.DeliveryAddress.Street = dto.ShippingAddress;
                        order.DeliveryAddress.UpdatedAt = now;
                    }

                    // Sync changes to Customer's profile address if customer exists
                    if (order.CustomerId > 0)
                    {
                        var custAddr = await _db.Addresses
                            .Where(a => a.CustomerId == order.CustomerId)
                            .OrderByDescending(a => a.IsDefault)
                            .FirstOrDefaultAsync();

                        if (custAddr != null && (order.DeliveryAddress == null || custAddr.Id != order.DeliveryAddress.Id))
                        {
                            if (!string.IsNullOrWhiteSpace(dto.Governorate)) custAddr.City = dto.Governorate;
                            if (dto.District != null) custAddr.District = dto.District;
                            if (!string.IsNullOrWhiteSpace(dto.ShippingAddress)) custAddr.Street = dto.ShippingAddress;
                            custAddr.UpdatedAt = now;
                        }
                    }
                }

                // 6. UPDATE PAYMENT METHOD & PREPAID DISCOUNT BEFORE FINAL TOTAL
                if (dto.PaymentMethod.HasValue)
                {
                    order.PaymentMethod = dto.PaymentMethod.Value;
                }

                if (order.Source != OrderSource.Website || isCostSale)
                {
                    order.PrepaidDiscount = 0;
                }
                else if (dto.PrepaidDiscount.HasValue)
                {
                    order.PrepaidDiscount = Math.Max(0, Math.Round(dto.PrepaidDiscount.Value, 2));
                }
                else if (store != null && store.EnablePrepaidDiscount && store.PrepaidDiscountPercentage > 0 &&
                         (order.PaymentMethod == PaymentMethod.Vodafone || order.PaymentMethod == PaymentMethod.InstaPay))
                {
                    decimal netItemsSubtotal = Math.Max(0, order.SubTotal - order.DiscountAmount - order.TemporalDiscount - order.LoyaltyDiscountAmount);
                    order.PrepaidDiscount = netItemsSubtotal > 0
                        ? Math.Round(netItemsSubtotal * (store.PrepaidDiscountPercentage / 100m), 2)
                        : 0;
                }
                else
                {
                    order.PrepaidDiscount = 0;
                }

                order.TotalAmount = Math.Max(0, order.SubTotal + order.DeliveryFee - order.DiscountAmount - order.TemporalDiscount - order.LoyaltyDiscountAmount - order.PrepaidDiscount);

                if (dto.Payments != null && dto.Payments.Any())
                {
                    order.Payments.Clear();
                    decimal totalPaid = 0;
                    foreach (var p in dto.Payments)
                    {
                        if (p.Amount <= 0 || p.Method == PaymentMethod.Credit) continue;
                        totalPaid += p.Amount;
                        order.Payments.Add(new OrderPayment { Method = p.Method, Amount = p.Amount, CreatedAt = now });
                    }
                    order.PaidAmount = totalPaid;
                }
                else if (dto.PaidAmount.HasValue)
                {
                    // 🚨 IMPORTANT: Clear old payments to avoid accumulation when admin edits the total paid
                    order.Payments.Clear();
                    
                    var method = dto.PaymentMethod ?? order.PaymentMethod;
                    if (order.Source != OrderSource.POS && method == PaymentMethod.Cash && order.Status != OrderStatus.Delivered && dto.PaidAmount.Value <= 0.01m)
                    {
                        order.PaidAmount = 0;
                    }
                    else
                    {
                        order.PaidAmount = dto.PaidAmount.Value;
                        if (method != PaymentMethod.Credit && order.PaidAmount > 0)
                        {
                             order.Payments.Add(new OrderPayment { Method = method, Amount = order.PaidAmount, CreatedAt = now });
                        }
                    }
                }
                else if (order.Source != OrderSource.POS && order.PaymentMethod == PaymentMethod.Cash && order.Status != OrderStatus.Delivered)
                {
                    order.PaidAmount = 0;
                    order.Payments.Clear();
                }

                // Update Payment Status
                if (order.Source != OrderSource.POS && order.PaymentMethod == PaymentMethod.Cash && order.Status != OrderStatus.Delivered && order.PaidAmount <= 0.01m)
                {
                    order.PaymentStatus = PaymentStatus.Pending;
                }
                else if (order.PaidAmount >= order.TotalAmount - 0.01m) order.PaymentStatus = PaymentStatus.Paid;
                else if (order.PaidAmount > 0) order.PaymentStatus = PaymentStatus.PartiallyPaid;
                else order.PaymentStatus = PaymentStatus.Pending;

                // 5b. UPDATE DATE if provided (sync journal entries + receipt vouchers)
                if (dto.CreatedAt.HasValue)
                {
                    order.CreatedAt = dto.CreatedAt.Value;
                    // Note: journal entries are deleted and re-posted below, so we don't need to update them here
                    // Receipt vouchers date sync (if any exist — unlikely since they're created fresh)
                    var existingVouchers = await _db.ReceiptVouchers.Where(v => v.OrderId == order.Id).ToListAsync();
                    foreach (var v in existingVouchers)
                    {
                        v.VoucherDate = TimeHelper.GetEgyptBusinessDayDate(dto.CreatedAt.Value);
                        v.CreatedAt   = dto.CreatedAt.Value;
                    }
                }

                // 📝 DETAILED AUDIT TRAIL: Track all non-item modifications (Financials, Shipping, Address, Payment Method, Customer)
                if (Math.Abs(order.DeliveryFee - snapshotOldDeliveryFee) > 0.01m)
                {
                    diffLines.Add($"الشحن: من {snapshotOldDeliveryFee:G29} إلى {order.DeliveryFee:G29} ج.م");
                }

                if (Math.Abs(order.DiscountAmount - snapshotOldDiscount) > 0.01m)
                {
                    diffLines.Add($"الخصم: من {snapshotOldDiscount:G29} إلى {order.DiscountAmount:G29} ج.م");
                }

                if (Math.Abs(order.PrepaidDiscount - snapshotOldPrepaidDiscount) > 0.01m)
                {
                    diffLines.Add($"خصم الدفع الإلكتروني: من {snapshotOldPrepaidDiscount:G29} إلى {order.PrepaidDiscount:G29} ج.م");
                }

                if (Math.Abs(order.TotalAmount - snapshotOldTotal) > 0.01m)
                {
                    diffLines.Add($"إجمالي الفاتورة: من {snapshotOldTotal:N2} إلى {order.TotalAmount:N2} ج.م");
                }

                if (order.PaymentMethod != snapshotOldPaymentMethod)
                {
                    static string GetPmLabel(PaymentMethod m) => m switch
                    {
                        PaymentMethod.Cash => "كاش عند الاستلام",
                        PaymentMethod.CreditCard => "فيزا / بطاقة",
                        PaymentMethod.Vodafone => "فودافون كاش",
                        PaymentMethod.InstaPay => "إنستاباي",
                        PaymentMethod.Bank => "تحويل بنكي",
                        PaymentMethod.Credit => "آجل",
                        PaymentMethod.CustomerBalance => "رصيد العميل",
                        PaymentMethod.CostPrice => "سعر التكلفة",
                        _ => m.ToString()
                    };
                    diffLines.Add($"طريقة الدفع: من ({GetPmLabel(snapshotOldPaymentMethod)}) إلى ({GetPmLabel(order.PaymentMethod)})");
                }

                if (order.DeliveryAddress != null && !string.IsNullOrEmpty(snapshotOldCity) && order.DeliveryAddress.City != snapshotOldCity)
                {
                    diffLines.Add($"المحافظة: من ({snapshotOldCity}) إلى ({order.DeliveryAddress.City})");
                }

                if (dto.CustomerId.HasValue && dto.CustomerId.Value != snapshotOldCustomerId)
                {
                    diffLines.Add("تعديل العميل");
                }

                string editNote = diffLines.Any() 
                    ? "تعديل الفاتورة: " + string.Join(" | ", diffLines)
                    : "تحديث وحفظ بيانات الفاتورة";

                var updaterName = await ResolveUserNameAsync(updatedByUserId);
                order.UpdatedAt = now;
                order.StatusHistory.Add(new OrderStatusHistory 
                { 
                    Status = order.Status, 
                    Note = editNote, 
                    ChangedByUserId = updatedByUserId, 
                    ChangedByName = updaterName,
                    CreatedAt = now 
                });

                // 7. SYNC ACCOUNTING: Cleanly update sales/return/delivery entries in-place preserving original dates
                // 🛡️ PRESERVE manual ReceiptVouchers (e.g. RecordOrderPayment deposits) and SETTLE-* batch entries!
                var manualVoucherEntryIds = await _db.ReceiptVouchers
                    .AsNoTracking()
                    .Where(v => v.OrderId == order.Id && v.JournalEntryId.HasValue)
                    .Select(v => v.JournalEntryId!.Value)
                    .ToListAsync();

                var oldEntries = await _db.JournalEntries
                    .Where(e => (e.OrderId == order.Id || e.Reference == order.OrderNumber || (e.Reference != null && e.Reference.StartsWith(order.OrderNumber + "-")))
                             && !manualVoucherEntryIds.Contains(e.Id)
                             && (e.Reference == null || (!e.Reference.StartsWith("SETTLE-") && !e.Reference.Contains("-WH-RTN-") && !e.Reference.Contains("-RFD-"))))
                    .ToListAsync();

                DateTime? originalReturnDate = null;
                string? originalReturnRef = null;
                bool hadDeliveryTransfer = oldEntries.Any(e => e.Reference != null && e.Reference.StartsWith("DELV-CUST-"));

                if (oldEntries.Any())
                {
                    var oldReturn = oldEntries.FirstOrDefault(e => e.Type == JournalEntryType.SalesReturn);
                    if (oldReturn != null)
                    {
                        originalReturnDate = oldReturn.EntryDate;
                        originalReturnRef = oldReturn.Reference;
                    }

                    var entryIds = oldEntries.Select(e => e.Id).ToList();
                    var entryNumbers = oldEntries.Select(e => e.EntryNumber).ToList();

                    // 🛡️ REMOVE CHILD REVERSALS: Include any child reversal entries linked to these entries to prevent orphaned reversal lines
                    var childReversals = await _db.JournalEntries
                        .Where(e => (e.ReversalOfId.HasValue && entryIds.Contains(e.ReversalOfId.Value)) ||
                                    (e.Reference != null && entryNumbers.Contains(e.Reference) && e.Description != null && e.Description.Contains("عكس")))
                        .ToListAsync();

                    if (childReversals.Any())
                    {
                        var childRevIds = childReversals.Select(c => c.Id).ToList();
                        oldEntries.AddRange(childReversals.Where(c => !entryIds.Contains(c.Id)));
                        entryIds = oldEntries.Select(e => e.Id).ToList();

                        await _db.JournalEntries
                            .Where(e => e.ReversalOfId.HasValue && childRevIds.Contains(e.ReversalOfId.Value))
                            .ExecuteUpdateAsync(s => s.SetProperty(e => e.ReversalOfId, (int?)null));
                    }

                    // 🛡️ UNLINK ONLY vouchers whose entries are actually being deleted (manual RV entries were excluded above)
                    await _db.PaymentVouchers
                        .Where(v => v.JournalEntryId.HasValue && entryIds.Contains(v.JournalEntryId.Value))
                        .ExecuteUpdateAsync(s => s.SetProperty(v => v.JournalEntryId, (int?)null));

                    var lines = await _db.JournalLines.Where(l => entryIds.Contains(l.JournalEntryId)).ToListAsync();
                    _db.JournalLines.RemoveRange(lines);
                    _db.JournalEntries.RemoveRange(oldEntries);
                }

                // 💳 SYNC INSTALLMENT ON ORDER UPDATE
                bool isCreditOrderUpdated = (dto.PaymentMethod == PaymentMethod.Credit) || 
                                            (dto.Payments != null && dto.Payments.Any(p => p.Method == PaymentMethod.Credit)) || 
                                            (order.PaymentMethod == PaymentMethod.Credit);

                var existingInstallment = await _db.CustomerInstallments
                    .FirstOrDefaultAsync(i => i.OrderId == order.Id && i.Status != InstallmentStatus.Cancelled);

                if (isCreditOrderUpdated)
                {
                    decimal creditAmount = order.TotalAmount - order.PaidAmount;
                    if (creditAmount > 0)
                    {
                        if (existingInstallment != null)
                        {
                            existingInstallment.CustomerId = order.CustomerId;
                            existingInstallment.TotalAmount = creditAmount;
                            existingInstallment.UpdatedAt = now;
                        }
                        else
                        {
                            var installment = new CustomerInstallment
                            {
                                CustomerId = order.CustomerId,
                               OrderId = order.Id,
                                TotalAmount = creditAmount,
                                PaidAmount = 0,
                                DueDate = now.AddDays(30),
                                Note = $"قسط تلقائي للفاتورة رقم {order.OrderNumber} (Auto installment for order {order.OrderNumber})",
                                Status = InstallmentStatus.Pending,
                                CreatedAt = now
                            };
                            _db.CustomerInstallments.Add(installment);
                        }
                    }
                    else if (existingInstallment != null)
                    {
                        _db.CustomerInstallments.Remove(existingInstallment);
                    }
                }
                else if (existingInstallment != null)
                {
                    _db.CustomerInstallments.Remove(existingInstallment);
                }

                await _db.SaveChangesAsync();

                // POST NEW ACCOUNTING:
                // Always preserve the original order creation date/time (overrideDate: order.CreatedAt)
                // so that editing the order never shifts the sales journal entry to today.
                await _accounting.PostSalesOrderAsync(order, overrideDate: order.CreatedAt);
                if (order.PaidAmount > 0)
                {
                    await _accounting.PostOrderPaymentAsync(order, overrideDate: order.CreatedAt);
                }

                // 🔄 RE-POST DELIVERY TRANSFER (DELV-CUST) if the edited order was already Delivered with a courier
                if (order.Source != OrderSource.POS && (hadDeliveryTransfer || order.Status == OrderStatus.Delivered))
                {
                    await _accounting.PostSuccessfulDeliveryAccountingAsync(order);
                }

                // 🔄 SYNC SALES RETURNS: If order was partially or fully returned, re-post the sales return entry!
                if (order.Status == OrderStatus.Returned || order.Status == OrderStatus.PartiallyReturned || order.Items.Any(i => i.ReturnedQuantity > 0))
                {
                    bool isFullReturn = order.Status == OrderStatus.Returned || (order.Items.Any() && order.Items.All(i => i.Quantity == i.ReturnedQuantity));
                    var returnDate = originalReturnDate ?? order.StatusHistory
                        .Where(h => h.Status == OrderStatus.PartiallyReturned || h.Status == OrderStatus.Returned)
                        .OrderByDescending(h => h.CreatedAt)
                        .Select(h => (DateTime?)h.CreatedAt)
                        .FirstOrDefault() ?? now;

                    if (isFullReturn)
                    {
                        await _accounting.PostSalesReturnAsync(order, overrideDate: returnDate);
                    }
                    else
                    {
                        var returnedItems = order.Items.Where(i => i.ReturnedQuantity > 0).ToList();
                        if (returnedItems.Any())
                        {
                            var returnedOrderItems = new List<OrderItem>();
                            decimal refundAmount = 0;
                            var itemsTotal = order.Items.Sum(i => i.TotalPrice) > 0 ? order.Items.Sum(i => i.TotalPrice) : 1;
                            decimal netPaidForItems = Math.Max(0, order.TotalAmount - order.DeliveryFee);
                            decimal returnRatio = itemsTotal > 0 ? Math.Min(1m, netPaidForItems / itemsTotal) : 1m;

                            foreach (var line in returnedItems)
                            {
                                var itemTotalReturn = Math.Round((line.TotalPrice * ((decimal)line.ReturnedQuantity / line.Quantity)) * returnRatio, 2);
                                var itemVatReturn = Math.Round(line.ItemVatAmount * ((decimal)line.ReturnedQuantity / line.Quantity), 2);
                                refundAmount += itemTotalReturn;

                                returnedOrderItems.Add(new OrderItem
                                {
                                    ProductId = line.ProductId,
                                    ProductVariantId = line.ProductVariantId,
                                    ProductNameAr = line.ProductNameAr,
                                    Quantity = line.ReturnedQuantity,
                                    UnitPrice = line.UnitPrice,
                                    OriginalUnitPrice = line.OriginalUnitPrice > 0 ? line.OriginalUnitPrice : (line.UnitPrice > 0 ? line.UnitPrice : (line.Quantity > 0 ? line.TotalPrice / line.Quantity : 0)),
                                    HasTax = line.HasTax,
                                    VatRateApplied = line.VatRateApplied,
                                    TotalPrice = itemTotalReturn,
                                    ItemVatAmount = itemVatReturn,
                                    Product = line.Product
                                });
                            }

                            if (returnedOrderItems.Any())
                            {
                                await _accounting.PostPartialSalesReturnAsync(
                                    order,
                                    returnedOrderItems,
                                    refundAmount,
                                    refundAccountId: null,
                                    refundToStoreCredit: false,
                                    overrideReference: originalReturnRef ?? $"{order.OrderNumber}-RTN",
                                    overrideDate: returnDate
                                );
                            }
                        }
                    }
                }

                await tx.CommitAsync();
                var updatedDto = (await GetOrderByIdAsync(order.Id))!;
                if (order.Source != OrderSource.POS && updatedDto.PaidAmount > snapshotOldPaid + 0.01m)
                {
                    WhatsAppSecretHelper.EnqueueOrderPaymentWhatsAppAsync(
                        _scopeFactory,
                        _logger,
                        order.Id,
                        updatedDto.PaidAmount - snapshotOldPaid,
                        updatedDto.PaymentMethod);
                }
                return updatedDto;
            }
            catch (Exception ex)
            {
                await tx.RollbackAsync();
                _logger.LogError(ex, "UpdateOrderAsync failed for {OrderNo}", order.OrderNumber);
                throw new InvalidOperationException($"Error updating order {order.OrderNumber}: {ex.Message}. {(ex.InnerException != null ? "Inner: " + ex.InnerException.Message : "")}");
            }
        });

        return result;
    }

    [Queue("critical")]
    public async Task SendOrderNotificationsAsync(int orderId)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var notificationService = scope.ServiceProvider.GetRequiredService<INotificationService>();
        var emailService = scope.ServiceProvider.GetRequiredService<IEmailService>();
        var config = scope.ServiceProvider.GetRequiredService<IConfiguration>();

        var order = await db.Orders
            .Include(o => o.Customer)
            .Include(o => o.Items)
            .Include(o => o.DeliveryAddress)
            .Include(o => o.Branch)
            .FirstOrDefaultAsync(o => o.Id == orderId);
        if (order == null) return;

        // 1. App Notification
        if (order.Customer != null && !string.IsNullOrEmpty(order.Customer.AppUserId))
        {
            await notificationService.SendAsync(order.Customer.AppUserId, 
                $"✅ تم استلام طلبك #{order.OrderNumber}", $"✅ Order Received #{order.OrderNumber}",
                $"تم تسجيل طلبك رقم #{order.OrderNumber} بإجمالي {order.TotalAmount:N2} ج.م بنجاح وجارٍ مراجعته وتجهيزه.",
                $"Your order #{order.OrderNumber} totaling {order.TotalAmount:N2} EGP has been received and is being processed.",
                "CustomerOrder", order.Id);
        }

        // 1.5 Admin / Staff App Notification (Rich, clear, self-explanatory message)
        var isPos = order.Source == OrderSource.POS;
        var customerName = !string.IsNullOrWhiteSpace(order.Customer?.FullName)
            ? order.Customer.FullName.Trim()
            : (isPos ? "عميل نقدي" : "عميل المتجر");
        var customerNameEn = !string.IsNullOrWhiteSpace(order.Customer?.FullName)
            ? order.Customer.FullName.Trim()
            : (isPos ? "Walk-in Customer" : "Store Customer");

        var (paymentAr, paymentEn) = order.PaymentMethod switch
        {
            PaymentMethod.Cash => ("نقدي", "Cash"),
            PaymentMethod.CreditCard => ("بطاقة ائتمان", "Credit Card"),
            PaymentMethod.Vodafone => ("فودافون كاش", "Vodafone Cash"),
            PaymentMethod.InstaPay => ("إنستاباي", "InstaPay"),
            PaymentMethod.Credit => ("آجل", "Credit"),
            PaymentMethod.Bank => ("بنك / فيزا", "Bank / Card"),
            PaymentMethod.Mixed => ("دفع مختلط", "Split Payment"),
            PaymentMethod.CostPrice => ("بسعر التكلفة", "Cost Price"),
            PaymentMethod.CustomerBalance => ("رصيد العميل", "Customer Balance"),
            _ => ("نقدي", "Cash")
        };

        var totalQty = order.Items.Where(i => i.Quantity > 0).Sum(i => i.Quantity);
        if (totalQty <= 0) totalQty = order.Items.Count;

        string? salesPersonName = null;
        if (!string.IsNullOrWhiteSpace(order.SalesPersonId))
        {
            salesPersonName = await db.Users.AsNoTracking()
                .Where(u => u.Id == order.SalesPersonId)
                .Select(u => u.FullName)
                .FirstOrDefaultAsync();
        }

        var partsAr = new List<string>
        {
            $"العميل: {customerName}",
            $"الإجمالي: {order.TotalAmount:N2} ج.م ({paymentAr})"
        };
        var partsEn = new List<string>
        {
            $"Customer: {customerNameEn}",
            $"Total: {order.TotalAmount:N2} EGP ({paymentEn})"
        };

        if (order.PaymentMethod == PaymentMethod.Credit || order.PaymentStatus == PaymentStatus.PartiallyPaid)
        {
            var remainingAmt = Math.Max(0m, order.TotalAmount - order.PaidAmount);
            if (remainingAmt > 0.01m)
            {
                partsAr.Add($"المتبقي آجل: {remainingAmt:N2} ج.م");
                partsEn.Add($"Remaining: {remainingAmt:N2} EGP");
            }
        }

        if (totalQty > 0)
        {
            partsAr.Add($"الأصناف: {totalQty}");
            partsEn.Add($"Items: {totalQty}");
        }

        if (isPos)
        {
            if (!string.IsNullOrWhiteSpace(salesPersonName))
            {
                partsAr.Add($"الكاشير: {salesPersonName}");
                partsEn.Add($"Cashier: {salesPersonName}");
            }
            if (!string.IsNullOrWhiteSpace(order.Branch?.Name))
            {
                partsAr.Add($"الفرع: {order.Branch.Name}");
                partsEn.Add($"Branch: {order.Branch.Name}");
            }
        }
        else
        {
            var fulfillAr = order.FulfillmentType == FulfillmentType.Pickup ? "استلام من الفرع" : "توصيل";
            var fulfillEn = order.FulfillmentType == FulfillmentType.Pickup ? "Branch Pickup" : "Delivery";
            partsAr.Add(fulfillAr);
            partsEn.Add(fulfillEn);
        }

        var adminTitleAr = isPos
            ? $"🧾 فاتورة مبيعات جديدة #{order.OrderNumber}"
            : $"🛒 طلب جديد من المتجر #{order.OrderNumber}";
        var adminTitleEn = isPos
            ? $"🧾 New POS Invoice #{order.OrderNumber}"
            : $"🛒 New Online Order #{order.OrderNumber}";

        await notificationService.SendAsync(null,
            adminTitleAr, adminTitleEn,
            string.Join(" • ", partsAr),
            string.Join(" • ", partsEn),
            isPos ? "POSOrder" : "OnlineOrder", order.Id, branchId: order.BranchId);

        if (isPos && order.DiscountAmount > 0 && order.SubTotal > 0)
        {
            var discPct = Math.Round((order.DiscountAmount / order.SubTotal) * 100m, 1);
            if (discPct >= 15m)
            {
                await notificationService.SendAsync(null,
                    $"🚨 خصم استثنائي في الكاشير #{order.OrderNumber} ({discPct}%)",
                    $"🚨 High POS Discount #{order.OrderNumber} ({discPct}%)",
                    $"تم تطبيق خصم {order.DiscountAmount:N2} ج.م ({discPct}%) على الفاتورة #{order.OrderNumber} • الكاشير: {salesPersonName ?? "—"}",
                    $"Discount of {order.DiscountAmount:N2} EGP ({discPct}%) applied on #{order.OrderNumber} • Cashier: {salesPersonName ?? "—"}",
                    "Alert", order.Id, link: $"/admin/orders?viewId={order.Id}", branchId: order.BranchId);
            }
        }

        /*
        // 2. Admin Email Alert (Commented out to save email quota)
        try 
        {
            var storeSettingsForEmail = await db.StoreInfo.AsNoTracking().FirstOrDefaultAsync(s => s.StoreConfigId == 1);
            var configEmails = config["Backup:Email:To"] ?? storeSettingsForEmail?.StoreEmailAddr ?? "";
            var adminEmails = configEmails
                .Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(e => e.Trim())
                .Distinct()
                .ToList();
            
            if (adminEmails.Any())
            {
                var subject = $"🔔 طلب جديد: {order.OrderNumber}";
                var itemsHtml = string.Join("", order.Items.Select(i => $@"
                    <tr>
                        <td style='padding: 10px; border-bottom: 1px solid #eee; text-align: right;'>{i.ProductNameAr} {(string.IsNullOrEmpty(i.Size) ? "" : $"({i.Size})")} {(string.IsNullOrEmpty(i.Color) ? "" : $"[{i.Color}]")}</td>
                        <td style='padding: 10px; border-bottom: 1px solid #eee; text-align: center;'>{i.Quantity}</td>
                        <td style='padding: 10px; border-bottom: 1px solid #eee; text-align: left;'>{i.UnitPrice:N2} ج.م</td>
                    </tr>"));

                var addressHtml = "";
                if (order.FulfillmentType == FulfillmentType.Delivery && order.DeliveryAddress != null)
                {
                    addressHtml = $@"
                        <div style='background: #fff; border: 1px solid #eee; padding: 15px; border-radius: 8px; margin-bottom: 20px;'>
                            <h4 style='margin-top: 0; color: #0f3460;'>📍 عنوان التوصيل</h4>
                            <p style='margin: 5px 0;'>{order.DeliveryAddress.City}, {order.DeliveryAddress.District}</p>
                            <p style='margin: 5px 0;'>{order.DeliveryAddress.Street}, مبنى {order.DeliveryAddress.BuildingNo}</p>
                            {(string.IsNullOrEmpty(order.DeliveryAddress.Floor) ? "" : $"<p style='margin: 5px 0;'>الدور {order.DeliveryAddress.Floor}, شقة {order.DeliveryAddress.ApartmentNo}</p>")}
                        </div>";
                }

                var body = $@"
                    <div dir='rtl' style='font-family: Arial, sans-serif; background-color: #f6f9fc; padding: 20px;'>
                        <div style='max-width: 600px; margin: auto; background: white; border-radius: 12px; overflow: hidden; box-shadow: 0 4px 10px rgba(0,0,0,0.05);'>
                            <div style='background: #0f3460; color: white; padding: 25px; text-align: center;'>
                                <h2 style='margin: 0;'>طلب جديد من المتجر 🆕</h2>
                                <p style='margin: 10px 0 0; opacity: 0.8;'>رقم الطلب: {order.OrderNumber}</p>
                            </div>

                            <div style='padding: 25px;'>
                                <div style='display: flex; justify-content: space-between; margin-bottom: 20px;'>
                                    <div>
                                        <h4 style='margin: 0 0 5px; color: #666;'>العميل</h4>
                                        <p style='margin: 0; font-weight: bold;'>{order.Customer?.FullName ?? "عميل خارجي"}</p>
                                        <p style='margin: 3px 0; color: #888;'>{order.Customer?.Phone ?? ""}</p>
                                    </div>
                                    <div style='text-align: left;'>
                                        <h4 style='margin: 0 0 5px; color: #666;'>التفاصيل</h4>
                                        <p style='margin: 0; font-size: 13px;'><b>المصدر:</b> {order.Source}</p>
                                        <p style='margin: 3px 0; font-size: 13px;'><b>النوع:</b> {order.FulfillmentType}</p>
                                        <p style='margin: 3px 0; font-size: 13px;'><b>الدفع:</b> {order.PaymentMethod} ({order.PaymentStatus})</p>
                                        <p style='margin: 3px 0; font-size: 13px;'><b>التاريخ:</b> {order.CreatedAt:yyyy-MM-dd}</p>
                                    </div>
                                </div>

                                {(string.IsNullOrEmpty(order.CustomerNotes) ? "" : $@"
                                <div style='background: #fff8e1; border: 1px solid #ffe082; padding: 15px; border-radius: 8px; margin-bottom: 20px;'>
                                    <h4 style='margin-top: 0; color: #f57f17; font-size: 14px;'>📝 ملاحظات العميل</h4>
                                    <p style='margin: 5px 0; font-size: 14px;'>{order.CustomerNotes}</p>
                                </div>")}

                                {addressHtml}

                                <table style='width: 100%; border-collapse: collapse; margin-bottom: 20px;'>
                                    <thead>
                                        <tr style='background: #f8f9fa;'>
                                            <th style='padding: 12px 10px; text-align: right; font-size: 13px;'>المنتج</th>
                                            <th style='padding: 12px 10px; text-align: center; font-size: 13px;'>الكمية</th>
                                            <th style='padding: 12px 10px; text-align: left; font-size: 13px;'>السعر</th>
                                        </tr>
                                    </thead>
                                    <tbody>
                                        {itemsHtml}
                                    </tbody>
                                </table>

                                <div style='background: #f8f9fa; padding: 15px; border-radius: 8px;'>
                                    <div style='display: flex; justify-content: space-between; margin-bottom: 8px;'>
                                        <span>المجموع الفرعي:</span>
                                        <span>{order.SubTotal:N2} ج.م</span>
                                    </div>
                                    {(order.DeliveryFee > 0 ? $@"<div style='display: flex; justify-content: space-between; margin-bottom: 8px;'>
                                        <span>مصاريف الشحن:</span>
                                        <span>{order.DeliveryFee:N2} ج.م</span>
                                    </div>" : "")}
                                    {(order.DiscountAmount + order.TemporalDiscount > 0 ? $@"<div style='display: flex; justify-content: space-between; margin-bottom: 8px; color: #e94560;'>
                                        <span>إجمالي الخصم:</span>
                                        <span>-{(order.DiscountAmount + order.TemporalDiscount):N2} ج.م</span>
                                    </div>" : "")}
                                    <div style='display: flex; justify-content: space-between; margin-top: 10px; padding-top: 10px; border-top: 2px solid #eee; font-size: 18px; font-weight: bold; color: #0f3460;'>
                                        <span>الإجمالي:</span>
                                        <span>{order.TotalAmount:N2} ج.م</span>
                                    </div>
                                </div>

                                <div style='margin-top: 30px; text-align: center;'>
                                    <a href='https://sportive-sportwear.com/admin/orders?search={order.OrderNumber}&viewId={order.Id}' 
                                       style='display: inline-block; background: #0f3460; color: white; padding: 14px 35px; text-decoration: none; border-radius: 10px; font-weight: bold; font-size: 16px;'>
                                       إدارة الطلب في لوحة التحكم
                                    </a>
                                </div>
                            </div>
                            
                            <div style='background: #f1f4f7; padding: 15px; text-align: center; font-size: 12px; color: #888;'>
                                هذا الإيميل مرسل آلياً من نظام Sportive.
                            </div>
                        </div>
                    </div>";

                foreach (var email in adminEmails)
                {
                    await emailService.SendEmailAsync(email.Trim(), subject, body);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to send admin notification for order {OrderNo}", order.OrderNumber);
        }
        */

        // 3. Automated WhatsApp via Gateway
        try
        {
            // Do NOT send online shipping/confirmation messages for in-store POS orders!
            // POS sales already send the electronic invoice receipt via POS cashier flow.
            if (order.Source == OrderSource.POS)
            {
                return;
            }

            var storeSettings = await db.StoreInfo.AsNoTracking().FirstOrDefaultAsync(s => s.StoreConfigId == 1);
            var storeCountry = CountryPricingHelper.ResolveTenantCountry(storeSettings);
            var customerPhone = order.Customer != null
                ? PhoneNumberHelper.ResolveCustomerWhatsAppPhone(order.Customer.Phone, order.Customer.SecondaryPhone, storeCountry)
                : string.Empty;

            if (!string.IsNullOrEmpty(customerPhone))
            {
                var waMeService = scope.ServiceProvider.GetRequiredService<IWaMeService>();
                var waApiService = scope.ServiceProvider.GetRequiredService<IWhatsAppApiService>();

                var waMeResult = waMeService.OrderConfirmation(order);
                if (!string.IsNullOrEmpty(waMeResult.FullMessage))
                {
                    await waApiService.SendWhatsAppMessageAsync(
                        customerPhone, 
                        waMeResult.FullMessage, 
                        false);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to auto-send WhatsApp for order {OrderNo}", order.OrderNumber);
        }
    }

    private async Task<string?> ResolveUserNameAsync(string? userId)
    {
        if (string.IsNullOrWhiteSpace(userId)) return null;
        if (userId.Equals("system", StringComparison.OrdinalIgnoreCase) || userId.Equals("system-fix", StringComparison.OrdinalIgnoreCase))
            return "النظام";
        if (userId.Equals("BostaWebhook", StringComparison.OrdinalIgnoreCase))
            return "شركة الشحن (بوسطة)";

        if (int.TryParse(userId, out var empId))
        {
            var emp = await _db.Employees.AsNoTracking().FirstOrDefaultAsync(e => e.Id == empId);
            if (emp != null) return emp.Name;
        }

        var user = await _db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == userId);
        if (user != null) return user.FullName;

        var empByUser = await _db.Employees.AsNoTracking().FirstOrDefaultAsync(e => e.AppUserId == userId);
        if (empByUser != null) return empByUser.Name;

        var auditName = await _db.AuditLogs.AsNoTracking()
            .Where(a => a.UserId == userId && !string.IsNullOrEmpty(a.UserName))
            .OrderByDescending(a => a.CreatedAt)
            .Select(a => a.UserName)
            .FirstOrDefaultAsync();

        return auditName;
    }

    private static string GetArabicStatusName(OrderStatus status) => status switch
    {
        OrderStatus.Pending => "جديد / في الانتظار",
        OrderStatus.Confirmed => "مؤكد",
        OrderStatus.Processing => "جاري التجهيز",
        OrderStatus.ReadyForPickup => "جاهز للاستلام",
        OrderStatus.OutForDelivery => "خرج للتوصيل",
        OrderStatus.Delivered => "تم التوصيل",
        OrderStatus.Cancelled => "ملغي",
        OrderStatus.Returned => "مرتجع كامل",
        OrderStatus.PartiallyReturned => "مرتجع جزئي",
        OrderStatus.ReturnInShipping => "مرتجع لدى شركة الشحن",
        OrderStatus.CourierCompensated => "تعويض / مشكلة شحن",
        _ => status.ToString()
    };

    private static bool IsValidStatusTransition(OrderStatus from, OrderStatus to, FulfillmentType fulfillmentType, string updatedByUserId)
    {
        if (from == to) return true;
        bool isPickup = fulfillmentType == FulfillmentType.Pickup;
        bool isWebhook = string.Equals(updatedByUserId, "BostaWebhook", StringComparison.OrdinalIgnoreCase);

        // Automated carrier webhooks reflect real-world courier events and may skip manual intermediate steps
        if (isWebhook && to is OrderStatus.OutForDelivery or OrderStatus.Delivered or OrderStatus.ReturnInShipping or OrderStatus.Returned or OrderStatus.Cancelled)
        {
            return from != OrderStatus.CourierCompensated;
        }

        return from switch
        {
            OrderStatus.Pending => to is OrderStatus.Confirmed or OrderStatus.Processing or OrderStatus.Delivered or OrderStatus.Cancelled
                || (isPickup && to == OrderStatus.ReadyForPickup)
                || (!isPickup && to == OrderStatus.OutForDelivery),
            OrderStatus.Confirmed => to is OrderStatus.Pending or OrderStatus.Processing or OrderStatus.Delivered or OrderStatus.Cancelled
                || (isPickup && to == OrderStatus.ReadyForPickup)
                || (!isPickup && to == OrderStatus.OutForDelivery),
            OrderStatus.Processing => to is OrderStatus.Pending or OrderStatus.Confirmed or OrderStatus.Delivered or OrderStatus.Cancelled
                || (isPickup && to == OrderStatus.ReadyForPickup)
                || (!isPickup && to == OrderStatus.OutForDelivery),
            OrderStatus.ReadyForPickup => to is OrderStatus.Confirmed or OrderStatus.Processing or OrderStatus.Delivered or OrderStatus.Cancelled,
            OrderStatus.OutForDelivery => to is OrderStatus.Confirmed or OrderStatus.Processing or OrderStatus.Delivered or OrderStatus.ReturnInShipping or OrderStatus.Returned or OrderStatus.Cancelled,
            OrderStatus.Delivered => to is OrderStatus.OutForDelivery or OrderStatus.ReadyForPickup or OrderStatus.ReturnInShipping or OrderStatus.Returned or OrderStatus.PartiallyReturned,
            OrderStatus.ReturnInShipping => to is OrderStatus.Returned or OrderStatus.PartiallyReturned or OrderStatus.OutForDelivery or OrderStatus.Delivered
                || (isWebhook && to == OrderStatus.Delivered),
            OrderStatus.PartiallyReturned => to is OrderStatus.ReturnInShipping or OrderStatus.Returned or OrderStatus.Delivered,
            OrderStatus.Returned => to is OrderStatus.ReturnInShipping or OrderStatus.PartiallyReturned or OrderStatus.Delivered,
            OrderStatus.Cancelled => to is OrderStatus.Pending or OrderStatus.Confirmed,
            OrderStatus.CourierCompensated => to is OrderStatus.ReturnInShipping,
            _ => true
        };
    }

    public async Task<OrderDetailDto> UpdateOrderStatusAsync(int orderId, UpdateOrderStatusDto dto, string updatedByUserId)
    {
        var orderLock = _orderStatusLocks.GetOrAdd(orderId, _ => new SemaphoreSlim(1, 1));
        await orderLock.WaitAsync();
        try
        {
            var order = await _db.Orders.Include(o => o.StatusHistory).Include(o => o.Payments).FirstOrDefaultAsync(o => o.Id == orderId);
            if (order == null) throw new KeyNotFoundException("Order not found.");

            var incomingNote = string.IsNullOrWhiteSpace(dto.Note) ? null : dto.Note.Trim();
            var oldStatus = order.Status;
            var statusUpdatedAt = TimeHelper.GetEgyptTime();

            // Prevent duplicate same-status updates & duplicate history rows (double-click, auto-print retries, concurrent webhook)
            if (oldStatus == dto.Status)
            {
                if (incomingNote == null)
                {
                    return (await GetOrderByIdAsync(orderId))!;
                }

                var latestHistory = order.StatusHistory
                    .OrderByDescending(h => h.CreatedAt)
                    .ThenByDescending(h => h.Id)
                    .FirstOrDefault();

                if (latestHistory != null &&
                    latestHistory.Status == dto.Status &&
                    string.Equals(latestHistory.Note?.Trim(), incomingNote, StringComparison.Ordinal) &&
                    Math.Abs((statusUpdatedAt - latestHistory.CreatedAt).TotalSeconds) <= 120)
                {
                    return (await GetOrderByIdAsync(orderId))!;
                }
            }

            if (oldStatus != dto.Status && !IsValidStatusTransition(oldStatus, dto.Status, order.FulfillmentType, updatedByUserId))
            {
                throw new InvalidOperationException(
                    $"لا يمكن تغيير حالة الطلب من \"{GetArabicStatusName(oldStatus)}\" إلى \"{GetArabicStatusName(dto.Status)}\" لأن هذا الانتقال غير مسموح في مسار الطلب.");
            }

            order.Status = dto.Status;
            order.UpdatedAt = statusUpdatedAt;
            var statusUpdaterId = dto.PerformedByEmployeeId?.ToString() ?? updatedByUserId;
            var statusUpdaterName = await ResolveUserNameAsync(statusUpdaterId);
            var statusHistoryEntry = new OrderStatusHistory {
                Status = dto.Status,
                Note = incomingNote,
                ChangedByUserId = statusUpdaterId,
                ChangedByName = statusUpdaterName,
                CreatedAt = statusUpdatedAt
            };
            order.StatusHistory.Add(statusHistoryEntry);

            // Add cancellation/return reason to AdminNotes so it appears in list views
            if ((dto.Status == OrderStatus.Cancelled || dto.Status == OrderStatus.Returned || dto.Status == OrderStatus.PartiallyReturned) && !string.IsNullOrWhiteSpace(incomingNote))
            {
                if (string.IsNullOrWhiteSpace(order.AdminNotes))
                    order.AdminNotes = incomingNote;
                else if (!order.AdminNotes.Contains(incomingNote))
                    order.AdminNotes = $"{order.AdminNotes} | {incomingNote}";
            }

            // If only logging a new manual note while staying on the same status, persist history and return without re-running transition side effects
            if (oldStatus == dto.Status)
            {
                await _db.SaveChangesAsync();
                return (await GetOrderByIdAsync(orderId))!;
            }

        // 💡 AUTO-FLOW: For Non-POS orders, Digital Payments (Vodafone, InstaPay, Visa, Bank) are paid upon Confirmation. Cash is paid ONLY upon Delivery.
        // Preserve PartiallyPaid deposits without overwriting PaidAmount to full TotalAmount.
        if (order.Source != OrderSource.POS && dto.Status == OrderStatus.Confirmed &&
            order.PaymentStatus != PaymentStatus.PartiallyPaid && order.PaidAmount <= 0.01m)
        {
            if (order.PaymentMethod == PaymentMethod.Vodafone || 
                order.PaymentMethod == PaymentMethod.InstaPay || 
                order.PaymentMethod == PaymentMethod.CreditCard ||
                order.PaymentMethod == PaymentMethod.Bank)
            {
                order.PaymentStatus = PaymentStatus.Paid;
                order.PaidAmount = order.TotalAmount;
                if (!order.Payments.Any(p => p.Method == order.PaymentMethod))
                {
                    order.Payments.Add(new OrderPayment { Method = order.PaymentMethod, Amount = order.TotalAmount, CreatedAt = TimeHelper.GetEgyptTime() });
                }
            }
        }

        if (dto.Status == OrderStatus.Delivered)
        {
            order.ActualDeliveryDate = TimeHelper.GetEgyptTime();

            // 🚀 Real-time Delivery Transfer Entry: Transfer remaining receivable from Customer to Shipping Company (Bosta)
            // MUST run BEFORE updating PaidAmount to TotalAmount so partially paid orders (e.g. deposit via InstaPay + COD remainder)
            // accurately transfer ONLY (TotalAmount - PaidAmount) to the courier!
            try
            {
                await _accounting.PostSuccessfulDeliveryAccountingAsync(order);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[Accounting] Failed to post delivery accounting for order #{OrderNumber}", order.OrderNumber);
            }

            // For Website/Admin digital payments already fully Paid at Confirmed stage, nothing to change.
            // For Cash orders OR PartiallyPaid orders (deposit + COD remainder collected on delivery): mark fully Paid now!
            bool isFullyPrepaidDigital = order.Source != OrderSource.POS &&
                order.PaymentStatus == PaymentStatus.Paid &&
                order.PaidAmount >= order.TotalAmount - 0.01m &&
                (order.PaymentMethod == PaymentMethod.Vodafone ||
                 order.PaymentMethod == PaymentMethod.InstaPay ||
                 order.PaymentMethod == PaymentMethod.CreditCard ||
                 order.PaymentMethod == PaymentMethod.Bank);

            if (!isFullyPrepaidDigital && order.PaymentMethod != PaymentMethod.Credit)
            {
                decimal remainingToCollect = Math.Max(0m, Math.Round(order.TotalAmount - order.PaidAmount, 2));
                order.PaymentStatus = PaymentStatus.Paid;
                order.PaidAmount = order.TotalAmount;
                if (remainingToCollect > 0.01m && !order.Payments.Any(p => p.Method == PaymentMethod.Cash && Math.Abs(p.Amount - remainingToCollect) < 0.01m))
                {
                    order.Payments.Add(new OrderPayment
                    {
                        Method = order.PaymentMethod == PaymentMethod.Cash || order.PaymentMethod == PaymentMethod.Mixed ? PaymentMethod.Cash : order.PaymentMethod,
                        Amount = remainingToCollect,
                        CreatedAt = TimeHelper.GetEgyptTime()
                    });
                }
            }
            
            // ✅ Evaluate customer category after delivery
            await _customerService.EvaluateCustomerCategoryAsync(order.CustomerId);

            // Notification on Delivery & auto-close WhatsApp follow-up stage ('ordered' -> 'resolved')
            _ = Task.Run(async () => {
                using var scope = _scopeFactory.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var notificationService = scope.ServiceProvider.GetRequiredService<INotificationService>();
                var cust = await db.Customers.FindAsync(order.CustomerId);
                if (cust != null)
                {
                    await WhatsAppSecretHelper.TryTransitionChatStatusTagAsync(db, cust.Phone, "ordered", "resolved");
                    if (!string.IsNullOrEmpty(cust.AppUserId))
                    {
                        await notificationService.SendAsync(cust.AppUserId,
                           $"🎉 تم توصيل طلبك #{order.OrderNumber}", $"🎉 Order Delivered #{order.OrderNumber}",
                           $"تم تسليم طلبك رقم #{order.OrderNumber} بنجاح. يسعدنا تقييمك وتجربتك معنا!",
                           $"Your order #{order.OrderNumber} has been delivered successfully. We'd love your feedback!",
                           "CustomerOrder", order.Id);
                    }
                }
            });
        }

        if (dto.Status == OrderStatus.Returned)
        {
            var orderWithItems = await _db.Orders.Include(o => o.Items).FirstAsync(o => o.Id == orderId);
            
            // Check ANY return requests for this order
            var returnRequests = await _db.ReturnExchangeRequests
                .Include(r => r.Items)
                .Where(r => r.OrderId == orderId && r.Type == ReturnExchangeType.Return && r.Status != ReturnExchangeStatus.Rejected && r.Status != ReturnExchangeStatus.Cancelled)
                .ToListAsync();

            bool isPartialReturn = false;
            if (returnRequests.Any())
            {
                var requestedItemQtys = returnRequests
                    .SelectMany(r => r.Items)
                    .GroupBy(i => i.OrderItemId)
                    .ToDictionary(g => g.Key, g => g.Sum(i => i.Quantity));

                // If any order item is not requested or requested less than full quantity, it's a PARTIAL return
                isPartialReturn = orderWithItems.Items.Any(i => !requestedItemQtys.ContainsKey(i.Id) || requestedItemQtys[i.Id] < i.Quantity);

                if (isPartialReturn)
                {
                    // Update ONLY the items that were actually returned
                    foreach (var it in orderWithItems.Items)
                    {
                        if (requestedItemQtys.TryGetValue(it.Id, out int retQty))
                        {
                            it.ReturnedQuantity = Math.Min(it.Quantity, Math.Max(it.ReturnedQuantity, retQty));
                        }
                    }

                    // DO NOT allow changing status to Returned (full return) if it's a partial return!
                    order.Status = OrderStatus.PartiallyReturned;
                    dto = dto with { Status = OrderStatus.PartiallyReturned };
                    statusHistoryEntry.Status = OrderStatus.PartiallyReturned;
                    if (string.IsNullOrWhiteSpace(statusHistoryEntry.Note))
                    {
                        statusHistoryEntry.Note = "تحديث تلقائي: الإبقاء على (مرتجع جزئي) لوجود أصناف غير مسترجعة";
                    }

                    // Close active return requests as partial
                    foreach (var req in returnRequests.Where(r => r.Status == ReturnExchangeStatus.Pending || r.Status == ReturnExchangeStatus.Approved))
                    {
                        req.Status = ReturnExchangeStatus.ReceivedAtWarehouse;
                        req.ReceivedAtWarehouseAt = TimeHelper.GetEgyptTime();
                        req.AdminNotes = (string.IsNullOrEmpty(req.AdminNotes) ? "" : req.AdminNotes + " | ") + "تم تأكيد إغلاق واستلام طلب الاسترجاع الجزئي بالمخزن";
                    }
                }
            }

            if (!isPartialReturn)
            {
                foreach (var it in orderWithItems.Items) it.ReturnedQuantity = it.Quantity;

                var pendingReturnRequests = returnRequests
                    .Where(r => r.Status == ReturnExchangeStatus.Pending || r.Status == ReturnExchangeStatus.Approved)
                    .ToList();

                foreach (var req in pendingReturnRequests)
                {
                    req.Status = ReturnExchangeStatus.ReceivedAtWarehouse;
                    req.ReceivedAtWarehouseAt = TimeHelper.GetEgyptTime();
                    req.AdminNotes = (string.IsNullOrEmpty(req.AdminNotes) ? "" : req.AdminNotes + " | ") + "تم تأكيد إغلاق واستلام طلب الاسترجاع بالمخزن لتحويل الفاتورة إلى مرتجع كامل";
                }
            }
        }
        else if (dto.Status == OrderStatus.Cancelled)
        {
            var pendingReturnRequests = await _db.ReturnExchangeRequests
                .Where(r => r.OrderId == orderId && (r.Status == ReturnExchangeStatus.Pending || r.Status == ReturnExchangeStatus.Approved))
                .ToListAsync();

            foreach (var req in pendingReturnRequests)
            {
                req.Status = ReturnExchangeStatus.Cancelled;
                req.AdminNotes = (string.IsNullOrEmpty(req.AdminNotes) ? "" : req.AdminNotes + " | ") + "تم إلغاء طلب المرتجع/الاستبدال تلقائياً لإلغاء الفاتورة بالكامل";
            }
        }
        else if (dto.Status == OrderStatus.PartiallyReturned)
        {
            var orderWithItems = await _db.Orders.Include(o => o.Items).FirstAsync(o => o.Id == orderId);
            decimal returnedVal = orderWithItems.Items.Sum(i => i.UnitPrice * i.ReturnedQuantity);
            if (order.PaymentMethod != PaymentMethod.Credit)
            {
                order.PaidAmount = Math.Max(0, order.TotalAmount - returnedVal);
                order.PaymentStatus = PaymentStatus.Paid;
            }

            // Check if there is an associated return request or note indicating damage
            var returnReq = await _db.ReturnExchangeRequests.FirstOrDefaultAsync(r => r.OrderId == orderId);
            bool isDamaged = returnReq?.Reason?.Contains("تالف", StringComparison.OrdinalIgnoreCase) == true || 
                            returnReq?.Reason?.Contains("damaged", StringComparison.OrdinalIgnoreCase) == true || 
                            dto.Note?.Contains("تالف", StringComparison.OrdinalIgnoreCase) == true || 
                            dto.Note?.Contains("damaged", StringComparison.OrdinalIgnoreCase) == true;

            var existingReturnMovements = await _db.InventoryMovements
                .Where(m => m.Reference == order.OrderNumber && m.Type == InventoryMovementType.ReturnIn)
                .ToListAsync();

            foreach (var item in orderWithItems.Items.Where(i => i.ReturnedQuantity > 0))
            {
                int alreadyRestockedQty = existingReturnMovements
                    .Where(m => m.ProductId == item.ProductId && m.ProductVariantId == item.ProductVariantId)
                    .Sum(m => m.Quantity);

                int qtyToRestock = item.ReturnedQuantity - alreadyRestockedQty;
                if (qtyToRestock > 0)
                {
                    await _inventory.LogMovementAsync(
                        InventoryMovementType.ReturnIn,
                        qtyToRestock, item.ProductId, item.ProductVariantId, 
                        order.OrderNumber, 
                        $"مرتجع جزئي بالمخزن", updatedByUserId,
                        0, // unitCost fallback
                        order.Source,
                        autoSave: false,
                        warehouseId: order.WarehouseId,
                        isDamaged: isDamaged
                    );
                    if (order.Source == OrderSource.Website && !isDamaged && item.ProductVariantId.HasValue)
                    {
                        await AdjustWebsiteQuotaAsync(item.ProductVariantId.Value, qtyToRestock);
                    }
                }
            }
        }

        // 🔄 REVERT FROM DELIVERED: If order status changes FROM Delivered to ANY internal non-delivered status (e.g. OutForDelivery, Processing, Pending)
        if (oldStatus == OrderStatus.Delivered && dto.Status != OrderStatus.Delivered && dto.Status != OrderStatus.PartiallyReturned && dto.Status != OrderStatus.Returned)
        {
            if (dto.Status != OrderStatus.ReturnInShipping)
            {
                order.ActualDeliveryDate = null;
            }

            bool isDigitalPrepaid = order.Source != OrderSource.POS &&
                (order.PaymentMethod == PaymentMethod.Vodafone ||
                 order.PaymentMethod == PaymentMethod.InstaPay ||
                 order.PaymentMethod == PaymentMethod.CreditCard ||
                 order.PaymentMethod == PaymentMethod.Bank);

            // For Cash / COD orders: Reset payment status & paid amount to unpaid / pending
            if (!isDigitalPrepaid && order.PaymentMethod != PaymentMethod.Credit)
            {
                order.PaymentStatus = PaymentStatus.Pending;
                order.PaidAmount = 0;
                
                var existingPayments = await _db.OrderPayments.Where(p => p.OrderId == order.Id).ToListAsync();
                if (existingPayments.Any())
                {
                    _db.OrderPayments.RemoveRange(existingPayments);
                }
            }

            // Remove/Void any auto-created Receipt Voucher Journal Entry for this order (-PMT)
            var pmtEntries = await _db.JournalEntries
                .Include(e => e.Lines)
                .Where(e => e.OrderId == order.Id && 
                           (e.Type == JournalEntryType.ReceiptVoucher || 
                            (e.Reference != null && e.Reference.StartsWith(order.OrderNumber + "-PMT"))))
                .ToListAsync();

            if (pmtEntries.Any())
            {
                _db.JournalLines.RemoveRange(pmtEntries.SelectMany(e => e.Lines));
                _db.JournalEntries.RemoveRange(pmtEntries);
                _logger.LogInformation("[Accounting] Removed {Count} ReceiptVoucher entries for order {Ref} on status revert from Delivered to {NewStatus}.", pmtEntries.Count, order.OrderNumber, dto.Status);
            }

            // Remove/Void any delivery transfer Journal Entry for this order (DELV-CUST-)
            var delvEntries = await _db.JournalEntries
                .Include(e => e.Lines)
                .Where(e => (e.OrderId == order.Id || e.Reference == $"DELV-CUST-{order.OrderNumber}") && 
                            e.Reference != null && e.Reference.StartsWith("DELV-CUST-"))
                .ToListAsync();

            if (delvEntries.Any())
            {
                _db.JournalLines.RemoveRange(delvEntries.SelectMany(e => e.Lines));
                _db.JournalEntries.RemoveRange(delvEntries);
                _logger.LogInformation("[Accounting] Removed {Count} delivery transfer entries for order {Ref} on status revert from Delivered.", delvEntries.Count, order.OrderNumber);
            }

            // Remove linked ReceiptVouchers entity if any
            var linkedRVs = await _db.ReceiptVouchers.Where(v => v.OrderId == order.Id).ToListAsync();
            if (linkedRVs.Any())
            {
                _db.ReceiptVouchers.RemoveRange(linkedRVs);
            }
        }

        // ✅ REVERT: If reverting FROM Returned/Cancelled/PartiallyReturned/ReturnInShipping
        // OR if transitioning to an active status (Pending / Confirmed / etc.)
        bool wasReturnOrCancelled = oldStatus == OrderStatus.Returned || 
                                    oldStatus == OrderStatus.Cancelled || 
                                    oldStatus == OrderStatus.PartiallyReturned || 
                                    oldStatus == OrderStatus.ReturnInShipping;

        bool isNewStatusActive = dto.Status != OrderStatus.Returned && 
                                 dto.Status != OrderStatus.Cancelled && 
                                 dto.Status != OrderStatus.PartiallyReturned && 
                                 dto.Status != OrderStatus.ReturnInShipping;

        if (isNewStatusActive && (wasReturnOrCancelled || dto.Status == OrderStatus.Pending || dto.Status == OrderStatus.Confirmed))
        {
            // 🔄 Revert loyalty reversals if order was previously Returned or Cancelled
            if (order.CustomerId > 0 && (oldStatus == OrderStatus.Returned || oldStatus == OrderStatus.Cancelled))
            {
                try
                {
                    await _loyaltyService.ProcessOrderReactivateAsync(order.Id, order.CustomerId, order.OrderNumber);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Error reactivating loyalty points on order {OrderId}", order.Id);
                }
            }

            // 🔄 Cancel any pending or approved return requests linked to this order so it disappears from ReturnInShipping
            var activeReturnRequests = await _db.ReturnExchangeRequests
                .Where(r => r.OrderId == order.Id && (r.Status == ReturnExchangeStatus.Pending || r.Status == ReturnExchangeStatus.Approved))
                .ToListAsync();

            if (activeReturnRequests.Any())
            {
                foreach (var req in activeReturnRequests)
                {
                    req.Status = ReturnExchangeStatus.Cancelled;
                    req.AdminNotes = (string.IsNullOrEmpty(req.AdminNotes) ? "" : req.AdminNotes + " | ") + 
                        $"تم إلغاء طلب المرتجع تلقائياً لتغيير حالة الطلب من {oldStatus} إلى {dto.Status}";
                }
                _logger.LogInformation("[Orders] Cancelled {Count} return requests for order {Ref} on status change to {Status}.", activeReturnRequests.Count, order.OrderNumber, dto.Status);
            }

            // 1️⃣ Remove SalesReturn journal entries for this order
            var returnEntries = await _db.JournalEntries
                .Include(e => e.Lines)
                .Where(e => e.Type == JournalEntryType.SalesReturn && 
                            (e.OrderId == order.Id || (e.Reference != null && e.Reference.StartsWith(order.OrderNumber))))
                .ToListAsync();

            if (returnEntries.Any())
            {
                var now = TimeHelper.GetEgyptTime();
                
                bool isAdminOrSuperAdmin = false;
                if (!string.IsNullOrEmpty(updatedByUserId))
                {
                    var adminRoleIds = await _db.Roles.Where(r => r.Name == AppRoles.Admin || r.Name == AppRoles.SuperAdmin).Select(r => r.Id).ToListAsync();
                    isAdminOrSuperAdmin = await _db.UserRoles.AnyAsync(ur => ur.UserId == updatedByUserId && adminRoleIds.Contains(ur.RoleId));
                }

                var isSameBusinessDay = isAdminOrSuperAdmin || returnEntries.All(e => TimeHelper.GetEgyptBusinessDayDate(e.CreatedAt) == TimeHelper.GetEgyptBusinessDayDate(now));

                if (isSameBusinessDay)
                {
                    _db.JournalLines.RemoveRange(returnEntries.SelectMany(e => e.Lines));
                    _db.JournalEntries.RemoveRange(returnEntries);
                    _logger.LogInformation("[Accounting] Voided {Count} SalesReturn entries for order {Ref} on status revert.", returnEntries.Count, order.OrderNumber);
                }
                else
                {
                    var entriesToReverse = returnEntries.Where(e => e.Status != JournalEntryStatus.Reversed).ToList();
                    foreach (var e in entriesToReverse)
                    {
                        await _accounting.ReverseEntryAsync(e.Id, $"إلغاء المرتجع للفاتورة رقم {order.OrderNumber}");
                    }
                    _logger.LogInformation("[Accounting] Reversed {Count} SalesReturn entries for order {Ref} on status revert.", returnEntries.Count, order.OrderNumber);
                }
            }

            // 1️⃣.b If reverting FROM Cancelled: remove cancellation reversal entries and restore original sales entry
            if (oldStatus == OrderStatus.Cancelled)
            {
                var salesEntries = await _db.JournalEntries
                    .Include(e => e.Lines)
                    .Where(e => (e.OrderId == order.Id || e.Reference == order.OrderNumber) &&
                                (e.Type == JournalEntryType.SalesInvoice || e.Type == JournalEntryType.Sales))
                    .ToListAsync();

                var salesEntryIds = salesEntries.Select(e => e.Id).ToList();

                var reversalEntries = await _db.JournalEntries
                    .Include(e => e.Lines)
                    .Where(e => (e.ReversalOfId.HasValue && salesEntryIds.Contains(e.ReversalOfId.Value)) ||
                                (e.Reference != null && salesEntries.Select(s => s.EntryNumber).Contains(e.Reference) && e.Description != null && e.Description.Contains("عكس")) ||
                                (e.OrderId == order.Id && e.Description != null && e.Description.Contains("عكس") && e.Description.Contains(order.OrderNumber)))
                    .ToListAsync();

                if (reversalEntries.Any())
                {
                    var revIds = reversalEntries.Select(r => r.Id).ToList();
                    await _db.JournalEntries
                        .Where(e => e.ReversalOfId.HasValue && revIds.Contains(e.ReversalOfId.Value))
                        .ExecuteUpdateAsync(s => s.SetProperty(e => e.ReversalOfId, (int?)null));

                    _db.JournalLines.RemoveRange(reversalEntries.SelectMany(e => e.Lines));
                    _db.JournalEntries.RemoveRange(reversalEntries);
                    _logger.LogInformation("[Accounting] Voided {Count} cancellation reversal entries for order {Ref} upon reactivation.", reversalEntries.Count, order.OrderNumber);
                }

                bool hasActiveSalesEntry = false;
                foreach (var se in salesEntries)
                {
                    if (se.Status == JournalEntryStatus.Reversed)
                    {
                        se.Status = JournalEntryStatus.Posted;
                        _logger.LogInformation("[Accounting] Restored sales entry {EntryNo} status to Posted for order {Ref}.", se.EntryNumber, order.OrderNumber);
                    }
                    if (se.Status == JournalEntryStatus.Posted)
                    {
                        hasActiveSalesEntry = true;
                    }
                }

                if (!hasActiveSalesEntry)
                {
                    _logger.LogInformation("[Accounting] No active sales entry found for reactivated order {Ref}, re-posting sales order.", order.OrderNumber);
                    await _accounting.PostSalesOrderAsync(order);
                }
            }

            // 2️⃣ Reverse the inventory ReturnIn/Cancellation movements (re-deduct stock safely via Net Delta calculation)
            var orderWithItems = await _db.Orders.Include(o => o.Items).FirstAsync(o => o.Id == orderId);
            var existingMovements = await _db.InventoryMovements
                .Where(m => m.Reference == order.OrderNumber)
                .ToListAsync();

            foreach (var item in orderWithItems.Items)
            {
                if ((item.ProductId ?? 0) <= 0) continue;

                int currentNetQty = existingMovements
                    .Where(m => m.ProductId == item.ProductId && m.ProductVariantId == item.ProductVariantId)
                    .Sum(m => m.Quantity);

                int targetNetQty = -item.Quantity;
                int deltaToLog = targetNetQty - currentNetQty;

                if (deltaToLog < 0)
                {
                    await _inventory.LogMovementAsync(
                        InventoryMovementType.Sale,
                        deltaToLog, item.ProductId, item.ProductVariantId,
                        order.OrderNumber, $"Revert: Order status changed from {oldStatus} to {dto.Status}", updatedByUserId,
                        0, // unitCost fallback
                        order.Source,
                        autoSave: false,
                        warehouseId: order.WarehouseId
                    );
                }
                else if (deltaToLog > 0)
                {
                    await _inventory.LogMovementAsync(
                        InventoryMovementType.ReturnIn,
                        deltaToLog, item.ProductId, item.ProductVariantId,
                        order.OrderNumber, $"Revert: Order status changed from {oldStatus} to {dto.Status}", updatedByUserId,
                        0, // unitCost fallback
                        order.Source,
                        autoSave: false,
                        warehouseId: order.WarehouseId
                    );
                }

                // Reset returned quantities on items
                item.ReturnedQuantity = 0;
            }
        }

        // Determine if we need to post payment accounting (Website orders only)
        // Rules:
        // - Website + Vodafone/InstaPay/CreditCard/Bank + Confirmed → post PMT (digital payment confirmed)
        // - Website + Cash + Delivered → post PMT (cash collected on delivery)
        // - Website + Vodafone/InstaPay/CreditCard/Bank + Delivered → SKIP (already posted at Confirmed)
        bool shouldPostPayment = false;
        if (order.Source != OrderSource.POS && order.PaymentStatus == PaymentStatus.Paid)
        {
            bool isDigitalPayment = order.PaymentMethod == PaymentMethod.Vodafone ||
                                    order.PaymentMethod == PaymentMethod.InstaPay ||
                                    order.PaymentMethod == PaymentMethod.CreditCard ||
                                    order.PaymentMethod == PaymentMethod.Bank;

            if (isDigitalPayment && dto.Status == OrderStatus.Confirmed)
                shouldPostPayment = true;  // Digital payment confirmed → create PMT
            else if (!isDigitalPayment && dto.Status == OrderStatus.Delivered)
                shouldPostPayment = true;  // Cash on delivery → create PMT
        }

        // Inventory movement + Coupon restore when moving INTO Returned/Cancelled
        if ((dto.Status == OrderStatus.Cancelled || dto.Status == OrderStatus.Returned) &&
            oldStatus != OrderStatus.Cancelled && oldStatus != OrderStatus.Returned)
        {
            var orderWithItems = await _db.Orders.Include(o => o.Items).FirstAsync(o => o.Id == orderId);
            
            // Check if there is an associated return request or note indicating damage
            bool isDamaged = false;
            if (dto.Status == OrderStatus.Returned)
            {
                var returnReq = await _db.ReturnExchangeRequests.FirstOrDefaultAsync(r => r.OrderId == orderId);
                isDamaged = returnReq?.Reason?.Contains("تالف", StringComparison.OrdinalIgnoreCase) == true || 
                            returnReq?.Reason?.Contains("damaged", StringComparison.OrdinalIgnoreCase) == true || 
                            dto.Note?.Contains("تالف", StringComparison.OrdinalIgnoreCase) == true || 
                            dto.Note?.Contains("damaged", StringComparison.OrdinalIgnoreCase) == true;
            }

            // 🛡️ DUPLICATE RETURN/CANCELLATION PROTECTION: Fetch existing return/adjustment movements for this order to prevent double-restocking
            var existingRestockMovements = await _db.InventoryMovements
                .Where(m => m.Reference == order.OrderNumber && 
                            (m.Type == InventoryMovementType.ReturnIn || 
                             (m.Type == InventoryMovementType.Adjustment && m.Quantity > 0)))
                .ToListAsync();

            foreach (var item in orderWithItems.Items)
            {
                int alreadyRestockedQty = existingRestockMovements
                    .Where(m => m.ProductId == item.ProductId && m.ProductVariantId == item.ProductVariantId)
                    .Sum(m => m.Quantity);

                int qtyToRestock = item.Quantity - alreadyRestockedQty;
                if (qtyToRestock > 0)
                {
                    await _inventory.LogMovementAsync(
                        InventoryMovementType.ReturnIn,
                        qtyToRestock, item.ProductId, item.ProductVariantId, 
                        order.OrderNumber, 
                        $"Order {dto.Status}", updatedByUserId,
                        0, // unitCost fallback
                        order.Source,
                        autoSave: false,
                        warehouseId: order.WarehouseId,
                        isDamaged: isDamaged
                    );
                    if (order.Source == OrderSource.Website && !isDamaged && item.ProductVariantId.HasValue)
                    {
                        await AdjustWebsiteQuotaAsync(item.ProductVariantId.Value, qtyToRestock);
                    }
                }
            }

            // ✅ RESTORE COUPON USAGE IF CANCELLED OR FULLY RETURNED
            if (!string.IsNullOrEmpty(order.CouponCode))
            {
                var coupon = await _db.Coupons.FirstOrDefaultAsync(c => c.Code.ToUpper() == order.CouponCode.ToUpper());
                if (coupon != null && coupon.CurrentUsageCount > 0)
                {
                    coupon.CurrentUsageCount--;
                }
            }
        }
        else if ((oldStatus == OrderStatus.Cancelled || oldStatus == OrderStatus.Returned) &&
                 dto.Status != OrderStatus.Cancelled && dto.Status != OrderStatus.Returned)
        {
            if (!string.IsNullOrEmpty(order.CouponCode))
            {
                var coupon = await _db.Coupons.FirstOrDefaultAsync(c => c.Code.ToUpper() == order.CouponCode.ToUpper());
                if (coupon != null)
                {
                    coupon.CurrentUsageCount++;
                }
            }
        }
        // 💳 CANCEL OR RESTORE LINKED INSTALLMENTS ON ORDER STATUS CHANGE
        if (dto.Status == OrderStatus.Cancelled || dto.Status == OrderStatus.Returned)
        {
            var linkedInstallments = await _db.CustomerInstallments
                .Where(i => i.OrderId == orderId && i.Status != InstallmentStatus.Cancelled)
                .ToListAsync();
            foreach (var inst in linkedInstallments)
            {
                inst.Status = InstallmentStatus.Cancelled;
                inst.UpdatedAt = TimeHelper.GetEgyptTime();
            }
        }
        else if ((oldStatus == OrderStatus.Returned || oldStatus == OrderStatus.Cancelled) &&
                 dto.Status != OrderStatus.Returned && dto.Status != OrderStatus.Cancelled)
        {
            var linkedInstallments = await _db.CustomerInstallments
                .Where(i => i.OrderId == orderId && i.Status == InstallmentStatus.Cancelled)
                .ToListAsync();
            foreach (var inst in linkedInstallments)
            {
                inst.Status = inst.DueDate < DateTime.Today ? InstallmentStatus.Overdue : InstallmentStatus.Pending;
                inst.UpdatedAt = TimeHelper.GetEgyptTime();
            }
        }

        await _db.SaveChangesAsync();

        // 🛡️ AWAITED ACCOUNTING POSTING: Run deterministically inside the request lifecycle (no fire-and-forget drops on AppPool recycle!)
        if (shouldPostPayment)
        {
            await PostOrderPaymentWithRetryAsync(orderId);
        }

        if (dto.Status == OrderStatus.ReturnInShipping &&
            oldStatus != OrderStatus.ReturnInShipping &&
            oldStatus != OrderStatus.Returned &&
            oldStatus != OrderStatus.PartiallyReturned)
        {
            bool hasActiveReturnEntry = await _db.JournalEntries.AnyAsync(e =>
                e.Type == JournalEntryType.SalesReturn &&
                e.Status != JournalEntryStatus.Reversed &&
                (e.OrderId == orderId || (e.Reference != null && e.Reference.StartsWith(order.OrderNumber + "-RTN"))));

            if (!hasActiveReturnEntry)
            {
                await PostSalesReturnWithRetryAsync(orderId, null, false, false, 0, isReturnedFromCourier: true);
            }
        }
        else if (dto.Status == OrderStatus.Returned && oldStatus != OrderStatus.Returned)
        {
            bool hasActiveReturnEntry = await _db.JournalEntries.AnyAsync(e =>
                e.Type == JournalEntryType.SalesReturn &&
                e.Status != JournalEntryStatus.Reversed &&
                (e.OrderId == orderId || (e.Reference != null && e.Reference.StartsWith(order.OrderNumber + "-RTN"))));

            if (hasActiveReturnEntry)
            {
                bool hasWarehouseTransfer = await _db.JournalEntries.AnyAsync(e =>
                    e.Status != JournalEntryStatus.Reversed &&
                    (e.OrderId == orderId || (e.Reference != null && e.Reference.StartsWith(order.OrderNumber + "-WH-RTN-"))) &&
                    e.Reference != null && e.Reference.Contains("-WH-RTN-"));

                if (!hasWarehouseTransfer)
                {
                    await PostWarehouseReceiptFromCourierWithRetryAsync(orderId);
                }
            }
            else
            {
                bool isDeliveryOrder = order.Source != OrderSource.POS && oldStatus >= OrderStatus.OutForDelivery;
                bool isManufacturingDefect = dto.IsManufacturingDefect || dto.Note?.Contains("عيب تصنيع") == true || dto.Note?.Contains("صنف خطأ") == true || dto.Note?.Contains("Manufacturing") == true || dto.Note?.Contains("Wrong Item") == true;
                bool chargeReturnShipping = isDeliveryOrder && !isManufacturingDefect;
                decimal returnShippingFee = chargeReturnShipping ? order.DeliveryFee : 0;
                // Since the order is now Returned (confirmed at warehouse), inventory goes directly to main Inventory
                await PostSalesReturnWithRetryAsync(orderId, dto.RefundAccountId, false, chargeReturnShipping, returnShippingFee, isReturnedFromCourier: false);
            }

            // ✅ REVERSE LOYALTY POINTS ON FULL RETURN
            if (order.CustomerId > 0)
            {
                try
                {
                    await _loyaltyService.ProcessOrderReturnReversalAsync(order.Id, order.CustomerId, 1.0m, order.OrderNumber);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Error reversing loyalty points for status Returned on order {OrderId}", orderId);
                }
            }
        }
        else if (dto.Status == OrderStatus.PartiallyReturned && oldStatus == OrderStatus.ReturnInShipping)
        {
            bool hasWarehouseTransfer = await _db.JournalEntries.AnyAsync(e =>
                e.Status != JournalEntryStatus.Reversed &&
                (e.OrderId == orderId || (e.Reference != null && e.Reference.StartsWith(order.OrderNumber + "-WH-RTN-"))) &&
                e.Reference != null && e.Reference.Contains("-WH-RTN-"));

            if (!hasWarehouseTransfer)
            {
                await PostWarehouseReceiptFromCourierWithRetryAsync(orderId);
            }
        }
        else if (dto.Status == OrderStatus.Cancelled && oldStatus != OrderStatus.Cancelled)
        {
            await ReverseOrderSalesEntryWithRetryAsync(orderId);

            // ✅ REVERSE LOYALTY POINTS ON CANCELLATION
            if (order.CustomerId > 0)
            {
                try
                {
                    await _loyaltyService.ProcessOrderCancellationAsync(order.Id, order.CustomerId, order.OrderNumber);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Error reversing loyalty points for status Cancelled on order {OrderId}", orderId);
                }
            }
        }

        return (await GetOrderByIdAsync(orderId))!;
        }
        finally
        {
            orderLock.Release();
        }
    }

    public async Task<OrderDetailDto> ProcessPartialReturnAsync(int orderId, PartialReturnDto dto, string updatedByUserId)
    {
        var returnedOrderItems = new List<OrderItem>();
        decimal refundAmount = 0;
        string? reference = null;

        var strategy = _db.Database.CreateExecutionStrategy();
        var result = await strategy.ExecuteAsync(async () =>
        {
            await using var tx = await _db.Database.BeginTransactionAsync();
            try
            {
                var order = await _db.Orders.Include(o => o.Items).ThenInclude(i => i.Product).FirstOrDefaultAsync(o => o.Id == orderId);
                if (order == null) throw new KeyNotFoundException("Order not found.");
                if (order.Status == OrderStatus.Cancelled) throw new InvalidOperationException("Cannot return items from a cancelled order.");

                var ticksSuffix = TimeHelper.GetEgyptTime().Ticks.ToString().Substring(10);
                reference = $"{order.OrderNumber}-PRT-{ticksSuffix}";

                // 1. Calculate Refund Amount (Proportional to Total Paid for items excluding shipping)
                decimal refundAmountTotal = 0;
                var itemsTotal = order.Items.Sum(i => i.TotalPrice) > 0 ? order.Items.Sum(i => i.TotalPrice) : 1;
                decimal netPaidForItems = Math.Max(0, order.TotalAmount - order.DeliveryFee);
                decimal returnRatio = itemsTotal > 0 ? Math.Min(1m, netPaidForItems / itemsTotal) : 1m;

                foreach (var req in dto.Items)
                {
                    var line = order.Items.FirstOrDefault(i => i.Id == req.OrderItemId);
                    if (line != null && req.Quantity > 0)
                    {
                        var lineShare = line.TotalPrice * ((decimal)req.Quantity / line.Quantity);
                        refundAmountTotal += Math.Round(lineShare * returnRatio, 2);
                    }
                }

                // NOTE: Drawer balance check is enforced by the frontend using real order cash data.
                // Backend validates item quantities and business rules only.

                returnedOrderItems = new List<OrderItem>();
                refundAmount = 0;

                foreach (var req in dto.Items)
                {
                    var line = order.Items.FirstOrDefault(i => i.Id == req.OrderItemId);
                    if (line == null) continue;
                    if (req.Quantity <= 0) continue;
                    
                    int maxCanReturn = line.Quantity - line.ReturnedQuantity;
                    if (req.Quantity > maxCanReturn) 
                       throw new InvalidOperationException($"Cannot return {req.Quantity} for item {line.ProductNameAr}. Already returned: {line.ReturnedQuantity}. Max remaining: {maxCanReturn}.");

                    // 1. Calculate partial values for this item
                    var itemTotalReturn = Math.Round((line.TotalPrice * ((decimal)req.Quantity / line.Quantity)) * returnRatio, 2);
                    var itemVatReturn = Math.Round(line.ItemVatAmount * ((decimal)req.Quantity / line.Quantity), 2);
                    
                    refundAmount += itemTotalReturn;
                    line.ReturnedQuantity += req.Quantity; // ✅ Update the item tracking

                    // 2. Clone for accounting (to represent the returned part)
                    var returnClone = new OrderItem
                    {
                        ProductId = line.ProductId,
                        ProductVariantId = line.ProductVariantId,
                        ProductNameAr = line.ProductNameAr,
                        Quantity = req.Quantity,
                        UnitPrice = line.UnitPrice,
                        OriginalUnitPrice = line.OriginalUnitPrice > 0 ? line.OriginalUnitPrice : (line.UnitPrice > 0 ? line.UnitPrice : (line.Quantity > 0 ? line.TotalPrice / line.Quantity : 0)),
                        HasTax = line.HasTax,
                        VatRateApplied = line.VatRateApplied,
                        TotalPrice = itemTotalReturn, // This part is refunded
                        ItemVatAmount = itemVatReturn,
                        Product = line.Product // For COGS
                    };
                    returnedOrderItems.Add(returnClone);

                    bool isReturnDamaged = dto.Reason?.Contains("تالف", StringComparison.OrdinalIgnoreCase) == true ||
                                           dto.Reason?.Contains("damaged", StringComparison.OrdinalIgnoreCase) == true ||
                                           dto.Note?.Contains("تالف", StringComparison.OrdinalIgnoreCase) == true ||
                                           dto.Note?.Contains("damaged", StringComparison.OrdinalIgnoreCase) == true;

                    // 3. Update Inventory
                    await _inventory.LogMovementAsync(
                        InventoryMovementType.ReturnIn,
                        req.Quantity, line.ProductId, line.ProductVariantId,
                        order.OrderNumber, $"Partial Return: {req.Quantity} units", updatedByUserId,
                        0, // unitCost fallback
                        order.Source,
                        autoSave: false,
                        warehouseId: order.WarehouseId,
                        isDamaged: isReturnDamaged
                    );
                    if (order.Source == OrderSource.Website && !isReturnDamaged && line.ProductVariantId.HasValue)
                    {
                        await AdjustWebsiteQuotaAsync(line.ProductVariantId.Value, req.Quantity);
                    }
                }

                // 4. Update Order Status
                bool isFullReturn = order.Items.All(i => i.Quantity == i.ReturnedQuantity);
                if (isFullReturn)
                {
                   order.Status = OrderStatus.Returned;
                   order.PaymentStatus = PaymentStatus.Refunded;

                   // ✅ RESTORE COUPON USAGE IF FULLY RETURNED
                   if (!string.IsNullOrEmpty(order.CouponCode))
                   {
                       var coupon = await _db.Coupons.FirstOrDefaultAsync(c => c.Code.ToUpper() == order.CouponCode.ToUpper());
                       if (coupon != null && coupon.CurrentUsageCount > 0)
                       {
                           coupon.CurrentUsageCount--;
                       }
                   }
                }
                else if (order.Items.Any(i => i.ReturnedQuantity > 0))
                {
                   order.Status = OrderStatus.PartiallyReturned;
                }

                // ✅ REVERSE LOYALTY POINTS ON RETURN (FULL OR PARTIAL)
                if (order.CustomerId > 0)
                {
                    try
                    {
                        decimal loyaltyReturnRatio = isFullReturn ? 1.0m : (netPaidForItems > 0 ? Math.Min(1.0m, refundAmount / netPaidForItems) : 0m);
                        if (loyaltyReturnRatio > 0)
                        {
                            await _loyaltyService.ProcessOrderReturnReversalAsync(order.Id, order.CustomerId, loyaltyReturnRatio, order.OrderNumber);
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "Error reversing loyalty points for return on order {OrderId}", orderId);
                    }
                }

                if (!returnedOrderItems.Any()) throw new InvalidOperationException("No items selected for return.");

                // 5. Status History
                var returnUserId = dto.PerformedByEmployeeId?.ToString() ?? updatedByUserId;
                var returnUserName = await ResolveUserNameAsync(returnUserId);
                order.StatusHistory.Add(new OrderStatusHistory {
                    Status = order.Status,
                    Note = $"[مرتجع جزئي] {dto.Reason}: {dto.Note}",
                    ChangedByUserId = returnUserId,
                    ChangedByName = returnUserName,
                    CreatedAt = TimeHelper.GetEgyptTime()
                });

                order.UpdatedAt = TimeHelper.GetEgyptTime();

                await _db.SaveChangesAsync();
                await tx.CommitAsync();
                return (await GetOrderByIdAsync(orderId))!;
            }
            catch { await tx.RollbackAsync(); throw; }
        });

        // 6. Post Accounting (awaited synchronously; items were already restocked directly to Main Inventory so isReturnedFromCourier = false)
        bool chargeReturnShipping = false;
        decimal returnShippingFee = 0;
        using (var scope = _scopeFactory.CreateScope())
        {
            var dbContext = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var initialOrder = await dbContext.Orders.AsNoTracking().FirstOrDefaultAsync(o => o.Id == orderId);
            if (initialOrder != null)
            {
                bool isDeliveryOrder = initialOrder.Source != OrderSource.POS && initialOrder.Status >= OrderStatus.OutForDelivery;
                bool isManufacturingDefect = dto.Reason?.Contains("عيب تصنيع") == true || dto.Reason?.Contains("صنف خطأ") == true || dto.Reason?.Contains("Manufacturing") == true || dto.Reason?.Contains("Wrong Item") == true;
                chargeReturnShipping = isDeliveryOrder && !isManufacturingDefect;
                returnShippingFee = chargeReturnShipping ? initialOrder.DeliveryFee : 0;
            }
        }
        await PostPartialReturnWithRetryAsync(orderId, returnedOrderItems, refundAmount, dto.RefundAccountId, dto.RefundToStoreCredit, reference, chargeReturnShipping, returnShippingFee, isReturnedFromCourier: false);

        return result;
    }

    public async Task<string> ProcessDirectReturnAsync(DirectReturnDto dto, string updatedByUserId)
    {
        var returnNumber = await _seq.NextAsync("RTN-POS");
        decimal totalCost = 0;

        var strategy = _db.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async () =>
        {
            await using var tx = await _db.Database.BeginTransactionAsync();
            try
            {
                var customerLabel = !string.IsNullOrEmpty(dto.CustomerName)
                    ? dto.CustomerName
                    : (dto.CustomerId.HasValue ? $"Customer#{dto.CustomerId}" : "Walk-in");

                foreach (var item in dto.Items)
                {
                    // 1. Fetch product cost for COGS + use UnitPrice from dto
                    var product = await _db.Products.FindAsync(item.ProductId);
                    var unitCostValue = item.UnitPrice > 0 ? item.UnitPrice : (product?.CostPrice ?? 0);

                    if (product != null)
                    {
                        totalCost += (product.CostPrice ?? 0) * item.Quantity;
                    }

                    // 2. Inventory Update — force:true allows return even if stock is 0
                    await _inventory.LogMovementAsync(
                        InventoryMovementType.ReturnIn,
                        item.Quantity, item.ProductId, item.ProductVariantId,
                        returnNumber,
                        $"Direct Return | {dto.Reason ?? "مرتجع مبيعات خارجي"} | Customer: {customerLabel}",
                        updatedByUserId,
                        unitCostValue,
                        OrderSource.POS,
                        autoSave: false,
                        force: true,
                        warehouseId: dto.WarehouseId,
                        isDamaged: dto.Reason?.Contains("تالف", StringComparison.OrdinalIgnoreCase) == true || 
                                   dto.Reason?.Contains("damaged", StringComparison.OrdinalIgnoreCase) == true ||
                                   dto.Note?.Contains("تالف", StringComparison.OrdinalIgnoreCase) == true ||
                                   dto.Note?.Contains("damaged", StringComparison.OrdinalIgnoreCase) == true
                    );
                }

                await _db.SaveChangesAsync();
                await tx.CommitAsync();
            }
            catch { await tx.RollbackAsync(); throw; }
        });

        // Post Accounting
        _ = PostDirectReturnWithRetryAsync(dto, returnNumber, totalCost);

        return returnNumber;
    }

    private async Task PostDirectReturnWithRetryAsync(DirectReturnDto dto, string returnNumber, decimal totalCost)
    {
        const int maxAttempts = 3;
        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            try
            {
                using var scope = _scopeFactory.CreateScope();
                var accounting = scope.ServiceProvider.GetRequiredService<IAccountingService>();
                await accounting.PostDirectSalesReturnAsync(dto, returnNumber, totalCost);
                return;
            }
            catch (Exception ex) when (attempt < maxAttempts)
            {
                _logger.LogWarning(ex, "[Accounting] PostDirectReturn attempt {Attempt}/{Max} failed for {Number}. Retrying...", attempt, maxAttempts, returnNumber);
                await Task.Delay(TimeSpan.FromSeconds(Math.Pow(2, attempt)));
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[Accounting] PostDirectReturn permanently failed for {Number} after {Max} attempts.", returnNumber, maxAttempts);
            }
        }
    }


    public async Task<string> GenerateOrderNumberAsync(OrderSource source = OrderSource.Website)
    {
        var store = await _db.StoreInfo.AsNoTracking().FirstOrDefaultAsync(s => s.StoreConfigId == 1);
        var basePrefix = store?.OrderNumberPrefix ?? "SPT";

        var prefix = source == OrderSource.POS ? "POS" : basePrefix;
        return await _seq.NextAsync(prefix);
    }

    public async Task SyncAllOrderAccountingAsync(int? daysLimit = null)
    {
        var query = _db.Orders.Include(o => o.Customer).Include(o => o.Items).ThenInclude(i => i.Product)
            .Where(o => o.Status != OrderStatus.Cancelled && o.Status != OrderStatus.Pending);

        if (daysLimit.HasValue)
        {
            var limitDate = TimeHelper.GetEgyptTime().AddDays(-daysLimit.Value);
            query = query.Where(o => o.CreatedAt >= limitDate);
        }

        var orders = await query.ToListAsync();

        var orderNums = orders.Select(o => o.OrderNumber.Trim().ToLower()).ToList();
        var entries = await _db.JournalEntries.Include(j => j.Lines)
            .Where(j => j.Type == JournalEntryType.SalesInvoice && j.Reference != null && orderNums.Contains(j.Reference))
            .ToListAsync();

        var entryMap = entries.GroupBy(e => e.Reference!.Trim().ToLower()).ToDictionary(g => g.Key, g => g.First());

        foreach (var order in orders)
        {
            try {
                var orderNum = order.OrderNumber.Trim().ToLower();
                entryMap.TryGetValue(orderNum, out var entry);

                if (entry == null || !entry.Lines.Any())
                {
                    await _accounting.PostSalesOrderAsync(order);
                }
                if (order.PaymentStatus == PaymentStatus.Paid) await _accounting.PostOrderPaymentAsync(order);

                // 🚀 Sync Delivery Transfer for Delivered Orders that haven't been settled yet
                if (order.Status == OrderStatus.Delivered && !order.IsSettledWithCourier && order.Source != OrderSource.POS)
                {
                    await _accounting.PostSuccessfulDeliveryAccountingAsync(order);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[Accounting] SyncAllOrderAccounting failed for order {OrderNumber}", order.OrderNumber);
            }
        }
    }

    // ── Retry helpers ─────────────────────────────────────

    private async Task PostSalesOrderWithRetryAsync(int orderId, string orderNumber)
    {
        const int maxAttempts = 3;
        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            try
            {
                using var scope = _scopeFactory.CreateScope();
                var accounting = scope.ServiceProvider.GetRequiredService<IAccountingService>();
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var order = await db.Orders
                    .Include(o => o.Customer)
                    .Include(o => o.Payments)
                    .Include(o => o.Items).ThenInclude(i => i.Product)
                    .Include(o => o.DeliveryAddress)
                    .FirstAsync(o => o.Id == orderId);
                await accounting.PostSalesOrderAsync(order);
                return;
            }
            catch (Exception ex) when (attempt < maxAttempts)
            {
                _logger.LogWarning(ex, "[Accounting] PostSalesOrder attempt {Attempt}/{Max} failed for {Number}. Retrying...", attempt, maxAttempts, orderNumber);
                await Task.Delay(TimeSpan.FromSeconds(Math.Pow(2, attempt)));
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[Accounting] PostSalesOrder permanently failed for {Number} after {Max} attempts.", orderNumber, maxAttempts);
                
                // ✅ ALERT ADMIN: Send a system notification so they can fix the mapping
                using var scope = _scopeFactory.CreateScope();
                var notify = scope.ServiceProvider.GetRequiredService<INotificationService>();
                await notify.SendAsync(
                    null,
                    "فشل إنشاء قيد محاسبي",
                    "Accounting Post Failed",
                    $"حدث خطأ أثناء ترحيل الطلب {orderNumber} محاسبياً. يرجى مراجعة صفحة الربط المالي. السبب: {ex.Message}",
                    $"Error posting journal entry for order {orderNumber}. Reason: {ex.Message}",
                    "Alert"
                );
            }
        }
    }

    private async Task PostOrderPaymentWithRetryAsync(int orderId)
    {
        const int maxAttempts = 3;
        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            try
            {
                using var scope = _scopeFactory.CreateScope();
                var accounting = scope.ServiceProvider.GetRequiredService<IAccountingService>();
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var order = await db.Orders
                    .Include(o => o.Customer)
                    .Include(o => o.Payments)
                    .FirstAsync(o => o.Id == orderId);
                await accounting.PostOrderPaymentAsync(order);
                return;
            }
            catch (Exception ex) when (attempt < maxAttempts)
            {
                _logger.LogWarning(ex, "[Accounting] PostOrderPayment attempt {Attempt}/{Max} failed for order {OrderId}. Retrying...", attempt, maxAttempts, orderId);
                await Task.Delay(TimeSpan.FromSeconds(Math.Pow(2, attempt)));
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[Accounting] PostOrderPayment permanently failed for order {OrderId} after {Max} attempts.", orderId, maxAttempts);

                // ✅ ALERT ADMIN: Fixed logic to get notification service correctly
                using var scope = _scopeFactory.CreateScope();
                var notify = scope.ServiceProvider.GetRequiredService<INotificationService>();
                await notify.SendAsync(
                    null,
                    "فشل إنشاء قيد تحصيل",
                    "Payment Post Failed",
                    $"فشل نظام التحصيل التلقائي للطلب (ID:{orderId}). يرجى مراجعة الربط المالي. السبب: {ex.Message}",
                    $"Automated payment collection failed for order ID:{orderId}. Reason: {ex.Message}",
                    "Alert"
                );
            }
        }
    }

    private async Task PostWarehouseReceiptFromCourierWithRetryAsync(int orderId)
    {
        const int maxAttempts = 3;
        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            try
            {
                using var scope = _scopeFactory.CreateScope();
                var accounting = scope.ServiceProvider.GetRequiredService<IAccountingService>();
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var order = await db.Orders
                    .Include(o => o.Items).ThenInclude(i => i.Product)
                    .FirstAsync(o => o.Id == orderId);

                var returnedItems = order.Items.Any(i => i.ReturnedQuantity > 0)
                    ? order.Items.Where(i => i.ReturnedQuantity > 0).Select(i => new OrderItem
                    {
                        ProductId = i.ProductId,
                        ProductVariantId = i.ProductVariantId,
                        Quantity = i.ReturnedQuantity,
                        Product = i.Product
                    }).ToList()
                    : null;

                await accounting.PostWarehouseReceiptFromCourierAsync(order, 0, returnedItems);
                return;
            }
            catch (Exception ex) when (attempt < maxAttempts)
            {
                _logger.LogWarning(ex, "[Accounting] PostWarehouseReceiptFromCourier attempt {Attempt}/{Max} failed for order {OrderId}. Retrying...", attempt, maxAttempts, orderId);
                await Task.Delay(TimeSpan.FromSeconds(Math.Pow(2, attempt)));
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[Accounting] PostWarehouseReceiptFromCourier permanently failed for order {OrderId} after {Max} attempts.", orderId, maxAttempts);
                await NotifyAccountingFailureAsync("فشل قيد استلام مخزون من الشحن", $"تعذر ترحيل قيد استلام المخزون من شركة الشحن للطلب ID:{orderId}. السبب: {ex.Message}");
            }
        }
    }

    private async Task PostSalesReturnWithRetryAsync(int orderId, int? refundAccountId = null, bool refundShipping = false, bool chargeReturnShipping = false, decimal returnShippingFee = 0, bool isReturnedFromCourier = false)
    {
        const int maxAttempts = 3;
        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            try
            {
                using var scope = _scopeFactory.CreateScope();
                var accounting = scope.ServiceProvider.GetRequiredService<IAccountingService>();
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var order = await db.Orders
                    .Include(o => o.Customer)
                    .Include(o => o.Payments)
                    .Include(o => o.Items).ThenInclude(i => i.Product)
                    .Include(o => o.DeliveryAddress)
                    .FirstAsync(o => o.Id == orderId);
                await accounting.PostSalesReturnAsync(order, refundAccountId, refundShipping, chargeReturnShipping, returnShippingFee, isReturnedFromCourier);
                return;
            }
            catch (Exception ex) when (attempt < maxAttempts)
            {
                _logger.LogWarning(ex, "[Accounting] PostSalesReturn attempt {Attempt}/{Max} failed for order {OrderId}. Retrying...", attempt, maxAttempts, orderId);
                await Task.Delay(TimeSpan.FromSeconds(Math.Pow(2, attempt)));
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[Accounting] PostSalesReturn permanently failed for order {OrderId} after {Max} attempts.", orderId, maxAttempts);
                await NotifyAccountingFailureAsync("فشل قيد مرتجع مبيعات", $"تعذر ترحيل قيد مرتجع المبيعات للطلب ID:{orderId}. السبب: {ex.Message}");
            }
        }
    }

    private async Task ReverseOrderSalesEntryWithRetryAsync(int orderId)
    {
        const int maxAttempts = 3;
        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            try
            {
                using var scope = _scopeFactory.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var accounting = scope.ServiceProvider.GetRequiredService<IAccountingService>();
                var order = await db.Orders.FirstOrDefaultAsync(o => o.Id == orderId);
                if (order == null) return;

                var salesEntry = await db.JournalEntries.FirstOrDefaultAsync(e => 
                    e.Type == JournalEntryType.SalesInvoice && 
                    e.Status != JournalEntryStatus.Reversed &&
                    e.Reference == order.OrderNumber);

                if (salesEntry != null)
                {
                    await accounting.ReverseEntryAsync(salesEntry.Id, $"إلغاء الطلب رقم {order.OrderNumber}");
                }
                
                return;
            }
            catch (Exception ex) when (attempt < maxAttempts)
            {
                _logger.LogWarning(ex, "[Accounting] ReverseOrderSalesEntry attempt {Attempt}/{Max} failed for order {OrderId}. Retrying...", attempt, maxAttempts, orderId);
                await Task.Delay(TimeSpan.FromSeconds(Math.Pow(2, attempt)));
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[Accounting] ReverseOrderSalesEntry permanently failed for order {OrderId} after {Max} attempts.", orderId, maxAttempts);
                await NotifyAccountingFailureAsync("فشل عكس قيد فاتورة ملغاة", $"تعذر عكس قيد الفاتورة الملغاة للطلب ID:{orderId}. السبب: {ex.Message}");
            }
        }
    }

    private async Task PostPartialReturnWithRetryAsync(int orderId, List<OrderItem> returnedItems, decimal refundAmount, int? refundAccountId = null, bool refundToStoreCredit = false, string? reference = null, bool chargeReturnShipping = false, decimal returnShippingFee = 0, bool isReturnedFromCourier = false)
    {
        const int maxAttempts = 3;
        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            try
            {
                using var scope = _scopeFactory.CreateScope();
                var accounting = scope.ServiceProvider.GetRequiredService<IAccountingService>();
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var order = await db.Orders
                    .Include(o => o.Customer)
                    .Include(o => o.Payments)
                    .FirstAsync(o => o.Id == orderId);
                await accounting.PostPartialSalesReturnAsync(order, returnedItems, refundAmount, refundAccountId, refundToStoreCredit, overrideReference: reference, overrideDate: null, chargeReturnShipping: chargeReturnShipping, returnShippingFee: returnShippingFee, isReturnedFromCourier: isReturnedFromCourier);
                return;
            }
            catch (Exception ex) when (attempt < maxAttempts)
            {
                _logger.LogWarning(ex, "[Accounting] PostPartialReturn attempt {Attempt}/{Max} failed for order {OrderId}. Retrying...", attempt, maxAttempts, orderId);
                await Task.Delay(TimeSpan.FromSeconds(Math.Pow(2, attempt)));
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[Accounting] PostPartialReturn permanently failed for order {OrderId} after {Max} attempts.", orderId, maxAttempts);
                await NotifyAccountingFailureAsync("فشل قيد مرتجع جزئي", $"تعذر ترحيل قيد المرتجع الجزئي للطلب ID:{orderId}. السبب: {ex.Message}");
            }
        }
    }

    private async Task NotifyAccountingFailureAsync(string titleAr, string msgAr)
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var notify = scope.ServiceProvider.GetRequiredService<INotificationService>();
            await notify.SendAsync(null, titleAr, "Accounting Post Failed", msgAr, msgAr, "Alert");
        }
        catch { }
    }

    public async Task<OrderDetailDto> ConvertToCostAsync(int orderId, string refundMethod, string updatedByUserId)
    {
        decimal originalTotalAmount = 0;
        decimal originalVatAmount = 0;

        var strategy = _db.Database.CreateExecutionStrategy();
        var result = await strategy.ExecuteAsync(async () =>
        {
            await using var tx = await _db.Database.BeginTransactionAsync();
            try
            {
                var order = await _db.Orders
                    .Include(o => o.Items)
                    .Include(o => o.Payments)
                    .FirstOrDefaultAsync(o => o.Id == orderId);

                if (order == null) throw new KeyNotFoundException("Order not found.");
                if (order.Status == OrderStatus.Cancelled || order.Status == OrderStatus.Returned)
                    throw new InvalidOperationException("لا يمكن تحويل الفواتير الملغاة أو المرتجعة بالكامل لسعر التكلفة.");

                // Preload products of items
                var productIds = order.Items.Select(i => i.ProductId).Where(id => id.HasValue).Select(id => id!.Value).ToList();
                var products = await _db.Products.Where(p => productIds.Contains(p.Id)).ToDictionaryAsync(p => p.Id);

                originalTotalAmount = order.TotalAmount;
                originalVatAmount = order.TotalVatAmount;

                decimal newSubTotal = 0;
                foreach (var item in order.Items)
                {
                    if (item.ProductId.HasValue && products.TryGetValue(item.ProductId.Value, out var product))
                    {
                        decimal costPrice = product.CostPrice ?? item.UnitPrice;
                        item.UnitPrice = costPrice;
                        item.OriginalUnitPrice = costPrice;
                    }
                    
                    item.TotalPrice = item.UnitPrice * item.Quantity;
                    if (item.HasTax)
                    {
                        var rate = (item.VatRateApplied ?? 0) / 100m;
                        decimal net = Math.Round(item.TotalPrice / (1 + rate), 2);
                        item.ItemVatAmount = item.TotalPrice - net;
                    }
                    else
                    {
                        item.ItemVatAmount = 0;
                    }
                    newSubTotal += item.TotalPrice;
                }

                decimal newTotalAmount = newSubTotal;
                decimal difference = originalTotalAmount - newTotalAmount;

                if (difference <= 0)
                {
                    throw new InvalidOperationException("الفاتورة بالفعل بسعر التكلفة أو أن سعر التكلفة أعلى من سعر البيع الحالي.");
                }

                // Reset discount fields
                order.DiscountAmount = 0;
                order.TemporalDiscount = 0;
                order.CouponCode = null;

                order.SubTotal = newSubTotal;
                order.TotalVatAmount = order.Items.Sum(i => i.ItemVatAmount);
                order.TotalAmount = newTotalAmount;
                order.PaymentMethod = PaymentMethod.CostPrice;

                // Adjust PaidAmount & Payments
                decimal excessPaid = order.PaidAmount - newTotalAmount;
                if (excessPaid > 0)
                {
                    order.PaidAmount = newTotalAmount;
                    decimal remainingExcess = excessPaid;
                    foreach (var p in order.Payments.OrderByDescending(p => p.Amount))
                    {
                        if (remainingExcess <= 0) break;
                        if (p.Amount >= remainingExcess)
                        {
                            p.Amount -= remainingExcess;
                            remainingExcess = 0;
                        }
                        else
                        {
                            remainingExcess -= p.Amount;
                            p.Amount = 0;
                        }
                    }
                    var zeroPayments = order.Payments.Where(p => p.Amount == 0).ToList();
                    foreach (var zp in zeroPayments)
                    {
                        order.Payments.Remove(zp);
                    }
                }

                var costUpdaterName = await ResolveUserNameAsync(updatedByUserId);
                order.StatusHistory.Add(new OrderStatusHistory
                {
                    Status = order.Status,
                    Note = $"[تحويل لسعر التكلفة] تم تحويل أسعار الفاتورة لسعر التكلفة وإرجاع الفرق ({difference:N2} جنيه) بطريقة: {(refundMethod == "cash" ? "استرداد نقدي" : "إضافة لرصيد الحساب")}",
                    ChangedByUserId = updatedByUserId,
                    ChangedByName = costUpdaterName,
                    CreatedAt = TimeHelper.GetEgyptTime()
                });

                order.UpdatedAt = TimeHelper.GetEgyptTime();

                await _db.SaveChangesAsync();
                await tx.CommitAsync();
                return (await GetOrderByIdAsync(orderId))!;
            }
            catch
            {
                await tx.RollbackAsync();
                throw;
            }
        });

        // Post Accounting entry in background
        _ = PostCostPriceAccountingUpdateAsync(orderId);

        return result;
    }

    public async Task<OrderDetailDto> RevertFromCostAsync(int orderId, string updatedByUserId)
    {
        var strategy = _db.Database.CreateExecutionStrategy();
        var result = await strategy.ExecuteAsync(async () =>
        {
            using var tx = await _db.Database.BeginTransactionAsync();
            try
            {
                var order = await _db.Orders
                    .Include(o => o.Items)
                    .Include(o => o.Payments)
                    .FirstOrDefaultAsync(o => o.Id == orderId);

                if (order == null) throw new KeyNotFoundException("Order not found.");
                if (order.Status == OrderStatus.Cancelled || order.Status == OrderStatus.Returned)
                    throw new InvalidOperationException("لا يمكن استعادة سعر فواتير ملغاة أو مرتجعة بالكامل.");


                // Preload products of items
                var productIds = order.Items.Select(i => i.ProductId).Where(id => id.HasValue).Select(id => id!.Value).ToList();
                var products = await _db.Products
                    .Include(p => p.Variants)
                    .Where(p => productIds.Contains(p.Id))
                    .ToDictionaryAsync(p => p.Id);

                decimal originalTotalAmount = order.TotalAmount;
                decimal originalVatAmount = order.TotalVatAmount;

                decimal newSubTotal = 0;
                foreach (var item in order.Items)
                {
                    if (item.ProductId.HasValue && products.TryGetValue(item.ProductId.Value, out var product))
                    {
                        var variant = item.ProductVariantId.HasValue 
                            ? product.Variants.FirstOrDefault(v => v.Id == item.ProductVariantId) 
                            : null;
                        
                        decimal normalPrice = product.Price + (variant?.PriceAdjustment ?? 0);
                        item.UnitPrice = normalPrice;
                        item.OriginalUnitPrice = normalPrice;
                    }
                    
                    item.TotalPrice = item.UnitPrice * item.Quantity;
                    if (item.HasTax)
                    {
                        var rate = (item.VatRateApplied ?? 0) / 100m;
                        decimal net = Math.Round(item.TotalPrice / (1 + rate), 2);
                        item.ItemVatAmount = item.TotalPrice - net;
                    }
                    else
                    {
                        item.ItemVatAmount = 0;
                    }
                    newSubTotal += item.TotalPrice;
                }

                decimal newTotalAmount = newSubTotal;
                decimal difference = newTotalAmount - originalTotalAmount;

                if (difference <= 0)
                {
                    throw new InvalidOperationException("السعر الأساسي مساوي أو أقل من سعر التكلفة الحالي.");
                }

                // Reset discount fields
                order.DiscountAmount = 0;
                order.TemporalDiscount = 0;
                order.CouponCode = null;

                order.SubTotal = newSubTotal;
                order.TotalVatAmount = order.Items.Sum(i => i.ItemVatAmount);
                order.TotalAmount = newTotalAmount;
                order.PaymentMethod = PaymentMethod.Cash; // Revert to Cash so it's not CostPrice anymore

                // Remove [CostSale] from notes if it exists
                if (!string.IsNullOrEmpty(order.AdminNotes) && order.AdminNotes.Contains("[CostSale]"))
                {
                    order.AdminNotes = order.AdminNotes.Replace("[CostSale]", "").Trim();
                }

                var revertUpdaterName = await ResolveUserNameAsync(updatedByUserId);
                order.StatusHistory.Add(new OrderStatusHistory
                {
                    Status = order.Status,
                    Note = $"[استعادة السعر الأساسي] تم إرجاع الفاتورة لأسعار الكتالوج الأساسية (بزيادة {difference:N2} جنيه في الإجمالي)",
                    ChangedByUserId = updatedByUserId,
                    ChangedByName = revertUpdaterName,
                    CreatedAt = TimeHelper.GetEgyptTime()
                });

                order.UpdatedAt = TimeHelper.GetEgyptTime();

                await _db.SaveChangesAsync();
                await tx.CommitAsync();
                return (await GetOrderByIdAsync(orderId))!;
            }
            catch
            {
                await tx.RollbackAsync();
                throw;
            }
        });

        // Post Accounting entry in background
        _ = PostCostPriceAccountingUpdateAsync(orderId);

        return result;
    }

    private async Task PostCostPriceAccountingUpdateAsync(int orderId)
    {
        const int maxAttempts = 3;
        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            try
            {
                using var scope = _scopeFactory.CreateScope();
                var accounting = scope.ServiceProvider.GetRequiredService<IAccountingService>();
                await accounting.PostSalesOrderByIdAsync(orderId);
                await accounting.PostOrderPaymentByIdAsync(orderId);
                return;
            }
            catch (Exception ex) when (attempt < maxAttempts)
            {
                _logger.LogWarning(ex, "[Accounting] PostCostPriceAccountingUpdate attempt {Attempt}/{Max} failed for order {OrderId}. Retrying...", attempt, maxAttempts, orderId);
                await Task.Delay(TimeSpan.FromSeconds(Math.Pow(2, attempt)));
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[Accounting] PostCostPriceAccountingUpdate permanently failed for order {OrderId} after {Max} attempts.", orderId, maxAttempts);
            }
        }
    }

    public async Task UpdateSalesReturnAsync(string reference, UpdateSalesReturnDto dto, string updatedByUserId)
    {
        var trimmedRef = reference?.Trim() ?? string.Empty;
        var journalEntry = await _db.JournalEntries
            .Include(e => e.Lines)
            .Include(e => e.Order)
            .ThenInclude(o => o!.Items)
            .FirstOrDefaultAsync(e => (e.Reference == trimmedRef || e.EntryNumber == trimmedRef) && e.Type == JournalEntryType.SalesReturn);

        if (journalEntry == null)
        {
            var matchedOrder = await _db.Orders
                .Include(o => o.Items).ThenInclude(i => i.Product)
                .Include(o => o.Customer)
                .FirstOrDefaultAsync(o => o.OrderNumber == trimmedRef);

            if (matchedOrder != null && (matchedOrder.Status == OrderStatus.PartiallyReturned || matchedOrder.Status == OrderStatus.Returned || matchedOrder.Items.Any(i => i.ReturnedQuantity > 0)))
            {
                var returnedItems = matchedOrder.Items.Where(i => i.ReturnedQuantity > 0).ToList();
                decimal refAmount = returnedItems.Sum(i => i.ReturnedQuantity * i.UnitPrice);
                await _accounting.PostPartialSalesReturnAsync(matchedOrder, returnedItems, refAmount, dto.RefundAccountId, overrideReference: $"{matchedOrder.OrderNumber}-RTN", overrideDate: dto.ReturnDate ?? TimeHelper.GetEgyptTime());
                return;
            }

            throw new KeyNotFoundException("Sales return entry not found.");
        }

        var order = journalEntry.Order;
        var now = TimeHelper.GetEgyptTime();

        var oldMovements = await _db.InventoryMovements
            .Where(m => m.Reference == trimmedRef && m.Type == InventoryMovementType.ReturnIn)
            .ToListAsync();

        if (!oldMovements.Any() && order != null)
        {
            var candidateMovements = await _db.InventoryMovements
                .Where(m => m.Reference == order.OrderNumber && m.Type == InventoryMovementType.ReturnIn)
                .ToListAsync();

            oldMovements = candidateMovements
                .Where(m => Math.Abs((m.CreatedAt - journalEntry.EntryDate).TotalMinutes) < 5)
                .ToList();
        }

        var strategy = _db.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async () =>
        {
            await using var tx = await _db.Database.BeginTransactionAsync();
            try
            {
                foreach (var mov in oldMovements)
                {
                    if (mov.ProductId > 0)
                    {
                        await _inventory.LogMovementAsync(
                            InventoryMovementType.Sale,
                            -mov.Quantity,
                            mov.ProductId,
                            mov.ProductVariantId,
                            mov.Reference,
                            $"Revert Return: {reference}",
                            updatedByUserId,
                            0,
                            order?.Source ?? OrderSource.POS,
                            autoSave: false,
                            ignoreIdempotency: true
                        );
                        if (order?.Source == OrderSource.Website && mov.ProductVariantId.HasValue && mov.Quantity > 0)
                        {
                            await AdjustWebsiteQuotaAsync(mov.ProductVariantId.Value, -(int)mov.Quantity);
                        }
                    }
                }

                if (order != null)
                {
                    foreach (var mov in oldMovements)
                    {
                        var line = order.Items.FirstOrDefault(i => i.ProductId == mov.ProductId && i.ProductVariantId == mov.ProductVariantId);
                        if (line != null)
                        {
                            line.ReturnedQuantity = Math.Max(0, line.ReturnedQuantity - mov.Quantity);
                        }
                    }
                }

                _db.InventoryMovements.RemoveRange(oldMovements);
                _db.JournalLines.RemoveRange(journalEntry.Lines);
                _db.JournalEntries.Remove(journalEntry);

                // Clean up any orphaned WH-RTN courier-to-warehouse transfer entry linked to this order so CourierInventory never goes negative
                if (order != null)
                {
                    var orphanedWhTransfers = await _db.JournalEntries
                        .Include(e => e.Lines)
                        .Where(e => e.OrderId == order.Id && e.Reference != null && e.Reference.Contains("-WH-RTN-"))
                        .ToListAsync();
                    if (orphanedWhTransfers.Any())
                    {
                        _db.JournalLines.RemoveRange(orphanedWhTransfers.SelectMany(e => e.Lines));
                        _db.JournalEntries.RemoveRange(orphanedWhTransfers);
                    }
                }
                await _db.SaveChangesAsync();

                var newReturnItems = dto.Items.Where(i => i.Quantity > 0).ToList();
                if (!newReturnItems.Any() && order != null)
                {
                    if (order.Items.All(i => i.ReturnedQuantity == 0))
                    {
                        order.Status = order.Source == OrderSource.POS ? OrderStatus.Confirmed : OrderStatus.Delivered;
                        order.PaymentStatus = PaymentStatus.Paid;
                    }
                    else if (order.Items.Any(i => i.ReturnedQuantity > 0))
                    {
                        order.Status = OrderStatus.PartiallyReturned;
                    }

                    var editReturnUser1 = await ResolveUserNameAsync(updatedByUserId);
                    order.StatusHistory.Add(new OrderStatusHistory {
                        Status = order.Status,
                        Note = $"[حذف مرتجع] {dto.Reason}: {dto.Note}",
                        ChangedByUserId = updatedByUserId,
                        ChangedByName = editReturnUser1,
                        CreatedAt = now
                    });
                    order.UpdatedAt = now;
                    await _db.SaveChangesAsync();
                }
                else if (newReturnItems.Any())
                {
                    var returnDate = dto.ReturnDate ?? now;

                    if (order != null)
                    {
                        var returnedOrderItems = new List<OrderItem>();
                        decimal refundAmount = 0;
                        var itemsTotal = order.Items.Sum(i => i.TotalPrice) > 0 ? order.Items.Sum(i => i.TotalPrice) : 1;
                        decimal netPaidForItems = Math.Max(0, order.TotalAmount - order.DeliveryFee);
                        decimal returnRatio = itemsTotal > 0 ? Math.Min(1m, netPaidForItems / itemsTotal) : 1m;

                        foreach (var req in newReturnItems)
                        {
                            var line = order.Items.FirstOrDefault(i => i.ProductId == req.ProductId && i.ProductVariantId == req.ProductVariantId);
                            if (line == null) 
                            {
                                var matchingProducts = order.Items.Where(i => i.ProductId == req.ProductId).ToList();
                                if (matchingProducts.Count == 1)
                                {
                                    line = matchingProducts.First();
                                }
                                else
                                {
                                    throw new InvalidOperationException($"Cannot find matching item in order to return for product ID {req.ProductId} and variant ID {req.ProductVariantId}. The variant might have been changed inappropriately.");
                                }
                            }

                            int maxCanReturn = line.Quantity - line.ReturnedQuantity;
                            if (req.Quantity > maxCanReturn) 
                               throw new InvalidOperationException($"Cannot return {req.Quantity} for item {line.ProductNameAr}. Already returned: {line.ReturnedQuantity}. Max remaining: {maxCanReturn}.");

                            var itemTotalReturn = Math.Round((line.TotalPrice * ((decimal)req.Quantity / line.Quantity)) * returnRatio, 2);
                            var itemVatReturn = Math.Round(line.ItemVatAmount * ((decimal)req.Quantity / line.Quantity), 2);
                            
                            refundAmount += itemTotalReturn;
                            line.ReturnedQuantity += req.Quantity;

                            var returnClone = new OrderItem
                            {
                                ProductId = line.ProductId,
                                ProductVariantId = line.ProductVariantId,
                                ProductNameAr = line.ProductNameAr,
                                Quantity = req.Quantity,
                                UnitPrice = line.UnitPrice,
                                OriginalUnitPrice = line.OriginalUnitPrice > 0 ? line.OriginalUnitPrice : line.UnitPrice,
                                HasTax = line.HasTax,
                                VatRateApplied = line.VatRateApplied,
                                TotalPrice = itemTotalReturn,
                                ItemVatAmount = itemVatReturn,
                                Product = line.Product
                            };
                            returnedOrderItems.Add(returnClone);

                            bool isUpdatedReturnDamaged = dto.Reason?.Contains("تالف", StringComparison.OrdinalIgnoreCase) == true ||
                                                          dto.Reason?.Contains("damaged", StringComparison.OrdinalIgnoreCase) == true ||
                                                          dto.Note?.Contains("تالف", StringComparison.OrdinalIgnoreCase) == true ||
                                                          dto.Note?.Contains("damaged", StringComparison.OrdinalIgnoreCase) == true;

                            await _inventory.LogMovementAsync(
                                InventoryMovementType.ReturnIn,
                                req.Quantity, line.ProductId, line.ProductVariantId,
                                trimmedRef, $"Return: {req.Quantity} units (Updated)", updatedByUserId,
                                0,
                                order.Source,
                                autoSave: false,
                                ignoreIdempotency: true,
                                isDamaged: isUpdatedReturnDamaged
                            );
                            if (order.Source == OrderSource.Website && !isUpdatedReturnDamaged && line.ProductVariantId.HasValue)
                            {
                                await AdjustWebsiteQuotaAsync(line.ProductVariantId.Value, req.Quantity);
                            }
                        }

                        if (order.Items.All(i => i.Quantity == i.ReturnedQuantity))
                        {
                            order.Status = OrderStatus.Returned;
                            order.PaymentStatus = PaymentStatus.Refunded;
                        }
                        else if (order.Items.Any(i => i.ReturnedQuantity > 0))
                        {
                            order.Status = OrderStatus.PartiallyReturned;
                        }
                        else
                        {
                            order.Status = order.Source == OrderSource.POS ? OrderStatus.Confirmed : OrderStatus.Delivered;
                            order.PaymentStatus = PaymentStatus.Paid;
                        }

                        var editReturnUser2 = await ResolveUserNameAsync(updatedByUserId);
                        order.StatusHistory.Add(new OrderStatusHistory {
                            Status = order.Status,
                            Note = $"[تعديل مرتجع] {dto.Reason}: {dto.Note}",
                            ChangedByUserId = updatedByUserId,
                            ChangedByName = editReturnUser2,
                            CreatedAt = returnDate
                        });

                        order.UpdatedAt = returnDate;

                        await _db.SaveChangesAsync();

                        bool refundToStoreCredit = dto.RefundMethod == PaymentMethod.CustomerBalance;
                        await _accounting.PostPartialSalesReturnAsync(
                            order, 
                            returnedOrderItems, 
                            refundAmount, 
                            dto.RefundAccountId, 
                            refundToStoreCredit, 
                            overrideReference: trimmedRef, 
                            overrideDate: returnDate
                        );
                    }
                    else
                    {
                        decimal totalCost = 0;
                        var directItems = new List<DirectReturnItemDto>();

                        foreach (var req in newReturnItems)
                        {
                            var product = await _db.Products.FindAsync(req.ProductId);
                            if (product == null) continue;

                            directItems.Add(new DirectReturnItemDto(
                                req.ProductId,
                                req.ProductVariantId,
                                req.Quantity,
                                req.UnitPrice,
                                product.HasTax,
                                product.VatRate
                            ));

                            await _inventory.LogMovementAsync(
                                InventoryMovementType.ReturnIn,
                                req.Quantity, req.ProductId, req.ProductVariantId,
                                trimmedRef, $"Direct Return: {dto.Reason} (Updated)", updatedByUserId,
                                0,
                                OrderSource.POS,
                                autoSave: false,
                                isDamaged: dto.Reason?.Contains("تالف", StringComparison.OrdinalIgnoreCase) == true || 
                                           dto.Reason?.Contains("damaged", StringComparison.OrdinalIgnoreCase) == true ||
                                           dto.Note?.Contains("تالف", StringComparison.OrdinalIgnoreCase) == true ||
                                           dto.Note?.Contains("damaged", StringComparison.OrdinalIgnoreCase) == true
                            );

                            totalCost += (product.CostPrice ?? 0) * req.Quantity;
                        }

                        await _db.SaveChangesAsync();

                        var directDto = new DirectReturnDto(
                            dto.CustomerId,
                            dto.CustomerName,
                            string.Empty,
                            directItems,
                            dto.RefundMethod ?? PaymentMethod.Cash,
                            dto.RefundAccountId,
                            dto.Reason,
                            dto.Note
                        );

                        await _accounting.PostDirectSalesReturnAsync(directDto, trimmedRef, totalCost, overrideDate: returnDate);
                    }
                }
                else
                {
                    if (order != null)
                    {
                        order.Status = order.Source == OrderSource.POS ? OrderStatus.Confirmed : OrderStatus.Delivered;
                        order.PaymentStatus = PaymentStatus.Paid;
                        var cancelReturnUser = await ResolveUserNameAsync(updatedByUserId);
                        order.StatusHistory.Add(new OrderStatusHistory {
                            Status = order.Status,
                            Note = $"[إلغاء المرتجع بالكامل]: {dto.Note}",
                            ChangedByUserId = updatedByUserId,
                            ChangedByName = cancelReturnUser,
                            CreatedAt = now
                        });
                        await _db.SaveChangesAsync();
                    }
                }

                await tx.CommitAsync();
            }
            catch { await tx.RollbackAsync(); throw; }
        });
    }

    public async Task<bool> MarkReviewRequestedAsync(int orderId, int itemId)
    {
        var item = await _db.OrderItems.FirstOrDefaultAsync(i => i.OrderId == orderId && i.Id == itemId);
        if (item == null) return false;

        item.ReviewRequested = true;
        await _db.SaveChangesAsync();
        return true;
    }

    private static int GetEffectiveOnlineStock(int rawStock, ProductVariant? variant, OrderSource source) =>
        (source == OrderSource.Website && variant?.MaxOnlineStock != null)
            ? Math.Max(0, Math.Min(rawStock, variant.MaxOnlineStock.Value))
            : rawStock;

    /// <summary>
    /// Atomically adjusts remaining Website online allocation (`MaxOnlineStock`) when set (non-null).
    /// Leaves null ("unlimited / full warehouse stock") untouched.
    /// </summary>
    private async Task AdjustWebsiteQuotaAsync(int variantId, int delta, bool enforceNonNegative = false, bool allowBackorders = false)
    {
        if (delta == 0) return;

        if (delta < 0)
        {
            int qtyToDeduct = -delta;
            if (enforceNonNegative && !allowBackorders)
            {
                int affected = await _db.Database.ExecuteSqlInterpolatedAsync(
                    $"UPDATE `ProductVariants` SET `MaxOnlineStock` = `MaxOnlineStock` - {qtyToDeduct} WHERE `Id` = {variantId} AND `MaxOnlineStock` IS NOT NULL AND `MaxOnlineStock` >= {qtyToDeduct}");
                if (affected == 0)
                {
                    var currentVar = await _db.ProductVariants
                        .AsNoTracking()
                        .Include(v => v.Product)
                        .FirstOrDefaultAsync(v => v.Id == variantId);
                    if (currentVar?.MaxOnlineStock != null)
                    {
                        int rem = Math.Max(0, currentVar.MaxOnlineStock.Value);
                        throw new ArgumentException(_t.Get("Orders.StockUnavailable", qtyToDeduct, currentVar.Product?.NameAr ?? "", rem));
                    }
                    return;
                }
            }
            else
            {
                await _db.Database.ExecuteSqlInterpolatedAsync(
                    $"UPDATE `ProductVariants` SET `MaxOnlineStock` = GREATEST(0, `MaxOnlineStock` - {qtyToDeduct}) WHERE `Id` = {variantId} AND `MaxOnlineStock` IS NOT NULL");
            }
        }
        else
        {
            await _db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE `ProductVariants` SET `MaxOnlineStock` = `MaxOnlineStock` + {delta} WHERE `Id` = {variantId} AND `MaxOnlineStock` IS NOT NULL");
        }

        var tracked = _db.ChangeTracker.Entries<ProductVariant>().FirstOrDefault(e => e.Entity.Id == variantId);
        if (tracked != null && tracked.Entity.MaxOnlineStock.HasValue)
        {
            int updatedCap = Math.Max(0, tracked.Entity.MaxOnlineStock.Value + delta);
            tracked.Entity.MaxOnlineStock = updatedCap;
            tracked.OriginalValues[nameof(ProductVariant.MaxOnlineStock)] = updatedCap;
            tracked.Property(x => x.MaxOnlineStock).IsModified = false;
        }
    }

    private static bool IsCategoryExcluded(string? excludedCategoryIds, int? productCatId, Dictionary<int, int?> allCategories)
    {
        if (string.IsNullOrWhiteSpace(excludedCategoryIds) || !productCatId.HasValue) return false;
        var ids = excludedCategoryIds.Split(new[] { ',', ';', ' ', '[', ']', '"' }, StringSplitOptions.RemoveEmptyEntries)
                                     .Select(s => int.TryParse(s.Trim(), out int id) ? id : 0)
                                     .Where(id => id > 0)
                                     .ToHashSet();
        if (ids.Count == 0) return false;
        int? current = productCatId;
        while (current.HasValue)
        {
            if (ids.Contains(current.Value)) return true;
            current = allCategories.GetValueOrDefault(current.Value);
        }
        return false;
    }

    // ════════════════════════════════════════════════════════════════════════
    // ONLINE STORE DASHBOARD: SERVER-SIDE FILTERED QUERY, SUMMARY & FACETS
    // ════════════════════════════════════════════════════════════════════════

    private static readonly Regex CancelReasonPrefixRegex = new(@"^سبب الإلغاء:\s*", RegexOptions.Compiled);
    private static readonly Regex ReturnReasonExplicitRegex = new(@"(?:سبب (?:المرتجع|الإرجاع|الاسترجاع)):\s*([^\n\r|]+)", RegexOptions.Compiled);
    private static readonly Regex ReturnReqRefRegex = new(@"طلب (?:استرجاع )?#(\d+)", RegexOptions.Compiled);

    private sealed record ReturnReqLite(int Id, int OrderId, string Reason, string? CustomerNotes);

    public async Task<PaginatedResult<OrderSummaryDto>> QueryOnlineStoreOrdersAsync(OnlineOrderQueryRequest request, int? isolatedBranchId = null)
    {
        int page = Math.Max(1, request.Page);
        int pageSize = Math.Clamp(request.PageSize, 1, 500);

        var query = await BuildOnlineStoreFilteredQueryAsync(request, isolatedBranchId, applyStatusPill: true);
        var total = await query.CountAsync();

        bool isReturnStatusFilter = string.Equals(request.Status, "Returned", StringComparison.OrdinalIgnoreCase) ||
                                    string.Equals(request.Status, "PartiallyReturned", StringComparison.OrdinalIgnoreCase) ||
                                    string.Equals(request.Status, "ReturnInShipping", StringComparison.OrdinalIgnoreCase);

        if (!string.IsNullOrEmpty(request.OrderBy) && request.OrderBy.Equals("updatedAt", StringComparison.OrdinalIgnoreCase))
        {
            query = request.Descending
                ? query.OrderByDescending(o => o.StatusHistory.Where(h => h.Status == o.Status).Max(h => (DateTime?)h.CreatedAt) ?? o.UpdatedAt ?? o.CreatedAt)
                : query.OrderBy(o => o.StatusHistory.Where(h => h.Status == o.Status).Max(h => (DateTime?)h.CreatedAt) ?? o.UpdatedAt ?? o.CreatedAt);
        }
        else if (isReturnStatusFilter)
        {
            query = query.OrderByDescending(o => o.StatusHistory.Where(h => h.Status == o.Status).Max(h => (DateTime?)h.CreatedAt) ?? o.UpdatedAt ?? o.CreatedAt);
        }
        else
        {
            query = query.OrderByDescending(o => o.CreatedAt);
        }

        var items = (await ProjectOrderSummary(
            query.Skip((page - 1) * pageSize).Take(pageSize)
        ).ToListAsync())
        .Select(item => string.IsNullOrWhiteSpace(item.OrderNumber) ? item : item with { ShareHash = GenerateOrderHash(item.OrderNumber) })
        .ToList();

        return new PaginatedResult<OrderSummaryDto>(items, total, page, pageSize, Math.Max(1, (int)Math.Ceiling(total / (double)pageSize)));
    }

    public async Task<OnlineStoreDashboardSummaryDto> GetOnlineStoreDashboardSummaryAsync(OnlineOrderQueryRequest request, int? isolatedBranchId = null)
    {
        List<int>? preResolvedCustomerIds = null;
        if (!string.IsNullOrWhiteSpace(request.Search))
        {
            var s = request.Search.Trim().TrimStart('#').Trim();
            bool looksLikeOrderPrefix = s.StartsWith("SPT-", StringComparison.OrdinalIgnoreCase) ||
                                        s.StartsWith("ORD-", StringComparison.OrdinalIgnoreCase) ||
                                        s.StartsWith("POS-", StringComparison.OrdinalIgnoreCase);
            preResolvedCustomerIds = looksLikeOrderPrefix
                ? new List<int>()
                : await _customerService.SearchCustomerIdsAsync(s);
        }

        var filteredQuery = await BuildOnlineStoreFilteredQueryAsync(request, isolatedBranchId, applyStatusPill: true, preResolvedCustomerIds: preResolvedCustomerIds);

        bool hasStatusPill = (!string.IsNullOrWhiteSpace(request.Status) && !request.Status.Equals("all", StringComparison.OrdinalIgnoreCase))
                             || request.FulfillmentType.HasValue;

        var nonStatusQuery = hasStatusPill
            ? await BuildOnlineStoreFilteredQueryAsync(request, isolatedBranchId, applyStatusPill: false, preResolvedCustomerIds: preResolvedCustomerIds)
            : filteredQuery;

        var now = TimeHelper.GetEgyptTime();
        var slaDelayedCutoff = now.AddHours(-24);
        var slaWarningCutoff = now.AddHours(-12);

        // 1. Flat SQL Aggregation on Orders table (fast, index-friendly)
        var orderAgg = await filteredQuery
            .GroupBy(_ => 1)
            .Select(g => new
            {
                TotalOrdersCount = g.Count(),
                TotalAmountSum = g.Sum(o => (decimal?)o.TotalAmount) ?? 0m,
                GrossProductFromSubTotal = g.Sum(o => o.Status != OrderStatus.Cancelled && o.SubTotal > 0 ? o.SubTotal : 0m),
                DeliveryRevenue = g.Sum(o => o.Status != OrderStatus.Cancelled ? o.DeliveryFee : 0m),
                SalesReturnsFromSubTotal = g.Sum(o => (o.Status == OrderStatus.Returned || o.Status == OrderStatus.ReturnInShipping) && o.SubTotal > 0 ? o.SubTotal : 0m),
                TotalDiscount = g.Sum(o => (o.Status == OrderStatus.Delivered || o.Status == OrderStatus.PartiallyReturned || o.Status == OrderStatus.OutForDelivery || o.Status == OrderStatus.Confirmed || o.Status == OrderStatus.Pending)
                    ? (o.DiscountAmount + o.TemporalDiscount)
                    : 0m),
                OrdersWithDiscountCount = g.Sum(o => (o.DiscountAmount > 0 || o.TemporalDiscount > 0 || o.LoyaltyDiscountAmount > 0) ? 1 : 0),

                DeliveredCount = g.Sum(o => o.Status == OrderStatus.Delivered ? 1 : 0),
                DeliveredAmount = g.Sum(o => o.Status == OrderStatus.Delivered ? o.TotalAmount : 0m),
                DeliveredProductsNetAmount = g.Sum(o => o.Status == OrderStatus.Delivered
                    ? (o.TotalAmount > o.DeliveryFee ? o.TotalAmount - o.DeliveryFee : 0m)
                    : 0m),
                DeliveredDeliveryFeesAmount = g.Sum(o => o.Status == OrderStatus.Delivered ? o.DeliveryFee : 0m),
                CancelledCount = g.Sum(o => o.Status == OrderStatus.Cancelled ? 1 : 0),
                CancelledAmount = g.Sum(o => o.Status == OrderStatus.Cancelled ? o.TotalAmount : 0m),
                ReturnedCount = g.Sum(o => (o.Status == OrderStatus.Returned || o.Status == OrderStatus.PartiallyReturned || o.Status == OrderStatus.ReturnInShipping) ? 1 : 0),
                ReturnedOrdersAmount = g.Sum(o => (o.Status == OrderStatus.Returned || o.Status == OrderStatus.PartiallyReturned || o.Status == OrderStatus.ReturnInShipping) ? o.TotalAmount : 0m),
                InTransitCount = g.Sum(o => o.Status == OrderStatus.OutForDelivery ? 1 : 0),
                InTransitAmount = g.Sum(o => o.Status == OrderStatus.OutForDelivery ? o.TotalAmount : 0m),

                CodCount = g.Sum(o => o.PaymentMethod == PaymentMethod.Cash ? 1 : 0),
                CodAmount = g.Sum(o => o.PaymentMethod == PaymentMethod.Cash ? o.TotalAmount : 0m),
                PrepaidCount = g.Sum(o => o.PaymentMethod != PaymentMethod.Cash ? 1 : 0),
                PrepaidAmount = g.Sum(o => o.PaymentMethod != PaymentMethod.Cash ? o.TotalAmount : 0m),

                SlaDelayedCount = g.Sum(o => (o.Status != OrderStatus.Delivered && o.Status != OrderStatus.Cancelled && o.Status != OrderStatus.Returned && o.Status != OrderStatus.CourierCompensated && o.CreatedAt <= slaDelayedCutoff) ? 1 : 0),
                SlaWarningCount = g.Sum(o => (o.Status != OrderStatus.Delivered && o.Status != OrderStatus.Cancelled && o.Status != OrderStatus.Returned && o.Status != OrderStatus.CourierCompensated && o.CreatedAt > slaDelayedCutoff && o.CreatedAt <= slaWarningCutoff) ? 1 : 0)
            })
            .FirstOrDefaultAsync();

        int totalOrdersCount = orderAgg?.TotalOrdersCount ?? 0;

        // 2. OrderItems aggregation (total line items + fallback SubTotal sum when Order.SubTotal == 0)
        var filteredOrderIds = filteredQuery.Select(o => o.Id);
        var itemAgg = totalOrdersCount == 0
            ? null
            : await _db.OrderItems
                .AsNoTracking()
                .Where(i => filteredOrderIds.Contains(i.OrderId))
                .Select(i => new
                {
                    i.TotalPrice,
                    OrderSubTotal = i.Order.SubTotal,
                    OrderStatus = i.Order.Status
                })
                .GroupBy(_ => 1)
                .Select(g => new
                {
                    TotalItemsCount = g.Count(),
                    MissingSubTotalNonCancelled = g.Sum(x => (x.OrderSubTotal <= 0 && x.OrderStatus != OrderStatus.Cancelled) ? x.TotalPrice : 0m),
                    MissingSubTotalReturns = g.Sum(x => (x.OrderSubTotal <= 0 && (x.OrderStatus == OrderStatus.Returned || x.OrderStatus == OrderStatus.ReturnInShipping)) ? x.TotalPrice : 0m)
                })
                .FirstOrDefaultAsync();

        decimal grossProductSales = (orderAgg?.GrossProductFromSubTotal ?? 0m) + (itemAgg?.MissingSubTotalNonCancelled ?? 0m);
        decimal deliveryRevenue = orderAgg?.DeliveryRevenue ?? 0m;
        decimal grossSales = grossProductSales + deliveryRevenue;
        decimal salesReturnsAmount = (orderAgg?.SalesReturnsFromSubTotal ?? 0m) + (itemAgg?.MissingSubTotalReturns ?? 0m);
        decimal totalDiscount = orderAgg?.TotalDiscount ?? 0m;
        decimal netSales = grossProductSales - salesReturnsAmount - totalDiscount;

        int deliveredCount = orderAgg?.DeliveredCount ?? 0;
        decimal deliveredAmount = orderAgg?.DeliveredAmount ?? 0m;
        int cancelledCount = orderAgg?.CancelledCount ?? 0;
        decimal cancelledAmount = orderAgg?.CancelledAmount ?? 0m;
        int returnedCount = orderAgg?.ReturnedCount ?? 0;
        decimal returnedOrdersAmount = orderAgg?.ReturnedOrdersAmount ?? 0m;
        int inTransitCount = orderAgg?.InTransitCount ?? 0;
        decimal inTransitAmount = orderAgg?.InTransitAmount ?? 0m;

        int activePipelineCount = Math.Max(0, totalOrdersCount - deliveredCount - returnedCount - cancelledCount);
        decimal activePipelineAmount = Math.Max(0m, grossSales - netSales - salesReturnsAmount);

        // 3. Partial/Full returns breakdown (only scans orders with returns or returned items)
        int partialReturnsCount = 0;
        decimal partialReturnsAmount = 0m;
        int returnFullCount = 0;
        decimal returnFullAmount = 0m;
        int returnPartialCount = 0;
        decimal returnPartialAmount = 0m;

        if (totalOrdersCount > 0)
        {
            var returnAwareRows = await filteredQuery
                .Where(o => o.Status == OrderStatus.Returned ||
                            o.Status == OrderStatus.PartiallyReturned ||
                            o.Status == OrderStatus.ReturnInShipping ||
                            o.Items.Any(i => i.ReturnedQuantity > 0))
                .Select(o => new
                {
                    o.TotalAmount,
                    RetAmt = o.Items.Sum(i => (decimal?)i.ReturnedQuantity * i.UnitPrice) ?? 0m
                })
                .ToListAsync();

            foreach (var r in returnAwareRows)
            {
                if (r.RetAmt > 0)
                {
                    partialReturnsCount++;
                    partialReturnsAmount += r.RetAmt;
                }

                if (r.RetAmt <= 0)
                {
                    returnFullCount++;
                    returnFullAmount += r.TotalAmount;
                }
                else if (r.RetAmt < r.TotalAmount)
                {
                    returnPartialCount++;
                    returnPartialAmount += r.RetAmt;
                }
                else
                {
                    returnFullCount++;
                    returnFullAmount += r.RetAmt;
                }
            }
        }

        // 4. Status Pill Counts (non-status filtered)
        var statusCountsRaw = await nonStatusQuery
            .GroupBy(o => o.Status)
            .Select(g => new { Status = g.Key, Count = g.Count() })
            .ToListAsync();

        var pickupCount = await nonStatusQuery.CountAsync(o => o.FulfillmentType == FulfillmentType.Pickup);
        int totalStoreOrdersCount = statusCountsRaw.Sum(s => s.Count);

        var statusCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
        {
            ["all"] = totalStoreOrdersCount,
            ["StorePickup"] = pickupCount
        };
        foreach (var sc in statusCountsRaw)
        {
            statusCounts[sc.Status.ToString()] = sc.Count;
        }

        // 5. Top 3 Governorates (from filteredQuery)
        var topGovernorates = new List<OnlineStoreGovernorateStatDto>();
        if (totalOrdersCount > 0)
        {
            var govRaw = await filteredQuery
                .Select(o => new
                {
                    City = o.DeliveryAddress != null ? o.DeliveryAddress.City : null,
                    o.FulfillmentType,
                    o.TotalAmount
                })
                .GroupBy(x => new { x.City, x.FulfillmentType })
                .Select(g => new
                {
                    g.Key.City,
                    g.Key.FulfillmentType,
                    Count = g.Count(),
                    TotalSales = g.Sum(x => (decimal?)x.TotalAmount) ?? 0m
                })
                .ToListAsync();

            topGovernorates = govRaw
                .GroupBy(x => !string.IsNullOrWhiteSpace(x.City)
                    ? x.City.Trim()
                    : (x.FulfillmentType == FulfillmentType.Pickup ? "استلام من الفرع" : "غير محدد"))
                .Select(g => new OnlineStoreGovernorateStatDto(
                    g.Key,
                    g.Sum(x => x.Count),
                    g.Sum(x => x.TotalSales)
                ))
                .OrderByDescending(g => g.Count)
                .ThenByDescending(g => g.TotalSales)
                .Take(3)
                .ToList();
        }

        // 6. Top 3 Payment Methods (from filteredQuery)
        var topPaymentMethods = new List<OnlineStorePaymentStatDto>();
        if (totalOrdersCount > 0)
        {
            var pmRaw = await filteredQuery
                .GroupBy(o => o.PaymentMethod)
                .Select(g => new
                {
                    Method = g.Key,
                    Count = g.Count(),
                    TotalAmount = g.Sum(o => (decimal?)o.TotalAmount) ?? 0m
                })
                .OrderByDescending(p => p.Count)
                .ThenByDescending(p => p.TotalAmount)
                .Take(3)
                .ToListAsync();

            topPaymentMethods = pmRaw
                .Select(p => new OnlineStorePaymentStatDto(p.Method.ToString(), p.Count, p.TotalAmount))
                .ToList();
        }

        // 7. Top Cancellation Reasons (when Cancelled orders are targeted)
        var topCancelReasons = new List<OnlineStoreCancelReasonStatDto>();
        bool isCancelledView = string.Equals(request.Status, "Cancelled", StringComparison.OrdinalIgnoreCase) ||
                               (request.Statuses != null && request.Statuses.Any(s => string.Equals(s, "Cancelled", StringComparison.OrdinalIgnoreCase)));
        if (isCancelledView && cancelledCount > 0)
        {
            var cancelledOrdersLite = await filteredQuery
                .Where(o => o.Status == OrderStatus.Cancelled)
                .Select(o => new
                {
                    o.Id,
                    o.Status,
                    o.TotalAmount,
                    o.AdminNotes,
                    History = o.StatusHistory
                        .OrderByDescending(h => h.CreatedAt)
                        .Select(h => new { h.Status, h.Note })
                        .ToList()
                })
                .ToListAsync();

            var reasonAgg = new Dictionary<string, (int Count, decimal Amount)>();
            foreach (var co in cancelledOrdersLite)
            {
                var histTuples = co.History.Select(h => (h.Status, h.Note));
                var reason = ExtractOrderReasonText(co.Status, co.AdminNotes, histTuples, null, null);
                var key = string.IsNullOrEmpty(reason) || reason == "N/A" ? "__UNSPECIFIED__" : reason;

                if (!reasonAgg.TryGetValue(key, out var cur))
                    cur = (0, 0m);
                cur.Count++;
                cur.Amount += co.TotalAmount;
                reasonAgg[key] = cur;
            }

            int totalCancelled = Math.Max(1, cancelledOrdersLite.Count);
            topCancelReasons = reasonAgg
                .Select(kvp => new OnlineStoreCancelReasonStatDto(
                    kvp.Key,
                    kvp.Value.Count,
                    kvp.Value.Amount,
                    Math.Round((double)kvp.Value.Count / totalCancelled * 100, 0).ToString("0") + "%"
                ))
                .OrderByDescending(r => r.Count)
                .ThenByDescending(r => r.Amount)
                .Take(5)
                .ToList();
        }

        return new OnlineStoreDashboardSummaryDto(
            TotalOrdersCount: totalOrdersCount,
            TotalStoreOrdersCount: totalStoreOrdersCount,
            TotalAmountSum: orderAgg?.TotalAmountSum ?? 0m,
            TotalItemsCount: itemAgg?.TotalItemsCount ?? 0,
            GrossProductSales: grossProductSales,
            DeliveryRevenue: deliveryRevenue,
            GrossSales: grossSales,
            SalesReturnsAmount: salesReturnsAmount,
            TotalDiscount: totalDiscount,
            NetSales: netSales,
            OrdersWithDiscountCount: orderAgg?.OrdersWithDiscountCount ?? 0,
            DeliveredCount: deliveredCount,
            DeliveredAmount: deliveredAmount,
            CancelledCount: cancelledCount,
            CancelledAmount: cancelledAmount,
            ReturnedCount: returnedCount,
            ReturnedOrdersAmount: returnedOrdersAmount,
            InTransitCount: inTransitCount,
            InTransitAmount: inTransitAmount,
            ActivePipelineCount: activePipelineCount,
            ActivePipelineAmount: activePipelineAmount,
            PartialReturnsCount: partialReturnsCount,
            PartialReturnsAmount: partialReturnsAmount,
            ReturnFullCount: returnFullCount,
            ReturnFullAmount: returnFullAmount,
            ReturnPartialCount: returnPartialCount,
            ReturnPartialAmount: returnPartialAmount,
            CodCount: orderAgg?.CodCount ?? 0,
            CodAmount: orderAgg?.CodAmount ?? 0m,
            PrepaidCount: orderAgg?.PrepaidCount ?? 0,
            PrepaidAmount: orderAgg?.PrepaidAmount ?? 0m,
            SlaDelayedCount: orderAgg?.SlaDelayedCount ?? 0,
            SlaWarningCount: orderAgg?.SlaWarningCount ?? 0,
            StatusCounts: statusCounts,
            TopGovernorates: topGovernorates,
            TopPaymentMethods: topPaymentMethods,
            TopCancelReasons: topCancelReasons,
            DeliveredProductsNetAmount: orderAgg?.DeliveredProductsNetAmount ?? 0m,
            DeliveredDeliveryFeesAmount: orderAgg?.DeliveredDeliveryFeesAmount ?? 0m
        );
    }

    public async Task<OnlineOrderFacetResponse> GetOnlineStoreFilterFacetsAsync(OnlineOrderFacetRequest request, int? isolatedBranchId = null)
    {
        var column = (request.Column ?? string.Empty).Trim();
        int limit = Math.Clamp(request.Limit, 20, 1000);
        string search = request.Search?.Trim() ?? string.Empty;

        // Apply all active filters EXCEPT the column currently being inspected (Excel cascading UX)
        var query = await BuildOnlineStoreFilteredQueryAsync(request.Filter, isolatedBranchId, applyStatusPill: true, excludeColumnFilter: column);

        var values = new List<string>();
        bool hasMore = false;
        int totalDistinct = 0;

        switch (column)
        {
            case "status":
            {
                var raw = await query.Select(o => o.Status).Distinct().ToListAsync();
                values = raw.Select(s => s.ToString()).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
                totalDistinct = values.Count;
                break;
            }
            case "paymentMethod":
            {
                var raw = await query.Select(o => o.PaymentMethod).Distinct().ToListAsync();
                values = raw.Select(m => m.ToString()).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
                totalDistinct = values.Count;
                break;
            }
            case "governorate":
            {
                var raw = await query
                    .Select(o => new
                    {
                        City = o.DeliveryAddress != null ? o.DeliveryAddress.City : null,
                        o.FulfillmentType
                    })
                    .Distinct()
                    .ToListAsync();
                values = raw
                    .Select(x => !string.IsNullOrWhiteSpace(x.City)
                        ? x.City.Trim()
                        : (x.FulfillmentType == FulfillmentType.Pickup ? "استلام من الفرع" : "N/A"))
                    .Distinct(StringComparer.CurrentCultureIgnoreCase)
                    .OrderBy(x => x, StringComparer.CurrentCultureIgnoreCase)
                    .ToList();
                totalDistinct = values.Count;
                break;
            }
            case "orderNumber":
            {
                var q = query.Select(o => o.OrderNumber).Distinct();
                if (!string.IsNullOrEmpty(search))
                    q = q.Where(x => x.Contains(search));
                totalDistinct = await q.CountAsync();
                values = await q.OrderByDescending(x => x).Take(limit).ToListAsync();
                hasMore = totalDistinct > limit;
                break;
            }
            case "customerName":
            {
                var baseNamesQ = query
                    .Select(o => o.Customer != null ? o.Customer.FullName : null)
                    .Where(n => n != null && n != "")
                    .Select(n => n!)
                    .Distinct();
                bool includeBlank = string.IsNullOrEmpty(search) &&
                    await query.AnyAsync(o => o.Customer == null || o.Customer.FullName == null || o.Customer.FullName == "");
                if (!string.IsNullOrEmpty(search))
                    baseNamesQ = baseNamesQ.Where(x => x.Contains(search));
                totalDistinct = await baseNamesQ.CountAsync() + (includeBlank ? 1 : 0);
                values = await baseNamesQ.OrderBy(x => x).Take(limit).ToListAsync();
                if (includeBlank && values.Count < limit)
                    values.Insert(0, "__BLANK__");
                hasMore = totalDistinct > limit;
                break;
            }
            case "subTotal":
            {
                var q = query
                    .Select(o => o.SubTotal > 0
                        ? o.SubTotal
                        : ((o.TotalAmount + o.DiscountAmount + o.TemporalDiscount - o.DeliveryFee) > 0
                            ? (o.TotalAmount + o.DiscountAmount + o.TemporalDiscount - o.DeliveryFee)
                            : 0m))
                    .Distinct();
                (values, hasMore, totalDistinct) = await ResolveNumericFacetAsync(q, search, limit);
                break;
            }
            case "deliveryFee":
            {
                var q = query.Select(o => o.DeliveryFee).Distinct();
                (values, hasMore, totalDistinct) = await ResolveNumericFacetAsync(q, search, limit);
                break;
            }
            case "discountAmount":
            {
                var q = query.Select(o => o.DiscountAmount + o.TemporalDiscount).Distinct();
                (values, hasMore, totalDistinct) = await ResolveNumericFacetAsync(q, search, limit);
                break;
            }
            case "totalAmount":
            {
                var q = query.Select(o => o.TotalAmount).Distinct();
                (values, hasMore, totalDistinct) = await ResolveNumericFacetAsync(q, search, limit);
                break;
            }
            case "cancelReason":
            {
                var orderIdsQ = query.Select(o => o.Id);
                var reqLookup = await LoadReturnRequestLookupAsync(orderIdsQ);
                var reqOrderIds = reqLookup.ByOrderId.Keys.ToList();

                bool hasNonReasonOrders = await query.AnyAsync(o =>
                    o.Status != OrderStatus.Cancelled &&
                    o.Status != OrderStatus.Returned &&
                    o.Status != OrderStatus.PartiallyReturned &&
                    o.Status != OrderStatus.ReturnInShipping &&
                    !reqOrderIds.Contains(o.Id));

                var reasonEligible = await query
                    .Where(o => o.Status == OrderStatus.Cancelled ||
                                o.Status == OrderStatus.Returned ||
                                o.Status == OrderStatus.PartiallyReturned ||
                                o.Status == OrderStatus.ReturnInShipping ||
                                reqOrderIds.Contains(o.Id))
                    .Select(o => new
                    {
                        o.Id,
                        o.Status,
                        o.AdminNotes,
                        History = o.StatusHistory.OrderByDescending(h => h.CreatedAt).Select(h => new { h.Status, h.Note }).ToList()
                    })
                    .ToListAsync();

                var distinctReasons = new HashSet<string>(StringComparer.Ordinal);
                if (hasNonReasonOrders) distinctReasons.Add("N/A");

                foreach (var o in reasonEligible)
                {
                    reqLookup.ByOrderId.TryGetValue(o.Id, out var reqInfo);
                    var reason = ExtractOrderReasonText(o.Status, o.AdminNotes, o.History.Select(h => (h.Status, h.Note)), reqInfo, reqLookup.ByReqId);
                    distinctReasons.Add(reason);
                }

                values = distinctReasons.OrderBy(x => x, StringComparer.CurrentCultureIgnoreCase).ToList();
                totalDistinct = values.Count;
                break;
            }
        }

        return new OnlineOrderFacetResponse(column, values, hasMore, totalDistinct);
    }

    private static string FormatFacetDecimal(decimal val)
    {
        return val.ToString("0.############################", System.Globalization.CultureInfo.InvariantCulture);
    }

    private static async Task<(List<string> Values, bool HasMore, int TotalDistinct)> ResolveNumericFacetAsync(
        IQueryable<decimal> distinctQuery,
        string search,
        int limit)
    {
        if (!string.IsNullOrWhiteSpace(search))
        {
            var clean = search.Replace(",", "").Trim();
            int distinctCount = await distinctQuery.CountAsync();
            if (distinctCount <= 5000)
            {
                var allVals = await distinctQuery.OrderBy(x => x).ToListAsync();
                var matched = allVals
                    .Select(FormatFacetDecimal)
                    .Where(s => s.Contains(clean, StringComparison.OrdinalIgnoreCase))
                    .ToList();
                return (matched.Take(limit).ToList(), matched.Count > limit, matched.Count);
            }

            if (decimal.TryParse(clean, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var parsed))
            {
                var exactQ = distinctQuery.Where(x => x == parsed || (x >= parsed && x < parsed + 1m));
                var matched = await exactQ.OrderBy(x => x).Take(limit + 1).ToListAsync();
                bool more = matched.Count > limit;
                int total = more ? await exactQ.CountAsync() : matched.Count;
                return (matched.Take(limit).Select(FormatFacetDecimal).ToList(), more, total);
            }
        }

        var rawAll = await distinctQuery.OrderBy(x => x).Take(limit + 1).ToListAsync();
        bool hasMore = rawAll.Count > limit;
        int totalDistinct = hasMore ? await distinctQuery.CountAsync() : rawAll.Count;
        return (rawAll.Take(limit).Select(FormatFacetDecimal).ToList(), hasMore, totalDistinct);
    }

    private async Task<IQueryable<Order>> BuildOnlineStoreFilteredQueryAsync(
        OnlineOrderQueryRequest request,
        int? isolatedBranchId,
        bool applyStatusPill = true,
        string? excludeColumnFilter = null,
        List<int>? preResolvedCustomerIds = null)
    {
        var query = _db.Orders.AsNoTracking();

        var source = request.Source ?? OrderSource.Website;
        query = query.Where(o => o.Source == source);

        if (isolatedBranchId.HasValue)
            query = query.Where(o => o.BranchId == isolatedBranchId.Value);
        if (request.WarehouseId.HasValue)
            query = query.Where(o => o.WarehouseId == request.WarehouseId.Value);

        // Hide courier settlement dummy return orders (-RTN) unless explicitly searched
        if (string.IsNullOrWhiteSpace(request.Search) || !request.Search.Trim().EndsWith("-RTN", StringComparison.OrdinalIgnoreCase))
        {
            query = query.Where(o => !o.OrderNumber.EndsWith("-RTN"));
        }

        // Top status pill filter
        bool isReturnStatusFilter = false;
        if (applyStatusPill && !string.IsNullOrWhiteSpace(request.Status) && !request.Status.Equals("all", StringComparison.OrdinalIgnoreCase))
        {
            if (request.Status.Equals("StorePickup", StringComparison.OrdinalIgnoreCase))
            {
                query = query.Where(o => o.FulfillmentType == FulfillmentType.Pickup);
            }
            else if (request.Status.Equals("Returned", StringComparison.OrdinalIgnoreCase))
            {
                isReturnStatusFilter = true;
                query = query.Where(o => o.Status == OrderStatus.Returned || o.Status == OrderStatus.PartiallyReturned);
            }
            else if (request.Status.Equals("ReturnInShipping", StringComparison.OrdinalIgnoreCase))
            {
                isReturnStatusFilter = true;
                query = query.Where(o => o.Status == OrderStatus.ReturnInShipping);
            }
            else if (Enum.TryParse<OrderStatus>(request.Status, true, out var parsedPillStatus))
            {
                isReturnStatusFilter = parsedPillStatus == OrderStatus.Returned || parsedPillStatus == OrderStatus.PartiallyReturned || parsedPillStatus == OrderStatus.ReturnInShipping;
                query = query.Where(o => o.Status == parsedPillStatus);
            }
        }

        if (applyStatusPill && request.FulfillmentType.HasValue)
        {
            query = query.Where(o => o.FulfillmentType == request.FulfillmentType.Value);
        }

        // Top global date filter (2 AM business day cutoff)
        if (request.FromDate.HasValue)
        {
            var startDate = request.FromDate.Value.Date.AddHours(TimeHelper.GetBusinessDayEndHour());
            if (isReturnStatusFilter)
            {
                query = query.Where(o => (o.StatusHistory.Where(h => h.Status == o.Status).Max(h => (DateTime?)h.CreatedAt) ?? o.UpdatedAt ?? o.CreatedAt) >= startDate);
            }
            else
            {
                query = query.Where(o => o.CreatedAt >= startDate);
            }
        }
        if (request.ToDate.HasValue)
        {
            var endOfBusinessDay = request.ToDate.Value.Date.AddDays(1).AddHours(TimeHelper.GetBusinessDayEndHour()).AddTicks(-1);
            if (isReturnStatusFilter)
            {
                query = query.Where(o => (o.StatusHistory.Where(h => h.Status == o.Status).Max(h => (DateTime?)h.CreatedAt) ?? o.UpdatedAt ?? o.CreatedAt) <= endOfBusinessDay);
            }
            else
            {
                query = query.Where(o => o.CreatedAt <= endOfBusinessDay);
            }
        }

        // Column CreatedAt date range filter
        if (request.CreatedFrom.HasValue)
        {
            var cStart = request.CreatedFrom.Value.Date;
            query = query.Where(o => o.CreatedAt >= cStart);
        }
        if (request.CreatedTo.HasValue)
        {
            var cEnd = request.CreatedTo.Value.Date.AddDays(1);
            query = query.Where(o => o.CreatedAt < cEnd);
        }

        // Column StatusChangedAt date range filter
        if (request.StatusFrom.HasValue)
        {
            var sStart = request.StatusFrom.Value.Date;
            query = query.Where(o => (o.StatusHistory.Where(h => h.Status == o.Status).Max(h => (DateTime?)h.CreatedAt) ?? o.UpdatedAt ?? o.CreatedAt) >= sStart);
        }
        if (request.StatusTo.HasValue)
        {
            var sEnd = request.StatusTo.Value.Date.AddDays(1);
            query = query.Where(o => (o.StatusHistory.Where(h => h.Status == o.Status).Max(h => (DateTime?)h.CreatedAt) ?? o.UpdatedAt ?? o.CreatedAt) < sEnd);
        }

        // Delivery date range filter (ActualDeliveryDate ?? Delivered History ?? CreatedAt, excluding pre-delivery and reverted-only orders)
        if (request.DeliveryFrom.HasValue || request.DeliveryTo.HasValue)
        {
            query = query.Where(o =>
                o.Status == OrderStatus.Delivered ||
                o.Status == OrderStatus.PartiallyReturned ||
                o.ActualDeliveryDate.HasValue ||
                o.StatusHistory.Any(h => h.Status == OrderStatus.Delivered));
        }
        if (request.DeliveryFrom.HasValue)
        {
            var dStart = request.DeliveryFrom.Value.Date;
            query = query.Where(o =>
                (o.ActualDeliveryDate
                 ?? o.StatusHistory.Where(h => h.Status == OrderStatus.Delivered).Max(h => (DateTime?)h.CreatedAt)
                 ?? o.CreatedAt) >= dStart);
        }
        if (request.DeliveryTo.HasValue)
        {
            var dEnd = request.DeliveryTo.Value.Date.AddDays(1);
            query = query.Where(o =>
                (o.ActualDeliveryDate
                 ?? o.StatusHistory.Where(h => h.Status == OrderStatus.Delivered).Max(h => (DateTime?)h.CreatedAt)
                 ?? o.CreatedAt) < dEnd);
        }

        // Search filter — resolve customer IDs first so Orders query avoids expensive LEFT JOIN Customers full-table scans
        if (!string.IsNullOrWhiteSpace(request.Search))
        {
            var s = request.Search.Trim().TrimStart('#').Trim();
            var isNumeric = int.TryParse(s, out var numericId);
            bool looksLikeOrderPrefix = s.StartsWith("SPT-", StringComparison.OrdinalIgnoreCase) ||
                                        s.StartsWith("ORD-", StringComparison.OrdinalIgnoreCase) ||
                                        s.StartsWith("POS-", StringComparison.OrdinalIgnoreCase);

            var matchingCustomerIds = preResolvedCustomerIds ?? (looksLikeOrderPrefix
                ? new List<int>()
                : await _customerService.SearchCustomerIdsAsync(s));

            if (matchingCustomerIds.Count > 0)
            {
                query = query.Where(o =>
                    o.OrderNumber.Contains(s) ||
                    (isNumeric && o.Id == numericId) ||
                    matchingCustomerIds.Contains(o.CustomerId));
            }
            else if (isNumeric)
            {
                query = query.Where(o => o.OrderNumber.Contains(s) || o.Id == numericId);
            }
            else
            {
                query = query.Where(o => o.OrderNumber.Contains(s));
            }
        }

        // Excel Column Filters
        if (excludeColumnFilter != "orderNumber" && request.OrderNumbers is { Count: > 0 })
        {
            var nums = request.OrderNumbers.Select(x => x.Trim()).Where(x => !string.IsNullOrEmpty(x)).Distinct().ToList();
            if (nums.Count > 0)
                query = query.Where(o => nums.Contains(o.OrderNumber));
        }

        if (excludeColumnFilter != "status" && request.Statuses is { Count: > 0 })
        {
            var stEnums = request.Statuses
                .Select(s => Enum.TryParse<OrderStatus>(s, true, out var parsed) ? (OrderStatus?)parsed : null)
                .Where(s => s.HasValue)
                .Select(s => s!.Value)
                .Distinct()
                .ToList();
            if (stEnums.Count > 0)
                query = query.Where(o => stEnums.Contains(o.Status));
        }

        if (excludeColumnFilter != "customerName" && request.CustomerNames is { Count: > 0 })
        {
            bool includeBlank = request.CustomerNames.Any(c => string.IsNullOrWhiteSpace(c) || c == "__BLANK__");
            var names = request.CustomerNames
                .Where(c => !string.IsNullOrWhiteSpace(c) && c != "__BLANK__")
                .Select(c => c.Trim())
                .Distinct()
                .ToList();

            query = query.Where(o =>
                (includeBlank && (o.Customer == null || o.Customer.FullName == null || o.Customer.FullName == "")) ||
                (names.Count > 0 && o.Customer != null && names.Contains(o.Customer.FullName)));
        }

        if (excludeColumnFilter != "governorate" && request.Governorates is { Count: > 0 })
        {
            bool includeNA = request.Governorates.Any(g => g == "N/A" || string.IsNullOrWhiteSpace(g));
            bool includePickup = request.Governorates.Any(g => g == "استلام من الفرع");
            var cities = request.Governorates
                .Where(g => !string.IsNullOrWhiteSpace(g) && g != "N/A" && g != "استلام من الفرع")
                .Distinct()
                .ToList();

            query = query.Where(o =>
                (includeNA && (o.DeliveryAddress == null || o.DeliveryAddress.City == null || o.DeliveryAddress.City == "") && o.FulfillmentType != FulfillmentType.Pickup) ||
                (includePickup && (((o.DeliveryAddress == null || o.DeliveryAddress.City == null || o.DeliveryAddress.City == "") && o.FulfillmentType == FulfillmentType.Pickup) || (o.DeliveryAddress != null && o.DeliveryAddress.City == "استلام من الفرع"))) ||
                (cities.Count > 0 && o.DeliveryAddress != null && o.DeliveryAddress.City != null && cities.Contains(o.DeliveryAddress.City)));
        }

        if (excludeColumnFilter != "paymentMethod" && request.PaymentMethods is { Count: > 0 })
        {
            var pmEnums = request.PaymentMethods
                .Select(m => Enum.TryParse<PaymentMethod>(m, true, out var parsed) ? (PaymentMethod?)parsed : null)
                .Where(m => m.HasValue)
                .Select(m => m!.Value)
                .Distinct()
                .ToList();
            if (pmEnums.Count > 0)
                query = query.Where(o => pmEnums.Contains(o.PaymentMethod));
        }

        if (excludeColumnFilter != "subTotal" && request.SubTotals is { Count: > 0 })
        {
            var targets = request.SubTotals.Distinct().ToList();
            query = query.Where(o => targets.Contains(
                o.SubTotal > 0
                    ? o.SubTotal
                    : ((o.TotalAmount + o.DiscountAmount + o.TemporalDiscount - o.DeliveryFee) > 0
                        ? (o.TotalAmount + o.DiscountAmount + o.TemporalDiscount - o.DeliveryFee)
                        : 0m)));
        }

        if (excludeColumnFilter != "deliveryFee" && request.DeliveryFees is { Count: > 0 })
        {
            var targets = request.DeliveryFees.Distinct().ToList();
            query = query.Where(o => targets.Contains(o.DeliveryFee));
        }

        if (excludeColumnFilter != "discountAmount" && request.DiscountAmounts is { Count: > 0 })
        {
            var targets = request.DiscountAmounts.Distinct().ToList();
            query = query.Where(o => targets.Contains(o.DiscountAmount + o.TemporalDiscount));
        }

        if (excludeColumnFilter != "totalAmount" && request.TotalAmounts is { Count: > 0 })
        {
            var targets = request.TotalAmounts.Distinct().ToList();
            query = query.Where(o => targets.Contains(o.TotalAmount));
        }

        if (excludeColumnFilter != "cancelReason" && request.CancelReasons is { Count: > 0 })
        {
            query = await ApplyCancelReasonFilterAsync(query, request.CancelReasons);
        }

        return query;
    }

    private async Task<(Dictionary<int, ReturnReqLite> ByOrderId, Dictionary<int, ReturnReqLite> ByReqId)> LoadReturnRequestLookupAsync(IQueryable<int> orderIdsQuery)
    {
        var reqs = await _db.ReturnExchangeRequests
            .AsNoTracking()
            .Where(r => orderIdsQuery.Contains(r.OrderId))
            .OrderByDescending(r => r.CreatedAt)
            .Select(r => new ReturnReqLite(r.Id, r.OrderId, r.Reason, r.CustomerNotes))
            .ToListAsync();

        var byOrder = new Dictionary<int, ReturnReqLite>();
        var byReq = new Dictionary<int, ReturnReqLite>();
        foreach (var r in reqs)
        {
            byOrder.TryAdd(r.OrderId, r);
            byReq.TryAdd(r.Id, r);
        }
        return (byOrder, byReq);
    }

    private async Task<IQueryable<Order>> ApplyCancelReasonFilterAsync(IQueryable<Order> query, List<string> selectedReasons)
    {
        var targetSet = selectedReasons.Select(r => r.Trim()).ToHashSet(StringComparer.Ordinal);
        bool includeNA = targetSet.Contains("N/A");

        var orderIdsQ = query.Select(o => o.Id);
        var reqLookup = await LoadReturnRequestLookupAsync(orderIdsQ);
        var reqOrderIds = reqLookup.ByOrderId.Keys.ToList();

        var reasonEligible = await query
            .Where(o => o.Status == OrderStatus.Cancelled ||
                        o.Status == OrderStatus.Returned ||
                        o.Status == OrderStatus.PartiallyReturned ||
                        o.Status == OrderStatus.ReturnInShipping ||
                        reqOrderIds.Contains(o.Id))
            .Select(o => new
            {
                o.Id,
                o.Status,
                o.AdminNotes,
                History = o.StatusHistory.OrderByDescending(h => h.CreatedAt).Select(h => new { h.Status, h.Note }).ToList()
            })
            .ToListAsync();

        var matchedEligibleIds = new List<int>();
        foreach (var o in reasonEligible)
        {
            reqLookup.ByOrderId.TryGetValue(o.Id, out var reqInfo);
            var reason = ExtractOrderReasonText(o.Status, o.AdminNotes, o.History.Select(h => (h.Status, h.Note)), reqInfo, reqLookup.ByReqId);
            if (targetSet.Contains(reason))
            {
                matchedEligibleIds.Add(o.Id);
            }
        }

        if (includeNA)
        {
            return query.Where(o =>
                matchedEligibleIds.Contains(o.Id) ||
                (o.Status != OrderStatus.Cancelled &&
                 o.Status != OrderStatus.Returned &&
                 o.Status != OrderStatus.PartiallyReturned &&
                 o.Status != OrderStatus.ReturnInShipping &&
                 !reqOrderIds.Contains(o.Id)));
        }

        return query.Where(o => matchedEligibleIds.Contains(o.Id));
    }

    private static string ExtractOrderReasonText(
        OrderStatus status,
        string? adminNotes,
        IEnumerable<(OrderStatus Status, string? Note)> statusHistory,
        ReturnReqLite? returnReq,
        Dictionary<int, ReturnReqLite>? reqById)
    {
        string? ExtractReturnReason()
        {
            if (returnReq != null)
            {
                var r = (returnReq.Reason ?? string.Empty).Trim();
                var cn = (returnReq.CustomerNotes ?? string.Empty).Trim();
                if (cn.StartsWith("[طلب إداري]:")) cn = cn["[طلب إداري]:".Length..].Trim();
                else if (cn.StartsWith("[طلب إداري يدوي]:")) cn = cn["[طلب إداري يدوي]:".Length..].Trim();

                if (!string.IsNullOrEmpty(r) && r != "سبب آخر") return r;
                if (!string.IsNullOrEmpty(cn)) return cn;
                if (!string.IsNullOrEmpty(r)) return r;
            }

            foreach (var h in statusHistory)
            {
                if (h.Status != OrderStatus.Returned && h.Status != OrderStatus.ReturnInShipping && h.Status != OrderStatus.PartiallyReturned)
                    continue;
                if (string.IsNullOrWhiteSpace(h.Note)) continue;
                var note = h.Note.Trim();

                if (note.Contains("[Website Action]:"))
                {
                    var idx = note.LastIndexOf("[Website Action]:", StringComparison.Ordinal);
                    var extracted = note[(idx + "[Website Action]:".Length)..].Trim();
                    if (!string.IsNullOrEmpty(extracted)) return extracted;
                }

                var m = ReturnReasonExplicitRegex.Match(note);
                if (m.Success && !string.IsNullOrWhiteSpace(m.Groups[1].Value))
                    return m.Groups[1].Value.Trim();

                if (reqById != null)
                {
                    var reqMatch = ReturnReqRefRegex.Match(note);
                    if (reqMatch.Success && int.TryParse(reqMatch.Groups[1].Value, out int reqId) && reqById.TryGetValue(reqId, out var linkedReq))
                    {
                        var r = (linkedReq.Reason ?? string.Empty).Trim();
                        var cn = (linkedReq.CustomerNotes ?? string.Empty).Trim();
                        if (cn.StartsWith("[طلب إداري]:")) cn = cn["[طلب إداري]:".Length..].Trim();
                        else if (cn.StartsWith("[طلب إداري يدوي]:")) cn = cn["[طلب إداري يدوي]:".Length..].Trim();

                        if (!string.IsNullOrEmpty(r) && r != "سبب آخر") return r;
                        if (!string.IsNullOrEmpty(cn)) return cn;
                        if (!string.IsNullOrEmpty(r)) return r;
                    }
                }

                if (!note.StartsWith("[مرتجع كامل]:") &&
                    !note.StartsWith("[مرتجع جزئي]:") &&
                    !note.StartsWith("تم الموافقة المبدئية") &&
                    !note.StartsWith("تم إنشاء الطلب"))
                {
                    var clean = note;
                    if (clean.StartsWith("سبب المرتجع:")) clean = clean["سبب المرتجع:".Length..].Trim();
                    else if (clean.StartsWith("سبب الإرجاع:")) clean = clean["سبب الإرجاع:".Length..].Trim();

                    if (!string.IsNullOrEmpty(clean) && !clean.StartsWith("[اشتري الان") && !clean.StartsWith("[Quick Order"))
                        return clean;
                }
            }

            if (!string.IsNullOrWhiteSpace(adminNotes))
            {
                var m = ReturnReasonExplicitRegex.Match(adminNotes);
                if (m.Success && !string.IsNullOrWhiteSpace(m.Groups[1].Value))
                    return m.Groups[1].Value.Trim();
            }

            return null;
        }

        string? ExtractCancelReason()
        {
            foreach (var h in statusHistory)
            {
                if (h.Status != OrderStatus.Cancelled || string.IsNullOrWhiteSpace(h.Note))
                    continue;
                if (h.Note.Trim() == "تم إنشاء الطلب") continue;
                var clean = CancelReasonPrefixRegex.Replace(h.Note.Trim(), "").Trim();
                if (!string.IsNullOrEmpty(clean) && !clean.StartsWith("[اشتري الان") && !clean.StartsWith("[Quick Order"))
                    return clean;
            }

            if (!string.IsNullOrWhiteSpace(adminNotes))
            {
                var parts = adminNotes.Split('|', StringSplitOptions.RemoveEmptyEntries)
                    .Select(p => p.Trim())
                    .Where(p => !string.IsNullOrEmpty(p) &&
                                !p.StartsWith("[اشتري الان") &&
                                !p.StartsWith("[Quick Order") &&
                                !p.StartsWith("[طلب إداري") &&
                                !p.StartsWith("[CostSale]"))
                    .ToList();
                if (parts.Count > 0)
                    return CancelReasonPrefixRegex.Replace(parts[^1], "").Trim();
            }

            return null;
        }

        if (status == OrderStatus.Returned || status == OrderStatus.ReturnInShipping || status == OrderStatus.PartiallyReturned)
        {
            return ExtractReturnReason() ?? "__UNSPECIFIED__";
        }

        if (status == OrderStatus.Cancelled)
        {
            return ExtractCancelReason() ?? "__UNSPECIFIED__";
        }

        var retR = ExtractReturnReason();
        if (!string.IsNullOrEmpty(retR)) return retR;

        var canR = ExtractCancelReason();
        if (!string.IsNullOrEmpty(canR)) return canR;

        return "N/A";
    }

    public async Task<OrderDetailDto> CloseCourierCompensationAsync(int orderId, CloseCourierCompensationDto dto, string updatedByUserId)
    {
        var order = await _db.Orders
            .Include(o => o.Items)
            .Include(o => o.StatusHistory)
            .Include(o => o.ShippingCompany)
            .FirstOrDefaultAsync(o => o.Id == orderId);

        if (order == null)
            throw new KeyNotFoundException("الطلب غير موجود");

        decimal itemsValue = order.TotalAmount > order.DeliveryFee
            ? order.TotalAmount - order.DeliveryFee
            : order.Items.Sum(i => Math.Max(0, i.Quantity - i.ReturnedQuantity) * i.UnitPrice);

        decimal compAmt = Math.Max(0m, dto.CompensationAmount);
        decimal lossAmt = Math.Max(0m, itemsValue - compAmt);

        string settlementTag = dto.IsInSettlement
            ? "ضمن تسوية الشحن"
            : (dto.CompensationAccountId.HasValue ? "شيت تعويضات منفصل (تم التحصيل بالخزنة/البنك)" : "شيت تعويضات منفصل");
        string compText = compAmt > 0 ? $"تعويض: {compAmt:N0} ج.م ({settlementTag})" : "بدون تعويض";
        string lossText = lossAmt > 0 ? $"خسارة شحن: {lossAmt:N0} ج.م" : "تعويض كامل";
        string reasonText = string.IsNullOrWhiteSpace(dto.Reason)
            ? "رفض استلام الطرد / مشكلة شحن (بدون إضافة للمخزن)"
            : dto.Reason.Trim();
        string fullNote = $"[تعويض/مشكلة شحن] {compText} | {lossText} | {reasonText}";

        var now = TimeHelper.GetEgyptTime();
        order.Status = OrderStatus.CourierCompensated;
        order.CourierCompensationAmount = compAmt;
        order.CourierLossAmount = lossAmt;
        order.CourierCompensationInSettlement = dto.IsInSettlement;
        order.UpdatedAt = now;
        order.AdminNotes = string.IsNullOrWhiteSpace(order.AdminNotes)
            ? fullNote
            : $"{order.AdminNotes} | {fullNote}";

        string? changedByName = null;
        if (!string.IsNullOrEmpty(updatedByUserId))
        {
            var u = await _db.Users.AsNoTracking().FirstOrDefaultAsync(x => x.Id == updatedByUserId);
            changedByName = u?.FullName ?? u?.UserName ?? updatedByUserId;
        }

        _db.OrderStatusHistories.Add(new OrderStatusHistory
        {
            OrderId = order.Id,
            Status = OrderStatus.CourierCompensated,
            Note = fullNote,
            ChangedByUserId = updatedByUserId,
            ChangedByName = changedByName,
            CreatedAt = now
        });

        // Close any open return/exchange requests on this order without restocking
        var openRequests = await _db.ReturnExchangeRequests
            .Where(r => r.OrderId == order.Id && (r.Status == ReturnExchangeStatus.Pending || r.Status == ReturnExchangeStatus.Approved))
            .ToListAsync();
        foreach (var req in openRequests)
        {
            req.Status = ReturnExchangeStatus.Completed;
            req.AdminNotes = string.IsNullOrWhiteSpace(req.AdminNotes) ? fullNote : $"{req.AdminNotes} | {fullNote}";
            req.UpdatedAt = now;
        }

        await _db.SaveChangesAsync();

        // 🛡️ FULL BALANCED COURIER COMPENSATION ACCOUNTING:
        // Closes Customer A/R / CourierInventory / ShippingCompany receivable, books compensation, and records exact loss in 52210!
        try
        {
            await _accounting.PostCourierCompensationAccountingAsync(
                order,
                compAmt,
                lossAmt,
                dto.IsInSettlement,
                dto.CompensationAccountId,
                fullNote,
                updatedByUserId);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to post CourierCompensation accounting entry for Order {OrderNumber}", order.OrderNumber);
            await NotifyAccountingFailureAsync("فشل قيد تعويض/خسارة شحن", $"تعذر ترحيل قيد التعويض والخسارة للطلب #{order.OrderNumber}. السبب: {ex.Message}");
        }

        try
        {
            _dashboardEvents.NotifyTransactionOccurred(order.CreatedAt);
            _dashboardEvents.TriggerImmediateProcessing();
        }
        catch { }

        return (await GetOrderByIdAsync(order.Id))!;
    }
}

