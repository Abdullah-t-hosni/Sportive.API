using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Sportive.API.Models;

public class PushSubscription
{
    [Key]
    public int Id { get; set; }

    [Required]
    public string UserId { get; set; } = string.Empty;

    [Required]
    public string Endpoint { get; set; } = string.Empty;

    [Required]
    public string P256dh { get; set; } = string.Empty;

    [Required]
    public string Auth { get; set; } = string.Empty;

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? LastUsedAt { get; set; }

    // Per-device identity & independent notification control
    [MaxLength(100)]
    public string? DeviceId { get; set; }

    [MaxLength(160)]
    public string? DeviceName { get; set; }

    [MaxLength(32)]
    public string? DeviceType { get; set; } // "mobile" | "tablet" | "desktop"

    [MaxLength(64)]
    public string? Platform { get; set; }   // "Android" | "iOS" | "Windows" | "macOS" | "Linux"

    [MaxLength(64)]
    public string? Browser { get; set; }    // "Chrome" | "Safari" | "Edge" | "Firefox" | "Opera"

    [MaxLength(512)]
    public string? UserAgent { get; set; }

    /// <summary>Independent per-device ON/OFF switch (defaults to true so legacy rows keep working).</summary>
    public bool IsEnabled { get; set; } = true;

    /// <summary>Optional per-device JSON array of enabled notification types (null => inherits user preferences).</summary>
    public string? NotificationPreferences { get; set; }

    /// <summary>Timestamp of last confirmed WebPush delivery to this exact device.</summary>
    public DateTime? LastDeliveredAt { get; set; }

    /// <summary>Last WebPush delivery error for this device (cleared on next successful delivery).</summary>
    [MaxLength(500)]
    public string? LastError { get; set; }
}
