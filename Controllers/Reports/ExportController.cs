using Sportive.API.Attributes;
using Sportive.API.Utils;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using ClosedXML.Excel;
using Sportive.API.Data;
using Sportive.API.Interfaces;
using Sportive.API.Models;

namespace Sportive.API.Controllers;

[ApiController]
[Route("api/[controller]")]
[RequirePermission(ModuleKeys.ReportsMain)]
public class ExportController : ControllerBase
{
    private readonly AppDbContext _db;
    private readonly ICustomerService _customerService;

    public ExportController(AppDbContext db, ICustomerService customerService)
    {
        _db = db;
        _customerService = customerService;
    }

    // ORDERS
    // GET /api/export/orders?source=0&fromDate=2025-01-01&toDate=2025-12-31&mode=invoice
    [HttpGet("orders")]
    public async Task<IActionResult> ExportOrders(
        [FromQuery] string? search     = null,
        [FromQuery] string? ids        = null,
        [FromQuery] OrderSource? source    = null,
        [FromQuery] DateTime?   fromDate   = null,
        [FromQuery] DateTime?   toDate     = null,
        [FromQuery] OrderStatus? status    = null,
        [FromQuery] string?     mode       = "product")
    {
        var query = _db.Orders
            .Include(o => o.Customer)
            .Include(o => o.Items)
                .ThenInclude(i => i.Product)
            .Include(o => o.DeliveryAddress)
            .Include(o => o.ShippingCompany)
            .AsQueryable();

        if (source.HasValue)   query = query.Where(o => o.Source   == source.Value);
        if (status.HasValue)   query = query.Where(o => o.Status   == status.Value);
        if (fromDate.HasValue) query = query.Where(o => o.CreatedAt >= fromDate.Value.Date);
        if (toDate.HasValue)   query = query.Where(o => o.CreatedAt <= toDate.Value.Date.AddDays(1).AddTicks(-1));

        if (!string.IsNullOrEmpty(ids))
        {
            var idList = ids.Split(',', StringSplitOptions.RemoveEmptyEntries)
                            .Select(i => int.TryParse(i, out var v) ? v : 0)
                            .Where(v => v > 0)
                            .ToList();
            if (idList.Any())
                query = query.Where(o => idList.Contains(o.Id));
        }

        if (!string.IsNullOrEmpty(search))
        {
            var s = search.ToLower();
            query = query.Where(o => o.OrderNumber.ToLower().Contains(s) || 
                                    (o.Customer != null && o.Customer.FullName.ToLower().Contains(s)) || 
                                    (o.Customer != null && o.Customer.Phone != null && o.Customer.Phone.Contains(s)));
        }

        var orders = await query.OrderByDescending(o => o.CreatedAt).ToListAsync();

        using var wb = new XLWorkbook();

        string GetStatusArabic(OrderStatus s) => s switch
        {
            OrderStatus.Pending => "في الانتظار",
            OrderStatus.Confirmed => "مؤكد",
            OrderStatus.Processing => "قيد التحضير",
            OrderStatus.ReadyForPickup => "جاهز للاستلام",
            OrderStatus.OutForDelivery => "خرج للتوصيل",
            OrderStatus.Delivered => "تم التوصيل",
            OrderStatus.Cancelled => "ملغي",
            OrderStatus.Returned => "مرتجع كامل",
            OrderStatus.PartiallyReturned => "مرتجع جزئي",
            OrderStatus.ReturnInShipping => "مرتجع لدى الشحن",
            OrderStatus.CourierCompensated => "تعويض / مشكلة شحن",
            _ => s.ToString()
        };

        string GetPaymentMethodArabic(PaymentMethod m) => m switch
        {
            PaymentMethod.Cash => "عند الاستلام (كاش)",
            PaymentMethod.CreditCard => "بطاقة ائتمان",
            PaymentMethod.Vodafone => "فودافون كاش",
            PaymentMethod.InstaPay => "انستاباي",
            PaymentMethod.Credit => "آجل / مديونية",
            PaymentMethod.Bank => "تحويل بنكي / فيزا",
            PaymentMethod.Mixed => "دفع متعدد",
            PaymentMethod.CostPrice => "سعر التكلفة",
            PaymentMethod.CustomerBalance => "رصيد عميل",
            _ => m.ToString()
        };

        string GetPaymentStatusArabic(PaymentStatus s) => s switch
        {
            PaymentStatus.Pending => "معلق",
            PaymentStatus.Paid => "مدفوع",
            PaymentStatus.Failed => "فشل الدفع",
            PaymentStatus.Refunded => "مسترد",
            PaymentStatus.PartiallyPaid => "مدفوع جزئياً",
            _ => s.ToString()
        };

        string GetCustomerPhone(Customer? c)
        {
            if (c == null) return "";
            if (!string.IsNullOrEmpty(c.Phone)) return c.Phone;
            if (!string.IsNullOrEmpty(c.PhoneEncrypted) && Customer.EncryptionHelper != null)
                return Customer.EncryptionHelper.Decrypt(c.PhoneEncrypted);
            return "";
        }

        if (string.Equals(mode, "invoice", StringComparison.OrdinalIgnoreCase))
        {
            var ws = wb.Worksheets.Add("الطلبات بالفاتورة");

            var headers = new[] {
                "رقم الطلب", "رقم التتبع / البوليصة", "التاريخ", "العميل", "رقم الهاتف",
                "المحافظة", "المدينة/المنطقة", "العنوان بالكامل", "المصدر", "حالة الطلب",
                "شركة الشحن", "طريقة الدفع", "حالة الدفع", "عدد الأصناف", "إجمالي القطع",
                "المنتجات المطلوبة", "المجموع", "الخصم", "مصاريف الشحن", "إجمالي الفاتورة", "ملاحظات العميل"
            };

            for (int c = 0; c < headers.Length; c++)
            {
                var cell = ws.Cell(1, c + 1);
                cell.Value = headers[c];
                cell.Style.Font.Bold = true;
                cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#1a1a2e");
                cell.Style.Font.FontColor       = XLColor.White;
                cell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
            }

            int row = 2;
            foreach (var o in orders)
            {
                ws.Cell(row, 1).Value  = o.OrderNumber;
                ws.Cell(row, 2).Value  = o.ShippingTrackingNumber ?? o.BostaTrackingNumber ?? "";
                ws.Cell(row, 3).Value  = o.CreatedAt.ToString("yyyy-MM-dd HH:mm");
                ws.Cell(row, 4).Value  = o.Customer?.FullName ?? "";
                ws.Cell(row, 5).Value  = GetCustomerPhone(o.Customer);

                ws.Cell(row, 6).Value  = o.DeliveryAddress?.City ?? "";
                ws.Cell(row, 7).Value  = o.DeliveryAddress?.District ?? "";
                ws.Cell(row, 8).Value  = $"{o.DeliveryAddress?.Street} {o.DeliveryAddress?.BuildingNo} {o.DeliveryAddress?.Floor} {o.DeliveryAddress?.ApartmentNo}".Trim();
                ws.Cell(row, 9).Value  = o.Source == OrderSource.POS ? "كاشير" : "موقع";
                ws.Cell(row, 10).Value = GetStatusArabic(o.Status);
                ws.Cell(row, 11).Value = o.ShippingCarrierName ?? o.ShippingCompany?.NameAr ?? "";
                ws.Cell(row, 12).Value = GetPaymentMethodArabic(o.PaymentMethod);
                ws.Cell(row, 13).Value = GetPaymentStatusArabic(o.PaymentStatus);

                var itemsCount = o.Items?.Count ?? 0;
                var totalUnits = o.Items?.Sum(i => i.Quantity) ?? 0;
                ws.Cell(row, 14).Value = itemsCount;
                ws.Cell(row, 15).Value = totalUnits;

                var itemsSummary = o.Items != null && o.Items.Any()
                    ? string.Join(" | ", o.Items.Select(it => {
                        var pName = it.Product?.NameAr ?? it.ProductNameAr ?? "";
                        var details = new List<string>();
                        if (!string.IsNullOrEmpty(it.Size)) details.Add(it.Size);
                        if (!string.IsNullOrEmpty(it.Color)) details.Add(it.Color);
                        var spec = details.Any() ? $" [{string.Join(" - ", details)}]" : "";
                        return $"{pName}{spec} × {it.Quantity}";
                    }))
                    : "";
                ws.Cell(row, 16).Value = itemsSummary;

                ws.Cell(row, 17).Value = o.SubTotal;
                ws.Cell(row, 18).Value = o.DiscountAmount + o.TemporalDiscount;
                ws.Cell(row, 19).Value = o.DeliveryFee;
                ws.Cell(row, 20).Value = o.TotalAmount;
                ws.Cell(row, 21).Value = o.CustomerNotes ?? "";

                for (int c = 17; c <= 20; c++) ws.Cell(row, c).Style.NumberFormat.Format = "#,##0.00";

                if (o.Source == OrderSource.POS)
                    ws.Row(row).Style.Fill.BackgroundColor = XLColor.FromHtml("#fff8e1");

                row++;
            }

            if (row > 2)
            {
                ws.Cell(row, 14).Value = "الإجمالي:";
                ws.Cell(row, 14).Style.Font.Bold = true;
                ws.Cell(row, 15).FormulaA1 = $"=SUM(O2:O{row - 1})";
                ws.Cell(row, 15).Style.Font.Bold = true;

                ws.Cell(row, 17).FormulaA1 = $"=SUM(Q2:Q{row - 1})";
                ws.Cell(row, 17).Style.Font.Bold = true;
                ws.Cell(row, 17).Style.NumberFormat.Format = "#,##0.00";

                ws.Cell(row, 18).FormulaA1 = $"=SUM(R2:R{row - 1})";
                ws.Cell(row, 18).Style.Font.Bold = true;
                ws.Cell(row, 18).Style.NumberFormat.Format = "#,##0.00";

                ws.Cell(row, 19).FormulaA1 = $"=SUM(S2:S{row - 1})";
                ws.Cell(row, 19).Style.Font.Bold = true;
                ws.Cell(row, 19).Style.NumberFormat.Format = "#,##0.00";

                ws.Cell(row, 20).FormulaA1 = $"=SUM(T2:T{row - 1})";
                ws.Cell(row, 20).Style.Font.Bold = true;
                ws.Cell(row, 20).Style.NumberFormat.Format = "#,##0.00";
            }

            ws.Columns().AdjustToContents();
            ws.RightToLeft = true;

            var stream = new MemoryStream();
            Sportive.API.Utils.ExcelThemeHelper.ApplyElegantTheme(wb);
            wb.SaveAs(stream);
            stream.Position = 0;

            return File(stream, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
                $"orders_invoices_{TimeHelper.GetEgyptTime():yyyyMMdd_HHmm}.xlsx");
        }
        else
        {
            var ws = wb.Worksheets.Add("الطلبات بالمنتجات");

            // Header
            var headers = new[] {
                "رقم الفاتورة","رقم المرجع","العميل","التليفون","المحافظة","المدينة/المنطقة","العنوان بالكامل","ملاحظات","المصدر",
                "الحالة","طريقة الدفع","حالة الدفع","كود الصنف","الاسم","المقاس","اللون","الكمية", 
                "المجموع","الخصم","التوصيل","الإجمالي","التاريخ"
            };
            for (int c = 0; c < headers.Length; c++)
            {
                var cell = ws.Cell(1, c + 1);
                cell.Value = headers[c];
                cell.Style.Font.Bold = true;
                cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#1a1a2e");
                cell.Style.Font.FontColor       = XLColor.White;
                cell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
            }

            // Data
            int row = 2;
            foreach (var o in orders)
            {
                var phone = GetCustomerPhone(o.Customer);
                var fullAddr = $"{o.DeliveryAddress?.Street} {o.DeliveryAddress?.BuildingNo} {o.DeliveryAddress?.Floor} {o.DeliveryAddress?.ApartmentNo}".Trim();

                if (o.Items == null || !o.Items.Any())
                {
                    ws.Cell(row, 1).Value  = o.OrderNumber;
                    ws.Cell(row, 2).Value  = o.ShippingTrackingNumber ?? o.BostaTrackingNumber ?? ""; 
                    ws.Cell(row, 3).Value  = o.Customer?.FullName ?? "";
                    ws.Cell(row, 4).Value  = phone;
                    
                    ws.Cell(row, 5).Value  = o.DeliveryAddress?.City ?? "";
                    ws.Cell(row, 6).Value  = o.DeliveryAddress?.District ?? "";
                    ws.Cell(row, 7).Value  = fullAddr;
                    ws.Cell(row, 8).Value  = o.CustomerNotes ?? "";

                    ws.Cell(row, 9).Value  = o.Source == OrderSource.POS ? "كاشير" : "موقع";
                    ws.Cell(row, 10).Value = GetStatusArabic(o.Status);
                    ws.Cell(row, 11).Value = GetPaymentMethodArabic(o.PaymentMethod);
                    ws.Cell(row, 12).Value = GetPaymentStatusArabic(o.PaymentStatus);
                    ws.Cell(row, 18).Value = o.SubTotal;
                    ws.Cell(row, 19).Value = o.DiscountAmount + o.TemporalDiscount;
                    ws.Cell(row, 20).Value = o.DeliveryFee;
                    ws.Cell(row, 21).Value = o.TotalAmount;
                    ws.Cell(row, 22).Value = o.CreatedAt.ToString("yyyy-MM-dd HH:mm");
                    row++;
                    continue;
                }

                foreach (var it in o.Items)
                {
                    ws.Cell(row, 1).Value  = o.OrderNumber;
                    ws.Cell(row, 2).Value  = o.ShippingTrackingNumber ?? o.BostaTrackingNumber ?? "";
                    ws.Cell(row, 3).Value  = o.Customer?.FullName ?? "";
                    ws.Cell(row, 4).Value  = phone;

                    ws.Cell(row, 5).Value  = o.DeliveryAddress?.City ?? "";
                    ws.Cell(row, 6).Value  = o.DeliveryAddress?.District ?? "";
                    ws.Cell(row, 7).Value  = fullAddr;
                    ws.Cell(row, 8).Value  = o.CustomerNotes ?? "";

                    ws.Cell(row, 9).Value  = o.Source == OrderSource.POS ? "كاشير" : "موقع";
                    ws.Cell(row, 10).Value = GetStatusArabic(o.Status);
                    ws.Cell(row, 11).Value = GetPaymentMethodArabic(o.PaymentMethod);
                    ws.Cell(row, 12).Value = GetPaymentStatusArabic(o.PaymentStatus);
                    
                    ws.Cell(row, 13).Value = it.Product?.SKU ?? it.SKU ?? "";
                    ws.Cell(row, 14).Value = it.Product?.NameAr ?? it.ProductNameAr;
                    ws.Cell(row, 15).Value = it.Size ?? "";
                    ws.Cell(row, 16).Value = it.Color ?? "";
                    ws.Cell(row, 17).Value = it.Quantity;

                    ws.Cell(row, 18).Value = o.SubTotal;
                    ws.Cell(row, 19).Value = o.DiscountAmount + o.TemporalDiscount;
                    ws.Cell(row, 20).Value = o.DeliveryFee;
                    ws.Cell(row, 21).Value = o.TotalAmount;
                    ws.Cell(row, 22).Value = o.CreatedAt.ToString("yyyy-MM-dd HH:mm");

                    for (int c = 18; c <= 21; c++) ws.Cell(row, c).Style.NumberFormat.Format = "#,##0.00";
                    row++;
                }

                if (o.Source == OrderSource.POS)
                    ws.Rows(row - o.Items.Count, row - 1).Style.Fill.BackgroundColor = XLColor.FromHtml("#fff8e1");
            }

            // Summary row
            if (row > 2)
            {
                ws.Cell(row, 16).Value = "الإجمالي:";
                ws.Cell(row, 16).Style.Font.Bold = true;
                ws.Cell(row, 17).FormulaA1 = $"=SUM(Q2:Q{row - 1})";
                ws.Cell(row, 17).Style.Font.Bold = true;
                ws.Cell(row, 17).Style.NumberFormat.Format = "#,##0";
            }

            ws.Columns().AdjustToContents();
            ws.RightToLeft = true;

            var stream = new MemoryStream();
            Sportive.API.Utils.ExcelThemeHelper.ApplyElegantTheme(wb);
            wb.SaveAs(stream);
            stream.Position = 0;

            return File(stream, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
                $"orders_products_{TimeHelper.GetEgyptTime():yyyyMMdd_HHmm}.xlsx");
        }
    }

