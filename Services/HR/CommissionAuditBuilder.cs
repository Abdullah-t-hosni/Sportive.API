using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Sportive.API.Data;
using Sportive.API.DTOs;
using Sportive.API.Models;
using Sportive.API.Utils;

namespace Sportive.API.Services.HR;

public static class CommissionAuditBuilder
{
    private static readonly ConcurrentDictionary<string, byte> _ensuredSnapshotSchemas = new(StringComparer.Ordinal);
    public static readonly JsonSerializerOptions SnapshotJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    /// <summary>
    /// Ensures PayrollItems.CommissionSnapshotJson exists in the active tenant database before EF reads/writes PayrollItem.
    /// Runs at most once per unique connection string per process lifetime and skips non-relational providers (e.g. unit tests).
    /// </summary>
    public static async Task EnsureCommissionSnapshotSchemaAsync(AppDbContext db)
    {
        if (!db.Database.IsRelational())
            return;

        var connKey = db.Database.GetConnectionString() ?? "__default__";
        if (_ensuredSnapshotSchemas.ContainsKey(connKey))
            return;

        var cmds = new[]
        {
            "ALTER TABLE `PayrollItems` ADD COLUMN `CommissionSnapshotJson` LONGTEXT NULL;",
            "ALTER TABLE `payrollitems` ADD COLUMN `CommissionSnapshotJson` LONGTEXT NULL;"
        };

        foreach (var cmd in cmds)
        {
            try { await db.Database.ExecuteSqlRawAsync(cmd); } catch { }
        }

        _ensuredSnapshotSchemas.TryAdd(connKey, 1);
    }

    public sealed class AuditPeriodBatch
    {
        public CommissionCalculator.PeriodContext Context { get; }
        public IReadOnlyList<Order> DashboardDeliveredOrders { get; }
        public IReadOnlyDictionary<int, string> CustomerNames { get; }

        internal AuditPeriodBatch(
            CommissionCalculator.PeriodContext context,
            IReadOnlyList<Order> dashboardDeliveredOrders,
            IReadOnlyDictionary<int, string> customerNames)
        {
            Context = context;
            DashboardDeliveredOrders = dashboardDeliveredOrders;
            CustomerNames = customerNames;
        }

        public CommissionCalculator.EmployeeCommissionResult CalculateForEmployee(Employee emp)
            => Context.CalculateForEmployee(emp);

        public CommissionAuditReportDto BuildForEmployee(Employee emp)
            => BuildAuditReport(Context, emp, DashboardDeliveredOrders, CustomerNames);
    }

    public static (DateTime StartOfPeriod, DateTime EndOfPeriodExclusive) ResolvePayrollPeriodWindow(
        int periodYear,
        int periodMonth,
        PayrollRunType periodType,
        DateTime? fromDate,
        DateTime? toDate)
    {
        if (periodType != PayrollRunType.Monthly)
        {
            var start = (fromDate ?? TimeHelper.GetEgyptTime()).Date;
            var endExclusive = (toDate ?? start).Date.AddDays(1);
            return (start, endExclusive);
        }

        var monthStart = new DateTime(periodYear, periodMonth, 1);
        return (monthStart, monthStart.AddMonths(1));
    }

    public static async Task<AuditPeriodBatch> LoadAuditBatchAsync(
        AppDbContext db,
        DateTime startOfPeriod,
        DateTime endOfPeriodExclusive)
    {
        var commContext = await CommissionCalculator.LoadPeriodContextAsync(db, startOfPeriod, endOfPeriodExclusive);
        var dashboardOrders = await FetchDashboardDeliveredOrdersAsync(db, startOfPeriod, endOfPeriodExclusive);

        var customerIds = commContext.Orders
            .Concat(dashboardOrders)
            .Concat(commContext.RtnOrders)
            .Select(o => o.CustomerId)
            .Where(id => id > 0)
            .Distinct()
            .ToList();

        var customerNames = customerIds.Count == 0
            ? new Dictionary<int, string>()
            : await db.Customers
                .AsNoTracking()
                .Where(c => customerIds.Contains(c.Id))
                .Select(c => new { c.Id, c.FullName })
                .ToDictionaryAsync(c => c.Id, c => c.FullName);

        return new AuditPeriodBatch(commContext, dashboardOrders, customerNames);
    }

    public static string? BuildPayrollSnapshotJson(
        AuditPeriodBatch batch,
        Employee emp,
        decimal recordedCommission,
        string? payrollNumber,
        int payrollStatus,
        DateTime snapshotTime)
    {
        bool hasRule = batch.Context.HasGroupShare(emp.Id) || emp.CommissionSetting != null;
        if (!hasRule && recordedCommission == 0m)
            return null;

        var report = batch.BuildForEmployee(emp);
        decimal variance = Math.Round(recordedCommission - report.EarnedCommission, 2);
        var frozen = report with
        {
            IsSnapshot = true,
            SnapshotCreatedAt = snapshotTime,
            PayrollNumber = payrollNumber,
            PayrollStatus = payrollStatus,
            IsManualOverride = Math.Abs(variance) > 0.009m,
            RecordedPayrollCommission = recordedCommission,
            LiveEarnedCommission = report.EarnedCommission,
            LiveVariance = variance
        };

        return JsonSerializer.Serialize(frozen, SnapshotJsonOptions);
    }

    public static CommissionAuditReportDto? TryDeserializeSnapshot(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;

        try
        {
            return JsonSerializer.Deserialize<CommissionAuditReportDto>(json, SnapshotJsonOptions);
        }
        catch
        {
            return null;
        }
    }

