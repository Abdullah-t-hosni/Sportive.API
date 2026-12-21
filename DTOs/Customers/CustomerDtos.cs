// ============================================================
// DTOs/CustomerDtos.cs
// تم الفصل من Dtos.cs الكبير — يشمل Customers, Addresses
// ============================================================
using System.Text.Json.Serialization;

namespace Sportive.API.DTOs;

// ========== CUSTOMER CATEGORY ==========
public record CustomerCategoryDto(
    int Id,
    string NameAr,
    string NameEn,
    string? Description,
    decimal DefaultDiscount,
    decimal MinimumSpending,
    bool IsActive,
    int CustomerCount
);

public record CreateCustomerCategoryDto(
    string NameAr,
    string NameEn,
    string? Description,
    decimal DefaultDiscount = 0,
    decimal MinimumSpending = 0
);

public record UpdateCustomerCategoryDto(
    string NameAr,
    string NameEn,
    string? Description,
    decimal DefaultDiscount,
    decimal MinimumSpending,
    bool IsActive
);

// ========== CUSTOMER ==========
public record CustomerBasicDto(
    int Id,
    string FullName,
    string Email,
    string? Phone,
    decimal FixedDiscount = 0,
    decimal Balance = 0,
    decimal LoyaltyPoints = 0,
    int LoyaltyTier = 1,
    string LoyaltyTierName = "Bronze",
    string? SecondaryPhone = null
);

public record CustomerLookupDto(
    [property: JsonPropertyName("id")] int Id,
    [property: JsonPropertyName("fullName")] string FullName,
    [property: JsonPropertyName("phone")] string? Phone,
    [property: JsonPropertyName("mainAccountId")] int? MainAccountId,
    [property: JsonPropertyName("supplierId")] int? SupplierId = null,
    [property: JsonPropertyName("supplierName")] string? SupplierName = null,
    [property: JsonPropertyName("secondaryPhone")] string? SecondaryPhone = null
);

public record CustomerDetailDto(
    [property: JsonPropertyName("id")] int Id,
    [property: JsonPropertyName("fullName")] string FullName,
    [property: JsonPropertyName("email")] string Email,
    [property: JsonPropertyName("phone")] string? Phone,
    [property: JsonPropertyName("totalOrders")] int TotalOrders,
    [property: JsonPropertyName("totalSpent")] decimal TotalSpent,
    [property: JsonPropertyName("createdAt")] DateTime CreatedAt,
    [property: JsonPropertyName("addresses")] List<AddressDto> Addresses,
    [property: JsonPropertyName("appUserId")] string? AppUserId = null,
    [property: JsonPropertyName("balance")] decimal Balance = 0,
    [property: JsonPropertyName("mainAccountId")] int? MainAccountId = null,
    [property: JsonPropertyName("categoryId")] int? CategoryId = null,
    [property: JsonPropertyName("categoryName")] string? CategoryName = null,
    [property: JsonPropertyName("fixedDiscount")] decimal FixedDiscount = 0,
    [property: JsonPropertyName("tags")] List<string>? Tags = null,
    [property: JsonPropertyName("supplierId")] int? SupplierId = null,
    [property: JsonPropertyName("supplierName")] string? SupplierName = null,
    [property: JsonPropertyName("isAlsoSupplier")] bool IsAlsoSupplier = false,
    [property: JsonPropertyName("loyaltyPoints")] decimal LoyaltyPoints = 0,
    [property: JsonPropertyName("lifetimePoints")] decimal LifetimePoints = 0,
    [property: JsonPropertyName("loyaltyTier")] int LoyaltyTier = 1,
    [property: JsonPropertyName("loyaltyTierName")] string LoyaltyTierName = "Bronze",

    [property: JsonPropertyName("source")] string? Source = "POS",
    [property: JsonPropertyName("secondaryPhone")] string? SecondaryPhone = null
);

// ========== LOYALTY DTOs ==========
public record LoyaltyProgramSettingsDto(
    bool IsEnabled,
    decimal PointsPerCurrencyUnit,
    decimal CurrencyUnitPerPointRedeemed,
    int MinPointsToRedeem,
    decimal MaxRedemptionPercentage,
    int PointsExpiryDays,
    decimal SilverThreshold,
    decimal SilverMultiplier,
    decimal GoldThreshold,
    decimal GoldMultiplier,
    decimal PlatinumThreshold,
    decimal PlatinumMultiplier,
    DateTime UpdatedAt
);

public record UpdateLoyaltySettingsDto(
    bool IsEnabled,
    decimal PointsPerCurrencyUnit,
    decimal CurrencyUnitPerPointRedeemed,
    int MinPointsToRedeem,
    decimal MaxRedemptionPercentage,
    int PointsExpiryDays,
    decimal SilverThreshold,
    decimal SilverMultiplier,
    decimal GoldThreshold,
    decimal GoldMultiplier,
    decimal PlatinumThreshold,
    decimal PlatinumMultiplier
);