    [HttpGet("orders/shipping")]
    public async Task<IActionResult> ExportShippingOrders(
        [FromQuery] string? search     = null,
        [FromQuery] string? ids        = null,
        [FromQuery] OrderSource? source    = null,
        [FromQuery] DateTime?   fromDate   = null,
        [FromQuery] DateTime?   toDate     = null,
        [FromQuery] OrderStatus? status    = null)
    {
        var query = _db.Orders
            .Include(o => o.Customer)
                .ThenInclude(c => c.AppUser)
            .Include(o => o.DeliveryAddress)
            .AsQueryable();

        // Default to Processing (جاري التجهيز) if status is not explicitly passed
        var exportStatus = status ?? OrderStatus.Processing;
        query = query.Where(o => o.Status == exportStatus);

        if (source.HasValue)   query = query.Where(o => o.Source   == source.Value);
        if (fromDate.HasValue) query = query.Where(o => o.CreatedAt >= fromDate.Value.Date);
        if (toDate.HasValue)   query = query.Where(o => o.CreatedAt <= toDate.Value.Date.AddDays(1).AddTicks(-1));

        if (!string.IsNullOrEmpty(ids))
        {
            var idList = ids.Split(',', StringSplitOptions.RemoveEmptyEntries)
                            .Select(i => int.TryParse(i, out var v) ? v : 0)
                            .Where(v => v > 0)
                            .ToList();
            if (idList.Any())
                query = query.Where(o => idList.Contains(o.Id));
        }

        if (!string.IsNullOrEmpty(search))
        {
            var s = search.ToLower();
            query = query.Where(o => o.OrderNumber.ToLower().Contains(s) || 
                                    (o.Customer != null && o.Customer.FullName.ToLower().Contains(s)) || 
                                    (o.Customer != null && o.Customer.Phone != null && o.Customer.Phone.Contains(s)));
        }

        var orders = await query.OrderByDescending(o => o.CreatedAt).ToListAsync();

        using var wb = new XLWorkbook();
        var ws = wb.Worksheets.Add("بوليصة الشحن");

        var headers = new[] {
            "رقم الطلب", "اسم العميل", "رقم التليفون", "العنوان بالكامل", "الملاحظات", "مبلغ الفاتورة", "طريقة الدفع", "حالة الطلب"
        };
        for (int c = 0; c < headers.Length; c++)
        {
            var cell = ws.Cell(1, c + 1);
            cell.Value = headers[c];
            cell.Style.Font.Bold = true;
            cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#1a1a2e");
            cell.Style.Font.FontColor       = XLColor.White;
            cell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
        }

        int row = 2;
        foreach (var o in orders)
        {
            var addressText = "";
            if (o.DeliveryAddress != null)
            {
                var parts = new List<string>();
                if (!string.IsNullOrWhiteSpace(o.DeliveryAddress.City)) parts.Add(o.DeliveryAddress.City);
                if (!string.IsNullOrWhiteSpace(o.DeliveryAddress.District)) parts.Add(o.DeliveryAddress.District);
                if (!string.IsNullOrWhiteSpace(o.DeliveryAddress.Street)) parts.Add(o.DeliveryAddress.Street);
                if (!string.IsNullOrWhiteSpace(o.DeliveryAddress.BuildingNo)) parts.Add($"عمارة {o.DeliveryAddress.BuildingNo}");
                if (!string.IsNullOrWhiteSpace(o.DeliveryAddress.Floor)) parts.Add($"دور {o.DeliveryAddress.Floor}");
                if (!string.IsNullOrWhiteSpace(o.DeliveryAddress.ApartmentNo)) parts.Add($"شقة {o.DeliveryAddress.ApartmentNo}");
                if (!string.IsNullOrWhiteSpace(o.DeliveryAddress.AdditionalInfo)) parts.Add(o.DeliveryAddress.AdditionalInfo);
                addressText = string.Join(" - ", parts);
            }

            var custName = o.Customer?.FullName;
            if (string.IsNullOrWhiteSpace(custName) && o.Customer?.AppUser != null)
            {
                custName = o.Customer.AppUser.FullName;
            }
            if (string.IsNullOrWhiteSpace(custName) && !string.IsNullOrWhiteSpace(o.DeliveryAddress?.TitleAr))
            {
                custName = o.DeliveryAddress.TitleAr;
            }
            if (string.IsNullOrWhiteSpace(custName))
            {
                custName = o.Source == OrderSource.Website ? "عميل متجر أونلاين" : "عميل متجر";
            }

            var phone = o.Customer?.Phone;
            if (string.IsNullOrWhiteSpace(phone))
            {
                phone = o.Customer?.PhoneEncrypted ?? "";
            }

            ws.Cell(row, 1).Value  = o.OrderNumber;
            ws.Cell(row, 2).Value  = custName;
            ws.Cell(row, 3).Value  = phone;
            ws.Cell(row, 4).Value  = addressText;
            ws.Cell(row, 5).Value  = o.CustomerNotes ?? "";
            ws.Cell(row, 6).Value  = o.TotalAmount;
            
            var paymentStr = o.PaymentMethod == PaymentMethod.Cash ? "الدفع عند الاستلام" :
                             o.PaymentMethod == PaymentMethod.CreditCard ? "بطاقة ائتمان" :
                             o.PaymentMethod == PaymentMethod.Bank ? "تحويل بنكي / فيزا" :
                             o.PaymentMethod == PaymentMethod.InstaPay ? "انستا باي" :
                             o.PaymentMethod == PaymentMethod.Vodafone ? "فودافون كاش" :
                             o.PaymentMethod.ToString();
            ws.Cell(row, 7).Value  = paymentStr;
            ws.Cell(row, 8).Value  = "جاري التجهيز (قيد التحضير)";
            
            ws.Cell(row, 6).Style.NumberFormat.Format = "#,##0.00";
            row++;
        }

        ws.Columns().AdjustToContents();
        ws.RightToLeft = true;

        var stream = new MemoryStream();
        Sportive.API.Utils.ExcelThemeHelper.ApplyElegantTheme(wb);
        wb.SaveAs(stream);
        stream.Position = 0;

        return File(stream, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            $"shipping_{TimeHelper.GetEgyptTime():yyyyMMdd}.xlsx");
    }