    public static async Task<CommissionAuditReportDto?> BuildAuditReportAsync(
        AppDbContext db,
        int employeeId,
        DateTime startOfPeriod,
        DateTime endOfPeriodExclusive)
    {
        var emp = await db.Employees
            .AsNoTracking()
            .Include(e => e.Department)
            .Include(e => e.CommissionSetting)
            .ThenInclude(s => s != null ? s.Tiers : null)
            .FirstOrDefaultAsync(e => e.Id == employeeId);

        if (emp == null)
            return null;

        var batch = await LoadAuditBatchAsync(db, startOfPeriod, endOfPeriodExclusive);
        return batch.BuildForEmployee(emp);
    }

    public static async Task<List<Order>> FetchDashboardDeliveredOrdersAsync(
        AppDbContext db,
        DateTime startInclusive,
        DateTime endExclusive)
    {
        return await db.Orders
            .AsNoTracking()
            .AsSplitQuery()
            .Include(o => o.Items)
            .Include(o => o.StatusHistory)
            .Where(o => o.Source == OrderSource.Website &&
                        !o.OrderNumber.EndsWith("-RTN") &&
                        o.Status == OrderStatus.Delivered &&
                        (o.StatusHistory
                            .Where(h => h.Status == o.Status)
                            .Max(h => (DateTime?)h.CreatedAt) ?? o.UpdatedAt ?? o.CreatedAt) >= startInclusive &&
                        (o.StatusHistory
                            .Where(h => h.Status == o.Status)
                            .Max(h => (DateTime?)h.CreatedAt) ?? o.UpdatedAt ?? o.CreatedAt) < endExclusive)
            .ToListAsync();
    }

    public static DateTime ResolveDashboardStatusChangedAt(Order o)
    {
        DateTime? histMax = o.StatusHistory?
            .Where(h => h.Status == o.Status)
            .Select(h => (DateTime?)h.CreatedAt)
            .Max();
        return histMax ?? o.UpdatedAt ?? o.CreatedAt;
    }

