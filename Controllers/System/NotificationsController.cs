using Sportive.API.Utils;
using Sportive.API.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using System.Security.Claims;
using System.Text.Json;
using Sportive.API.Data;
using Sportive.API.Models;

namespace Sportive.API.Controllers;

[ApiController]
[Route("api/[controller]")]
[Authorize]
public class NotificationsController : ControllerBase
{
    private readonly AppDbContext _db;
    private readonly Microsoft.Extensions.Configuration.IConfiguration _config;
    private readonly INotificationService? _notificationService;
    private readonly Sportive.API.Interfaces.ITenantContext? _tenantContext;
    
    public NotificationsController(
        AppDbContext db,
        Microsoft.Extensions.Configuration.IConfiguration config,
        INotificationService? notificationService = null,
        Sportive.API.Interfaces.ITenantContext? tenantContext = null)
    {
        _db = db;
        _config = config;
        _notificationService = notificationService;
        _tenantContext = tenantContext;
    }

    private string GetUserId() => User.FindFirst(ClaimTypes.NameIdentifier)?.Value!;

    /// <summary>GET /api/notifications — كل الإشعارات</summary>
    [HttpGet]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> GetAll([FromQuery] int count = 50)
    {
        var userId = GetUserId();
        var take = Math.Clamp(count, 1, 200);
        var notifications = await _db.Set<Notification>()
            .AsNoTracking()
            .Where(n => n.UserId == userId)
            .OrderByDescending(n => n.CreatedAt)
            .Take(take)
            .Select(n => new {
                n.Id,
                n.TitleAr,
                n.TitleEn,
                n.MessageAr,
                n.MessageEn,
                n.Type,
                n.IsRead,
                n.OrderId,
                n.CreatedAt
            })
            .ToListAsync();

        return Ok(notifications);
    }

