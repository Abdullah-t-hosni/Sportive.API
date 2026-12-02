using Sportive.API.Models;

namespace Sportive.API.DTOs;

public record CommissionAuditOrderRowDto(
    int OrderId,
    string OrderNumber,
    string CustomerName,
    DateTime CreatedAt,
    DateTime? ActualDeliveryDate,
    DateTime? DeliveredHistoryDate,
    DateTime EffectiveEventDate,
    string DateSource,
    string CurrentStatus,
    decimal SubTotal,
    decimal DeliveryFee,
    decimal DiscountAmount,
    decimal TotalAmount,
    decimal ProductsNetAmount,
    int ItemsCount,
    decimal SignedCommissionImpact,
    string? TrackingNumber = null,
    string? Note = null
);

public record CommissionReconciliationStepDto(
    string Key,
    string LabelAr,
    string LabelEn,
    int Count,
    decimal Amount,
    int Sign,
    List<CommissionAuditOrderRowDto> Orders
);

public record CommissionReconciliationBridgeDto(
    int DashboardDeliveredCount,
    decimal DashboardDeliveredGrossAmount,
    decimal DashboardDeliveryFeesAmount,
    decimal DashboardDeliveredExShippingAmount,
    int ReconciledNetCount,
    decimal ReconciledNetSales,
    decimal Variance,
    string BasisNote,
    List<CommissionReconciliationStepDto> Steps
);

public record CommissionAuditWarningDto(
    string Code,
    string Severity,
    string TitleAr,
    string TitleEn,
    string DescriptionAr,
    string DescriptionEn,
    int Count,
    List<CommissionAuditOrderRowDto> Orders
);

public record CommissionAuditReportDto(
    int EmployeeId,
    string EmployeeName,
    string EmployeeNumber,
    string? JobTitle,
    string? DepartmentName,
    string? CostCenter,
    DateTime PeriodStart,
    DateTime PeriodEndInclusive,
    string CommissionMode,
    bool IsGroup,
    string? GroupName,
    int? GroupMemberCount,
    int? CommissionSchemeId,
    CommissionType Type,
    CommissionBasis Basis,
    decimal DefaultRate,
    decimal TargetAmount,
    decimal EffectiveRate,
    decimal PoolGrossSales,
    decimal PoolReturnDeductions,
    decimal PoolNetSales,
    int PoolDeliveredCount,
    int PoolReturnCount,
    decimal RelevantSales,
    decimal EarnedCommission,
    string? CalculationExplanation,
    List<CommissionAuditOrderRowDto> DeliveredOrders,
    List<CommissionAuditOrderRowDto> ReturnEvents,
    List<CommissionAuditOrderRowDto> NonStoreOrders,
    CommissionReconciliationBridgeDto? ReconciliationBridge,
    List<CommissionAuditWarningDto> AuditWarnings,
    bool IsSnapshot = false,
    DateTime? SnapshotCreatedAt = null,
    int? PayrollRunId = null,
    string? PayrollNumber = null,
    int? PayrollStatus = null,
    int? PayrollItemId = null,
    bool IsManualOverride = false,
    decimal? RecordedPayrollCommission = null,
    decimal? LiveEarnedCommission = null,
    decimal? LiveVariance = null
);