    // PRODUCTS
    // GET /api/export/products
    [HttpGet("products")]
    public async Task<IActionResult> ExportProducts()
    {
        var products = await _db.Products
            .Include(p => p.Category)
            .Include(p => p.Brand)
            .Include(p => p.Variants)
            .OrderBy(p => p.NameAr)
            .ToListAsync();

        using var wb = new XLWorkbook();

        // Sheet 1: Products
        var ws1 = wb.Worksheets.Add("المنتجات");
        var h1 = new[] { "الاسم عربي","الاسم انجليزي","الفئة","الكود (SKU)",
            "السعر","سعر الخصم","العلامة التجارية","الحالة","مميز","الوصف عربي" };
        StyleHeader(ws1, h1);

        int r = 2;
        foreach (var p in products)
        {
            ws1.Cell(r,1).Value  = p.NameAr;
            ws1.Cell(r,2).Value  = p.NameEn;
            ws1.Cell(r,3).Value  = p.Category != null ? p.Category.NameAr : "Category Missing";
            ws1.Cell(r,4).Value  = p.SKU;
            ws1.Cell(r,5).Value  = p.Price;
            ws1.Cell(r,6).Value  = p.DiscountPrice ?? p.Price;
            ws1.Cell(r,7).Value  = p.Brand?.NameAr ?? "";
            ws1.Cell(r,8).Value  = p.Status.ToString();
            ws1.Cell(r,9).Value  = p.IsFeatured ? "نعم" : "لا";
            ws1.Cell(r,10).Value = p.DescriptionAr ?? "";
            ws1.Cell(r,5).Style.NumberFormat.Format = "#,##0.00";
            ws1.Cell(r,6).Style.NumberFormat.Format = "#,##0.00";
            r++;
        }
        ws1.Columns().AdjustToContents();
        ws1.RightToLeft = true;

        // Sheet 2: Variants
        var ws2 = wb.Worksheets.Add("المقاسات والألوان");
        var h2 = new[] { "الكود (SKU)","الاسم عربي","المقاس","اللون","اللون عربي","المخزون","فارق السعر" };
        StyleHeader(ws2, h2);

        int r2 = 2;
        foreach (var p in products)
        foreach (var v in p.Variants)
        {
            ws2.Cell(r2,1).Value = p.SKU;
            ws2.Cell(r2,2).Value = p.NameAr;
            ws2.Cell(r2,3).Value = v.Size  ?? "";
            ws2.Cell(r2,4).Value = v.Color ?? "";
            ws2.Cell(r2,5).Value = v.ColorAr ?? "";
            ws2.Cell(r2,6).Value = v.StockQuantity;
            ws2.Cell(r2,7).Value = v.PriceAdjustment ?? 0;
            r2++;
        }
        ws2.Columns().AdjustToContents();
        ws2.RightToLeft = true;

        var stream = new MemoryStream();
        Sportive.API.Utils.ExcelThemeHelper.ApplyElegantTheme(wb);
        wb.SaveAs(stream);
        stream.Position = 0;

        return File(stream, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            $"products_{TimeHelper.GetEgyptTime():yyyyMMdd}.xlsx");
    }

