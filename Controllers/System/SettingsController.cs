using System.Security.Claims;
using Sportive.API.Attributes;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Sportive.API.Data;
using Sportive.API.Models;
using Sportive.API.Services;
using Sportive.API.Utils;
using Sportive.API.Interfaces;

namespace Sportive.API.Controllers;

[ApiController]
[Route("api/[controller]")]
public class SettingsController : ControllerBase
{
    private readonly AppDbContext _db;
    private readonly ILogger<SettingsController> _logger;
    private readonly TimeService _timeService;
    private readonly IAuditService _audit;
    private readonly MasterDbContext _masterDb;
    private readonly ITenantContext _tenantContext;
    private readonly ICacheService _cache;
    public const string SettingsCacheKey = "StoreSettings_Info";

    public SettingsController(AppDbContext db, ILogger<SettingsController> logger, TimeService timeService, IAuditService audit, MasterDbContext masterDb, ITenantContext tenantContext, ICacheService cache)
    {
        _db = db;
        _logger = logger;
        _timeService = timeService;
        _audit = audit;
        _masterDb = masterDb;
        _tenantContext = tenantContext;
        _cache = cache;
    }

    
    private static bool _bostaColumnsChecked = false;
    private static readonly SemaphoreSlim _schemaLock = new(1, 1);

    private async Task EnsureBostaColumnsExistAsync(bool force = false)
    {
        if (_bostaColumnsChecked && !force) return;
        await _schemaLock.WaitAsync();
        try
        {
            if (_bostaColumnsChecked && !force) return;

            try { await _db.Database.ExecuteSqlRawAsync("ALTER TABLE `StoreSettings` ROW_FORMAT=DYNAMIC;"); } catch { }
            try { await _db.Database.ExecuteSqlRawAsync("ALTER TABLE `storesettings` ROW_FORMAT=DYNAMIC;"); } catch { }

            try
            {
                await _db.Database.ExecuteSqlRawAsync("ALTER TABLE `StoreSettings` ADD `MinOrderPaymentMethods` varchar(500) NULL DEFAULT 'Cash,Vodafone,InstaPay';");
            }
            catch { }

            string[] sqlStatements = new[]
            {
                "ALTER TABLE `StoreSettings` ADD `EnableBostaIntegration` tinyint(1) NOT NULL DEFAULT 0;",
                "ALTER TABLE `StoreSettings` ADD `BostaApiKey` longtext NULL;",
                "ALTER TABLE `StoreSettings` ADD `BostaBusinessId` longtext NULL;",
                "ALTER TABLE `StoreSettings` ADD `BostaPickupCity` longtext NULL;",
                "ALTER TABLE `StoreSettings` ADD `BostaAutoCreateShipment` tinyint(1) NOT NULL DEFAULT 0;",
                "ALTER TABLE `StoreSettings` ADD `BostaUseSandbox` tinyint(1) NOT NULL DEFAULT 0;",
                "ALTER TABLE `Orders` ADD `BostaDeliveryId` longtext NULL;",
                "ALTER TABLE `Orders` ADD `BostaTrackingNumber` longtext NULL;",
                "ALTER TABLE `Orders` ADD `BostaShipmentStatus` longtext NULL;",
                "ALTER TABLE `Orders` ADD `BostaAwbUrl` longtext NULL;",
                "ALTER TABLE `Orders` ADD `ShippingCarrierName` longtext NULL;",
                "ALTER TABLE `Orders` ADD `ShippingTrackingNumber` longtext NULL;",
                "ALTER TABLE `Orders` ADD `ShippingType` longtext NULL;",
                "ALTER TABLE `StoreSettings` ADD `BostaAllowPackageOpen` tinyint(1) NOT NULL DEFAULT 0;",
                "ALTER TABLE `StoreSettings` ADD `FacebookAdAccountId` longtext NULL;",
                "ALTER TABLE `StoreSettings` ADD `RealAdCampaignsJson` longtext NULL;",
                "ALTER TABLE `StoreSettings` ADD `TikTokPixelId` longtext NULL;",
                "ALTER TABLE `StoreSettings` ADD `SnapchatPixelId` longtext NULL;",
                "ALTER TABLE `StoreSettings` ADD `HeaderCustomScript` longtext NULL;",
                "ALTER TABLE `StoreSettings` ADD `Ga4PropertyId` longtext NULL;",
                "ALTER TABLE `StoreSettings` ADD `MinOrderPaymentMethods` varchar(500) NULL DEFAULT 'Cash,Vodafone,InstaPay';",
                "ALTER TABLE `StoreSettings` ADD `BarcodeShowBothPrices` tinyint(1) NOT NULL DEFAULT 0;",
                "ALTER TABLE `StoreSettings` ADD `BarcodeShowBarcode` tinyint(1) NOT NULL DEFAULT 1;",
                "ALTER TABLE `StoreSettings` ADD `TermsAndConditionsAr` longtext NULL;",
                "ALTER TABLE `StoreSettings` ADD `TermsAndConditionsEn` longtext NULL;",
                "ALTER TABLE `StoreSettings` ADD `PrivacyPolicyAr` longtext NULL;",
                "ALTER TABLE `StoreSettings` ADD `PrivacyPolicyEn` longtext NULL;",
                "ALTER TABLE `StoreSettings` ADD `ReturnPolicyAr` longtext NULL;",
                "ALTER TABLE `StoreSettings` ADD `ReturnPolicyEn` longtext NULL;",
                "ALTER TABLE `StoreSettings` ADD `EnablePrepaidDiscount` tinyint(1) NOT NULL DEFAULT 1;",
                "ALTER TABLE `StoreSettings` ADD `PrepaidDiscountPercentage` decimal(18,2) NOT NULL DEFAULT 5.0;",
                "ALTER TABLE `Orders` ADD `PrepaidDiscount` decimal(18,2) NOT NULL DEFAULT 0.0;",
                "ALTER TABLE `StoreSettings` ADD COLUMN `PosRevenueRevealText` longtext NULL;",
                "ALTER TABLE `storesettings` ADD COLUMN `PosRevenueRevealText` longtext NULL;",
                "ALTER TABLE `StoreSettings` ADD COLUMN `PosRevenueHideText` longtext NULL;",
                "ALTER TABLE `StoreSettings` ADD COLUMN `VodafoneCashNumber` longtext NULL;",
                "ALTER TABLE `storesettings` ADD COLUMN `VodafoneCashNumber` longtext NULL;",
                "ALTER TABLE `StoreSettings` ADD COLUMN `InstaPayNumber` longtext NULL;",
                "ALTER TABLE `storesettings` ADD COLUMN `InstaPayNumber` longtext NULL;",
                "ALTER TABLE `storesettings` ADD COLUMN `PosRevenueHideText` longtext NULL;",
                "ALTER TABLE `StoreSettings` ADD COLUMN `PosRevenuePinHash` longtext NULL;",
                "ALTER TABLE `storesettings` ADD COLUMN `PosRevenuePinHash` longtext NULL;",
                "ALTER TABLE `StoreSettings` ADD COLUMN `SeasonalTheme` longtext NULL;",
                "ALTER TABLE `storesettings` ADD COLUMN `SeasonalTheme` longtext NULL;",
                "ALTER TABLE `StoreSettings` ADD COLUMN `SeasonalThemeEndDate` longtext NULL;",
                "ALTER TABLE `storesettings` ADD COLUMN `SeasonalThemeEndDate` longtext NULL;"
            };

            foreach (var sql in sqlStatements)
            {
                try
                {
                    await _db.Database.ExecuteSqlRawAsync(sql);
                }
                catch (Exception ddlEx)
                {
                    if (!ddlEx.Message.Contains("Duplicate column", StringComparison.OrdinalIgnoreCase) &&
                        !ddlEx.Message.Contains("doesn't exist", StringComparison.OrdinalIgnoreCase))
                    {
                        _logger.LogWarning(ddlEx, "SettingsController DDL warning for SQL: {Sql}", sql);
                    }
                }
            }
            _bostaColumnsChecked = true;
        }
        finally
        {
            _schemaLock.Release();
        }
    }

