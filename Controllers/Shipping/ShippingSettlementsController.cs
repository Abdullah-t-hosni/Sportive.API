using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Sportive.API.Data;
using Sportive.API.Models;
using Sportive.API.Utils;
using Sportive.API.Services;
using Sportive.API.Services.Shipping;
using Sportive.API.Interfaces;
using Sportive.API.DTOs;
using System.Security.Claims;

namespace Sportive.API.Controllers.Shipping;

[ApiController]
[Route("api/shipping-settlements")]
[Route("api/shippingsettlements")]
[Authorize(Policy = "AdminOnly")]
public class ShippingSettlementsController : ControllerBase
{
    private readonly AppDbContext _db;
    private readonly AccountingCoreService _accountingCore;
    private readonly IOrderService _orderService;
    private readonly IAccountingService _accounting;

    public ShippingSettlementsController(AppDbContext db, AccountingCoreService accountingCore, IOrderService orderService, IAccountingService accounting)
    {
        _db = db;
        _accountingCore = accountingCore;
        _orderService = orderService;
        _accounting = accounting;
    }

    private void RecordOrderStatusHistory(Order order, OrderStatus status, string note, DateTime timestamp)
    {
        var normalizedNote = string.IsNullOrWhiteSpace(note) ? null : note.Trim();
        var pendingDuplicate = _db.ChangeTracker.Entries<OrderStatusHistory>()
            .Any(e => e.State == EntityState.Added &&
                      e.Entity.OrderId == order.Id &&
                      e.Entity.Status == status &&
                      string.Equals(e.Entity.Note?.Trim(), normalizedNote, StringComparison.Ordinal));
        if (pendingDuplicate) return;

        var cutoff = timestamp.AddSeconds(-120);
        var recentDuplicate = _db.OrderStatusHistories
            .AsNoTracking()
            .Any(h => h.OrderId == order.Id &&
                      h.Status == status &&
                      h.CreatedAt >= cutoff &&
                      (normalizedNote == null ? (h.Note == null || h.Note == "") : h.Note == normalizedNote));
        if (recentDuplicate) return;

        _db.OrderStatusHistories.Add(new OrderStatusHistory
        {
            OrderId = order.Id,
            Status = status,
            Note = normalizedNote,
            ChangedByUserId = User?.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value ?? "system",
            ChangedByName = User?.FindFirst(System.Security.Claims.ClaimTypes.Name)?.Value ?? "CourierExcel",
            CreatedAt = timestamp
        });
    }




    [HttpGet("pending/{companyId}")]
    public async Task<IActionResult> GetPendingSettlements(int companyId, [FromQuery] string statusFilter = "pending")
    {
        try
        {
            return await FetchSettlementOrdersAsync(companyId, statusFilter);
        }
        catch (Exception ex) when (ex.Message.Contains("CourierSettlementReference"))
        {
            try
            {
                await _db.Database.ExecuteSqlRawAsync("ALTER TABLE `Orders` ADD COLUMN `CourierSettlementReference` longtext NULL;");
            }
            catch { }
            return await FetchSettlementOrdersAsync(companyId, statusFilter);
        }
    }

    private async Task<IActionResult> FetchSettlementOrdersAsync(int companyId, string statusFilter)
    {
        await CourierSettlementRepairHelper.RepairCorruptedFlagsOncePerTenantAsync(_db);

        var validStatuses = new[] { 
            OrderStatus.Delivered, 
            OrderStatus.Returned, 
            OrderStatus.PartiallyReturned, 
            OrderStatus.ReturnInShipping 
        };
        // المرتجعات القابلة للتسوية فعلياً: فقط ما وصل المخزن (Returned/PartiallyReturned) أو أُغلق كفقد/تعويض (CourierCompensated = 11)
        // أما ReturnInShipping فيُعرض كمعلّق بانتظار استلام المخزن (غير قابل للتسوية) حتى لا يظهر خطأً كـ "غير موجود بالسيستم" عند مطابقة الشيت
        var settleableReturnStatuses = new[] { 
            OrderStatus.Returned, 
            OrderStatus.PartiallyReturned 
        };
        var allReturnStatuses = new[] { 
            OrderStatus.Returned, 
            OrderStatus.PartiallyReturned, 
            OrderStatus.ReturnInShipping 
        };

        var company = await _db.ShippingCompanies.FindAsync(companyId);
        bool isAsCompany = company != null && (company.NameAr.Contains("AS") || company.NameAr.Contains("A&S") || (company.NameEn != null && (company.NameEn.Contains("AS") || company.NameEn.Contains("A&S"))));
        bool isBostaCompany = company != null && (company.IntegrationType == ShippingIntegrationType.Bosta || company.NameAr.Contains("بوسطة") || (company.NameEn != null && company.NameEn.Contains("Bosta")));
        bool isPrimaryBosta = isBostaCompany && (await GetPrimaryBostaCompanyIdAsync() == companyId);
        
        var q = _db.Orders
            .Include(o => o.Customer)
            .Where(o => o.FulfillmentType != FulfillmentType.Pickup &&
                        o.ShippingType != "Pickup" &&
                        (o.ShippingCompanyId == companyId || 
                         (isPrimaryBosta && o.ShippingCompanyId == null && (o.ShippingType == "Bosta" || o.BostaTrackingNumber != null || o.BostaDeliveryId != null || (o.ShippingCarrierName != null && (o.ShippingCarrierName.Contains("بوسطة") || o.ShippingCarrierName.Contains("Bosta"))))) ||
                         (isAsCompany && o.ShippingCompanyId == null && o.ShippingType != "Bosta" && o.BostaDeliveryId == null && o.BostaTrackingNumber == null && (o.ShippingCarrierName == null || (!o.ShippingCarrierName.Contains("الجوهري") && !o.ShippingCarrierName.Contains("بوسطة") && !o.ShippingCarrierName.Contains("Bosta") && !o.ShippingCarrierName.Contains("استلام") && !o.ShippingCarrierName.Contains("فرع"))))) && 
                        (validStatuses.Contains(o.Status) || (int)o.Status == 11) &&
                        o.Source != OrderSource.POS);

        if (statusFilter == "pending")
        {
            // إما طلب لم يُسوّى مطلقاً، أو طلب تم تسليم وتسوية توصيله سابقاً ثم أصبح مرتجعاً ولم تتم تسوية مرتجعه بعد
            // استبعاد الطلب الأصلي إذا كان له سجل مرتجع مستقل (-RTN)، واستبعاد سجل -RTN إذا كان طلبه الأصلي غير مسوّى توصيل بعد أو مسوّى المرتجع بالفعل
            q = q.Where(o =>
                (o.IsSettledWithCourier == false &&
                 !(o.OrderNumber.EndsWith("-RTN") &&
                   _db.Orders.Any(p => p.Status != OrderStatus.Cancelled &&
                                       p.OrderNumber + "-RTN" == o.OrderNumber &&
                                       (!p.IsSettledWithCourier || p.IsReturnSettledWithCourier))))
                ||
                (o.IsSettledWithCourier == true &&
                 o.IsReturnSettledWithCourier == false &&
                 !o.OrderNumber.EndsWith("-RTN") &&
                 (allReturnStatuses.Contains(o.Status) || (int)o.Status == 11) &&
                 !_db.Orders.Any(r => r.Status != OrderStatus.Cancelled && r.OrderNumber == o.OrderNumber + "-RTN")));
        }
        else if (statusFilter == "settled")
        {
            q = q.Where(o => o.IsSettledWithCourier == true && 
                             (!allReturnStatuses.Contains(o.Status) && (int)o.Status != 11
                              || o.IsReturnSettledWithCourier == true
                              || (!o.OrderNumber.EndsWith("-RTN") && _db.Orders.Any(r => r.Status != OrderStatus.Cancelled && r.OrderNumber == o.OrderNumber + "-RTN"))));
        }

        var rawOrders = await q
            .OrderByDescending(o => o.CourierSettlementDate)
            .ThenByDescending(o => o.ActualDeliveryDate ?? o.UpdatedAt)
            .Select(o => new {
                o.Id,
                o.OrderNumber,
                CustomerName = o.Customer.FullName,
                o.TotalAmount,
                o.PaidAmount,
                o.PaymentStatus,
                DeliveryDate = o.ActualDeliveryDate ?? o.UpdatedAt,
                ActualDeliveryDate = o.ActualDeliveryDate,
                CreatedAt = o.CreatedAt,
                o.ShippingTrackingNumber,
                o.BostaTrackingNumber,
                o.BostaShipmentStatus,
                o.ReturnActualDeliveryCost,
                o.ActualDeliveryCost,
                o.DeliveryFee,
                o.IsSettledWithCourier,
                o.IsReturnSettledWithCourier,
                o.CourierSettlementDate,
                o.CourierSettlementReference,
                o.Status,
                o.PaymentMethod,
                HasRtnChild = !o.OrderNumber.EndsWith("-RTN") &&
                              _db.Orders.Any(r => r.Status != OrderStatus.Cancelled && r.OrderNumber == o.OrderNumber + "-RTN"),
                ParentStatus = o.OrderNumber.EndsWith("-RTN")
                    ? _db.Orders
                        .Where(p => p.Status != OrderStatus.Cancelled && p.OrderNumber + "-RTN" == o.OrderNumber)
                        .Select(p => (OrderStatus?)p.Status)
                        .FirstOrDefault()
                    : (OrderStatus?)null,
                ParentHasWarehouseReceipt = o.OrderNumber.EndsWith("-RTN") &&
                    _db.ReturnExchangeRequests.Any(r => r.ReceivedAtWarehouseAt != null && r.Order.OrderNumber + "-RTN" == o.OrderNumber)
            })
            .ToListAsync();

        var orders = rawOrders.Select(o =>
        {
            bool isReturnStatus = allReturnStatuses.Contains(o.Status) || (int)o.Status == 11;
            bool isPendingReturnSettlement =
                o.IsSettledWithCourier &&
                !o.IsReturnSettledWithCourier &&
                !o.OrderNumber.EndsWith("-RTN", StringComparison.OrdinalIgnoreCase) &&
                isReturnStatus &&
                !o.HasRtnChild;

            bool parentConfirmedOrLost = !o.ParentStatus.HasValue ||
                o.ParentHasWarehouseReceipt ||
                settleableReturnStatuses.Contains(o.ParentStatus.Value) ||
                (int)o.ParentStatus.Value == 11;

            bool isUnsettledRow = isPendingReturnSettlement || !o.IsSettledWithCourier;
            bool awaitingWarehouseReceipt = isUnsettledRow && (
                o.Status == OrderStatus.ReturnInShipping ||
                (o.OrderNumber.EndsWith("-RTN", StringComparison.OrdinalIgnoreCase) && !parentConfirmedOrLost)
            );

            decimal remainingCod = (o.PaidAmount > 0 && o.PaidAmount < o.TotalAmount)
                ? Math.Max(0m, Math.Round(o.TotalAmount - o.PaidAmount, 2))
                : o.TotalAmount;

            return new
            {
                o.Id,
                o.OrderNumber,
                o.CustomerName,
                TotalAmount = isPendingReturnSettlement ? 0m : remainingCod,
                o.DeliveryDate,
                o.ActualDeliveryDate,
                o.CreatedAt,
                o.ShippingTrackingNumber,
                o.BostaTrackingNumber,
                o.BostaShipmentStatus,
                ActualDeliveryCost = isPendingReturnSettlement
                    ? Math.Round((o.ReturnActualDeliveryCost.HasValue && o.ReturnActualDeliveryCost.Value > 0) ? o.ReturnActualDeliveryCost.Value : (o.ActualDeliveryCost > 0 ? o.ActualDeliveryCost : o.DeliveryFee), 2)
                    : Math.Round(o.ActualDeliveryCost == 0 ? o.DeliveryFee : o.ActualDeliveryCost, 2),
                o.DeliveryFee,
                IsSettledWithCourier = isPendingReturnSettlement ? false : o.IsSettledWithCourier,
                o.CourierSettlementDate,
                o.CourierSettlementReference,
                IsReturnSettlement = isPendingReturnSettlement || (o.OrderNumber.EndsWith("-RTN", StringComparison.OrdinalIgnoreCase) && o.TotalAmount == 0),
                AwaitingWarehouseReceipt = awaitingWarehouseReceipt,
                CanSettle = !awaitingWarehouseReceipt,
                Status = o.Status.ToString(),
                PaymentMethod = o.PaymentMethod.ToString()
            };
        }).ToList();

        return Ok(orders);
    }

