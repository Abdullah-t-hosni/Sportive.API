using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Sportive.API.Data;
using Sportive.API.Hubs;
using Sportive.API.Models;
using Sportive.API.Utils;
using Microsoft.Extensions.Configuration;
using WebPush;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Sportive.API.Services;

public interface INotificationService
{
    Task SendAsync(string? userId, string titleAr, string titleEn, string msgAr, string msgEn, string type = "General", int? orderId = null, string? link = null, string? excludeUserId = null, int? branchId = null);
    Task<List<Notification>> GetMyNotificationsAsync(string userId, int count = 50);
    Task MarkAsReadAsync(string userId, int notificationId);
    Task MarkAllAsReadAsync(string userId);
    Task DeleteAsync(string userId, int notificationId);
    Task ClearAllAsync(string userId);
    Task<int> GetUnreadCountAsync(string userId);
    Task BroadcastStockUpdateAsync(int productId, int variantId, int newStock);
    Task SendChatWebPushAsync(IEnumerable<string> recipientUserIds, string senderName, string channelName, bool isGroup, string text, int channelId, string? mediaType);
}

public class NotificationService : INotificationService
{
    private readonly AppDbContext _db;
    private readonly IHubContext<NotificationHub> _hubContext;
    private readonly Sportive.API.Interfaces.ITenantContext _tenantContext;
    private readonly IConfiguration _config;
    private readonly ILogger<NotificationService> _logger;
    private readonly Microsoft.Extensions.DependencyInjection.IServiceScopeFactory _scopeFactory;

    public NotificationService(
        AppDbContext db, 
        IHubContext<NotificationHub> hubContext, 
        Sportive.API.Interfaces.ITenantContext tenantContext,
        IConfiguration config,
        ILogger<NotificationService> logger,
        Microsoft.Extensions.DependencyInjection.IServiceScopeFactory scopeFactory)
    {
        _db = db;
        _hubContext = hubContext;
        _tenantContext = tenantContext;
        _config = config;
        _logger = logger;
        _scopeFactory = scopeFactory;
    }

    private string GetPrefix() => _tenantContext.CurrentTenant?.Slug?.ToLowerInvariant() ?? "global";

    public static readonly string[] DefaultStaffNotificationTypes =
    {
        "OnlineOrder", "POSOrder", "Edit", "Alert", "Stock", "System"
    };