    public static CommissionAuditReportDto BuildAuditReport(
        CommissionCalculator.PeriodContext commContext,
        Employee emp,
        IReadOnlyList<Order>? dashboardDeliveredOrders = null,
        IReadOnlyDictionary<int, string>? customerNamesById = null)
    {
        var calc = commContext.CalculateForEmployee(emp);

        var group = calc.IsGroup
            ? commContext.Groups.FirstOrDefault(g =>
                g.Members.Any(m => m.Id == emp.Id) &&
                string.Equals(g.Name, calc.GroupName, StringComparison.Ordinal))
            : null;

        int? groupMemberCount = calc.IsGroup && commContext.GroupCommissions.TryGetValue(emp.Id, out var gShare)
            ? gShare.ActiveMembersCount
            : null;

        int? schemeId = calc.IsGroup
            ? group?.CommissionSchemeId
            : emp.CommissionSetting?.CommissionSchemeId;

        decimal targetAmount = calc.IsGroup && group != null
            ? (group.CommissionSchemeId.HasValue && commContext.SchemesById.TryGetValue(group.CommissionSchemeId.Value, out var gsc)
                ? gsc.TargetAmount
                : group.TargetAmount)
            : calc.TargetAmount;

        // Groups evaluate across the full payroll period; individual employees use their service window (hire/termination)
        DateTime effStart = commContext.StartOfPeriod;
        DateTime effEndExclusive = commContext.EndOfPeriodExclusive;
        bool isEligibleInPeriod = true;

        if (!calc.IsGroup)
        {
            var win = CommissionCalculator.GetServiceWindow(emp, commContext.StartOfPeriod, commContext.EndOfPeriodExclusive);
            if (win.HasValue)
            {
                (effStart, effEndExclusive) = win.Value;
            }
            else
            {
                isEligibleInPeriod = false;
            }
        }

        string ResolveCustomerName(Order o)
        {
            if (o.Customer?.FullName is { Length: > 0 } fullName)
                return fullName;
            if (customerNamesById != null && customerNamesById.TryGetValue(o.CustomerId, out var mapped) && !string.IsNullOrWhiteSpace(mapped))
                return mapped;
            return o.CustomerId > 0 ? $"Customer #{o.CustomerId}" : "-";
        }

        static string OrderKey(Order o) => o.Id > 0 ? $"ID:{o.Id}" : $"NUM:{o.OrderNumber.ToUpperInvariant()}";

        CommissionAuditOrderRowDto ToRow(
            Order o,
            DateTime effectiveEventDate,
            string dateSource,
            decimal signedImpact,
            int? itemsCountOverride = null,
            DateTime? validHistoryDeliveredAt = null,
            string? note = null)
        {
            decimal productsNet = Math.Max(0m, o.TotalAmount - o.DeliveryFee);
            int itemsCount = itemsCountOverride ?? (o.Items?.Sum(i => Math.Max(0, i.Quantity)) ?? 0);
            DateTime? deliveredHist = validHistoryDeliveredAt ?? o.StatusHistory?
                .Where(h => h.Status == OrderStatus.Delivered)
                .Select(h => (DateTime?)h.CreatedAt)
                .Max();

            return new CommissionAuditOrderRowDto(
                OrderId: o.Id,
                OrderNumber: o.OrderNumber,
                CustomerName: ResolveCustomerName(o),
                CreatedAt: o.CreatedAt,
                ActualDeliveryDate: o.ActualDeliveryDate,
                DeliveredHistoryDate: deliveredHist,
                EffectiveEventDate: effectiveEventDate,
                DateSource: dateSource,
                CurrentStatus: o.Status.ToString(),
                SubTotal: o.SubTotal,
                DeliveryFee: o.DeliveryFee,
                DiscountAmount: o.DiscountAmount + o.TemporalDiscount + o.PrepaidDiscount + o.LoyaltyDiscountAmount,
                TotalAmount: o.TotalAmount,
                ProductsNetAmount: productsNet,
                ItemsCount: itemsCount,
                SignedCommissionImpact: Math.Round(signedImpact, 2),
                TrackingNumber: o.ShippingTrackingNumber ?? o.BostaTrackingNumber,
                Note: note
            );
        }

        var deliveredRows = new List<CommissionAuditOrderRowDto>();
        var returnRows = new List<CommissionAuditOrderRowDto>();
        var nonStoreRows = new List<CommissionAuditOrderRowDto>();
        var warnings = new List<CommissionAuditWarningDto>();
        CommissionReconciliationBridgeDto? bridge = null;

        decimal poolGrossRaw = 0m;
        decimal poolReturnsRaw = 0m;
        decimal poolNetRaw = 0m;
        int poolDeliveredCount = 0;
        int poolReturnCount = 0;

        if (!isEligibleInPeriod)
        {
            return new CommissionAuditReportDto(
                EmployeeId: emp.Id,
                EmployeeName: emp.Name,
                EmployeeNumber: emp.EmployeeNumber,
                JobTitle: emp.JobTitle,
                DepartmentName: emp.Department?.Name,
                CostCenter: emp.CostCenter?.ToString(),
                PeriodStart: commContext.StartOfPeriod.Date,
                PeriodEndInclusive: commContext.EndOfPeriodExclusive.AddDays(-1).Date,
                CommissionMode: calc.IsStoreBasis ? "StorePool" : "EmployeeSales",
                IsGroup: calc.IsGroup,
                GroupName: calc.GroupName,
                GroupMemberCount: groupMemberCount,
                CommissionSchemeId: schemeId,
                Type: calc.Type,
                Basis: calc.Basis,
                DefaultRate: calc.DefaultRate,
                TargetAmount: targetAmount,
                EffectiveRate: calc.AppliedRate,
                PoolGrossSales: 0m,
                PoolReturnDeductions: 0m,
                PoolNetSales: 0m,
                PoolDeliveredCount: 0,
                PoolReturnCount: 0,
                RelevantSales: 0m,
                EarnedCommission: 0m,
                CalculationExplanation: "الموظف خارج فترة التعيين/الخدمة الفعالة لهذا الشهر.",
                DeliveredOrders: deliveredRows,
                ReturnEvents: returnRows,
                NonStoreOrders: nonStoreRows,
                ReconciliationBridge: null,
                AuditWarnings: warnings);
        }

        if (calc.IsStoreBasis)
        {
            var storeMetrics = CommissionCalculator.EvaluateStoreSalesForWindow(commContext.StoreLedgers, effStart, effEndExclusive);
            poolGrossRaw = storeMetrics.GrossDeliveredSales;
            poolReturnsRaw = storeMetrics.ReturnedAfterDeliverySales;
            poolNetRaw = storeMetrics.NetSales;
            poolDeliveredCount = storeMetrics.DeliveredOrdersCount;
            poolReturnCount = storeMetrics.ReturnedOrdersCount;

            var deliveredLedgers = commContext.StoreLedgers
                .Where(l => l.WasEverDelivered &&
                            l.EffectiveDeliveryDate >= effStart &&
                            l.EffectiveDeliveryDate < effEndExclusive)
                .OrderByDescending(l => l.EffectiveDeliveryDate)
                .ThenBy(l => l.Order.OrderNumber)
                .ToList();

            var missingActualDateRows = new List<CommissionAuditOrderRowDto>();
            var fallbackReturnDateRows = new List<CommissionAuditOrderRowDto>();
            var fallbackReturnOrderKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var l in deliveredLedgers)
            {
                string? extraNote = l.Order.Status == OrderStatus.PartiallyReturned
                    ? "تم التسليم (حالة حالية: مرتجع جزئي)"
                    : (l.Order.Status == OrderStatus.Returned || l.Order.Status == OrderStatus.ReturnInShipping)
                        ? $"تم التسليم أولاً ثم استُرجع (الحالة الآن: {l.Order.Status})"
                        : null;

                var row = ToRow(
                    l.Order,
                    l.EffectiveDeliveryDate,
                    l.DeliveryDateSource,
                    signedImpact: +l.NetProductsPaid,
                    itemsCountOverride: l.TotalItemsCount,
                    validHistoryDeliveredAt: l.ValidHistoryDeliveredAt,
                    note: extraNote);

                deliveredRows.Add(row);

                if (!l.ValidActualDeliveryDate.HasValue)
                {
                    missingActualDateRows.Add(row with
                    {
                        Note = $"تاريخ التسليم الفعلي غير مسجل — تم الاعتماد على {l.DeliveryDateSource}"
                    });
                }
            }

            // Collect return events inside [effStart, effEndExclusive)
            var samePeriodReturnRows = new List<CommissionAuditOrderRowDto>();
            var priorPeriodReturnRows = new List<CommissionAuditOrderRowDto>();
            var otherPeriodReturnRows = new List<CommissionAuditOrderRowDto>();
            decimal samePeriodReturnsRaw = 0m;
            decimal priorPeriodReturnsRaw = 0m;
            decimal otherPeriodReturnsRaw = 0m;

            foreach (var l in commContext.StoreLedgers)
            {
                if (!l.WasEverDelivered) continue;
                bool deliveredInPeriod = l.EffectiveDeliveryDate >= effStart && l.EffectiveDeliveryDate < effEndExclusive;

                foreach (var ret in l.ReturnEvents)
                {
                    if (ret.ReturnDate < effStart || ret.ReturnDate >= effEndExclusive)
                        continue;

                    string retTimingNote = l.EffectiveDeliveryDate < effStart
                        ? $"مرتجع خلال الفترة لطلب سُلّم في {l.EffectiveDeliveryDate:yyyy-MM-dd}"
                        : l.EffectiveDeliveryDate >= effEndExclusive
                            ? $"مرتجع لطلب مسجل تسليمه بعد الفترة في {l.EffectiveDeliveryDate:yyyy-MM-dd}"
                            : $"مرتجع لطلب سُلّم في نفس الفترة ({l.EffectiveDeliveryDate:yyyy-MM-dd})";

                    if (!string.IsNullOrWhiteSpace(ret.ReturnNote))
                        retTimingNote = $"{ret.ReturnNote} — {retTimingNote}";

                    var retRow = ToRow(
                        l.Order,
                        ret.ReturnDate,
                        ret.ReturnDateSource,
                        signedImpact: -ret.ReturnedSalesAmount,
                        itemsCountOverride: ret.ReturnedItemsCount,
                        validHistoryDeliveredAt: l.ValidHistoryDeliveredAt,
                        note: retTimingNote);

                    returnRows.Add(retRow);

                    if (deliveredInPeriod)
                    {
                        samePeriodReturnRows.Add(retRow);
                        samePeriodReturnsRaw += ret.ReturnedSalesAmount;
                    }
                    else if (l.EffectiveDeliveryDate < effStart)
                    {
                        priorPeriodReturnRows.Add(retRow);
                        priorPeriodReturnsRaw += ret.ReturnedSalesAmount;
                    }
                    else
                    {
                        otherPeriodReturnRows.Add(retRow);
                        otherPeriodReturnsRaw += ret.ReturnedSalesAmount;
                    }

                    if (ret.UsedFallbackReturnDate && fallbackReturnOrderKeys.Add(OrderKey(l.Order)))
                    {
                        fallbackReturnDateRows.Add(retRow with
                        {
                            Note = $"تاريخ المرتجع غير موثق في سجل الحالات أو المخزن — تم استخدام {ret.ReturnDateSource}"
                        });
                    }
                }
            }

            returnRows = returnRows
                .OrderByDescending(r => r.EffectiveEventDate)
                .ThenBy(r => r.OrderNumber)
                .ToList();

            // ── Build Reconciliation Bridge against OnlineStoreDashboard (Status == Delivered & StatusChangedAt in window) ──
            var dashSourceOrders = dashboardDeliveredOrders != null
                ? dashboardDeliveredOrders
                    .Where(o => o.Source == OrderSource.Website &&
                                !o.OrderNumber.EndsWith("-RTN", StringComparison.OrdinalIgnoreCase) &&
                                o.Status == OrderStatus.Delivered)
                    .Where(o =>
                    {
                        var sc = ResolveDashboardStatusChangedAt(o);
                        return sc >= effStart && sc < effEndExclusive;
                    })
                    .ToList()
                : commContext.Orders
                    .Where(o => o.Source == OrderSource.Website &&
                                !o.OrderNumber.EndsWith("-RTN", StringComparison.OrdinalIgnoreCase) &&
                                o.Status == OrderStatus.Delivered)
                    .Where(o =>
                    {
                        var sc = ResolveDashboardStatusChangedAt(o);
                        return sc >= effStart && sc < effEndExclusive;
                    })
                    .ToList();

            var ledgerByKey = commContext.StoreLedgers
                .ToDictionary(l => OrderKey(l.Order), StringComparer.OrdinalIgnoreCase);

            var deliveredLedgerKeys = deliveredLedgers
                .Select(l => OrderKey(l.Order))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var dashByKey = dashSourceOrders
                .GroupBy(OrderKey, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

            decimal dashGrossAmount = dashSourceOrders.Sum(o => o.TotalAmount);
            decimal dashDeliveryFeesRaw = dashSourceOrders.Sum(o => o.DeliveryFee);
            decimal dashShippingAdjustmentRaw = dashSourceOrders.Sum(o => o.TotalAmount - Math.Max(0m, o.TotalAmount - o.DeliveryFee));
            decimal dashExShippingRaw = dashSourceOrders.Sum(o => Math.Max(0m, o.TotalAmount - o.DeliveryFee));

            var dashShippingRows = dashSourceOrders
                .Select(o =>
                {
                    decimal shipAdj = o.TotalAmount - Math.Max(0m, o.TotalAmount - o.DeliveryFee);
                    return new { Order = o, ShipAdj = shipAdj };
                })
                .Where(x => x.ShipAdj > 0m)
                .OrderByDescending(x => ResolveDashboardStatusChangedAt(x.Order))
                .Select(x => ToRow(
                    x.Order,
                    ResolveDashboardStatusChangedAt(x.Order),
                    "StatusChangedAt",
                    signedImpact: -x.ShipAdj,
                    note: $"مصاريف الشحن المستبعدة من العمولة: {x.Order.DeliveryFee:N2} ج.م"))
                .ToList();

            var dashOutsideDeliveryRows = new List<CommissionAuditOrderRowDto>();
            decimal dashOutsideDeliveryRaw = 0m;

            foreach (var o in dashSourceOrders.OrderByDescending(ResolveDashboardStatusChangedAt))
            {
                var key = OrderKey(o);
                if (deliveredLedgerKeys.Contains(key))
                    continue;

                decimal netProd = Math.Max(0m, o.TotalAmount - o.DeliveryFee);
                dashOutsideDeliveryRaw += netProd;
                string delInfo = ledgerByKey.TryGetValue(key, out var ledg)
                    ? $"ظاهر في اللوحة (تاريخ الحالة {ResolveDashboardStatusChangedAt(o):yyyy-MM-dd}) لكن التسليم الفعلي ({ledg.DeliveryDateSource}) في {ledg.EffectiveDeliveryDate:yyyy-MM-dd}"
                    : $"تاريخ التسليم الفعلي ({(o.ActualDeliveryDate.HasValue ? o.ActualDeliveryDate.Value.ToString("yyyy-MM-dd") : "غير محدد")}) خارج الفترة";

                dashOutsideDeliveryRows.Add(ToRow(
                    o,
                    ledgerByKey.TryGetValue(key, out var l2) ? l2.EffectiveDeliveryDate : (o.ActualDeliveryDate ?? o.CreatedAt),
                    ledgerByKey.TryGetValue(key, out var l3) ? l3.DeliveryDateSource : "CreatedAt",
                    signedImpact: -netProd,
                    note: delInfo));
            }

            var statusShiftedRows = new List<CommissionAuditOrderRowDto>();
            decimal statusShiftedRaw = 0m;
            var partialReturnedDeliveredRows = new List<CommissionAuditOrderRowDto>();
            decimal partialReturnedDeliveredRaw = 0m;
            var returnedLaterRows = new List<CommissionAuditOrderRowDto>();
            decimal returnedLaterRaw = 0m;
            var deliveredAndReturnedSameRows = new List<CommissionAuditOrderRowDto>();
            decimal deliveredAndReturnedSameRaw = 0m;

            foreach (var l in deliveredLedgers)
            {
                var key = OrderKey(l.Order);
                if (dashByKey.ContainsKey(key))
                    continue;

                if (l.Order.Status == OrderStatus.Delivered)
                {
                    var sc = ResolveDashboardStatusChangedAt(l.Order);
                    statusShiftedRaw += l.NetProductsPaid;
                    statusShiftedRows.Add(ToRow(
                        l.Order,
                        l.EffectiveDeliveryDate,
                        l.DeliveryDateSource,
                        signedImpact: +l.NetProductsPaid,
                        itemsCountOverride: l.TotalItemsCount,
                        validHistoryDeliveredAt: l.ValidHistoryDeliveredAt,
                        note: $"تاريخ التسليم ({l.EffectiveDeliveryDate:yyyy-MM-dd}) داخل الفترة بينما تاريخ الحالة باللوحة ({sc:yyyy-MM-dd}) خارج الفترة"));
                }
                else if (l.Order.Status == OrderStatus.PartiallyReturned)
                {
                    partialReturnedDeliveredRaw += l.NetProductsPaid;
                    partialReturnedDeliveredRows.Add(ToRow(
                        l.Order,
                        l.EffectiveDeliveryDate,
                        l.DeliveryDateSource,
                        signedImpact: +l.NetProductsPaid,
                        itemsCountOverride: l.TotalItemsCount,
                        validHistoryDeliveredAt: l.ValidHistoryDeliveredAt,
                        note: "الطلب مسجل حالياً (مرتجع جزئي) لذا لا يظهر ضمن تبويب تم التوصيل باللوحة؛ يتم احتساب تسليمه أولاً ثم خصم القطع المرتجعة"));
                }
                else
                {
                    bool hasRetInPeriod = l.ReturnEvents.Any(r => r.ReturnDate >= effStart && r.ReturnDate < effEndExclusive);
                    if (hasRetInPeriod)
                    {
                        deliveredAndReturnedSameRaw += l.NetProductsPaid;
                        deliveredAndReturnedSameRows.Add(ToRow(
                            l.Order,
                            l.EffectiveDeliveryDate,
                            l.DeliveryDateSource,
                            signedImpact: +l.NetProductsPaid,
                            itemsCountOverride: l.TotalItemsCount,
                            validHistoryDeliveredAt: l.ValidHistoryDeliveredAt,
                            note: $"سُلّم واستُرجع داخل نفس الفترة (الحالة الحالية: {l.Order.Status})؛ يضاف هنا ثم يخصم في المرتجعات"));
                    }
                    else
                    {
                        DateTime? firstLaterRet = l.ReturnEvents.Count > 0 ? l.ReturnEvents.Min(r => r.ReturnDate) : null;
                        returnedLaterRaw += l.NetProductsPaid;
                        returnedLaterRows.Add(ToRow(
                            l.Order,
                            l.EffectiveDeliveryDate,
                            l.DeliveryDateSource,
                            signedImpact: +l.NetProductsPaid,
                            itemsCountOverride: l.TotalItemsCount,
                            validHistoryDeliveredAt: l.ValidHistoryDeliveredAt,
                            note: firstLaterRet.HasValue
                                ? $"سُلّم في هذه الفترة ثم ارتجع لاحقاً بتاريخ {firstLaterRet.Value:yyyy-MM-dd} (تختفي من تم التوصيل باللوحة عند تصفية الحالة الحالية)"
                                : $"سُلّم في هذه الفترة ثم تغيرت حالته إلى {l.Order.Status} في فترة لاحقة"));
                    }
                }
            }

            // Detect status date shifts between EffectiveDeliveryDate and Dashboard StatusChangedAt (or missing ActualDeliveryDate on D_dash)
            var shiftedDateWarningRows = new List<CommissionAuditOrderRowDto>();
            var shiftedWarningKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var o in dashSourceOrders)
            {
                var key = OrderKey(o);
                if (!o.ActualDeliveryDate.HasValue && deliveredLedgers.All(l => OrderKey(l.Order) != key))
                {
                    missingActualDateRows.Add(ToRow(
                        o,
                        ResolveDashboardStatusChangedAt(o),
                        "StatusChangedAt",
                        signedImpact: Math.Max(0m, o.TotalAmount - o.DeliveryFee),
                        note: "طلب في لوحة تم التوصيل بدون تاريخ توصيل فعلي (ActualDeliveryDate)"));
                }

                var sc = ResolveDashboardStatusChangedAt(o);
                DateTime effDel = ledgerByKey.TryGetValue(key, out var lMatch)
                    ? lMatch.EffectiveDeliveryDate
                    : (o.ActualDeliveryDate ?? o.CreatedAt);
                if (sc.Date != effDel.Date && shiftedWarningKeys.Add(key))
                {
                    shiftedDateWarningRows.Add(ToRow(
                        o,
                        effDel,
                        lMatch?.DeliveryDateSource ?? "ActualDeliveryDate",
                        signedImpact: Math.Max(0m, o.TotalAmount - o.DeliveryFee),
                        note: $"تاريخ الحالة باللوحة ({sc:yyyy-MM-dd}) يختلف عن تاريخ التوصيل الفعلي ({effDel:yyyy-MM-dd})"));
                }
            }

            foreach (var l in deliveredLedgers.Where(x => x.Order.Status == OrderStatus.Delivered))
            {
                var key = OrderKey(l.Order);
                var sc = ResolveDashboardStatusChangedAt(l.Order);
                if (sc.Date != l.EffectiveDeliveryDate.Date && shiftedWarningKeys.Add(key))
                {
                    shiftedDateWarningRows.Add(ToRow(
                        l.Order,
                        l.EffectiveDeliveryDate,
                        l.DeliveryDateSource,
                        signedImpact: l.NetProductsPaid,
                        validHistoryDeliveredAt: l.ValidHistoryDeliveredAt,
                        note: $"تاريخ الحالة باللوحة ({sc:yyyy-MM-dd}) يختلف عن تاريخ التوصيل الفعلي ({l.EffectiveDeliveryDate:yyyy-MM-dd})"));
                }
            }

            // Detect suspicious courier -RTN records with positive COD and ShippingType != "AS" inside period
            var suspiciousRtnRows = commContext.RtnOrders
                .Where(rtn => rtn.Source == OrderSource.Website &&
                              rtn.Status == OrderStatus.Returned &&
                              rtn.TotalAmount > 0m &&
                              !string.Equals(rtn.ShippingType, "AS", StringComparison.OrdinalIgnoreCase) &&
                              rtn.CreatedAt >= effStart &&
                              rtn.CreatedAt < effEndExclusive)
                .OrderByDescending(r => r.CreatedAt)
                .Select(r => ToRow(
                    r,
                    r.CreatedAt,
                    "CourierRtnOrder.CreatedAt",
                    signedImpact: 0m,
                    note: $"إشعار -RTN بمبلغ تحصيل موجب ({r.TotalAmount:N2}) ونوع شحن ({r.ShippingType ?? "-"}) — يُراجع يدوياً مع شركة الشحن"))
                .ToList();

            if (missingActualDateRows.Count > 0)
            {
                warnings.Add(new CommissionAuditWarningDto(
                    Code: "DeliveredMissingActualDate",
                    Severity: "warning",
                    TitleAr: "طلبات مسلمة بدون تاريخ توصيل فعلي مسجل",
                    TitleEn: "Delivered orders missing ActualDeliveryDate",
                    DescriptionAr: "هذه الطلبات اعتمدت على سجل تغيير الحالة أو تاريخ الإنشاء لأن حقل تاريخ التوصيل الفعلي فارغ.",
                    DescriptionEn: "ActualDeliveryDate is null; commission calculation fell back to StatusHistory or CreatedAt.",
                    Count: missingActualDateRows.Count,
                    Orders: missingActualDateRows));
            }

            if (fallbackReturnDateRows.Count > 0)
            {
                warnings.Add(new CommissionAuditWarningDto(
                    Code: "ReturnedMissingReturnHistory",
                    Severity: "warning",
                    TitleAr: "مرتجعات بدون تاريخ استلام/حالة موثق",
                    TitleEn: "Returns using fallback timestamp",
                    DescriptionAr: "مرتجعات تم تحديد تاريخ خصمها من UpdatedAt أو تاريخ التسليم لعدم وجود سجل حالة مرتجع أو تاريخ استلام بالمخزن.",
                    DescriptionEn: "Return date relied on UpdatedAt or delivery date because StatusHistory and ReceivedAtWarehouseAt were missing.",
                    Count: fallbackReturnDateRows.Count,
                    Orders: fallbackReturnDateRows));
            }

            if (shiftedDateWarningRows.Count > 0)
            {
                warnings.Add(new CommissionAuditWarningDto(
                    Code: "PaymentHistoryShiftedStatusDate",
                    Severity: "info",
                    TitleAr: "طلبات يختلف فيها تاريخ الحالة عن تاريخ التوصيل الفعلي",
                    TitleEn: "Orders where StatusChangedAt differs from ActualDeliveryDate",
                    DescriptionAr: "يحدث عادة عند تعديل الطلب أو تسجيل تحصيل لاحق لطلب تم تسليمه مسبقاً، ما يغيّر ظهور الطلب في فلتر تاريخ الحالة بلوحة المتجر.",
                    DescriptionEn: "StatusChangedAt differs from ActualDeliveryDate (often due to a later payment or update touching the order).",
                    Count: shiftedDateWarningRows.Count,
                    Orders: shiftedDateWarningRows));
            }

            if (suspiciousRtnRows.Count > 0)
            {
                warnings.Add(new CommissionAuditWarningDto(
                    Code: "CourierRtnWithPositiveCod",
                    Severity: "warning",
                    TitleAr: "شحنات مرتجع (-RTN) بقيمة تحصيل موجبة",
                    TitleEn: "Courier -RTN orders with positive COD amount",
                    DescriptionAr: "سجلات -RTN في هذه الفترة ذات إجمالي موجب وليست من نوع استلام جزئي/شحن خاص (AS) — مستبعدة من الاستدلال التلقائي ويجب مراجعتها.",
                    DescriptionEn: "-RTN settlement orders with positive TotalAmount and ShippingType != AS were excluded from auto-delivery inference.",
                    Count: suspiciousRtnRows.Count,
                    Orders: suspiciousRtnRows));
            }

            decimal reconciledGrossFromBridge =
                dashExShippingRaw
                - dashOutsideDeliveryRaw
                + statusShiftedRaw
                + partialReturnedDeliveredRaw
                + returnedLaterRaw
                + deliveredAndReturnedSameRaw;

            decimal reconciledReturnsFromBridge =
                samePeriodReturnsRaw + priorPeriodReturnsRaw + otherPeriodReturnsRaw;

            decimal reconciledNetSales = Math.Max(0m, Math.Round(reconciledGrossFromBridge - reconciledReturnsFromBridge, 2));
            decimal variance = Math.Round(calc.RelevantSales - reconciledNetSales, 2);

            var bridgeSteps = new List<CommissionReconciliationStepDto>
            {
                new(
                    Key: "dash_delivered_gross",
                    LabelAr: "المبيعات المحصلة في لوحة المتجر (تاريخ الحالة = تم التوصيل، شامل الشحن)",
                    LabelEn: "Store Dashboard Collected Sales (StatusChangedAt in period, incl. shipping)",
                    Count: dashSourceOrders.Count,
                    Amount: Math.Round(dashGrossAmount, 2),
                    Sign: 0,
                    Orders: new List<CommissionAuditOrderRowDto>()
                ),
                new(
                    Key: "minus_shipping_fees",
                    LabelAr: "يُخصم: مصاريف الشحن (العمولة تُحتسب على صافي البضاعة بدون الشحن)",
                    LabelEn: "Less: Shipping Fees (commission applies to merchandise net sales ex-shipping)",
                    Count: dashShippingRows.Count,
                    Amount: Math.Round(dashShippingAdjustmentRaw, 2),
                    Sign: -1,
                    Orders: dashShippingRows
                ),
                new(
                    Key: "minus_dash_delivery_outside_period",
                    LabelAr: "يُخصم: طلبات ظاهرة بلوحة الفترة لكن تاريخ توصيلها الفعلي خارج الفترة",
                    LabelEn: "Less: Orders shown in Dashboard period whose actual delivery date is outside period",
                    Count: dashOutsideDeliveryRows.Count,
                    Amount: Math.Round(dashOutsideDeliveryRaw, 2),
                    Sign: -1,
                    Orders: dashOutsideDeliveryRows
                ),
                new(
                    Key: "plus_delivered_status_shifted",
                    LabelAr: "يُضاف: طلبات سُلمت فعلياً داخل الفترة بينما تاريخ الحالة باللوحة بفترة أخرى",
                    LabelEn: "Plus: Delivered within period whose Dashboard StatusChangedAt fell outside period",
                    Count: statusShiftedRows.Count,
                    Amount: Math.Round(statusShiftedRaw, 2),
                    Sign: 1,
                    Orders: statusShiftedRows
                ),
                new(
                    Key: "plus_partially_returned_delivered",
                    LabelAr: "يُضاف: طلبات سُلمت في الفترة وحالتها الحالية (مرتجع جزئي) قبل خصم القطع المرتجعة",
                    LabelEn: "Plus: Delivered within period currently Marked PartiallyReturned (before item return deduction)",
                    Count: partialReturnedDeliveredRows.Count,
                    Amount: Math.Round(partialReturnedDeliveredRaw, 2),
                    Sign: 1,
                    Orders: partialReturnedDeliveredRows
                ),
                new(
                    Key: "plus_delivered_returned_later",
                    LabelAr: "يُضاف: طلبات سُلمت في الفترة ثم استُرجعت في فترة لاحقة",
                    LabelEn: "Plus: Delivered within period and returned in a subsequent period",
                    Count: returnedLaterRows.Count,
                    Amount: Math.Round(returnedLaterRaw, 2),
                    Sign: 1,
                    Orders: returnedLaterRows
                ),
                new(
                    Key: "plus_delivered_returned_same_period",
                    LabelAr: "يُضاف: طلبات سُلمت واستُرجعت في نفس الفترة (إثبات التسليم قبل خصم المرتجع)",
                    LabelEn: "Plus: Delivered and returned within the same period (gross delivery before return deduction)",
                    Count: deliveredAndReturnedSameRows.Count,
                    Amount: Math.Round(deliveredAndReturnedSameRaw, 2),
                    Sign: 1,
                    Orders: deliveredAndReturnedSameRows
                ),
                new(
                    Key: "subtotal_pool_gross",
                    LabelAr: "= إجمالي مبيعات المتجر المسلّمة المحتسبة في العمولة (بدون الشحن)",
                    LabelEn: "= Total Commissionable Delivered Merchandise Sales (ex-shipping)",
                    Count: poolDeliveredCount,
                    Amount: Math.Round(poolGrossRaw, 2),
                    Sign: 0,
                    Orders: new List<CommissionAuditOrderRowDto>()
                ),
                new(
                    Key: "minus_same_period_returns",
                    LabelAr: "يُخصم: مرتجعات خلال الفترة لطلبات سُلمت في نفس الفترة",
                    LabelEn: "Less: Returns during period for orders delivered in the same period",
                    Count: samePeriodReturnRows.Count,
                    Amount: Math.Round(samePeriodReturnsRaw, 2),
                    Sign: -1,
                    Orders: samePeriodReturnRows
                ),
                new(
                    Key: "minus_prior_period_returns",
                    LabelAr: "يُخصم: مرتجعات خلال الفترة لطلبات كانت مسلّمة في فترات سابقة",
                    LabelEn: "Less: Returns during period for orders delivered in prior periods",
                    Count: priorPeriodReturnRows.Count,
                    Amount: Math.Round(priorPeriodReturnsRaw, 2),
                    Sign: -1,
                    Orders: priorPeriodReturnRows
                )
            };

            if (otherPeriodReturnRows.Count > 0)
            {
                bridgeSteps.Add(new CommissionReconciliationStepDto(
                    Key: "minus_other_period_returns",
                    LabelAr: "يُخصم: مرتجعات خلال الفترة لطلبات تاريخ تسليمها مسجل بعد الفترة",
                    LabelEn: "Less: Returns during period for orders dated after period end",
                    Count: otherPeriodReturnRows.Count,
                    Amount: Math.Round(otherPeriodReturnsRaw, 2),
                    Sign: -1,
                    Orders: otherPeriodReturnRows
                ));
            }

            bridgeSteps.Add(new CommissionReconciliationStepDto(
                Key: "result_reconciled_net",
                LabelAr: "= صافي المبيعات الخاضع للعمولة",
                LabelEn: "= Reconciled Commission Net Sales",
                Count: poolDeliveredCount,
                Amount: reconciledNetSales,
                Sign: 0,
                Orders: new List<CommissionAuditOrderRowDto>()
            ));

            bridge = new CommissionReconciliationBridgeDto(
                DashboardDeliveredCount: dashSourceOrders.Count,
                DashboardDeliveredGrossAmount: Math.Round(dashGrossAmount, 2),
                DashboardDeliveryFeesAmount: Math.Round(dashDeliveryFeesRaw, 2),
                DashboardDeliveredExShippingAmount: Math.Round(dashExShippingRaw, 2),
                ReconciledNetCount: poolDeliveredCount,
                ReconciledNetSales: reconciledNetSales,
                Variance: variance,
                BasisNote: "تبدأ المطابقة من رقم «تم التوصيل / المبيعات المحصلة» في لوحة المتجر عند التصفية بـ (تاريخ الحالة = الفترة) ثم تعالج الشحن وفروق التواريخ والمرتجعات الجزئية ومرتجعات ما بعد التسليم وصولاً إلى صافي العمولة بدقة.",
                Steps: bridgeSteps
            );
        }
        else
        {
            List<Order> empOrders;
            if (calc.IsGroup && group != null)
            {
                var memberUserIds = group.Members.Select(m => m.AppUserId).Where(id => !string.IsNullOrEmpty(id)).ToHashSet();
                var memberIds = group.Members.Select(m => m.Id.ToString()).ToHashSet();
                empOrders = commContext.Orders.Where(o =>
                    !o.OrderNumber.EndsWith("-RTN", StringComparison.OrdinalIgnoreCase) &&
                    o.CreatedAt >= effStart && o.CreatedAt < effEndExclusive &&
                    ((o.SalesPersonId != null && memberUserIds.Contains(o.SalesPersonId)) ||
                     (o.SalesPersonId != null && memberIds.Contains(o.SalesPersonId)))
                ).ToList();
            }
            else
            {
                empOrders = CommissionCalculator.FilterEmployeeOrdersForServiceWindow(
                    commContext.Orders, emp, commContext.StartOfPeriod, commContext.EndOfPeriodExclusive, isStoreComm: false);
            }

            decimal totalAdded = 0m;
            foreach (var o in empOrders.OrderByDescending(x => x.CreatedAt))
            {
                decimal contribution = CommissionCalculator.CalculateSingleNonStoreOrderContribution(o, calc.Basis);
                totalAdded += contribution;
                string? rowNote = o.Status == OrderStatus.Cancelled
                    ? "ملغى - مستبعد"
                    : o.Status == OrderStatus.Returned
                        ? "مرتجع بالكامل - مستبعد"
                        : null;
                nonStoreRows.Add(ToRow(o, o.CreatedAt, "CreatedAt", contribution, note: rowNote));
            }

            poolGrossRaw = totalAdded;
            poolNetRaw = totalAdded;
            poolDeliveredCount = empOrders.Count;
        }

