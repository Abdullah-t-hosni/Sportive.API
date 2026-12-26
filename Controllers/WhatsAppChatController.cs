using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Net.Http;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Sportive.API.Attributes;
using Sportive.API.Data;
using Sportive.API.Hubs;
using Sportive.API.Interfaces;
using Sportive.API.Models;
using Sportive.API.Models.System;
using Sportive.API.Services;

namespace Sportive.API.Controllers;

[ApiController]
[Route("api/whatsapp/chats")]
[Authorize]
public class WhatsAppChatController : ControllerBase
{
    private const string ChatReadModules =
        ModuleKeys.OnlineWhatsapp + "," +
        ModuleKeys.OnlineOrders + "," +
        ModuleKeys.Orders + "," +
        ModuleKeys.Customers + "," +
        ModuleKeys.Pos + "," +
        ModuleKeys.OnlineStore + "," +
        ModuleKeys.Settings;

    private const string GatewayAdminModules =
        ModuleKeys.OnlineWhatsapp + "," +
        ModuleKeys.Settings + "," +
        ModuleKeys.OnlineStore + "," +
        ModuleKeys.Pos;

    private const string GatewaySendModules =
        ChatReadModules + "," +
        ModuleKeys.Installments + "," +
        ModuleKeys.AccountingMain + "," +
        ModuleKeys.HrPayroll + "," +
        ModuleKeys.HrVouchers + "," +
        ModuleKeys.Hr;

    private static readonly ConcurrentDictionary<string, bool> SchemaInitializedDbs = new();
    private static readonly Regex OrderRefRegex = new(@"(SPT|POS|ORD)-\d{4}-\d{4}", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly HashSet<string> AllowedMediaExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".webp", ".gif", ".heic", ".heif", ".jfif", ".avif", ".svg",
        ".pdf", ".docx", ".xlsx", ".txt",
        ".ogg", ".opus", ".mp3", ".wav", ".m4a", ".webm", ".aac", ".mp4"
    };

    private readonly AppDbContext _db;
    private readonly IMemoryCache _cache;
    private readonly IConfiguration _config;
    private readonly IHttpClientFactory _httpFactory;
    private readonly IHubContext<NotificationHub> _hubContext;
    private readonly ITenantContext _tenantContext;
    private readonly IImageService _imageService;
    private readonly ILogger<WhatsAppChatController> _logger;

    public WhatsAppChatController(
        AppDbContext db,
        IMemoryCache cache,
        IConfiguration config,
        IHttpClientFactory httpFactory,
        IHubContext<NotificationHub> hubContext,
        ITenantContext tenantContext,
        IImageService imageService,
        ILogger<WhatsAppChatController> logger)
    {
        _db = db;
        _cache = cache;
        _config = config;
        _httpFactory = httpFactory;
        _hubContext = hubContext;
        _tenantContext = tenantContext;
        _imageService = imageService;
        _logger = logger;
    }

    private string GetPrefix() => _tenantContext.CurrentTenant?.Slug?.ToLowerInvariant() ?? "global";

    private async Task EnsureSchemaAndIndexesAsync()
    {
        await WhatsAppSecretHelper.EnsureWhatsAppMessageQuoteColumnsAsync(_db);

        var dbName = (_db.Database.GetDbConnection().Database ?? "default") + "_v3";
        if (SchemaInitializedDbs.ContainsKey(dbName))
            return;

        try
        {
            var conn = _db.Database.GetDbConnection();
            if (conn.State != ConnectionState.Open)
                await conn.OpenAsync();

            using (var checkCmd = conn.CreateCommand())
            {
                checkCmd.CommandText = @"
                    SELECT COUNT(*)
                    FROM information_schema.STATISTICS
                    WHERE TABLE_SCHEMA = DATABASE()
                      AND TABLE_NAME = 'WhatsAppMessages'
                      AND INDEX_NAME = 'IX_WhatsAppMessages_Phone_Timestamp'";
                var exists = Convert.ToInt32(await checkCmd.ExecuteScalarAsync() ?? 0) > 0;
                if (!exists)
                {
                    using var idxCmd = conn.CreateCommand();
                    idxCmd.CommandText = "CREATE INDEX `IX_WhatsAppMessages_Phone_Timestamp` ON `WhatsAppMessages` (`Phone`, `Timestamp`);";
                    await idxCmd.ExecuteNonQueryAsync();
                }
            }

            using (var notesCmd = conn.CreateCommand())
            {
                notesCmd.CommandText = @"
                    CREATE TABLE IF NOT EXISTS WhatsAppChatNotes (
                        PhoneKey VARCHAR(50) NOT NULL PRIMARY KEY,
                        Notes LONGTEXT NULL,
                        StatusTag VARCHAR(40) NULL,
                        AssignedToUserId VARCHAR(64) NULL,
                        AssignedToName VARCHAR(150) NULL,
                        FollowUpAt DATETIME NULL,
                        FollowUpNote VARCHAR(250) NULL,
                        UpdatedBy VARCHAR(150) NULL,
                        UpdatedAt DATETIME NOT NULL DEFAULT CURRENT_TIMESTAMP
                    );";
                await notesCmd.ExecuteNonQueryAsync();
            }

            foreach (var (colName, colDef) in new[]
            {
                ("StatusTag", "VARCHAR(40) NULL"),
                ("AssignedToUserId", "VARCHAR(64) NULL"),
                ("AssignedToName", "VARCHAR(150) NULL"),
                ("FollowUpAt", "DATETIME NULL"),
                ("FollowUpNote", "VARCHAR(250) NULL")
            })
            {
                using var colCheck = conn.CreateCommand();
                colCheck.CommandText = $@"
                    SELECT COUNT(*)
                    FROM information_schema.COLUMNS
                    WHERE TABLE_SCHEMA = DATABASE()
                      AND TABLE_NAME = 'WhatsAppChatNotes'
                      AND COLUMN_NAME = '{colName}'";
                if (Convert.ToInt32(await colCheck.ExecuteScalarAsync() ?? 0) == 0)
                {
                    using var alterCmd = conn.CreateCommand();
                    alterCmd.CommandText = $"ALTER TABLE `WhatsAppChatNotes` ADD COLUMN `{colName}` {colDef};";
                    await alterCmd.ExecuteNonQueryAsync();
                }
            }

            using (var tplCmd = conn.CreateCommand())
            {
                tplCmd.CommandText = @"
                    CREATE TABLE IF NOT EXISTS WhatsAppQuickTemplates (
                        Id INT NOT NULL AUTO_INCREMENT PRIMARY KEY,
                        Title VARCHAR(120) NOT NULL,
                        Text LONGTEXT NOT NULL,
                        SortOrder INT NOT NULL DEFAULT 0,
                        CreatedAt DATETIME NOT NULL DEFAULT CURRENT_TIMESTAMP
                    );";
                await tplCmd.ExecuteNonQueryAsync();
            }

            using (var countCmd = conn.CreateCommand())
            {
                countCmd.CommandText = "SELECT COUNT(*) FROM WhatsAppQuickTemplates";
                if (Convert.ToInt32(await countCmd.ExecuteScalarAsync() ?? 0) == 0)
                {
                    var defaults = new[]
                    {
                        ("تأكيد الطلب 🚚", "أهلاً بك 👋 تم استلام وتأكيد طلبك بنجاح! وسيقوم مندوب الشحن بالتواصل معك قريباً 🚚✨", 1),
                        ("قيد التجهيز 📦", "أهلاً بك 👋 طلبك الآن قيد التجهيز والتغليف في المستودع تمهيداً لتسليمه لشركة الشحن 📦", 2),
                        ("تأكيد العنوان 📍", "أهلاً بك 👋 برجاء تأكيد العنوان بالتفصيل (المحافظة - المنطقة - اسم الشارع ورقم العقار) لسرعة التوصيل 📍", 3),
                        ("انستاباي / كاش 💳", "يسعدنا خدمتك! يمكنك إتمام الدفع بسهولة عبر InstaPay أو المحافظ الإلكترونية. هل تحب أرسل لك بيانات التحويل؟", 4),
                        ("المقاسات والاستبدال 👕", "المقاس غير مظبوط؟ ولا يهمك! متاح لدينا استبدال ومعاينة مجانية عند الاستلام، تحب نجهزلك مقاس إيه؟", 5)
                    };
                    foreach (var (title, text, sortOrder) in defaults)
                    {
                        using var ins = conn.CreateCommand();
                        ins.CommandText = "INSERT INTO WhatsAppQuickTemplates (Title, Text, SortOrder, CreatedAt) VALUES (@t, @tx, @s, UTC_TIMESTAMP())";
                        var pt = ins.CreateParameter(); pt.ParameterName = "@t"; pt.Value = title; ins.Parameters.Add(pt);
                        var ptx = ins.CreateParameter(); ptx.ParameterName = "@tx"; ptx.Value = text; ins.Parameters.Add(ptx);
                        var ps = ins.CreateParameter(); ps.ParameterName = "@s"; ps.Value = sortOrder; ins.Parameters.Add(ps);
                        await ins.ExecuteNonQueryAsync();
                    }
                }
            }

            SchemaInitializedDbs.TryAdd(dbName, true);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not auto-verify WhatsAppMessages indexes/notes schema.");
        }
    }

    private static (List<string> phoneHashes, List<string> emailHashes, string localPhone, string intlPhone) GenerateSearchHashes(string? phone)
    {
        var phoneHashes = new List<string>();
        var emailHashes = new List<string>();
        if (string.IsNullOrWhiteSpace(phone))
            return (phoneHashes, emailHashes, "", "");

        var digits = WhatsAppSecretHelper.NormalizeDigits(phone);
        if (string.IsNullOrEmpty(digits))
            return (phoneHashes, emailHashes, phone.Trim(), phone.Trim());

        var (local, intl, _) = WhatsAppSecretHelper.NormalizeEgyptianPhoneVariants(digits);
        var bare = local.StartsWith("0") ? local[1..] : local;

        foreach (var v in new[] { local, intl, bare, digits, phone.Trim() }.Where(x => !string.IsNullOrEmpty(x)).Distinct())
        {
            var pHash = Customer.EncryptionHelper?.ComputeSearchHash(v);
            if (!string.IsNullOrEmpty(pHash) && !phoneHashes.Contains(pHash))
                phoneHashes.Add(pHash);

            var eHash = Customer.EncryptionHelper?.ComputeSearchHash($"{v}@sportive.com");
            if (!string.IsNullOrEmpty(eHash) && !emailHashes.Contains(eHash))
                emailHashes.Add(eHash);
        }

        return (phoneHashes, emailHashes, local, intl);
    }

    private async Task<(Dictionary<string, string> lidToPhone, Dictionary<string, string> phoneToLid)> GetLidMapsAsync()
    {
        var dbName = _db.Database.GetDbConnection().Database ?? "default";
        var cacheKey = $"wa_lid_maps_{dbName}";
        if (_cache.TryGetValue(cacheKey, out (Dictionary<string, string> lidToPhone, Dictionary<string, string> phoneToLid) cachedMaps))
        {
            return cachedMaps;
        }

        var lidToPhone = new Dictionary<string, string>();
        var phoneToLid = new Dictionary<string, string>();
        try
        {
            var conn = _db.Database.GetDbConnection();
            if (conn.State != ConnectionState.Open)
                await conn.OpenAsync();

            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT LidMap FROM WhatsAppSessions WHERE LidMap IS NOT NULL LIMIT 1";
            var raw = await cmd.ExecuteScalarAsync() as string;
            if (!string.IsNullOrEmpty(raw))
            {
                using var doc = JsonDocument.Parse(raw);
                if (doc.RootElement.TryGetProperty("lidToPhone", out var l2pEl))
                {
                    foreach (var prop in l2pEl.EnumerateObject())
                    {
                        var val = prop.Value.GetString();
                        if (!string.IsNullOrEmpty(val))
                            lidToPhone[prop.Name] = val;
                    }
                }
                if (doc.RootElement.TryGetProperty("phoneToLid", out var p2lEl))
                {
                    foreach (var prop in p2lEl.EnumerateObject())
                    {
                        var val = prop.Value.GetString();
                        if (!string.IsNullOrEmpty(val))
                            phoneToLid[prop.Name] = val;
                    }
                }
            }
        }
        catch { }

        var maps = (lidToPhone, phoneToLid);
        _cache.Set(cacheKey, maps, TimeSpan.FromMinutes(3));
        return maps;
    }

    private static string ResolveCanonicalPhoneKey(string? rawPhone, Dictionary<string, string> lidToPhone)
    {
        var digits = WhatsAppSecretHelper.NormalizeDigits(rawPhone);
        if (string.IsNullOrEmpty(digits))
            return string.Empty;

        if (lidToPhone.TryGetValue(digits, out var mappedPhone))
            digits = WhatsAppSecretHelper.NormalizeDigits(mappedPhone);

        var (local, _, _) = WhatsAppSecretHelper.NormalizeEgyptianPhoneVariants(digits);
        return local;
    }

    private static HashSet<string> BuildCandidatePhones(
        string phone,
        Dictionary<string, string> lidToPhone,
        Dictionary<string, string> phoneToLid)
    {
        var (_, _, localPhone, intlPhone) = GenerateSearchHashes(phone);
        var raw = phone.Replace("+", "").Replace(" ", "").Replace("-", "").Trim();
        var bare = localPhone.StartsWith("0") ? localPhone[1..] : localPhone;

        var candidatePhones = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in new[] { localPhone, intlPhone, bare, raw, "+" + intlPhone })
        {
            if (!string.IsNullOrWhiteSpace(item))
                candidatePhones.Add(item);
        }

        if (lidToPhone.TryGetValue(raw, out var mp))
        {
            var (mappedLocal, mappedIntl, _) = WhatsAppSecretHelper.NormalizeEgyptianPhoneVariants(mp);
            if (!string.IsNullOrEmpty(mp)) candidatePhones.Add(mp);
            if (!string.IsNullOrEmpty(mappedLocal)) candidatePhones.Add(mappedLocal);
            if (!string.IsNullOrEmpty(mappedIntl)) candidatePhones.Add(mappedIntl);
        }
        if (phoneToLid.TryGetValue(intlPhone, out var ml)) candidatePhones.Add(ml);
        if (phoneToLid.TryGetValue(localPhone, out var mlLocal)) candidatePhones.Add(mlLocal);
        if (phoneToLid.TryGetValue(raw, out var mlRaw)) candidatePhones.Add(mlRaw);