    [HttpPost("prepare-excel-reconciliation")]
    public async Task<IActionResult> PrepareExcelReconciliation([FromBody] PrepareExcelReconciliationDto dto)
    {
        if (dto == null || dto.Rows == null || !dto.Rows.Any())
            return Ok(new List<object>());

        var company = await _db.ShippingCompanies.FindAsync(dto.ShippingCompanyId);
        if (company == null)
            return BadRequest("شركة الشحن غير موجودة.");

        bool isBosta = company.NameAr.Contains("بوسطة") || (company.NameEn != null && company.NameEn.Contains("Bosta"));
        bool isAs = company.NameAr.Contains("AS") || company.NameAr.Contains("A&S") || (company.NameEn != null && (company.NameEn.Contains("AS") || company.NameEn.Contains("A&S")));

        var validRows = dto.Rows
            .Where(r => !string.IsNullOrWhiteSpace(r.OrderRef) || !string.IsNullOrWhiteSpace(r.TrackingNumber))
            .ToList();

        var refList = validRows
            .Where(r => !string.IsNullOrWhiteSpace(r.OrderRef))
            .Select(r => r.OrderRef!.Trim().TrimStart('#'))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var trackList = validRows
            .Where(r => !string.IsNullOrWhiteSpace(r.TrackingNumber))
            .Select(r => r.TrackingNumber!.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        // 1. Query candidate orders from DB matching tracking numbers or exact order numbers
        var candidateOrders = await _db.Orders
            .Include(o => o.Customer)
            .Where(o => o.Source != OrderSource.POS &&
                        o.FulfillmentType != FulfillmentType.Pickup &&
                        o.ShippingType != "Pickup")
            .Where(o => (trackList.Contains(o.ShippingTrackingNumber) || trackList.Contains(o.BostaTrackingNumber) ||
                         refList.Contains(o.OrderNumber)))
            .ToListAsync();

        // 2. Fallback: check recent / unsettled orders for suffix or contains matches
        var existingIds = candidateOrders.Select(c => c.Id).ToHashSet();
        var recentOrders = await _db.Orders
            .Include(o => o.Customer)
            .Where(o => !existingIds.Contains(o.Id) && o.Source != OrderSource.POS && o.FulfillmentType != FulfillmentType.Pickup && o.ShippingType != "Pickup")
            .OrderByDescending(o => o.Id)
            .Take(1000)
            .ToListAsync();

        foreach (var extra in recentOrders)
        {
            bool matched = false;
            foreach (var row in validRows)
            {
                string refNo = row.OrderRef?.Trim().TrimStart('#') ?? "";
                string trk = row.TrackingNumber?.Trim() ?? "";
                if (!string.IsNullOrEmpty(refNo) && (extra.OrderNumber.Equals(refNo, StringComparison.OrdinalIgnoreCase) || 
                                                    extra.OrderNumber.EndsWith($"-{refNo}", StringComparison.OrdinalIgnoreCase) ||
                                                    refNo.EndsWith($"-{extra.OrderNumber}", StringComparison.OrdinalIgnoreCase)))
                {
                    matched = true;
                    break;
                }
                if (!string.IsNullOrEmpty(trk) && ((!string.IsNullOrEmpty(extra.BostaTrackingNumber) && extra.BostaTrackingNumber.Equals(trk, StringComparison.OrdinalIgnoreCase)) ||
                                                  (!string.IsNullOrEmpty(extra.ShippingTrackingNumber) && extra.ShippingTrackingNumber.Equals(trk, StringComparison.OrdinalIgnoreCase))))
                {
                    matched = true;
                    break;
                }
            }
            if (matched)
            {
                candidateOrders.Add(extra);
            }
        }

        var egyptNow = TimeHelper.GetEgyptTime();
        int preparedCount = 0;
        var pendingStatusTransitions = new List<(int OrderId, OrderStatus TargetStatus, string Note)>();
        var actorUserId = User?.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? "CourierExcel";
        var returnStatuses = new[]
        {
            OrderStatus.Returned,
            OrderStatus.PartiallyReturned,
            OrderStatus.ReturnInShipping
        };
        var candidateByNumber = candidateOrders
            .GroupBy(o => o.OrderNumber, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        foreach (var order in candidateOrders)
        {
            var matchingRow = validRows.FirstOrDefault(r => {
                string refNo = r.OrderRef?.Trim().TrimStart('#') ?? "";
                string trk = r.TrackingNumber?.Trim() ?? "";
                if (!string.IsNullOrEmpty(refNo) && (order.OrderNumber.Equals(refNo, StringComparison.OrdinalIgnoreCase) || 
                                                    order.OrderNumber.EndsWith($"-{refNo}", StringComparison.OrdinalIgnoreCase) ||
                                                    refNo.EndsWith($"-{order.OrderNumber}", StringComparison.OrdinalIgnoreCase)))
                    return true;
                if (!string.IsNullOrEmpty(trk) && ((!string.IsNullOrEmpty(order.BostaTrackingNumber) && order.BostaTrackingNumber.Equals(trk, StringComparison.OrdinalIgnoreCase)) ||
                                                  (!string.IsNullOrEmpty(order.ShippingTrackingNumber) && order.ShippingTrackingNumber.Equals(trk, StringComparison.OrdinalIgnoreCase))))
                    return true;
                return false;
            });

            if (matchingRow == null) continue;

            // Analyze sheet status safely (treat Arabic variants with/without hamza + blank return rows properly)
            string st = (matchingRow.SheetStatus ?? "").ToLowerInvariant();
            bool isReturnInSheet = st.Contains("return") || st.Contains("مرتجع") || st.Contains("إرجاع") ||
                                   st.Contains("ارجاع") || st.Contains("ارتجاع") || st.Contains("rto") ||
                                   st.Contains("reject") || st.Contains("رفض") || st.Contains("فشل") ||
                                   st.Contains("cancel") || st.Contains("ملغي");

            bool hasDeliverySettlement = order.IsSettledWithCourier ||
                                         !string.IsNullOrWhiteSpace(order.CourierSettlementReference) ||
                                         order.CourierSettlementDate.HasValue;
            bool hasReturnSettlement = order.IsReturnSettledWithCourier ||
                                       !string.IsNullOrWhiteSpace(order.ReturnCourierSettlementReference) ||
                                       order.ReturnCourierSettlementDate.HasValue;

            // 🔒 NEVER overwrite or un-settle orders that are already settled with accounting entries
            if (hasDeliverySettlement && (hasReturnSettlement || !isReturnInSheet))
                continue;

            // If this is a -RTN shadow order whose parent already closed both delivery & return settlement, sync and skip
            if (order.OrderNumber.EndsWith("-RTN", StringComparison.OrdinalIgnoreCase) && order.OrderNumber.Length > 4)
            {
                string parentNum = order.OrderNumber[..^4];
                candidateByNumber.TryGetValue(parentNum, out var parentOrder);
                parentOrder ??= await _db.Orders.AsNoTracking().FirstOrDefaultAsync(p => p.OrderNumber == parentNum && p.Status != OrderStatus.Cancelled);
                if (parentOrder != null && parentOrder.IsSettledWithCourier && parentOrder.IsReturnSettledWithCourier)
                {
                    if (CourierSettlementRepairHelper.SyncChildRtnFromSettledParent(order, parentOrder, egyptNow))
                        preparedCount++;
                    continue;
                }
            }

            // If order is delivery-settled and sheet reports a return, create/update -RTN child instead of corrupting parent flags
            // 🛡️ Only mark -RTN as settleable (Returned) if the parent order was actually received at warehouse or marked lost/compensated!
            if (isReturnInSheet && hasDeliverySettlement && !order.OrderNumber.EndsWith("-RTN", StringComparison.OrdinalIgnoreCase))
            {
                bool parentHasWhReceipt = await _db.ReturnExchangeRequests
                    .AsNoTracking()
                    .AnyAsync(r => r.OrderId == order.Id && r.ReceivedAtWarehouseAt != null);
                bool parentConfirmedOrLost = parentHasWhReceipt ||
                                             order.Status == OrderStatus.Returned ||
                                             order.Status == OrderStatus.PartiallyReturned ||
                                             (int)order.Status == 11;
                var rtnStatus = parentConfirmedOrLost ? OrderStatus.Returned : OrderStatus.ReturnInShipping;

                string rtnNum = $"{order.OrderNumber}-RTN";
                candidateByNumber.TryGetValue(rtnNum, out var rtnChild);
                rtnChild ??= await _db.Orders.FirstOrDefaultAsync(o => o.OrderNumber == rtnNum && o.Status != OrderStatus.Cancelled);

                if (rtnChild == null)
                {
                    rtnChild = new Order
                    {
                        OrderNumber = rtnNum,
                        CustomerId = order.CustomerId,
                        Source = order.Source,
                        ShippingCompanyId = company.Id,
                        ShippingCarrierName = company.NameAr,
                        ShippingType = isBosta ? "Bosta" : (isAs ? "AS" : company.NameAr),
                        ShippingTrackingNumber = !string.IsNullOrWhiteSpace(matchingRow.TrackingNumber) ? matchingRow.TrackingNumber.Trim() : order.ShippingTrackingNumber,
                        BostaTrackingNumber = isBosta && !string.IsNullOrWhiteSpace(matchingRow.TrackingNumber) ? matchingRow.TrackingNumber.Trim() : order.BostaTrackingNumber,
                        Status = rtnStatus,
                        PaymentMethod = order.PaymentMethod,
                        PaymentStatus = order.PaymentStatus,
                        TotalAmount = matchingRow.CodAmount ?? 0m,
                        DeliveryFee = order.DeliveryFee,
                        ActualDeliveryCost = matchingRow.ShippingCost.HasValue && matchingRow.ShippingCost.Value > 0 ? Math.Round(matchingRow.ShippingCost.Value, 2) : order.ActualDeliveryCost,
                        BranchId = order.BranchId,
                        WarehouseId = order.WarehouseId,
                        CreatedAt = egyptNow,
                        UpdatedAt = egyptNow,
                        IsSettledWithCourier = false,
                        AdminNotes = $"فاتورة تسوية مرتجع لشحنة #{order.OrderNumber}"
                    };
                    _db.Orders.Add(rtnChild);
                    candidateByNumber[rtnNum] = rtnChild;
                    preparedCount++;
                }
                else if (!rtnChild.IsSettledWithCourier)
                {
                    if (rtnChild.Status != rtnStatus)
                    {
                        rtnChild.Status = rtnStatus;
                        preparedCount++;
                    }
                    if (matchingRow.ShippingCost.HasValue && matchingRow.ShippingCost.Value > 0)
                    {
                        rtnChild.ActualDeliveryCost = Math.Round(matchingRow.ShippingCost.Value, 2);
                        preparedCount++;
                    }
                }
                continue;
            }

            // Link shipping company only on unsettled orders
            order.ShippingCompanyId = company.Id;
            order.ShippingCarrierName = company.NameAr;
            order.FulfillmentType = FulfillmentType.Delivery;
            if (isBosta) order.ShippingType = "Bosta";
            else if (isAs) order.ShippingType = "AS";
            else order.ShippingType = company.NameAr;

            if (!string.IsNullOrWhiteSpace(matchingRow.TrackingNumber))
            {
                order.ShippingTrackingNumber = matchingRow.TrackingNumber.Trim();
                if (isBosta) order.BostaTrackingNumber = matchingRow.TrackingNumber.Trim();
            }

            if (isReturnInSheet)
            {
                // 🛡️ Route returns through OrderService -> ReturnInShipping (creates SalesReturn on CourierInventory & awaits physical warehouse receipt!)
                if (!returnStatuses.Contains(order.Status) && order.Status != OrderStatus.Cancelled && order.Status != OrderStatus.CourierCompensated)
                {
                    pendingStatusTransitions.Add((order.Id, OrderStatus.ReturnInShipping, $"تحديث حالة الطلب إلى مرتجع لدى الشحن من شيت ({company.NameAr})"));
                }
            }
            else if (!string.IsNullOrWhiteSpace(matchingRow.SheetStatus))
            {
                if (order.Status != OrderStatus.Delivered && order.Status != OrderStatus.Returned && order.Status != OrderStatus.PartiallyReturned && order.Status != OrderStatus.ReturnInShipping && order.Status != OrderStatus.Cancelled && order.Status != OrderStatus.CourierCompensated)
                {
                    pendingStatusTransitions.Add((order.Id, OrderStatus.Delivered, $"تحديث حالة الطلب إلى تم التوصيل من شيت ({company.NameAr})"));
                }
            }

            if (matchingRow.ShippingCost.HasValue && matchingRow.ShippingCost.Value > 0)
            {
                if (order.IsSettledWithCourier && !order.IsReturnSettledWithCourier)
                    order.ReturnActualDeliveryCost = Math.Round(matchingRow.ShippingCost.Value, 2);
                else if (!order.IsSettledWithCourier)
                    order.ActualDeliveryCost = Math.Round(matchingRow.ShippingCost.Value, 2);
            }

            preparedCount++;
        }

        if (preparedCount > 0)
        {
            await _db.SaveChangesAsync();
        }

        // Execute all status transitions through OrderService so accounting entries (SalesReturn / DELV-CUST) & PaymentStatus stay 100% consistent
        foreach (var tr in pendingStatusTransitions)
        {
            try
            {
                await _orderService.UpdateOrderStatusAsync(tr.OrderId, new UpdateOrderStatusDto(tr.TargetStatus, tr.Note), actorUserId);
            }
            catch (Exception)
            {
                // Keep reconciliation resilient if an individual order has a restricted transition
            }
        }

        return await FetchSettlementOrdersAsync(dto.ShippingCompanyId, "pending");
    }

    [HttpPost("settle")]
    public async Task<IActionResult> SettleOrders([FromBody] SettleShippingRequest request)
    {
        var orderIds = request.Orders?.Select(o => o.OrderId).ToList() ?? request.OrderIds;
        if (orderIds == null || !orderIds.Any())
            return BadRequest("يجب تحديد الطلبات المراد تسويتها.");

        await CourierSettlementRepairHelper.RepairCorruptedFlagsOncePerTenantAsync(_db);
        int requestedCount = orderIds.Count; // عدد الطلبات المطلوبة من الفرونت

        var company = await _db.ShippingCompanies.FindAsync(request.ShippingCompanyId);
        if (company == null || company.AccountId == null)
            return BadRequest("شركة الشحن غير موجودة أو غير مربوطة بحساب في الدليل المحاسبي.");

        // 🔒 Hard Control: ممنوع تسوية أي مرتجع قبل استلامه فعلياً بالمخزن (Returned / PartiallyReturned) أو إغلاقه كفقد/تعويض شحن (CourierCompensated)
        var requestedOrderSnapshots = await _db.Orders
            .AsNoTracking()
            .Where(o => orderIds.Contains(o.Id))
            .Select(o => new { o.Id, o.OrderNumber, o.Status })
            .ToListAsync();

        var blockedUnreceivedReturns = requestedOrderSnapshots
            .Where(o => o.Status == OrderStatus.ReturnInShipping)
            .Select(o => o.OrderNumber)
            .ToList();

        var rtnShadowSnapshots = requestedOrderSnapshots
            .Where(o => o.Status != OrderStatus.ReturnInShipping && o.OrderNumber.EndsWith("-RTN", StringComparison.OrdinalIgnoreCase) && o.OrderNumber.Length > 4)
            .ToList();
        if (rtnShadowSnapshots.Any())
        {
            var rtnParentNums = rtnShadowSnapshots.Select(x => x.OrderNumber[..^4]).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var parentStatuses = await _db.Orders
                .AsNoTracking()
                .Where(p => p.Status != OrderStatus.Cancelled && rtnParentNums.Contains(p.OrderNumber))
                .Select(p => new
                {
                    p.OrderNumber,
                    p.Status,
                    HasWhReceipt = _db.ReturnExchangeRequests.Any(r => r.OrderId == p.Id && r.ReceivedAtWarehouseAt != null)
                })
                .ToListAsync();
            var parentStatusMap = parentStatuses.ToDictionary(p => p.OrderNumber, p => p, StringComparer.OrdinalIgnoreCase);

            foreach (var r in rtnShadowSnapshots)
            {
                if (parentStatusMap.TryGetValue(r.OrderNumber[..^4], out var pInfo) &&
                    !pInfo.HasWhReceipt &&
                    pInfo.Status != OrderStatus.Returned &&
                    pInfo.Status != OrderStatus.PartiallyReturned &&
                    (int)pInfo.Status != 11)
                {
                    blockedUnreceivedReturns.Add(r.OrderNumber);
                }
            }
        }

        if (blockedUnreceivedReturns.Any())
        {
            return BadRequest($"لا يمكن تسوية مرتجع قبل تأكيد استلامه فعلياً في المخزن أو إغلاقه كفقد/تعويض شحن. الطلبات المعلّقة لدى الشحن: {string.Join("، ", blockedUnreceivedReturns.Distinct())}");
        }

        // 🔒 Use execution strategy + DB transaction so JEs and order flags commit atomically.
        // Required when MySqlRetryingExecutionStrategy is configured.
        var strategy = _db.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync<IActionResult>(async () =>
        {
            using var transaction = await _db.Database.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted);
            try
            {

        bool isAsCompany = company != null && (company.NameAr.Contains("AS", StringComparison.OrdinalIgnoreCase) || company.NameAr.Contains("A&S", StringComparison.OrdinalIgnoreCase) || (company.NameEn != null && (company.NameEn.Contains("AS", StringComparison.OrdinalIgnoreCase) || company.NameEn.Contains("A&S", StringComparison.OrdinalIgnoreCase))));
        bool isBostaCompany = company != null && (company.IntegrationType == ShippingIntegrationType.Bosta || company.NameAr.Contains("بوسطة", StringComparison.OrdinalIgnoreCase) || (company.NameEn != null && company.NameEn.Contains("Bosta", StringComparison.OrdinalIgnoreCase)));
        bool canClaimNullCompany = isAsCompany || (isBostaCompany && await GetPrimaryBostaCompanyIdAsync() == company!.Id);

        // فقط المرتجعات المستلمة بالمخزن أو المعوّضة (CourierCompensated = 11) — ممنوع ReturnInShipping
        var returnStatuses = new[] { OrderStatus.Returned, OrderStatus.PartiallyReturned };

        var orders = await _db.Orders
            .Include(o => o.Customer)
            .Where(o => orderIds.Contains(o.Id) && 
                        o.Status != OrderStatus.ReturnInShipping &&
                        o.FulfillmentType != FulfillmentType.Pickup &&
                        o.ShippingType != "Pickup" &&
                        (o.ShippingCompanyId == request.ShippingCompanyId || (canClaimNullCompany && o.ShippingCompanyId == null)) &&
                        (!o.IsSettledWithCourier || (!o.IsReturnSettledWithCourier && (returnStatuses.Contains(o.Status) || (int)o.Status == 11))))
            .ToListAsync();

        var rtnCandidates = orders
            .Where(o => !o.IsSettledWithCourier && o.OrderNumber.EndsWith("-RTN", StringComparison.OrdinalIgnoreCase) && o.OrderNumber.Length > 4)
            .ToList();
        if (rtnCandidates.Count > 0)
        {
            var parentNums = rtnCandidates.Select(r => r.OrderNumber[..^4]).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var settledParentsMap = await _db.Orders
                .AsNoTracking()
                .Where(p => p.Status != OrderStatus.Cancelled && p.IsSettledWithCourier && p.IsReturnSettledWithCourier && parentNums.Contains(p.OrderNumber))
                .ToDictionaryAsync(p => p.OrderNumber, StringComparer.OrdinalIgnoreCase);

            bool healedAny = false;
            foreach (var r in rtnCandidates)
            {
                if (settledParentsMap.TryGetValue(r.OrderNumber[..^4], out var sp) &&
                    CourierSettlementRepairHelper.SyncChildRtnFromSettledParent(r, sp, TimeHelper.GetEgyptTime()))
                {
                    healedAny = true;
                    orders.Remove(r);
                }
            }
            if (healedAny && !orders.Any())
            {
                await _db.SaveChangesAsync();
                await transaction.CommitAsync();
                return BadRequest("تم تسوية مرتجعات هذه الطلبات مسبقاً على الطلبات الأصلية، وتم إغلاق السجلات المعلقة تلقائياً.");
            }
        }

        var extraAdjustments = (request.ExtraAdjustments ?? new List<ExtraSettlementAdjustmentDto>())
            .Where(x => x.ShippingCost > 0)
            .ToList();
        decimal extraShippingCost = Math.Round(extraAdjustments.Sum(x => x.ShippingCost), 2);

        if (!orders.Any() && extraShippingCost <= 0)
            return BadRequest("لا توجد طلبات متاحة للتسوية أو تم تسويتها مسبقاً.");

        // Get Store Settings for Delivery Expense Account
        var storeSettings = await _db.StoreInfo.AsNoTracking().FirstOrDefaultAsync(s => s.StoreConfigId == 1);
        string? deliveryExpenseAccount = storeSettings?.DeliveryAccountId;

        if (string.IsNullOrEmpty(deliveryExpenseAccount) || deliveryExpenseAccount == "511")
        {
            var mapDictTemp = await _accountingCore.GetSafeSystemMappingsAsync();
            if (mapDictTemp.TryGetValue(Utils.MappingKeys.DeliveryExpense.ToLower(), out var devAccId) && devAccId.HasValue)
            {
                deliveryExpenseAccount = $"ID:{devAccId.Value}";
            }
            else
            {
                var delAcc = await _db.Accounts.FirstOrDefaultAsync(a => a.Code == "5220706" || a.NameAr.Contains("مصروف خدمة التوصيل") || a.NameAr.Contains("مصاريف شحن") || a.NameAr.Contains("مصروف شحن") || a.NameAr.Contains("مصاريف توصيل"));
                if (delAcc != null)
                {
                    deliveryExpenseAccount = delAcc.IsLeaf ? $"ID:{delAcc.Id}" : delAcc.Code;
                }
                else
                {
                    var adminExp = await _db.Accounts.FirstOrDefaultAsync(a => a.Code == "522" || a.Code == "52" || a.Code == "51");
                    var newDelAcc = new Account
                    {
                        Code = "5220706",
                        NameAr = "مصروف خدمة التوصيل",
                        NameEn = "Delivery Service Expense",
                        Type = AccountType.Expense,
                        Nature = AccountNature.Debit,
                        Level = 3,
                        ParentId = adminExp?.Id,
                        IsLeaf = true,
                        AllowPosting = true,
                        IsSystem = true,
                        CreatedAt = TimeHelper.GetEgyptTime()
                    };
                    _db.Accounts.Add(newDelAcc);
                    await _db.SaveChangesAsync();
                    deliveryExpenseAccount = $"ID:{newDelAcc.Id}";
                }
            }
        }

        // Get Cash Account from TargetAccountId or System Mapping (Website / Online Store Branch)
        string cashAccountCode;
        if (request.TargetAccountId.HasValue && request.TargetAccountId.Value > 0)
        {
            cashAccountCode = $"ID:{request.TargetAccountId.Value}";
        }
        else
        {
            var mapDict = await _accountingCore.GetSafeSystemMappingsAsync();
            cashAccountCode = await _accountingCore.GetMappedCashAccountAsync(request.Method, OrderSource.Website, mapDict);
        }

        var timestamp = DateTime.Now.ToString("yyyyMMddHHmmss");
        var collectionRef = $"SETTLE-COLLECTION-{company.Id}-{timestamp}";

        // 🛡️ Idempotency: if a JE with this exact batch ref already exists, the settlement already ran.
        // This prevents double-posting if the client retries after a timeout.
        var alreadyExists = await _db.JournalEntries
            .AnyAsync(j => j.Reference != null && j.Reference.StartsWith($"SETTLE-EXP-{company.Id}-{timestamp}"));
        if (alreadyExists)
            return Ok(new { success = true, totalSettled = (decimal)0, count = 0, alreadyProcessed = true });

        // Update shipping costs, set settlement flag and batch reference
        foreach (var order in orders)
        {
            var reqOrder = request.Orders?.FirstOrDefault(o => o.OrderId == order.Id);
            bool isSecondReturn = order.IsSettledWithCourier && !order.IsReturnSettledWithCourier && 
                (returnStatuses.Contains(order.Status) || (int)order.Status == 11);

            if (isSecondReturn)
            {
                order.IsReturnSettledWithCourier = true;
                order.ReturnCourierSettlementDate = TimeHelper.GetEgyptTime();
                order.ReturnCourierSettlementReference = collectionRef;
                decimal cost = reqOrder != null && reqOrder.ActualDeliveryCost > 0 
                    ? reqOrder.ActualDeliveryCost 
                    : ((order.ReturnActualDeliveryCost.HasValue && order.ReturnActualDeliveryCost.Value > 0) ? order.ReturnActualDeliveryCost.Value : (order.ActualDeliveryCost > 0 ? order.ActualDeliveryCost : order.DeliveryFee));
                order.ReturnActualDeliveryCost = Math.Round(cost, 2);
            }
            else
            {
                decimal cost = reqOrder != null && reqOrder.ActualDeliveryCost > 0
                    ? reqOrder.ActualDeliveryCost
                    : (order.ActualDeliveryCost > 0 ? order.ActualDeliveryCost : order.DeliveryFee);
                order.ActualDeliveryCost = Math.Round(cost, 2);

                order.IsSettledWithCourier = true;
                order.CourierSettlementDate = TimeHelper.GetEgyptTime();
                order.CourierSettlementReference = collectionRef;

                // إذا كان الطلب مسوّى كمرتجع (أو فاتورة -RTN مستقلة، أو مرتجع/جزئي/لدى الشحن)، تُغلق تسوية مرتجعه فوراً مع هذه الحركة
                // بغض النظر عن مبلغ التحصيل (مثل رسوم شحن أو فلكس شيب) أو وجود تاريخ تسليم سابق
                if (order.OrderNumber.EndsWith("-RTN", StringComparison.OrdinalIgnoreCase) ||
                    returnStatuses.Contains(order.Status) ||
                    (int)order.Status == 11)
                {
                    order.IsReturnSettledWithCourier = true;
                    order.ReturnCourierSettlementDate = order.CourierSettlementDate;
                    order.ReturnCourierSettlementReference = collectionRef;
                    order.ReturnActualDeliveryCost = order.ActualDeliveryCost;
                }
            }
        }

        // إذا شملت التسوية فواتير -RTN مستقلة، أغلق أيضاً علم المرتجع على الطلبات الأصلية المرتبطة بها
        var settledRtnParentNumbers = orders
            .Where(o => o.OrderNumber.EndsWith("-RTN", StringComparison.OrdinalIgnoreCase) && o.OrderNumber.Length > 4)
            .Select(o => o.OrderNumber[..^4])
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (settledRtnParentNumbers.Count > 0)
        {
            var settledParents = await _db.Orders
                .Where(p => p.IsSettledWithCourier && !p.IsReturnSettledWithCourier && settledRtnParentNumbers.Contains(p.OrderNumber))
                .ToListAsync();
            foreach (var p in settledParents)
            {
                var matchingRtn = orders.FirstOrDefault(r => r.OrderNumber.Equals(p.OrderNumber + "-RTN", StringComparison.OrdinalIgnoreCase));
                p.IsReturnSettledWithCourier = true;
                p.ReturnCourierSettlementDate = matchingRtn?.CourierSettlementDate ?? TimeHelper.GetEgyptTime();
                p.ReturnCourierSettlementReference = $"RTN-CHILD:{collectionRef}";
                if ((!p.ReturnActualDeliveryCost.HasValue || p.ReturnActualDeliveryCost.Value == 0) && matchingRtn != null)
                    p.ReturnActualDeliveryCost = matchingRtn.ActualDeliveryCost;
            }
        }

        // وبالمثل: إذا شملت التسوية طلبات أصلية أُغلقت تسوية مرتجعها، أغلق أيضاً أي سجل -RTN تابع لها لمنع بقائه معلقاً
        var settledParentChildRtnNumbers = orders
            .Where(o => !o.OrderNumber.EndsWith("-RTN", StringComparison.OrdinalIgnoreCase) && o.IsSettledWithCourier && o.IsReturnSettledWithCourier)
            .Select(o => o.OrderNumber + "-RTN")
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (settledParentChildRtnNumbers.Count > 0)
        {
            var pendingChildRtns = await _db.Orders
                .Where(r => r.Status != OrderStatus.Cancelled && (!r.IsSettledWithCourier || !r.IsReturnSettledWithCourier) && settledParentChildRtnNumbers.Contains(r.OrderNumber))
                .ToListAsync();
            foreach (var childRtn in pendingChildRtns)
            {
                var matchingParent = orders.FirstOrDefault(p => childRtn.OrderNumber.Equals(p.OrderNumber + "-RTN", StringComparison.OrdinalIgnoreCase));
                if (matchingParent != null)
                    CourierSettlementRepairHelper.SyncChildRtnFromSettledParent(childRtn, matchingParent, TimeHelper.GetEgyptTime());
            }
        }

        decimal totalCollected = 0;
        decimal totalShippingCost = 0;

        DateTime collectionDate = request.CollectionDate ?? TimeHelper.GetEgyptTime();
        DateTime invoiceDate = request.InvoiceDate ?? collectionDate;
        var currentSysTime = TimeHelper.GetEgyptTime();

        foreach (var order in orders)
        {
            var reqOrder = request.Orders?.FirstOrDefault(x => x.OrderId == order.Id);
            bool isSecondReturn = order.IsReturnSettledWithCourier && 
                                  order.ReturnCourierSettlementReference == collectionRef && 
                                  order.CourierSettlementReference != collectionRef;

            // 🔥 إذا تم تمرير مبلغ التحصيل صراحة من الواجهة (مثل رسوم فلكس شيب للمرتجع أو تحصيل COD)، نعتمد المبلغ صراحة!
            decimal orderCod = (order.PaidAmount > 0 && order.PaidAmount < order.TotalAmount)
                ? Math.Max(0m, Math.Round(order.TotalAmount - order.PaidAmount, 2))
                : order.TotalAmount;
            decimal collected = (reqOrder != null && reqOrder.CollectedAmount.HasValue) 
                ? reqOrder.CollectedAmount.Value 
                : (isSecondReturn || returnStatuses.Contains(order.Status) || (int)order.Status == 11 ? 0 : orderCod);

            decimal shippingCost = isSecondReturn 
                ? (order.ReturnActualDeliveryCost ?? 0) 
                : order.ActualDeliveryCost;

            totalCollected += Math.Round(collected, 2);
            totalShippingCost += Math.Round(shippingCost, 2);
        }

        totalShippingCost += extraShippingCost;
        decimal netAmount = totalCollected - totalShippingCost;

        var invNumStr = !string.IsNullOrWhiteSpace(request.InvoiceNumber) ? $" - فاتورة: {request.InvoiceNumber}" : "";
        var extraCostNote = extraShippingCost > 0
            ? $" (شامل مصاريف بوالص إضافية/مرتجعات: {extraShippingCost:N2} ج.م — {string.Join("، ", extraAdjustments.Select(x => !string.IsNullOrWhiteSpace(x.OrderRef) && x.OrderRef != "—" ? x.OrderRef : (x.TrackingNumber ?? "بوليصة")))})"
            : "";

        var fullMapDict = await _accountingCore.GetSafeSystemMappingsAsync();
        var defaultCustomerAcctId = await _accountingCore.GetRequiredMappedAccountAsync(Utils.MappingKeys.Customer, fullMapDict);
        string deliveryRevenueAccount = storeSettings?.DeliveryRevenueAccountId != null
            ? $"ID:{storeSettings.DeliveryRevenueAccountId}"
            : $"ID:{await _accountingCore.GetRequiredMappedAccountAsync(Utils.MappingKeys.DeliveryRevenue, fullMapDict)}";

        // ----------------------------------------------------
        // 1️⃣ قيد المصروف (بتاريخ الفاتورة)
        // ----------------------------------------------------
        if (totalShippingCost > 0)
        {
            var expenseRef = $"SETTLE-EXP-{company.Id}-{timestamp}";
            var expenseLines = new List<(string code, decimal debit, decimal credit, string desc)>
            {
                (deliveryExpenseAccount, totalShippingCost, 0, $"مصاريف شحن وتوصيل - {company.NameAr}{invNumStr}{extraCostNote}"),
                ($"ID:{company.AccountId}", 0, totalShippingCost, $"استحقاق مصاريف شحن لشركة - {company.NameAr}{invNumStr}{extraCostNote}")
            };

            await _accountingCore.PostEntryAsync(
                type: JournalEntryType.Manual,
                reference: expenseRef,
                description: $"قيد مصروف تسوية شحن: {company.NameAr}{invNumStr}",
                date: TimeHelper.GetEgyptBusinessDayDate(invoiceDate),
                lines: expenseLines,
                source: OrderSource.Website,
                createdAt: currentSysTime,
                branchId: orders.FirstOrDefault()?.BranchId
            );
        }

        var allOrderIds = orders.Select(o => o.Id).ToList();
        var alreadyTransferredOrderIds = await _db.JournalEntries
            .Where(e => e.OrderId.HasValue && allOrderIds.Contains(e.OrderId.Value) &&
                        e.Reference != null && (e.Reference.StartsWith("DELV-CUST-") || e.Reference.StartsWith("SETTLE-CUST-")))
            .Where(e => e.Status == JournalEntryStatus.Posted)
            .Select(e => e.OrderId!.Value)
            .ToListAsync();

        // ----------------------------------------------------
        // 2️⃣ قيد التسوية ونقل المديونية للطلبات المحصلة (بتاريخ التسوية)
        // ----------------------------------------------------
        if (totalCollected > 0)
        {
            var pendingTransferOrders = orders.Where(o => {
                bool isSecondReturn = o.IsReturnSettledWithCourier && 
                                      o.ReturnCourierSettlementReference == collectionRef && 
                                      o.CourierSettlementReference != collectionRef;
                return !isSecondReturn && !alreadyTransferredOrderIds.Contains(o.Id);
            }).ToList();

            // حساب المبالغ المطلوب تحويل مديونيتها بدقة متناهية
            decimal pendingCollected = Math.Round(pendingTransferOrders.Sum(o => {
                var reqOrder = request.Orders?.FirstOrDefault(x => x.OrderId == o.Id);
                decimal orderCod = (o.PaidAmount > 0 && o.PaidAmount < o.TotalAmount)
                    ? Math.Max(0m, Math.Round(o.TotalAmount - o.PaidAmount, 2))
                    : o.TotalAmount;
                decimal col = (reqOrder != null && reqOrder.CollectedAmount.HasValue) 
                    ? reqOrder.CollectedAmount.Value 
                    : (returnStatuses.Contains(o.Status) || (int)o.Status == 11 ? 0 : orderCod);
                return Math.Round(col, 2);
            }), 2);

            if (pendingCollected > 0 && pendingTransferOrders.Any())
            {
                var settlementRef = $"SETTLE-CUST-{company.Id}-{timestamp}";
                var settlementLines = new List<(string code, decimal debit, decimal credit, string desc)>();
                
                // إجمالي المبلغ مدين لشركة الشحن
                settlementLines.Add(($"ID:{company.AccountId}", pendingCollected, 0, $"تحصيل مديونية طلبات مجمعة - {company.NameAr}{invNumStr}"));

                // التفقيط الدائن للعملاء (مع فحص عدم وجود رصيد مسدد مسبقاً لتجنب الأرصدة الدائنة الوهمية)
                decimal totalCreditAdded = 0;
                var pendingOrderIds = pendingTransferOrders.Select(o => o.Id).ToList();
                var pendingCustAcctIds = pendingTransferOrders
                    .Select(o => o.Customer?.MainAccountId ?? defaultCustomerAcctId)
                    .Distinct()
                    .ToList();
                var pendingOrderNets = await _db.JournalLines
                    .AsNoTracking()
                    .Where(jl => jl.JournalEntry.Status != JournalEntryStatus.Reversed &&
                                 pendingCustAcctIds.Contains(jl.AccountId) &&
                                 jl.JournalEntry.OrderId.HasValue &&
                                 pendingOrderIds.Contains(jl.JournalEntry.OrderId.Value))
                    .GroupBy(jl => jl.JournalEntry.OrderId!.Value)
                    .Select(g => new { OrderId = g.Key, Net = g.Sum(x => x.Debit - x.Credit) })
                    .ToDictionaryAsync(x => x.OrderId, x => x.Net);

                foreach (var order in pendingTransferOrders)
                {
                    if (order.OrderNumber.EndsWith("-RTN", StringComparison.OrdinalIgnoreCase)) continue;
                    var reqOrder = request.Orders?.FirstOrDefault(x => x.OrderId == order.Id);
                    decimal orderCod = (order.PaidAmount > 0 && order.PaidAmount < order.TotalAmount)
                        ? Math.Max(0m, Math.Round(order.TotalAmount - order.PaidAmount, 2))
                        : order.TotalAmount;
                    decimal collected = Math.Round((reqOrder != null && reqOrder.CollectedAmount.HasValue) 
                        ? reqOrder.CollectedAmount.Value 
                        : (returnStatuses.Contains(order.Status) || (int)order.Status == 11 ? 0 : orderCod), 2);

                    decimal netOrderBal = pendingOrderNets.TryGetValue(order.Id, out var nb) ? nb : 0m;
                    if (netOrderBal <= 0.01m) continue;
                    collected = Math.Min(collected, Math.Round(netOrderBal, 2));

                    if (collected > 0)
                    {
                        string customerAcct = order.Customer?.MainAccountId != null 
                            ? $"ID:{order.Customer.MainAccountId}" 
                            : $"ID:{defaultCustomerAcctId}";
                        
                        settlementLines.Add((customerAcct, 0, collected, $"إقفال مديونية طلب #{order.OrderNumber}"));
                        totalCreditAdded += collected;
                    }
                }

                // للتأكد التام من توازن القيد المحاسبي بين المدين والدائن وعدم حدوث أي خطأ
                if (Math.Round(pendingCollected, 2) != Math.Round(totalCreditAdded, 2))
                {
                    settlementLines[0] = ($"ID:{company.AccountId}", totalCreditAdded, 0, $"تحصيل مديونية طلبات مجمعة - {company.NameAr}{invNumStr}");
                }

                if (settlementLines.Count > 1 && totalCreditAdded > 0)
                {
                    var entrySettle = await _accountingCore.PostEntryAsync(
                        type: JournalEntryType.Manual,
                        reference: settlementRef,
                        description: $"قيد تسوية وتحصيل من العملاء لشركة الشحن: {company.NameAr}{invNumStr}",
                        date: TimeHelper.GetEgyptBusinessDayDate(collectionDate),
                        lines: settlementLines,
                        source: OrderSource.Website,
                        createdAt: currentSysTime,
                        branchId: orders.FirstOrDefault()?.BranchId
                    );

                    if (entrySettle != null)
                    {
                        foreach (var line in entrySettle.Lines)
                        {
                            var matchedOrder = pendingTransferOrders.FirstOrDefault(o => line.Description != null && line.Description.Contains(o.OrderNumber));
                            if (matchedOrder != null)
                            {
                                line.CustomerId = matchedOrder.CustomerId;
                                line.OrderId = matchedOrder.Id;
                            }
                        }
                        await _db.SaveChangesAsync();
                    }
                }
            }
        }

        // ----------------------------------------------------
        // قيد تسوية للطلبات التي لم تُحصل (مرتجع من المندوب) (بتاريخ التسوية)
        // ----------------------------------------------------
        var uncollectedCandidateOrders = orders
            .Where(o => !alreadyTransferredOrderIds.Contains(o.Id))
            .Where(o => o.PaymentMethod == PaymentMethod.Cash && o.PaymentStatus != PaymentStatus.Paid && o.PaidAmount < o.TotalAmount - 0.01m)
            .Where(o => 
            {
                var r = request.Orders?.FirstOrDefault(x => x.OrderId == o.Id);
                decimal col = (r != null && r.CollectedAmount.HasValue) ? r.CollectedAmount.Value : (returnStatuses.Contains(o.Status) || (int)o.Status == 11 ? 0 : o.TotalAmount);
                return col == 0 && o.DeliveryFee > 0;
            }).ToList();

        var uncollectedOrders = uncollectedCandidateOrders;
        if (uncollectedCandidateOrders.Any())
        {
            var candidateOrderIds = uncollectedCandidateOrders.Select(o => o.Id).ToList();
            int delRevAccountId = int.TryParse(deliveryRevenueAccount.Replace("ID:", ""), out var parsedAccId) ? parsedAccId : 0;
            if (delRevAccountId > 0)
            {
                var alreadyReversedOrderIds = await _db.JournalLines
                    .Where(jl => jl.AccountId == delRevAccountId && jl.Debit > 0 && jl.JournalEntry.OrderId.HasValue && candidateOrderIds.Contains(jl.JournalEntry.OrderId.Value))
                    .Select(jl => jl.JournalEntry.OrderId!.Value)
                    .Distinct()
                    .ToListAsync();

                if (alreadyReversedOrderIds.Any())
                {
                    uncollectedOrders = uncollectedCandidateOrders
                        .Where(o => !alreadyReversedOrderIds.Contains(o.Id))
                        .ToList();
                }
            }
        }

        if (uncollectedOrders.Any())
        {
            var uncollectedRef = $"SETTLE-UNCOLLECTED-{company.Id}-{timestamp}";
            var uncollectedLines = new List<(string code, decimal debit, decimal credit, string desc)>();
            
            // التفقيط الدائن للعملاء (فقط لو العميل فعلاً عليه مديونية شحن متبقية على الطلب)
            decimal totalCreditFee = 0;
            var customerLines = new List<(string code, decimal debit, decimal credit, string desc)>();
            var uncollectedIds = uncollectedOrders.Select(o => o.Id).ToList();
            var custAccountIds = uncollectedOrders
                .Select(o => o.Customer?.MainAccountId ?? defaultCustomerAcctId)
                .Distinct()
                .ToList();
            var orderCustNets = await _db.JournalLines
                .AsNoTracking()
                .Where(jl => jl.JournalEntry.Status != JournalEntryStatus.Reversed &&
                             custAccountIds.Contains(jl.AccountId) &&
                             jl.JournalEntry.OrderId.HasValue &&
                             uncollectedIds.Contains(jl.JournalEntry.OrderId.Value) &&
                             (jl.JournalEntry.Reference == null || !jl.JournalEntry.Reference.StartsWith("SETTLE-UNCOLLECTED-")))
                .GroupBy(jl => jl.JournalEntry.OrderId!.Value)
                .Select(g => new { OrderId = g.Key, Net = g.Sum(x => x.Debit - x.Credit) })
                .ToDictionaryAsync(x => x.OrderId, x => x.Net);

            foreach (var order in uncollectedOrders)
            {
                if (order.OrderNumber.EndsWith("-RTN", StringComparison.OrdinalIgnoreCase)) continue;
                decimal fee = Math.Round(order.DeliveryFee, 2);
                decimal netBal = orderCustNets.TryGetValue(order.Id, out var nb) ? nb : 0m;
                if (netBal <= 0.01m) continue;
                decimal safeFee = Math.Min(fee, Math.Round(netBal, 2));
                if (safeFee > 0)
                {
                    string customerAcct = order.Customer?.MainAccountId != null 
                        ? $"ID:{order.Customer.MainAccountId}" 
                        : $"ID:{defaultCustomerAcctId}";
                    
                    customerLines.Add((customerAcct, 0, safeFee, $"إلغاء مديونية شحن لعدم الاستلام طلب #{order.OrderNumber}"));
                    totalCreditFee += safeFee;
                }
            }

            if (customerLines.Any() && totalCreditFee > 0)
            {
                // مدين لإيراد التوصيل بإجمالي الإيراد المرتجع المتزن تماماً مع الدائن
                uncollectedLines.Add((deliveryRevenueAccount, totalCreditFee, 0, $"عكس إيراد توصيل لطلبات لم تُحصل - {company.NameAr}{invNumStr}"));
                uncollectedLines.AddRange(customerLines);

                var entryUncollected = await _accountingCore.PostEntryAsync(
                    type: JournalEntryType.Manual,
                    reference: uncollectedRef,
                    description: $"قيد إلغاء إيرادات توصيل لطلبات لم تُحصل: {company.NameAr}{invNumStr}",
                    date: TimeHelper.GetEgyptBusinessDayDate(collectionDate),
                    lines: uncollectedLines,
                    source: OrderSource.Website,
                    createdAt: currentSysTime,
                    branchId: uncollectedOrders.FirstOrDefault()?.BranchId
                );

                if (entryUncollected != null)
                {
                    foreach (var line in entryUncollected.Lines)
                    {
                        var matchedOrder = uncollectedOrders.FirstOrDefault(o => line.Description != null && line.Description.Contains(o.OrderNumber));
                        if (matchedOrder != null)
                        {
                            line.CustomerId = matchedOrder.CustomerId;
                            line.OrderId = matchedOrder.Id;
                        }
                    }
                    await _db.SaveChangesAsync();
                }
            }
        }

        // ----------------------------------------------------
        // 3️⃣ قيد تحصيل الصافي (بتاريخ التحصيل)
        // ----------------------------------------------------
        // 3️⃣ قيد التحصيل أو العجز (بتاريخ التحصيل) - يُنشأ دائمًا إلا لو الصافي = 0
        // ----------------------------------------------------
        if (netAmount > 0)
        {
            // ✅ الصافي موجب: الشركة تحوّل للمتجر
            var collectionLines = new List<(string code, decimal debit, decimal credit, string desc)>
            {
                // مدين: البنك / الخزينة / إنستا باي (بالصافي المحول)
                (cashAccountCode, netAmount, 0, $"تحصيل صافي مستحقات شحن {company.NameAr} - {orders.Count} طلبات{invNumStr}"),
                // دائن: حساب شركة الشحن (بالصافي المحول)
                ($"ID:{company.AccountId}", 0, netAmount, $"تسديد صافي متحصلات طلبات مجمعة{invNumStr}")
            };

            await _accountingCore.PostEntryAsync(
                type: JournalEntryType.ReceiptVoucher,
                reference: collectionRef,
                description: $"تسوية تحصيل صافي شركة الشحن: {company.NameAr}{invNumStr}",
                date: TimeHelper.GetEgyptBusinessDayDate(collectionDate),
                lines: collectionLines,
                source: OrderSource.Website,
                createdAt: currentSysTime,
                branchId: orders.FirstOrDefault()?.BranchId
            );
        }
        else if (netAmount < 0)
        {
            // 🔴 الصافي سالب: المتجر يدفع عجزًا لشركة الشحن (مصاريف الشحن > المتحصل)
            var deficitAmount = Math.Abs(netAmount);
            var deficitRef = $"SETTLE-DEFICIT-{company.Id}-{timestamp}";
            var deficitLines = new List<(string code, decimal debit, decimal credit, string desc)>
            {
                // مدين: حساب شركة الشحن (دين على المتجر)
                ($"ID:{company.AccountId}", deficitAmount, 0, $"عجز تسوية - مصاريف شحن تجاوزت المتحصل{invNumStr}"),
                // دائن: البنك / الخزينة (المتجر يدفع للشركة)
                (cashAccountCode, 0, deficitAmount, $"سداد عجز تسوية شحن {company.NameAr} - {orders.Count} طلبات{invNumStr}")
            };

            await _accountingCore.PostEntryAsync(
                type: JournalEntryType.PaymentVoucher,
                reference: deficitRef,
                description: $"قيد عجز تسوية شحن: {company.NameAr}{invNumStr}",
                date: TimeHelper.GetEgyptBusinessDayDate(collectionDate),
                lines: deficitLines,
                source: OrderSource.Website,
                createdAt: currentSysTime,
                branchId: orders.FirstOrDefault()?.BranchId
            );
        }
        // netAmount == 0: لا يوجد صافي محوّل، لا حاجة لقيد تحصيل



        await _db.SaveChangesAsync();

        // ✅ Commit the transaction only after everything succeeds
        await transaction.CommitAsync();

        int skippedCount = requestedCount - orders.Count;
        string? warningMessage = skippedCount > 0
            ? $"تنبيه: تم تخطي {skippedCount} طلب كانت مسوّاة مسبقًا من أصل {requestedCount} طلب محدد."
            : null;

        return Ok(new
        {
            success     = true,
            count       = orders.Count,
            skippedCount,
            requestedCount,
            totalCollected   = totalCollected,
            totalShippingCost = totalShippingCost,
            netAmount        = netAmount,           // موجب = تحصيل، سالب = عجز
            totalSettled     = Math.Max(netAmount, 0), // للتوافق مع الفرونت القديم
            warning          = warningMessage
        });
            }
            catch
            {
                await transaction.RollbackAsync();
                throw;
            }
        });
    }

    private async Task<int?> GetPrimaryBostaCompanyIdAsync()
    {
        return await _db.ShippingCompanies
            .AsNoTracking()
            .Where(c => c.IntegrationType == ShippingIntegrationType.Bosta ||
                        c.NameAr.Contains("بوسطة") ||
                        (c.NameEn != null && c.NameEn.Contains("Bosta")))
            .OrderBy(c => c.Id)
            .Select(c => (int?)c.Id)
            .FirstOrDefaultAsync();
    }

    private async Task<Dictionary<int, decimal>> GetCourierNetDebitByOrderAsync(int companyAccountId, List<int> orderIds)
    {
        if (orderIds.Count == 0)
            return new Dictionary<int, decimal>();

        var lines = await _db.JournalLines
            .AsNoTracking()
            .Include(jl => jl.JournalEntry)
            .Where(jl => jl.AccountId == companyAccountId &&
                         jl.JournalEntry.Status == JournalEntryStatus.Posted &&
                         ((jl.OrderId.HasValue && orderIds.Contains(jl.OrderId.Value)) ||
                          (jl.JournalEntry.OrderId.HasValue && orderIds.Contains(jl.JournalEntry.OrderId.Value))))
            .Select(jl => new
            {
                OrderId = jl.OrderId ?? jl.JournalEntry.OrderId!.Value,
                jl.Debit,
                jl.Credit
            })
            .ToListAsync();

        return lines
            .GroupBy(x => x.OrderId)
            .ToDictionary(g => g.Key, g => Math.Round(Math.Max(0m, g.Sum(x => x.Debit - x.Credit)), 2));
    }

    [HttpPost("preview-customer-offset")]
    public async Task<IActionResult> PreviewCustomerOffset([FromBody] CustomerOffsetRequest request)
    {
        if (request.OrderIds == null || !request.OrderIds.Any())
            return BadRequest("يجب تحديد الطلبات المراد معاينتها.");

        var company = await _db.ShippingCompanies.FindAsync(request.ShippingCompanyId);
        if (company == null || company.AccountId == null)
            return BadRequest("شركة الشحن غير موجودة أو غير مربوطة بحساب في الدليل المحاسبي.");

        bool isAsCompany = company.NameAr.Contains("AS", StringComparison.OrdinalIgnoreCase) ||
                           company.NameAr.Contains("A&S", StringComparison.OrdinalIgnoreCase) ||
                           (company.NameEn != null && (company.NameEn.Contains("AS", StringComparison.OrdinalIgnoreCase) || company.NameEn.Contains("A&S", StringComparison.OrdinalIgnoreCase)));
        bool isBostaCompany = company.IntegrationType == ShippingIntegrationType.Bosta ||
                              company.NameAr.Contains("بوسطة", StringComparison.OrdinalIgnoreCase) ||
                              (company.NameEn != null && company.NameEn.Contains("Bosta", StringComparison.OrdinalIgnoreCase));
        bool canClaimNullCompany = isAsCompany || (isBostaCompany && await GetPrimaryBostaCompanyIdAsync() == company.Id);
        var returnStatuses = new[] { OrderStatus.Returned, OrderStatus.PartiallyReturned };

        var blockedOffsetReturns = await _db.Orders
            .AsNoTracking()
            .Where(o => request.OrderIds.Contains(o.Id) && o.Status == OrderStatus.ReturnInShipping)
            .Select(o => o.OrderNumber)
            .ToListAsync();
        if (blockedOffsetReturns.Any())
            return BadRequest($"لا يمكن عمل مقاصة لمرتجع قبل استلامه بالمخزن أو إغلاقه كفقد/تعويض: {string.Join("، ", blockedOffsetReturns)}");

        var orders = await _db.Orders
            .AsNoTracking()
            .Include(o => o.Customer)
            .Where(o => request.OrderIds.Contains(o.Id) &&
                        o.Status != OrderStatus.ReturnInShipping &&
                        o.FulfillmentType != FulfillmentType.Pickup &&
                        o.ShippingType != "Pickup" &&
                        (o.ShippingCompanyId == request.ShippingCompanyId || (canClaimNullCompany && o.ShippingCompanyId == null)) &&
                        (!o.IsSettledWithCourier || (!o.IsReturnSettledWithCourier && (returnStatuses.Contains(o.Status) || (int)o.Status == 11))))
            .ToListAsync();

        if (!orders.Any())
            return BadRequest("لا توجد طلبات متاحة للمقاصة أو تم تسويتها مسبقاً.");

        var orderIds = orders.Select(o => o.Id).ToList();
        var debitByOrder = await GetCourierNetDebitByOrderAsync(company.AccountId.Value, orderIds);

        var customerAccountIds = orders
            .Where(o => o.Customer?.MainAccountId != null)
            .Select(o => o.Customer!.MainAccountId!.Value)
            .Distinct()
            .ToList();

        var customerBalances = new Dictionary<int, decimal>();
        if (customerAccountIds.Count > 0)
        {
            var custLines = await _db.JournalLines
                .AsNoTracking()
                .Include(jl => jl.JournalEntry)
                .Where(jl => customerAccountIds.Contains(jl.AccountId) && jl.JournalEntry.Status == JournalEntryStatus.Posted)
                .GroupBy(jl => jl.AccountId)
                .Select(g => new { AccountId = g.Key, Balance = g.Sum(x => x.Debit - x.Credit) })
                .ToListAsync();

            foreach (var cl in custLines)
                customerBalances[cl.AccountId] = Math.Round(cl.Balance, 2);
        }

        var items = orders.Select(o =>
        {
            decimal courierDebit = debitByOrder.TryGetValue(o.Id, out var d) ? d : 0m;
            decimal custBal = o.Customer?.MainAccountId != null && customerBalances.TryGetValue(o.Customer.MainAccountId.Value, out var b) ? b : 0m;
            return new
            {
                orderId = o.Id,
                orderNumber = o.OrderNumber,
                customerId = o.CustomerId,
                customerName = o.Customer?.FullName ?? "عميل",
                status = o.Status.ToString(),
                orderTotal = o.TotalAmount,
                courierDebit,
                customerBalance = custBal
            };
        }).ToList();

        return Ok(new
        {
            count = items.Count,
            debitOrdersCount = items.Count(i => i.courierDebit > 0),
            zeroDebtOrdersCount = items.Count(i => i.courierDebit <= 0),
            totalOffsetAmount = Math.Round(items.Sum(i => i.courierDebit), 2),
            items
        });
    }

    [HttpPost("settle-customer-offset")]
    public async Task<IActionResult> SettleCustomerOffset([FromBody] CustomerOffsetRequest request)
    {
        if (request.OrderIds == null || !request.OrderIds.Any())
            return BadRequest("يجب تحديد الطلبات المراد تسويتها بالمقاصة.");

        await CourierSettlementRepairHelper.RepairCorruptedFlagsOncePerTenantAsync(_db);

        var company = await _db.ShippingCompanies.FindAsync(request.ShippingCompanyId);
        if (company == null || company.AccountId == null)
            return BadRequest("شركة الشحن غير موجودة أو غير مربوطة بحساب في الدليل المحاسبي.");

        var strategy = _db.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync<IActionResult>(async () =>
        {
            using var transaction = await _db.Database.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted);
            try
            {
                bool isAsCompany = company.NameAr.Contains("AS", StringComparison.OrdinalIgnoreCase) ||
                                   company.NameAr.Contains("A&S", StringComparison.OrdinalIgnoreCase) ||
                                   (company.NameEn != null && (company.NameEn.Contains("AS", StringComparison.OrdinalIgnoreCase) || company.NameEn.Contains("A&S", StringComparison.OrdinalIgnoreCase)));
                bool isBostaCompany = company.IntegrationType == ShippingIntegrationType.Bosta ||
                                      company.NameAr.Contains("بوسطة", StringComparison.OrdinalIgnoreCase) ||
                                      (company.NameEn != null && company.NameEn.Contains("Bosta", StringComparison.OrdinalIgnoreCase));
                bool canClaimNullCompany = isAsCompany || (isBostaCompany && await GetPrimaryBostaCompanyIdAsync() == company.Id);
                var returnStatuses = new[] { OrderStatus.Returned, OrderStatus.PartiallyReturned };

                var blockedOffsetReturns = await _db.Orders
                    .AsNoTracking()
                    .Where(o => request.OrderIds.Contains(o.Id) && o.Status == OrderStatus.ReturnInShipping)
                    .Select(o => o.OrderNumber)
                    .ToListAsync();
                if (blockedOffsetReturns.Any())
                    return BadRequest($"لا يمكن عمل مقاصة لمرتجع قبل استلامه بالمخزن أو إغلاقه كفقد/تعويض: {string.Join("، ", blockedOffsetReturns)}");

                var orders = await _db.Orders
                    .Include(o => o.Customer)
                    .Where(o => request.OrderIds.Contains(o.Id) &&
                                o.Status != OrderStatus.ReturnInShipping &&
                                o.FulfillmentType != FulfillmentType.Pickup &&
                                o.ShippingType != "Pickup" &&
                                (o.ShippingCompanyId == request.ShippingCompanyId || (canClaimNullCompany && o.ShippingCompanyId == null)) &&
                                (!o.IsSettledWithCourier || (!o.IsReturnSettledWithCourier && (returnStatuses.Contains(o.Status) || (int)o.Status == 11))))
                    .ToListAsync();

                if (!orders.Any())
                    return BadRequest("لا توجد طلبات متاحة للمقاصة أو تم تسويتها مسبقاً.");

                var orderIds = orders.Select(o => o.Id).ToList();
                var debitByOrder = await GetCourierNetDebitByOrderAsync(company.AccountId.Value, orderIds);
                var overrideByOrder = request.Orders?.ToDictionary(x => x.OrderId, x => x.OffsetAmount) ?? new Dictionary<int, decimal?>();

                var timestamp = DateTime.Now.ToString("yyyyMMddHHmmss");
                var offsetRef = $"SETTLE-OFFSET-{company.Id}-{timestamp}";
                var zeroRef = $"OFFSET-ZERO-{company.Id}-{timestamp}";

                var alreadyExists = await _db.JournalEntries
                    .AnyAsync(j => j.Reference == offsetRef);
                if (alreadyExists)
                    return Ok(new { success = true, count = 0, totalOffset = 0m, alreadyProcessed = true });

                var fullMapDict = await _accountingCore.GetSafeSystemMappingsAsync();
                var defaultCustomerAcctId = await _accountingCore.GetRequiredMappedAccountAsync(Utils.MappingKeys.Customer, fullMapDict);
                var currentSysTime = TimeHelper.GetEgyptTime();
                var entryDate = TimeHelper.GetEgyptBusinessDayDate(request.SettlementDate ?? currentSysTime);
                var noteSuffix = !string.IsNullOrWhiteSpace(request.Note) ? $" - {request.Note.Trim()}" : "";

                var offsetLines = new List<(string code, decimal debit, decimal credit, string desc)>();
                var lineOrderRefs = new List<Order>();
                decimal totalOffset = 0m;
                int debitOrdersCount = 0;
                int zeroDebtOrdersCount = 0;

                foreach (var order in orders)
                {
                    decimal amount = overrideByOrder.TryGetValue(order.Id, out var ov) && ov.HasValue
                        ? Math.Round(Math.Max(0m, ov.Value), 2)
                        : (debitByOrder.TryGetValue(order.Id, out var d) ? d : 0m);

                    string effectiveRef = amount > 0 ? offsetRef : zeroRef;
                    bool isReturnOrder = order.OrderNumber.EndsWith("-RTN", StringComparison.OrdinalIgnoreCase) ||
                                         returnStatuses.Contains(order.Status) ||
                                         (int)order.Status == 11;

                    bool isSecondReturn = order.IsSettledWithCourier && !order.IsReturnSettledWithCourier && isReturnOrder;
                    if (isSecondReturn)
                    {
                        order.IsReturnSettledWithCourier = true;
                        order.ReturnCourierSettlementDate = currentSysTime;
                        order.ReturnCourierSettlementReference = effectiveRef;
                    }
                    else
                    {
                        order.IsSettledWithCourier = true;
                        order.CourierSettlementDate = currentSysTime;
                        order.CourierSettlementReference = effectiveRef;
                        if (isReturnOrder)
                        {
                            order.IsReturnSettledWithCourier = true;
                            order.ReturnCourierSettlementDate = currentSysTime;
                            order.ReturnCourierSettlementReference = effectiveRef;
                        }
                    }

                    if (amount > 0)
                    {
                        string customerAcct = order.Customer?.MainAccountId != null
                            ? $"ID:{order.Customer.MainAccountId}"
                            : $"ID:{defaultCustomerAcctId}";
                        string companyAcct = $"ID:{company.AccountId.Value}";

                        offsetLines.Add((customerAcct, amount, 0m, $"مقاصة استبدال/بدون تحصيل طلب #{order.OrderNumber}{noteSuffix}"));
                        lineOrderRefs.Add(order);
                        offsetLines.Add((companyAcct, 0m, amount, $"إقفال مديونية شركة الشحن ({company.NameAr}) بالمقاصة طلب #{order.OrderNumber}{noteSuffix}"));
                        lineOrderRefs.Add(order);

                        totalOffset += amount;
                        debitOrdersCount++;
                    }
                    else
                    {
                        zeroDebtOrdersCount++;
                    }
                }

                // Sync child -RTN orders if any parent was closed
                var settledParentChildRtnNumbers = orders
                    .Where(o => !o.OrderNumber.EndsWith("-RTN", StringComparison.OrdinalIgnoreCase) && o.IsSettledWithCourier && o.IsReturnSettledWithCourier)
                    .Select(o => o.OrderNumber + "-RTN")
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
                if (settledParentChildRtnNumbers.Count > 0)
                {
                    var pendingChildRtns = await _db.Orders
                        .Where(r => r.Status != OrderStatus.Cancelled && (!r.IsSettledWithCourier || !r.IsReturnSettledWithCourier) && settledParentChildRtnNumbers.Contains(r.OrderNumber))
                        .ToListAsync();
                    foreach (var childRtn in pendingChildRtns)
                    {
                        var matchingParent = orders.FirstOrDefault(p => childRtn.OrderNumber.Equals(p.OrderNumber + "-RTN", StringComparison.OrdinalIgnoreCase));
                        if (matchingParent != null)
                            CourierSettlementRepairHelper.SyncChildRtnFromSettledParent(childRtn, matchingParent, currentSysTime);
                    }
                }

                if (offsetLines.Any() && totalOffset > 0)
                {
                    var entry = await _accountingCore.PostEntryAsync(
                        type: JournalEntryType.Manual,
                        reference: offsetRef,
                        description: $"قيد مقاصة طلبات استبدال/بدون تحصيل: {company.NameAr} ({debitOrdersCount} طلب){noteSuffix}",
                        date: entryDate,
                        lines: offsetLines,
                        source: OrderSource.Website,
                        createdAt: currentSysTime,
                        branchId: orders.FirstOrDefault()?.BranchId
                    );

                    if (entry != null)
                    {
                        for (int i = 0; i < entry.Lines.Count && i < lineOrderRefs.Count; i++)
                        {
                            var line = entry.Lines.ElementAt(i);
                            var matchedOrder = lineOrderRefs[i];
                            line.OrderId = matchedOrder.Id;
                            if (line.AccountId != company.AccountId.Value)
                                line.CustomerId = matchedOrder.CustomerId;
                        }
                    }
                }

                await _db.SaveChangesAsync();
                await transaction.CommitAsync();

                return Ok(new
                {
                    success = true,
                    count = orders.Count,
                    debitOrdersCount,
                    zeroDebtOrdersCount,
                    totalOffset = Math.Round(totalOffset, 2),
                    reference = totalOffset > 0 ? offsetRef : zeroRef
                });
            }
            catch
            {
                await transaction.RollbackAsync();
                throw;
            }
        });
    }