    // CUSTOMERS 
    [HttpGet("customers")]
    public async Task<IActionResult> ExportCustomers(
        [FromQuery] string? search = null,
        [FromQuery] decimal? minSpent = null,
        [FromQuery] int? minOrders = null,
        [FromQuery] bool? hasDebt = null,
        [FromQuery] DateTime? joinStartDate = null,
        [FromQuery] DateTime? joinEndDate = null,
        [FromQuery] int? categoryId = null,
        [FromQuery] string? source = null,
        [FromQuery] string? orderBy = null,
        [FromQuery] bool isDescending = true)
    {
        var staffRoleIds = await _db.Roles
            .Where(r => r.Name != null && AppRoles.StaffRoles.Contains(r.Name))
            .Select(r => r.Id)
            .ToListAsync();

        var staffUserIds = await _db.UserRoles
            .Where(ur => staffRoleIds.Contains(ur.RoleId))
            .Select(ur => ur.UserId)
            .ToListAsync();

        var query = _db.Customers
            .AsNoTracking()
            .Where(c => c.AppUserId == null || !staffUserIds.Contains(c.AppUserId))
            .AsQueryable();

        // 1. Source Filter (Exactly aligned with CustomerService)
        if (!string.IsNullOrEmpty(source))
        {
            if (source.Equals("Website", StringComparison.OrdinalIgnoreCase) || source.Equals("Store", StringComparison.OrdinalIgnoreCase))
            {
                query = query.Where(c => c.AppUserId != null || c.Orders.Any(o => o.Source == OrderSource.Website));
            }
            else if (source.Equals("POS", StringComparison.OrdinalIgnoreCase) || source.Equals("Shop", StringComparison.OrdinalIgnoreCase))
            {
                query = query.Where(c => c.AppUserId == null && !c.Orders.Any(o => o.Source == OrderSource.Website));
            }
        }

        // 2. Category Filter
        if (categoryId.HasValue && categoryId.Value > 0)
        {
            query = query.Where(c => c.CategoryId == categoryId.Value);
        }

        // 3. Date Filters
        if (joinStartDate.HasValue)
        {
            query = query.Where(c => c.CreatedAt >= joinStartDate.Value.Date);
        }

        if (joinEndDate.HasValue)
        {
            query = query.Where(c => c.CreatedAt <= joinEndDate.Value.Date.AddDays(1).AddTicks(-1));
        }

        // 4. Search Filter
        if (!string.IsNullOrWhiteSpace(search))
        {
            var s = search.Trim().ToLower();
            var searchHash = Customer.EncryptionHelper?.ComputeSearchHash(search.Trim());
            var matchingCustomerIds = await _customerService.SearchCustomerIdsAsync(search.Trim());
            query = query.Where(c =>
                c.FullName.ToLower().Contains(s) ||
                (searchHash != null && (c.EmailHash == searchHash || c.PhoneHash == searchHash)) ||
                (matchingCustomerIds.Count > 0 && matchingCustomerIds.Contains(c.Id)));
        }

        // 5. Min Orders Filter
        if (minOrders.HasValue && minOrders.Value > 0)
        {
            query = query.Where(c => c.Orders.Count >= minOrders.Value);
        }

        // 6. Min Spent Filter
        if (minSpent.HasValue && minSpent.Value > 0)
        {
            query = query.Where(c => c.Orders.Where(o => o.Status != OrderStatus.Cancelled).Sum(o => (decimal?)o.TotalAmount) >= minSpent.Value);
        }

        var accountSets = await PartnerLedgerHelper.ResolvePartnerAccountSetsAsync(_db);
        var custAccIds = accountSets.CustomerAccountIds.ToList();
        var cashAccIds = accountSets.CashAndWalletAccountIds.ToList();

        // 7. Lean SQL Projection
        var projected = query.Select(c => new
        {
            c.Id,
            c.FullName,
            c.EmailEncrypted,
            c.PhoneEncrypted,
            c.AppUserId,
            c.CreatedAt,
            CategoryName = c.Category != null ? c.Category.NameAr : null,
            HasWebsiteOrders = c.Orders.Any(o => o.Source == OrderSource.Website),
            TotalOrders = c.Orders.Count,
            TotalSpent = c.Orders.Where(o => o.Status != OrderStatus.Cancelled).Sum(o => (decimal?)o.TotalAmount) ?? 0,
            Balance = ((c.MainAccount != null && c.MainAccount.Code != "1107" && c.MainAccountId != accountSets.CustomerControlAccountId && (c.MainAccount.Code != null && c.MainAccount.Code.Length > 4)) ? c.MainAccount.OpeningBalance : 0) +
                      (_db.JournalLines
                          .Where(l => l.CustomerId == c.Id
                                   && l.JournalEntry.Status != JournalEntryStatus.Draft
                                   && (custAccIds.Contains(l.AccountId) || (c.MainAccountId.HasValue && !cashAccIds.Contains(c.MainAccountId.Value) && l.AccountId == c.MainAccountId.Value)))
                          .Sum(l => (decimal?)l.Debit - (decimal?)l.Credit) ?? 0)
        });

        // 8. Conditional Debt Filter
        if (hasDebt == true)
        {
            projected = projected.Where(x => x.Balance > 0);
        }

        // 9. Dynamic Sorting
        projected = orderBy?.ToLower() switch
        {
            "balance" => isDescending ? projected.OrderByDescending(x => x.Balance) : projected.OrderBy(x => x.Balance),
            "spent"   => isDescending ? projected.OrderByDescending(x => x.TotalSpent) : projected.OrderBy(x => x.TotalSpent),
            "orders"  => isDescending ? projected.OrderByDescending(x => x.TotalOrders) : projected.OrderBy(x => x.TotalOrders),
            "name"    => isDescending ? projected.OrderByDescending(x => x.FullName) : projected.OrderBy(x => x.FullName),
            _         => isDescending ? projected.OrderByDescending(x => x.CreatedAt) : projected.OrderBy(x => x.CreatedAt)
        };

        var customers = await projected.ToListAsync();

        using var wb = new XLWorkbook();
        string sheetTitle = string.Equals(source, "Website", StringComparison.OrdinalIgnoreCase)
            ? "عملاء المتجر الإلكتروني"
            : string.Equals(source, "POS", StringComparison.OrdinalIgnoreCase)
                ? "عملاء المحل (POS)"
                : "سجل العملاء الكامل";

        var ws = wb.Worksheets.Add(sheetTitle);
        var headers = new[] { 
            "كود العميل", 
            "اسم العميل", 
            "المصدر", 
            "رقم الهاتف", 
            "البريد الإلكتروني", 
            "الفئة", 
            "عدد الطلبات", 
            "إجمالي المشتريات", 
            "الرصيد / المديونية", 
            "تاريخ التسجيل" 
        };
        StyleHeader(ws, headers);

        int row = 2;
        foreach (var c in customers)
        {
            string phone = "";
            if (!string.IsNullOrEmpty(c.PhoneEncrypted) && Customer.EncryptionHelper != null)
            {
                try { phone = Customer.EncryptionHelper.Decrypt(c.PhoneEncrypted); } catch { phone = c.PhoneEncrypted; }
            }

            string email = "";
            if (!string.IsNullOrEmpty(c.EmailEncrypted) && Customer.EncryptionHelper != null)
            {
                try { email = Customer.EncryptionHelper.Decrypt(c.EmailEncrypted); } catch { email = c.EmailEncrypted; }
            }

            string customerSource = (c.AppUserId != null || c.HasWebsiteOrders) ? "متجر إلكتروني" : "محل (POS)";

            ws.Cell(row, 1).Value = c.Id;
            ws.Cell(row, 2).Value = c.FullName;
            ws.Cell(row, 3).Value = customerSource;
            ws.Cell(row, 4).Value = phone;
            ws.Cell(row, 5).Value = email;
            ws.Cell(row, 6).Value = c.CategoryName ?? "-";
            ws.Cell(row, 7).Value = c.TotalOrders;
            ws.Cell(row, 8).Value = c.TotalSpent;
            ws.Cell(row, 9).Value = c.Balance;
            ws.Cell(row, 10).Value = c.CreatedAt.ToString("yyyy-MM-dd");

            ws.Cell(row, 1).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
            ws.Cell(row, 3).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
            ws.Cell(row, 4).Style.NumberFormat.Format = "@";
            ws.Cell(row, 7).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
            ws.Cell(row, 8).Style.NumberFormat.Format = "#,##0.00";
            ws.Cell(row, 9).Style.NumberFormat.Format = "#,##0.00";
            ws.Cell(row, 10).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
            row++;
        }
        ws.Columns().AdjustToContents();
        ws.RightToLeft = true;

        var stream = new MemoryStream();
        Sportive.API.Utils.ExcelThemeHelper.ApplyElegantTheme(wb);
        wb.SaveAs(stream); stream.Position = 0;

        string fileSuffix = string.Equals(source, "Website", StringComparison.OrdinalIgnoreCase)
            ? "online_store"
            : string.Equals(source, "POS", StringComparison.OrdinalIgnoreCase)
                ? "pos"
                : "all";

        return File(stream, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            $"customers_{fileSuffix}_{TimeHelper.GetEgyptTime():yyyyMMdd}.xlsx");
    }