        return candidatePhones;
    }

    private static bool IsCustomerDisplayNameCandidate(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        var trimmed = name.Trim();
        return trimmed.Length > 1
            && trimmed != "."
            && !trimmed.Contains("Store", StringComparison.OrdinalIgnoreCase)
            && !trimmed.Contains("المتجر", StringComparison.OrdinalIgnoreCase)
            && !trimmed.Contains("الكاشير", StringComparison.OrdinalIgnoreCase)
            && !trimmed.Contains("Sportive", StringComparison.OrdinalIgnoreCase);
    }

    private sealed class ChatMetaRow
    {
        public string PhoneKey { get; set; } = string.Empty;
        public string? Notes { get; set; }
        public string? StatusTag { get; set; }
        public string? AssignedToUserId { get; set; }
        public string? AssignedToName { get; set; }
        public DateTime? FollowUpAt { get; set; }
        public string? FollowUpNote { get; set; }
    }

    private async Task<Dictionary<string, ChatMetaRow>> LoadAllChatMetaAsync()
    {
        var map = new Dictionary<string, ChatMetaRow>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var conn = _db.Database.GetDbConnection();
            if (conn.State != ConnectionState.Open)
                await conn.OpenAsync();

            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT PhoneKey, Notes, StatusTag, AssignedToUserId, AssignedToName, FollowUpAt, FollowUpNote FROM WhatsAppChatNotes";
            using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                var key = reader.IsDBNull(0) ? string.Empty : reader.GetString(0);
                if (string.IsNullOrEmpty(key)) continue;
                map[key] = new ChatMetaRow
                {
                    PhoneKey = key,
                    Notes = reader.IsDBNull(1) ? null : reader.GetString(1),
                    StatusTag = reader.IsDBNull(2) ? null : reader.GetString(2),
                    AssignedToUserId = reader.IsDBNull(3) ? null : reader.GetString(3),
                    AssignedToName = reader.IsDBNull(4) ? null : reader.GetString(4),
                    FollowUpAt = reader.IsDBNull(5) ? null : DateTime.SpecifyKind(reader.GetDateTime(5), DateTimeKind.Utc),
                    FollowUpNote = reader.IsDBNull(6) ? null : reader.GetString(6)
                };
            }
        }
        catch { }
        return map;
    }

    private async Task<(Customer? cust, ChatMetaRow? meta, string localPhone)> ResolveCustomerAndNoteAsync(string phone)
    {
        var (phoneHashes, emailHashes, localPhone, _) = GenerateSearchHashes(phone);

        var cust = await _db.Customers
            .AsNoTracking()
            .AsSplitQuery()
            .Include(c => c.Addresses)
            .Include(c => c.Orders)
                .ThenInclude(o => o.Items)
            .Include(c => c.Orders)
                .ThenInclude(o => o.ShippingCompany)
            .FirstOrDefaultAsync(c =>
                (c.PhoneHash != null && phoneHashes.Contains(c.PhoneHash)) ||
                (c.EmailHash != null && emailHashes.Contains(c.EmailHash)));

        if (cust == null)
        {
            var raw = WhatsAppSecretHelper.NormalizeDigits(phone);
            var recentMsg = await _db.WhatsAppMessages
                .AsNoTracking()
                .Where(m => m.Phone == localPhone || m.Phone == raw)
                .OrderByDescending(m => m.Timestamp)
                .FirstOrDefaultAsync(m => m.Text != null && (m.Text.Contains("SPT-") || m.Text.Contains("POS-") || m.Text.Contains("ORD-")));

            if (recentMsg?.Text != null)
            {
                var match = OrderRefRegex.Match(recentMsg.Text);
                if (match.Success)
                {
                    var orderNum = match.Value;
                    var order = await _db.Orders
                        .AsNoTracking()
                        .AsSplitQuery()
                        .Include(o => o.Customer).ThenInclude(c => c.Addresses)
                        .Include(o => o.Customer).ThenInclude(c => c.Orders).ThenInclude(co => co.Items)
                        .Include(o => o.Customer).ThenInclude(c => c.Orders).ThenInclude(co => co.ShippingCompany)
                        .FirstOrDefaultAsync(o => o.OrderNumber == orderNum);

                    if (order?.Customer != null)
                        cust = order.Customer;
                }
            }
        }

        ChatMetaRow? meta = null;
        if (!string.IsNullOrEmpty(localPhone))
        {
            try
            {
                var conn = _db.Database.GetDbConnection();
                if (conn.State != ConnectionState.Open)
                    await conn.OpenAsync();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT PhoneKey, Notes, StatusTag, AssignedToUserId, AssignedToName, FollowUpAt, FollowUpNote FROM WhatsAppChatNotes WHERE PhoneKey = @p LIMIT 1";
                var param = cmd.CreateParameter();
                param.ParameterName = "@p";
                param.Value = localPhone;
                cmd.Parameters.Add(param);
                using var reader = await cmd.ExecuteReaderAsync();
                if (await reader.ReadAsync())
                {
                    meta = new ChatMetaRow
                    {
                        PhoneKey = localPhone,
                        Notes = reader.IsDBNull(1) ? null : reader.GetString(1),
                        StatusTag = reader.IsDBNull(2) ? null : reader.GetString(2),
                        AssignedToUserId = reader.IsDBNull(3) ? null : reader.GetString(3),
                        AssignedToName = reader.IsDBNull(4) ? null : reader.GetString(4),
                        FollowUpAt = reader.IsDBNull(5) ? null : DateTime.SpecifyKind(reader.GetDateTime(5), DateTimeKind.Utc),
                        FollowUpNote = reader.IsDBNull(6) ? null : reader.GetString(6)
                    };
                }
            }
            catch { }
        }

        return (cust, meta, localPhone);
    }

    private sealed class MergedConversationBucket
    {
        public string Phone { get; set; } = string.Empty;
        public HashSet<string> RawPhones { get; } = new(StringComparer.OrdinalIgnoreCase);
        public long LastTimestamp { get; set; }
        public long? LastIncomingTimestamp { get; set; }
        public long? LastHumanReplyTimestamp { get; set; }
        public int UnreadCount { get; set; }
        public int TotalMessages { get; set; }
        public bool NeedsReply =>
            LastIncomingTimestamp.HasValue &&
            (!LastHumanReplyTimestamp.HasValue || LastIncomingTimestamp.Value > LastHumanReplyTimestamp.Value);
    }

    [HttpGet]
    [RequirePermission(ChatReadModules)]
    public async Task<IActionResult> GetAllConversations(
        [FromQuery] string? search = null,
        [FromQuery] string? filter = null,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 500)
    {
        await EnsureSchemaAndIndexesAsync();

        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 20, 1000);
        var currentUserId = User.FindFirstValue(ClaimTypes.NameIdentifier) ?? string.Empty;

        // 1. Aggregate conversation metadata across ALL messages in SQL (no 2000-row cutoff!)
        var rawAggs = await _db.WhatsAppMessages
            .AsNoTracking()
            .GroupBy(m => m.Phone)
            .Select(g => new
            {
                Phone = g.Key,
                LastTimestamp = g.Max(m => m.Timestamp),
                LastIncomingTimestamp = g.Where(m => !m.FromMe).Max(m => (long?)m.Timestamp),
                LastHumanReplyTimestamp = g.Where(m => m.FromMe && (m.Text == null || (!m.Text.Contains("شكرًا لاختيارك") && !m.Text.Contains("شكرا لاختيارك")))).Max(m => (long?)m.Timestamp),
                UnreadCount = g.Sum(m => !m.FromMe && !m.IsRead ? 1 : 0),
                TotalMessages = g.Count()
            })
            .ToListAsync();

        var (lidToPhone, _) = await GetLidMapsAsync();

        var mergedMap = new Dictionary<string, MergedConversationBucket>(StringComparer.OrdinalIgnoreCase);
        foreach (var agg in rawAggs)
        {
            var canonical = ResolveCanonicalPhoneKey(agg.Phone, lidToPhone);
            if (string.IsNullOrEmpty(canonical))
                continue;

            if (!mergedMap.TryGetValue(canonical, out var bucket))
            {
                bucket = new MergedConversationBucket { Phone = canonical };
                mergedMap[canonical] = bucket;
            }

            bucket.RawPhones.Add(agg.Phone);
            if (agg.LastTimestamp > bucket.LastTimestamp)
                bucket.LastTimestamp = agg.LastTimestamp;
            if (agg.LastIncomingTimestamp.HasValue && (!bucket.LastIncomingTimestamp.HasValue || agg.LastIncomingTimestamp > bucket.LastIncomingTimestamp))
                bucket.LastIncomingTimestamp = agg.LastIncomingTimestamp;
            if (agg.LastHumanReplyTimestamp.HasValue && (!bucket.LastHumanReplyTimestamp.HasValue || agg.LastHumanReplyTimestamp > bucket.LastHumanReplyTimestamp))
                bucket.LastHumanReplyTimestamp = agg.LastHumanReplyTimestamp;
            bucket.UnreadCount += agg.UnreadCount;
            bucket.TotalMessages += agg.TotalMessages;
        }

        var allBuckets = mergedMap.Values
            .OrderByDescending(b => b.LastTimestamp)
            .ToList();

        var metaByPhone = await LoadAllChatMetaAsync();

        // 2. Collect customer hashes in batches so summary & filters cover all conversations accurately
        var hashesByPhone = new Dictionary<string, (List<string> pHashes, List<string> eHashes)>(allBuckets.Count);
        var allPhoneHashes = new HashSet<string>();
        var allEmailHashes = new HashSet<string>();

        foreach (var b in allBuckets)
        {
            var (pHashes, eHashes, _, _) = GenerateSearchHashes(b.Phone);
            hashesByPhone[b.Phone] = (pHashes, eHashes);
            foreach (var h in pHashes) allPhoneHashes.Add(h);
            foreach (var eh in eHashes) allEmailHashes.Add(eh);
        }

        var custByPhoneHash = new Dictionary<string, CustomerSummaryRow>();
        var custByEmailHash = new Dictionary<string, CustomerSummaryRow>();

        foreach (var hashChunk in allPhoneHashes.Chunk(500))
        {
            var list = hashChunk.ToList();
            var rows = await _db.Customers
                .AsNoTracking()
                .Where(c => c.PhoneHash != null && list.Contains(c.PhoneHash))
                .Select(c => new CustomerSummaryRow
                {
                    Id = c.Id,
                    FullName = c.FullName,
                    PhoneHash = c.PhoneHash,
                    EmailHash = c.EmailHash,
                    OrdersCount = c.Orders.Count(o => o.Status != OrderStatus.Cancelled && o.Status != OrderStatus.Returned),
                    OnlineOrdersCount = c.Orders.Count(o => o.Status != OrderStatus.Cancelled && o.Status != OrderStatus.Returned && o.Source != OrderSource.POS),
                    PosOrdersCount = c.Orders.Count(o => o.Status != OrderStatus.Cancelled && o.Status != OrderStatus.Returned && o.Source == OrderSource.POS),
                    TotalSpent = c.Orders
                        .Where(o => o.Status != OrderStatus.Cancelled && o.Status != OrderStatus.Returned)
                        .Sum(o => (decimal?)o.TotalAmount) ?? 0m,
                    City = c.Addresses.Select(a => a.City).FirstOrDefault()
                })
                .ToListAsync();

            foreach (var row in rows)
            {
                if (!string.IsNullOrEmpty(row.PhoneHash) && !custByPhoneHash.ContainsKey(row.PhoneHash))
                    custByPhoneHash[row.PhoneHash] = row;
                if (!string.IsNullOrEmpty(row.EmailHash) && !custByEmailHash.ContainsKey(row.EmailHash))
                    custByEmailHash[row.EmailHash] = row;
            }
        }

        var missingEmailHashes = allEmailHashes.Where(eh => !custByEmailHash.ContainsKey(eh)).ToList();
        foreach (var eChunk in missingEmailHashes.Chunk(500))
        {
            var list = eChunk.ToList();
            var rows = await _db.Customers
                .AsNoTracking()
                .Where(c => c.EmailHash != null && list.Contains(c.EmailHash))
                .Select(c => new CustomerSummaryRow
                {
                    Id = c.Id,
                    FullName = c.FullName,
                    PhoneHash = c.PhoneHash,
                    EmailHash = c.EmailHash,
                    OrdersCount = c.Orders.Count(o => o.Status != OrderStatus.Cancelled && o.Status != OrderStatus.Returned),
                    OnlineOrdersCount = c.Orders.Count(o => o.Status != OrderStatus.Cancelled && o.Status != OrderStatus.Returned && o.Source != OrderSource.POS),
                    PosOrdersCount = c.Orders.Count(o => o.Status != OrderStatus.Cancelled && o.Status != OrderStatus.Returned && o.Source == OrderSource.POS),
                    TotalSpent = c.Orders
                        .Where(o => o.Status != OrderStatus.Cancelled && o.Status != OrderStatus.Returned)
                        .Sum(o => (decimal?)o.TotalAmount) ?? 0m,
                    City = c.Addresses.Select(a => a.City).FirstOrDefault()
                })
                .ToListAsync();

            foreach (var row in rows)
            {
                if (!string.IsNullOrEmpty(row.EmailHash) && !custByEmailHash.ContainsKey(row.EmailHash))
                    custByEmailHash[row.EmailHash] = row;
            }
        }

        CustomerSummaryRow? ResolveCustomer(string phoneKey)
        {
            if (!hashesByPhone.TryGetValue(phoneKey, out var hashes))
                return null;

            foreach (var ph in hashes.pHashes)
                if (custByPhoneHash.TryGetValue(ph, out var c)) return c;
            foreach (var eh in hashes.eHashes)
                if (custByEmailHash.TryGetValue(eh, out var c)) return c;
            return null;
        }

        // Global accurate counts (distinguish unread, needsReply, withOrders, and assigned to me)
        int totalConversations = allBuckets.Count;
        int unreadChatsCount = allBuckets.Count(b => b.UnreadCount > 0);
        int unreadMessagesCount = allBuckets.Sum(b => b.UnreadCount);
        int needsReplyCount = allBuckets.Count(b => b.NeedsReply);
        int withOrdersCount = allBuckets.Count(b => (ResolveCustomer(b.Phone)?.OrdersCount ?? 0) > 0);
        var nowUtc = DateTime.UtcNow;
        int followUpCount = allBuckets.Count(b => metaByPhone.TryGetValue(b.Phone, out var m) && m.FollowUpAt.HasValue);
        int dueFollowUpCount = allBuckets.Count(b => metaByPhone.TryGetValue(b.Phone, out var m) && m.FollowUpAt.HasValue && m.FollowUpAt.Value <= nowUtc);
        int assignedToMeCount = string.IsNullOrEmpty(currentUserId)
            ? 0
            : allBuckets.Count(b => metaByPhone.TryGetValue(b.Phone, out var m) && m.AssignedToUserId == currentUserId);

        var statusTagCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var b in allBuckets)
        {
            if (metaByPhone.TryGetValue(b.Phone, out var m) && !string.IsNullOrWhiteSpace(m.StatusTag))
            {
                var key = m.StatusTag.Trim().ToLowerInvariant();
                statusTagCounts[key] = statusTagCounts.GetValueOrDefault(key) + 1;
            }
        }

        // 3. Apply optional server search & filter BEFORE fetching message previews
        IEnumerable<MergedConversationBucket> filteredBuckets = allBuckets;

        if (!string.IsNullOrWhiteSpace(search))
        {
            var s = search.Trim();
            var matchingMessagePhones = await _db.WhatsAppMessages
                .AsNoTracking()
                .Where(m => m.Phone.Contains(s)
                    || (m.CustomerName != null && m.CustomerName.Contains(s))
                    || (m.Text != null && m.Text.Contains(s)))
                .Select(m => m.Phone)
                .Distinct()
                .Take(500)
                .ToListAsync();

            var matchingCanonicalSet = new HashSet<string>(
                matchingMessagePhones.Select(p => ResolveCanonicalPhoneKey(p, lidToPhone)).Where(p => !string.IsNullOrEmpty(p)),
                StringComparer.OrdinalIgnoreCase);

            filteredBuckets = filteredBuckets.Where(b =>
            {
                if (b.Phone.Contains(s, StringComparison.OrdinalIgnoreCase) || matchingCanonicalSet.Contains(b.Phone))
                    return true;
                var cust = ResolveCustomer(b.Phone);
                return cust != null && (
                    (!string.IsNullOrWhiteSpace(cust.FullName) && cust.FullName.Contains(s, StringComparison.OrdinalIgnoreCase)) ||
                    (!string.IsNullOrWhiteSpace(cust.City) && cust.City.Contains(s, StringComparison.OrdinalIgnoreCase))
                );
            });
        }

        if (string.Equals(filter, "unread", StringComparison.OrdinalIgnoreCase))
            filteredBuckets = filteredBuckets.Where(b => b.UnreadCount > 0);
        else if (string.Equals(filter, "needs_reply", StringComparison.OrdinalIgnoreCase))
            filteredBuckets = filteredBuckets.Where(b => b.NeedsReply);
        else if (string.Equals(filter, "has_orders", StringComparison.OrdinalIgnoreCase))
            filteredBuckets = filteredBuckets.Where(b => (ResolveCustomer(b.Phone)?.OrdersCount ?? 0) > 0);
        else if (string.Equals(filter, "mine", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(currentUserId))
            filteredBuckets = filteredBuckets.Where(b => metaByPhone.TryGetValue(b.Phone, out var m) && m.AssignedToUserId == currentUserId);
        else if (string.Equals(filter, "followup", StringComparison.OrdinalIgnoreCase))
            filteredBuckets = filteredBuckets
                .Where(b => metaByPhone.TryGetValue(b.Phone, out var m) && m.FollowUpAt.HasValue)
                .OrderBy(b => metaByPhone[b.Phone].FollowUpAt!.Value);
        else if (!string.IsNullOrWhiteSpace(filter) &&
            (filter.StartsWith("status:", StringComparison.OrdinalIgnoreCase) || filter.StartsWith("status_", StringComparison.OrdinalIgnoreCase)))
        {
            var sepIdx = filter.Contains(':') ? filter.IndexOf(':') : filter.IndexOf('_');
            var targetTag = filter[(sepIdx + 1)..].Trim();
            if (string.Equals(targetTag, "untagged", StringComparison.OrdinalIgnoreCase) || string.Equals(targetTag, "none", StringComparison.OrdinalIgnoreCase))
            {
                filteredBuckets = filteredBuckets.Where(b => !metaByPhone.TryGetValue(b.Phone, out var m) || string.IsNullOrWhiteSpace(m.StatusTag));
            }
            else if (!string.IsNullOrWhiteSpace(targetTag))
            {
                filteredBuckets = filteredBuckets.Where(b => metaByPhone.TryGetValue(b.Phone, out var m)
                    && string.Equals(m.StatusTag?.Trim(), targetTag, StringComparison.OrdinalIgnoreCase));
            }
        }

        var filteredList = filteredBuckets.ToList();
        var pagedBuckets = filteredList
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToList();

        // 4. Fetch latest message & latest incoming message ONLY for the current page of conversations
        var pageRawPhones = pagedBuckets.SelectMany(b => b.RawPhones).Distinct().ToList();
        var pageTimestamps = new HashSet<long>();
        foreach (var b in pagedBuckets)
        {
            if (b.LastTimestamp > 0) pageTimestamps.Add(b.LastTimestamp);
            if (b.LastIncomingTimestamp.HasValue && b.LastIncomingTimestamp.Value > 0)
                pageTimestamps.Add(b.LastIncomingTimestamp.Value);
        }

        var gatewayBaseUrl = await WhatsAppSecretHelper.ResolveGatewayUrlAsync(_db, _config, "store");
        var messagesByKey = new Dictionary<(string rawPhone, long ts), WhatsAppMessage>();

        if (pageRawPhones.Count > 0 && pageTimestamps.Count > 0)
        {
            var previewRows = await _db.WhatsAppMessages
                .AsNoTracking()
                .Where(m => pageRawPhones.Contains(m.Phone) && pageTimestamps.Contains(m.Timestamp))
                .OrderByDescending(m => m.CreatedAt)
                .ToListAsync();

            foreach (var row in previewRows)
            {
                var k = (row.Phone, row.Timestamp);
                if (!messagesByKey.ContainsKey(k))
                    messagesByKey[k] = row;
            }
        }

        var conversations = pagedBuckets.Select(b =>
        {
            WhatsAppMessage? latestMsg = null;
            foreach (var rp in b.RawPhones)
            {
                if (messagesByKey.TryGetValue((rp, b.LastTimestamp), out var cand))
                {
                    latestMsg = cand;
                    break;
                }
            }

            WhatsAppMessage? latestIncoming = null;
            if (b.LastIncomingTimestamp.HasValue)
            {
                foreach (var rp in b.RawPhones)
                {
                    if (messagesByKey.TryGetValue((rp, b.LastIncomingTimestamp.Value), out var candIn) && !candIn.FromMe)
                    {
                        latestIncoming = candIn;
                        break;
                    }
                }
            }

            var cust = ResolveCustomer(b.Phone);
            var incomingName = latestIncoming != null && IsCustomerDisplayNameCandidate(latestIncoming.CustomerName)
                ? latestIncoming.CustomerName
                : null;
            var latestName = latestMsg != null && !latestMsg.FromMe && IsCustomerDisplayNameCandidate(latestMsg.CustomerName)
                ? latestMsg.CustomerName
                : null;

            var displayName = !string.IsNullOrWhiteSpace(cust?.FullName)
                ? cust.FullName
                : (incomingName ?? latestName ?? b.Phone);

            metaByPhone.TryGetValue(b.Phone, out var metaRow);

            return new
            {
                phone = b.Phone,
                customerName = displayName,
                customerId = cust?.Id,
                ordersCount = cust?.OrdersCount ?? 0,
                onlineOrdersCount = cust?.OnlineOrdersCount ?? 0,
                posOrdersCount = cust?.PosOrdersCount ?? 0,
                totalSpent = cust?.TotalSpent ?? 0m,
                city = cust?.City,
                unreadCount = b.UnreadCount,
                needsReply = b.NeedsReply,
                statusTag = metaRow?.StatusTag,
                assignedToUserId = metaRow?.AssignedToUserId,
                assignedToName = metaRow?.AssignedToName,
                followUpAt = metaRow?.FollowUpAt,
                followUpNote = metaRow?.FollowUpNote,
                totalMessages = b.TotalMessages,
                lastActivity = b.LastTimestamp,
                lastMessage = latestMsg == null ? null : new
                {
                    id = latestMsg.Id.ToString(),
                    text = latestMsg.Text,
                    fromMe = latestMsg.FromMe,
                    timestamp = latestMsg.Timestamp,
                    mediaType = latestMsg.MediaType,
                    mediaUrl = string.IsNullOrWhiteSpace(latestMsg.MediaUrl)
                        ? null
                        : WhatsAppSecretHelper.ResolveAbsoluteMediaUrl(latestMsg.MediaUrl, gatewayBaseUrl)
                },
                lastIncomingMessage = latestIncoming == null ? null : new
                {
                    id = latestIncoming.Id.ToString(),
                    text = latestIncoming.Text,
                    fromMe = false,
                    timestamp = latestIncoming.Timestamp,
                    mediaType = latestIncoming.MediaType,
                    mediaUrl = string.IsNullOrWhiteSpace(latestIncoming.MediaUrl)
                        ? null
                        : WhatsAppSecretHelper.ResolveAbsoluteMediaUrl(latestIncoming.MediaUrl, gatewayBaseUrl)
                }
            };
        }).ToList();

        return Ok(new
        {
            conversations,
            summary = new
            {
                totalConversations,
                unreadChatsCount,
                unreadMessagesCount,
                needsReplyCount,
                withOrdersCount,
                assignedToMeCount,
                followUpCount,
                dueFollowUpCount,
                statusTagCounts,
                filteredCount = filteredList.Count,
                page,
                pageSize,
                hasMore = (page * pageSize) < filteredList.Count
            }
        });
    }

    private sealed class CustomerSummaryRow
    {
        public int Id { get; set; }
        public string FullName { get; set; } = string.Empty;
        public string? PhoneHash { get; set; }
        public string? EmailHash { get; set; }
        public int OrdersCount { get; set; }
        public int OnlineOrdersCount { get; set; }
        public int PosOrdersCount { get; set; }
        public decimal TotalSpent { get; set; }
        public string? City { get; set; }
    }

    [HttpGet("{phone}/customer-context")]
    [RequirePermission(ChatReadModules)]
    public async Task<IActionResult> GetCustomerContext(string phone)
    {
        if (string.IsNullOrWhiteSpace(phone))
            return BadRequest("Phone is required");

        await EnsureSchemaAndIndexesAsync();
        var (cust, meta, localPhone) = await ResolveCustomerAndNoteAsync(phone);

        if (cust == null)
        {
            return Ok(new
            {
                found = false,
                phone = localPhone,
                notes = meta?.Notes,
                statusTag = meta?.StatusTag,
                assignedToUserId = meta?.AssignedToUserId,
                assignedToName = meta?.AssignedToName,
                ordersCount = 0,
                onlineOrdersCount = 0,
                posOrdersCount = 0,
                totalSpent = 0m,
                addresses = Array.Empty<object>(),
                recentOrders = Array.Empty<object>(),
                abandonedCartItems = Array.Empty<object>(),
                returnRequests = Array.Empty<object>()
            });
        }

        var validOrders = cust.Orders
            .Where(o => o.Status != OrderStatus.Cancelled && o.Status != OrderStatus.Returned)
            .ToList();

        var orders = cust.Orders
            .OrderByDescending(o => o.CreatedAt)
            .Take(15)
            .Select(o => new
            {
                id = o.Id,
                orderNumber = o.OrderNumber,
                shareHash = !string.IsNullOrWhiteSpace(o.OrderNumber)
                    ? WhatsAppSecretHelper.GenerateOrderShareHash(o.OrderNumber)
                    : null,
                status = o.Status.ToString(),
                source = o.Source.ToString(),
                fulfillmentType = o.FulfillmentType.ToString(),
                paymentMethod = o.PaymentMethod.ToString(),
                paymentStatus = o.PaymentStatus.ToString(),
                totalAmount = o.TotalAmount,
                paidAmount = o.PaidAmount,
                trackingNumber = o.BostaTrackingNumber ?? o.ShippingTrackingNumber,
                shippingCompanyName = o.ShippingCompany != null ? o.ShippingCompany.NameAr : null,
                createdAt = o.CreatedAt,
                itemCount = o.Items.Sum(i => i.Quantity),
                items = o.Items.Select(i => new
                {
                    productId = i.ProductId,
                    productVariantId = i.ProductVariantId,
                    productName = i.ProductNameAr,
                    quantity = i.Quantity,
                    size = i.Size,
                    color = i.Color,
                    unitPrice = i.UnitPrice,
                    totalPrice = i.TotalPrice
                }).ToList()
            }).ToList();

        var defaultAddress = cust.Addresses.FirstOrDefault(a => a.IsDefault) ?? cust.Addresses.FirstOrDefault();
        string? fullAddress = defaultAddress != null
            ? $"{defaultAddress.City} - {defaultAddress.District} {defaultAddress.Street}".Trim(' ', '-')
            : null;

        var rawCartItems = await _db.CartItems
            .AsNoTracking()
            .Include(ci => ci.Product)
                .ThenInclude(p => p!.Images)
            .Include(ci => ci.ProductVariant)
            .Where(ci => ci.CustomerId == cust.Id && ci.Quantity > 0 && ci.ProductId != null)
            .OrderByDescending(ci => ci.UpdatedAt ?? ci.CreatedAt)
            .Take(12)
            .ToListAsync();

        var abandonedCartItems = rawCartItems.Select(ci =>
        {
            var basePrice = ci.Product?.OnlineDiscountPrice
                ?? ci.Product?.OnlinePrice
                ?? ci.Product?.DiscountPrice
                ?? ci.Product?.Price
                ?? 0m;
            var adj = ci.ProductVariant?.OnlinePriceAdjustment ?? ci.ProductVariant?.PriceAdjustment ?? 0m;
            var unitPrice = Math.Max(0m, basePrice + adj);
            var img = ci.ProductVariant?.ImageUrl
                ?? ci.Product?.Images?.FirstOrDefault(i => i.IsMain)?.ImageUrl
                ?? ci.Product?.Images?.FirstOrDefault()?.ImageUrl;

            return new
            {
                id = ci.Id,
                productId = ci.ProductId,
                productVariantId = ci.ProductVariantId,
                productName = ci.Product?.NameAr ?? ci.Product?.NameEn ?? "منتج",
                size = ci.ProductVariant?.Size,
                color = !string.IsNullOrWhiteSpace(ci.ProductVariant?.ColorAr) ? ci.ProductVariant!.ColorAr : ci.ProductVariant?.Color,
                quantity = ci.Quantity,
                unitPrice,
                imageUrl = img,
                updatedAt = ci.UpdatedAt ?? ci.CreatedAt
            };
        }).ToList();

        var custOrderIds = cust.Orders.Select(o => o.Id).ToList();
        var rawReturns = await _db.ReturnExchangeRequests
            .AsNoTracking()
            .Include(r => r.Order)
            .Include(r => r.Items)
            .Where(r => r.CustomerId == cust.Id || custOrderIds.Contains(r.OrderId))
            .OrderByDescending(r => r.CreatedAt)
            .Take(8)
            .ToListAsync();

        var returnRequests = rawReturns.Select(r => new
        {
            id = r.Id,
            orderId = r.OrderId,
            orderNumber = r.Order?.OrderNumber,
            type = r.Type.ToString(),
            status = r.Status.ToString(),
            reason = r.Reason,
            itemCount = r.Items.Sum(i => i.Quantity),
            createdAt = r.CreatedAt
        }).ToList();

        return Ok(new
        {
            found = true,
            id = cust.Id,
            fullName = cust.FullName,
            phone = cust.Phone ?? localPhone,
            email = cust.Email,
            city = defaultAddress?.City,
            district = defaultAddress?.District,
            street = defaultAddress?.Street,
            address = fullAddress,
            addresses = cust.Addresses
                .OrderByDescending(a => a.IsDefault)
                .Select(a => new
                {
                    id = a.Id,
                    titleAr = a.TitleAr,
                    city = a.City,
                    district = a.District,
                    street = a.Street,
                    buildingNo = a.BuildingNo,
                    floor = a.Floor,
                    apartmentNo = a.ApartmentNo,
                    additionalInfo = a.AdditionalInfo,
                    isDefault = a.IsDefault
                }).ToList(),
            notes = !string.IsNullOrWhiteSpace(cust.Notes) ? cust.Notes : meta?.Notes,
            statusTag = meta?.StatusTag,
            assignedToUserId = meta?.AssignedToUserId,
            assignedToName = meta?.AssignedToName,
            ordersCount = validOrders.Count,
            onlineOrdersCount = validOrders.Count(o => o.Source != OrderSource.POS),
            posOrdersCount = validOrders.Count(o => o.Source == OrderSource.POS),
            totalSpent = validOrders.Sum(o => o.TotalAmount),
            recentOrders = orders,
            abandonedCartItems,
            returnRequests
        });
    }

    public sealed class UpdateNotesRequest
    {
        public string? Notes { get; set; }
    }

    [HttpPut("{phone}/notes")]
    [RequirePermission(ChatReadModules)]
    public async Task<IActionResult> UpdateCustomerNotes(string phone, [FromBody] UpdateNotesRequest request)
    {
        if (string.IsNullOrWhiteSpace(phone))
            return BadRequest("Phone is required");

        await EnsureSchemaAndIndexesAsync();
        var (cust, _, localPhone) = await ResolveCustomerAndNoteAsync(phone);
        var cleanNote = (request?.Notes ?? string.Empty).Trim();
        var staffName = User.FindFirstValue(ClaimTypes.Name) ?? User.FindFirstValue("fullName") ?? "Staff";

        if (cust != null)
        {
            var trackedCust = await _db.Customers.FirstOrDefaultAsync(c => c.Id == cust.Id);
            if (trackedCust != null)
            {
                trackedCust.Notes = cleanNote;
                await _db.SaveChangesAsync();
            }
        }

        if (!string.IsNullOrEmpty(localPhone))
        {
            var conn = _db.Database.GetDbConnection();
            if (conn.State != ConnectionState.Open)
                await conn.OpenAsync();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                INSERT INTO WhatsAppChatNotes (PhoneKey, Notes, UpdatedBy, UpdatedAt)
                VALUES (@p, @n, @u, UTC_TIMESTAMP())
                ON DUPLICATE KEY UPDATE
                    Notes = @n,
                    UpdatedBy = @u,
                    UpdatedAt = UTC_TIMESTAMP();";

            var p1 = cmd.CreateParameter(); p1.ParameterName = "@p"; p1.Value = localPhone; cmd.Parameters.Add(p1);
            var p2 = cmd.CreateParameter(); p2.ParameterName = "@n"; p2.Value = cleanNote; cmd.Parameters.Add(p2);
            var p3 = cmd.CreateParameter(); p3.ParameterName = "@u"; p3.Value = staffName; cmd.Parameters.Add(p3);
            await cmd.ExecuteNonQueryAsync();
        }

        return Ok(new { success = true, phone = localPhone, notes = cleanNote });
    }

    public sealed class UpdateChatMetaRequest
    {
        public string? StatusTag { get; set; }
        public bool? AssignToMe { get; set; }
    }

    [HttpPut("{phone}/meta")]
    [RequirePermission(ChatReadModules)]
    public async Task<IActionResult> UpdateChatMeta(string phone, [FromBody] UpdateChatMetaRequest request)
    {
        if (string.IsNullOrWhiteSpace(phone))
            return BadRequest("Phone is required");

        await EnsureSchemaAndIndexesAsync();
        var (_, existingMeta, localPhone) = await ResolveCustomerAndNoteAsync(phone);
        if (string.IsNullOrEmpty(localPhone))
            return BadRequest("Invalid phone");

        var staffId = User.FindFirstValue(ClaimTypes.NameIdentifier) ?? string.Empty;
        var staffName = User.FindFirstValue(ClaimTypes.Name) ?? User.FindFirstValue("fullName") ?? "Staff";

        var newStatus = request.StatusTag != null
            ? (string.IsNullOrWhiteSpace(request.StatusTag) ? null : request.StatusTag.Trim())
            : existingMeta?.StatusTag;

        string? newAssignedId = existingMeta?.AssignedToUserId;
        string? newAssignedName = existingMeta?.AssignedToName;
        if (request.AssignToMe == true)
        {
            newAssignedId = staffId;
            newAssignedName = staffName;
        }
        else if (request.AssignToMe == false)
        {
            newAssignedId = null;
            newAssignedName = null;
        }

        var conn = _db.Database.GetDbConnection();
        if (conn.State != ConnectionState.Open)
            await conn.OpenAsync();

        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            INSERT INTO WhatsAppChatNotes (PhoneKey, StatusTag, AssignedToUserId, AssignedToName, UpdatedBy, UpdatedAt)
            VALUES (@p, @st, @uid, @un, @ub, UTC_TIMESTAMP())
            ON DUPLICATE KEY UPDATE
                StatusTag = @st,
                AssignedToUserId = @uid,
                AssignedToName = @un,
                UpdatedBy = @ub,
                UpdatedAt = UTC_TIMESTAMP();";

        var p1 = cmd.CreateParameter(); p1.ParameterName = "@p"; p1.Value = localPhone; cmd.Parameters.Add(p1);
        var p2 = cmd.CreateParameter(); p2.ParameterName = "@st"; p2.Value = (object?)newStatus ?? DBNull.Value; cmd.Parameters.Add(p2);
        var p3 = cmd.CreateParameter(); p3.ParameterName = "@uid"; p3.Value = (object?)newAssignedId ?? DBNull.Value; cmd.Parameters.Add(p3);
        var p4 = cmd.CreateParameter(); p4.ParameterName = "@un"; p4.Value = (object?)newAssignedName ?? DBNull.Value; cmd.Parameters.Add(p4);
        var p5 = cmd.CreateParameter(); p5.ParameterName = "@ub"; p5.Value = staffName; cmd.Parameters.Add(p5);
        await cmd.ExecuteNonQueryAsync();

        return Ok(new
        {
            success = true,
            phone = localPhone,
            statusTag = newStatus,
            assignedToUserId = newAssignedId,
            assignedToName = newAssignedName
        });
    }

    public sealed class SetFollowUpRequest
    {
        public int? MinutesFromNow { get; set; }
        public DateTime? FollowUpAt { get; set; }
        public string? Note { get; set; }
        public bool Clear { get; set; }
    }

    [HttpPost("{phone}/followup")]
    [RequirePermission(ChatReadModules)]
    public async Task<IActionResult> SetFollowUp(string phone, [FromBody] SetFollowUpRequest request)
    {
        await EnsureSchemaAndIndexesAsync();
        var (_, _, localPhone) = await ResolveCustomerAndNoteAsync(phone);
        if (string.IsNullOrEmpty(localPhone))
            return BadRequest("Invalid phone");

        var staffName = User.FindFirstValue(ClaimTypes.Name) ?? User.FindFirstValue("fullName") ?? "Staff";
        DateTime? targetUtc = null;
        string? note = null;

        if (!request.Clear)
        {
            if (request.MinutesFromNow.HasValue && request.MinutesFromNow.Value > 0)
                targetUtc = DateTime.UtcNow.AddMinutes(request.MinutesFromNow.Value);
            else if (request.FollowUpAt.HasValue)
                targetUtc = request.FollowUpAt.Value.Kind == DateTimeKind.Utc ? request.FollowUpAt.Value : request.FollowUpAt.Value.ToUniversalTime();
            note = string.IsNullOrWhiteSpace(request.Note) ? null : request.Note.Trim();
            if (note != null && note.Length > 250) note = note[..250];
        }

        var conn = _db.Database.GetDbConnection();
        if (conn.State != ConnectionState.Open)
            await conn.OpenAsync();

        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            INSERT INTO WhatsAppChatNotes (PhoneKey, FollowUpAt, FollowUpNote, UpdatedBy, UpdatedAt)
            VALUES (@p, @fa, @fn, @ub, UTC_TIMESTAMP())
            ON DUPLICATE KEY UPDATE
                FollowUpAt = @fa,
                FollowUpNote = @fn,
                UpdatedBy = @ub,
                UpdatedAt = UTC_TIMESTAMP();";

        var p1 = cmd.CreateParameter(); p1.ParameterName = "@p"; p1.Value = localPhone; cmd.Parameters.Add(p1);
        var p2 = cmd.CreateParameter(); p2.ParameterName = "@fa"; p2.Value = (object?)targetUtc ?? DBNull.Value; cmd.Parameters.Add(p2);
        var p3 = cmd.CreateParameter(); p3.ParameterName = "@fn"; p3.Value = (object?)note ?? DBNull.Value; cmd.Parameters.Add(p3);
        var p4 = cmd.CreateParameter(); p4.ParameterName = "@ub"; p4.Value = staffName; cmd.Parameters.Add(p4);
        await cmd.ExecuteNonQueryAsync();

        return Ok(new
        {
            success = true,
            phone = localPhone,
            followUpAt = targetUtc.HasValue ? DateTime.SpecifyKind(targetUtc.Value, DateTimeKind.Utc) : (DateTime?)null,
            followUpNote = note
        });
    }

    public sealed class QuickCouponRequest
    {
        public string DiscountType { get; set; } = "percentage"; // "percentage" | "fixed"
        public decimal DiscountValue { get; set; } = 10;
        public int ValidHours { get; set; } = 24;
        public decimal? MinOrderAmount { get; set; }
    }

    [HttpPost("{phone}/quick-coupon")]
    [RequirePermission(GatewaySendModules)]
    public async Task<IActionResult> CreateQuickCoupon(string phone, [FromBody] QuickCouponRequest request)
    {
        if (request.DiscountValue <= 0)
            return BadRequest(new { error = "DiscountValue must be positive" });

        var isPct = !string.Equals(request.DiscountType, "fixed", StringComparison.OrdinalIgnoreCase);
        var val = isPct ? Math.Clamp(request.DiscountValue, 1, 80) : Math.Clamp(request.DiscountValue, 1, 5000);
        var hours = Math.Clamp(request.ValidHours <= 0 ? 24 : request.ValidHours, 1, 168);

        var code = $"WA-{Guid.NewGuid().ToString("N")[..6].ToUpperInvariant()}";
        var expiresAt = DateTime.UtcNow.AddHours(hours);
        var discountLabel = isPct ? $"{val:0.##}%" : $"{val:0.##} ج.م";

        var coupon = new Coupon
        {
            Code = code,
            DescriptionAr = $"كوبون واتساب سريع ({discountLabel}) للعميل {phone}",
            DescriptionEn = $"WhatsApp Quick Coupon ({discountLabel}) for {phone}",
            DiscountType = isPct ? DiscountType.Percentage : DiscountType.FixedAmount,
            DiscountValue = val,
            MinOrderAmount = request.MinOrderAmount > 0 ? request.MinOrderAmount : null,
            MaxUsageCount = 1,
            CurrentUsageCount = 0,
            ExpiresAt = expiresAt,
            IsActive = true
        };

        _db.Coupons.Add(coupon);
        await _db.SaveChangesAsync();

        var suggestedMessage =
            $"🎁 هدية خاصة لك من Sportive!\n" +
            $"تقدر تستخدم كود الخصم *{code}* للحصول على خصم *{discountLabel}* على طلبك.\n" +
            $"⏳ الكود صالح لمدة {hours} ساعة فقط.";

        return Ok(new
        {
            success = true,
            id = coupon.Id,
            code,
            discountType = isPct ? "percentage" : "fixed",
            discountValue = val,
            discountLabel,
            expiresAt = DateTime.SpecifyKind(expiresAt, DateTimeKind.Utc),
            suggestedMessage
        });
    }

    public sealed class MarkAllReadRequest
    {
        public string Mode { get; set; } = "replied";
        public int Days { get; set; } = 7;
    }

    [HttpPost("mark-all-read")]
    [RequirePermission(ChatReadModules)]
    public async Task<IActionResult> MarkAllRead([FromBody] MarkAllReadRequest? request = null)
    {
        await EnsureSchemaAndIndexesAsync();
        var mode = (request?.Mode ?? "replied").Trim().ToLowerInvariant();
        int markedMessagesCount = 0;

        if (mode == "all")
        {
            markedMessagesCount = await _db.WhatsAppMessages
                .Where(m => !m.FromMe && !m.IsRead)
                .ExecuteUpdateAsync(s => s.SetProperty(u => u.IsRead, true));
        }
        else if (mode == "older_than_days")
        {
            int days = Math.Clamp(request?.Days ?? 7, 1, 3650);
            long cutoffMs = DateTimeOffset.UtcNow.AddDays(-days).ToUnixTimeMilliseconds();
            markedMessagesCount = await _db.WhatsAppMessages
                .Where(m => !m.FromMe && !m.IsRead && m.Timestamp < cutoffMs)
                .ExecuteUpdateAsync(s => s.SetProperty(u => u.IsRead, true));
        }
        else
        {
            // "replied": clean up unread incoming messages on conversations already replied to by a human
            var rawAggs = await _db.WhatsAppMessages
                .AsNoTracking()
                .GroupBy(m => m.Phone)
                .Select(g => new
                {
                    Phone = g.Key,
                    LastIncoming = g.Where(m => !m.FromMe).Max(m => (long?)m.Timestamp),
                    LastHumanReply = g.Where(m => m.FromMe && (m.Text == null || (!m.Text.Contains("شكرًا لاختيارك") && !m.Text.Contains("شكرا لاختيارك")))).Max(m => (long?)m.Timestamp),
                    Unread = g.Sum(m => !m.FromMe && !m.IsRead ? 1 : 0)
                })
                .Where(x => x.Unread > 0)
                .ToListAsync();

            var (lidToPhone, _) = await GetLidMapsAsync();
            var grouped = new Dictionary<string, (List<string> rawPhones, long? lastIn, long? lastOut)>(StringComparer.OrdinalIgnoreCase);

            foreach (var row in rawAggs)
            {
                var canonical = ResolveCanonicalPhoneKey(row.Phone, lidToPhone);
                if (string.IsNullOrEmpty(canonical)) continue;
                if (!grouped.TryGetValue(canonical, out var item))
                {
                    item = (new List<string>(), row.LastIncoming, row.LastHumanReply);
                }
                item.rawPhones.Add(row.Phone);
                if (row.LastIncoming.HasValue && (!item.lastIn.HasValue || row.LastIncoming > item.lastIn))
                    item.lastIn = row.LastIncoming;
                if (row.LastHumanReply.HasValue && (!item.lastOut.HasValue || row.LastHumanReply > item.lastOut))
                    item.lastOut = row.LastHumanReply;
                grouped[canonical] = item;
            }

            var repliedRawPhones = grouped.Values
                .Where(g => g.lastOut.HasValue && (!g.lastIn.HasValue || g.lastOut.Value >= g.lastIn.Value))
                .SelectMany(g => g.rawPhones)
                .Distinct()
                .ToList();

            foreach (var chunk in repliedRawPhones.Chunk(400))
            {
                var phoneBatch = chunk.ToList();
                markedMessagesCount += await _db.WhatsAppMessages
                    .Where(m => !m.FromMe && !m.IsRead && phoneBatch.Contains(m.Phone))
                    .ExecuteUpdateAsync(s => s.SetProperty(u => u.IsRead, true));
            }
        }

        return Ok(new { success = true, mode, markedMessagesCount });
    }

    [HttpGet("templates")]
    [RequirePermission(ChatReadModules)]
    public async Task<IActionResult> GetQuickTemplates()
    {
        await EnsureSchemaAndIndexesAsync();
        var list = new List<object>();
        try
        {
            var conn = _db.Database.GetDbConnection();
            if (conn.State != ConnectionState.Open)
                await conn.OpenAsync();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT Id, Title, Text, SortOrder FROM WhatsAppQuickTemplates ORDER BY SortOrder ASC, Id ASC";
            using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                list.Add(new
                {
                    id = reader.GetInt32(0),
                    title = reader.GetString(1),
                    text = reader.GetString(2),
                    sortOrder = reader.GetInt32(3)
                });
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error reading WhatsAppQuickTemplates");
        }
        return Ok(list);
    }

    public sealed class CreateTemplateRequest
    {
        public string Title { get; set; } = string.Empty;
        public string Text { get; set; } = string.Empty;
    }

    [HttpPost("templates")]
    [RequirePermission(ChatReadModules)]
    public async Task<IActionResult> CreateQuickTemplate([FromBody] CreateTemplateRequest request)
    {
        if (string.IsNullOrWhiteSpace(request?.Title) || string.IsNullOrWhiteSpace(request?.Text))
            return BadRequest(new { error = "Title and text are required" });

        await EnsureSchemaAndIndexesAsync();
        var conn = _db.Database.GetDbConnection();
        if (conn.State != ConnectionState.Open)
            await conn.OpenAsync();

        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            INSERT INTO WhatsAppQuickTemplates (Title, Text, SortOrder, CreatedAt)
            VALUES (@t, @tx, 100, UTC_TIMESTAMP());
            SELECT LAST_INSERT_ID();";
        var pt = cmd.CreateParameter(); pt.ParameterName = "@t"; pt.Value = request.Title.Trim(); cmd.Parameters.Add(pt);
        var ptx = cmd.CreateParameter(); ptx.ParameterName = "@tx"; ptx.Value = request.Text.Trim(); cmd.Parameters.Add(ptx);
        var newId = Convert.ToInt32(await cmd.ExecuteScalarAsync() ?? 0);

        return Ok(new { id = newId, title = request.Title.Trim(), text = request.Text.Trim(), sortOrder = 100 });
    }

    [HttpDelete("templates/{id:int}")]
    [RequirePermission(ChatReadModules)]
    public async Task<IActionResult> DeleteQuickTemplate(int id)
    {
        await EnsureSchemaAndIndexesAsync();
        var conn = _db.Database.GetDbConnection();
        if (conn.State != ConnectionState.Open)
            await conn.OpenAsync();

        using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM WhatsAppQuickTemplates WHERE Id = @id";
        var p = cmd.CreateParameter(); p.ParameterName = "@id"; p.Value = id; cmd.Parameters.Add(p);
        await cmd.ExecuteNonQueryAsync();
        return Ok(new { success = true, id });
    }

    [HttpGet("{phone}")]
    [RequirePermission(ChatReadModules)]
    public async Task<IActionResult> GetChatHistory(
        string phone,
        [FromQuery] long? before = null,
        [FromQuery] int limit = 150)
    {
        if (string.IsNullOrWhiteSpace(phone))
            return BadRequest("Phone is required");

        await EnsureSchemaAndIndexesAsync();
        limit = Math.Clamp(limit, 20, 400);

        var (lidToPhone, phoneToLid) = await GetLidMapsAsync();
        var candidatePhones = BuildCandidatePhones(phone, lidToPhone, phoneToLid);
        var (_, _, localPhone, _) = GenerateSearchHashes(phone);

        var query = _db.WhatsAppMessages
            .AsNoTracking()
            .Where(m => candidatePhones.Contains(m.Phone));

        if (before.HasValue && before.Value > 0)
            query = query.Where(m => m.Timestamp < before.Value);

        var fetched = await query
            .OrderByDescending(m => m.Timestamp)
            .Take(limit + 1)
            .ToListAsync();

        bool hasMore = fetched.Count > limit;
        var messages = fetched.Take(limit).ToList();

        // Mark unread incoming messages as read only on initial (latest) fetch
        if (!before.HasValue)
        {
            var unreadIds = messages.Where(m => !m.FromMe && !m.IsRead).Select(m => m.Id).ToList();
            if (unreadIds.Count > 0)
            {
                await _db.WhatsAppMessages
                    .Where(m => unreadIds.Contains(m.Id))
                    .ExecuteUpdateAsync(s => s.SetProperty(u => u.IsRead, true));

                foreach (var u in messages.Where(m => !m.FromMe && !m.IsRead))
                    u.IsRead = true;
            }
        }

        var gatewayBaseUrl = await WhatsAppSecretHelper.ResolveGatewayUrlAsync(_db, _config, "store");
        var distinctMessages = messages
            .GroupBy(m => m.Id)
            .Select(g => g.First())
            .OrderBy(m => m.Timestamp)
            .ToList();

        return Ok(new
        {
            phone = localPhone,
            connected = true,
            hasMore,
            oldestTimestamp = distinctMessages.FirstOrDefault()?.Timestamp,
            count = distinctMessages.Count,
            messages = distinctMessages.Select(m => new
            {
                id = m.Id.ToString(),
                fromMe = m.FromMe,
                isRead = m.IsRead,
                ack = m.Ack,
                text = m.Text,
                timestamp = m.Timestamp,
                pushName = m.CustomerName ?? (m.FromMe ? "Store" : "Customer"),
                senderName = m.CustomerName ?? (m.FromMe ? "Store" : "Customer"),
                mediaUrl = string.IsNullOrWhiteSpace(m.MediaUrl)
                    ? null
                    : WhatsAppSecretHelper.ResolveAbsoluteMediaUrl(m.MediaUrl, gatewayBaseUrl),
                mediaType = m.MediaType,
                fileName = m.FileName,
                externalMessageId = m.ExternalMessageId,
                quotedExternalId = m.QuotedExternalId,
                quotedText = m.QuotedText,
                quotedSender = m.QuotedSender
            })
        });
    }

    [HttpPost("{phone}/read")]
    [RequirePermission(ChatReadModules)]
    public async Task<IActionResult> MarkAsRead(string phone)
    {
        if (string.IsNullOrWhiteSpace(phone))
            return BadRequest("Phone is required");

        await EnsureSchemaAndIndexesAsync();
        var (lidToPhone, phoneToLid) = await GetLidMapsAsync();
        var candidatePhones = BuildCandidatePhones(phone, lidToPhone, phoneToLid);

        var markedCount = await _db.WhatsAppMessages
            .Where(m => !m.FromMe && !m.IsRead && candidatePhones.Contains(m.Phone))
            .ExecuteUpdateAsync(s => s.SetProperty(u => u.IsRead, true));

        return Ok(new { success = true, markedCount });
    }

    public sealed class SendChatMessageRequest
    {
        public string Message { get; set; } = string.Empty;
        public string? SenderName { get; set; }
        public string? Session { get; set; } = "store";
        public string? QuotedExternalId { get; set; }
        public string? QuotedText { get; set; }
        public string? QuotedSender { get; set; }
        public bool? QuotedFromMe { get; set; }
    }

    [HttpPost("{phone}/send")]
    [RequirePermission(ChatReadModules)]
    public async Task<IActionResult> SendChatMessage(string phone, [FromBody] SendChatMessageRequest request)
    {
        if (string.IsNullOrWhiteSpace(phone) || string.IsNullOrWhiteSpace(request?.Message))
            return BadRequest(new { success = false, error = "Phone and message are required" });

        await EnsureSchemaAndIndexesAsync();
        var session = string.Equals(request.Session, "pos", StringComparison.OrdinalIgnoreCase) ? "pos" : "store";
        var (localPhone, intlPhone, _) = WhatsAppSecretHelper.NormalizeEgyptianPhoneVariants(phone);
        var cleanText = request.Message.Trim();
        var senderName = string.IsNullOrWhiteSpace(request.SenderName)
            ? (User.FindFirstValue(ClaimTypes.Name) ?? (session == "pos" ? "الكاشير" : "المتجر"))
            : request.SenderName.Trim();

        var quotedExtId = string.IsNullOrWhiteSpace(request.QuotedExternalId) ? null : request.QuotedExternalId.Trim();
        var quotedText = string.IsNullOrWhiteSpace(request.QuotedText) ? null : request.QuotedText.Trim();
        if (quotedText != null && quotedText.Length > 480) quotedText = quotedText[..480];
        var quotedSender = string.IsNullOrWhiteSpace(request.QuotedSender) ? null : request.QuotedSender.Trim();

        var gatewayUrl = await WhatsAppSecretHelper.ResolveGatewayUrlAsync(_db, _config, session);
        var apiSecret = WhatsAppSecretHelper.ResolveApiSecret(_config);

        try
        {
            var client = _httpFactory.CreateClient();
            client.Timeout = TimeSpan.FromSeconds(15);

            using var req = new HttpRequestMessage(HttpMethod.Post, $"{gatewayUrl}/chats/{Uri.EscapeDataString(intlPhone)}/send");
            req.Headers.Add("x-session-id", session);
            req.Headers.Add("x-whatsapp-secret", apiSecret);
            req.Content = new StringContent(JsonSerializer.Serialize(new
            {
                message = cleanText,
                senderName,
                session,
                secret = apiSecret,
                quoted = !string.IsNullOrWhiteSpace(quotedExtId) ? new
                {
                    id = quotedExtId,
                    text = quotedText ?? string.Empty,
                    fromMe = request.QuotedFromMe ?? false
                } : null
            }), Encoding.UTF8, "application/json");

            var resp = await client.SendAsync(req);
            var rawBody = await resp.Content.ReadAsStringAsync();

            if (!resp.IsSuccessStatusCode)
            {
                _logger.LogWarning("Gateway send returned {Status}: {Body}", resp.StatusCode, rawBody);
                return StatusCode((int)resp.StatusCode, new
                {
                    success = false,
                    error = rawBody.Contains("disconnected", StringComparison.OrdinalIgnoreCase)
                        ? $"سيرفر الواتساب ({(session == "pos" ? "الكاشير" : "المتجر")}) غير متصل حالياً. يرجى مسح الـ QR Code."
                        : "فشل إرسال الرسالة عبر بوابة الواتساب"
                });
            }

            long ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            string? gwId = null;
            try
            {
                using var doc = JsonDocument.Parse(rawBody);
                if (doc.RootElement.TryGetProperty("message", out var msgEl))
                {
                    if (msgEl.TryGetProperty("id", out var idEl)) gwId = idEl.GetString();
                    if (msgEl.TryGetProperty("timestamp", out var tsEl) && tsEl.ValueKind == JsonValueKind.Number)
                        ts = tsEl.GetInt64();
                }
            }
            catch { }

            var saved = await PersistOutgoingMessageAndBroadcastAsync(
                localPhone, intlPhone, senderName, cleanText, ts, null, null, null, session,
                gwId, quotedExtId, quotedText, quotedSender);

            return Ok(new
            {
                success = true,
                gatewayMessageId = gwId,
                message = new
                {
                    id = saved.Id.ToString(),
                    fromMe = true,
                    text = saved.Text,
                    timestamp = saved.Timestamp,
                    pushName = senderName,
                    senderName,
                    externalMessageId = saved.ExternalMessageId,
                    quotedExternalId = saved.QuotedExternalId,
                    quotedText = saved.QuotedText,
                    quotedSender = saved.QuotedSender
                }
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error sending WhatsApp CRM message to {Phone}", phone);
            return StatusCode(502, new { success = false, error = "تعذر الاتصال ببوابة الواتساب" });
        }
    }

    [HttpPost("{phone}/send-media")]
    [RequirePermission(ChatReadModules)]
    [RequestSizeLimit(10 * 1024 * 1024)]
    public async Task<IActionResult> SendChatMedia(
        string phone,
        IFormFile file,
        [FromForm] string? caption = null,
        [FromForm] string? senderName = null,
        [FromForm] string? session = "store",
        [FromForm] string? quotedExternalId = null,
        [FromForm] string? quotedText = null,
        [FromForm] string? quotedSender = null,
        [FromForm] bool? quotedFromMe = null)
    {
        if (string.IsNullOrWhiteSpace(phone) || file == null || file.Length == 0)
            return BadRequest(new { success = false, error = "Phone and media file are required" });

        await EnsureSchemaAndIndexesAsync();

        var ext = Path.GetExtension(file.FileName)?.ToLowerInvariant() ?? string.Empty;
        if (string.IsNullOrEmpty(ext) && !string.IsNullOrWhiteSpace(file.ContentType))
        {
            var ct = file.ContentType.ToLowerInvariant();
            if (ct.StartsWith("image/jpeg")) ext = ".jpg";
            else if (ct.StartsWith("image/png")) ext = ".png";
            else if (ct.StartsWith("image/webp")) ext = ".webp";
            else if (ct.StartsWith("image/gif")) ext = ".gif";
            else if (ct.StartsWith("image/")) ext = ".jpg";
            else if (ct.StartsWith("audio/ogg")) ext = ".ogg";
            else if (ct.StartsWith("audio/webm") || ct.StartsWith("video/webm")) ext = ".webm";
            else if (ct.StartsWith("audio/mpeg") || ct.StartsWith("audio/mp3")) ext = ".mp3";
            else if (ct.StartsWith("audio/mp4") || ct.StartsWith("audio/m4a")) ext = ".m4a";
        }
        if (!AllowedMediaExtensions.Contains(ext))
            return BadRequest(new { success = false, error = $"نوع الملف غير مدعوم ({ext})" });

        var targetSession = string.Equals(session, "pos", StringComparison.OrdinalIgnoreCase) ? "pos" : "store";
        var (localPhone, intlPhone, _) = WhatsAppSecretHelper.NormalizeEgyptianPhoneVariants(phone);
        var resolvedSender = string.IsNullOrWhiteSpace(senderName)
            ? (User.FindFirstValue(ClaimTypes.Name) ?? (targetSession == "pos" ? "الكاشير" : "المتجر"))
            : senderName.Trim();

        string mediaType = ext switch
        {
            ".jpg" or ".jpeg" or ".png" or ".webp" or ".gif" or ".heic" or ".heif" or ".jfif" or ".avif" or ".svg" => "image",
            ".ogg" or ".opus" or ".mp3" or ".wav" or ".m4a" or ".webm" or ".aac" => "audio",
            _ => "document"
        };

        byte[] bytes;
        using (var ms = new MemoryStream())
        {
            await file.CopyToAsync(ms);
            bytes = ms.ToArray();
        }

        // Persist media (images, voice notes, documents) to Cloudinary when configured so URL never disappears on Railway redeploys
        string? permanentUrl = null;
        try
        {
            var upload = await _imageService.UploadAttachmentAsync(file, "whatsapp-crm");
            if (upload.Success && !string.IsNullOrWhiteSpace(upload.Url))
                permanentUrl = upload.Url;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Cloudinary upload skipped/failed for WhatsApp media; falling back to gateway media URL");
        }

        return await ForwardMediaBytesToGatewayAndSaveAsync(
            phone, bytes, string.IsNullOrWhiteSpace(file.ContentType) ? "application/octet-stream" : file.ContentType,
            file.FileName, caption, resolvedSender, mediaType, permanentUrl, targetSession,
            quotedExternalId, quotedText, quotedSender, quotedFromMe);
    }

    public sealed class SendMediaUrlRequest
    {
        public string MediaUrl { get; set; } = string.Empty;
        public string? Caption { get; set; }
        public string? FileName { get; set; }
        public string? SenderName { get; set; }
        public string? Session { get; set; } = "store";
    }

    [HttpPost("{phone}/send-media-url")]
    [RequirePermission(ChatReadModules)]
    public async Task<IActionResult> SendChatMediaUrl(string phone, [FromBody] SendMediaUrlRequest request)
    {
        if (string.IsNullOrWhiteSpace(phone) || string.IsNullOrWhiteSpace(request?.MediaUrl))
            return BadRequest(new { success = false, error = "Phone and mediaUrl are required" });

        if (!Uri.TryCreate(request.MediaUrl.Trim(), UriKind.Absolute, out var mediaUri) ||
            (mediaUri.Scheme != Uri.UriSchemeHttps && mediaUri.Scheme != Uri.UriSchemeHttp))
        {
            return BadRequest(new { success = false, error = "Invalid media URL" });
        }

        var targetSession = string.Equals(request.Session, "pos", StringComparison.OrdinalIgnoreCase) ? "pos" : "store";
        var resolvedSender = string.IsNullOrWhiteSpace(request.SenderName)
            ? (User.FindFirstValue(ClaimTypes.Name) ?? (targetSession == "pos" ? "الكاشير" : "المتجر"))
            : request.SenderName.Trim();

        try
        {
            var client = _httpFactory.CreateClient();
            client.Timeout = TimeSpan.FromSeconds(15);
            using var dlResp = await client.GetAsync(mediaUri);
            if (!dlResp.IsSuccessStatusCode)
                return StatusCode(502, new { success = false, error = "تعذر تحميل صورة المنتج لإرسالها" });

            var bytes = await dlResp.Content.ReadAsByteArrayAsync();
            if (bytes.Length == 0 || bytes.Length > 10 * 1024 * 1024)
                return BadRequest(new { success = false, error = "حجم الصورة غير صالح" });

            var mimeType = dlResp.Content.Headers.ContentType?.MediaType ?? "image/jpeg";
            var mediaType = mimeType.StartsWith("image/", StringComparison.OrdinalIgnoreCase) ? "image" : "document";
            var fileName = string.IsNullOrWhiteSpace(request.FileName) ? "product.jpg" : request.FileName.Trim();

            return await ForwardMediaBytesToGatewayAndSaveAsync(
                phone, bytes, mimeType, fileName, request.Caption, resolvedSender, mediaType, request.MediaUrl.Trim(), targetSession);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error downloading/sending media URL to {Phone}", phone);
            return StatusCode(502, new { success = false, error = "تعذر إرسال صورة المنتج عبر الواتساب" });
        }
    }

    private async Task<IActionResult> ForwardMediaBytesToGatewayAndSaveAsync(
        string phone,
        byte[] bytes,
        string mimeType,
        string fileName,
        string? caption,
        string resolvedSender,
        string mediaType,
        string? permanentUrl,
        string targetSession,
        string? quotedExternalId = null,
        string? quotedText = null,
        string? quotedSender = null,
        bool? quotedFromMe = null)
    {
        await EnsureSchemaAndIndexesAsync();
        var (localPhone, intlPhone, _) = WhatsAppSecretHelper.NormalizeEgyptianPhoneVariants(phone);
        var gatewayUrl = await WhatsAppSecretHelper.ResolveGatewayUrlAsync(_db, _config, targetSession);
        var apiSecret = WhatsAppSecretHelper.ResolveApiSecret(_config);
        var cleanQuotedId = string.IsNullOrWhiteSpace(quotedExternalId) ? null : quotedExternalId.Trim();
        var cleanQuotedText = string.IsNullOrWhiteSpace(quotedText) ? null : quotedText.Trim();
        if (cleanQuotedText != null && cleanQuotedText.Length > 480) cleanQuotedText = cleanQuotedText[..480];
        var cleanQuotedSender = string.IsNullOrWhiteSpace(quotedSender) ? null : quotedSender.Trim();

        try
        {
            var client = _httpFactory.CreateClient();
            client.Timeout = TimeSpan.FromSeconds(25);

            using var req = new HttpRequestMessage(HttpMethod.Post, $"{gatewayUrl}/chats/{Uri.EscapeDataString(intlPhone)}/send-media");
            req.Headers.Add("x-session-id", targetSession);
            req.Headers.Add("x-whatsapp-secret", apiSecret);
            req.Content = new StringContent(JsonSerializer.Serialize(new
            {
                base64 = Convert.ToBase64String(bytes),
                mimeType,
                fileName,
                caption = caption?.Trim() ?? string.Empty,
                mediaType,
                mediaUrl = permanentUrl,
                senderName = resolvedSender,
                session = targetSession,
                secret = apiSecret,
                quoted = !string.IsNullOrWhiteSpace(cleanQuotedId) ? new
                {
                    id = cleanQuotedId,
                    text = cleanQuotedText ?? string.Empty,
                    fromMe = quotedFromMe ?? false
                } : null
            }), Encoding.UTF8, "application/json");

            var resp = await client.SendAsync(req);
            var rawBody = await resp.Content.ReadAsStringAsync();

            if (!resp.IsSuccessStatusCode)
            {
                _logger.LogWarning("Gateway media send returned {Status}: {Body}", resp.StatusCode, rawBody);
                return StatusCode((int)resp.StatusCode, new { success = false, error = "فشل إرسال المرفق عبر الواتساب" });
            }

            string? gwMediaUrl = null;
            string? gwId = null;
            long ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            try
            {
                using var doc = JsonDocument.Parse(rawBody);
                if (doc.RootElement.TryGetProperty("message", out var msgEl))
                {
                    if (msgEl.TryGetProperty("id", out var idEl)) gwId = idEl.GetString();
                    if (msgEl.TryGetProperty("mediaUrl", out var muEl)) gwMediaUrl = muEl.GetString();
                    if (msgEl.TryGetProperty("timestamp", out var tsEl) && tsEl.ValueKind == JsonValueKind.Number)
                        ts = tsEl.GetInt64();
                }
            }
            catch { }

            var finalMediaUrl = permanentUrl
                ?? (!string.IsNullOrWhiteSpace(gwMediaUrl) ? WhatsAppSecretHelper.ResolveAbsoluteMediaUrl(gwMediaUrl, gatewayUrl) : null);

            var displayText = !string.IsNullOrWhiteSpace(caption)
                ? caption.Trim()
                : (mediaType == "audio" ? "🎵 [رسالة صوتية]" : mediaType == "image" ? "📷 [صورة]" : "📄 [ملف]");

            var saved = await PersistOutgoingMessageAndBroadcastAsync(
                localPhone, intlPhone, resolvedSender, displayText, ts, finalMediaUrl, mediaType, fileName, targetSession,
                gwId, cleanQuotedId, cleanQuotedText, cleanQuotedSender);

            return Ok(new
            {
                success = true,
                message = new
                {
                    id = saved.Id.ToString(),
                    fromMe = true,
                    text = saved.Text,
                    timestamp = saved.Timestamp,
                    pushName = resolvedSender,
                    senderName = resolvedSender,
                    mediaUrl = saved.MediaUrl,
                    mediaType = saved.MediaType,
                    fileName = saved.FileName,
                    externalMessageId = saved.ExternalMessageId,
                    quotedExternalId = saved.QuotedExternalId,
                    quotedText = saved.QuotedText,
                    quotedSender = saved.QuotedSender
                }
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error sending WhatsApp media to {Phone}", phone);
            return StatusCode(502, new { success = false, error = "تعذر إرسال المرفق عبر بوابة الواتساب" });
        }
    }

    private async Task<WhatsAppMessage> PersistOutgoingMessageAndBroadcastAsync(
        string localPhone,
        string intlPhone,
        string senderName,
        string text,
        long timestamp,
        string? mediaUrl,
        string? mediaType,
        string? fileName,
        string session,
        string? externalMessageId = null,
        string? quotedExternalId = null,
        string? quotedText = null,
        string? quotedSender = null)
    {
        var existing = await _db.WhatsAppMessages
            .OrderByDescending(m => m.Timestamp)
            .FirstOrDefaultAsync(m => (m.Phone == localPhone || m.Phone == intlPhone)
                && m.FromMe
                && m.Text == text
                && Math.Abs(m.Timestamp - timestamp) < 15000);

        if (existing == null)
        {
            existing = new WhatsAppMessage
            {
                Phone = localPhone,
                CustomerName = senderName,
                Text = text,
                FromMe = true,
                IsRead = true,
                Timestamp = timestamp,
                MediaUrl = mediaUrl,
                MediaType = mediaType,
                FileName = fileName,
                ExternalMessageId = externalMessageId,
                QuotedExternalId = quotedExternalId,
                QuotedText = quotedText,
                QuotedSender = quotedSender,
                CreatedAt = DateTime.UtcNow
            };
            _db.WhatsAppMessages.Add(existing);
            await _db.SaveChangesAsync();
        }
        else
        {
            var changed = false;
            var existingIsCloudinary = existing.MediaUrl?.Contains("res.cloudinary.com", StringComparison.OrdinalIgnoreCase) == true;
            var incomingIsCloudinary = mediaUrl?.Contains("res.cloudinary.com", StringComparison.OrdinalIgnoreCase) == true;
            if (!string.IsNullOrWhiteSpace(mediaUrl) &&
                (string.IsNullOrWhiteSpace(existing.MediaUrl) || (!existingIsCloudinary && incomingIsCloudinary)))
            {
                existing.MediaUrl = mediaUrl;
                existing.MediaType = mediaType ?? existing.MediaType;
                existing.FileName = fileName ?? existing.FileName;
                changed = true;
            }
            if (string.IsNullOrWhiteSpace(existing.ExternalMessageId) && !string.IsNullOrWhiteSpace(externalMessageId))
            {
                existing.ExternalMessageId = externalMessageId;
                changed = true;
            }
            if (string.IsNullOrWhiteSpace(existing.QuotedText) && !string.IsNullOrWhiteSpace(quotedText))
            {
                existing.QuotedExternalId = quotedExternalId;
                existing.QuotedText = quotedText;
                existing.QuotedSender = quotedSender;
                changed = true;
            }
            if (changed)
                await _db.SaveChangesAsync();
        }

        if (!WhatsAppSecretHelper.IsLikelyAutoGreeting(text))
        {
            await WhatsAppSecretHelper.TryTransitionChatStatusTagAsync(_db, localPhone, "new", "waiting_customer");
        }

        var prefix = GetPrefix();
        await _hubContext.Clients.Group($"{prefix}_Admin").SendAsync("ReceiveWhatsAppMessage", new
        {
            id = existing.Id.ToString(),
            phone = localPhone,
            customerName = senderName,
            text = existing.Text,
            timestamp = existing.Timestamp,
            fromMe = true,
            mediaUrl = existing.MediaUrl,
            mediaType = existing.MediaType,
            fileName = existing.FileName,
            externalMessageId = existing.ExternalMessageId,
            quotedExternalId = existing.QuotedExternalId,
            quotedText = existing.QuotedText,
            quotedSender = existing.QuotedSender,
            gatewayType = session
        });

        return existing;
    }

    public sealed class SuggestReplyRequest
    {
        public string? Language { get; set; } = "ar";
    }

    [HttpPost("{phone}/suggest-reply")]
    [RequirePermission(ChatReadModules)]
    public async Task<IActionResult> SuggestReply(string phone, [FromBody] SuggestReplyRequest? request = null)
    {
        if (string.IsNullOrWhiteSpace(phone))
            return BadRequest(new { error = "Phone is required" });

        await EnsureSchemaAndIndexesAsync();
        var (lidToPhone, phoneToLid) = await GetLidMapsAsync();
        var candidatePhones = BuildCandidatePhones(phone, lidToPhone, phoneToLid);
        var (cust, _, localPhone) = await ResolveCustomerAndNoteAsync(phone);

        var recentMsgs = await _db.WhatsAppMessages
            .AsNoTracking()
            .Where(m => candidatePhones.Contains(m.Phone))
            .OrderByDescending(m => m.Timestamp)
            .Take(8)
            .ToListAsync();
        recentMsgs.Reverse();

        var settings = await _db.StoreInfo.AsNoTracking().OrderBy(s => s.StoreConfigId).FirstOrDefaultAsync();
        var storeName = string.IsNullOrWhiteSpace(settings?.StoreBrandName) ? "Sportive" : settings.StoreBrandName;
        var latestOrder = cust?.Orders.OrderByDescending(o => o.CreatedAt).FirstOrDefault();
        var isArabic = !string.Equals(request?.Language, "en", StringComparison.OrdinalIgnoreCase);

        var lastCustomerMsg = recentMsgs.LastOrDefault(m => !m.FromMe)?.Text ?? string.Empty;
        string fallbackSuggestion = BuildSmartFallbackReply(storeName, cust?.FullName, latestOrder, lastCustomerMsg, isArabic);

        var apiKey = _config["AI:GeminiKey"];
        if (string.IsNullOrWhiteSpace(apiKey) || apiKey == "${GEMINI_KEY}")
            apiKey = Environment.GetEnvironmentVariable("GEMINI_KEY") ?? Environment.GetEnvironmentVariable("AI_GEMINI_KEY");

        if (string.IsNullOrWhiteSpace(apiKey) || apiKey == "${GEMINI_KEY}")
            return Ok(new { suggestion = fallbackSuggestion, source = "smart_template" });

        try
        {
            var transcript = string.Join("\n", recentMsgs.Select(m => $"{(m.FromMe ? storeName : "العميل")}: {m.Text}"));
            var orderContext = latestOrder == null
                ? "لا توجد طلبات مسجلة لهذا العميل."
                : $"آخر طلب: #{latestOrder.OrderNumber} | الحالة: {latestOrder.Status} | الإجمالي: {latestOrder.TotalAmount} ج.م";

            var prompt = $@"أنت ممثل خدمة عملاء محترف لمتجر ملابس رياضية اسمه '{storeName}'.
اكتب رد واتساب مختصر، ودود، ومباشر باللغة {(isArabic ? "العربية المصرية" : "الإنجليزية")} للعميل '{cust?.FullName ?? localPhone}'.
{orderContext}
معلومات الشحن العامة: من 48 إلى 72 ساعة عمل مع إتاحة المعاينة عند الاستلام.
اكتب نص الرسالة فقط بدون مقدمات أو شرح.

آخر رسائل المحادثة:
{transcript}";

            var client = _httpFactory.CreateClient();
            client.Timeout = TimeSpan.FromSeconds(10);
            using var req = new HttpRequestMessage(HttpMethod.Post, "https://generativelanguage.googleapis.com/v1beta/models/gemini-flash-latest:generateContent");
            req.Headers.Add("x-goog-api-key", apiKey);
            req.Content = new StringContent(JsonSerializer.Serialize(new
            {
                contents = new[]
                {
                    new { role = "user", parts = new[] { new { text = prompt } } }
                },
                generationConfig = new { temperature = 0.5, maxOutputTokens = 250 }
            }), Encoding.UTF8, "application/json");

            var resp = await client.SendAsync(req);
            if (resp.IsSuccessStatusCode)
            {
                var body = await resp.Content.ReadAsStringAsync();
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.TryGetProperty("candidates", out var cands) && cands.GetArrayLength() > 0)
                {
                    var text = cands[0].GetProperty("content").GetProperty("parts")[0].GetProperty("text").GetString();
                    if (!string.IsNullOrWhiteSpace(text))
                        return Ok(new { suggestion = text.Trim(), source = "ai" });
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "AI reply suggestion fallback triggered for {Phone}", localPhone);
        }

        return Ok(new { suggestion = fallbackSuggestion, source = "smart_template" });
    }

    private static string BuildSmartFallbackReply(string storeName, string? customerName, Order? latestOrder, string lastCustomerMsg, bool isArabic)
    {
        var namePart = !string.IsNullOrWhiteSpace(customerName) ? $" يا {customerName.Split(' ')[0]}" : string.Empty;
        if (!isArabic)
        {
            if (latestOrder != null)
                return $"Hello! Regarding your order #{latestOrder.OrderNumber} at {storeName}, its current status is {latestOrder.Status}. How can we help you today?";
            return $"Hello! Welcome to {storeName}. Thank you for reaching out — please let us know the product name or size you're looking for and we'll be happy to help!";
        }

        if (lastCustomerMsg.Contains("سعر") || lastCustomerMsg.Contains("بكام") || lastCustomerMsg.Contains("التحقق"))
            return $"أهلاً بحضرتك{namePart} في {storeName} 👋\nتحت أمرك! ممكن تبعتلنا صورة المنتج أو اسمه والمقاس المطلوب وهنأكد لحضرتك السعر والتوافر حالاً ✨";

        if (latestOrder != null)
        {
            var statusAr = latestOrder.Status switch
            {
                OrderStatus.Pending => "قيد المراجعة والتأكيد ⏳",
                OrderStatus.Confirmed => "تم تأكيده وجاهز للتجهيز ✅",
                OrderStatus.Processing => "جاري تجهيزه وتغليفه 📦",
                OrderStatus.OutForDelivery => "في الطريق إليك مع المندوب 🚚",
                OrderStatus.Delivered => "تم تسليمه بنجاح 🎉",
                _ => latestOrder.Status.ToString()
            };
            return $"أهلاً بحضرتك{namePart} 👋\nبخصوص طلبك رقم *#{latestOrder.OrderNumber}*، حالته الآن: *{statusAr}*.\nتحت أمرك في أي استفسار!";
        }

        return $"أهلاً بحضرتك{namePart} في {storeName} 👋\nيسعدنا جداً خدمتك! قولنا بتدور على إيه أو ابعتلنا استفسارك وهنرد عليك فوراً ✨";
    }

    // ─── Authenticated Gateway Proxy (keeps API_SECRET strictly on server) ───

    [HttpGet("gateway/status")]
    [RequirePermission(GatewaySendModules)]
    public async Task<IActionResult> ProxyGatewayStatus(
        [FromQuery] string session = "store",
        [FromQuery] bool init = false,
        [FromQuery] bool qrActive = false,
        [FromQuery] string? gatewayUrl = null)
    {
        var cleanSession = string.Equals(session, "pos", StringComparison.OrdinalIgnoreCase) ? "pos" : "store";
        var targetBase = await WhatsAppSecretHelper.ResolveGatewayUrlAsync(_db, _config, cleanSession, gatewayUrl);
        var secret = WhatsAppSecretHelper.ResolveApiSecret(_config);
        var initParam = init ? "&init=1" : "";
        var qrParam = qrActive ? "&qrActive=1" : "";
        var url = $"{targetBase}/status?session={cleanSession}{initParam}{qrParam}&t={DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}";

        return await ForwardGatewayGetAsync(url, cleanSession, secret);
    }

    [HttpGet("gateway/qr")]
    [RequirePermission(GatewayAdminModules)]
    public async Task<IActionResult> ProxyGatewayQr(
        [FromQuery] string session = "store",
        [FromQuery] bool force = false,
        [FromQuery] string? gatewayUrl = null)
    {
        var cleanSession = string.Equals(session, "pos", StringComparison.OrdinalIgnoreCase) ? "pos" : "store";
        var targetBase = await WhatsAppSecretHelper.ResolveGatewayUrlAsync(_db, _config, cleanSession, gatewayUrl);
        var secret = WhatsAppSecretHelper.ResolveApiSecret(_config);
        var forceParam = force ? "&force=1" : "";
        var url = $"{targetBase}/qr?session={cleanSession}{forceParam}&t={DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}";

        return await ForwardGatewayGetAsync(url, cleanSession, secret);
    }

    public sealed class GatewayPairRequest
    {
        public string Phone { get; set; } = string.Empty;
        public string Session { get; set; } = "store";
        public string? GatewayUrl { get; set; }
    }

    [HttpPost("gateway/pair")]
    [RequirePermission(GatewayAdminModules)]
    public async Task<IActionResult> ProxyGatewayPair([FromBody] GatewayPairRequest request)
    {
        var cleanSession = string.Equals(request.Session, "pos", StringComparison.OrdinalIgnoreCase) ? "pos" : "store";
        var targetBase = await WhatsAppSecretHelper.ResolveGatewayUrlAsync(_db, _config, cleanSession, request.GatewayUrl);
        var secret = WhatsAppSecretHelper.ResolveApiSecret(_config);

        return await ForwardGatewayPostAsync($"{targetBase}/pair", cleanSession, secret, new
        {
            phone = request.Phone,
            session = cleanSession,
            secret
        }, 25);
    }

    public sealed class GatewaySessionRequest
    {
        public string Session { get; set; } = "store";
        public string? GatewayUrl { get; set; }
    }

    [HttpPost("gateway/reset")]
    [RequirePermission(GatewayAdminModules)]
    public async Task<IActionResult> ProxyGatewayReset([FromBody] GatewaySessionRequest request)
    {
        var cleanSession = string.Equals(request.Session, "pos", StringComparison.OrdinalIgnoreCase) ? "pos" : "store";
        var targetBase = await WhatsAppSecretHelper.ResolveGatewayUrlAsync(_db, _config, cleanSession, request.GatewayUrl);
        var secret = WhatsAppSecretHelper.ResolveApiSecret(_config);

        return await ForwardGatewayPostAsync($"{targetBase}/reset?session={cleanSession}", cleanSession, secret, new
        {
            session = cleanSession,
            secret
        }, 15);
    }

    public sealed class GatewaySendRequest
    {
        public string Phone { get; set; } = string.Empty;
        public string Message { get; set; } = string.Empty;
        public string Session { get; set; } = "store";
        public string? SenderName { get; set; }
        public string? GatewayUrl { get; set; }
    }

    [HttpPost("gateway/send")]
    [RequirePermission(GatewaySendModules)]
    public async Task<IActionResult> ProxyGatewaySend([FromBody] GatewaySendRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Phone) || string.IsNullOrWhiteSpace(request.Message))
            return BadRequest(new { success = false, error = "Phone and message are required" });

        var cleanSession = string.Equals(request.Session, "pos", StringComparison.OrdinalIgnoreCase) ? "pos" : "store";
        if (cleanSession == "pos")
        {
            var settings = await _db.StoreInfo.AsNoTracking().OrderBy(s => s.StoreConfigId).FirstOrDefaultAsync();
            if (WhatsAppSecretHelper.IsPosSharingStoreSession(settings))
                cleanSession = "store";
        }
        var targetBase = await WhatsAppSecretHelper.ResolveGatewayUrlAsync(_db, _config, cleanSession, request.GatewayUrl);
        var secret = WhatsAppSecretHelper.ResolveApiSecret(_config);
        var (_, intlPhone, _) = WhatsAppSecretHelper.NormalizeEgyptianPhoneVariants(request.Phone);

        return await ForwardGatewayPostAsync($"{targetBase}/send", cleanSession, secret, new
        {
            phone = intlPhone,
            message = request.Message,
            session = cleanSession,
            senderName = request.SenderName,
            secret
        }, 15);
    }

    [HttpGet("{phone}/check-whatsapp")]
    [RequirePermission(ChatReadModules)]
    public async Task<IActionResult> CheckWhatsAppNumber(string phone, [FromQuery] string session = "store")
    {
        var (localPhone, intlPhone, rawDigits) = WhatsAppSecretHelper.NormalizeEgyptianPhoneVariants(phone);
        if (string.IsNullOrEmpty(intlPhone))
            return Ok(new { @checked = false, exists = (bool?)null });

        var hasHistory = await _db.WhatsAppMessages
            .AsNoTracking()
            .AnyAsync(m => m.Phone == localPhone || m.Phone == intlPhone || m.Phone == rawDigits);
        if (hasHistory)
            return Ok(new { @checked = true, exists = true, fromHistory = true });

        var cleanSession = string.Equals(session, "pos", StringComparison.OrdinalIgnoreCase) ? "pos" : "store";
        var targetBase = await WhatsAppSecretHelper.ResolveGatewayUrlAsync(_db, _config, cleanSession);
        var secret = WhatsAppSecretHelper.ResolveApiSecret(_config);

        try
        {
            var client = _httpFactory.CreateClient();
            client.Timeout = TimeSpan.FromSeconds(5);
            using var req = new HttpRequestMessage(HttpMethod.Get, $"{targetBase}/check-number/{Uri.EscapeDataString(intlPhone)}?session={cleanSession}");
            req.Headers.Add("x-session-id", cleanSession);
            req.Headers.Add("x-whatsapp-secret", secret);
            var resp = await client.SendAsync(req);
            if (!resp.IsSuccessStatusCode)
                return Ok(new { @checked = false, exists = (bool?)null });

            var json = await resp.Content.ReadAsStringAsync();
            return new ContentResult { StatusCode = 200, Content = json, ContentType = "application/json" };
        }
        catch
        {
            return Ok(new { @checked = false, exists = (bool?)null });
        }
    }

    private async Task<IActionResult> ForwardGatewayGetAsync(string url, string session, string secret)
    {
        try
        {
            var client = _httpFactory.CreateClient();
            client.Timeout = TimeSpan.FromSeconds(12);
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Add("x-session-id", session);
            req.Headers.Add("x-whatsapp-secret", secret);

            var resp = await client.SendAsync(req);
            var content = await resp.Content.ReadAsStringAsync();
            return new ContentResult
            {
                StatusCode = (int)resp.StatusCode,
                Content = content,
                ContentType = "application/json"
            };
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Gateway GET failed for {Url}", url);
            return StatusCode(503, new { connected = false, reachable = false, qr = (string?)null });
        }
    }

    [HttpGet("analytics")]
    [RequirePermission(ChatReadModules)]
    public async Task<IActionResult> GetAnalytics([FromQuery] int days = 7)
    {
        await EnsureSchemaAndIndexesAsync();
        var periodDays = Math.Clamp(days, 1, 180);
        var cutoffUtc = DateTime.UtcNow.AddDays(-periodDays);
        var cutoffMs = new DateTimeOffset(cutoffUtc).ToUnixTimeMilliseconds();

        var (lidToPhone, _) = await GetLidMapsAsync();
        var metaByPhone = await LoadAllChatMetaAsync();

        var periodMessages = await _db.WhatsAppMessages
            .AsNoTracking()
            .Where(m => m.Timestamp >= cutoffMs)
            .Select(m => new { m.Phone, m.FromMe, m.Timestamp, m.Text, m.CustomerName })
            .ToListAsync();

        int totalIncoming = 0;
        int totalOutgoing = 0;
        var convMsgs = new Dictionary<string, List<(bool FromMe, long Ts, string? Text, string? Sender)>>(StringComparer.OrdinalIgnoreCase);

        foreach (var m in periodMessages)
        {
            var canonical = ResolveCanonicalPhoneKey(m.Phone, lidToPhone);
            if (string.IsNullOrEmpty(canonical)) continue;
            if (m.FromMe) totalOutgoing++;
            else totalIncoming++;

            if (!convMsgs.TryGetValue(canonical, out var list))
            {
                list = new List<(bool, long, string?, string?)>();
                convMsgs[canonical] = list;
            }
            list.Add((m.FromMe, m.Timestamp, m.Text, m.CustomerName));
        }

        var responseMinutes = new List<double>();
        var staffRepliesCount = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        foreach (var kv in convMsgs)
        {
            kv.Value.Sort((a, b) => a.Ts.CompareTo(b.Ts));
            long? pendingIncomingTs = null;
            foreach (var msg in kv.Value)
            {
                if (!msg.FromMe)
                {
                    if (!pendingIncomingTs.HasValue)
                        pendingIncomingTs = msg.Ts;
                }
                else if (!WhatsAppSecretHelper.IsLikelyAutoGreeting(msg.Text))
                {
                    if (pendingIncomingTs.HasValue)
                    {
                        var diffMin = (msg.Ts - pendingIncomingTs.Value) / 60000.0;
                        if (diffMin >= 0 && diffMin <= 1440)
                            responseMinutes.Add(diffMin);
                        pendingIncomingTs = null;
                    }

                    var staffName = msg.Sender?.Trim();
                    if (!string.IsNullOrEmpty(staffName) &&
                        !staffName.Equals("Sportive Sports Wear", StringComparison.OrdinalIgnoreCase) &&
                        !staffName.Equals("Store", StringComparison.OrdinalIgnoreCase))
                    {
                        staffRepliesCount[staffName] = staffRepliesCount.GetValueOrDefault(staffName) + 1;
                    }
                }
            }
        }

        double? avgFirstResponseMinutes = responseMinutes.Count > 0
            ? Math.Round(responseMinutes.Average(), 1)
            : null;

        // Status breakdown across active conversations in the period (and global notes)
        var statusBreakdown = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
        {
            ["new"] = 0,
            ["waiting_customer"] = 0,
            ["ordered"] = 0,
            ["resolved"] = 0,
            ["untagged"] = 0
        };
        var staffAssigned = new Dictionary<string, (int Assigned, int Ordered)>(StringComparer.OrdinalIgnoreCase);

        foreach (var phoneKey in convMsgs.Keys)
        {
            if (metaByPhone.TryGetValue(phoneKey, out var meta))
            {
                var st = meta.StatusTag?.Trim().ToLowerInvariant();
                if (!string.IsNullOrEmpty(st) && statusBreakdown.ContainsKey(st))
                    statusBreakdown[st]++;
                else
                    statusBreakdown["untagged"]++;

                if (!string.IsNullOrWhiteSpace(meta.AssignedToName))
                {
                    var sn = meta.AssignedToName.Trim();
                    var cur = staffAssigned.GetValueOrDefault(sn);
                    staffAssigned[sn] = (cur.Assigned + 1, cur.Ordered + (st == "ordered" || st == "resolved" ? 1 : 0));
                }
            }
            else
            {
                statusBreakdown["untagged"]++;
            }
        }

        // Chat-to-Order conversion: customers who chatted in this period AND placed a valid order in the period
        var allPhoneHashes = new HashSet<string>();
        foreach (var pk in convMsgs.Keys)
        {
            var (pHashes, _, _, _) = GenerateSearchHashes(pk);
            foreach (var h in pHashes) allPhoneHashes.Add(h);
        }

        var matchedCustomerIds = new HashSet<int>();
        foreach (var chunk in allPhoneHashes.Chunk(500))
        {
            var list = chunk.ToList();
            var ids = await _db.Customers
                .AsNoTracking()
                .Where(c => c.PhoneHash != null && list.Contains(c.PhoneHash))
                .Select(c => c.Id)
                .ToListAsync();
            foreach (var cid in ids) matchedCustomerIds.Add(cid);
        }

        int convertedChatsCount = 0;
        int convertedOrdersCount = 0;
        decimal convertedRevenue = 0m;
        if (matchedCustomerIds.Count > 0)
        {
            var convertedOrders = await _db.Orders
                .AsNoTracking()
                .Where(o => matchedCustomerIds.Contains(o.CustomerId)
                    && o.CreatedAt >= cutoffUtc
                    && o.Status != OrderStatus.Cancelled
                    && o.Status != OrderStatus.Returned)
                .Select(o => new { o.CustomerId, o.TotalAmount })
                .ToListAsync();

            convertedOrdersCount = convertedOrders.Count;
            convertedChatsCount = convertedOrders.Select(o => o.CustomerId).Distinct().Count();
            convertedRevenue = convertedOrders.Sum(o => o.TotalAmount);
        }

        int activeConversations = convMsgs.Count;
        double conversionRatePct = activeConversations > 0
            ? Math.Round((convertedChatsCount * 100.0) / activeConversations, 1)
            : 0;

        var allStaffNames = new HashSet<string>(staffRepliesCount.Keys, StringComparer.OrdinalIgnoreCase);
        foreach (var k in staffAssigned.Keys) allStaffNames.Add(k);

        var staffLeaderboard = allStaffNames
            .Select(name =>
            {
                var asg = staffAssigned.GetValueOrDefault(name);
                return new
                {
                    staffName = name,
                    repliedMessages = staffRepliesCount.GetValueOrDefault(name),
                    assignedChats = asg.Assigned,
                    orderedChats = asg.Ordered
                };
            })
            .OrderByDescending(x => x.repliedMessages)
            .ThenByDescending(x => x.assignedChats)
            .Take(15)
            .ToList();

        return Ok(new
        {
            days = periodDays,
            activeConversations,
            totalIncomingMessages = totalIncoming,
            totalOutgoingMessages = totalOutgoing,
            avgFirstResponseMinutes,
            responseSamplesCount = responseMinutes.Count,
            convertedChatsCount,
            convertedOrdersCount,
            convertedRevenue,
            conversionRatePct,
            statusBreakdown,
            staffLeaderboard
        });
    }

    [HttpPost("migrate-media-to-cloudinary")]
    [RequirePermission(GatewayAdminModules)]
    public async Task<IActionResult> MigrateGatewayMediaToCloudinary([FromQuery] int limit = 100)
    {
        await EnsureSchemaAndIndexesAsync();
        var takeLimit = Math.Clamp(limit, 1, 250);
        var gwBase = await WhatsAppSecretHelper.ResolveGatewayUrlAsync(_db, _config, "store");

        var candidates = await _db.WhatsAppMessages
            .Where(m => m.MediaUrl != null && m.MediaUrl != ""
                && !m.MediaUrl.Contains("res.cloudinary.com")
                && !m.MediaUrl.StartsWith("data:"))
            .OrderByDescending(m => m.Timestamp)
            .Take(takeLimit)
            .ToListAsync();

        int migrated = 0;
        int missing = 0;
        int failed = 0;

        foreach (var msg in candidates)
        {
            var absUrl = WhatsAppSecretHelper.ResolveAbsoluteMediaUrl(msg.MediaUrl, gwBase);
            var (ok, statusCode, cloudUrl) = await WhatsAppSecretHelper.PersistGatewayMediaToCloudinaryAsync(
                _httpFactory, _imageService, absUrl, msg.MediaType, msg.FileName, _logger);

            if (ok && !string.IsNullOrWhiteSpace(cloudUrl))
            {
                msg.MediaUrl = cloudUrl;
                migrated++;
            }
            else if (statusCode == 404 || statusCode == 410)
            {
                missing++;
            }
            else
            {
                failed++;
            }
        }

        if (migrated > 0)
            await _db.SaveChangesAsync();

        return Ok(new
        {
            success = true,
            scanned = candidates.Count,
            migrated,
            missing404 = missing,
            failed
        });
    }

    private async Task<IActionResult> ForwardGatewayPostAsync(string url, string session, string secret, object body, int timeoutSeconds)
    {
        try
        {
            var client = _httpFactory.CreateClient();
            client.Timeout = TimeSpan.FromSeconds(timeoutSeconds);
            using var req = new HttpRequestMessage(HttpMethod.Post, url);
            req.Headers.Add("x-session-id", session);
            req.Headers.Add("x-whatsapp-secret", secret);
            req.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

            var resp = await client.SendAsync(req);
            var content = await resp.Content.ReadAsStringAsync();
            return new ContentResult
            {
                StatusCode = (int)resp.StatusCode,
                Content = content,
                ContentType = "application/json"
            };
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Gateway POST failed for {Url}", url);
            return StatusCode(503, new { success = false, reachable = false, error = "تعذر الوصول إلى بوابة الواتساب على Railway حالياً." });
        }
    }

    public static async Task SyncChatStatusForCustomerAsync(AppDbContext db, int customerId, string statusTag, string updatedBy = "System")
    {
        if (customerId <= 0 || string.IsNullOrWhiteSpace(statusTag)) return;

        var phone = await db.Customers
            .AsNoTracking()
            .Where(c => c.Id == customerId)
            .Select(c => c.Phone)
            .FirstOrDefaultAsync();

        var (_, _, localPhone, _) = GenerateSearchHashes(phone ?? string.Empty);
        if (string.IsNullOrEmpty(localPhone)) return;

        var conn = db.Database.GetDbConnection();
        if (conn.State != ConnectionState.Open)
            await conn.OpenAsync();

        using var checkCmd = conn.CreateCommand();
        checkCmd.CommandText = "SELECT COUNT(*) FROM WhatsAppMessages WHERE PhoneKey = @p OR PhoneKey = @p20";
        var cp1 = checkCmd.CreateParameter(); cp1.ParameterName = "@p"; cp1.Value = localPhone; checkCmd.Parameters.Add(cp1);
        var cp2 = checkCmd.CreateParameter(); cp2.ParameterName = "@p20"; cp2.Value = "2" + localPhone; checkCmd.Parameters.Add(cp2);
        var hasMessages = Convert.ToInt64(await checkCmd.ExecuteScalarAsync()) > 0;
        if (!hasMessages) return;

        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            INSERT INTO WhatsAppChatNotes (PhoneKey, StatusTag, UpdatedBy, UpdatedAt)
            VALUES (@p, @st, @ub, UTC_TIMESTAMP())
            ON DUPLICATE KEY UPDATE
                StatusTag = @st,
                UpdatedBy = @ub,
                UpdatedAt = UTC_TIMESTAMP();";
        var p1 = cmd.CreateParameter(); p1.ParameterName = "@p"; p1.Value = localPhone; cmd.Parameters.Add(p1);
        var p2 = cmd.CreateParameter(); p2.ParameterName = "@st"; p2.Value = statusTag; cmd.Parameters.Add(p2);
        var p3 = cmd.CreateParameter(); p3.ParameterName = "@ub"; p3.Value = updatedBy; cmd.Parameters.Add(p3);
        await cmd.ExecuteNonQueryAsync();
    }
}
