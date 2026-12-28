using System;
using System.Collections.Concurrent;
using System.Data;
using System.Data.Common;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Sportive.API.Data;
using Sportive.API.Models;
using Sportive.API.Services;

namespace Sportive.API.Controllers;

[ApiController]
[Route("api/whatsapp/session")]
public class WhatsAppSessionController : ControllerBase
{
    private readonly AppDbContext _db;
    private readonly IConfiguration _config;
    private readonly ILogger<WhatsAppSessionController> _logger;
    private static readonly Regex ValidKeyRegex = new(@"^[a-z0-9_-]{1,50}$", RegexOptions.Compiled);
    private static readonly ConcurrentDictionary<string, string> LastSavedPayloadHashes = new();
    private static volatile bool _schemaEnsured = false;

    public WhatsAppSessionController(AppDbContext db, IConfiguration config, ILogger<WhatsAppSessionController> logger)
    {
        _db = db;
        _config = config;
        _logger = logger;
    }

    private async Task<bool> IsAuthorizedRequestAsync()
    {
        if (WhatsAppSecretHelper.HasValidGatewaySecret(Request, _config))
            return true;

        return await WhatsAppSecretHelper.IsAuthorizedStaffAsync(
            HttpContext,
            ModuleKeys.Settings,
            ModuleKeys.OnlineWhatsapp,
            ModuleKeys.OnlineStore,
            ModuleKeys.Pos);
    }

    private static bool TryNormalizeKey(string? rawKey, out string cleanKey)
    {
        cleanKey = (rawKey ?? "pos").Trim().ToLowerInvariant();
        return ValidKeyRegex.IsMatch(cleanKey);
    }

    private async Task EnsureSessionTableAsync(DbConnection conn)
    {
        if (_schemaEnsured) return;
        try
        {
            using var createCmd = conn.CreateCommand();
            createCmd.CommandText = @"
                CREATE TABLE IF NOT EXISTS WhatsAppSessions (
                    SessionKey VARCHAR(100) NOT NULL PRIMARY KEY,
                    Data LONGTEXT NULL,
                    LidMap LONGTEXT NULL,
                    UpdatedAt DATETIME NOT NULL DEFAULT CURRENT_TIMESTAMP
                );";
            await createCmd.ExecuteNonQueryAsync();

            try
            {
                using var alterCmd = conn.CreateCommand();
                alterCmd.CommandText = "ALTER TABLE WhatsAppSessions MODIFY COLUMN Data LONGTEXT NULL, MODIFY COLUMN LidMap LONGTEXT NULL;";
                await alterCmd.ExecuteNonQueryAsync();
            }
            catch { }

            _schemaEnsured = true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not auto-verify WhatsAppSessions table schema.");
        }
    }

    public class SaveSessionRequest
    {
        public string? Data { get; set; }
        public string? LidMap { get; set; }
    }