        return new CommissionAuditReportDto(
            EmployeeId: emp.Id,
            EmployeeName: emp.Name,
            EmployeeNumber: emp.EmployeeNumber,
            JobTitle: emp.JobTitle,
            DepartmentName: emp.Department?.Name,
            CostCenter: emp.CostCenter?.ToString(),
            PeriodStart: effStart.Date,
            PeriodEndInclusive: effEndExclusive.AddDays(-1).Date,
            CommissionMode: calc.IsStoreBasis ? "StorePool" : "EmployeeSales",
            IsGroup: calc.IsGroup,
            GroupName: calc.GroupName,
            GroupMemberCount: groupMemberCount,
            CommissionSchemeId: schemeId,
            Type: calc.Type,
            Basis: calc.Basis,
            DefaultRate: calc.DefaultRate,
            TargetAmount: targetAmount,
            EffectiveRate: calc.AppliedRate,
            PoolGrossSales: Math.Round(poolGrossRaw, 2),
            PoolReturnDeductions: Math.Round(poolReturnsRaw, 2),
            PoolNetSales: Math.Round(poolNetRaw, 2),
            PoolDeliveredCount: poolDeliveredCount,
            PoolReturnCount: poolReturnCount,
            RelevantSales: calc.RelevantSales,
            EarnedCommission: calc.EarnedCommission,
            CalculationExplanation: calc.AuditNote,
            DeliveredOrders: deliveredRows,
            ReturnEvents: returnRows,
            NonStoreOrders: nonStoreRows,
            ReconciliationBridge: bridge,
            AuditWarnings: warnings);
    }
}
