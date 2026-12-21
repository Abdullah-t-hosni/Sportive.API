using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Sportive.API.Attributes;
using Sportive.API.Data;
using Sportive.API.Hubs;
using Sportive.API.Interfaces;
using Sportive.API.Models;
using Sportive.API.Models.System;
using Sportive.API.Services;
using Sportive.API.Utils;
namespace Sportive.API.Controllers.Webhooks;

[ApiController]
[Route("api/webhooks/whatsapp")]
[Route("api/whatsapp/webhook")]
[Route("webhooks/whatsapp")]
[Route("whatsapp/webhook")]
public class WhatsAppWebhookController : ControllerBase
{
    private readonly AppDbContext _db;
    private readonly INotificationService _notificationService;
    private readonly IHubContext<NotificationHub> _hubContext;
    private readonly ITenantContext _tenantContext;
    private readonly IConfiguration _config;
    private readonly IImageService _imageService;
    private readonly IHttpClientFactory _httpFactory;
    private readonly ILogger<WhatsAppWebhookController> _logger;

    public WhatsAppWebhookController(
        AppDbContext db,
        INotificationService notificationService,
        IHubContext<NotificationHub> hubContext,
        ITenantContext tenantContext,
        IConfiguration config,
        IImageService imageService,
        IHttpClientFactory httpFactory,
        ILogger<WhatsAppWebhookController> logger)
    {
        _db = db;
        _notificationService = notificationService;
        _hubContext = hubContext;
        _tenantContext = tenantContext;
        _config = config;
        _imageService = imageService;
        _httpFactory = httpFactory;
        _logger = logger;
    }

    private string GetPrefix() => _tenantContext.CurrentTenant?.Slug?.ToLowerInvariant() ?? "global";

    /// <summary>
    /// Verification endpoint for Webhook Setup
    /// GET /api/webhooks/whatsapp
    /// </summary>
    [HttpGet]
    [AllowAnonymous]
    public async Task<IActionResult> VerifyWebhook([FromQuery(Name = "hub.challenge")] string? challenge)
    {
        if (!WhatsAppSecretHelper.HasValidGatewaySecret(Request, _config) &&
            !await WhatsAppSecretHelper.IsAuthorizedStaffAsync(HttpContext, ModuleKeys.OnlineWhatsapp, ModuleKeys.Settings))
        {
            return Unauthorized(new { status = "error", message = "Unauthorized webhook verification" });
        }

        if (!string.IsNullOrEmpty(challenge))
        {
            return Ok(challenge);
        }
        return Ok(new { status = "WhatsApp Webhook Listener Active", timestamp = DateTime.UtcNow });
    }