    // POS DAY REPORT
    [HttpGet("pos-report")]
    public async Task<IActionResult> ExportPosReport(
        [FromQuery] DateTime? fromDate = null,
        [FromQuery] DateTime? toDate   = null)
    {
        var from  = fromDate?.Date ?? TimeHelper.GetEgyptTime().Date;
        var to    = toDate?.Date.AddDays(1).AddTicks(-1) ?? TimeHelper.GetEgyptTime();

        var orders = await _db.Orders
            .Include(o => o.Customer)
            .Include(o => o.Items)
            .Where(o => o.Source == OrderSource.POS && o.CreatedAt >= from && o.CreatedAt < to)
            .OrderByDescending(o => o.CreatedAt)
            .ToListAsync();

        using var wb = new XLWorkbook();
        var ws = wb.Worksheets.Add("تقرير الكاشير");

        // Title
        ws.Cell(1,1).Value = $"تقرير الكاشير — {from:yyyy-MM-dd}";
        ws.Cell(1,1).Style.Font.Bold = true;
        ws.Cell(1,1).Style.Font.FontSize = 14;
        ws.Range(1,1,1,8).Merge();

        var headers = new[] { "رقم الفاتورة","العميل","التليفون","البائع","المبلغ","الخصم","الإجمالي","الحالة" };
        for (int c = 0; c < headers.Length; c++)
        {
            var cell = ws.Cell(2, c+1);
            cell.Value = headers[c];
            cell.Style.Font.Bold = true;
            cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#0f3460");
            cell.Style.Font.FontColor = XLColor.White;
        }

        int row = 3;
        foreach (var o in orders)
        {
            ws.Cell(row,1).Value = o.OrderNumber;
            ws.Cell(row,2).Value = o.Customer?.FullName ?? "";
            ws.Cell(row,3).Value = o.Customer?.Phone ?? "";
            ws.Cell(row,4).Value = o.SalesPersonId ?? "";
            ws.Cell(row,5).Value = o.SubTotal;
            ws.Cell(row,6).Value = o.DiscountAmount;
            ws.Cell(row,7).Value = o.TotalAmount;
            ws.Cell(row,8).Value = o.Status == OrderStatus.Returned ? "مرتجع"
                : o.Status == OrderStatus.Cancelled ? "ملغي" : "مكتمل";

            ws.Cell(row,5).Style.NumberFormat.Format = "#,##0.00";
            ws.Cell(row,6).Style.NumberFormat.Format = "#,##0.00";
            ws.Cell(row,7).Style.NumberFormat.Format = "#,##0.00";

            if (o.Status == OrderStatus.Returned)
                ws.Row(row).Style.Font.FontColor = XLColor.Red;
            row++;
        }

        // Totals
        var active   = orders.Where(o => o.Status != OrderStatus.Cancelled && o.Status != OrderStatus.Returned).ToList();
        var returned = orders.Where(o => o.Status == OrderStatus.Returned).ToList();

        ws.Cell(row+1, 6).Value = "إجمالي المبيعات:";
        ws.Cell(row+1, 6).Style.Font.Bold = true;
        ws.Cell(row+1, 7).Value = active.Sum(o => o.TotalAmount);
        ws.Cell(row+1, 7).Style.Font.Bold = true;

        ws.Cell(row+2, 6).Value = "المرتجعات:";
        ws.Cell(row+2, 6).Style.Font.FontColor = XLColor.Red;
        ws.Cell(row+2, 7).Value = returned.Sum(o => o.TotalAmount);
        ws.Cell(row+2, 7).Style.Font.FontColor = XLColor.Red;

        ws.Cell(row+3, 6).Value = "الصافي:";
        ws.Cell(row+3, 6).Style.Font.Bold = true;
        ws.Cell(row+3, 7).Value = active.Sum(o => o.TotalAmount) - returned.Sum(o => o.TotalAmount);
        ws.Cell(row+3, 7).Style.Font.Bold = true;
        ws.Cell(row+3, 7).Style.Fill.BackgroundColor = XLColor.FromHtml("#e8f5e9");

        ws.Columns().AdjustToContents();
        ws.RightToLeft = true;

        var stream = new MemoryStream();
        Sportive.API.Utils.ExcelThemeHelper.ApplyElegantTheme(wb);
        wb.SaveAs(stream); stream.Position = 0;

        return File(stream, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            $"pos_report_{from:yyyyMMdd}.xlsx");
    }

