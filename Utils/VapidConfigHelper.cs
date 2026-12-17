using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Sportive.API.Controllers;
using Sportive.API.Data;
using Sportive.API.Models;
using WebPush;

namespace Sportive.API.Utils;

public sealed record ResolvedVapidConfig(
    string Subject,
    string PublicKey,
    string PrivateKey,
    string Source
);

/// <summary>
/// Resolves Web Push VAPID keys from environment/configuration first,
/// and automatically generates & persists a valid per-tenant ECDSA P-256 keypair in StoreSettings
/// when environment variables are absent or left as unreplaced placeholders.
/// </summary>
public static class VapidConfigHelper
{
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> _dbLocks = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> _pushSubSchemaLocks = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, bool> _ensuredColumnDbs = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, bool> _ensuredPushSubDbs = new(StringComparer.OrdinalIgnoreCase);

    private static async Task<bool> VerifyColumnsExistAsync(AppDbContext db, string tableName, params string[] requiredColumns)
    {
        if (!db.Database.IsRelational()) return true;
        try
        {
            var conn = db.Database.GetDbConnection();
            var shouldClose = conn.State != System.Data.ConnectionState.Open;
            if (shouldClose) await conn.OpenAsync();
            try
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT COLUMN_NAME FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_SCHEMA = DATABASE() AND LOWER(TABLE_NAME) = LOWER(@tbl);";
                var p = cmd.CreateParameter();
                p.ParameterName = "@tbl";
                p.Value = tableName;
                cmd.Parameters.Add(p);

                var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                using var reader = await cmd.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                {
                    found.Add(reader.GetString(0));
                }

                return requiredColumns.All(c => found.Contains(c));
            }
            finally
            {
                if (shouldClose) await conn.CloseAsync();
            }
        }
        catch
        {
            return false;
        }
    }

    public static string? CleanConfigValue(string? val, string placeholder)
    {
        if (string.IsNullOrWhiteSpace(val)) return null;
        var trimmed = val.Trim().Trim('"', '\'');
        if (string.IsNullOrWhiteSpace(trimmed)) return null;
        if (trimmed == placeholder || (trimmed.StartsWith("${") && trimmed.EndsWith("}"))) return null;
        return trimmed;
    }

    public static string NormalizeSubject(string? rawSubject)
    {
        var subject = CleanConfigValue(rawSubject, "${VAPID_SUBJECT}") ?? "mailto:support@raakiza.com";
        if (!subject.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase) &&
            !subject.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            subject = $"mailto:{subject}";
        }
        return subject;
    }

    private static string ResolveDbKey(AppDbContext db, string? tenantKey)
    {
        if (!string.IsNullOrWhiteSpace(tenantKey)) return tenantKey.Trim();
        try
        {
            if (db.Database.IsRelational())
            {
                var dbName = db.Database.GetDbConnection().Database;
                if (!string.IsNullOrWhiteSpace(dbName)) return dbName;
            }
        }
        catch { }
        return "default";
    }

    private static async Task ExecuteSchemaStatementsSafelyAsync(AppDbContext db, IEnumerable<string> statements)
    {
        if (!db.Database.IsRelational()) return;
        foreach (var sql in statements)
        {
            try
            {
                await db.Database.ExecuteSqlRawAsync(sql);
            }
            catch
            {
                // Ignore duplicate column / already-exists errors
            }
        }
    }

    private static async Task<string> ResolveStoreTableNameAsync(AppDbContext db)
    {
        if (!db.Database.IsRelational()) return "StoreInfo";
        try
        {
            var conn = db.Database.GetDbConnection();
            var shouldClose = conn.State != System.Data.ConnectionState.Open;
            if (shouldClose) await conn.OpenAsync();
            try
            {
                using var tblCmd = conn.CreateCommand();
                tblCmd.CommandText = "SELECT TABLE_NAME FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_SCHEMA = DATABASE() AND LOWER(TABLE_NAME) IN ('storeinfo', 'storesettings') LIMIT 1;";
                var foundName = await tblCmd.ExecuteScalarAsync() as string;
                if (!string.IsNullOrWhiteSpace(foundName)) return foundName;
            }
            finally
            {
                if (shouldClose) await conn.CloseAsync();
            }
        }
        catch { }
        return "StoreInfo";
    }

    private static async Task EnsureVapidColumnsExistAsync(AppDbContext db, string dbKey)
    {
        if (!db.Database.IsRelational()) return;
        if (_ensuredColumnDbs.ContainsKey(dbKey)) return;

        var tableName = await ResolveStoreTableNameAsync(db);
        await ExecuteSchemaStatementsSafelyAsync(db, new[]
        {
            $"ALTER TABLE `{tableName}` ADD COLUMN `VapidPublicKey` TEXT NULL;",
            $"ALTER TABLE `{tableName}` ADD COLUMN `VapidPrivateKey` TEXT NULL;"
        });

        if (await VerifyColumnsExistAsync(db, tableName, "VapidPublicKey", "VapidPrivateKey"))
        {
            _ensuredColumnDbs[dbKey] = true;
        }
    }

    public static async Task EnsurePushSubscriptionSchemaAsync(AppDbContext db, string? tenantKey = null)
    {
        if (!db.Database.IsRelational()) return;
        var dbKey = ResolveDbKey(db, tenantKey);
        if (_ensuredPushSubDbs.ContainsKey(dbKey)) return;

        var gate = _pushSubSchemaLocks.GetOrAdd(dbKey, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync();
        try
        {
            if (_ensuredPushSubDbs.ContainsKey(dbKey)) return;

            await ExecuteSchemaStatementsSafelyAsync(db, new[]
            {
                @"CREATE TABLE IF NOT EXISTS `PushSubscriptions` (
                    `Id` INT NOT NULL AUTO_INCREMENT,
                    `UserId` LONGTEXT NOT NULL,
                    `Endpoint` LONGTEXT NOT NULL,
                    `P256dh` LONGTEXT NOT NULL,
                    `Auth` LONGTEXT NOT NULL,
                    `CreatedAt` DATETIME(6) NOT NULL,
                    `LastUsedAt` DATETIME(6) NULL,
                    `DeviceId` VARCHAR(100) NULL,
                    `DeviceName` VARCHAR(160) NULL,
                    `DeviceType` VARCHAR(32) NULL,
                    `Platform` VARCHAR(64) NULL,
                    `Browser` VARCHAR(64) NULL,
                    `UserAgent` VARCHAR(512) NULL,
                    `IsEnabled` TINYINT(1) NOT NULL DEFAULT 1,
                    `NotificationPreferences` LONGTEXT NULL,
                    `LastDeliveredAt` DATETIME(6) NULL,
                    `LastError` VARCHAR(500) NULL,
                    PRIMARY KEY (`Id`)
                ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;",
                "ALTER TABLE `PushSubscriptions` ADD COLUMN `DeviceId` VARCHAR(100) NULL;",
                "ALTER TABLE `pushsubscriptions` ADD COLUMN `DeviceId` VARCHAR(100) NULL;",
                "ALTER TABLE `PushSubscriptions` ADD COLUMN `DeviceName` VARCHAR(160) NULL;",
                "ALTER TABLE `pushsubscriptions` ADD COLUMN `DeviceName` VARCHAR(160) NULL;",
                "ALTER TABLE `PushSubscriptions` ADD COLUMN `DeviceType` VARCHAR(32) NULL;",
                "ALTER TABLE `pushsubscriptions` ADD COLUMN `DeviceType` VARCHAR(32) NULL;",
                "ALTER TABLE `PushSubscriptions` ADD COLUMN `Platform` VARCHAR(64) NULL;",
                "ALTER TABLE `pushsubscriptions` ADD COLUMN `Platform` VARCHAR(64) NULL;",
                "ALTER TABLE `PushSubscriptions` ADD COLUMN `Browser` VARCHAR(64) NULL;",
                "ALTER TABLE `pushsubscriptions` ADD COLUMN `Browser` VARCHAR(64) NULL;",
                "ALTER TABLE `PushSubscriptions` ADD COLUMN `UserAgent` VARCHAR(512) NULL;",
                "ALTER TABLE `pushsubscriptions` ADD COLUMN `UserAgent` VARCHAR(512) NULL;",
                "ALTER TABLE `PushSubscriptions` ADD COLUMN `IsEnabled` TINYINT(1) NOT NULL DEFAULT 1;",
                "ALTER TABLE `pushsubscriptions` ADD COLUMN `IsEnabled` TINYINT(1) NOT NULL DEFAULT 1;",
                "ALTER TABLE `PushSubscriptions` ADD COLUMN `NotificationPreferences` LONGTEXT NULL;",
                "ALTER TABLE `pushsubscriptions` ADD COLUMN `NotificationPreferences` LONGTEXT NULL;",
                "ALTER TABLE `PushSubscriptions` ADD COLUMN `LastDeliveredAt` DATETIME(6) NULL;",
                "ALTER TABLE `pushsubscriptions` ADD COLUMN `LastDeliveredAt` DATETIME(6) NULL;",
                "ALTER TABLE `PushSubscriptions` ADD COLUMN `LastError` VARCHAR(500) NULL;",
                "ALTER TABLE `pushsubscriptions` ADD COLUMN `LastError` VARCHAR(500) NULL;"
            });

            if (await VerifyColumnsExistAsync(db, "PushSubscriptions", "DeviceId", "DeviceName", "DeviceType", "IsEnabled", "NotificationPreferences", "LastDeliveredAt", "LastError"))
            {
                _ensuredPushSubDbs[dbKey] = true;
            }
        }
        finally
        {
            gate.Release();
        }
    }

    public static (string DeviceName, string DeviceType, string Platform, string Browser) ParseUserAgentDeviceInfo(string? userAgent)
    {
        var ua = userAgent ?? string.Empty;

        string platform;
        string deviceType;
        if (ua.Contains("iPad", StringComparison.OrdinalIgnoreCase) ||
            (ua.Contains("Android", StringComparison.OrdinalIgnoreCase) && !ua.Contains("Mobile", StringComparison.OrdinalIgnoreCase)))
        {
            deviceType = "tablet";
            platform = ua.Contains("iPad", StringComparison.OrdinalIgnoreCase) ? "iPadOS" : "Android";
        }
        else if (ua.Contains("iPhone", StringComparison.OrdinalIgnoreCase) || ua.Contains("iPod", StringComparison.OrdinalIgnoreCase))
        {
            deviceType = "mobile";
            platform = "iOS";
        }
        else if (ua.Contains("Android", StringComparison.OrdinalIgnoreCase))
        {
            deviceType = "mobile";
            platform = "Android";
        }
        else if (ua.Contains("Windows", StringComparison.OrdinalIgnoreCase))
        {
            deviceType = "desktop";
            platform = "Windows";
        }
        else if (ua.Contains("Macintosh", StringComparison.OrdinalIgnoreCase) || ua.Contains("Mac OS X", StringComparison.OrdinalIgnoreCase))
        {
            deviceType = "desktop";
            platform = "macOS";
        }
        else if (ua.Contains("Linux", StringComparison.OrdinalIgnoreCase))
        {
            deviceType = "desktop";
            platform = "Linux";
        }
        else
        {
            deviceType = "desktop";
            platform = "Unknown";
        }

        string browser;
        if (ua.Contains("Edg/", StringComparison.OrdinalIgnoreCase) || ua.Contains("EdgA/", StringComparison.OrdinalIgnoreCase) || ua.Contains("EdgiOS/", StringComparison.OrdinalIgnoreCase))
            browser = "Edge";
        else if (ua.Contains("OPR/", StringComparison.OrdinalIgnoreCase) || ua.Contains("Opera", StringComparison.OrdinalIgnoreCase))
            browser = "Opera";
        else if (ua.Contains("Firefox/", StringComparison.OrdinalIgnoreCase) || ua.Contains("FxiOS/", StringComparison.OrdinalIgnoreCase))
            browser = "Firefox";
        else if (ua.Contains("CriOS/", StringComparison.OrdinalIgnoreCase) || (ua.Contains("Chrome/", StringComparison.OrdinalIgnoreCase) && !ua.Contains("Chromium", StringComparison.OrdinalIgnoreCase)))
            browser = "Chrome";
        else if (ua.Contains("Safari/", StringComparison.OrdinalIgnoreCase))
            browser = "Safari";
        else
            browser = "Browser";

        var deviceName = platform == "Unknown" ? browser : $"{browser} • {platform}";
        return (deviceName, deviceType, platform, browser);
    }

    private static bool AreValidVapidKeys(string? publicKey, string? privateKey)
    {
        if (string.IsNullOrWhiteSpace(publicKey) || string.IsNullOrWhiteSpace(privateKey))
            return false;
        try
        {
            VapidHelper.ValidatePublicKey(publicKey);
            VapidHelper.ValidatePrivateKey(privateKey);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static async Task<ResolvedVapidConfig?> ResolveOrGenerateAsync(
        AppDbContext db,
        IConfiguration config,
        string? tenantKey = null,
        bool autoGenerateIfMissing = true)
    {
        var subject = NormalizeSubject(
            CleanConfigValue(Environment.GetEnvironmentVariable("VAPID_SUBJECT"), "${VAPID_SUBJECT}")
            ?? CleanConfigValue(config["Vapid:Subject"], "${VAPID_SUBJECT}")
        );

        var envPublic = CleanConfigValue(Environment.GetEnvironmentVariable("VAPID_PUBLIC_KEY"), "${VAPID_PUBLIC_KEY}")
            ?? CleanConfigValue(config["Vapid:PublicKey"], "${VAPID_PUBLIC_KEY}");
        var envPrivate = CleanConfigValue(Environment.GetEnvironmentVariable("VAPID_PRIVATE_KEY"), "${VAPID_PRIVATE_KEY}")
            ?? CleanConfigValue(config["Vapid:PrivateKey"], "${VAPID_PRIVATE_KEY}");

        if (!string.IsNullOrEmpty(envPublic) && !string.IsNullOrEmpty(envPrivate))
        {
            return new ResolvedVapidConfig(subject, envPublic, envPrivate, "env");
        }

        if (!autoGenerateIfMissing)
            return null;

        var dbKey = ResolveDbKey(db, tenantKey);
        var gate = _dbLocks.GetOrAdd(dbKey, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync();
        try
        {
            await EnsureVapidColumnsExistAsync(db, dbKey);

            string? dbPub = null;
            string? dbPriv = null;
            var hasRow = false;
            var tableName = await ResolveStoreTableNameAsync(db);

            if (db.Database.IsRelational())
            {
                var conn = db.Database.GetDbConnection();
                var shouldClose = conn.State != System.Data.ConnectionState.Open;
                if (shouldClose) await conn.OpenAsync();
                try
                {
                    using var selCmd = conn.CreateCommand();
                    selCmd.CommandText = $"SELECT `VapidPublicKey`, `VapidPrivateKey` FROM `{tableName}` WHERE `StoreConfigId` = 1 LIMIT 1;";
                    using var reader = await selCmd.ExecuteReaderAsync();
                    if (await reader.ReadAsync())
                    {
                        hasRow = true;
                        dbPub = reader.IsDBNull(0) ? null : reader.GetString(0);
                        dbPriv = reader.IsDBNull(1) ? null : reader.GetString(1);
                    }
                }
                finally
                {
                    if (shouldClose) await conn.CloseAsync();
                }
            }

            if (hasRow && AreValidVapidKeys(dbPub, dbPriv))
            {
                return new ResolvedVapidConfig(subject, dbPub!.Trim(), dbPriv!.Trim(), "db");
            }

            var generated = VapidHelper.GenerateVapidKeys();
            if (hasRow && db.Database.IsRelational())
            {
                var conn = db.Database.GetDbConnection();
                var shouldClose = conn.State != System.Data.ConnectionState.Open;
                if (shouldClose) await conn.OpenAsync();
                try
                {
                    using var updCmd = conn.CreateCommand();
                    updCmd.CommandText = $"UPDATE `{tableName}` SET `VapidPublicKey` = @pub, `VapidPrivateKey` = @priv WHERE `StoreConfigId` = 1;";
                    var pPub = updCmd.CreateParameter();
                    pPub.ParameterName = "@pub";
                    pPub.Value = generated.PublicKey;
                    updCmd.Parameters.Add(pPub);

                    var pPriv = updCmd.CreateParameter();
                    pPriv.ParameterName = "@priv";
                    pPriv.Value = generated.PrivateKey;
                    updCmd.Parameters.Add(pPriv);

                    await updCmd.ExecuteNonQueryAsync();
                }
                finally
                {
                    if (shouldClose) await conn.CloseAsync();
                }
            }
            else if (!hasRow)
            {
                var info = new StoreInfo { StoreConfigId = 1 };
                db.StoreInfo.Add(info);
                await db.SaveChangesAsync();

                if (db.Database.IsRelational())
                {
                    var conn = db.Database.GetDbConnection();
                    var shouldClose = conn.State != System.Data.ConnectionState.Open;
                    if (shouldClose) await conn.OpenAsync();
                    try
                    {
                        using var updCmd = conn.CreateCommand();
                        updCmd.CommandText = $"UPDATE `{tableName}` SET `VapidPublicKey` = @pub, `VapidPrivateKey` = @priv WHERE `StoreConfigId` = 1;";
                        var pPub = updCmd.CreateParameter();
                        pPub.ParameterName = "@pub";
                        pPub.Value = generated.PublicKey;
                        updCmd.Parameters.Add(pPub);

                        var pPriv = updCmd.CreateParameter();
                        pPriv.ParameterName = "@priv";
                        pPriv.Value = generated.PrivateKey;
                        updCmd.Parameters.Add(pPriv);

                        await updCmd.ExecuteNonQueryAsync();
                    }
                    finally
                    {
                        if (shouldClose) await conn.CloseAsync();
                    }
                }
            }

            return new ResolvedVapidConfig(subject, generated.PublicKey, generated.PrivateKey, "db-generated");
        }
        finally
        {
            gate.Release();
        }
    }

    public static Dictionary<string, object> BuildHighUrgencyPushOptions(ResolvedVapidConfig vapid, int ttlSeconds = 86400)
    {
        return new Dictionary<string, object>
        {
            ["vapidDetails"] = new VapidDetails(vapid.Subject, vapid.PublicKey, vapid.PrivateKey),
            ["TTL"] = ttlSeconds,
            ["headers"] = new Dictionary<string, object>
            {
                ["Urgency"] = "high"
            }
        };
    }

    public static bool IsPermanentSubscriptionFailure(WebPushException ex)
    {
        if (ex.StatusCode == System.Net.HttpStatusCode.Gone ||
            ex.StatusCode == System.Net.HttpStatusCode.NotFound ||
            ex.StatusCode == System.Net.HttpStatusCode.Forbidden)
        {
            return true;
        }

        if (ex.StatusCode == System.Net.HttpStatusCode.BadRequest ||
            ex.StatusCode == System.Net.HttpStatusCode.Unauthorized)
        {
            var msg = ex.Message ?? string.Empty;
            if (msg.Contains("VapidPkHashMismatch", StringComparison.OrdinalIgnoreCase) ||
                msg.Contains("vapid", StringComparison.OrdinalIgnoreCase) ||
                msg.Contains("unsubscribed", StringComparison.OrdinalIgnoreCase) ||
                msg.Contains("expired", StringComparison.OrdinalIgnoreCase) ||
                msg.Contains("NotRegistered", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