    private static void UnpackSeasonalTheme(StoreInfo info)
    {
        if (string.IsNullOrWhiteSpace(info.SeasonalTheme))
        {
            info.SeasonalThemeApplyToAdmin = true;
            return;
        }
        var raw = info.SeasonalTheme.Trim().ToLowerInvariant();
        if (raw.EndsWith(":storeonly", StringComparison.Ordinal))
        {
            info.SeasonalTheme = raw.Substring(0, raw.Length - ":storeonly".Length);
            info.SeasonalThemeApplyToAdmin = false;
        }
        else
        {
            info.SeasonalTheme = raw;
            info.SeasonalThemeApplyToAdmin = true;
        }
    }

    private static StoreInfo StripSecretsForPublic(StoreInfo source)
    {
        var json = System.Text.Json.JsonSerializer.Serialize(source);
        var copy = System.Text.Json.JsonSerializer.Deserialize<StoreInfo>(json) ?? new StoreInfo();
        copy.Ga4CredentialsJson = null;
        copy.FacebookCapiToken = null;
        copy.ResendApiKey = null;
        copy.EtaClientSecret = null;
        copy.ZatcaCertificate = null;
        copy.WapilotApiKey = null;
        copy.BostaApiKey = null;
        return copy;
    }

    private bool IsPrivilegedSettingsReader()
    {
        if (User?.Identity?.IsAuthenticated != true) return false;
        return User.IsInRole("Admin") || User.IsInRole("SuperAdmin") || User.IsInRole("Manager") || User.IsInRole("Accountant");
    }