    [HttpPost("unsettle")]
    public async Task<IActionResult> UnsettleOrders([FromBody] UnsettleShippingRequest request)
    {
        if (request.OrderIds == null || !request.OrderIds.Any())
            return BadRequest("يجب تحديد الطلبات المراد إلغاء تسويتها.");

        var orders = await _db.Orders
            .Where(o => request.OrderIds.Contains(o.Id) && (o.IsSettledWithCourier || o.IsReturnSettledWithCourier))
            .ToListAsync();

        if (!orders.Any())
            return BadRequest("لا توجد طلبات مسواة لإلغائها.");

        // Group target orders by whichever active settlement reference they hold (preferring second return ref if different)
        string? ResolveTargetRef(Order o)
            => !string.IsNullOrEmpty(o.ReturnCourierSettlementReference) &&
               o.ReturnCourierSettlementReference != o.CourierSettlementReference
                ? o.ReturnCourierSettlementReference
                : (!string.IsNullOrEmpty(o.CourierSettlementReference) ? o.CourierSettlementReference : o.ReturnCourierSettlementReference);

        var ordersWithRef = orders
            .Where(o => !string.IsNullOrEmpty(ResolveTargetRef(o)))
            .ToList();

        var ordersWithoutRef = orders
            .Where(o => string.IsNullOrEmpty(ResolveTargetRef(o)))
            .ToList();

        // Handle orders without settlement reference simply by resetting their flags
        foreach (var order in ordersWithoutRef)
        {
            order.IsSettledWithCourier = false;
            order.CourierSettlementDate = null;
            order.CourierSettlementReference = null;
            order.IsReturnSettledWithCourier = false;
            order.ReturnCourierSettlementDate = null;
            order.ReturnCourierSettlementReference = null;
        }

        var groups = ordersWithRef.GroupBy(o => ResolveTargetRef(o)!).ToList();

        foreach (var group in groups)
        {
            var refKey = group.Key;
            var unsettledOrdersInGroup = group.ToList();
            var unsettledIds = unsettledOrdersInGroup.Select(o => o.Id).ToHashSet();

            // Fetch ALL orders sharing this reference in DB
            var allOrdersInGroup = await _db.Orders
                .Where(o => o.CourierSettlementReference == refKey || o.ReturnCourierSettlementReference == refKey)
                .ToListAsync();

            var remainingOrdersInGroup = allOrdersInGroup
                .Where(o => !unsettledIds.Contains(o.Id))
                .ToList();

            string timestampSuffix = refKey.Length >= 14 ? refKey.Substring(refKey.Length - 14) : refKey;

            var batchJournalEntries = await _db.JournalEntries
                .Include(j => j.Lines)
                .Where(j => j.Reference != null && j.Reference.StartsWith("SETTLE-") && (j.Reference == refKey || j.Reference.EndsWith(timestampSuffix)))
                .ToListAsync();

            if (!remainingOrdersInGroup.Any())
            {
                // CASE 1: All orders in this batch are being unsettled -> Safe to delete the entire batch journal entries
                if (batchJournalEntries.Any())
                {
                    foreach (var entry in batchJournalEntries)
                    {
                        _db.JournalLines.RemoveRange(entry.Lines);
                    }
                    _db.JournalEntries.RemoveRange(batchJournalEntries);
                }
            }
            else
            {
                // CASE 2: Partial unsettle -> Do NOT delete the entire batch!
                // Adjust the journal entries and remove/update only lines belonging to the unsettled orders.

                var settleCustEntry = batchJournalEntries.FirstOrDefault(j => j.Reference != null && j.Reference.StartsWith("SETTLE-CUST-"));
                var settleUncollectedEntry = batchJournalEntries.FirstOrDefault(j => j.Reference != null && j.Reference.StartsWith("SETTLE-UNCOLLECTED-"));
                var settleExpEntry = batchJournalEntries.FirstOrDefault(j => j.Reference != null && j.Reference.StartsWith("SETTLE-EXP-"));
                var settleCollectionEntry = batchJournalEntries.FirstOrDefault(j => j.Reference != null && j.Reference.StartsWith("SETTLE-COLLECTION-"));
                var settleDeficitEntry = batchJournalEntries.FirstOrDefault(j => j.Reference != null && j.Reference.StartsWith("SETTLE-DEFICIT-"));
                var settleOffsetEntry = batchJournalEntries.FirstOrDefault(j => j.Reference != null && j.Reference.StartsWith("SETTLE-OFFSET-"));

                decimal totalUnsettledNet = 0;

                foreach (var uo in unsettledOrdersInGroup)
                {
                    decimal collected = 0;

                    // 1) Check if it had a line in SETTLE-CUST
                    var custLine = settleCustEntry?.Lines.FirstOrDefault(l => (l.OrderId.HasValue && l.OrderId.Value == uo.Id) || (l.Description != null && l.Description.Contains(uo.OrderNumber)));
                    if (custLine != null)
                    {
                        collected = custLine.Credit;
                    }
                    else
                    {
                        // 2) Check if it was in SETTLE-UNCOLLECTED
                        var uncolLine = settleUncollectedEntry?.Lines.FirstOrDefault(l => (l.OrderId.HasValue && l.OrderId.Value == uo.Id) || (l.Description != null && l.Description.Contains(uo.OrderNumber)));
                        if (uncolLine != null)
                        {
                            collected = 0;
                        }
                        else
                        {
                            // 3) Check if it had an individual DELV-CUST entry
                            var delvCustEntry = await _db.JournalEntries
                                .Include(e => e.Lines)
                                .FirstOrDefaultAsync(e => e.OrderId == uo.Id && e.Reference != null && e.Reference.StartsWith("DELV-CUST-") && e.Status == JournalEntryStatus.Posted);

                            if (delvCustEntry != null)
                            {
                                collected = delvCustEntry.Lines.Where(l => l.Debit > 0).Select(l => l.Debit).FirstOrDefault();
                            }
                            else if (uo.Status == OrderStatus.Returned || uo.Status == OrderStatus.Cancelled || uo.Status == OrderStatus.ReturnInShipping)
                            {
                                collected = 0;
                            }
                            else
                            {
                                collected = uo.TotalAmount;
                            }
                        }
                    }

                    bool uoIsSecondReturn = uo.ReturnCourierSettlementReference == refKey && uo.CourierSettlementReference != refKey;
                    decimal shippingCost = uoIsSecondReturn ? (uo.ReturnActualDeliveryCost ?? uo.ActualDeliveryCost) : uo.ActualDeliveryCost;
                    totalUnsettledNet += (collected - shippingCost);
                }

                // 1. Adjust SETTLE-UNCOLLECTED
                if (settleUncollectedEntry != null)
                {
                    foreach (var uo in unsettledOrdersInGroup)
                    {
                        var matchingLines = settleUncollectedEntry.Lines
                            .Where(l => (l.OrderId.HasValue && l.OrderId.Value == uo.Id) || (l.Description != null && l.Description.Contains(uo.OrderNumber)))
                            .ToList();

                        foreach (var ml in matchingLines)
                        {
                            settleUncollectedEntry.Lines.Remove(ml);
                            _db.JournalLines.Remove(ml);
                        }
                    }

                    var remainingCreditLines = settleUncollectedEntry.Lines.Where(l => l.Credit > 0).ToList();
                    decimal newTotalUncollected = remainingCreditLines.Sum(l => l.Credit);

                    if (newTotalUncollected <= 0 || !remainingCreditLines.Any())
                    {
                        _db.JournalLines.RemoveRange(settleUncollectedEntry.Lines);
                        _db.JournalEntries.Remove(settleUncollectedEntry);
                    }
                    else
                    {
                        var debitLine = settleUncollectedEntry.Lines.FirstOrDefault(l => l.Debit > 0);
                        if (debitLine != null)
                        {
                            debitLine.Debit = newTotalUncollected;
                        }
                    }
                }

                // 2. Adjust SETTLE-CUST
                if (settleCustEntry != null)
                {
                    foreach (var uo in unsettledOrdersInGroup)
                    {
                        var matchingLines = settleCustEntry.Lines
                            .Where(l => (l.OrderId.HasValue && l.OrderId.Value == uo.Id) || (l.Description != null && l.Description.Contains(uo.OrderNumber)))
                            .ToList();

                        foreach (var ml in matchingLines)
                        {
                            settleCustEntry.Lines.Remove(ml);
                            _db.JournalLines.Remove(ml);
                        }
                    }

                    var remainingCustCredits = settleCustEntry.Lines.Where(l => l.Credit > 0).ToList();
                    decimal newTotalCustCollected = remainingCustCredits.Sum(l => l.Credit);

                    if (newTotalCustCollected <= 0 || !remainingCustCredits.Any())
                    {
                        _db.JournalLines.RemoveRange(settleCustEntry.Lines);
                        _db.JournalEntries.Remove(settleCustEntry);
                    }
                    else
                    {
                        var debitLine = settleCustEntry.Lines.FirstOrDefault(l => l.Debit > 0);
                        if (debitLine != null)
                        {
                            debitLine.Debit = newTotalCustCollected;
                        }
                    }
                }

                // 2b. Adjust SETTLE-OFFSET
                if (settleOffsetEntry != null)
                {
                    foreach (var uo in unsettledOrdersInGroup)
                    {
                        var matchingLines = settleOffsetEntry.Lines
                            .Where(l => (l.OrderId.HasValue && l.OrderId.Value == uo.Id) || (l.Description != null && l.Description.Contains(uo.OrderNumber)))
                            .ToList();

                        foreach (var ml in matchingLines)
                        {
                            settleOffsetEntry.Lines.Remove(ml);
                            _db.JournalLines.Remove(ml);
                        }
                    }

                    if (!settleOffsetEntry.Lines.Any() || settleOffsetEntry.Lines.Sum(l => l.Debit) <= 0)
                    {
                        _db.JournalLines.RemoveRange(settleOffsetEntry.Lines);
                        _db.JournalEntries.Remove(settleOffsetEntry);
                    }
                }

                // 3. Adjust SETTLE-EXP
                if (settleExpEntry != null)
                {
                    decimal newTotalShipping = remainingOrdersInGroup.Sum(o =>
                        (o.ReturnCourierSettlementReference == refKey && o.CourierSettlementReference != refKey)
                            ? (o.ReturnActualDeliveryCost ?? o.ActualDeliveryCost)
                            : o.ActualDeliveryCost);
                    if (newTotalShipping <= 0)
                    {
                        _db.JournalLines.RemoveRange(settleExpEntry.Lines);
                        _db.JournalEntries.Remove(settleExpEntry);
                    }
                    else
                    {
                        var debitLine = settleExpEntry.Lines.FirstOrDefault(l => l.Debit > 0);
                        var creditLine = settleExpEntry.Lines.FirstOrDefault(l => l.Credit > 0);
                        if (debitLine != null) debitLine.Debit = newTotalShipping;
                        if (creditLine != null) creditLine.Credit = newTotalShipping;
                    }
                }

                // 4. Adjust SETTLE-COLLECTION or SETTLE-DEFICIT (including sign-flip handling!)
                if (settleCollectionEntry != null)
                {
                    var debitLine = settleCollectionEntry.Lines.FirstOrDefault(l => l.Debit > 0);
                    var creditLine = settleCollectionEntry.Lines.FirstOrDefault(l => l.Credit > 0);

                    if (debitLine != null && creditLine != null)
                    {
                        decimal newNet = Math.Round(debitLine.Debit - totalUnsettledNet, 2);
                        if (Math.Abs(newNet) <= 0.01m)
                        {
                            _db.JournalLines.RemoveRange(settleCollectionEntry.Lines);
                            _db.JournalEntries.Remove(settleCollectionEntry);
                        }
                        else if (newNet > 0)
                        {
                            debitLine.Debit = newNet;
                            creditLine.Credit = newNet;

                            if (!string.IsNullOrEmpty(debitLine.Description))
                            {
                                debitLine.Description = System.Text.RegularExpressions.Regex.Replace(
                                    debitLine.Description,
                                    @"\d+\s*طلبات",
                                    $"{remainingOrdersInGroup.Count} طلبات"
                                );
                            }
                        }
                        else
                        {
                            // Flipped from net collection to net deficit: swap Debit/Credit accounts and update type/reference
                            decimal absDeficit = Math.Abs(newNet);
                            int cashAccId = debitLine.AccountId;
                            int courierAccId = creditLine.AccountId;
                            debitLine.AccountId = courierAccId;
                            debitLine.Debit = absDeficit;
                            debitLine.Credit = 0;
                            creditLine.AccountId = cashAccId;
                            creditLine.Debit = 0;
                            creditLine.Credit = absDeficit;
                            settleCollectionEntry.Type = JournalEntryType.PaymentVoucher;
                            if (settleCollectionEntry.Reference != null)
                                settleCollectionEntry.Reference = settleCollectionEntry.Reference.Replace("SETTLE-COLLECTION-", "SETTLE-DEFICIT-");
                        }
                    }
                }
                else if (settleDeficitEntry != null)
                {
                    // In SETTLE-DEFICIT: debitLine = Courier, creditLine = Cash, original batch net = -debitLine.Debit
                    var debitLine = settleDeficitEntry.Lines.FirstOrDefault(l => l.Debit > 0);
                    var creditLine = settleDeficitEntry.Lines.FirstOrDefault(l => l.Credit > 0);

                    if (debitLine != null && creditLine != null)
                    {
                        decimal newNet = Math.Round((-debitLine.Debit) - totalUnsettledNet, 2);
                        if (Math.Abs(newNet) <= 0.01m)
                        {
                            _db.JournalLines.RemoveRange(settleDeficitEntry.Lines);
                            _db.JournalEntries.Remove(settleDeficitEntry);
                        }
                        else if (newNet < 0)
                        {
                            decimal absDeficit = Math.Abs(newNet);
                            debitLine.Debit = absDeficit;
                            creditLine.Credit = absDeficit;

                            if (!string.IsNullOrEmpty(creditLine.Description))
                            {
                                creditLine.Description = System.Text.RegularExpressions.Regex.Replace(
                                    creditLine.Description,
                                    @"\d+\s*طلبات",
                                    $"{remainingOrdersInGroup.Count} طلبات"
                                );
                            }
                        }
                        else
                        {
                            // Flipped from net deficit to net collection: swap Debit/Credit accounts and update type/reference
                            int courierAccId = debitLine.AccountId;
                            int cashAccId = creditLine.AccountId;
                            debitLine.AccountId = cashAccId;
                            debitLine.Debit = newNet;
                            debitLine.Credit = 0;
                            creditLine.AccountId = courierAccId;
                            creditLine.Debit = 0;
                            creditLine.Credit = newNet;
                            settleDeficitEntry.Type = JournalEntryType.ReceiptVoucher;
                            if (settleDeficitEntry.Reference != null)
                                settleDeficitEntry.Reference = settleDeficitEntry.Reference.Replace("SETTLE-DEFICIT-", "SETTLE-COLLECTION-");
                        }
                    }
                }
            }

            // Finally, ONLY reset the settlement status matching refKey for the requested orders!
            foreach (var order in unsettledOrdersInGroup)
            {
                if (order.CourierSettlementReference == refKey)
                {
                    order.IsSettledWithCourier = false;
                    order.CourierSettlementDate = null;
                    order.CourierSettlementReference = null;
                }
                if (order.ReturnCourierSettlementReference == refKey)
                {
                    order.IsReturnSettledWithCourier = false;
                    order.ReturnCourierSettlementDate = null;
                    order.ReturnCourierSettlementReference = null;
                }
            }

            // If unsettling -RTN orders, also reopen Return settlement on their parent orders when they shared this batch ref
            var unsettledRtnParents = unsettledOrdersInGroup
                .Where(o => o.OrderNumber.EndsWith("-RTN", StringComparison.OrdinalIgnoreCase) && o.OrderNumber.Length > 4)
                .Select(o => o.OrderNumber[..^4])
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (unsettledRtnParents.Count > 0)
            {
                string childMarkerRef = $"RTN-CHILD:{refKey}";
                var linkedParents = await _db.Orders
                    .Where(p => unsettledRtnParents.Contains(p.OrderNumber) &&
                                (p.ReturnCourierSettlementReference == refKey || p.ReturnCourierSettlementReference == childMarkerRef))
                    .ToListAsync();
                foreach (var p in linkedParents)
                {
                    p.IsReturnSettledWithCourier = false;
                    p.ReturnCourierSettlementDate = null;
                    p.ReturnCourierSettlementReference = null;
                }
            }

            // Symmetrically reopen -RTN shadow orders whose parent return settlement shared this batch ref
            var unsettledParentRtnNames = unsettledOrdersInGroup
                .Where(o => !o.OrderNumber.EndsWith("-RTN", StringComparison.OrdinalIgnoreCase) && !o.IsReturnSettledWithCourier)
                .Select(o => o.OrderNumber + "-RTN")
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (unsettledParentRtnNames.Count > 0)
            {
                string parentMarkerRef = $"PARENT-SETTLED:{refKey}";
                var linkedChildRtns = await _db.Orders
                    .Where(r => unsettledParentRtnNames.Contains(r.OrderNumber) &&
                                (r.CourierSettlementReference == refKey || r.CourierSettlementReference == parentMarkerRef ||
                                 r.ReturnCourierSettlementReference == refKey || r.ReturnCourierSettlementReference == parentMarkerRef))
                    .ToListAsync();
                foreach (var r in linkedChildRtns)
                {
                    r.IsSettledWithCourier = false;
                    r.CourierSettlementDate = null;
                    r.CourierSettlementReference = null;
                    r.IsReturnSettledWithCourier = false;
                    r.ReturnCourierSettlementDate = null;
                    r.ReturnCourierSettlementReference = null;
                }
            }
        }

        await _db.SaveChangesAsync();
        try { Hangfire.BackgroundJob.Enqueue<IAccountingService>(a => a.SyncEntityBalancesAsync()); } catch { }

        return Ok(new { success = true, count = orders.Count });
    }