    /// <summary>GET /api/notifications/unread-count</summary>
    [HttpGet("unread-count")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> GetUnreadCount()
    {
        var userId = GetUserId();
        var count = await _db.Set<Notification>()
            .AsNoTracking()
            .CountAsync(n => n.UserId == userId && !n.IsRead);
        return Ok(count);
    }

    /// <summary>PATCH / PUT / POST /api/notifications/{id}/read</summary>
    [HttpPatch("{id}/read")]
    [HttpPut("{id}/read")]
    [HttpPost("{id}/read")]
    public async Task<IActionResult> MarkAsRead(int id)
    {
        var userId = GetUserId();
        if (_notificationService != null)
        {
            var exists = await _db.Set<Notification>().AsNoTracking().AnyAsync(n => n.Id == id && n.UserId == userId);
            if (!exists) return NotFound();
            await _notificationService.MarkAsReadAsync(userId, id);
            return Ok();
        }

        var n = await _db.Set<Notification>()
            .FirstOrDefaultAsync(n => n.Id == id && n.UserId == userId);

        if (n == null) return NotFound();

        n.IsRead    = true;
        n.UpdatedAt = TimeHelper.GetEgyptTime();
        await _db.SaveChangesAsync();
        return Ok();
    }

    /// <summary>PATCH / PUT / POST /api/notifications/read-all</summary>
    [HttpPatch("read-all")]
    [HttpPut("read-all")]
    [HttpPost("read-all")]
    public async Task<IActionResult> MarkAllAsRead()
    {
        var userId = GetUserId();
        if (_notificationService != null)
        {
            var unreadCount = await _db.Set<Notification>().AsNoTracking().CountAsync(n => n.UserId == userId && !n.IsRead);
            await _notificationService.MarkAllAsReadAsync(userId);
            return Ok(new { updated = unreadCount });
        }

        var notifications = await _db.Set<Notification>()
            .Where(n => n.UserId == userId && !n.IsRead)
            .ToListAsync();

        foreach (var n in notifications)
        {
            n.IsRead    = true;
            n.UpdatedAt = TimeHelper.GetEgyptTime();
        }

        await _db.SaveChangesAsync();
        return Ok(new { updated = notifications.Count });
    }

    /// <summary>DELETE /api/notifications/{id} — حذف إشعار</summary>
    [HttpDelete("{id}")]
    public async Task<IActionResult> Delete(int id)
    {
        var userId = GetUserId();
        if (_notificationService != null)
        {
            var exists = await _db.Set<Notification>().AsNoTracking().AnyAsync(n => n.Id == id && n.UserId == userId);
            if (!exists) return NotFound();
            await _notificationService.DeleteAsync(userId, id);
            return NoContent();
        }

        var n = await _db.Set<Notification>()
            .FirstOrDefaultAsync(n => n.Id == id && n.UserId == userId);
        if (n == null) return NotFound();
        _db.Set<Notification>().Remove(n);
        await _db.SaveChangesAsync();
        return NoContent();
    }

    /// <summary>DELETE /api/notifications/clear-all — مسح كل الإشعارات</summary>
    [HttpDelete("clear-all")]
    public async Task<IActionResult> ClearAll()
    {
        var userId = GetUserId();
        if (_notificationService != null)
        {
            var count = await _db.Set<Notification>().AsNoTracking().CountAsync(n => n.UserId == userId);
            await _notificationService.ClearAllAsync(userId);
            return Ok(new { deleted = count });
        }

        var deleted = await _db.Set<Notification>()
            .Where(n => n.UserId == userId)
            .ExecuteDeleteAsync();
        return Ok(new { deleted });
    }

    public class PushSubscriptionDto
    {
        public string Endpoint { get; set; } = string.Empty;
        public string P256dh { get; set; } = string.Empty;
        public string Auth { get; set; } = string.Empty;
        public string? DeviceId { get; set; }
        public string? DeviceName { get; set; }
        public string? DeviceType { get; set; }
        public string? Platform { get; set; }
        public string? Browser { get; set; }
        public List<string>? Preferences { get; set; }
        public bool IsExplicitToggle { get; set; } = true;
    }

    public class UpdateDeviceNotificationDto
    {
        public bool? IsEnabled { get; set; }
        public string? DeviceName { get; set; }
        public List<string>? Preferences { get; set; }
        public bool ClearCustomPreferences { get; set; }
    }

    public class TestPushRequestDto
    {
        public int? SubscriptionId { get; set; }
        public string? DeviceId { get; set; }
        public string? Endpoint { get; set; }
    }

    /// <summary>GET /api/notifications/vapid-public-key — إرجاع مفتاح VAPID العام المطابق للسيرفر (أو توليده تلقائياً للشركة)</summary>
    [HttpGet("vapid-public-key")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> GetVapidPublicKey()
    {
        var vapid = await VapidConfigHelper.ResolveOrGenerateAsync(_db, _config, _tenantContext?.CurrentTenant?.Slug);
        var configured = vapid != null && !string.IsNullOrEmpty(vapid.PublicKey);
        return Ok(new
        {
            configured,
            publicKey = configured ? vapid!.PublicKey : null,
            source = vapid?.Source
        });
    }

    public class UpdateMyNotificationPreferencesDto
    {
        public List<string> Preferences { get; set; } = new();
    }

    private async Task<bool> IsPrivilegedAdminAsync(string userId)
    {
        var roleNames = await (from ur in _db.UserRoles.AsNoTracking()
                               join r in _db.Roles.AsNoTracking() on ur.RoleId equals r.Id
                               where ur.UserId == userId
                               select r.Name).ToListAsync();
        if (roleNames.Any(r =>
            string.Equals(r, AppRoles.Admin, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(r, AppRoles.SuperAdmin, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(r, "Super Admin", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        // Only trust JWT claims when the DB has no role entries (e.g. claim-only unit test principals)
        return roleNames.Count == 0 && (
            User.IsInRole(AppRoles.Admin) ||
            User.IsInRole(AppRoles.SuperAdmin) ||
            User.IsInRole("Super Admin"));
    }

    private async Task<bool> IsStaffOrAdminUserAsync(string userId)
    {
        var roleNames = await (from ur in _db.UserRoles.AsNoTracking()
                               join r in _db.Roles.AsNoTracking() on ur.RoleId equals r.Id
                               where ur.UserId == userId
                               select r.Name).ToListAsync();
        if (roleNames.Any(r => !string.IsNullOrWhiteSpace(r) && !string.Equals(r, AppRoles.Customer, StringComparison.OrdinalIgnoreCase)))
            return true;

        return User.IsInRole(AppRoles.SuperAdmin) || User.IsInRole("Super Admin")
            || AppRoles.StaffRoles.Any(r => User.IsInRole(r));
    }

    private static List<string> IntersectWithAllowed(IEnumerable<string> requested, IReadOnlyCollection<string> allowed)
    {
        var allowedSet = new HashSet<string>(allowed, StringComparer.OrdinalIgnoreCase);
        return requested.Where(p => allowedSet.Contains(p)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static object ProjectDevice(PushSubscription sub, List<string> userEffectivePrefs, List<string> allowedTypes, string? currentDeviceId)
    {
        var hasCustomPreferences = !string.IsNullOrWhiteSpace(sub.NotificationPreferences);
        var rawDevicePrefs = hasCustomPreferences
            ? NotificationService.ParseAccountAllowedTypes(sub.NotificationPreferences, allowAllIfUnset: false)
            : userEffectivePrefs;
        var effectivePrefs = IntersectWithAllowed(rawDevicePrefs, allowedTypes);
        var parsedUa = VapidConfigHelper.ParseUserAgentDeviceInfo(sub.UserAgent);
        var deviceName = !string.IsNullOrWhiteSpace(sub.DeviceName) ? sub.DeviceName : parsedUa.DeviceName;
        var deviceType = !string.IsNullOrWhiteSpace(sub.DeviceType) ? sub.DeviceType : parsedUa.DeviceType;
        var platform = !string.IsNullOrWhiteSpace(sub.Platform) ? sub.Platform : parsedUa.Platform;
        var browser = !string.IsNullOrWhiteSpace(sub.Browser) ? sub.Browser : parsedUa.Browser;
        var isCurrentDevice = !string.IsNullOrWhiteSpace(currentDeviceId) &&
            !string.IsNullOrWhiteSpace(sub.DeviceId) &&
            string.Equals(sub.DeviceId, currentDeviceId.Trim(), StringComparison.OrdinalIgnoreCase);

        return new
        {
            id = sub.Id,
            deviceId = sub.DeviceId,
            deviceName,
            deviceType,
            platform,
            browser,
            isEnabled = sub.IsEnabled,
            preferences = effectivePrefs,
            hasCustomPreferences,
            createdAt = sub.CreatedAt,
            lastUsedAt = sub.LastUsedAt,
            lastDeliveredAt = sub.LastDeliveredAt,
            lastError = sub.LastError,
            isCurrentDevice
        };
    }

    /// <summary>GET /api/notifications/preferences — تفضيلات الإشعارات وقائمة الأجهزة المسجّلة للحساب الحالي</summary>
    [HttpGet("preferences")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> GetMyPreferences([FromQuery] string? currentDeviceId = null)
    {
        await VapidConfigHelper.EnsurePushSubscriptionSchemaAsync(_db, _tenantContext?.CurrentTenant?.Slug);

        var userId = GetUserId();
        var user = await _db.Users.AsNoTracking()
            .Where(u => u.Id == userId)
            .Select(u => new { u.Id, u.NotificationPreferences })
            .FirstOrDefaultAsync();
        if (user == null) return NotFound();

        var isStaff = await IsStaffOrAdminUserAsync(userId);
        var isAdmin = await IsPrivilegedAdminAsync(userId);
        var userPrefs = NotificationService.ParseAccountAllowedTypes(user.NotificationPreferences, allowAllIfUnset: isAdmin);
        var availableTypes = isAdmin ? NotificationService.DefaultStaffNotificationTypes.ToList() : userPrefs;

        var rawDevices = await _db.Set<PushSubscription>()
            .AsNoTracking()
            .Where(s => s.UserId == userId)
            .OrderByDescending(s => s.LastUsedAt ?? s.CreatedAt)
            .ToListAsync();

        var trimmedCurrentId = currentDeviceId?.Trim();
        var orderedDevices = rawDevices
            .OrderByDescending(s => !string.IsNullOrWhiteSpace(trimmedCurrentId) && string.Equals(s.DeviceId, trimmedCurrentId, StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(s => s.IsEnabled)
            .ThenByDescending(s => s.LastUsedAt ?? s.CreatedAt)
            .Select(s => ProjectDevice(s, userPrefs, availableTypes, trimmedCurrentId))
            .ToList();

        var subscribedDevicesCount = rawDevices.Count(s => s.IsEnabled);
        return Ok(new
        {
            preferences = userPrefs,
            availableTypes,
            canEditAccountDefaults = isAdmin,
            subscribedDevicesCount,
            totalDevicesCount = rawDevices.Count,
            devices = orderedDevices,
            isStaff
        });
    }

    /// <summary>GET /api/notifications/devices — قائمة الأجهزة المسجلة للإشعارات بشكل منفصل لكل جهاز</summary>
    [HttpGet("devices")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> GetDevices([FromQuery] string? currentDeviceId = null)
    {
        await VapidConfigHelper.EnsurePushSubscriptionSchemaAsync(_db, _tenantContext?.CurrentTenant?.Slug);

        var userId = GetUserId();
        var user = await _db.Users.AsNoTracking()
            .Where(u => u.Id == userId)
            .Select(u => new { u.Id, u.NotificationPreferences })
            .FirstOrDefaultAsync();

        var isAdmin = await IsPrivilegedAdminAsync(userId);
        var userPrefs = NotificationService.ParseAccountAllowedTypes(user?.NotificationPreferences, allowAllIfUnset: isAdmin);
        var availableTypes = isAdmin ? NotificationService.DefaultStaffNotificationTypes.ToList() : userPrefs;

        var rawDevices = await _db.Set<PushSubscription>()
            .AsNoTracking()
            .Where(s => s.UserId == userId)
            .OrderByDescending(s => s.LastUsedAt ?? s.CreatedAt)
            .ToListAsync();

        var trimmedCurrentId = currentDeviceId?.Trim();
        var devices = rawDevices
            .OrderByDescending(s => !string.IsNullOrWhiteSpace(trimmedCurrentId) && string.Equals(s.DeviceId, trimmedCurrentId, StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(s => s.IsEnabled)
            .ThenByDescending(s => s.LastUsedAt ?? s.CreatedAt)
            .Select(s => ProjectDevice(s, userPrefs, availableTypes, trimmedCurrentId))
            .ToList();

        return Ok(new
        {
            devices,
            subscribedDevicesCount = rawDevices.Count(s => s.IsEnabled),
            totalDevicesCount = rawDevices.Count,
            availableTypes,
            canEditAccountDefaults = isAdmin
        });
    }

    /// <summary>PUT /api/notifications/devices/{id} — تعديل تفعيل أو اسم أو أنواع إشعارات جهاز محدد بشكل مستقل (ضمن المسموح من الإدارة)</summary>
    [HttpPut("devices/{id:int}")]
    public async Task<IActionResult> UpdateDevice(int id, [FromBody] UpdateDeviceNotificationDto dto)
    {
        await VapidConfigHelper.EnsurePushSubscriptionSchemaAsync(_db, _tenantContext?.CurrentTenant?.Slug);

        var userId = GetUserId();
        var sub = await _db.Set<PushSubscription>()
            .FirstOrDefaultAsync(s => s.Id == id && s.UserId == userId);

        if (sub == null) return NotFound(new { error = "الجهاز غير موجود" });

        var user = await _db.Users.AsNoTracking()
            .Where(u => u.Id == userId)
            .Select(u => new { u.NotificationPreferences })
            .FirstOrDefaultAsync();
        var isAdmin = await IsPrivilegedAdminAsync(userId);
        var userPrefs = NotificationService.ParseAccountAllowedTypes(user?.NotificationPreferences, allowAllIfUnset: isAdmin);
        var availableTypes = isAdmin ? NotificationService.DefaultStaffNotificationTypes.ToList() : userPrefs;

        if (dto.IsEnabled.HasValue)
        {
            sub.IsEnabled = dto.IsEnabled.Value;
        }

        if (dto.DeviceName != null)
        {
            var trimmedName = dto.DeviceName.Trim();
            if (!string.IsNullOrEmpty(trimmedName))
            {
                sub.DeviceName = trimmedName.Length > 150 ? trimmedName[..150] : trimmedName;
            }
        }

        if (dto.ClearCustomPreferences)
        {
            sub.NotificationPreferences = null;
        }
        else if (dto.Preferences != null)
        {
            var cleaned = NotificationService.CleanPreferenceTypes(dto.Preferences);
            if (!isAdmin)
            {
                cleaned = IntersectWithAllowed(cleaned, availableTypes);
            }
            sub.NotificationPreferences = cleaned.Count > 0
                ? JsonSerializer.Serialize(cleaned)
                : JsonSerializer.Serialize(new[] { "None" });
        }

        await _db.SaveChangesAsync();

        return Ok(new
        {
            success = true,
            device = ProjectDevice(sub, userPrefs, availableTypes, sub.DeviceId)
        });
    }

    /// <summary>DELETE /api/notifications/devices/{id} — إزالة جهاز محدد من استقبال الإشعارات</summary>
    [HttpDelete("devices/{id:int}")]
    public async Task<IActionResult> DeleteDevice(int id)
    {
        await VapidConfigHelper.EnsurePushSubscriptionSchemaAsync(_db, _tenantContext?.CurrentTenant?.Slug);

        var userId = GetUserId();
        var sub = await _db.Set<PushSubscription>()
            .FirstOrDefaultAsync(s => s.Id == id && s.UserId == userId);

        if (sub == null) return NotFound(new { error = "الجهاز غير موجود" });

        _db.Set<PushSubscription>().Remove(sub);
        await _db.SaveChangesAsync();

        return Ok(new { success = true, deletedId = id });
    }

    /// <summary>PUT /api/notifications/preferences — تحديث أنواع الإشعارات الافتراضية للحساب الحالي (للإدارة فقط)</summary>
    [HttpPut("preferences")]
    public async Task<IActionResult> UpdateMyPreferences([FromBody] UpdateMyNotificationPreferencesDto dto)
    {
        var userId = GetUserId();
        if (!await IsPrivilegedAdminAsync(userId))
        {
            return StatusCode(403, new { error = "صلاحيات الإشعارات يحددها مدير النظام فقط من صفحة إدارة الموظفين." });
        }

        var user = await _db.Users.FirstOrDefaultAsync(u => u.Id == userId);
        if (user == null) return NotFound();

        var cleaned = NotificationService.CleanPreferenceTypes(dto?.Preferences);

        // Store ["None"] when explicitly disabled so intentional mute is distinguished from unset
        user.NotificationPreferences = cleaned.Count > 0
            ? JsonSerializer.Serialize(cleaned)
            : JsonSerializer.Serialize(new[] { "None" });
        await _db.SaveChangesAsync();

        return Ok(new { success = true, preferences = cleaned });
    }

    /// <summary>POST /api/notifications/subscribe — تسجيل أو تحديث جهاز محدد لاستقبال الإشعارات بشكل مستقل</summary>
    [HttpPost("subscribe")]
    public async Task<IActionResult> Subscribe([FromBody] PushSubscriptionDto dto)
    {
        await VapidConfigHelper.EnsurePushSubscriptionSchemaAsync(_db, _tenantContext?.CurrentTenant?.Slug);

        var userId = GetUserId();
        if (string.IsNullOrWhiteSpace(dto?.Endpoint) ||
            string.IsNullOrWhiteSpace(dto.P256dh) ||
            string.IsNullOrWhiteSpace(dto.Auth))
        {
            return BadRequest(new { error = "Invalid push subscription payload (endpoint, p256dh, and auth are required)." });
        }

        var endpoint = dto.Endpoint.Trim();
        var p256dh = dto.P256dh.Trim();
        var auth = dto.Auth.Trim();
        var deviceId = string.IsNullOrWhiteSpace(dto.DeviceId) ? null : dto.DeviceId.Trim();
        if (deviceId != null && deviceId.Length > 100) deviceId = deviceId[..100];

        var rawUa = Request?.Headers["User-Agent"].ToString();
        var parsedUa = VapidConfigHelper.ParseUserAgentDeviceInfo(rawUa);

        var incomingDeviceName = !string.IsNullOrWhiteSpace(dto.DeviceName) ? dto.DeviceName.Trim() : parsedUa.DeviceName;
        if (incomingDeviceName.Length > 150) incomingDeviceName = incomingDeviceName[..150];
        var incomingDeviceType = !string.IsNullOrWhiteSpace(dto.DeviceType) ? dto.DeviceType.Trim().ToLowerInvariant() : parsedUa.DeviceType;
        var incomingPlatform = !string.IsNullOrWhiteSpace(dto.Platform) ? dto.Platform.Trim() : parsedUa.Platform;
        var incomingBrowser = !string.IsNullOrWhiteSpace(dto.Browser) ? dto.Browser.Trim() : parsedUa.Browser;
        var truncatedUa = !string.IsNullOrWhiteSpace(rawUa) && rawUa.Length > 500 ? rawUa[..500] : rawUa;

        var isAdmin = await IsPrivilegedAdminAsync(userId);
        var currentUser = await _db.Users.FirstOrDefaultAsync(u => u.Id == userId);
        var allowedAccountTypes = isAdmin
            ? NotificationService.DefaultStaffNotificationTypes.ToList()
            : NotificationService.ParseAccountAllowedTypes(currentUser?.NotificationPreferences, allowAllIfUnset: false);

        string? SanitizeDevicePrefs(IEnumerable<string>? requested)
        {
            var cleaned = NotificationService.CleanPreferenceTypes(requested);
            if (!isAdmin) cleaned = IntersectWithAllowed(cleaned, allowedAccountTypes);
            return cleaned.Count > 0
                ? JsonSerializer.Serialize(cleaned)
                : JsonSerializer.Serialize(new[] { "None" });
        }

        // Upsert by endpoint OR same physical deviceId (handles key rotation AND user switch on the same device/browser)
        var matchingRows = await _db.Set<PushSubscription>()
            .Where(s => s.Endpoint == endpoint || (deviceId != null && s.DeviceId == deviceId))
            .ToListAsync();

        PushSubscription primary;
        if (matchingRows.Count == 0)
        {
            var initialDevicePrefs = dto.Preferences != null ? SanitizeDevicePrefs(dto.Preferences) : null;

            primary = new PushSubscription
            {
                UserId = userId,
                Endpoint = endpoint,
                P256dh = p256dh,
                Auth = auth,
                DeviceId = deviceId,
                DeviceName = incomingDeviceName,
                DeviceType = incomingDeviceType,
                Platform = incomingPlatform,
                Browser = incomingBrowser,
                UserAgent = truncatedUa,
                IsEnabled = true,
                NotificationPreferences = initialDevicePrefs,
                CreatedAt = DateTime.UtcNow,
                LastUsedAt = DateTime.UtcNow
            };
            _db.Set<PushSubscription>().Add(primary);
        }
        else
        {
            primary = matchingRows.FirstOrDefault(s => s.UserId == userId && deviceId != null && s.DeviceId == deviceId)
                ?? matchingRows.FirstOrDefault(s => s.UserId == userId)
                ?? matchingRows[0];

            var userSwitched = !string.Equals(primary.UserId, userId, StringComparison.Ordinal);
            primary.UserId = userId;
            primary.Endpoint = endpoint;
            primary.P256dh = p256dh;
            primary.Auth = auth;
            if (deviceId != null) primary.DeviceId = deviceId;
            if (string.IsNullOrWhiteSpace(primary.DeviceName) || userSwitched)
                primary.DeviceName = incomingDeviceName;
            primary.DeviceType = incomingDeviceType;
            primary.Platform = incomingPlatform;
            primary.Browser = incomingBrowser;
            if (!string.IsNullOrWhiteSpace(truncatedUa)) primary.UserAgent = truncatedUa;
            primary.LastUsedAt = DateTime.UtcNow;
            primary.LastError = null;

            // Only force IsEnabled = true on explicit toggle or when switching accounts on the device;
            // background silent sync preserves remote IsEnabled = false so a muted PC never re-enables itself!
            if (dto.IsExplicitToggle || userSwitched)
            {
                primary.IsEnabled = true;
                if (userSwitched || string.Equals(primary.NotificationPreferences?.Trim(), "[\"None\"]", StringComparison.OrdinalIgnoreCase))
                {
                    primary.NotificationPreferences = null;
                }
            }

            if (dto.Preferences != null)
            {
                primary.NotificationPreferences = SanitizeDevicePrefs(dto.Preferences);
            }

            // Remove any stale duplicate rows for the same physical browser endpoint or deviceId
            foreach (var dup in matchingRows.Where(s => s.Id != primary.Id))
            {
                _db.Set<PushSubscription>().Remove(dup);
            }
        }

        // Only privileged Admin/SuperAdmin with literally null/empty NotificationPreferences default to all types.
        // Regular users NEVER auto-enable broadcast types on device subscribe — they strictly receive what the Admin assigned!
        List<string> activePrefs;
        if (currentUser != null && isAdmin)
        {
            var rawPrefs = currentUser.NotificationPreferences?.Trim();
            if (string.IsNullOrEmpty(rawPrefs))
            {
                activePrefs = NotificationService.DefaultStaffNotificationTypes.ToList();
                currentUser.NotificationPreferences = JsonSerializer.Serialize(activePrefs);
            }
            else
            {
                activePrefs = NotificationService.ParseAccountAllowedTypes(rawPrefs, allowAllIfUnset: true);
            }
        }
        else
        {
            activePrefs = allowedAccountTypes;
        }

        await _db.SaveChangesAsync();

        var vapid = await VapidConfigHelper.ResolveOrGenerateAsync(_db, _config, _tenantContext?.CurrentTenant?.Slug);
        var vapidConfigured = vapid != null && !string.IsNullOrEmpty(vapid.PublicKey);

        return Ok(new
        {
            success = true,
            subscriptionId = primary.Id,
            deviceId = primary.DeviceId,
            deviceName = primary.DeviceName,
            deviceType = primary.DeviceType,
            isEnabled = primary.IsEnabled,
            vapidConfigured,
            publicKey = vapid?.PublicKey,
            preferences = activePrefs
        });
    }

    /// <summary>POST /api/notifications/unsubscribe — إلغاء تسجيل هذا الجهاز فقط بدون التأثير على باقي الأجهزة</summary>
    [HttpPost("unsubscribe")]
    public async Task<IActionResult> Unsubscribe([FromBody] PushSubscriptionDto dto)
    {
        await VapidConfigHelper.EnsurePushSubscriptionSchemaAsync(_db, _tenantContext?.CurrentTenant?.Slug);

        var userId = GetUserId();
        var endpoint = dto?.Endpoint?.Trim();
        var deviceId = dto?.DeviceId?.Trim();
        if (string.IsNullOrWhiteSpace(endpoint) && string.IsNullOrWhiteSpace(deviceId))
            return Ok(new { success = true });

        var existing = await _db.Set<PushSubscription>()
            .Where(s => s.UserId == userId && (
                (!string.IsNullOrWhiteSpace(endpoint) && s.Endpoint == endpoint) ||
                (!string.IsNullOrWhiteSpace(deviceId) && s.DeviceId == deviceId)))
            .ToListAsync();

        if (existing.Any())
        {
            _db.Set<PushSubscription>().RemoveRange(existing);
            await _db.SaveChangesAsync();
        }

        return Ok(new { success = true, removedCount = existing.Count });
    }

    /// <summary>GET /api/notifications/test-push — أداة تشخيص وإرسال إشعار تجريبي فوري</summary>
    [HttpGet("test-push")]
    public Task<IActionResult> TestPushGet([FromQuery] int? subscriptionId = null, [FromQuery] string? deviceId = null)
    {
        var hasFilter = subscriptionId.HasValue || !string.IsNullOrWhiteSpace(deviceId);
        return TestPush(hasFilter ? new TestPushRequestDto { SubscriptionId = subscriptionId, DeviceId = deviceId } : null);
    }

    /// <summary>POST /api/notifications/test-push — إرسال إشعار تجريبي لجهاز محدد (أو كل الأجهزة المفعّلة لو لم يُحدد جهاز)</summary>
    [HttpPost("test-push")]
    public async Task<IActionResult> TestPush([FromBody(EmptyBodyBehavior = Microsoft.AspNetCore.Mvc.ModelBinding.EmptyBodyBehavior.Allow)] TestPushRequestDto? dto = null)
    {
        await VapidConfigHelper.EnsurePushSubscriptionSchemaAsync(_db, _tenantContext?.CurrentTenant?.Slug);

        var userId = GetUserId();
        var targetSubId = dto?.SubscriptionId;
        var targetDeviceId = string.IsNullOrWhiteSpace(dto?.DeviceId) ? null : dto!.DeviceId!.Trim();
        var targetEndpoint = string.IsNullOrWhiteSpace(dto?.Endpoint) ? null : dto!.Endpoint!.Trim();
        var targetingSpecificDevice = targetSubId.HasValue || targetDeviceId != null || targetEndpoint != null;

        var query = _db.Set<PushSubscription>().Where(s => s.UserId == userId);
        if (targetSubId.HasValue)
        {
            query = query.Where(s => s.Id == targetSubId.Value);
        }
        else if (targetDeviceId != null || targetEndpoint != null)
        {
            query = query.Where(s =>
                (targetDeviceId != null && s.DeviceId == targetDeviceId) ||
                (targetEndpoint != null && s.Endpoint == targetEndpoint));
        }
        else
        {
            query = query.Where(s => s.IsEnabled);
        }

        var subscriptions = await query.ToListAsync();
        if (!subscriptions.Any())
        {
            return BadRequest(new
            {
                error = targetingSpecificDevice
                    ? "هذا الجهاز غير مسجّل على السيرفر لاستقبال إشعارات الخلفية بعد. يرجى الضغط على زر تفعيل الإشعارات على هذا الجهاز أولاً."
                    : "لا توجد أجهزة مفعّلة لهذا المستخدم. يرجى الضغط على زر تفعيل الإشعارات أولاً."
            });
        }

        var vapid = await VapidConfigHelper.ResolveOrGenerateAsync(_db, _config, _tenantContext?.CurrentTenant?.Slug);
        if (vapid == null)
            return BadRequest(new { error = "تعذر تهيئة مفاتيح VAPID على السيرفر." });

        var pushOptions = VapidConfigHelper.BuildHighUrgencyPushOptions(vapid, ttlSeconds: 3600);
        using var webPushClient = new WebPush.WebPushClient();
        var testId = $"test-{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}";
        var payload = System.Text.Json.JsonSerializer.Serialize(new
        {
            notificationId = testId,
            tag = $"raakiza-{testId}",
            titleAr = "إشعار تجريبي من ركيزة ✅",
            titleEn = "Raakiza Test Notification ✅",
            msgAr = "تم تفعيل الإشعارات بنجاح! ستصلك تنبيهات الطلبات والمخزون مباشرة على هذا الجهاز.",
            msgEn = "Push notifications are active! You will receive order and stock alerts directly on this device.",
            type = "System",
            orderId = (int?)null,
            url = "/admin/notifications"
        });

        var results = new System.Collections.Concurrent.ConcurrentBag<object>();
        var staleSubs = new System.Collections.Concurrent.ConcurrentBag<PushSubscription>();
        var succeededIds = new System.Collections.Concurrent.ConcurrentBag<int>();
        var failedErrors = new System.Collections.Concurrent.ConcurrentDictionary<int, string>();
        using var concurrency = new SemaphoreSlim(10, 10);

        var tasks = subscriptions.Select(async sub =>
        {
            await concurrency.WaitAsync();
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                var pushSubscription = new WebPush.PushSubscription(sub.Endpoint, sub.P256dh, sub.Auth);
                await webPushClient.SendNotificationAsync(pushSubscription, payload, pushOptions, cts.Token);
                succeededIds.Add(sub.Id);
                results.Add(new { id = sub.Id, deviceId = sub.DeviceId, deviceName = sub.DeviceName, endpoint = sub.Endpoint, success = true });
            }
            catch (WebPush.WebPushException ex)
            {
                if (VapidConfigHelper.IsPermanentSubscriptionFailure(ex))
                {
                    staleSubs.Add(sub);
                }
                else
                {
                    var errText = $"HTTP {(int)ex.StatusCode}: {ex.Message}";
                    failedErrors[sub.Id] = errText.Length > 480 ? errText[..480] : errText;
                }
                results.Add(new { id = sub.Id, deviceId = sub.DeviceId, deviceName = sub.DeviceName, endpoint = sub.Endpoint, success = false, error = ex.Message, statusCode = (int)ex.StatusCode });
            }
            catch (OperationCanceledException)
            {
                failedErrors[sub.Id] = "Timeout (15s)";
                results.Add(new { id = sub.Id, deviceId = sub.DeviceId, deviceName = sub.DeviceName, endpoint = sub.Endpoint, success = false, error = "Timeout (15s)" });
            }
            catch (Exception ex)
            {
                var errText = ex.Message ?? "Delivery failed";
                failedErrors[sub.Id] = errText.Length > 480 ? errText[..480] : errText;
                results.Add(new { id = sub.Id, deviceId = sub.DeviceId, deviceName = sub.DeviceName, endpoint = sub.Endpoint, success = false, error = ex.Message });
            }
            finally
            {
                concurrency.Release();
            }
        }).ToList();

        await Task.WhenAll(tasks);

        var nowUtc = DateTime.UtcNow;
        var okIds = succeededIds.ToHashSet();
        foreach (var sub in subscriptions)
        {
            if (okIds.Contains(sub.Id))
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
            _db.Set<PushSubscription>().RemoveRange(staleSubs);
        }
        await _db.SaveChangesAsync();

        var deliveredCount = okIds.Count;
        return Ok(new
        {
            success = deliveredCount > 0,
            deliveredCount,
            subCount = subscriptions.Count,
            targetedSingleDevice = targetingSpecificDevice,
            vapidSource = vapid.Source,
            results = results.ToList()
        });
    }
}