    // GET /api/settings
    [HttpGet]
    [AllowAnonymous]
    public async Task<IActionResult> Get()
    {
        try
        {
            await EnsureBostaColumnsExistAsync();
            var cached = await _cache.GetAsync<StoreInfo>(SettingsCacheKey);
            if (cached != null)
            {
                return Ok(IsPrivilegedSettingsReader() ? cached : StripSecretsForPublic(cached));
            }

            StoreInfo? info;
            try
            {
                info = await _db.StoreInfo.AsNoTracking().FirstOrDefaultAsync(x => x.StoreConfigId == 1);
            }
            catch (Exception qEx) when (qEx.Message.Contains("Unknown column", StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogWarning(qEx, "Missing column on StoreSettings query; forcing schema repair retry.");
                await EnsureBostaColumnsExistAsync(force: true);
                info = await _db.StoreInfo.AsNoTracking().FirstOrDefaultAsync(x => x.StoreConfigId == 1);
            }
            if (info == null)
            {
                info = new StoreInfo { StoreConfigId = 1 };
                _db.StoreInfo.Add(info);
                await _db.SaveChangesAsync();
            UnpackSeasonalTheme(info);
            }

            UnpackSeasonalTheme(info);

            // Populate rich default templates if database values are empty or contain old simple defaults
            if (string.IsNullOrWhiteSpace(info.WhatsAppOrderTemplate) || info.WhatsAppOrderTemplate.Contains("تم تأكيد طلبك رقم #{orderNumber} في {storeName}"))
            {
                info.WhatsAppOrderTemplate = "أهلاً {customerName} 👋\n✅ *تم تأكيد طلبك بنجاح!*\n🔢 رقم الطلب: *{orderNumber}*\n📦 الطلب:\n{itemsList}\n💰 الإجمالي: *{totalAmount} ج.م*\n{discountPart}💳 الدفع: *{paymentMethod}*\n📍 النوع: *{fulfillmentType}*\nسنتواصل معك قريباً لتأكيد موعد التوصيل 🙏\n📄 الفاتورة الإلكترونية: {invoiceUrl}";
            }
            if (string.IsNullOrWhiteSpace(info.WhatsAppShippingTemplate) || info.WhatsAppShippingTemplate.Contains("تم شحن طلبك رقم #{orderNumber}! سيصلك خلال"))
            {
                info.WhatsAppShippingTemplate = "أهلاً {customerName} 🚚\n*طلبك رقم #{orderNumber} في الطريق إليك!*\n{trackingPart}⏱ الموعد المتوقع: خلال 2-3 أيام عمل\n📞 للاستفسار: {storePhone}";
            }
            if (string.IsNullOrWhiteSpace(info.WhatsAppReturnTemplate) || info.WhatsAppReturnTemplate.Contains("تم استلام طلب المرتجع الخاص بك رقم #{orderNumber}، وجاري مراجعته"))
            {
                info.WhatsAppReturnTemplate = "أهلاً {customerName} 🔄\n*تم استلام طلب المرتجع*\n🔢 رقم الطلب: *{orderNumber}*\n💰 المبلغ المسترد: *{totalAmount} ج.م*\nسيتم معالجة المبلغ خلال 3-5 أيام عمل 🙏\nنعتذر عن الإزعاج ونتمنى رؤيتك قريباً!";
            }
            if (string.IsNullOrWhiteSpace(info.WhatsAppProcessingTemplate) || info.WhatsAppProcessingTemplate.Contains("طلبك رقم #{orderNumber} قيد التجهيز الآن"))
            {
                info.WhatsAppProcessingTemplate = "أهلاً {customerName} 🎉\n*طلبك رقم #{orderNumber} جاهز للاستلام!*\n📍 العنوان: {storeAddress}\n🕐 مواعيد العمل: من 10 صباحاً لـ 10 مساءً يومياً\n📞 للتواصل: {storePhone}\nفي انتظارك! 💪";
            }
            if (string.IsNullOrWhiteSpace(info.WhatsAppPaymentReminderTemplate))
            {
                info.WhatsAppPaymentReminderTemplate = "أهلاً {customerName} 💬\nتذكير بخصوص طلبك *#{orderNumber}*\n💰 المبلغ المتبقي: *{totalAmount} ج.م*\n💳 طرق الدفع: كاش / فودافون كاش / انستاباي\nللسداد أو الاستفسار تواصل معنا:\n{storePhone}\nشكراً لتسوقك معنا 🙏";
            }
            if (string.IsNullOrWhiteSpace(info.WhatsAppPosOrderTemplate))
            {
                info.WhatsAppPosOrderTemplate = "مرحباً {customerName} 👋\n\nشكراً لتسوّقك معنا في {storeName} 🏃‍♂️\nفاتورتك جاهزة!\n\n🧾 رقم الفاتورة: *{orderNumber}*\n\n📲 لعرض الفاتورة الإلكترونية أو تحميلها:\n{invoiceUrl}\n\nنتمنى لك تجربة ممتازة دائماً 💪";
            }
            if (string.IsNullOrWhiteSpace(info.WhatsAppPayrollTemplate))
            {
                info.WhatsAppPayrollTemplate = "السلام عليكم ورحمة الله وبركاته،\n\nيسعدنا مشاركة تفاصيل راتب شهر {periodMonth} لعام {periodYear} معكم.\n\n👤 الموظف: {employeeName}\n💵 صافي الراتب المستحق: {netPayable}\n\nللاطلاع على تفاصيل الراتب كاملة وتحميل قسيمة الراتب كـ PDF، يرجى الضغط على الرابط التالي:\n{payslipUrl}\n\nشكرًا لجهودكم المميزة،\nإدارة الموارد البشرية - {storeName}";
            }

            // Fetch active subscription expiration safely
            try
            {
                if (_tenantContext.CurrentTenant != null)
                {
                    var activeSubscription = await _masterDb.TenantSubscriptions
                        .Where(ts => ts.TenantGuid == _tenantContext.CurrentTenant.TenantGuid && ts.IsActive)
                        .OrderByDescending(ts => ts.ExpiresAt)
                        .FirstOrDefaultAsync();

                    if (activeSubscription != null)
                    {
                        info.SubscriptionExpiresAt = activeSubscription.ExpiresAt;
                        info.SubscriptionGraceDays = activeSubscription.GracePeriodDays;
                    }
                }
            }
            catch (Exception subEx)
            {
                _logger.LogWarning(subEx, "Could not fetch subscription details in SettingsController.Get");
            }

            await _cache.SetAsync(SettingsCacheKey, info, TimeSpan.FromMinutes(5));
            return Ok(IsPrivilegedSettingsReader() ? info : StripSecretsForPublic(info));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Settings GET failed");
            return StatusCode(500, new { message = "فشل تحميل الإعدادات", error = ex.Message });
        }
    }


    
    // PUT /api/settings
    [HttpPut]
    [RequirePermission(ModuleKeys.Settings, requireEdit: true)]
    public async Task<IActionResult> Update([FromBody] StoreInfo dto)
    {
        try 
        {
            await EnsureBostaColumnsExistAsync();
            var info = await _db.StoreInfo.FirstOrDefaultAsync(x => x.StoreConfigId == 1);
            if (info == null)
            {
                info = new StoreInfo { StoreConfigId = 1 };
                _db.StoreInfo.Add(info);
            }

            info.StoreBrandName          = dto.StoreBrandName;
            info.StoreSlogan             = dto.StoreSlogan;
            info.OrderNumberPrefix       = dto.OrderNumberPrefix;
            info.CurrencyCode            = dto.CurrencyCode;
            info.CurrencySymbol          = dto.CurrencySymbol;
            info.LogoUrl                 = dto.LogoUrl;
            info.FaviconUrl              = dto.FaviconUrl;

            info.BrandColorH             = dto.BrandColorH;
            info.BrandColorS             = dto.BrandColorS;
            info.BrandColorL             = dto.BrandColorL;
            var cleanTheme = string.IsNullOrWhiteSpace(dto.SeasonalTheme) ? "default" : dto.SeasonalTheme.Trim().ToLowerInvariant();
            if (cleanTheme.EndsWith(":storeonly", StringComparison.Ordinal))
                cleanTheme = cleanTheme.Substring(0, cleanTheme.Length - ":storeonly".Length);
            info.SeasonalTheme           = (!dto.SeasonalThemeApplyToAdmin && cleanTheme != "default") ? $"{cleanTheme}:storeonly" : cleanTheme;
            info.SeasonalThemeEndDate    = string.IsNullOrWhiteSpace(dto.SeasonalThemeEndDate) ? null : dto.SeasonalThemeEndDate.Trim();
            info.SeasonalThemeApplyToAdmin = dto.SeasonalThemeApplyToAdmin;
            info.AnnouncementEnabled     = dto.AnnouncementEnabled;
            info.AnnouncementText        = dto.AnnouncementText;
            info.AnnouncementBgColor     = dto.AnnouncementBgColor;
            info.AnnouncementTextColor   = dto.AnnouncementTextColor;
            info.AnnouncementFontSize    = dto.AnnouncementFontSize;
            info.PromoPopupEnabled       = dto.PromoPopupEnabled;
            info.PromoPopupTitle         = dto.PromoPopupTitle;
            info.PromoPopupText          = dto.PromoPopupText;
            info.PromoPopupImageUrl      = dto.PromoPopupImageUrl;
            info.PromoPopupCoupon        = dto.PromoPopupCoupon;
            info.HeroTitle               = dto.HeroTitle;
            info.HeroSubtitle            = dto.HeroSubtitle;
            info.HeroImageUrl            = dto.HeroImageUrl;
            info.HomeCarouselImagesTop   = dto.HomeCarouselImagesTop;
            info.HomeCarouselImagesBottom = dto.HomeCarouselImagesBottom;
            info.HomeFeaturedCategories  = dto.HomeFeaturedCategories;
            info.HomeCategoryMenImage    = dto.HomeCategoryMenImage;
            info.HomeCategoryWomenImage  = dto.HomeCategoryWomenImage;
            info.HomeCategoryKidsImage   = dto.HomeCategoryKidsImage;
            info.HomeCategoryEquipmentImage = dto.HomeCategoryEquipmentImage;
            info.HomeCategorySpecialSizesImage = dto.HomeCategorySpecialSizesImage;
            info.ShowHeroSection         = dto.ShowHeroSection;
            info.UseGlassmorphism        = dto.UseGlassmorphism;
            info.EnablePageTransitions   = dto.EnablePageTransitions;
            info.EnableHoverEffects      = dto.EnableHoverEffects;

            info.StorePhoneNo            = dto.StorePhoneNo;
            info.StoreWhatsAppNo         = dto.StoreWhatsAppNo;
            info.StoreEmailAddr          = dto.StoreEmailAddr;
            info.StorePhysicalAddr       = dto.StorePhysicalAddr;
            info.FacebookPage            = dto.FacebookPage;
            info.InstagramPage           = dto.InstagramPage;
            info.TikTokPage              = dto.TikTokPage;
            if (dto.YoutubeUrl != null)  info.YoutubeUrl = dto.YoutubeUrl;
            if (dto.TwitterUrl != null)  info.TwitterUrl = dto.TwitterUrl;

            info.MinOrderAmount          = dto.MinOrderAmount;
            info.AllowGuestCheckout      = dto.AllowGuestCheckout;
            info.EnableBranchPickup      = dto.EnableBranchPickup;
            info.EnableCoupons           = dto.EnableCoupons;
            info.EnableReviews           = dto.EnableReviews;
            info.ReviewsRequirePurchase  = dto.ReviewsRequirePurchase;
            info.EnableUrgencyTags       = dto.EnableUrgencyTags;
            info.AllowedPaymentMethods   = dto.AllowedPaymentMethods;
            info.MinOrderPaymentMethods  = dto.MinOrderPaymentMethods;
            info.VodafoneCashNumber      = string.IsNullOrWhiteSpace(dto.VodafoneCashNumber) ? null : dto.VodafoneCashNumber.Trim();
            info.InstaPayNumber          = string.IsNullOrWhiteSpace(dto.InstaPayNumber) ? null : dto.InstaPayNumber.Trim();
            info.EnablePrepaidDiscount   = dto.EnablePrepaidDiscount;
            info.PrepaidDiscountPercentage = dto.PrepaidDiscountPercentage;
            info.ReceiptHeaderText       = dto.ReceiptHeaderText;
            info.ReceiptFooterText       = dto.ReceiptFooterText;
            info.ReceiptShowLogo         = dto.ReceiptShowLogo;
            info.ReceiptShowBarcode      = dto.ReceiptShowBarcode;
            info.ReceiptTermsAndConditions = dto.ReceiptTermsAndConditions;
            info.ReceiptShowCustomerDetails = dto.ReceiptShowCustomerDetails;
            info.ReceiptShowAddress      = dto.ReceiptShowAddress;
            info.ReceiptShowPhone        = dto.ReceiptShowPhone;
            info.ReceiptComplaintsPhone  = dto.ReceiptComplaintsPhone;
            info.ReceiptShowTotalPieceCount = dto.ReceiptShowTotalPieceCount;
            info.ReceiptShowItemCount    = dto.ReceiptShowItemCount;
            info.ReceiptShowBalance      = dto.ReceiptShowBalance;
            info.ReceiptShowTime         = dto.ReceiptShowTime;
            info.ReceiptShowSKU          = dto.ReceiptShowSKU;
            info.ReceiptSoftwareProvider = dto.ReceiptSoftwareProvider;
            info.TaxNumber               = dto.TaxNumber;
            info.CommercialRegister      = dto.CommercialRegister;
            info.ReceiptShowTax          = dto.ReceiptShowTax;
            info.ReceiptShowUnitPrice    = dto.ReceiptShowUnitPrice;
            info.ReceiptShowDiscount     = dto.ReceiptShowDiscount;
            info.ReceiptShowCashier      = dto.ReceiptShowCashier;
            info.ReceiptShowNote         = dto.ReceiptShowNote;
            // Removed redundant AutoPrintReceipt and ReceiptExtraCopies assignments from here as they are handled below
            info.OrderStatusAfterPrint   = dto.OrderStatusAfterPrint;
            info.ReceiptLogoWidth        = dto.ReceiptLogoWidth;
            info.ReceiptLogoPosition     = dto.ReceiptLogoPosition;
            info.ReceiptFontFamily       = dto.ReceiptFontFamily;
            info.ReceiptLineStyle        = dto.ReceiptLineStyle;
            info.ReceiptPaperSize        = dto.ReceiptPaperSize;
            info.ReceiptDensity          = dto.ReceiptDensity;
            info.ReceiptWidth            = dto.ReceiptWidth;
            info.ReceiptFontSize         = dto.ReceiptFontSize;
            info.ReceiptBarcodeHeight    = dto.ReceiptBarcodeHeight;
            info.ReceiptSectionsOrder    = dto.ReceiptSectionsOrder;

            info.VatRatePercent          = dto.VatRatePercent;
            info.FixedDeliveryFee        = dto.FixedDeliveryFee;
            info.FreeDeliveryAt          = dto.FreeDeliveryAt;
            info.DeliveryAccountId       = dto.DeliveryAccountId;
            info.DeliveryRevenueAccountId = dto.DeliveryRevenueAccountId;
            info.StoreVatAccountId       = dto.StoreVatAccountId;

            info.LowStockThreshold       = dto.LowStockThreshold;
            info.AllowBackorders         = dto.AllowBackorders;
            info.HideOutOfStock          = dto.HideOutOfStock;

            info.WebsiteWarehouseId      = dto.WebsiteWarehouseId;
            info.InMaintenance           = dto.InMaintenance;
            info.BackupTime              = dto.BackupTime;
            info.BackupUtcOffset         = dto.BackupUtcOffset;
            if (dto.ResendApiKey != null) info.ResendApiKey = dto.ResendApiKey;
            info.BusinessDayEndHour      = dto.BusinessDayEndHour;

            // New fields
            info.WhatsAppOrderTemplate    = dto.WhatsAppOrderTemplate;
            info.WhatsAppShippingTemplate = dto.WhatsAppShippingTemplate;
            info.WhatsAppReturnTemplate   = dto.WhatsAppReturnTemplate;
            info.WhatsAppProcessingTemplate = dto.WhatsAppProcessingTemplate;
            info.WhatsAppDeliveredTemplate  = dto.WhatsAppDeliveredTemplate;
            info.WhatsAppCancelTemplate     = dto.WhatsAppCancelTemplate;
            info.WhatsAppWebsiteConfirmTemplate = dto.WhatsAppWebsiteConfirmTemplate;
            info.WhatsAppPaymentReminderTemplate = dto.WhatsAppPaymentReminderTemplate;
            info.WhatsAppPosOrderTemplate = dto.WhatsAppPosOrderTemplate;
            info.WhatsAppPayrollTemplate = dto.WhatsAppPayrollTemplate;

            // Wapilot WhatsApp API
            if (dto.WapilotApiKey != null) info.WapilotApiKey = dto.WapilotApiKey;
            info.WapilotPosInstanceId    = dto.WapilotPosInstanceId;
            info.WapilotWebInstanceId    = dto.WapilotWebInstanceId;
            info.AutoSendWhatsAppInvoices = dto.AutoSendWhatsAppInvoices;
            if (!string.IsNullOrWhiteSpace(dto.WhatsAppStoreGatewayUrl))
                info.WhatsAppStoreGatewayUrl = dto.WhatsAppStoreGatewayUrl.Trim();
            if (!string.IsNullOrWhiteSpace(dto.WhatsAppPosGatewayUrl))
                info.WhatsAppPosGatewayUrl = dto.WhatsAppPosGatewayUrl.Trim();

            // Bosta Courier Integration
            info.EnableBostaIntegration  = dto.EnableBostaIntegration;
            if (dto.BostaApiKey != null) info.BostaApiKey = dto.BostaApiKey;
            info.BostaBusinessId         = dto.BostaBusinessId;
            info.BostaPickupCity         = dto.BostaPickupCity;
            info.BostaAutoCreateShipment = dto.BostaAutoCreateShipment;
            info.BostaUseSandbox         = dto.BostaUseSandbox;
            info.BostaAllowPackageOpen   = dto.BostaAllowPackageOpen;

            // E-Invoicing
            info.TaxAuthorityType = dto.TaxAuthorityType;
            info.EtaTaxNumber = dto.EtaTaxNumber;
            info.EtaClientId = dto.EtaClientId;
            if (dto.EtaClientSecret != null) info.EtaClientSecret = dto.EtaClientSecret;
            info.EtaEnvironment = dto.EtaEnvironment;
            info.ZatcaEnvironment = dto.ZatcaEnvironment;
            info.ZatcaTaxNumber = dto.ZatcaTaxNumber;
            if (dto.ZatcaCertificate != null) info.ZatcaCertificate = dto.ZatcaCertificate;
            info.WhatsAppInstallmentFriendlyTemplate = dto.WhatsAppInstallmentFriendlyTemplate;
            info.WhatsAppInstallmentNoticeTemplate   = dto.WhatsAppInstallmentNoticeTemplate;
            info.WhatsAppInstallmentWarningTemplate  = dto.WhatsAppInstallmentWarningTemplate;
            info.OrderSuccessMessageAr    = dto.OrderSuccessMessageAr;
            info.OrderSuccessMessageEn    = dto.OrderSuccessMessageEn;
            info.AutoPrintReceipt         = dto.AutoPrintReceipt;
            info.ReceiptExtraCopies       = dto.ReceiptExtraCopies;
            info.GoogleAnalyticsId        = dto.GoogleAnalyticsId;
            info.Ga4PropertyId            = dto.Ga4PropertyId;
            if (dto.Ga4CredentialsJson != null) info.Ga4CredentialsJson = dto.Ga4CredentialsJson;
            info.FacebookPixelId          = dto.FacebookPixelId;
            if (dto.FacebookCapiToken != null) info.FacebookCapiToken = dto.FacebookCapiToken;
            info.FacebookTestEventCode    = dto.FacebookTestEventCode;
            info.FacebookAdAccountId      = dto.FacebookAdAccountId;
            info.TikTokPixelId            = dto.TikTokPixelId;
            info.SnapchatPixelId          = dto.SnapchatPixelId;
            info.HeaderCustomScript       = dto.HeaderCustomScript;
            info.RealAdCampaignsJson      = dto.RealAdCampaignsJson;
            info.SiteMetaDescriptionAr    = dto.SiteMetaDescriptionAr;
            info.SiteMetaDescriptionEn    = dto.SiteMetaDescriptionEn;
            info.SiteKeywords             = dto.SiteKeywords;
            info.TermsAndConditionsAr     = dto.TermsAndConditionsAr;
            info.TermsAndConditionsEn     = dto.TermsAndConditionsEn;
            info.PrivacyPolicyAr          = dto.PrivacyPolicyAr;
            info.PrivacyPolicyEn          = dto.PrivacyPolicyEn;
            info.ReturnPolicyAr           = dto.ReturnPolicyAr;
            info.ReturnPolicyEn           = dto.ReturnPolicyEn;
            info.BarcodeShowPrice         = dto.BarcodeShowPrice;
            info.BarcodeShowBothPrices    = dto.BarcodeShowBothPrices;
            info.BarcodeShowBarcode       = dto.BarcodeShowBarcode;
            info.BarcodeShowName          = dto.BarcodeShowName;
            info.BarcodeShowSize          = dto.BarcodeShowSize;
            info.BarcodeShowColor         = dto.BarcodeShowColor;
            info.BarcodeShowStoreName     = dto.BarcodeShowStoreName;
            info.BarcodeLabelWidth        = dto.BarcodeLabelWidth;
            info.BarcodeLabelHeight       = dto.BarcodeLabelHeight;
                        info.BarcodeSvgWidth         = dto.BarcodeSvgWidth;
            info.BarcodeSvgHeight        = dto.BarcodeSvgHeight;
                        info.BarcodeMarginTop        = dto.BarcodeMarginTop;
            info.BarcodeMarginLeft       = dto.BarcodeMarginLeft;
            info.BarcodeMarginRight      = dto.BarcodeMarginRight;
            info.BarcodeMarginBottom     = dto.BarcodeMarginBottom;
            info.BarcodePaddingTop       = dto.BarcodePaddingTop;
            info.BarcodePaddingLeft      = dto.BarcodePaddingLeft;
            info.BarcodePaddingRight     = dto.BarcodePaddingRight;
            info.BarcodePaddingBottom= dto.BarcodePaddingBottom;
            info.BarcodeDirection = dto.BarcodeDirection;
            info.BarcodeRotation = dto.BarcodeRotation;
            info.BarcodeStoreFontSize    = dto.BarcodeStoreFontSize;
            info.BarcodeNameFontSize     = dto.BarcodeNameFontSize;
            info.BarcodePriceFontSize    = dto.BarcodePriceFontSize;
            info.BarcodeVariantFontSize  = dto.BarcodeVariantFontSize;
            info.BarcodeCodeFontSize     = dto.BarcodeCodeFontSize;

            info.EnableGraduatedDelayPolicy = dto.EnableGraduatedDelayPolicy;
            info.DelayGraceMinutes = dto.DelayGraceMinutes;
            info.DelayQuarterDayLimitMinutes = dto.DelayQuarterDayLimitMinutes;
            info.DelayHalfDayLimitMinutes = dto.DelayHalfDayLimitMinutes;
            info.CustomDelayRules = dto.CustomDelayRules;
            
            info.LinktreeConfig = dto.LinktreeConfig;
            info.DailyTarget = dto.DailyTarget;
            info.TaxAuthorityType = dto.TaxAuthorityType;
            info.EtaTaxNumber = dto.EtaTaxNumber;

            info.ReceiptPaperSize         = dto.ReceiptPaperSize ?? "Receipt";
            info.EnablePOS                = dto.EnablePOS;
            info.EnableECommerce          = dto.EnableECommerce;
            info.EnableHR                 = dto.EnableHR;
            info.EnableFixedAssets        = dto.EnableFixedAssets;
            info.EnableAccounting         = dto.EnableAccounting;
            info.DefaultLanguage          = dto.DefaultLanguage ?? "ar";
            info.ReceiptWidth             = dto.ReceiptWidth;
            info.ReceiptFontSize          = dto.ReceiptFontSize;
            info.ReceiptFontFamily        = dto.ReceiptFontFamily ?? "Alexandria";
            info.ReceiptLogoPosition      = dto.ReceiptLogoPosition ?? "center";
            info.ReceiptLogoWidth         = dto.ReceiptLogoWidth;
            info.OrderStatusAfterPrint    = dto.OrderStatusAfterPrint;
            info.QzReceiptPrinter         = dto.QzReceiptPrinter;
            info.QzA4Printer              = dto.QzA4Printer;
            info.QzBarcodePrinter         = dto.QzBarcodePrinter;
            info.ReceiptLineStyle         = dto.ReceiptLineStyle ?? "dashed";
            info.ReceiptDensity           = dto.ReceiptDensity;
            info.ReceiptBarcodeHeight     = dto.ReceiptBarcodeHeight;
            info.ReceiptSectionsOrder     = dto.ReceiptSectionsOrder ?? "header,order_info,items_table,totals_area,tafqeet,payment_info,footer_text,terms_conditions,barcode";

            info.ReceiptShowRecipientSignature = dto.ReceiptShowRecipientSignature;
            info.ReceiptShowStoreSeal          = dto.ReceiptShowStoreSeal;
            info.ReceiptStoreNameFontSize      = dto.ReceiptStoreNameFontSize;
            info.ReceiptHeaderFontSize         = dto.ReceiptHeaderFontSize;
            info.ReceiptItemsFontSize          = dto.ReceiptItemsFontSize;
            info.ReceiptTotalsFontSize         = dto.ReceiptTotalsFontSize;
            info.ReceiptFooterFontSize         = dto.ReceiptFooterFontSize;

            info.AccountingLockDate      = dto.AccountingLockDate;
            info.LinktreeConfig          = dto.LinktreeConfig;
            info.DailyTarget             = dto.DailyTarget;
            info.LastUpdateDate          = TimeHelper.GetEgyptTime();

            info.EnableGraduatedDelayPolicy = dto.EnableGraduatedDelayPolicy;
            info.DelayGraceMinutes       = dto.DelayGraceMinutes;
            info.DelayQuarterDayLimitMinutes = dto.DelayQuarterDayLimitMinutes;
            info.DelayHalfDayLimitMinutes = dto.DelayHalfDayLimitMinutes;

            if (!string.IsNullOrWhiteSpace(dto.TimeZoneId))
                info.TimeZoneId = dto.TimeZoneId;

            await _db.SaveChangesAsync();
            UnpackSeasonalTheme(info);

            // cache 
            _timeService.InvalidateCache();
            await _cache.RemoveAsync(SettingsCacheKey);
            await _cache.RemoveByPrefixAsync("StoreFlags");
            await _cache.RemoveByPrefixAsync("FeaturedProducts_");
            
            try { await _audit.LogAsync("UpdateSettings", "StoreInfo", "1", $"Updated store settings", User.FindFirstValue(ClaimTypes.NameIdentifier), User.FindFirstValue(ClaimTypes.Name)); } catch { }

            return Ok(info);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Settings Update failed");
            var innerMsg = ex.InnerException != null ? $" | Inner: {ex.InnerException.Message}" : "";
            return StatusCode(500, new { message = "Update error", error = ex.Message + innerMsg });
        }
    }

    public static string HashPosRevenuePin(string pin)
    {
        var normalized = pin.Trim();
        var bytes = System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes($"Sportive:PosRevenuePin:v1:{normalized}")
        );
        return Convert.ToHexString(bytes);
    }