    [HttpPost("sync-bosta-prices")]
    public async Task<IActionResult> SyncBostaPrices([FromBody] SyncBostaPricesRequest request)
    {
        if (request == null || request.OrderIds == null || !request.OrderIds.Any())
            return BadRequest("يجب تحديد الطلبات.");

        var storeSettings = await _db.StoreInfo.AsNoTracking().FirstOrDefaultAsync(s => s.StoreConfigId == 1);
        var companiesById = await _db.ShippingCompanies.AsNoTracking().ToDictionaryAsync(c => c.Id);

        using var client = new System.Net.Http.HttpClient();

        var orders = await _db.Orders
            .Where(o => request.OrderIds.Contains(o.Id) && !string.IsNullOrEmpty(o.BostaDeliveryId))
            .ToListAsync();

        if (!orders.Any())
            return BadRequest("لا توجد طلبات برقم تتبع بوسطة في القائمة المحددة.");

        int successCount = 0;
        List<string> debugLogs = new();

        foreach (var order in orders)
        {
            try
            {
                var orderCompany = order.ShippingCompanyId.HasValue && companiesById.TryGetValue(order.ShippingCompanyId.Value, out var comp) ? comp : null;
                string? apiKey = !string.IsNullOrWhiteSpace(orderCompany?.ApiKey) ? orderCompany.ApiKey : storeSettings?.BostaApiKey;
                if (string.IsNullOrWhiteSpace(apiKey))
                {
                    debugLogs.Add($"Order #{order.OrderNumber}: Missing Bosta API Key");
                    continue;
                }
                bool useSandbox = !string.IsNullOrWhiteSpace(orderCompany?.ApiKey) ? orderCompany.UseSandbox : (storeSettings?.BostaUseSandbox ?? false);
                string baseUrl = useSandbox ? "https://stg-api.bosta.co" : "https://api.bosta.co";
                string? id = order.BostaDeliveryId;
                string? trk = order.BostaTrackingNumber;
                string? refNum = order.OrderNumber;
                List<string> possibleEndpoints = new();
                if (!string.IsNullOrEmpty(id))
                {
                    possibleEndpoints.Add($"/api/v2/deliveries/{id}");
                    possibleEndpoints.Add($"/api/v0/deliveries/{id}");
                }
                if (!string.IsNullOrEmpty(trk))
                {
                    possibleEndpoints.Add($"/api/v2/deliveries/awb/{trk}");
                    possibleEndpoints.Add($"/api/v0/deliveries?trackingNumber={trk}");
                }
                if (!string.IsNullOrEmpty(refNum))
                {
                    possibleEndpoints.Add($"/api/v2/deliveries/business/{refNum}");
                }

                if (!debugLogs.Any(l => l.StartsWith("Base URL:")))
                    debugLogs.Add($"Base URL: {baseUrl}");

                bool foundValidResponse = false;

                foreach (var endpoint in possibleEndpoints)
                {
                    if (foundValidResponse || string.IsNullOrEmpty(endpoint.Split('/').Last())) continue;

                    using var reqMsg = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}{endpoint}");
                    reqMsg.Headers.Add("Authorization", apiKey);
                    var response = await client.SendAsync(reqMsg);
                    var jsonStr = await response.Content.ReadAsStringAsync();
                    
                    if (response.IsSuccessStatusCode && jsonStr.TrimStart().StartsWith("{"))
                    {
                        foundValidResponse = true;
                        using var doc = System.Text.Json.JsonDocument.Parse(jsonStr);
                        var root = doc.RootElement;
                        
                        decimal foundCost = 0;
                        
                        var targetElement = root;
                        if (root.TryGetProperty("message", out var msgObj) && msgObj.ValueKind == System.Text.Json.JsonValueKind.Object)
                        {
                            targetElement = msgObj; // Some Bosta v0 endpoints return it in "message"
                        }
                        else if (root.TryGetProperty("data", out var dataObj))
                        {
                            if (dataObj.ValueKind == System.Text.Json.JsonValueKind.Array && dataObj.GetArrayLength() > 0)
                                targetElement = dataObj[0];
                            else if (dataObj.ValueKind == System.Text.Json.JsonValueKind.Object)
                                targetElement = dataObj;
                        }


                        // Try to find the pricing object
                        var pricingObj = targetElement;
                        if (targetElement.TryGetProperty("pricing", out var pObj) && pObj.ValueKind == System.Text.Json.JsonValueKind.Object)
                        {
                            pricingObj = pObj;
                        }

                        // Extract individual fee components
                        decimal shipmentFees = pricingObj.TryGetProperty("shipmentFees", out var sProp) && sProp.TryGetDecimal(out var sVal) ? sVal : 0;
                        decimal codFees = pricingObj.TryGetProperty("cashOnDelivery", out var cProp) && cProp.TryGetDecimal(out var cVal) ? cVal : 0;
                        decimal returnFees = pricingObj.TryGetProperty("returnFees", out var rProp) && rProp.TryGetDecimal(out var rVal) ? rVal : 0;
                        decimal vat = pricingObj.TryGetProperty("vat", out var vProp) && vProp.TryGetDecimal(out var vVal) ? vVal : 0;
                        decimal insurance = pricingObj.TryGetProperty("insurance", out var iProp) && iProp.TryGetDecimal(out var iVal) ? iVal : 0;

                        if (shipmentFees > 0 || codFees > 0 || returnFees > 0)
                        {
                            if (vat == 0) 
                            {
                                // Calculate 14% VAT if not explicitly provided
                                vat = (shipmentFees + codFees + returnFees + insurance) * 0.14m;
                            }
                            foundCost = Math.Round(shipmentFees + codFees + returnFees + insurance + vat, 2);
                        }
                        else 
                        {
                            // Fallback to log backward search if pricing object is empty
                            if (targetElement.TryGetProperty("log", out var logArray) && logArray.ValueKind == System.Text.Json.JsonValueKind.Array)
                            {
                                for (int j = logArray.GetArrayLength() - 1; j >= 0; j--)
                                {
                                    var logItem = logArray[j];
                                    if (logItem.TryGetProperty("actionsList", out var actionsList) && 
                                        actionsList.TryGetProperty("pricing", out var logPricing) && 
                                        logPricing.TryGetProperty("after", out var pricingAfter) &&
                                        pricingAfter.TryGetProperty("priceAfterVat", out var priceAfterVatProp) && 
                                        priceAfterVatProp.TryGetDecimal(out var logPrice))
                                    {
                                        foundCost = Math.Round(logPrice, 2);
                                        break;
                                    }
                                }
                            }

                            if (foundCost == 0 && targetElement.TryGetProperty("price", out var priceProp) && priceProp.TryGetDecimal(out var priceObjVal))
                            {
                                foundCost = Math.Round(priceObjVal, 2);
                            }
                        }

                        if (foundCost == 0)
                        {
                            debugLogs.Add($"Order {order.Id} RAW: {targetElement.GetRawText()}");
                        }

                        if (foundCost > 0)
                        {
                            if (order.IsSettledWithCourier && !order.IsReturnSettledWithCourier)
                            {
                                order.ReturnActualDeliveryCost = Math.Round(foundCost, 2);
                                successCount++;
                            }
                            else if (!order.IsSettledWithCourier)
                            {
                                order.ActualDeliveryCost = Math.Round(foundCost, 2);
                                successCount++;
                            }
                        }
                    }
                    else
                    {
                        debugLogs.Add($"Order {order.Id} Failed API Call ({endpoint}): {response.StatusCode} - {jsonStr}");
                    }
                } // End foreach endpoint
            }
            catch (Exception ex) 
            { 
                debugLogs.Add($"Order {order.Id} Exception: {ex.Message}");
            }
        }