public record LoyaltyPointTransactionDto(
    int Id,
    int CustomerId,
    int? OrderId,
    string? OrderNumber,
    decimal Points,
    string TransactionType,
    decimal AmountEquivalent,
    string? Note,
    string? CreatedBy,
    DateTime CreatedAt
);

public record AdjustLoyaltyPointsDto(
    decimal Points,
    string Note
);

public record CustomerLoyaltyInfoDto(
    int CustomerId,
    string CustomerName,
    decimal Balance,
    decimal LifetimePoints,
    int Tier,
    string TierName,
    decimal Multiplier,
    decimal CashValue,
    bool IsEligibleToRedeem,
    int MinPointsToRedeem
);

// ========== RFM (Customer Intelligence) ==========
public record CustomerRfmDto(
    [property: JsonPropertyName("id")]               int       Id,
    [property: JsonPropertyName("fullName")]         string    FullName,
    [property: JsonPropertyName("phone")]            string?   Phone,
    [property: JsonPropertyName("totalOrders")]      int       TotalOrders,
    [property: JsonPropertyName("totalSpent")]       decimal   TotalSpent,
    [property: JsonPropertyName("createdAt")]        DateTime  CreatedAt,
    [property: JsonPropertyName("lastOrderDate")]    DateTime? LastOrderDate = null,
    [property: JsonPropertyName("lastOrderAmount")]  decimal   LastOrderAmount = 0,
    [property: JsonPropertyName("balance")]          decimal   Balance = 0,
    [property: JsonPropertyName("isCompany")]        bool      IsCompany = false,
    [property: JsonPropertyName("companyName")]      string?   CompanyName = null,
    [property: JsonPropertyName("categoryName")]     string?   CategoryName = null,
    [property: JsonPropertyName("loyaltyPoints")]    decimal   LoyaltyPoints = 0,
    [property: JsonPropertyName("categoryId")]       int?      CategoryId = null,
    [property: JsonPropertyName("secondaryPhone")]   string?   SecondaryPhone = null
);

// ========== ADDRESS ==========
public record AddressDto(
    int Id,
    string TitleAr,
    string TitleEn,
    string Street,
    string City,
    string? District,
    string? BuildingNo,
    string? Floor,
    string? ApartmentNo,
    bool IsDefault,
    double? Latitude = null,
    double? Longitude = null
);

public record CreateAddressDto(
    string TitleAr,
    string TitleEn,
    string Street,
    string City,
    string? District,
    string? BuildingNo,
    string? Floor,
    string? ApartmentNo,
    string? AdditionalInfo,
    double? Latitude,
    double? Longitude
);

public record UpdateAddressDto(
    string TitleAr,
    string TitleEn,
    string Street,
    string City,
    string? District,
    string? BuildingNo,
    string? Floor,
    string? ApartmentNo,
    string? AdditionalInfo,
    bool IsDefault = false,
    double? Latitude = null,
    double? Longitude = null
);

public record CreateCustomerDto(
    [property: JsonPropertyName("fullName")] string FullName,
    [property: JsonPropertyName("email")] string? Email = null,
    [property: JsonPropertyName("phone")] string? Phone = null,
    [property: JsonPropertyName("fixedDiscount")] decimal FixedDiscount = 0,
    [property: JsonPropertyName("tags")] List<string>? Tags = null,
    [property: JsonPropertyName("secondaryPhone")] string? SecondaryPhone = null
);

public record UpdateCustomerDto(
    [property: JsonPropertyName("fullName")] string FullName,
    [property: JsonPropertyName("email")] string? Email,
    [property: JsonPropertyName("phone")] string? Phone,
    [property: JsonPropertyName("isActive")] bool IsActive = true,
    [property: JsonPropertyName("mainAccountId")] int? MainAccountId = null,
    [property: JsonPropertyName("fixedDiscount")] decimal FixedDiscount = 0,
    [property: JsonPropertyName("tags")] List<string>? Tags = null,
    [property: JsonPropertyName("secondaryPhone")] string? SecondaryPhone = null
);

public record CustomerInsightsDto(
    int VipCount,
    int RegularCount,
    int LostCount,
    List<GrowthTrendDto> GrowthTrend
);

public record GrowthTrendDto(string Name, decimal Val);

// ========== REWARDS CAMPAIGN ==========
public record CustomerRewardRequestDto(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("mobile")] string Mobile,
    [property: JsonPropertyName("email")] string? Email = null,
    [property: JsonPropertyName("tenantId")] int TenantId = 0,
    [property: JsonPropertyName("slug")] string? Slug = null,
    [property: JsonPropertyName("campaignCouponCode")] string? CampaignCouponCode = null
);

public record BulkUpdateCustomerCategoryDto(
    [property: JsonPropertyName("customerIds")] List<int> CustomerIds,
    [property: JsonPropertyName("categoryId")] int CategoryId
);