    public static bool VerifyPosRevenuePinHash(string? storedHash, string? candidatePin)
    {
        if (string.IsNullOrWhiteSpace(storedHash) || string.IsNullOrWhiteSpace(candidatePin))
            return false;
        var computed = HashPosRevenuePin(candidatePin);
        var a = System.Text.Encoding.UTF8.GetBytes(storedHash.Trim());
        var b = System.Text.Encoding.UTF8.GetBytes(computed);
        return a.Length == b.Length && System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(a, b);
    }

    public record VerifyPosRevenuePinDto(string? Pin);

    public record UpdatePosRevenueDisplayDto(
        string? PosRevenueRevealText,
        string? PosRevenuePin,
        bool ClearPosRevenuePin = false,
        string? PosRevenueHideText = null
    );

    // POST /api/settings/verify-pos-revenue-pin
    [HttpPost("verify-pos-revenue-pin")]
    [Authorize]
    public async Task<IActionResult> VerifyPosRevenuePin([FromBody] VerifyPosRevenuePinDto? dto)
    {
        await EnsureBostaColumnsExistAsync();
        var info = await _db.StoreInfo.AsNoTracking().FirstOrDefaultAsync(x => x.StoreConfigId == 1);
        if (info == null || string.IsNullOrWhiteSpace(info.PosRevenuePinHash))
        {
            return Ok(new { valid = true, pinRequired = false });
        }

        var isValid = VerifyPosRevenuePinHash(info.PosRevenuePinHash, dto?.Pin);
        return Ok(new
        {
            valid = isValid,
            pinRequired = true,
            message = isValid ? null : "رمز الـ PIN غير صحيح"
        });
    }