        int failedCount = orders.Count - successCount;

        if (successCount > 0)
        {
            await _db.SaveChangesAsync();
            return Ok(new { success = true, syncedCount = successCount, failedCount = failedCount, totalRequested = orders.Count });
        }
        else
        {
            var importantLogs = debugLogs.Where(l => l.Contains("Failed API Call") || l.Contains("RAW:") || l.Contains("Exception:")).Take(5);
            string errorDetails = importantLogs.Any() ? string.Join(" \n ", importantLogs) : "لا يوجد تفاصيل";
            return BadRequest($"فشل تحديث أسعار بوسطة لجميع الطلبات المحددة (عدد {failedCount}). \n تفاصيل: \n {errorDetails}");
        }
    }

    [HttpPost("bulk-settle-historical-range")]
    [Authorize(Roles = "Admin,SuperAdmin")]
    public async Task<IActionResult> BulkSettleHistoricalRange([FromBody] BulkHistoricalSettlementDto dto)
    {
        if (dto.FromDate == default || dto.ToDate == default)
            return BadRequest("يرجى تحديد تاريخ بداية ونهاية صحيح للفترة المطلوب تسويتها.");

        var from = dto.FromDate.Date;
        var to = dto.ToDate.Date.AddDays(1).AddTicks(-1);

        var validStatuses = new[] { OrderStatus.Delivered, OrderStatus.Returned, OrderStatus.PartiallyReturned };

        var query = _db.Orders
            .Where(o => validStatuses.Contains(o.Status) && 
                        !o.IsSettledWithCourier && 
                        o.Source != OrderSource.POS &&
                        o.FulfillmentType != FulfillmentType.Pickup &&
                        o.ShippingType != "Pickup" &&
                        o.CreatedAt >= from && 
                        o.CreatedAt <= to);

        if (dto.ShippingCompanyId.HasValue && dto.ShippingCompanyId.Value > 0)
        {
            query = query.Where(o => o.ShippingCompanyId == dto.ShippingCompanyId.Value);
        }

        ShippingCompany? targetCompany = null;
        if (dto.ShippingCompanyId.HasValue && dto.ShippingCompanyId.Value > 0)
        {
            targetCompany = await _db.ShippingCompanies.FindAsync(dto.ShippingCompanyId.Value);
        }

        if (targetCompany == null)
        {
            targetCompany = await _db.ShippingCompanies.FirstOrDefaultAsync(c => 
                c.NameAr.Contains("AS") || 
                c.NameAr.Contains("A&S") ||
                (c.NameEn != null && (c.NameEn.Contains("AS") || c.NameEn.Contains("A&S")))
            );
        }

        var orders = await query.ToListAsync();

        int count = 0;
        var now = TimeHelper.GetEgyptTime();
        string refStr = !string.IsNullOrWhiteSpace(dto.Reference) ? dto.Reference : "تسوية تاريخية سابقة (بدون قيد مكرر)";

        foreach (var o in orders)
        {
            if (targetCompany != null)
            {
                o.ShippingCompanyId = targetCompany.Id;
                o.ShippingCarrierName = targetCompany.NameAr;
            }
            o.IsSettledWithCourier = true;
            o.CourierSettlementDate = now;
            o.CourierSettlementReference = refStr;
            if (validStatuses.Contains(o.Status) && o.Status != OrderStatus.Delivered || o.OrderNumber.EndsWith("-RTN", StringComparison.OrdinalIgnoreCase))
            {
                o.IsReturnSettledWithCourier = true;
                o.ReturnCourierSettlementDate = now;
                o.ReturnCourierSettlementReference = refStr;
            }
            count++;
        }

        if (count > 0)
        {
            await _db.SaveChangesAsync();
        }

        return Ok(new { 
            success = true, 
            count, 
            shippingCompanyName = targetCompany?.NameAr ?? "شركة شحن AS",
            message = $"تم ربط وتسوية حالة {count} طلب أونلاين مسلم بشركة ({targetCompany?.NameAr ?? "AS"}) في الفترة من {from:yyyy-MM-dd} إلى {to:yyyy-MM-dd} بدون قيود محاسبية مكررة." 
        });
    }




    [HttpGet("historical-summary")]
    [Authorize(Roles = "Admin,SuperAdmin")]
    public async Task<IActionResult> GetHistoricalSummary()
    {
        var firstSettledOrder = await _db.Orders
            .AsNoTracking()
            .Where(o => o.IsSettledWithCourier && 
                        (o.CourierSettlementDate != null || o.CourierSettlementReference != null) &&
                        o.Source != OrderSource.POS &&
                        o.FulfillmentType != FulfillmentType.Pickup &&
                        o.ShippingType != "Pickup")
            .OrderBy(o => o.CourierSettlementDate ?? o.CreatedAt)
            .FirstOrDefaultAsync();

        DateTime? firstSettledDate = firstSettledOrder?.CourierSettlementDate ?? firstSettledOrder?.CreatedAt;

        var earliestOrder = await _db.Orders
            .AsNoTracking()
            .Where(o => o.Source != OrderSource.POS &&
                        o.FulfillmentType != FulfillmentType.Pickup &&
                        o.ShippingType != "Pickup")
            .OrderBy(o => o.CreatedAt)
            .FirstOrDefaultAsync();

        DateTime earliestCreated = earliestOrder?.CreatedAt ?? TimeHelper.GetEgyptTime();

        DateTime cutoff = firstSettledDate ?? TimeHelper.GetEgyptTime();

        var validStatuses = new[] { OrderStatus.Delivered, OrderStatus.Returned, OrderStatus.PartiallyReturned };

        var pendingBeforeCutoff = await _db.Orders
            .AsNoTracking()
            .Where(o => validStatuses.Contains(o.Status) && 
                        !o.IsSettledWithCourier && 
                        o.Source != OrderSource.POS &&
                        o.FulfillmentType != FulfillmentType.Pickup &&
                        o.ShippingType != "Pickup" &&
                        o.CreatedAt < cutoff)
            .ToListAsync();

        var asCompany = await _db.ShippingCompanies.FirstOrDefaultAsync(c => 
            c.NameAr.Contains("AS") || 
            c.NameAr.Contains("A&S") ||
            (c.NameEn != null && (c.NameEn.Contains("AS") || c.NameEn.Contains("A&S")))
        );

        return Ok(new {
            hasSettlements = firstSettledOrder != null,
            firstSettledOrderNumber = firstSettledOrder?.OrderNumber,
            firstSettledDate = firstSettledDate?.ToString("yyyy-MM-dd HH:mm"),
            firstSettledReference = firstSettledOrder?.CourierSettlementReference,
            earliestOrderDate = earliestCreated.ToString("yyyy-MM-dd"),
            suggestedFromDate = earliestCreated.ToString("yyyy-MM-dd"),
            suggestedToDate = firstSettledDate?.AddDays(-1).ToString("yyyy-MM-dd") ?? TimeHelper.GetEgyptTime().ToString("yyyy-MM-dd"),
            pendingHistoricalCount = pendingBeforeCutoff.Count,
            pendingHistoricalTotalAmount = pendingBeforeCutoff.Sum(o => o.TotalAmount),
            asCompanyId = asCompany?.Id,
            asCompanyName = asCompany?.NameAr ?? "شركة شحن AS"
        });
    }




    [HttpPost("bulk-settle-before-first")]
    [Authorize(Roles = "Admin,SuperAdmin")]
    public async Task<IActionResult> BulkSettleBeforeFirst()
    {
        var firstSettledOrder = await _db.Orders
            .AsNoTracking()
            .Where(o => o.IsSettledWithCourier && 
                        (o.CourierSettlementDate != null || o.CourierSettlementReference != null) &&
                        o.Source != OrderSource.POS &&
                        o.FulfillmentType != FulfillmentType.Pickup &&
                        o.ShippingType != "Pickup")
            .OrderBy(o => o.CourierSettlementDate ?? o.CreatedAt)
            .FirstOrDefaultAsync();

        DateTime cutoff = firstSettledOrder?.CourierSettlementDate ?? firstSettledOrder?.CreatedAt ?? TimeHelper.GetEgyptTime();

        var validStatuses = new[] { OrderStatus.Delivered, OrderStatus.Returned, OrderStatus.PartiallyReturned };

        var ordersToSettle = await _db.Orders
            .Where(o => validStatuses.Contains(o.Status) && 
                        !o.IsSettledWithCourier && 
                        o.Source != OrderSource.POS &&
                        o.FulfillmentType != FulfillmentType.Pickup &&
                        o.ShippingType != "Pickup" &&
                        o.CreatedAt < cutoff)
            .ToListAsync();

        var asCompany = await _db.ShippingCompanies.FirstOrDefaultAsync(c => 
            c.NameAr.Contains("AS") || 
            c.NameAr.Contains("A&S") ||
            (c.NameEn != null && (c.NameEn.Contains("AS") || c.NameEn.Contains("A&S")))
        );

        int count = 0;
        var now = TimeHelper.GetEgyptTime();
        string refStr = $"تسوية تاريخية مجمعة للطلبات السابقة لأول تسوية ({cutoff:yyyy-MM-dd})";

        foreach (var o in ordersToSettle)
        {
            if (asCompany != null)
            {
                o.ShippingCompanyId = asCompany.Id;
                o.ShippingCarrierName = asCompany.NameAr;
            }
            o.IsSettledWithCourier = true;
            o.CourierSettlementDate = now;
            o.CourierSettlementReference = refStr;
            count++;
        }

        if (count > 0)
        {
            await _db.SaveChangesAsync();
        }

        return Ok(new {
            success = true,
            count,
            cutoffDate = cutoff.ToString("yyyy-MM-dd"),
            message = $"تم ربط وتسوية حالة {count} طلب أونلاين مسلم بشركة ({asCompany?.NameAr ?? "AS"}) قبل تاريخ ({cutoff:yyyy-MM-dd}) بدون قيود محاسبية مكررة."
        });
    }




    [HttpPost("import-as-excel")]
    [Authorize(Roles = "Admin,SuperAdmin")]
    public async Task<IActionResult> ImportAsExcel([FromBody] ImportAsExcelDto dto)
    {
        if (dto.Rows == null || !dto.Rows.Any())
            return BadRequest("شيت الإكسيل فارغ أو لا يحتوي على أي شحنات.");

        var asCompany = await _db.ShippingCompanies.FirstOrDefaultAsync(c => 
            c.NameAr.Contains("AS") || 
            c.NameAr.Contains("A&S") ||
            (c.NameEn != null && (c.NameEn.Contains("AS") || c.NameEn.Contains("A&S")))
        );

        int settledCount = 0;
        int updatedStatusCount = 0;
        decimal totalCodSettled = 0;
        decimal totalFeesRecorded = 0;
        var now = TimeHelper.GetEgyptTime();

        var allOrders = await _db.Orders
            .Include(o => o.Customer)
            .Where(o => o.Source != OrderSource.POS && 
                        o.FulfillmentType != FulfillmentType.Pickup && 
                        o.ShippingType != "Pickup" &&
                        o.Status != OrderStatus.Cancelled)
            .ToListAsync();

        var unmatchedList = new List<object>();
        var matchedOrderIds = new List<int>();
        var awaitingWarehouseOrderNumbers = new List<string>();
        var newRtnOrdersAs = new List<Order>();
        var asStatusTransitions = new List<(int OrderId, OrderStatus TargetStatus, string Note)>();
        var asActorUserId = User?.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? "CourierExcel";

        foreach (var row in dto.Rows)
        {
            string waybill = row.WaybillNo?.Trim() ?? "";
            string receiver = row.ReceiverName?.Trim() ?? "";
            bool isReturnSign = row.SigningStatus?.Equals("Return Sign", StringComparison.OrdinalIgnoreCase) == true;
            decimal cod = row.CodAmount;
            decimal fees = row.TotalFees;

            // 1. Try match by tracking number
            Order? matchedOrder = null;
            if (!string.IsNullOrEmpty(waybill))
            {
                matchedOrder = allOrders.FirstOrDefault(o => 
                    (!string.IsNullOrEmpty(o.ShippingTrackingNumber) && o.ShippingTrackingNumber.Equals(waybill, StringComparison.OrdinalIgnoreCase)) ||
                    (!string.IsNullOrEmpty(o.BostaTrackingNumber) && o.BostaTrackingNumber.Equals(waybill, StringComparison.OrdinalIgnoreCase))
                );
            }

            // 2. Try match by Receiver Name & amount if tracking not matched
            if (matchedOrder == null && !string.IsNullOrEmpty(receiver))
            {
                matchedOrder = allOrders.FirstOrDefault(o => 
                    !o.IsSettledWithCourier &&
                    (o.Customer != null && !string.IsNullOrEmpty(o.Customer.FullName) && (o.Customer.FullName.Contains(receiver) || receiver.Contains(o.Customer.FullName)))
                );
            }

            if (matchedOrder != null)
            {
                if (isReturnSign)
                {
                    if (matchedOrder.IsSettledWithCourier && matchedOrder.IsReturnSettledWithCourier)
                        continue;

                    // إذا كان الطلب قد سُوّي توصيله مسبقاً، لا نلغي التسوية الأولى بل ننشئ تسوية مرتجع منفصلة
                    // 🛡️ لا يصبح سجل -RTN قابلاً للتسوية إلا إذا كان الطلب الأصلي وصل المخزن فعلياً (Returned/PartiallyReturned) أو أُغلق كفقد/تعويض
                    if (!matchedOrder.OrderNumber.EndsWith("-RTN", StringComparison.OrdinalIgnoreCase) &&
                        matchedOrder.IsSettledWithCourier)
                    {
                        bool parentConfirmedOrLost = matchedOrder.Status == OrderStatus.Returned ||
                                                     matchedOrder.Status == OrderStatus.PartiallyReturned ||
                                                     (int)matchedOrder.Status == 11;
                        var targetRtnStatus = parentConfirmedOrLost ? OrderStatus.Returned : OrderStatus.ReturnInShipping;

                        string rtnOrderNumber = $"{matchedOrder.OrderNumber}-RTN";
                        var rtnOrder = allOrders.FirstOrDefault(o => o.OrderNumber.Equals(rtnOrderNumber, StringComparison.OrdinalIgnoreCase));
                        if (rtnOrder == null)
                        {
                            rtnOrder = new Order
                            {
                                OrderNumber = rtnOrderNumber,
                                CustomerId = matchedOrder.CustomerId,
                                Source = matchedOrder.Source,
                                ShippingCompanyId = asCompany?.Id ?? matchedOrder.ShippingCompanyId,
                                ShippingCarrierName = asCompany?.NameAr ?? matchedOrder.ShippingCarrierName,
                                ShippingType = "AS",
                                ShippingTrackingNumber = !string.IsNullOrEmpty(waybill) ? waybill : matchedOrder.ShippingTrackingNumber,
                                Status = targetRtnStatus,
                                PaymentMethod = matchedOrder.PaymentMethod,
                                PaymentStatus = matchedOrder.PaymentStatus,
                                TotalAmount = cod, // COD for return/exchange
                                DeliveryFee = matchedOrder.DeliveryFee,
                                ActualDeliveryCost = Math.Round(fees, 2),
                                BranchId = matchedOrder.BranchId,
                                WarehouseId = matchedOrder.WarehouseId,
                                CreatedAt = now,
                                UpdatedAt = now,
                                IsSettledWithCourier = false,
                                AdminNotes = $"فاتورة تسوية مرتجع لشحنة #{matchedOrder.OrderNumber}"
                            };
                            _db.Orders.Add(rtnOrder);
                            allOrders.Add(rtnOrder);
                            if (parentConfirmedOrLost)
                                newRtnOrdersAs.Add(rtnOrder);
                            else
                                awaitingWarehouseOrderNumbers.Add(rtnOrderNumber);
                            updatedStatusCount++;
                            settledCount++;
                            totalFeesRecorded += fees;
                        }
                        else if (!rtnOrder.IsSettledWithCourier)
                        {
                            rtnOrder.Status = targetRtnStatus;
                            if (cod > 0) rtnOrder.TotalAmount = cod;
                            if (fees > 0) rtnOrder.ActualDeliveryCost = Math.Round(fees, 2);
                            if (!string.IsNullOrEmpty(waybill)) rtnOrder.ShippingTrackingNumber = waybill;
                            if (parentConfirmedOrLost)
                                matchedOrderIds.Add(rtnOrder.Id);
                            else
                                awaitingWarehouseOrderNumbers.Add(rtnOrder.OrderNumber);
                            updatedStatusCount++;
                            settledCount++;
                            totalFeesRecorded += fees;
                        }
                    }
                    else if (!matchedOrder.IsSettledWithCourier)
                    {
                        if (asCompany != null)
                        {
                            matchedOrder.ShippingCompanyId = asCompany.Id;
                            matchedOrder.ShippingCarrierName = asCompany.NameAr;
                        }
                        if (!string.IsNullOrEmpty(waybill))
                        {
                            matchedOrder.ShippingTrackingNumber = waybill;
                        }
                        matchedOrder.ActualDeliveryCost = Math.Round(fees, 2);
                        bool isReadyToSettleReturn = matchedOrder.Status == OrderStatus.Returned ||
                                                     matchedOrder.Status == OrderStatus.PartiallyReturned ||
                                                     (int)matchedOrder.Status == 11;
                        if (!isReadyToSettleReturn && matchedOrder.Status != OrderStatus.ReturnInShipping)
                        {
                            asStatusTransitions.Add((matchedOrder.Id, OrderStatus.ReturnInShipping, "تحديث حالة الطلب إلى مرتجع لدى الشحن من شيت AS"));
                            updatedStatusCount++;
                        }
                        if (isReadyToSettleReturn)
                            matchedOrderIds.Add(matchedOrder.Id);
                        else
                            awaitingWarehouseOrderNumbers.Add(matchedOrder.OrderNumber);
                        settledCount++;
                        totalFeesRecorded += fees;
                    }
                }
                else
                {
                    if (matchedOrder.IsSettledWithCourier)
                        continue;

                    if (asCompany != null)
                    {
                        matchedOrder.ShippingCompanyId = asCompany.Id;
                        matchedOrder.ShippingCarrierName = asCompany.NameAr;
                    }
                    if (!string.IsNullOrEmpty(waybill))
                    {
                        matchedOrder.ShippingTrackingNumber = waybill;
                    }

                    // Take exact AS shipping fee directly from Excel row (rounded to 2 decimal places)
                    matchedOrder.ActualDeliveryCost = Math.Round(fees, 2);
                    matchedOrderIds.Add(matchedOrder.Id);

                    if (row.SigningStatus?.Equals("Normal Sign", StringComparison.OrdinalIgnoreCase) == true)
                    {
                        if (matchedOrder.Status != OrderStatus.Delivered && matchedOrder.Status != OrderStatus.Returned && matchedOrder.Status != OrderStatus.PartiallyReturned && matchedOrder.Status != OrderStatus.ReturnInShipping && matchedOrder.Status != OrderStatus.CourierCompensated)
                        {
                            asStatusTransitions.Add((matchedOrder.Id, OrderStatus.Delivered, "تحديث حالة الطلب إلى تم التوصيل من شيت AS"));
                            updatedStatusCount++;
                        }
                        // 🛡️ NEVER silently overwrite matchedOrder.TotalAmount = cod (breaks SalesInvoice & partial deposit math!)
                    }

                    settledCount++;
                    totalCodSettled += cod > 0 ? cod : Math.Max(0m, matchedOrder.TotalAmount - matchedOrder.PaidAmount);
                    totalFeesRecorded += fees;
                }
            }
            else
            {
                unmatchedList.Add(new { waybill, receiver, cod, fees, status = row.SigningStatus });
            }
        }

        if (settledCount > 0 || newRtnOrdersAs.Count > 0)
        {
            await _db.SaveChangesAsync();
            foreach (var o in newRtnOrdersAs)
            {
                if (o.Id > 0 && !matchedOrderIds.Contains(o.Id))
                    matchedOrderIds.Add(o.Id);
            }
        }

        foreach (var tr in asStatusTransitions)
        {
            try
            {
                await _orderService.UpdateOrderStatusAsync(tr.OrderId, new UpdateOrderStatusDto(tr.TargetStatus, tr.Note), asActorUserId);
            }
            catch { }
        }

        return Ok(new {
            success = true,
            totalInExcel = dto.Rows.Count,
            settledCount = matchedOrderIds.Count,
            updatedStatusCount,
            totalCodSettled,
            totalFeesRecorded,
            unmatchedCount = unmatchedList.Count,
            unmatchedList,
            matchedOrderIds,
            awaitingWarehouseCount = awaitingWarehouseOrderNumbers.Count,
            awaitingWarehouseOrderNumbers,
            message = awaitingWarehouseOrderNumbers.Count > 0
                ? $"تمت مطابقة {matchedOrderIds.Count} طلب جاهز للتسوية، وهناك {awaitingWarehouseOrderNumbers.Count} مرتجع معلّق لدى الشحن بانتظار استلام المخزن أو إثبات الفقد قبل التسوية."
                : $"تم بنجاح مطابقة وتحديث حالة {matchedOrderIds.Count} طلب من شيت AS بدون تسوية محاسبية. يرجى المراجعة والضغط على تسوية."
        });
    }




    [HttpPost("import-bosta-excel")]
    [Authorize(Roles = "Admin,SuperAdmin")]
    public async Task<IActionResult> ImportBostaExcel([FromBody] ImportBostaExcelDto dto)
    {
        if (dto.Rows == null || !dto.Rows.Any())
            return BadRequest("شيت بوسطة فارغ أو لا يحتوي على أي شحنات.");

        var primaryBostaId = await GetPrimaryBostaCompanyIdAsync();
        var bostaCompany = dto.ShippingCompanyId.HasValue
            ? await _db.ShippingCompanies.FirstOrDefaultAsync(c => c.Id == dto.ShippingCompanyId.Value)
            : (primaryBostaId.HasValue ? await _db.ShippingCompanies.FindAsync(primaryBostaId.Value) : null);
        bool isPrimaryBosta = bostaCompany != null && primaryBostaId == bostaCompany.Id;

        int settledCount = 0;
        int updatedStatusCount = 0;
        decimal totalCodSettled = 0;
        var now = TimeHelper.GetEgyptTime();

        var allOrders = await _db.Orders
            .Include(o => o.Customer)
            .Where(o => o.Source != OrderSource.POS && 
                        o.FulfillmentType != FulfillmentType.Pickup && 
                        o.ShippingType != "Pickup" &&
                        o.Status != OrderStatus.Cancelled &&
                        (bostaCompany == null || o.ShippingCompanyId == bostaCompany.Id || (isPrimaryBosta && o.ShippingCompanyId == null)))
            .ToListAsync();

        var unmatchedList = new List<object>();
        var matchedOrderIds = new List<int>();
        var awaitingWarehouseOrderNumbers = new List<string>();
        var newRtnOrdersBosta = new List<Order>();
        var bostaStatusTransitions = new List<(int OrderId, OrderStatus TargetStatus, string Note)>();
        var bostaActorUserId = User?.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? "CourierExcel";

        foreach (var row in dto.Rows)
        {
            string tracking = row.TrackingNumber?.Trim() ?? "";
            string refNo = row.BusinessReferenceNumber?.Trim() ?? "";
            string deliveryState = row.DeliveryState?.Trim() ?? "";
            decimal cod = row.CodAmount;

            // 1. Match by Business Reference Number (OrderNumber like SPT-2608-xxxx)
            Order? matchedOrder = null;
            if (!string.IsNullOrEmpty(refNo))
            {
                matchedOrder = allOrders.FirstOrDefault(o => 
                    o.OrderNumber.Equals(refNo, StringComparison.OrdinalIgnoreCase)
                );
            }

            // 2. Match by Tracking Number if not matched by ref
            if (matchedOrder == null && !string.IsNullOrEmpty(tracking))
            {
                matchedOrder = allOrders.FirstOrDefault(o => 
                    (!string.IsNullOrEmpty(o.ShippingTrackingNumber) && o.ShippingTrackingNumber.Equals(tracking, StringComparison.OrdinalIgnoreCase)) ||
                    (!string.IsNullOrEmpty(o.BostaTrackingNumber) && o.BostaTrackingNumber.Equals(tracking, StringComparison.OrdinalIgnoreCase))
                );
            }

            if (matchedOrder != null)
            {
                string stateLower = deliveryState.ToLower();
                bool isReturnOrExchange = stateLower.Contains("return") || stateLower.Contains("exchange");

                if (isReturnOrExchange && !matchedOrder.OrderNumber.EndsWith("-RTN", StringComparison.OrdinalIgnoreCase) && matchedOrder.IsSettledWithCourier)
                {
                    if (matchedOrder.IsSettledWithCourier && matchedOrder.IsReturnSettledWithCourier)
                        continue;

                    // إذا كان الطلب تم تسليمه أو تسويته مسبقاً كتوصيل، لا نلغي التسوية الأولى
                    // 🛡️ لا يصبح سجل -RTN قابلاً للتسوية إلا إذا وصل الطلب الأصلي للمخزن أو أُغلق كفقد/تعويض
                    bool parentConfirmedOrLost = matchedOrder.Status == OrderStatus.Returned ||
                                                 matchedOrder.Status == OrderStatus.PartiallyReturned ||
                                                 (int)matchedOrder.Status == 11;
                    var targetRtnStatus = parentConfirmedOrLost ? OrderStatus.Returned : OrderStatus.ReturnInShipping;

                    string rtnOrderNumber = $"{matchedOrder.OrderNumber}-RTN";
                    var rtnOrder = allOrders.FirstOrDefault(o => o.OrderNumber.Equals(rtnOrderNumber, StringComparison.OrdinalIgnoreCase));
                    if (rtnOrder == null)
                    {
                        rtnOrder = new Order
                        {
                            OrderNumber = rtnOrderNumber,
                            CustomerId = matchedOrder.CustomerId,
                            Source = matchedOrder.Source,
                            ShippingCompanyId = bostaCompany?.Id ?? matchedOrder.ShippingCompanyId,
                            ShippingCarrierName = bostaCompany?.NameAr ?? matchedOrder.ShippingCarrierName,
                            ShippingType = "Bosta",
                            ShippingTrackingNumber = !string.IsNullOrEmpty(tracking) ? tracking : matchedOrder.ShippingTrackingNumber,
                            BostaTrackingNumber = !string.IsNullOrEmpty(tracking) ? tracking : matchedOrder.BostaTrackingNumber,
                            Status = targetRtnStatus,
                            PaymentMethod = matchedOrder.PaymentMethod,
                            PaymentStatus = matchedOrder.PaymentStatus,
                            TotalAmount = cod, // التحصيل في شحنة المرتجع/الاستبدال (مثلاً 170 أو 0)
                            DeliveryFee = matchedOrder.DeliveryFee,
                            ActualDeliveryCost = matchedOrder.ActualDeliveryCost,
                            BranchId = matchedOrder.BranchId,
                            WarehouseId = matchedOrder.WarehouseId,
                            CreatedAt = now,
                            UpdatedAt = now,
                            IsSettledWithCourier = false,
                            AdminNotes = $"فاتورة تسوية مرتجع لشحنة #{matchedOrder.OrderNumber}"
                        };
                        _db.Orders.Add(rtnOrder);
                        allOrders.Add(rtnOrder);
                        if (parentConfirmedOrLost)
                            newRtnOrdersBosta.Add(rtnOrder);
                        else
                            awaitingWarehouseOrderNumbers.Add(rtnOrderNumber);
                        updatedStatusCount++;
                    }
                    else if (!rtnOrder.IsSettledWithCourier)
                    {
                        rtnOrder.Status = targetRtnStatus;
                        if (cod > 0) rtnOrder.TotalAmount = cod;
                        if (!string.IsNullOrEmpty(tracking))
                        {
                            rtnOrder.ShippingTrackingNumber = tracking;
                            rtnOrder.BostaTrackingNumber = tracking;
                        }
                        if (parentConfirmedOrLost)
                            matchedOrderIds.Add(rtnOrder.Id);
                        else
                            awaitingWarehouseOrderNumbers.Add(rtnOrder.OrderNumber);
                        updatedStatusCount++;
                    }
                }
                else
                {
                    if (matchedOrder.IsSettledWithCourier)
                        continue;

                    if (bostaCompany != null)
                    {
                        matchedOrder.ShippingCompanyId = bostaCompany.Id;
                        matchedOrder.ShippingCarrierName = bostaCompany.NameAr;
                    }
                    matchedOrder.ShippingType = "Bosta";
                    
                    if (!string.IsNullOrEmpty(tracking))
                    {
                        matchedOrder.ShippingTrackingNumber = tracking;
                        matchedOrder.BostaTrackingNumber = tracking;
                    }

                    // Update Status from Bosta Delivery State via OrderService (preserves accounting & stock integrity!)
                    if (stateLower.Contains("delivered"))
                    {
                        if (matchedOrder.Status != OrderStatus.Delivered && matchedOrder.Status != OrderStatus.Returned && matchedOrder.Status != OrderStatus.PartiallyReturned && matchedOrder.Status != OrderStatus.ReturnInShipping && matchedOrder.Status != OrderStatus.CourierCompensated)
                        {
                            bostaStatusTransitions.Add((matchedOrder.Id, OrderStatus.Delivered, "تحديث حالة الطلب إلى تم التوصيل من شيت بوسطة"));
                            updatedStatusCount++;
                        }
                        // DO NOT MARK AS SETTLED YET!
                        matchedOrderIds.Add(matchedOrder.Id);
                        // 🛡️ NEVER silently overwrite matchedOrder.TotalAmount = cod (breaks SalesInvoice & partial deposit math!)
                        settledCount++;
                        totalCodSettled += cod > 0 ? cod : Math.Max(0m, matchedOrder.TotalAmount - matchedOrder.PaidAmount);
                    }
                    else if (isReturnOrExchange)
                    {
                        bool isReadyToSettleReturn = matchedOrder.Status == OrderStatus.Returned ||
                                                     matchedOrder.Status == OrderStatus.PartiallyReturned ||
                                                     (int)matchedOrder.Status == 11;
                        if (!isReadyToSettleReturn && matchedOrder.Status != OrderStatus.ReturnInShipping)
                        {
                            bostaStatusTransitions.Add((matchedOrder.Id, OrderStatus.ReturnInShipping, "تحديث حالة الطلب إلى مرتجع لدى الشحن من شيت بوسطة"));
                            updatedStatusCount++;
                        }
                        if (isReadyToSettleReturn)
                            matchedOrderIds.Add(matchedOrder.Id);
                        else
                            awaitingWarehouseOrderNumbers.Add(matchedOrder.OrderNumber);
                    }
                    else if (stateLower.Contains("out for delivery") || stateLower.Contains("pickup"))
                    {
                        if (matchedOrder.Status != OrderStatus.OutForDelivery)
                        {
                            matchedOrder.Status = OrderStatus.OutForDelivery;
                            updatedStatusCount++;
                        }
                    }
                }
            }
            else
            {
                unmatchedList.Add(new { tracking, refNo, deliveryState, cod });
            }
        }

        if (settledCount > 0 || updatedStatusCount > 0 || newRtnOrdersBosta.Count > 0)
        {
            await _db.SaveChangesAsync();
            foreach (var o in newRtnOrdersBosta)
            {
                if (o.Id > 0 && !matchedOrderIds.Contains(o.Id))
                    matchedOrderIds.Add(o.Id);
            }
        }

        foreach (var tr in bostaStatusTransitions)
        {
            try
            {
                await _orderService.UpdateOrderStatusAsync(tr.OrderId, new UpdateOrderStatusDto(tr.TargetStatus, tr.Note), bostaActorUserId);
            }
            catch { }
        }

        return Ok(new {
            success = true,
            totalInExcel = dto.Rows.Count,
            settledCount = matchedOrderIds.Count,
            updatedStatusCount,
            totalCodSettled,
            unmatchedCount = unmatchedList.Count,
            unmatchedList,
            matchedOrderIds,
            awaitingWarehouseCount = awaitingWarehouseOrderNumbers.Count,
            awaitingWarehouseOrderNumbers,
            message = awaitingWarehouseOrderNumbers.Count > 0
                ? $"تمت مطابقة {matchedOrderIds.Count} طلب جاهز للتسوية، وهناك {awaitingWarehouseOrderNumbers.Count} مرتجع معلّق لدى الشحن بانتظار استلام المخزن أو إثبات الفقد قبل التسوية."
                : $"تم بنجاح مطابقة وتحديث حالة {matchedOrderIds.Count} طلب. يمكنك الآن تحديدها وتسويتها لإنشاء القيود."
        });
    }

    [HttpPost("preview-compensation-excel")]
    [Authorize(Roles = "Admin,SuperAdmin")]
    public async Task<IActionResult> PreviewCompensationExcel([FromBody] PreviewCompensationExcelDto dto)
    {
        if (dto.Rows == null || !dto.Rows.Any())
            return BadRequest("شيت التعويضات فارغ.");

        var trackings = dto.Rows
            .Select(r => r.TrackingNumber?.Trim())
            .Where(t => !string.IsNullOrEmpty(t))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var refs = dto.Rows
            .Select(r => r.OrderRef?.Trim().TrimStart('#'))
            .Where(r => !string.IsNullOrEmpty(r))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var candidateOrders = await _db.Orders
            .AsNoTracking()
            .Include(o => o.Items)
            .Where(o => !o.OrderNumber.EndsWith("-RTN") &&
                        ((o.BostaTrackingNumber != null && trackings.Contains(o.BostaTrackingNumber)) ||
                         (o.ShippingTrackingNumber != null && trackings.Contains(o.ShippingTrackingNumber)) ||
                         refs.Contains(o.OrderNumber)))
            .ToListAsync();

        var matched = new List<object>();
        var unmatched = new List<object>();
        var seenOrderIds = new HashSet<int>();

        foreach (var row in dto.Rows)
        {
            var t = row.TrackingNumber?.Trim() ?? "";
            var r = row.OrderRef?.Trim().TrimStart('#') ?? "";
            if (string.IsNullOrEmpty(t) && string.IsNullOrEmpty(r)) continue;

            var order = candidateOrders.FirstOrDefault(o =>
                (!string.IsNullOrEmpty(t) && (string.Equals(o.BostaTrackingNumber, t, StringComparison.OrdinalIgnoreCase) || string.Equals(o.ShippingTrackingNumber, t, StringComparison.OrdinalIgnoreCase))) ||
                (!string.IsNullOrEmpty(r) && string.Equals(o.OrderNumber, r, StringComparison.OrdinalIgnoreCase)));

            if (order == null)
            {
                unmatched.Add(new { trackingNumber = t, orderRef = r, compensationAmount = row.CompensationAmount, reason = row.Reason });
                continue;
            }

            if (!seenOrderIds.Add(order.Id)) continue;

            decimal itemsValue = order.TotalAmount > order.DeliveryFee
                ? order.TotalAmount - order.DeliveryFee
                : order.Items.Sum(i => Math.Max(0, i.Quantity - i.ReturnedQuantity) * i.UnitPrice);
            decimal compAmt = Math.Max(0m, row.CompensationAmount);
            decimal lossAmt = Math.Max(0m, itemsValue - compAmt);

            matched.Add(new
            {
                orderId = order.Id,
                orderNumber = order.OrderNumber,
                trackingNumber = order.BostaTrackingNumber ?? order.ShippingTrackingNumber ?? t,
                currentStatus = order.Status.ToString(),
                itemsValue,
                compensationAmount = compAmt,
                lossAmount = lossAmt,
                reason = string.IsNullOrWhiteSpace(row.Reason) ? "شيت تعويضات بوسطة (بدون إضافة للمخزن)" : row.Reason.Trim(),
                alreadyCompensated = order.Status == OrderStatus.CourierCompensated
            });
        }

        return Ok(new { matched, unmatched });
    }

    [HttpPost("apply-compensation-excel")]
    [Authorize(Roles = "Admin,SuperAdmin")]
    public async Task<IActionResult> ApplyCompensationExcel([FromBody] ApplyCompensationExcelDto dto)
    {
        if (dto.Rows == null || !dto.Rows.Any())
            return BadRequest("لا توجد طلبات محددة للاعتماد.");

        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "System";
        int closedCount = 0;
        decimal totalComp = 0m;

        foreach (var row in dto.Rows)
        {
            var note = string.IsNullOrWhiteSpace(dto.SheetReference)
                ? row.Reason
                : $"{row.Reason} | مرجع الشيت: {dto.SheetReference}";
            await _orderService.CloseCourierCompensationAsync(
                row.OrderId,
                new CloseCourierCompensationDto(Math.Max(0m, row.CompensationAmount), null, false, note),
                userId);
            closedCount++;
            totalComp += Math.Max(0m, row.CompensationAmount);
        }

        if (totalComp > 0 && dto.TargetAccountId.HasValue)
        {
            try
            {
                int? fromAcctId = null;
                if (dto.ShippingCompanyId.HasValue)
                {
                    var comp = await _db.ShippingCompanies.AsNoTracking().FirstOrDefaultAsync(c => c.Id == dto.ShippingCompanyId.Value);
                    fromAcctId = comp?.AccountId;
                }
                if (!fromAcctId.HasValue)
                {
                    var fallbackMap = await _db.AccountSystemMappings.AsNoTracking()
                        .FirstOrDefaultAsync(m => m.Key == "otherIncomeAccountID" || m.Key == "salesReturnAccountID");
                    fromAcctId = fallbackMap?.AccountId;
                }

                if (fromAcctId.HasValue)
                {
                    var now = TimeHelper.GetEgyptTime();
                    var voucher = new ReceiptVoucher
                    {
                        VoucherNumber = $"RV-COMP-SH-{now:yyyyMMddHHmmss}",
                        VoucherDate = now,
                        Amount = totalComp,
                        CashAccountId = dto.TargetAccountId.Value,
                        FromAccountId = fromAcctId.Value,
                        PaymentMethod = VoucherPaymentMethod.BankTransfer,
                        Reference = string.IsNullOrWhiteSpace(dto.SheetReference) ? $"BOSTA-COMP-{now:yyyyMMdd}" : dto.SheetReference.Trim(),
                        Description = $"تحصيل شيت تعويضات بوسطة ({closedCount} طلب) بإجمالي {totalComp:N2} ج.م",
                        CostCenter = OrderSource.Website,
                        CreatedByUserId = userId,
                        CreatedAt = now
                    };
                    _db.ReceiptVouchers.Add(voucher);
                    await _db.SaveChangesAsync();
                    await _accounting.PostReceiptVoucherAsync(voucher);
                }
            }
            catch { }
        }

        return Ok(new { success = true, closedCount, totalComp });
    }
}

