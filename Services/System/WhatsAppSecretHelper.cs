using System.Collections.Concurrent;
using System.Data;
using System.IO;
using System.Net.Http;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Sportive.API.Data;
using Sportive.API.Interfaces;
using Sportive.API.Models;
using Sportive.API.Utils;

namespace Sportive.API.Services;

/// <summary>
/// Shared helper for WhatsApp gateway secret validation, phone normalization, and staff authorization.
/// </summary>
public static class WhatsAppSecretHelper
{
    public const string DefaultFallbackSecret = "sportive_wa_secret_2026";
    public const string DefaultStoreGatewayUrl = "https://sportive-frontend-production.up.railway.app";
    public const string DefaultPosGatewayUrl = "https://sportive-frontend-production-65ac.up.railway.app";

    private static readonly Regex NonDigitsRegex = new(@"\D", RegexOptions.Compiled);
    private static readonly ConcurrentDictionary<string, bool> QuoteColumnsPatchedDbs = new();

    public static async Task EnsureWhatsAppMessageQuoteColumnsAsync(AppDbContext db)
    {
        var dbName = db.Database.GetDbConnection().Database ?? "default";
        if (QuoteColumnsPatchedDbs.ContainsKey(dbName))
            return;

        try
        {
            var conn = db.Database.GetDbConnection();
            if (conn.State != ConnectionState.Open)
                await conn.OpenAsync();

            foreach (var (colName, colDef) in new[]
            {
                ("ExternalMessageId", "VARCHAR(120) NULL"),
                ("QuotedExternalId", "VARCHAR(120) NULL"),
                ("QuotedText", "VARCHAR(500) NULL"),
                ("QuotedSender", "VARCHAR(150) NULL"),
                ("Ack", "INT NULL")
            })
            {
                using var checkCmd = conn.CreateCommand();
                checkCmd.CommandText = $@"
                    SELECT COUNT(*)
                    FROM information_schema.COLUMNS
                    WHERE TABLE_SCHEMA = DATABASE()
                      AND TABLE_NAME = 'WhatsAppMessages'
                      AND COLUMN_NAME = '{colName}'";
                if (Convert.ToInt32(await checkCmd.ExecuteScalarAsync() ?? 0) == 0)
                {
                    using var alterCmd = conn.CreateCommand();
                    alterCmd.CommandText = $"ALTER TABLE `WhatsAppMessages` ADD COLUMN `{colName}` {colDef};";
                    await alterCmd.ExecuteNonQueryAsync();
                }
            }

            QuoteColumnsPatchedDbs.TryAdd(dbName, true);
        }
        catch { }
    }