    // INVENTORY FULL 
    // GET /api/export/inventory-full
    [HttpGet("inventory-full")]
    public async Task<IActionResult> ExportInventoryFull()
    {
        var products = await _db.Products
            .Include(p => p.Category)
            .Include(p => p.Brand)
            .Include(p => p.Variants)
            .OrderBy(p => p.Category == null ? "" : p.Category.NameAr).ThenBy(p => p.NameAr)
            .ToListAsync();

        using var wb = new XLWorkbook();
        var ws = wb.Worksheets.Add("المخزون الكامل");

        var headers = new[]
        {
            "الكود (SKU)", "اسم المنتج", "الفئة", "الماركة",
            "السعر", "التكلفة", "إجمالي المخزون", "حد إعادة الطلب",
            "قيمة المخزون", "الحالة"
        };
        StyleHeader(ws, headers);

        int row = 2;
        decimal grandTotal = 0;
        foreach (var p in products)
        {
            var stockValue = p.TotalStock * (p.CostPrice ?? 0);
            grandTotal += stockValue;

            ws.Cell(row, 1).Value  = p.SKU;
            ws.Cell(row, 2).Value  = p.NameAr;
            ws.Cell(row, 3).Value  = p.Category?.NameAr ?? "";
            ws.Cell(row, 4).Value  = p.Brand?.NameAr ?? "";
            ws.Cell(row, 5).Value  = p.Price;
            ws.Cell(row, 6).Value  = p.CostPrice ?? 0;
            ws.Cell(row, 7).Value  = p.TotalStock;
            ws.Cell(row, 8).Value  = p.ReorderLevel;
            ws.Cell(row, 9).Value  = stockValue;
            ws.Cell(row, 10).Value = p.Status.ToString();

            ws.Cell(row, 5).Style.NumberFormat.Format = "#,##0.00";
            ws.Cell(row, 6).Style.NumberFormat.Format = "#,##0.00";
            ws.Cell(row, 9).Style.NumberFormat.Format = "#,##0.00";

            // تلوين المنتجات منخفضة المخزون
            if (p.TotalStock == 0)
                ws.Row(row).Style.Fill.BackgroundColor = XLColor.FromHtml("#ffebee");
            else if (p.ReorderLevel > 0 && p.TotalStock <= p.ReorderLevel)
                ws.Row(row).Style.Fill.BackgroundColor = XLColor.FromHtml("#fff8e1");

            row++;
        }

        // صف الإجمالي
        ws.Cell(row + 1, 8).Value = "إجمالي قيمة المخزون:";
        ws.Cell(row + 1, 8).Style.Font.Bold = true;
        ws.Cell(row + 1, 9).Value = grandTotal;
        ws.Cell(row + 1, 9).Style.Font.Bold = true;
        ws.Cell(row + 1, 9).Style.NumberFormat.Format = "#,##0.00";
        ws.Cell(row + 1, 9).Style.Fill.BackgroundColor = XLColor.FromHtml("#e8f5e9");

        ws.Columns().AdjustToContents();
        ws.RightToLeft = true;

        var stream = new MemoryStream();
        Sportive.API.Utils.ExcelThemeHelper.ApplyElegantTheme(wb);
        wb.SaveAs(stream); stream.Position = 0;

        return File(stream, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            $"inventory_full_{TimeHelper.GetEgyptTime():yyyyMMdd}.xlsx");
    }

    // ── LOW STOCK ──────────────────────────────────────────────────────────
    // GET /api/export/low-stock
    [HttpGet("low-stock")]
    public async Task<IActionResult> ExportLowStock()
    {
        var products = await _db.Products
            .Include(p => p.Category)
            .Include(p => p.Brand)
            .Include(p => p.Variants)
            .Where(p => p.ReorderLevel > 0 && p.TotalStock <= p.ReorderLevel)
            .OrderBy(p => p.TotalStock)
            .ToListAsync();

        using var wb = new XLWorkbook();
        var ws = wb.Worksheets.Add("منخفضة المخزون");

        var headers = new[]
        {
            "الكود (SKU)", "اسم المنتج", "الفئة", "الماركة",
            "المخزون الحالي", "حد إعادة الطلب", "النقص", "التكلفة", "الحالة"
        };
        StyleHeader(ws, headers);

        int row = 2;
        foreach (var p in products)
        {
            var shortage = p.ReorderLevel - p.TotalStock;

            ws.Cell(row, 1).Value = p.SKU;
            ws.Cell(row, 2).Value = p.NameAr;
            ws.Cell(row, 3).Value = p.Category?.NameAr ?? "";
            ws.Cell(row, 4).Value = p.Brand?.NameAr ?? "";
            ws.Cell(row, 5).Value = p.TotalStock;
            ws.Cell(row, 6).Value = p.ReorderLevel;
            ws.Cell(row, 7).Value = shortage > 0 ? shortage : 0;
            ws.Cell(row, 8).Value = p.CostPrice ?? 0;
            ws.Cell(row, 9).Value = p.TotalStock == 0 ? "نفذ المخزون" : "مخزون منخفض";

            ws.Cell(row, 8).Style.NumberFormat.Format = "#,##0.00";

            // أحمر للنافذ، أصفر للمنخفض
            ws.Row(row).Style.Fill.BackgroundColor = p.TotalStock == 0
                ? XLColor.FromHtml("#ffebee")
                : XLColor.FromHtml("#fff8e1");

            row++;
        }

        ws.Columns().AdjustToContents();
        ws.RightToLeft = true;

        var stream = new MemoryStream();
        Sportive.API.Utils.ExcelThemeHelper.ApplyElegantTheme(wb);
        wb.SaveAs(stream); stream.Position = 0;

        return File(stream, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            $"low_stock_{TimeHelper.GetEgyptTime():yyyyMMdd}.xlsx");
    }