public class PreviewCompensationExcelDto
{
    public List<CompensationExcelRowDto> Rows { get; set; } = new();
}

public class CompensationExcelRowDto
{
    public string? TrackingNumber { get; set; }
    public string? OrderRef { get; set; }
    public decimal CompensationAmount { get; set; }
    public string? Reason { get; set; }
}

public class ApplyCompensationExcelDto
{
    public int? ShippingCompanyId { get; set; }
    public int? TargetAccountId { get; set; }
    public string? SheetReference { get; set; }
    public List<ApplyCompensationRowDto> Rows { get; set; } = new();
}

public class ApplyCompensationRowDto
{
    public int OrderId { get; set; }
    public decimal CompensationAmount { get; set; }
    public string? Reason { get; set; }
}

public class ImportAsExcelDto
{
    public List<AsExcelRowDto> Rows { get; set; } = new();
}

public class AsExcelRowDto
{
    public string? WaybillNo { get; set; }
    public string? ReceiverName { get; set; }
    public string? SigningStatus { get; set; }
    public decimal CodAmount { get; set; }
    public decimal TotalFees { get; set; }
}

public class ImportBostaExcelDto
{
    public int? ShippingCompanyId { get; set; }
    public List<BostaExcelRowDto> Rows { get; set; } = new();
}