    /// <summary>
    /// GET /api/whatsapp/session/{key}
    /// Retrieves saved Baileys session data and LID map from MySQL database
    /// </summary>
    [HttpGet("{key}")]
    public async Task<IActionResult> GetSession(string key)
    {
        if (!await IsAuthorizedRequestAsync())
            return Unauthorized(new { error = "Unauthorized session access" });
        if (!TryNormalizeKey(key, out var cleanKey))
            return BadRequest(new { error = "Invalid session key" });

        try
        {
            var conn = _db.Database.GetDbConnection();
            if (conn.State != ConnectionState.Open)
            {
                await conn.OpenAsync();
            }
            await EnsureSessionTableAsync(conn);

            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT SessionKey, Data, LidMap, UpdatedAt FROM WhatsAppSessions WHERE SessionKey = @key LIMIT 1";

            var param = cmd.CreateParameter();
            param.ParameterName = "@key";
            param.Value = cleanKey;
            cmd.Parameters.Add(param);

            using var reader = await cmd.ExecuteReaderAsync();
            if (await reader.ReadAsync())
            {
                var data = reader.IsDBNull(1) ? null : reader.GetString(1);
                var lidMap = reader.IsDBNull(2) ? null : reader.GetString(2);
                var updatedAt = reader.IsDBNull(3) ? (DateTime?)null : reader.GetDateTime(3);

                return Ok(new
                {
                    success = true,
                    key = cleanKey,
                    data,
                    lidMap,
                    updatedAt
                });
            }

            return Ok(new
            {
                success = false,
                key = cleanKey,
                message = "No saved session found for this key"
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to retrieve WhatsApp session for key {Key}", key);
            return StatusCode(500, new { error = "Database error retrieving session", details = ex.Message });
        }
    }

    /// <summary>
    /// POST /api/whatsapp/session/{key}
    /// Saves or updates Baileys session data and LID map into MySQL database
    /// </summary>
    [HttpPost("{key}")]
    public async Task<IActionResult> SaveSession(string key, [FromBody] SaveSessionRequest request)
    {
        if (!await IsAuthorizedRequestAsync())
            return Unauthorized(new { error = "Unauthorized session update" });
        if (!TryNormalizeKey(key, out var cleanKey))
            return BadRequest(new { error = "Invalid session key" });

        try
        {
            if (string.IsNullOrWhiteSpace(request?.Data) && string.IsNullOrWhiteSpace(request?.LidMap))
            {
                return BadRequest(new { error = "Payload cannot be empty" });
            }

            // Skip redundant Hostinger MySQL writes (which incur Railway Public Egress) if payload is identical
            var hashInput = (request.Data ?? string.Empty) + "|" + (request.LidMap ?? string.Empty);
            var payloadHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(hashInput)));
            if (LastSavedPayloadHashes.TryGetValue(cleanKey, out var prevHash) && prevHash == payloadHash)
            {
                return Ok(new { success = true, key = cleanKey, skipped = true, message = "Session unchanged" });
            }

            var conn = _db.Database.GetDbConnection();
            if (conn.State != ConnectionState.Open)
            {
                await conn.OpenAsync();
            }
            await EnsureSessionTableAsync(conn);

            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                INSERT INTO WhatsAppSessions (SessionKey, Data, LidMap, UpdatedAt)
                VALUES (@key, @data, @lidMap, UTC_TIMESTAMP())
                ON DUPLICATE KEY UPDATE
                    Data = COALESCE(@data, Data),
                    LidMap = COALESCE(@lidMap, LidMap),
                    UpdatedAt = UTC_TIMESTAMP();";

            var pKey = cmd.CreateParameter();
            pKey.ParameterName = "@key";
            pKey.Value = cleanKey;
            cmd.Parameters.Add(pKey);

            var pData = cmd.CreateParameter();
            pData.ParameterName = "@data";
            pData.Value = (object?)request.Data ?? DBNull.Value;
            cmd.Parameters.Add(pData);

            var pLid = cmd.CreateParameter();
            pLid.ParameterName = "@lidMap";
            pLid.Value = (object?)request.LidMap ?? DBNull.Value;
            cmd.Parameters.Add(pLid);

            await cmd.ExecuteNonQueryAsync();
            LastSavedPayloadHashes[cleanKey] = payloadHash;

            _logger.LogInformation("WhatsApp session saved successfully for key {Key}", cleanKey);
            return Ok(new { success = true, key = cleanKey, message = "Session saved successfully" });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to save WhatsApp session for key {Key}", key);
            return StatusCode(500, new { error = "Database error saving session", details = ex.Message });
        }
    }

    /// <summary>
    /// DELETE /api/whatsapp/session/{key}
    /// Removes session from database on explicit reset / logout
    /// </summary>
    [HttpDelete("{key}")]
    public async Task<IActionResult> DeleteSession(string key)
    {
        if (!await IsAuthorizedRequestAsync())
            return Unauthorized(new { error = "Unauthorized session delete" });
        if (!TryNormalizeKey(key, out var cleanKey))
            return BadRequest(new { error = "Invalid session key" });

        try
        {
            var conn = _db.Database.GetDbConnection();
            if (conn.State != ConnectionState.Open)
            {
                await conn.OpenAsync();
            }

            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM WhatsAppSessions WHERE SessionKey = @key";

            var param = cmd.CreateParameter();
            param.ParameterName = "@key";
            param.Value = cleanKey;
            cmd.Parameters.Add(param);

            await cmd.ExecuteNonQueryAsync();

            _logger.LogInformation("WhatsApp session deleted for key {Key}", cleanKey);
            return Ok(new { success = true, key = cleanKey, message = "Session deleted successfully" });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to delete WhatsApp session for key {Key}", key);
            return StatusCode(500, new { error = "Database error deleting session", details = ex.Message });
        }
    }
}