    //  VARIANTS (SIZES & COLORS) 
    // GET /api/export/inventory-variants
    [HttpGet("inventory-variants")]
    public async Task<IActionResult> ExportInventoryVariants()
    {
        var products = await _db.Products
            .Include(p => p.Category)
            .Include(p => p.Brand)
            .Include(p => p.Variants)
            .Where(p => p.Variants.Any())
            .OrderBy(p => p.Category == null ? "" : p.Category.NameAr).ThenBy(p => p.NameAr)
            .ToListAsync();

        using var wb = new XLWorkbook();
        var ws = wb.Worksheets.Add("المقاسات والألوان");

        var headers = new[]
        {
            "الكود (SKU)", "اسم المنتج", "الفئة", "الماركة",
            "المقاس", "اللون", "اللون عربي",
            "المخزون", "حد إعادة الطلب", "فارق السعر", "الحالة"
        };
        StyleHeader(ws, headers);

        int row = 2;
        foreach (var p in products)
        foreach (var v in p.Variants)
        {
            ws.Cell(row, 1).Value  = p.SKU;
            ws.Cell(row, 2).Value  = p.NameAr;
            ws.Cell(row, 3).Value  = p.Category?.NameAr ?? "";
            ws.Cell(row, 4).Value  = p.Brand?.NameAr ?? "";
            ws.Cell(row, 5).Value  = v.Size ?? "";
            ws.Cell(row, 6).Value  = v.Color ?? "";
            ws.Cell(row, 7).Value  = v.ColorAr ?? "";
            ws.Cell(row, 8).Value  = v.StockQuantity;
            ws.Cell(row, 9).Value  = v.ReorderLevel;
            ws.Cell(row, 10).Value = v.PriceAdjustment ?? 0;
            ws.Cell(row, 11).Value = v.StockQuantity == 0 ? "نفذ" : v.ReorderLevel > 0 && v.StockQuantity <= v.ReorderLevel ? "منخفض" : "متاح";

            ws.Cell(row, 10).Style.NumberFormat.Format = "#,##0.00";

            if (v.StockQuantity == 0)
                ws.Row(row).Style.Fill.BackgroundColor = XLColor.FromHtml("#ffebee");
            else if (v.ReorderLevel > 0 && v.StockQuantity <= v.ReorderLevel)
                ws.Row(row).Style.Fill.BackgroundColor = XLColor.FromHtml("#fff8e1");

            row++;
        }

        ws.Columns().AdjustToContents();
        ws.RightToLeft = true;

        var stream = new MemoryStream();
        Sportive.API.Utils.ExcelThemeHelper.ApplyElegantTheme(wb);
        wb.SaveAs(stream); stream.Position = 0;

        return File(stream, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            $"variants_{TimeHelper.GetEgyptTime():yyyyMMdd}.xlsx");
    }