    /// <summary>
    /// Primary Webhook Handler for incoming WhatsApp messages from Gateway / Baileys / Wapilot
    /// POST /api/webhooks/whatsapp
    /// </summary>
    [HttpPost]
    [AllowAnonymous]
    public async Task<IActionResult> HandleIncomingMessage([FromBody] JsonElement payload)
    {
        try
        {
            if (!WhatsAppSecretHelper.HasValidGatewaySecret(Request, _config, payload) &&
                !await WhatsAppSecretHelper.IsAuthorizedStaffAsync(
                    HttpContext,
                    ModuleKeys.OnlineWhatsapp,
                    ModuleKeys.OnlineOrders,
                    ModuleKeys.Orders,
                    ModuleKeys.Pos,
                    ModuleKeys.Settings))
            {
                return Unauthorized(new { status = "error", message = "Unauthorized webhook payload" });
            }

            _logger.LogDebug("Received WhatsApp Webhook payload");

            string? phone = ExtractPhone(payload);
            string? customerName = ExtractCustomerName(payload);
            string? messageText = ExtractMessageText(payload);
            bool fromMe = ExtractFromMe(payload);

            if (string.IsNullOrWhiteSpace(phone) && string.IsNullOrWhiteSpace(messageText))
            {
                return BadRequest(new { status = "error", message = "Missing phone number and message content" });
            }

            var (cleanPhone, intlPhone, rawDigits) = WhatsAppSecretHelper.NormalizeEgyptianPhoneVariants(phone);

            // Look up customer in database by phone or hash (try both local and intl)
            Customer? customer = null;
            int? customerId = null;

            if (!string.IsNullOrEmpty(cleanPhone))
            {
                var phoneHashLocal = Customer.EncryptionHelper?.ComputeSearchHash(cleanPhone) ?? cleanPhone;
                var phoneHashIntl = Customer.EncryptionHelper?.ComputeSearchHash(intlPhone) ?? intlPhone;
                customer = await _db.Customers
                    .FirstOrDefaultAsync(c => c.PhoneHash == phoneHashLocal || c.PhoneHash == phoneHashIntl);

                if (customer != null)
                {
                    customerId = customer.Id;
                    if (string.IsNullOrEmpty(customerName) || customerName.ToLower().Contains("guest") || customerName.ToLower().Contains("زائر"))
                    {
                        customerName = customer.FullName;
                    }
                }
            }

            var displayName = !string.IsNullOrWhiteSpace(customerName) ? customerName : (!string.IsNullOrWhiteSpace(cleanPhone) ? cleanPhone : "عميل واتساب");
            var displayMsg = !string.IsNullOrWhiteSpace(messageText) ? messageText : "رسالة جديدة عبر الواتساب";

            var titleAr = $"💬 رسالة واتساب: {displayName} ({cleanPhone})";
            var titleEn = $"💬 WhatsApp from {displayName} ({cleanPhone})";

            var chatLink = $"/admin/store-management?tab=orders&chatPhone={cleanPhone}&customerName={Uri.EscapeDataString(displayName)}&openChat=true";

            // Only send staff audio/toast notifications for INCOMING customer messages (fromMe == false)
            if (!fromMe)
            {
                await _notificationService.SendAsync(
                    userId: null,
                    titleAr: titleAr,
                    titleEn: titleEn,
                    msgAr: displayMsg,
                    msgEn: displayMsg,
                    type: "WhatsApp",
                    orderId: customerId,
                    link: chatLink
                );
            }

            // Ensure quote columns exist before EF queries WhatsAppMessages
            await WhatsAppSecretHelper.EnsureWhatsAppMessageQuoteColumnsAsync(_db);

            // Extract optional fields from payload (mediaUrl, mediaType, fileName, externalId, quote fields, timestamp, gatewayType)
            string? rawMediaUrl = GetPropCaseInsensitive(payload, "mediaUrl", "media_url");
            string? mediaType = GetPropCaseInsensitive(payload, "mediaType", "media_type");
            string? fileName = GetPropCaseInsensitive(payload, "fileName", "file_name");
            string? externalId = GetPropCaseInsensitive(payload, "externalId", "external_id", "waMessageId");
            string? quotedExternalId = GetPropCaseInsensitive(payload, "quotedExternalId", "quoted_external_id");
            string? quotedText = GetPropCaseInsensitive(payload, "quotedText", "quoted_text");
            string? quotedSender = GetPropCaseInsensitive(payload, "quotedSender", "quoted_sender");
            string gatewayType = GetPropCaseInsensitive(payload, "gatewayType", "session") ?? "store";

            if (quotedText != null && quotedText.Length > 480)
                quotedText = quotedText[..480];

            // Handle timestamp: if it's Unix seconds (~10 digits), convert to ms
            long timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (payload.TryGetProperty("timestamp", out var tsEl) && tsEl.ValueKind == JsonValueKind.Number)
            {
                var tsRaw = tsEl.GetInt64();
                // If value is <= 2e10 (year ~2603 in seconds), it's Unix seconds, not ms
                timestamp = tsRaw < 20_000_000_000L ? tsRaw * 1000L : tsRaw;
            }

            // Check existing message FIRST so echoes from CRM-sent media already on Cloudinary don't trigger a duplicate upload
            var existingMsg = await _db.WhatsAppMessages
                .OrderByDescending(m => m.Timestamp)
                .FirstOrDefaultAsync(m => (m.Phone == cleanPhone || m.Phone == intlPhone || m.Phone == rawDigits)
                            && m.Text == displayMsg && m.FromMe == fromMe
                            && Math.Abs(m.Timestamp - timestamp) < 15000);

            string? mediaUrl = null;
            if (!string.IsNullOrWhiteSpace(rawMediaUrl))
            {
                if (rawMediaUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                    rawMediaUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                    rawMediaUrl.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                {
                    mediaUrl = rawMediaUrl.Trim();
                }
                else
                {
                    var gwBase = await WhatsAppSecretHelper.ResolveGatewayUrlAsync(_db, _config, gatewayType);
                    mediaUrl = WhatsAppSecretHelper.ResolveAbsoluteMediaUrl(rawMediaUrl, gwBase);
                }

                var existingIsCloudinary = existingMsg?.MediaUrl?.Contains("res.cloudinary.com", StringComparison.OrdinalIgnoreCase) == true;
                if (existingIsCloudinary)
                {
                    mediaUrl = existingMsg!.MediaUrl;
                }
                else
                {
                    // Persist ephemeral gateway /media/... files (voice notes, images, docs) to Cloudinary so they survive redeploys
                    var permanentUrl = await TryPersistGatewayMediaToCloudinaryAsync(mediaUrl, mediaType, fileName);
                    if (!string.IsNullOrWhiteSpace(permanentUrl))
                        mediaUrl = permanentUrl;
                }
            }
            else if (!string.IsNullOrWhiteSpace(existingMsg?.MediaUrl))
            {
                mediaUrl = existingMsg.MediaUrl;
            }

            Guid messageId;
            string? finalExternalId = externalId;
            string? finalQuotedExternalId = quotedExternalId;
            string? finalQuotedText = quotedText;
            string? finalQuotedSender = quotedSender;
            if (existingMsg == null)
            {
                var waMessage = new WhatsAppMessage
                {
                    Phone = cleanPhone ?? string.Empty, // Always store as normalized phone or LID
                    CustomerName = displayName,
                    Text = displayMsg,
                    FromMe = fromMe,
                    IsRead = fromMe,
                    Timestamp = timestamp,
                    MediaUrl = mediaUrl,
                    MediaType = mediaType,
                    FileName = fileName,
                    ExternalMessageId = externalId,
                    QuotedExternalId = quotedExternalId,
                    QuotedText = quotedText,
                    QuotedSender = quotedSender,
                    CreatedAt = DateTime.UtcNow
                };
                _db.WhatsAppMessages.Add(waMessage);
                await _db.SaveChangesAsync();
                messageId = waMessage.Id;
            }
            else
            {
                messageId = existingMsg.Id;
                var changed = false;
                var existingIsCloudinary = existingMsg.MediaUrl?.Contains("res.cloudinary.com", StringComparison.OrdinalIgnoreCase) == true;
                var incomingIsCloudinary = mediaUrl?.Contains("res.cloudinary.com", StringComparison.OrdinalIgnoreCase) == true;
                if (!string.IsNullOrWhiteSpace(mediaUrl) &&
                    (string.IsNullOrWhiteSpace(existingMsg.MediaUrl) || (!existingIsCloudinary && incomingIsCloudinary)))
                {
                    existingMsg.MediaUrl = mediaUrl;
                    existingMsg.MediaType = mediaType ?? existingMsg.MediaType;
                    existingMsg.FileName = fileName ?? existingMsg.FileName;
                    changed = true;
                }
                if (string.IsNullOrWhiteSpace(existingMsg.ExternalMessageId) && !string.IsNullOrWhiteSpace(externalId))
                {
                    existingMsg.ExternalMessageId = externalId;
                    changed = true;
                }
                if (string.IsNullOrWhiteSpace(existingMsg.QuotedText) && !string.IsNullOrWhiteSpace(quotedText))
                {
                    existingMsg.QuotedExternalId = quotedExternalId;
                    existingMsg.QuotedText = quotedText;
                    existingMsg.QuotedSender = quotedSender;
                    changed = true;
                }
                if (changed)
                    await _db.SaveChangesAsync();

                finalExternalId = existingMsg.ExternalMessageId;
                finalQuotedExternalId = existingMsg.QuotedExternalId;
                finalQuotedText = existingMsg.QuotedText;
                finalQuotedSender = existingMsg.QuotedSender;
            }

            // When a human staff member replies from the WhatsApp Business mobile app directly,
            // auto-mark earlier unread incoming messages from this customer as read and promote "new" -> "waiting_customer".
            if (fromMe && !WhatsAppSecretHelper.IsLikelyAutoGreeting(displayMsg) && !string.IsNullOrEmpty(cleanPhone))
            {
                await _db.WhatsAppMessages
                    .Where(m => !m.FromMe && !m.IsRead
                        && (m.Phone == cleanPhone || m.Phone == intlPhone || m.Phone == rawDigits)
                        && m.Timestamp <= timestamp)
                    .ExecuteUpdateAsync(s => s.SetProperty(u => u.IsRead, true));

                await WhatsAppSecretHelper.TryTransitionChatStatusTagAsync(_db, cleanPhone, "new", "waiting_customer");
            }

            // Broadcast real-time WhatsApp message event ONLY to authorized staff/admin SignalR group
            var prefix = GetPrefix();
            await _hubContext.Clients.Group($"{prefix}_Admin").SendAsync("ReceiveWhatsAppMessage", new
            {
                id = messageId.ToString(),
                phone = cleanPhone,
                customerName = displayName,
                text = displayMsg,
                timestamp = timestamp,
                fromMe = fromMe,
                mediaUrl = mediaUrl,
                mediaType = mediaType,
                fileName = fileName,
                externalMessageId = finalExternalId,
                quotedExternalId = finalQuotedExternalId,
                quotedText = finalQuotedText,
                quotedSender = finalQuotedSender,
                gatewayType = gatewayType,
                link = chatLink
            });

            _logger.LogDebug("Dispatched WhatsApp SignalR message for {Name} ({Phone}), fromMe={FromMe}", displayName, cleanPhone, fromMe);

            return Ok(new
            {
                status = "success",
                notified = true,
                customer = displayName,
                phone = cleanPhone,
                message = displayMsg
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error processing WhatsApp webhook");
            return StatusCode(500, new { status = "error", message = ex.Message });
        }
    }

    private static string? GetPropCaseInsensitive(JsonElement elem, params string[] names)
    {
        if (elem.ValueKind != JsonValueKind.Object) return null;

        foreach (var prop in elem.EnumerateObject())
        {
            foreach (var target in names)
            {
                if (string.Equals(prop.Name, target, StringComparison.OrdinalIgnoreCase))
                {
                    if (prop.Value.ValueKind == JsonValueKind.String)
                        return prop.Value.GetString();
                    if (prop.Value.ValueKind == JsonValueKind.Number)
                        return prop.Value.GetRawText();
                }
            }
        }
        return null;
    }

    private static string? ExtractPhone(JsonElement payload)
    {
        var p = GetPropCaseInsensitive(payload, "phone", "from", "sender", "remoteJid", "jid");
        if (!string.IsNullOrEmpty(p)) return p;

        if (payload.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object)
        {
            if (data.TryGetProperty("key", out var key) && key.ValueKind == JsonValueKind.Object)
            {
                var jid = GetPropCaseInsensitive(key, "remoteJid", "participant", "from");
                if (!string.IsNullOrEmpty(jid)) return jid;
            }
            var dPhone = GetPropCaseInsensitive(data, "phone", "from", "sender", "remoteJid");
            if (!string.IsNullOrEmpty(dPhone)) return dPhone;
        }
        return null;
    }

    private static string? ExtractCustomerName(JsonElement payload)
    {
        var n = GetPropCaseInsensitive(payload, "customerName", "name", "pushName", "author");
        if (!string.IsNullOrEmpty(n)) return n;

        if (payload.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object)
        {
            var dn = GetPropCaseInsensitive(data, "pushName", "customerName", "name", "verifiedBizName");
            if (!string.IsNullOrEmpty(dn)) return dn;
        }
        return null;
    }

    private static string? ExtractMessageText(JsonElement payload)
    {
        var direct = GetPropCaseInsensitive(payload, "message", "text", "body", "conversation", "caption");
        if (!string.IsNullOrEmpty(direct)) return direct;

        if (payload.TryGetProperty("message", out var msgObj) && msgObj.ValueKind == JsonValueKind.Object)
        {
            var subMsg = GetPropCaseInsensitive(msgObj, "conversation", "text", "caption");
            if (!string.IsNullOrEmpty(subMsg)) return subMsg;
        }

        if (payload.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object)
        {
            var dMsg = ExtractMessageText(data);
            if (!string.IsNullOrEmpty(dMsg)) return dMsg;
        }

        return null;
    }

    private static bool ExtractFromMe(JsonElement payload)
    {
        if (payload.TryGetProperty("fromMe", out var f1))
        {
            if (f1.ValueKind == JsonValueKind.True) return true;
            if (f1.ValueKind == JsonValueKind.String && bool.TryParse(f1.GetString(), out var b1)) return b1;
        }

        if (payload.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object)
        {
            if (data.TryGetProperty("key", out var key) && key.ValueKind == JsonValueKind.Object)
            {
                if (key.TryGetProperty("fromMe", out var f2))
                {
                    if (f2.ValueKind == JsonValueKind.True) return true;
                    if (f2.ValueKind == JsonValueKind.String && bool.TryParse(f2.GetString(), out var b2)) return b2;
                }
            }
        }
        return false;
    }

    /// <summary>
    /// Test endpoint to trigger a WhatsApp incoming message notification (Staff/Admin only)
    /// POST /api/webhooks/whatsapp/test
    /// </summary>
    [HttpPost("test")]
    [RequirePermission(ModuleKeys.OnlineWhatsapp + "," + ModuleKeys.Settings)]
    public async Task<IActionResult> TestWhatsAppNotification([FromBody] TestNotificationRequest request)
    {
        var cleanPhone = Regex.Replace(request.Phone ?? "01000000000", @"[@a-zA-Z\.\+_\s-]", "");
        var customerName = request.CustomerName ?? "عميل تجريبي";
        var message = request.Message ?? "السلام عليكم، هل المنتج متاح؟";

        var titleAr = $"💬 رسالة واتساب: {customerName} ({cleanPhone})";
        var titleEn = $"💬 WhatsApp from {customerName} ({cleanPhone})";
        var chatLink = $"/admin/store-management?tab=orders&chatPhone={cleanPhone}&customerName={Uri.EscapeDataString(customerName)}&openChat=true";

        await _notificationService.SendAsync(
            userId: null,
            titleAr: titleAr,
            titleEn: titleEn,
            msgAr: message,
            msgEn: message,
            type: "WhatsApp",
            orderId: null,
            link: chatLink
        );

        await _hubContext.Clients.Group($"{GetPrefix()}_Admin").SendAsync("ReceiveWhatsAppMessage", new
        {
            phone = cleanPhone,
            customerName = customerName,
            text = message,
            timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            fromMe = false,
            link = chatLink
        });

        return Ok(new
        {
            success = true,
            message = "WhatsApp notification test dispatched successfully!",
            phone = cleanPhone,
            customer = customerName
        });
    }

    public class TestNotificationRequest
    {
        public string? Phone { get; set; }
        public string? CustomerName { get; set; }
        public string? Message { get; set; }
    }

    [HttpPost("ack")]
    [AllowAnonymous]
    public async Task<IActionResult> ReceiveMessageAck([FromBody] JsonElement payload)
    {
        if (!WhatsAppSecretHelper.HasValidGatewaySecret(Request, _config, payload) &&
            !await WhatsAppSecretHelper.IsAuthorizedStaffAsync(
                HttpContext,
                ModuleKeys.OnlineWhatsapp,
                ModuleKeys.OnlineOrders,
                ModuleKeys.Orders))
        {
            return Unauthorized(new { status = "error", message = "Unauthorized webhook payload" });
        }

        string? externalId = GetPropCaseInsensitive(payload, "externalId", "external_id", "waMessageId", "messageId", "id");
        int? ack = null;
        if (payload.TryGetProperty("ack", out var ackEl) && ackEl.ValueKind == JsonValueKind.Number)
            ack = ackEl.GetInt32();
        else if (payload.TryGetProperty("Ack", out var ackEl2) && ackEl2.ValueKind == JsonValueKind.Number)
            ack = ackEl2.GetInt32();

        if (string.IsNullOrWhiteSpace(externalId) || !ack.HasValue)
            return BadRequest(new { status = "error", message = "externalId and ack are required" });

        await WhatsAppSecretHelper.EnsureWhatsAppMessageQuoteColumnsAsync(_db);

        var msg = await _db.WhatsAppMessages.FirstOrDefaultAsync(m => m.ExternalMessageId == externalId);
        if (msg != null)
        {
            if (!msg.Ack.HasValue || ack.Value > msg.Ack.Value)
            {
                msg.Ack = ack.Value;
                await _db.SaveChangesAsync();
            }

            var (cleanPhone, _, _) = WhatsAppSecretHelper.NormalizeEgyptianPhoneVariants(msg.Phone);
            await _hubContext.Clients.Group($"{GetPrefix()}_Admin").SendAsync("WhatsAppMessageAck", new
            {
                id = msg.Id.ToString(),
                externalMessageId = msg.ExternalMessageId,
                phone = cleanPhone,
                ack = msg.Ack
            });
        }

        return Ok(new { status = "ok", updated = msg != null });
    }

    private async Task<string?> TryPersistGatewayMediaToCloudinaryAsync(string? candidateUrl, string? mediaType, string? fileName)
    {
        var (_, _, cloudUrl) = await WhatsAppSecretHelper.PersistGatewayMediaToCloudinaryAsync(
            _httpFactory, _imageService, candidateUrl, mediaType, fileName, _logger);
        return cloudUrl;
    }
}
