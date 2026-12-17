using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Sportive.API.Services;

namespace Sportive.API.Utils;

public static class EditNotificationHelper
{
    public static async Task TryNotifyAsync(
        HttpContext? httpContext,
        ClaimsPrincipal? user,
        string titleAr,
        string titleEn,
        string actionDescAr,
        string actionDescEn,
        int? entityId = null,
        string? link = null)
    {
        try
        {
            var notifySvc = httpContext?.RequestServices.GetService<INotificationService>();
            if (notifySvc == null) return;

            var actorId = user?.FindFirstValue(ClaimTypes.NameIdentifier);
            var actor = user?.FindFirstValue(ClaimTypes.Name);
            if (string.IsNullOrWhiteSpace(actor)) actor = "موظف";

            var msgAr = $"قام {actor} بـ {actionDescAr}.";
            var msgEn = $"{actor} {actionDescEn}.";

            await notifySvc.SendAsync(null, titleAr, titleEn, msgAr, msgEn, type: "Edit", orderId: entityId, link: link, excludeUserId: actorId);
        }
        catch
        {
            // Non-critical: never fail the primary edit operation
        }
    }
}
