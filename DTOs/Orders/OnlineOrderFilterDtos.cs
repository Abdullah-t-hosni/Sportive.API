using Sportive.API.Models;

namespace Sportive.API.DTOs;

public class OnlineOrderQueryRequest
{
    public int Page { get; set; } = 1;
    public int PageSize { get; set; } = 15;
    public OrderSource? Source { get; set; } = OrderSource.Website;
    public string? Status { get; set; }
    public FulfillmentType? FulfillmentType { get; set; }
    public string? Search { get; set; }
    public DateTime? FromDate { get; set; }
    public DateTime? ToDate { get; set; }
    public DateTime? CreatedFrom { get; set; }
    public DateTime? CreatedTo { get; set; }
    public DateTime? StatusFrom { get; set; }
    public DateTime? StatusTo { get; set; }
    public DateTime? DeliveryFrom { get; set; }
    public DateTime? DeliveryTo { get; set; }
    public string? OrderBy { get; set; }
    public bool Descending { get; set; } = false;
    public int? BranchId { get; set; }
    public int? WarehouseId { get; set; }

    // Excel column filters
    public List<string>? OrderNumbers { get; set; }
    public List<string>? Statuses { get; set; }
    public List<string>? CustomerNames { get; set; }
    public List<string>? Governorates { get; set; }
    public List<string>? PaymentMethods { get; set; }
    public List<decimal>? SubTotals { get; set; }
    public List<decimal>? DeliveryFees { get; set; }
    public List<decimal>? DiscountAmounts { get; set; }
    public List<decimal>? TotalAmounts { get; set; }
    public List<string>? CancelReasons { get; set; }
}

public class OnlineOrderFacetRequest
{
    public string Column { get; set; } = string.Empty;
    public string? Search { get; set; }
    public int Limit { get; set; } = 250;
    public OnlineOrderQueryRequest Filter { get; set; } = new();
}

public record OnlineOrderFacetResponse(
    string Column,
    List<string> Values,
    bool HasMore,
    int TotalDistinctCount
);

public record OnlineStoreGovernorateStatDto(
    string Governorate,
    int Count,
    decimal TotalSales
);

public record OnlineStorePaymentStatDto(
    string Method,
    int Count,
    decimal TotalAmount
);

public record OnlineStoreCancelReasonStatDto(
    string Reason,
    int Count,
    decimal Amount,
    string Percentage
);

public record OnlineStoreDashboardSummaryDto(
    int TotalOrdersCount,
    int TotalStoreOrdersCount,
    decimal TotalAmountSum,
    int TotalItemsCount,
    decimal GrossProductSales,
    decimal DeliveryRevenue,
    decimal GrossSales,
    decimal SalesReturnsAmount,
    decimal TotalDiscount,
    decimal NetSales,
    int OrdersWithDiscountCount,
    int DeliveredCount,
    decimal DeliveredAmount,
    int CancelledCount,
    decimal CancelledAmount,
    int ReturnedCount,
    decimal ReturnedOrdersAmount,
    int InTransitCount,
    decimal InTransitAmount,
    int ActivePipelineCount,
    decimal ActivePipelineAmount,
    int PartialReturnsCount,
    decimal PartialReturnsAmount,
    int ReturnFullCount,
    decimal ReturnFullAmount,
    int ReturnPartialCount,
    decimal ReturnPartialAmount,
    int CodCount,
    decimal CodAmount,
    int PrepaidCount,
    decimal PrepaidAmount,
    int SlaDelayedCount,
    int SlaWarningCount,
    Dictionary<string, int> StatusCounts,
    List<OnlineStoreGovernorateStatDto> TopGovernorates,
    List<OnlineStorePaymentStatDto> TopPaymentMethods,
    List<OnlineStoreCancelReasonStatDto> TopCancelReasons,
    decimal DeliveredProductsNetAmount = 0m,
    decimal DeliveredDeliveryFeesAmount = 0m
);