    // JOURNAL ENTRIES
    // GET /api/export/journalentries?search=xyz&fromDate=2025-01-01&toDate=2025-12-31&status=Posted&source=1
    [HttpGet("journalentries")]
    public async Task<IActionResult> ExportJournalEntries(
        [FromQuery] string? search = null,
        [FromQuery] DateTime? fromDate = null,
        [FromQuery] DateTime? toDate = null,
        [FromQuery] OrderSource? source = null,
        [FromQuery] JournalEntryStatus? status = null,
        [FromQuery] string? mode = null,
        [FromQuery] string? types = null,
        [FromQuery] string? excludeTypes = null)
    {
        var query = _db.JournalEntries
            .Include(j => j.Lines)
                .ThenInclude(l => l.Account)
            .AsQueryable();

        if (!string.IsNullOrWhiteSpace(search))
        {
            var trimmedSearch = search.Trim();
            var cleanSearch = trimmedSearch.TrimStart('#').Trim();
            var matchingCustIds = await _customerService.SearchCustomerIdsAsync(trimmedSearch);

            var matchingOrderIds = _db.Orders
                .Where(o => o.OrderNumber.Contains(cleanSearch) || o.OrderNumber.Contains(trimmedSearch))
                .Select(o => o.Id);

            query = query.Where(j => 
                j.EntryNumber.Contains(trimmedSearch) || 
                j.EntryNumber.Contains(cleanSearch) || 
                (j.Reference != null && (j.Reference.Contains(trimmedSearch) || j.Reference.Contains(cleanSearch))) ||
                (j.Description != null && (j.Description.Contains(trimmedSearch) || j.Description.Contains(cleanSearch))) ||
                (j.OrderId.HasValue && matchingOrderIds.Contains(j.OrderId.Value)) ||
                (j.Order != null && (j.Order.OrderNumber.Contains(cleanSearch) || j.Order.OrderNumber.Contains(trimmedSearch))) ||
                (matchingCustIds.Count > 0 && j.Lines.Any(l => l.CustomerId.HasValue && matchingCustIds.Contains(l.CustomerId.Value))) ||
                j.Lines.Any(l => (l.Description != null && (l.Description.Contains(trimmedSearch) || l.Description.Contains(cleanSearch)))
                              || (l.OrderId.HasValue && matchingOrderIds.Contains(l.OrderId.Value))
                              || (l.Customer != null && l.Customer.FullName.Contains(trimmedSearch))
                              || (l.Supplier != null && (l.Supplier.Name.Contains(trimmedSearch) || (l.Supplier.Phone != null && l.Supplier.Phone.Contains(trimmedSearch))))
                              || (l.Account != null && (l.Account.NameAr.Contains(trimmedSearch) || l.Account.Code.Contains(trimmedSearch)))));
        }

        if (source.HasValue)   query = query.Where(j => j.CostCenter == source.Value);
        if (status.HasValue)   query = query.Where(j => j.Status == status.Value);
        if (fromDate.HasValue) query = query.Where(j => j.EntryDate >= fromDate.Value.Date);
        if (toDate.HasValue)   query = query.Where(j => j.EntryDate <= toDate.Value.Date.AddDays(1).AddTicks(-1));

        if (!string.IsNullOrEmpty(types))
        {
            var typeList = types.Split(',').Where(x => int.TryParse(x, out _)).Select(int.Parse).Cast<JournalEntryType>().ToList();
            if (typeList.Any()) query = query.Where(e => typeList.Contains(e.Type));
        }
        if (!string.IsNullOrEmpty(excludeTypes))
        {
            var excludeList = excludeTypes.Split(',').Where(x => int.TryParse(x, out _)).Select(int.Parse).Cast<JournalEntryType>().ToList();
            if (excludeList.Any()) query = query.Where(e => !excludeList.Contains(e.Type));
        }

        if (!string.IsNullOrEmpty(mode))
        {
            var normalizedMode = mode.Trim().ToLowerInvariant();
            if (normalizedMode == "sales" || normalizedMode == "sale")
            {
                query = query.Where(e => e.Type == JournalEntryType.SalesInvoice || e.Type == JournalEntryType.SalesReturn);
            }
            else if (normalizedMode == "purchases" || normalizedMode == "purchase")
            {
                query = query.Where(e => e.Type == JournalEntryType.PurchaseInvoice 
                              || e.Type == JournalEntryType.PurchaseReturn 
                              || e.PurchaseInvoiceId.HasValue
                              || e.Lines.Any(l => l.SupplierId != null 
                                               || (l.Account != null && (l.Account.Code.StartsWith("2101") || l.Account.Code == "5102" || l.Account.Code == "5103" || l.Account.Code == "5105"))));
            }
            else if (normalizedMode == "manual")
            {
                query = query.Where(e => 
                    e.Type != JournalEntryType.SalesInvoice &&
                    e.Type != JournalEntryType.SalesReturn &&
                    e.Type != JournalEntryType.PurchaseInvoice &&
                    e.Type != JournalEntryType.PurchaseReturn &&
                    !e.PurchaseInvoiceId.HasValue &&
                    !e.Lines.Any(l => l.SupplierId != null || (l.Account != null && (l.Account.Code.StartsWith("2101") || l.Account.Code == "5102" || l.Account.Code == "5103" || l.Account.Code == "5105"))) &&
                    (
                        (e.Type == JournalEntryType.Manual
                         && !e.OrderId.HasValue
                         && (e.Reference == null || (
                             !e.Reference.StartsWith("SHIFT-CLOSE-") &&
                             !e.Reference.StartsWith("DELV-CUST-") &&
                             !e.Reference.Contains("-WH-RTN-") &&
                             !e.Reference.StartsWith("SETTLE-") &&
                             !e.Reference.StartsWith("SETT-") &&
                             !e.Reference.StartsWith("ADJ-") &&
                             !e.Reference.StartsWith("AUDIT-") &&
                             !e.Reference.StartsWith("POS-") &&
                             !e.Reference.StartsWith("SPT-") &&
                             !e.Reference.StartsWith("REV-")
                         )))
                        ||
                        (e.Type == JournalEntryType.PaymentVoucher && e.CostCenter == OrderSource.POS)
                    )
                );
            }
            else if (normalizedMode == "auto")
            {
                query = query.Where(e => 
                    e.Type != JournalEntryType.SalesInvoice &&
                    e.Type != JournalEntryType.SalesReturn &&
                    e.Type != JournalEntryType.PurchaseInvoice &&
                    e.Type != JournalEntryType.PurchaseReturn &&
                    !e.PurchaseInvoiceId.HasValue &&
                    !e.Lines.Any(l => l.SupplierId != null || (l.Account != null && (l.Account.Code.StartsWith("2101") || l.Account.Code == "5102" || l.Account.Code == "5103" || l.Account.Code == "5105"))) &&
                    !(
                        (e.Type == JournalEntryType.Manual
                         && !e.OrderId.HasValue
                         && (e.Reference == null || (
                             !e.Reference.StartsWith("SHIFT-CLOSE-") &&
                             !e.Reference.StartsWith("DELV-CUST-") &&
                             !e.Reference.Contains("-WH-RTN-") &&
                             !e.Reference.StartsWith("SETTLE-") &&
                             !e.Reference.StartsWith("SETT-") &&
                             !e.Reference.StartsWith("ADJ-") &&
                             !e.Reference.StartsWith("AUDIT-") &&
                             !e.Reference.StartsWith("POS-") &&
                             !e.Reference.StartsWith("SPT-") &&
                             !e.Reference.StartsWith("REV-")
                         )))
                        ||
                        (e.Type == JournalEntryType.PaymentVoucher && e.CostCenter == OrderSource.POS)
                    )
                );
            }
        }

        var entries = await query.OrderByDescending(j => j.EntryDate).ToListAsync();

        using var wb = new XLWorkbook();
        var ws = wb.Worksheets.Add("القيود اليومية");

        var headers = new[] {
            "رقم القيد", "التاريخ", "البيان الرئيسي", "المرجع", "مركز التكلفة", "الحالة", 
            "كود الحساب", "اسم الحساب", "المدين", "الدائن", "بيان السطر"
        };
        StyleHeader(ws, headers);

        int row = 2;
        foreach (var j in entries)
        {
            if (j.Lines == null || !j.Lines.Any())
            {
                ws.Cell(row, 1).Value = j.EntryNumber;
                ws.Cell(row, 2).Value = j.EntryDate.ToString("yyyy-MM-dd HH:mm");
                ws.Cell(row, 3).Value = j.Description ?? "";
                ws.Cell(row, 4).Value = j.Reference ?? "";
                ws.Cell(row, 5).Value = j.CostCenter?.ToString() ?? "";
                ws.Cell(row, 6).Value = j.Status.ToString();
                row++;
                continue;
            }

            foreach (var l in j.Lines)
            {
                ws.Cell(row, 1).Value = j.EntryNumber;
                ws.Cell(row, 2).Value = j.EntryDate.ToString("yyyy-MM-dd HH:mm");
                ws.Cell(row, 3).Value = j.Description ?? "";
                ws.Cell(row, 4).Value = j.Reference ?? "";
                ws.Cell(row, 5).Value = j.CostCenter?.ToString() ?? "";
                ws.Cell(row, 6).Value = j.Status.ToString();
                
                ws.Cell(row, 7).Value = l.Account?.Code ?? "";
                ws.Cell(row, 8).Value = l.Account?.NameAr ?? "";
                ws.Cell(row, 9).Value = l.Debit;
                ws.Cell(row, 10).Value = l.Credit;
                ws.Cell(row, 11).Value = l.Description ?? "";

                ws.Cell(row, 9).Style.NumberFormat.Format = "#,##0.00";
                ws.Cell(row, 10).Style.NumberFormat.Format = "#,##0.00";
                row++;
            }
        }

        ws.Columns().AdjustToContents();
        ws.RightToLeft = true;

        var stream = new MemoryStream();
        Sportive.API.Utils.ExcelThemeHelper.ApplyElegantTheme(wb);
        wb.SaveAs(stream);
        stream.Position = 0;

        return File(stream, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            $"journal_entries_{TimeHelper.GetEgyptTime():yyyyMMdd}.xlsx");
    }

    // ACCOUNTS 
    [HttpGet("accounts")]
    public async Task<IActionResult> ExportAccounts()
    {
        var accounts = await _db.Accounts
            .Include(a => a.Parent)
            .OrderBy(a => a.Code)
            .ToListAsync();

        using var wb = new XLWorkbook();
        var ws = wb.Worksheets.Add("شجرة الحسابات");

        var headers = new[] { "كود الحساب", "الاسم عربي", "الاسم انجليزي", "النوع", "الطبيعة", "كود الأب", "يقبل ترحيل" };
        StyleHeader(ws, headers);

        int row = 2;
        foreach (var a in accounts)
        {
            ws.Cell(row, 1).Value = a.Code;
            ws.Cell(row, 2).Value = a.NameAr;
            ws.Cell(row, 3).Value = a.NameEn ?? "";
            ws.Cell(row, 4).Value = a.Type.ToString();
            ws.Cell(row, 5).Value = a.Nature.ToString();
            ws.Cell(row, 6).Value = a.Parent?.Code ?? "";
            ws.Cell(row, 7).Value = a.AllowPosting ? "نعم" : "لا";
            row++;
        }

        ws.Columns().AdjustToContents();
        ws.RightToLeft = true;

        var stream = new MemoryStream();
        Sportive.API.Utils.ExcelThemeHelper.ApplyElegantTheme(wb);
        wb.SaveAs(stream);
        stream.Position = 0;

        return File(stream, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            $"chart_of_accounts_{TimeHelper.GetEgyptTime():yyyyMMdd}.xlsx");
    }

    private static void StyleHeader(IXLWorksheet ws, string[] headers)
    {
        for (int c = 0; c < headers.Length; c++)
        {
            var cell = ws.Cell(1, c + 1);
            cell.Value = headers[c];
            cell.Style.Font.Bold = true;
            cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#1a1a2e");
            cell.Style.Font.FontColor = XLColor.White;
            cell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
        }
    }
}