    // PUT /api/settings/pos-revenue-display
    [HttpPut("pos-revenue-display")]
    [RequirePermission(ModuleKeys.Settings, requireEdit: true)]
    public async Task<IActionResult> UpdatePosRevenueDisplay([FromBody] UpdatePosRevenueDisplayDto dto)
    {
        if (!dto.ClearPosRevenuePin && !string.IsNullOrWhiteSpace(dto.PosRevenuePin))
        {
            var trimmedPin = dto.PosRevenuePin.Trim();
            if (trimmedPin.Length < 3 || trimmedPin.Length > 12)
            {
                return BadRequest(new { message = "يجب أن يكون رمز الـ PIN بين 3 و 12 رقماً أو حرفاً." });
            }
        }

        await EnsureBostaColumnsExistAsync();
        var info = await _db.StoreInfo.FirstOrDefaultAsync(x => x.StoreConfigId == 1);
        if (info == null)
        {
            info = new StoreInfo { StoreConfigId = 1 };
            _db.StoreInfo.Add(info);
        }

        info.PosRevenueRevealText = string.IsNullOrWhiteSpace(dto.PosRevenueRevealText)
            ? null
            : dto.PosRevenueRevealText.Trim();

        info.PosRevenueHideText = string.IsNullOrWhiteSpace(dto.PosRevenueHideText)
            ? null
            : dto.PosRevenueHideText.Trim();

        if (dto.ClearPosRevenuePin)
        {
            info.PosRevenuePinHash = null;
        }
        else if (!string.IsNullOrWhiteSpace(dto.PosRevenuePin))
        {
            info.PosRevenuePinHash = HashPosRevenuePin(dto.PosRevenuePin.Trim());
        }

        await _db.SaveChangesAsync();
        _timeService.InvalidateCache();
        await _cache.RemoveAsync(SettingsCacheKey);

        try { await _audit.LogAsync("UpdatePosRevenueDisplay", "StoreInfo", "1", "Updated POS Net Sales reveal text / PIN", User.FindFirstValue(ClaimTypes.NameIdentifier), User.FindFirstValue(ClaimTypes.Name)); } catch { }

        return Ok(new
        {
            posRevenueRevealText = info.PosRevenueRevealText,
            posRevenueHideText = info.PosRevenueHideText,
            hasPosRevenuePin = info.HasPosRevenuePin
        });
    }
}