    public static List<string> CleanPreferenceTypes(IEnumerable<string>? rawPrefs)
    {
        var allowed = new HashSet<string>(DefaultStaffNotificationTypes, StringComparer.OrdinalIgnoreCase);
        return (rawPrefs ?? Enumerable.Empty<string>())
            .Where(p => !string.IsNullOrWhiteSpace(p) && allowed.Contains(p.Trim()))
            .Select(p => DefaultStaffNotificationTypes.First(a => a.Equals(p.Trim(), StringComparison.OrdinalIgnoreCase)))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public static List<string> ParseAccountAllowedTypes(string? rawJson, bool allowAllIfUnset)
    {
        if (!string.IsNullOrWhiteSpace(rawJson))
        {
            try
            {
                var parsed = JsonSerializer.Deserialize<List<string>>(rawJson);
                if (parsed != null)
                {
                    if (parsed.Count == 0 || parsed.Any(p => string.Equals(p, "None", StringComparison.OrdinalIgnoreCase)))
                        return new List<string>();
                    return CleanPreferenceTypes(parsed);
                }
            }
            catch { }
        }
        return allowAllIfUnset ? DefaultStaffNotificationTypes.ToList() : new List<string>();
    }

    public static string SerializeAdminAssignedPreferences(object? rawDtoPrefs, bool allowDefaultIfNull)
    {
        if (rawDtoPrefs == null)
        {
            return allowDefaultIfNull
                ? JsonSerializer.Serialize(DefaultStaffNotificationTypes)
                : JsonSerializer.Serialize(new[] { "None" });
        }

        List<string>? extracted = null;
        try
        {
            if (rawDtoPrefs is JsonElement je)
            {
                if (je.ValueKind == JsonValueKind.Array)
                    extracted = je.Deserialize<List<string>>();
                else if (je.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(je.GetString()))
                    extracted = JsonSerializer.Deserialize<List<string>>(je.GetString()!);
            }
            else if (rawDtoPrefs is IEnumerable<string> strList)
            {
                extracted = strList.ToList();
            }
            else if (rawDtoPrefs is string s && !string.IsNullOrWhiteSpace(s))
            {
                extracted = JsonSerializer.Deserialize<List<string>>(s);
            }
            else
            {
                var json = JsonSerializer.Serialize(rawDtoPrefs);
                extracted = JsonSerializer.Deserialize<List<string>>(json);
            }
        }
        catch { }

        if (extracted == null)
        {
            return allowDefaultIfNull
                ? JsonSerializer.Serialize(DefaultStaffNotificationTypes)
                : JsonSerializer.Serialize(new[] { "None" });
        }

        var cleaned = CleanPreferenceTypes(extracted);
        return cleaned.Count > 0
            ? JsonSerializer.Serialize(cleaned)
            : JsonSerializer.Serialize(new[] { "None" });
    }

    private static bool PreferenceListMatchesType(IReadOnlyCollection<string> prefs, string type)
    {
        if (prefs.Any(p => string.Equals(p, type, StringComparison.OrdinalIgnoreCase)))
            return true;

        if (string.Equals(type, "StockAlert", StringComparison.OrdinalIgnoreCase) &&
            prefs.Any(p => string.Equals(p, "Stock", StringComparison.OrdinalIgnoreCase)))
            return true;

        if (string.Equals(type, "Stock", StringComparison.OrdinalIgnoreCase) &&
            prefs.Any(p => string.Equals(p, "StockAlert", StringComparison.OrdinalIgnoreCase)))
            return true;

        if ((string.Equals(type, "POSOrder", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(type, "OnlineOrder", StringComparison.OrdinalIgnoreCase)) &&
            prefs.Any(p => string.Equals(p, "Order", StringComparison.OrdinalIgnoreCase)))
            return true;

        // Ensure Return/Exchange requests reach staff opted into OnlineOrder, POSOrder, or Alert
        if (string.Equals(type, "ReturnExchangeRequest", StringComparison.OrdinalIgnoreCase) &&
            prefs.Any(p =>
                string.Equals(p, "OnlineOrder", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(p, "POSOrder", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(p, "Alert", StringComparison.OrdinalIgnoreCase)))
            return true;

        // Ensure customer reviews reach staff opted into OnlineOrder or Alert
        if (string.Equals(type, "Review", StringComparison.OrdinalIgnoreCase) &&
            prefs.Any(p =>
                string.Equals(p, "OnlineOrder", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(p, "Alert", StringComparison.OrdinalIgnoreCase)))
            return true;

        // Ensure inventory audit notes/replies reach targeted users opted into Stock or Alert
        if (string.Equals(type, "AuditNote", StringComparison.OrdinalIgnoreCase) &&
            prefs.Any(p =>
                string.Equals(p, "Stock", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(p, "StockAlert", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(p, "Alert", StringComparison.OrdinalIgnoreCase)))
            return true;

        // Ensure critical security alerts reach staff opted into Alert or System
        if (string.Equals(type, "SecurityAlert", StringComparison.OrdinalIgnoreCase) &&
            prefs.Any(p =>
                string.Equals(p, "Alert", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(p, "System", StringComparison.OrdinalIgnoreCase)))
            return true;

        // Ensure POS shift closures reach staff opted into POSOrder, Alert, or System
        if (string.Equals(type, "ShiftClosure", StringComparison.OrdinalIgnoreCase) &&
            prefs.Any(p =>
                string.Equals(p, "POSOrder", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(p, "Alert", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(p, "System", StringComparison.OrdinalIgnoreCase)))
            return true;

        // Ensure purchase invoices reach staff opted into Stock or Alert
        if (string.Equals(type, "Purchase", StringComparison.OrdinalIgnoreCase) &&
            prefs.Any(p =>
                string.Equals(p, "Stock", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(p, "StockAlert", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(p, "Alert", StringComparison.OrdinalIgnoreCase)))
            return true;

        // Ensure financial vouchers (receipts/payments) reach staff opted into Alert
        if (string.Equals(type, "Financial", StringComparison.OrdinalIgnoreCase) &&
            prefs.Any(p => string.Equals(p, "Alert", StringComparison.OrdinalIgnoreCase)))
            return true;

        // Ensure HR task notifications reach staff opted into Alert or System
        if (string.Equals(type, "Task", StringComparison.OrdinalIgnoreCase) &&
            prefs.Any(p =>
                string.Equals(p, "Alert", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(p, "System", StringComparison.OrdinalIgnoreCase)))
            return true;

        return false;
    }

    public static bool DoesAccountAllowType(string? userRawPrefs, bool defaultAllIfUnset, string type)
    {
        if (!string.IsNullOrWhiteSpace(userRawPrefs))
        {
            try
            {
                var userPrefs = JsonSerializer.Deserialize<List<string>>(userRawPrefs);
                if (userPrefs != null)
                {
                    if (userPrefs.Count == 0 || userPrefs.Any(p => string.Equals(p, "None", StringComparison.OrdinalIgnoreCase)))
                        return false;
                    return PreferenceListMatchesType(userPrefs, type);
                }
            }
            catch
            {
                return defaultAllIfUnset;
            }
        }

        return defaultAllIfUnset;
    }

    public static bool DoesDeviceAcceptType(
        bool deviceIsEnabled,
        string? deviceRawPrefs,
        string? userRawPrefs,
        bool defaultAllIfUnset,
        string type)
    {
        if (!deviceIsEnabled) return false;

        // Account-level Admin allowance is always checked first:
        // a device can narrow or mute types, never expand beyond what the Admin assigned.
        if (!DoesAccountAllowType(userRawPrefs, defaultAllIfUnset, type))
            return false;

        // Per-device preference list narrows within the account's allowed types when explicitly set
        if (!string.IsNullOrWhiteSpace(deviceRawPrefs))
        {
            try
            {
                var devPrefs = JsonSerializer.Deserialize<List<string>>(deviceRawPrefs);
                if (devPrefs != null)
                {
                    if (devPrefs.Count == 0 || devPrefs.Any(p => string.Equals(p, "None", StringComparison.OrdinalIgnoreCase)))
                        return false;
                    return PreferenceListMatchesType(devPrefs, type);
                }
            }
            catch
            {
                // Fall back to account-level allowance if malformed
            }
        }

        return true;
    }

    private sealed record DeviceRoutingInfo(
        int Id,
        string UserId,
        string? DeviceId,
        bool IsEnabled,
        string? NotificationPreferences
    );

    public async Task SendAsync(
        string? userId, string titleAr, string titleEn, string msgAr, string msgEn, 
        string type = "General", int? orderId = null, string? link = null, string? excludeUserId = null, int? branchId = null)
    {
        var finalUserId = userId ?? string.Empty;
        var prefix = GetPrefix();
        var notificationsToSave = new List<Notification>();
        var adminUserIds = new List<string>();
        var adminDefaultRoleSet = new HashSet<string>(StringComparer.Ordinal);

        try
        {
            await VapidConfigHelper.EnsurePushSubscriptionSchemaAsync(_db, _tenantContext.CurrentTenant?.Slug);
        }
        catch (Exception schemaEx)
        {
            _logger.LogWarning(schemaEx, "EnsurePushSubscriptionSchemaAsync failed in SendAsync for tenant {Tenant}", _tenantContext.CurrentTenant?.Slug);
        }

        List<DeviceRoutingInfo> allPushDevices = new();
        try
        {
            allPushDevices = await _db.PushSubscriptions
                .AsNoTracking()
                .Select(s => new DeviceRoutingInfo(s.Id, s.UserId, s.DeviceId, s.IsEnabled, s.NotificationPreferences))
                .ToListAsync();
        }
        catch (Exception devEx)
        {
            _logger.LogWarning(devEx, "Failed to read PushSubscriptions device routing info in SendAsync for tenant {Tenant}", _tenantContext.CurrentTenant?.Slug);
        }

        var devicesByUserId = allPushDevices
            .Where(d => !string.IsNullOrWhiteSpace(d.UserId))
            .GroupBy(d => d.UserId)
            .ToDictionary(g => g.Key, g => g.ToList());

        var userPrefsByUserId = new Dictionary<string, string?>();

        // 1. Determine if this notification should go to staff/admins
        // Note: When a specific userId is provided with type "Order" (e.g. customer-only "تم استلام طلبك"),
        // do NOT also broadcast that customer message to all admins — staff alerts arrive via POSOrder/OnlineOrder with userId == null.
        bool shouldBroadcastToStaff = string.IsNullOrEmpty(userId)
            || type == "OnlineOrder" || type == "POSOrder"
            || type == "ReturnExchangeRequest" || type == "Review"
            || type == "ShiftClosure" || type == "Purchase" || type == "Financial"
            || type == "Alert" || type == "SecurityAlert"
            || type == "Stock" || type == "StockAlert" || type == "System";

        if (shouldBroadcastToStaff)
        {
            var userRolesData = await (from ur in _db.UserRoles.AsNoTracking()
                                       join r in _db.Roles.AsNoTracking() on ur.RoleId equals r.Id
                                       select new { ur.UserId, RoleName = r.Name })
                                       .ToListAsync();

            var rolesByUserId = userRolesData
                                .GroupBy(x => x.UserId)
                                .ToDictionary(g => g.Key, g => g.Select(x => x.RoleName).ToList());

            var adminBroadcastRoleUserIds = userRolesData
                .Where(x => x.RoleName == "Admin" || x.RoleName == "SuperAdmin" || x.RoleName == "Super Admin")
                .Select(x => x.UserId)
                .Distinct()
                .ToHashSet();
            foreach (var aid in adminBroadcastRoleUserIds) adminDefaultRoleSet.Add(aid);

            var users = await _db.Users
                .AsNoTracking()
                .Where(u => u.IsActive && (
                    (u.NotificationPreferences != null && u.NotificationPreferences != "") ||
                    adminBroadcastRoleUserIds.Contains(u.Id)))
                .Select(u => new { u.Id, u.NotificationPreferences, u.BranchId })
                .ToListAsync();

            foreach (var u in users)
            {
                userPrefsByUserId[u.Id] = u.NotificationPreferences;

                var roles = rolesByUserId.TryGetValue(u.Id, out var rList) ? rList : new List<string?>();
                var isPureCustomer = roles.Count > 0 && roles.All(r => string.Equals(r, AppRoles.Customer, StringComparison.OrdinalIgnoreCase));

                // Never broadcast internal staff/order notifications to storefront customers
                if (isPureCustomer) continue;

                // Branch-scoped filtering: branch-assigned non-admin staff only receive their branch's alerts
                var isAdminDefaultFallback = adminBroadcastRoleUserIds.Contains(u.Id);
                if (branchId.HasValue && u.BranchId.HasValue && u.BranchId.Value != branchId.Value && !isAdminDefaultFallback)
                    continue;

                // Only Admin/SuperAdmin default to all types when NotificationPreferences is completely unset;
                // all other users (Manager, Staff, Cashier, etc.) receive ONLY what the Admin explicitly assigned.
                if (DoesAccountAllowType(u.NotificationPreferences, isAdminDefaultFallback, type))
                {
                    adminUserIds.Add(u.Id);
                }
            }

            adminUserIds = adminUserIds.Distinct().ToList();
        }

        // Add the specific user notification if applicable
        if (!string.IsNullOrEmpty(finalUserId))
        {
            notificationsToSave.Add(new Notification {
                UserId = finalUserId,
                TitleAr = titleAr,
                TitleEn = titleEn,
                MessageAr = msgAr,
                MessageEn = msgEn,
                Type = type,
                OrderId = orderId
            });
        }

        // Add notifications for all admins (excluding the actor if excludeUserId is provided)
        foreach (var adminId in adminUserIds)
        {
            if (adminId != finalUserId && adminId != excludeUserId)
            {
                notificationsToSave.Add(new Notification {
                    UserId = adminId,
                    TitleAr = titleAr,
                    TitleEn = titleEn,
                    MessageAr = msgAr,
                    MessageEn = msgEn,
                    Type = type,
                    OrderId = orderId
                });
            }
        }

        if (notificationsToSave.Any())
        {
            _db.Notifications.AddRange(notificationsToSave);
            await _db.SaveChangesAsync();
        }

        // Broadcast each saved notification to its respective owner in real-time (batched unread counts)
        if (notificationsToSave.Any())
        {
            var targetUserIds = notificationsToSave.Select(n => n.UserId).Distinct().ToList();
            var unreadCountsByUser = await _db.Notifications
                .AsNoTracking()
                .Where(n => targetUserIds.Contains(n.UserId) && !n.IsRead)
                .GroupBy(n => n.UserId)
                .Select(g => new { UserId = g.Key, Count = g.Count() })
                .ToDictionaryAsync(x => x.UserId, x => x.Count);

            var currentTenant = _tenantContext.CurrentTenant;
            var pushTargets = new List<(string UserId, int NotificationId, bool IsDirectPersonalTarget, bool DefaultAllIfUnset)>();

            // When userId was explicitly targeted without staff broadcasting (e.g. Customer order alert or HR Task assigned directly to employee),
            // allow delivery on enabled devices without requiring broadcast NotificationPreferences.
            bool isDirectOnlyUserTarget = !shouldBroadcastToStaff && !string.IsNullOrEmpty(finalUserId);

            if (!isDirectOnlyUserTarget && notificationsToSave.Any())
            {
                var missingPrefUserIds = targetUserIds.Where(id => !userPrefsByUserId.ContainsKey(id)).Distinct().ToList();
                if (missingPrefUserIds.Any())
                {
                    var extraPrefs = await _db.Users.AsNoTracking()
                        .Where(u => missingPrefUserIds.Contains(u.Id))
                        .Select(u => new { u.Id, u.NotificationPreferences })
                        .ToDictionaryAsync(u => u.Id, u => u.NotificationPreferences);
                    foreach (var kv in extraPrefs) userPrefsByUserId[kv.Key] = kv.Value;
                }
            }

            foreach (var notif in notificationsToSave)
            {
                var userDevices = devicesByUserId.TryGetValue(notif.UserId, out var devs) ? devs : new List<DeviceRoutingInfo>();
                userPrefsByUserId.TryGetValue(notif.UserId, out var rawUserPrefs);
                var isDirectTargetForThisNotif = isDirectOnlyUserTarget && string.Equals(finalUserId, notif.UserId, StringComparison.Ordinal);
                var defaultAllForNotif = isDirectTargetForThisNotif
                    || string.Equals(finalUserId, notif.UserId, StringComparison.Ordinal)
                    || adminDefaultRoleSet.Contains(notif.UserId);
                var matchingDevices = userDevices
                    .Where(d => isDirectTargetForThisNotif
                        ? (d.IsEnabled && !string.Equals(d.NotificationPreferences?.Trim(), "[\"None\"]", StringComparison.OrdinalIgnoreCase))
                        : DoesDeviceAcceptType(d.IsEnabled, d.NotificationPreferences, rawUserPrefs, defaultAllForNotif, type))
                    .ToList();
                var enabledDeviceIds = matchingDevices
                    .Where(d => !string.IsNullOrWhiteSpace(d.DeviceId))
                    .Select(d => d.DeviceId!)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
                var hasLegacyEnabledDevice = matchingDevices.Any(d => string.IsNullOrWhiteSpace(d.DeviceId));

                var userPayload = new {
                    notif.Id, notif.TitleAr, notif.TitleEn, notif.MessageAr, 
                    notif.MessageEn, notif.Type, notif.IsRead, notif.OrderId, notif.CreatedAt,
                    RegisteredDevicesCount = userDevices.Count,
                    EnabledDeviceIds = enabledDeviceIds,
                    HasLegacyEnabledDevice = hasLegacyEnabledDevice
                };
                
                try
                {
                    await _hubContext.Clients.Group($"{prefix}_{notif.UserId}").SendAsync("ReceiveNotification", userPayload);
                    var unreadCount = unreadCountsByUser.TryGetValue(notif.UserId, out var c) ? c : 0;
                    await _hubContext.Clients.Group($"{prefix}_{notif.UserId}").SendAsync("ReceiveUnreadCount", unreadCount);
                }
                catch (Exception hubEx)
                {
                    _logger.LogWarning(hubEx, "SignalR notification broadcast failed for user {UserId}", notif.UserId);
                }

                pushTargets.Add((notif.UserId, notif.Id, isDirectTargetForThisNotif, defaultAllForNotif));
            }

            // Batched WebPush dispatch across all target users & all of their subscribed devices in a single scoped DB query
            if (pushTargets.Count > 0)
            {
                _ = Task.Run(() => SendWebPushBatchAsync(pushTargets, titleAr, titleEn, msgAr, msgEn, type, orderId, currentTenant, link));
            }
        }
    }

    private static string ResolveNotificationUrl(string type, int? orderId, string? titleAr = null, string? titleEn = null)
    {
        if (string.Equals(type, "OnlineOrder", StringComparison.OrdinalIgnoreCase))
            return orderId.HasValue ? $"/admin/store-management?tab=orders&viewId={orderId.Value}" : "/admin/store-management?tab=orders";

        if (string.Equals(type, "POSOrder", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(type, "OrderUpdate", StringComparison.OrdinalIgnoreCase))
            return orderId.HasValue ? $"/admin/orders?viewId={orderId.Value}" : "/admin/orders";

        if (string.Equals(type, "Order", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(type, "CustomerOrder", StringComparison.OrdinalIgnoreCase))
            return orderId.HasValue ? $"/orders/{orderId.Value}" : "/orders";

        if (string.Equals(type, "ReturnExchangeRequest", StringComparison.OrdinalIgnoreCase))
            return orderId.HasValue ? $"/admin/orders?viewId={orderId.Value}" : "/admin/returns";

        if (string.Equals(type, "ShiftClosure", StringComparison.OrdinalIgnoreCase))
            return "/admin/pos-reports";

        if (string.Equals(type, "Purchase", StringComparison.OrdinalIgnoreCase))
            return "/admin/purchases/invoices";

        if (string.Equals(type, "Financial", StringComparison.OrdinalIgnoreCase))
            return "/admin/accounting";

        if (string.Equals(type, "Stock", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(type, "StockAlert", StringComparison.OrdinalIgnoreCase))
            return orderId.HasValue ? $"/admin/products/edit/{orderId.Value}" : "/admin/products";

        if (string.Equals(type, "AuditNote", StringComparison.OrdinalIgnoreCase))
            return "/admin/inventory-audit-catalog";

        if (string.Equals(type, "Review", StringComparison.OrdinalIgnoreCase))
            return "/admin/reviews";

        if (string.Equals(type, "SecurityAlert", StringComparison.OrdinalIgnoreCase))
            return "/admin/audit-logs";

        if (string.Equals(type, "Promo", StringComparison.OrdinalIgnoreCase))
            return "/admin/coupons";

        if (string.Equals(type, "Edit", StringComparison.OrdinalIgnoreCase))
        {
            var combined = $"{titleAr} {titleEn}";
            if (combined.Contains("سند صرف", StringComparison.OrdinalIgnoreCase) || combined.Contains("Payment Voucher", StringComparison.OrdinalIgnoreCase))
                return "/admin/accounting?tab=payment";
            if (combined.Contains("سند قبض", StringComparison.OrdinalIgnoreCase) || combined.Contains("Receipt Voucher", StringComparison.OrdinalIgnoreCase))
                return "/admin/accounting?tab=receipt";
            if (combined.Contains("قيد", StringComparison.OrdinalIgnoreCase) || combined.Contains("Journal Entry", StringComparison.OrdinalIgnoreCase))
                return "/admin/accounting?tab=journal";
            if (combined.Contains("حساب", StringComparison.OrdinalIgnoreCase) || combined.Contains("Account", StringComparison.OrdinalIgnoreCase))
                return "/admin/accounting?tab=coa";
            if (combined.Contains("مشتريات", StringComparison.OrdinalIgnoreCase) || combined.Contains("دفعة مورد", StringComparison.OrdinalIgnoreCase) || combined.Contains("Purchase", StringComparison.OrdinalIgnoreCase))
                return "/admin/purchases";
            if (combined.Contains("منتج", StringComparison.OrdinalIgnoreCase) || combined.Contains("متغير", StringComparison.OrdinalIgnoreCase) || combined.Contains("سعر", StringComparison.OrdinalIgnoreCase) || combined.Contains("تكلفة", StringComparison.OrdinalIgnoreCase) || combined.Contains("Product", StringComparison.OrdinalIgnoreCase) || combined.Contains("Variant", StringComparison.OrdinalIgnoreCase))
                return orderId.HasValue ? $"/admin/products/edit/{orderId.Value}" : "/admin/products";
            if (orderId.HasValue)
                return $"/admin/orders?viewId={orderId.Value}";
            var isDel = combined.Contains("حذف", StringComparison.OrdinalIgnoreCase) ||
                        combined.Contains("Deleted", StringComparison.OrdinalIgnoreCase) ||
                        combined.Contains("عكس", StringComparison.OrdinalIgnoreCase) ||
                        combined.Contains("Reversed", StringComparison.OrdinalIgnoreCase);
            return isDel ? "/admin/audit-logs?action=Delete" : "/admin/audit-logs?action=Update";
        }

        if (string.Equals(type, "Alert", StringComparison.OrdinalIgnoreCase))
        {
            var combined = $"{titleAr} {titleEn}";
            if (combined.Contains("مورد", StringComparison.OrdinalIgnoreCase) || combined.Contains("Supplier", StringComparison.OrdinalIgnoreCase))
                return "/admin/purchases/invoices";
            if (combined.Contains("قيد", StringComparison.OrdinalIgnoreCase) || combined.Contains("Accounting", StringComparison.OrdinalIgnoreCase) || combined.Contains("Payment Post", StringComparison.OrdinalIgnoreCase))
                return "/admin/accounting";
            if (combined.Contains("أمني", StringComparison.OrdinalIgnoreCase) || combined.Contains("Security", StringComparison.OrdinalIgnoreCase))
                return "/admin/audit-logs";
        }

        return "/admin/notifications";
    }

    private async Task SendWebPushBatchAsync(
        List<(string UserId, int NotificationId, bool IsDirectPersonalTarget, bool DefaultAllIfUnset)> targets,
        string titleAr, string titleEn, string msgAr, string msgEn,
        string type, int? orderId, Tenant? currentTenant = null, string? link = null)
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            if (currentTenant != null)
            {
                scope.ServiceProvider.GetService<Sportive.API.Interfaces.ITenantContext>()?.SetTenant(currentTenant);
            }
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await VapidConfigHelper.EnsurePushSubscriptionSchemaAsync(db, currentTenant?.Slug);

            var notifByUserId = targets
                .GroupBy(t => t.UserId)
                .ToDictionary(g => g.Key, g => g.First());
            var targetUserIds = notifByUserId.Keys.ToList();

            var candidateSubs = await db.PushSubscriptions
                .Where(s => targetUserIds.Contains(s.UserId) && s.IsEnabled)
                .ToListAsync();

            if (!candidateSubs.Any()) return;

            var userPrefsMap = await db.Users
                .AsNoTracking()
                .Where(u => targetUserIds.Contains(u.Id))
                .Select(u => new { u.Id, u.NotificationPreferences })
                .ToDictionaryAsync(u => u.Id, u => u.NotificationPreferences);

            // Strictly filter per-device so disabled or muted devices (e.g. PC) never receive push meant only for Mobile,
            // and broadcast alerts never bypass Admin-assigned account restrictions.
            var subscriptions = candidateSubs
                .Where(sub =>
                {
                    var targetInfo = notifByUserId[sub.UserId];
                    if (targetInfo.IsDirectPersonalTarget)
                    {
                        return sub.IsEnabled && !string.Equals(sub.NotificationPreferences?.Trim(), "[\"None\"]", StringComparison.OrdinalIgnoreCase);
                    }
                    userPrefsMap.TryGetValue(sub.UserId, out var rawUserPrefs);
                    return DoesDeviceAcceptType(sub.IsEnabled, sub.NotificationPreferences, rawUserPrefs, targetInfo.DefaultAllIfUnset, type);
                })
                .ToList();

            if (!subscriptions.Any()) return;

            var vapid = await VapidConfigHelper.ResolveOrGenerateAsync(db, _config, currentTenant?.Slug);
            if (vapid == null)
            {
                _logger.LogWarning("Skipping WebPush for {UserCount} users: VAPID configuration unavailable.", targetUserIds.Count);
                return;
            }

            var pushOptions = VapidConfigHelper.BuildHighUrgencyPushOptions(vapid, ttlSeconds: 86400);
            var url = !string.IsNullOrWhiteSpace(link) ? link : ResolveNotificationUrl(type, orderId, titleAr, titleEn);
            var staleSubs = new System.Collections.Concurrent.ConcurrentBag<Models.PushSubscription>();
            var succeededIds = new System.Collections.Concurrent.ConcurrentBag<int>();
            var failedErrors = new System.Collections.Concurrent.ConcurrentDictionary<int, string>();

            using var webPushClient = new WebPushClient();
            using var concurrency = new SemaphoreSlim(10, 10);

            var dispatchTasks = subscriptions.Select(async sub =>
            {
                await concurrency.WaitAsync();
                try
                {
                    var notificationId = notifByUserId.TryGetValue(sub.UserId, out var targetMeta) ? targetMeta.NotificationId : 0;
                    var payload = JsonSerializer.Serialize(new
                    {
                        notificationId,
                        tag = $"raakiza-notif-{notificationId}",
                        titleAr,
                        titleEn,
                        msgAr,
                        msgEn,
                        type,
                        orderId,
                        url
                    });

                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                    var pushSubscription = new WebPush.PushSubscription(sub.Endpoint, sub.P256dh, sub.Auth);
                    await webPushClient.SendNotificationAsync(pushSubscription, payload, pushOptions, cts.Token);
                    succeededIds.Add(sub.Id);
                }
                catch (WebPushException ex) when (VapidConfigHelper.IsPermanentSubscriptionFailure(ex))
                {
                    _logger.LogInformation("Removing invalid/expired WebPush subscription for user {UserId} (HTTP {StatusCode})", sub.UserId, (int)ex.StatusCode);
                    staleSubs.Add(sub);
                }
                catch (OperationCanceledException)
                {
                    failedErrors[sub.Id] = "Timeout (15s)";
                    _logger.LogWarning("WebPush delivery timed out (15s) for user {UserId} endpoint {Endpoint}", sub.UserId, sub.Endpoint);
                }
                catch (WebPushException ex)
                {
                    var errText = $"HTTP {(int)ex.StatusCode}: {ex.Message}";
                    failedErrors[sub.Id] = errText.Length > 480 ? errText[..480] : errText;
                    _logger.LogWarning(ex, "WebPush delivery failed for user {UserId} endpoint {Endpoint} with HTTP {StatusCode}", sub.UserId, sub.Endpoint, (int)ex.StatusCode);
                }
                catch (Exception ex)
                {
                    var errText = ex.Message ?? "Delivery failed";
                    failedErrors[sub.Id] = errText.Length > 480 ? errText[..480] : errText;
                    _logger.LogWarning(ex, "Failed to send web push notification to user {UserId} endpoint {Endpoint}", sub.UserId, sub.Endpoint);
                }
                finally
                {
                    concurrency.Release();
                }
            }).ToList();

            await Task.WhenAll(dispatchTasks);

            var nowUtc = DateTime.UtcNow;
            var succeededSet = succeededIds.ToHashSet();
            foreach (var sub in subscriptions)
            {
                if (succeededSet.Contains(sub.Id))
                {
                    sub.LastUsedAt = nowUtc;
                    sub.LastDeliveredAt = nowUtc;
                    sub.LastError = null;
                }
                else if (failedErrors.TryGetValue(sub.Id, out var errMsg))
                {
                    sub.LastError = errMsg;
                }
            }

            if (!staleSubs.IsEmpty)
            {
                db.PushSubscriptions.RemoveRange(staleSubs);
            }

            await db.SaveChangesAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error processing batch web push notifications for {Count} targets", targets.Count);
        }
    }

    public async Task<List<Notification>> GetMyNotificationsAsync(string userId, int count = 50)
    {
        return await _db.Notifications
            .Where(n => n.UserId == userId)
            .OrderByDescending(n => n.CreatedAt)
            .Take(count)
            .ToListAsync();
    }

    public async Task MarkAsReadAsync(string userId, int notificationId)
    {
        var n = await _db.Notifications
            .FirstOrDefaultAsync(x => x.Id == notificationId && x.UserId == userId);
        
        if (n != null && !n.IsRead) 
        { 
            n.IsRead = true; 
            n.UpdatedAt = TimeHelper.GetEgyptTime();
            await _db.SaveChangesAsync(); 

            var unreadCount = await GetUnreadCountAsync(userId);
            var prefix = GetPrefix();
            await _hubContext.Clients.Group($"{prefix}_{userId}").SendAsync("ReceiveUnreadCount", unreadCount);
        }
    }

    public async Task MarkAllAsReadAsync(string userId)
    {
        var unread = await _db.Notifications
            .Where(n => n.UserId == userId && !n.IsRead)
            .ToListAsync();

        if (unread.Any())
        {
            foreach (var n in unread)
            {
                n.IsRead = true;
                n.UpdatedAt = TimeHelper.GetEgyptTime();
            }
            await _db.SaveChangesAsync();
            var prefix = GetPrefix();
            await _hubContext.Clients.Group($"{prefix}_{userId}").SendAsync("ReceiveUnreadCount", 0);
        }
    }

    public async Task DeleteAsync(string userId, int notificationId)
    {
        var n = await _db.Notifications
            .FirstOrDefaultAsync(x => x.Id == notificationId && x.UserId == userId);

        if (n != null)
        {
            var wasUnread = !n.IsRead;
            _db.Notifications.Remove(n);
            await _db.SaveChangesAsync();

            if (wasUnread)
            {
                var unreadCount = await GetUnreadCountAsync(userId);
                var prefix = GetPrefix();
                await _hubContext.Clients.Group($"{prefix}_{userId}").SendAsync("ReceiveUnreadCount", unreadCount);
            }
        }
    }

    public async Task ClearAllAsync(string userId)
    {
        await _db.Notifications.Where(n => n.UserId == userId).ExecuteDeleteAsync();
        var prefix = GetPrefix();
        await _hubContext.Clients.Group($"{prefix}_{userId}").SendAsync("ReceiveUnreadCount", 0);
    }

    public async Task<int> GetUnreadCountAsync(string userId)
    {
        return await _db.Notifications.CountAsync(n => n.UserId == userId && !n.IsRead);
    }

    public async Task BroadcastStockUpdateAsync(int productId, int variantId, int newStock)
    {
        var prefix = GetPrefix();
        await _hubContext.Clients.Group($"{prefix}_Admin")
            .SendAsync("StockUpdate", new { productId, variantId, newStock });
    }

    public async Task SendChatWebPushAsync(IEnumerable<string> recipientUserIds, string senderName, string channelName, bool isGroup, string text, int channelId, string? mediaType)
    {
        try
        {
            var userIdsList = recipientUserIds?.Distinct().ToList();
            if (userIdsList == null || userIdsList.Count == 0) return;

            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await VapidConfigHelper.EnsurePushSubscriptionSchemaAsync(db, _tenantContext.CurrentTenant?.Slug);

            var subscriptions = await db.PushSubscriptions
                .Where(s => userIdsList.Contains(s.UserId) && s.IsEnabled)
                .ToListAsync();

            if (!subscriptions.Any()) return;

            var vapid = await VapidConfigHelper.ResolveOrGenerateAsync(db, _config, _tenantContext.CurrentTenant?.Slug);
            if (vapid == null) return;

            var pushOptions = VapidConfigHelper.BuildHighUrgencyPushOptions(vapid, ttlSeconds: 86400);
            using var webPushClient = new WebPushClient();

            string titleAr = isGroup && !string.IsNullOrWhiteSpace(channelName)
                ? $"{senderName} ({channelName})"
                : $"{senderName} - شات الموظفين";

            string titleEn = isGroup && !string.IsNullOrWhiteSpace(channelName)
                ? $"{senderName} ({channelName})"
                : $"{senderName} - Staff Chat";

            string body = mediaType switch
            {
                "image" => "📷 أرسل صورة",
                "audio" => "🎤 أرسل رسالة صوتية",
                _ when !string.IsNullOrWhiteSpace(text) => text.Length > 80 ? text[..80] + "..." : text,
                _ => "رسالة جديدة في الشات"
            };

            var payload = JsonSerializer.Serialize(new
            {
                titleAr,
                titleEn,
                msgAr = body,
                msgEn = body,
                type = "InternalChatMessage",
                channelId,
                link = $"/admin/staff-chat?channelId={channelId}",
                isStaff = true,
                isAdmin = true
            });

            bool hasChanges = false;
            foreach (var sub in subscriptions)
            {
                try
                {
                    var pushSubscription = new WebPush.PushSubscription(sub.Endpoint, sub.P256dh, sub.Auth);
                    await webPushClient.SendNotificationAsync(pushSubscription, payload, pushOptions);
                    sub.LastUsedAt = DateTime.UtcNow;
                    sub.LastDeliveredAt = DateTime.UtcNow;
                    sub.LastError = null;
                    hasChanges = true;
                }
                catch (WebPushException ex) when (VapidConfigHelper.IsPermanentSubscriptionFailure(ex))
                {
                    db.PushSubscriptions.Remove(sub);
                    hasChanges = true;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to send chat push notification to endpoint {Endpoint}", sub.Endpoint);
                }
            }

            if (hasChanges)
            {
                await db.SaveChangesAsync();
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error processing chat push notifications");
        }
    }
}