    public static string GenerateOrderShareHash(string orderNumber)
    {
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes("SportiveSecretInvoiceSaltKey2026"));
        var hashBytes = hmac.ComputeHash(Encoding.UTF8.GetBytes($"invoice-{orderNumber}"));
        return Convert.ToHexString(hashBytes).ToLowerInvariant()[..10];
    }

    public static string ResolveApiSecret(IConfiguration? config)
    {
        var configured = config?["WhatsApp:ApiSecret"]
            ?? config?["WhatsApp__ApiSecret"]
            ?? Environment.GetEnvironmentVariable("WHATSAPP_API_SECRET")
            ?? Environment.GetEnvironmentVariable("API_SECRET");

        return string.IsNullOrWhiteSpace(configured) ? DefaultFallbackSecret : configured.Trim();
    }

    public static bool SecretsMatch(string? candidate, string expected)
    {
        if (string.IsNullOrWhiteSpace(candidate) || string.IsNullOrWhiteSpace(expected))
            return false;

        var candHash = SHA256.HashData(Encoding.UTF8.GetBytes(candidate.Trim()));
        var expHash = SHA256.HashData(Encoding.UTF8.GetBytes(expected.Trim()));
        return CryptographicOperations.FixedTimeEquals(candHash, expHash);
    }

    public static bool HasValidGatewaySecret(HttpRequest request, IConfiguration? config, JsonElement? jsonBody = null)
    {
        var expected = ResolveApiSecret(config);

        if (request.Headers.TryGetValue("X-WhatsApp-Secret", out var headerVal) &&
            SecretsMatch(headerVal.ToString(), expected))
            return true;

        if (request.Query.TryGetValue("secret", out var queryVal) &&
            SecretsMatch(queryVal.ToString(), expected))
            return true;

        if (request.Query.TryGetValue("hub.verify_token", out var hubToken) &&
            SecretsMatch(hubToken.ToString(), expected))
            return true;

        if (jsonBody.HasValue && jsonBody.Value.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in jsonBody.Value.EnumerateObject())
            {
                if (string.Equals(prop.Name, "secret", StringComparison.OrdinalIgnoreCase) &&
                    prop.Value.ValueKind == JsonValueKind.String &&
                    SecretsMatch(prop.Value.GetString(), expected))
                {
                    return true;
                }
            }
        }

        return false;
    }

    public static async Task<bool> IsAuthorizedStaffAsync(HttpContext httpContext, params string[] modules)
    {
        var user = httpContext.User;
        if (user?.Identity?.IsAuthenticated != true)
            return false;

        if (user.IsInRole(AppRoles.SuperAdmin) || user.IsInRole(AppRoles.Admin) || user.IsInRole(AppRoles.Manager))
            return true;

        var userId = user.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrEmpty(userId))
            return false;

        var permissions = httpContext.RequestServices.GetService<IPermissionService>();
        if (permissions == null)
            return false;

        if (modules.Length > 0 && await permissions.CanViewAsync(userId, modules))
            return true;

        return false;
    }

    public static string NormalizeDigits(string? phone)
    {
        if (string.IsNullOrWhiteSpace(phone))
            return string.Empty;

        // Remove @s.whatsapp.net / @lid / device suffix :0 etc.
        var atIdx = phone.IndexOf('@');
        var raw = atIdx >= 0 ? phone[..atIdx] : phone;
        var colonIdx = raw.IndexOf(':');
        if (colonIdx >= 0) raw = raw[..colonIdx];

        // Convert Arabic-Indic / Persian digits to ASCII
        var sb = new StringBuilder(raw.Length);
        foreach (var ch in raw)
        {
            if (ch >= '٠' && ch <= '٩') sb.Append((char)('0' + (ch - '٠')));
            else if (ch >= '۰' && ch <= '۹') sb.Append((char)('0' + (ch - '۰')));
            else sb.Append(ch);
        }

        return NonDigitsRegex.Replace(sb.ToString(), string.Empty).Trim();
    }

    public static (string localPhone, string intlPhone, string rawDigits) NormalizeEgyptianPhoneVariants(string? phone)
    {
        var digits = NormalizeDigits(phone);
        if (string.IsNullOrEmpty(digits))
            return (string.Empty, string.Empty, string.Empty);

        // Preserve WhatsApp LID keys (> 13 digits not starting with 20 or 0020)
        if (digits.Length > 13 && !digits.StartsWith("20") && !digits.StartsWith("0020"))
            return (digits, digits, digits);

        string local = digits;
        if (digits.StartsWith("0020") && digits.Length == 14)
            local = "0" + digits[4..];
        else if (digits.StartsWith("20") && digits.Length == 12)
            local = "0" + digits[2..];
        else if (digits.StartsWith("1") && digits.Length == 10)
            local = "0" + digits;

        string intl = local.StartsWith("01") && local.Length == 11
            ? "2" + local
            : (local.StartsWith("20") ? local : (local.StartsWith("1") && local.Length == 10 ? "20" + local : digits));

        return (local, intl, digits);
    }

    public static bool IsPosSharingStoreSession(StoreInfo? settings)
        => string.Equals(settings?.WhatsAppPosGatewayUrl?.Trim(), "same-as-store", StringComparison.OrdinalIgnoreCase);

    public static async Task<string> ResolveGatewayUrlAsync(AppDbContext db, IConfiguration? config, string sessionType, string? requestedOverride = null)
    {
        var isPos = string.Equals(sessionType, "pos", StringComparison.OrdinalIgnoreCase);

        var settings = await db.StoreInfo.AsNoTracking().OrderBy(s => s.StoreConfigId).FirstOrDefaultAsync();
        var configuredUrl = isPos
            ? (IsPosSharingStoreSession(settings) ? null : settings?.WhatsAppPosGatewayUrl)
            : settings?.WhatsAppStoreGatewayUrl;

        if (!string.IsNullOrWhiteSpace(requestedOverride) && IsAllowedGatewayUrl(requestedOverride, configuredUrl))
            return requestedOverride.Trim().TrimEnd('/');

        if (!string.IsNullOrWhiteSpace(configuredUrl) && Uri.TryCreate(configuredUrl.Trim(), UriKind.Absolute, out _))
            return configuredUrl.Trim().TrimEnd('/');

        // When POS gateway URL is not set separately, reuse the Store gateway URL (multi-session WA-WEB)
        if (isPos && !string.IsNullOrWhiteSpace(settings?.WhatsAppStoreGatewayUrl) && Uri.TryCreate(settings.WhatsAppStoreGatewayUrl.Trim(), UriKind.Absolute, out _))
            return settings.WhatsAppStoreGatewayUrl.Trim().TrimEnd('/');

        var appSettingUrl = isPos ? config?["WhatsApp:PosServiceUrl"] : config?["WhatsApp:ServiceUrl"];
        if (!string.IsNullOrWhiteSpace(appSettingUrl))
            return appSettingUrl.Trim().TrimEnd('/');

        return DefaultStoreGatewayUrl;
    }

    public static string ResolveAbsoluteMediaUrl(string? mediaUrl, string gatewayBaseUrl)
    {
        if (string.IsNullOrWhiteSpace(mediaUrl))
            return string.Empty;

        var trimmed = mediaUrl.Trim();
        if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            return trimmed;
        }

        var pathPart = trimmed.StartsWith('/') ? trimmed : "/" + trimmed;
        return $"{gatewayBaseUrl.TrimEnd('/')}{pathPart}";
    }

    private static bool IsAllowedGatewayUrl(string candidate, string? configuredUrl)
    {
        if (!Uri.TryCreate(candidate.Trim(), UriKind.Absolute, out var uri))
            return false;

        bool isRailwayInternal = uri.Host.EndsWith(".railway.internal", StringComparison.OrdinalIgnoreCase);

        if (isRailwayInternal && string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase))
            return true;

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            return false;

        // Allow Railway gateway subdomains or exact host matching stored settings
        if (uri.Host.EndsWith(".up.railway.app", StringComparison.OrdinalIgnoreCase))
            return true;

        if (!string.IsNullOrWhiteSpace(configuredUrl) &&
            Uri.TryCreate(configuredUrl.Trim(), UriKind.Absolute, out var cfgUri) &&
            string.Equals(uri.Host, cfgUri.Host, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }

    public static bool IsLikelyAutoGreeting(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return false;

        var t = text.Trim();
        return t.Contains("شكرًا لاختيارك", StringComparison.OrdinalIgnoreCase)
            || t.Contains("شكرا لاختيارك", StringComparison.OrdinalIgnoreCase)
            || t.Contains("أهلاً بيك في Sportive 💙", StringComparison.OrdinalIgnoreCase)
            || t.Contains("Thank you for contacting", StringComparison.OrdinalIgnoreCase);
    }

    public static void EnqueueOrderPaymentWhatsAppAsync(
        IServiceScopeFactory scopeFactory,
        ILogger? logger,
        int orderId,
        decimal newlyPaidAmount,
        string? paymentMethodLabel = null)
    {
        if (newlyPaidAmount <= 0.01m || orderId <= 0)
            return;

        _ = Task.Run(async () =>
        {
            try
            {
                using var scope = scopeFactory.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var waApi = scope.ServiceProvider.GetRequiredService<IWhatsAppApiService>();

                var order = await db.Orders
                    .AsNoTracking()
                    .Include(o => o.Customer)
                    .FirstOrDefaultAsync(o => o.Id == orderId);

                if (order == null || order.Customer == null)
                    return;

                var storeSettings = await db.StoreInfo
                    .AsNoTracking()
                    .OrderBy(s => s.StoreConfigId)
                    .FirstOrDefaultAsync();

                var storeCountry = CountryPricingHelper.ResolveTenantCountry(storeSettings);
                var customerPhone = PhoneNumberHelper.ResolveCustomerWhatsAppPhone(
                    order.Customer.Phone,
                    order.Customer.SecondaryPhone,
                    storeCountry);

                if (string.IsNullOrWhiteSpace(customerPhone))
                    return;

                var storeBrandName = !string.IsNullOrWhiteSpace(storeSettings?.StoreBrandName)
                    ? storeSettings.StoreBrandName.Trim()
                    : "Sportive";

                var firstName = order.Customer.FullName?
                    .Split(' ', StringSplitOptions.RemoveEmptyEntries)
                    .FirstOrDefault() ?? "عميلنا العزيز";

                static string FormatAmt(decimal amt)
                {
                    var formatted = (amt % 1 == 0) ? amt.ToString("0") : amt.ToString("0.##");
                    return $"\u200E{formatted} ج.م";
                }

                string methodText = (paymentMethodLabel ?? order.PaymentMethod.ToString()).Trim() switch
                {
                    "InstaPay" or "إنستاباي" => " عبر إنستاباي",
                    "Vodafone" or "فودافون كاش" => " عبر فودافون كاش",
                    "Bank" or "BankTransfer" or "تحويل بنكي" => " عبر التحويل البنكي",
                    "CreditCard" or "فيزا / بطاقة" => " بالبطاقة",
                    "Cash" or "كاش" or "نقدي" => " نقداً",
                    "CustomerBalance" => " من رصيد العميل",
                    _ => ""
                };

                var totalAmount = Math.Max(0m, order.TotalAmount);
                var totalPaid = Math.Min(totalAmount, Math.Max(0m, order.PaidAmount));
                var remaining = Math.Max(0m, Math.Round(totalAmount - totalPaid, 2));

                string message;
                if (remaining > 0.01m)
                {
                    var remainingLabel = order.FulfillmentType == FulfillmentType.Pickup
                        ? "📌 *المتبقي للدفع عند الاستلام من الفرع:*"
                        : "📌 *المتبقي للدفع عند الاستلام:*";

                    message =
                        $"أهلاً {firstName} 👋\n" +
                        $"✅ تم استلام دفعة بقيمة *{FormatAmt(newlyPaidAmount)}*{methodText} على طلبك رقم *#{order.OrderNumber}* في {storeBrandName}.\n\n" +
                        $"🧾 إجمالي الطلب: {FormatAmt(totalAmount)}\n" +
                        $"💵 إجمالي المدفوع حتى الآن: *{FormatAmt(totalPaid)}*\n" +
                        $"{remainingLabel} *{FormatAmt(remaining)}*\n\n" +
                        $"شكراً لتعاملك مع {storeBrandName} 🙏";
                }
                else
                {
                    message =
                        $"أهلاً {firstName} 👋\n" +
                        $"✅ تم استلام دفعة بقيمة *{FormatAmt(newlyPaidAmount)}*{methodText} وسداد كامل قيمة طلبك رقم *#{order.OrderNumber}* في {storeBrandName} 🎉\n\n" +
                        $"🧾 إجمالي الطلب: {FormatAmt(totalAmount)}\n" +
                        $"💵 إجمالي المدفوع: *{FormatAmt(totalPaid)}*\n" +
                        $"✨ *المتبقي:* \u200E0 ج.م (مسدد بالكامل)\n\n" +
                        $"شكراً لتعاملك مع {storeBrandName} 🙏";
                }

                await waApi.SendWhatsAppMessageAsync(customerPhone, message, isPos: order.Source == OrderSource.POS);
            }
            catch (Exception ex)
            {
                logger?.LogWarning(ex, "Failed to auto-send WhatsApp payment notification for order {OrderId}", orderId);
            }
        });
    }

    public static async Task TryTransitionChatStatusTagAsync(AppDbContext db, string? phone, string fromTag, string toTag)
    {
        if (string.IsNullOrWhiteSpace(phone)) return;
        var (localPhone, intlPhone, rawDigits) = NormalizeEgyptianPhoneVariants(phone);
        if (string.IsNullOrEmpty(localPhone)) return;

        try
        {
            var conn = db.Database.GetDbConnection();
            if (conn.State != ConnectionState.Open)
                await conn.OpenAsync();

            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                UPDATE WhatsAppChatNotes
                SET StatusTag = @toTag, UpdatedAt = UTC_TIMESTAMP()
                WHERE PhoneKey IN (@p1, @p2, @p3)
                  AND LOWER(TRIM(COALESCE(StatusTag, ''))) = @fromTag;";

            var pt = cmd.CreateParameter(); pt.ParameterName = "@toTag"; pt.Value = toTag; cmd.Parameters.Add(pt);
            var pf = cmd.CreateParameter(); pf.ParameterName = "@fromTag"; pf.Value = fromTag.Trim().ToLowerInvariant(); cmd.Parameters.Add(pf);
            var pp1 = cmd.CreateParameter(); pp1.ParameterName = "@p1"; pp1.Value = localPhone; cmd.Parameters.Add(pp1);
            var pp2 = cmd.CreateParameter(); pp2.ParameterName = "@p2"; pp2.Value = string.IsNullOrEmpty(intlPhone) ? localPhone : intlPhone; cmd.Parameters.Add(pp2);
            var pp3 = cmd.CreateParameter(); pp3.ParameterName = "@p3"; pp3.Value = string.IsNullOrEmpty(rawDigits) ? localPhone : rawDigits; cmd.Parameters.Add(pp3);
            await cmd.ExecuteNonQueryAsync();
        }
        catch { }
    }

    public static async Task<(bool Success, int StatusCode, string? CloudinaryUrl)> PersistGatewayMediaToCloudinaryAsync(
        IHttpClientFactory httpFactory,
        IImageService imageService,
        string? candidateUrl,
        string? mediaType,
        string? fileName,
        ILogger? logger = null)
    {
        if (string.IsNullOrWhiteSpace(candidateUrl) ||
            candidateUrl.StartsWith("data:", StringComparison.OrdinalIgnoreCase) ||
            candidateUrl.Contains("res.cloudinary.com", StringComparison.OrdinalIgnoreCase))
        {
            return (false, 0, null);
        }

        if (!Uri.TryCreate(candidateUrl, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) ||
            !uri.AbsolutePath.Contains("/media/", StringComparison.OrdinalIgnoreCase))
        {
            return (false, 0, null);
        }

        try
        {
            var client = httpFactory.CreateClient();
            client.Timeout = TimeSpan.FromSeconds(6);
            using var resp = await client.GetAsync(uri);
            if (!resp.IsSuccessStatusCode)
            {
                logger?.LogWarning("Failed to download gateway media {Url}: {Status}", candidateUrl, resp.StatusCode);
                return (false, (int)resp.StatusCode, null);
            }

            var bytes = await resp.Content.ReadAsByteArrayAsync();
            if (bytes.Length == 0 || bytes.Length > 10 * 1024 * 1024)
                return (false, 422, null);

            var urlFileName = Path.GetFileName(uri.AbsolutePath);
            var resolvedFileName = !string.IsNullOrWhiteSpace(fileName) && Path.HasExtension(fileName)
                ? Path.GetFileName(fileName.Trim())
                : (!string.IsNullOrWhiteSpace(urlFileName) && Path.HasExtension(urlFileName)
                    ? urlFileName
                    : (mediaType == "audio" ? "voice.ogg" : mediaType == "image" ? "image.jpg" : "attachment.bin"));

            var ext = Path.GetExtension(resolvedFileName)?.ToLowerInvariant() ?? string.Empty;
            var mime = resp.Content.Headers.ContentType?.MediaType;
            if (string.IsNullOrWhiteSpace(mime) || mime.Equals("application/octet-stream", StringComparison.OrdinalIgnoreCase))
            {
                mime = ext switch
                {
                    ".jpg" or ".jpeg" => "image/jpeg",
                    ".png" => "image/png",
                    ".webp" => "image/webp",
                    ".gif" => "image/gif",
                    ".ogg" or ".opus" => "audio/ogg",
                    ".webm" => "audio/webm",
                    ".mp3" => "audio/mpeg",
                    ".m4a" => "audio/mp4",
                    ".wav" => "audio/wav",
                    ".aac" => "audio/aac",
                    ".mp4" => "video/mp4",
                    _ => "application/octet-stream"
                };
            }

            var upload = await imageService.UploadMediaBytesAsync(bytes, resolvedFileName, mime, "whatsapp-crm");
            if (upload.Success && !string.IsNullOrWhiteSpace(upload.Url))
                return (true, 200, upload.Url);

            logger?.LogWarning("Cloudinary persistence failed for media {File}: {Err}", resolvedFileName, upload.Error);
            return (false, 502, null);
        }
        catch (Exception ex)
        {
            logger?.LogWarning(ex, "Error persisting gateway media {Url} to Cloudinary", candidateUrl);
            return (false, 500, null);
        }
    }
}