public class BostaExcelRowDto
{
    public string? TrackingNumber { get; set; }
    public string? BusinessReferenceNumber { get; set; }
    public string? DeliveryState { get; set; }
    public decimal CodAmount { get; set; }
}

public class BulkHistoricalSettlementDto
{
    public DateTime FromDate { get; set; }
    public DateTime ToDate { get; set; }
    public int? ShippingCompanyId { get; set; }
    public string? Reference { get; set; }
}

public class SyncBostaPricesRequest
{
    public List<int> OrderIds { get; set; } = new();
}

public class UnsettleShippingRequest
{
    public List<int> OrderIds { get; set; } = new();
}

public class SettleShippingRequest
{
    public int ShippingCompanyId { get; set; }
    public List<int> OrderIds { get; set; } = new();
    public List<SettleOrderDto> Orders { get; set; } = new();
    public PaymentMethod Method { get; set; } = PaymentMethod.Bank;
    public int? TargetAccountId { get; set; }
    public string? InvoiceNumber { get; set; }
    public DateTime? InvoiceDate { get; set; }
    public DateTime? CollectionDate { get; set; }
    public List<ExtraSettlementAdjustmentDto> ExtraAdjustments { get; set; } = new();
}

public class ExtraSettlementAdjustmentDto
{
    public string? OrderRef { get; set; }
    public string? TrackingNumber { get; set; }
    public decimal ShippingCost { get; set; }
}

public class SettleOrderDto
{
    public int OrderId { get; set; }
    public decimal ActualDeliveryCost { get; set; }
    public decimal? CollectedAmount { get; set; }
}

public class PrepareExcelReconciliationDto
{
    public int ShippingCompanyId { get; set; }
    public List<ExcelRowReconcileDto> Rows { get; set; } = new();
}

public class ExcelRowReconcileDto
{
    public string? OrderRef { get; set; }
    public string? TrackingNumber { get; set; }
    public string? SheetStatus { get; set; }
    public decimal? CodAmount { get; set; }
    public decimal? ShippingCost { get; set; }
}

public class CustomerOffsetRequest
{
    public int ShippingCompanyId { get; set; }
    public List<int> OrderIds { get; set; } = new();
    public List<CustomerOffsetOrderOverrideDto> Orders { get; set; } = new();
    public DateTime? SettlementDate { get; set; }
    public string? Note { get; set; }
}

public class CustomerOffsetOrderOverrideDto
{
    public int OrderId { get; set; }
    public decimal? OffsetAmount { get; set; }
}
