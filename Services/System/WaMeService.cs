using System.Text;
using System.Linq;
using Sportive.API.Models;
using Sportive.API.Interfaces;
using Sportive.API.Data;
using Microsoft.EntityFrameworkCore;

namespace Sportive.API.Services;

/// <summary>
/// WaMeService — Generates wa.me links ready for copying or opening.
/// No API Key or subscription required.
/// </summary>
public class WaMeService : IWaMeService
{
    private static string FormatMoney(decimal amount)
    {
        var formatted = (amount % 1 == 0) ? amount.ToString("0") : amount.ToString("0.##");
        return $"\u200E{formatted} ج.م";
    }


    private readonly IConfiguration _config;
    private readonly ITranslator _t;
    private readonly AppDbContext _db;

    public WaMeService(IConfiguration config, ITranslator t, AppDbContext db)
    {
        _config = config;
        _t = t;
        _db = db;
    }

    private string StorePhone => _config["Store:WhatsApp"] ?? _config["Store:Phone"] ?? "";
    private string StoreUrl   => _config["Store:BaseUrl"]  ?? "https://sportive-sportwear.com";

    private string FormatTemplate(string template, Order order, string? tracking = null)
    {
        if (string.IsNullOrWhiteSpace(template)) return "";

        var customerName = order.Customer?.FullName ?? _t.Get("WhatsApp.DefaultCustomer");
        var customerFirstName = CustomerFirstName(order);
        
        var itemsSummary = new StringBuilder();
        foreach (var item in order.Items)
        {
            itemsSummary.AppendLine($"• {item.ProductNameAr} ({item.Size} - {item.Color}) x{item.Quantity}");
        }

        var subTotalVal = order.SubTotal;
        var offerDiscountVal = order.DiscountAmount + order.TemporalDiscount;
        var prepaidDiscountVal = order.PrepaidDiscount;
        var totalDiscountVal = offerDiscountVal + prepaidDiscountVal;
        var subTotalAfterDiscountVal = Math.Max(0, subTotalVal - totalDiscountVal);
        var shippingVal = order.DeliveryFee;
        var totalVal = order.TotalAmount;
        var paidVal = Math.Min(totalVal, Math.Max(0m, order.PaidAmount));
        if (order.PaymentStatus == PaymentStatus.Paid && paidVal <= 0.01m && totalVal > 0.01m)
        {
            paidVal = totalVal;
        }
        var remainingVal = Math.Max(0m, Math.Round(totalVal - paidVal, 2));
        bool isFullyPaid = totalVal > 0.01m && (order.PaymentStatus == PaymentStatus.Paid || (paidVal > 0.01m && remainingVal <= 0.01m));
        bool isPartiallyPaid = totalVal > 0.01m && !isFullyPaid && paidVal > 0.01m && remainingVal > 0.01m;
        var methodLabel = PaymentMethodLabel(order.PaymentMethod);
        var paymentStatusLabel = isFullyPaid
            ? $"مدفوع بالكامل ({methodLabel})"
            : (isPartiallyPaid ? $"مدفوع جزئياً ({FormatMoney(paidVal)})" : methodLabel);
        var paymentStatusPart = isFullyPaid
            ? $"✅ *حالة الدفع:* مدفوع بالكامل ({methodLabel})\n📌 *المتبقي للدفع عند الاستلام:* *0 ج.م*\n"
            : (isPartiallyPaid
                ? $"💵 *المدفوع مسبقاً:* *{FormatMoney(paidVal)}* ({methodLabel})\n📌 *المتبقي للدفع عند الاستلام:* *{FormatMoney(remainingVal)}*\n"
                : "");
        var remainingPart = paymentStatusPart;

        var discountPart = totalDiscountVal > 0
            ? $"🎁 {_t.Get("WhatsApp.Discount")}: *{FormatMoney(totalDiscountVal)}*\n"
            : "";
        var discountText = offerDiscountVal > 0
            ? FormatMoney(offerDiscountVal)
            : "0 ج.م";
        var prepaidText = prepaidDiscountVal > 0
            ? FormatMoney(prepaidDiscountVal)
            : "0 ج.م";
        var prepaidPart = prepaidDiscountVal > 0
            ? $"⚡ خصم الدفع الإلكتروني المسبق: {FormatMoney(prepaidDiscountVal)}\n"
            : "";
        var shippingText = shippingVal > 0
            ? FormatMoney(shippingVal)
            : (_t.Get("WhatsApp.FreeShipping") ?? "مجاني 🚚");

        var address = _config["Store:Address"] ?? "فرع Sportive الرئيسي";
        var trackingPart = string.IsNullOrEmpty(tracking) ? "" : $"📍 {_t.Get("WhatsApp.TrackingCode")}: *{tracking}*\n";
        var storeBrandName = _db.StoreInfo.AsNoTracking().FirstOrDefault(s => s.StoreConfigId == 1)?.StoreBrandName ?? "Sportive";

        var cleanStoreUrl = StoreUrl.TrimEnd('/');
        var shareHash = !string.IsNullOrWhiteSpace(order.OrderNumber)
            ? WhatsAppSecretHelper.GenerateOrderShareHash(order.OrderNumber)
            : string.Empty;
        var encodedOrderNumber = Uri.EscapeDataString(order.OrderNumber ?? string.Empty);
        var invoiceLink = !string.IsNullOrWhiteSpace(shareHash)
            ? $"{cleanStoreUrl}/invoice/{encodedOrderNumber}?hash={Uri.EscapeDataString(shareHash)}"
            : $"{cleanStoreUrl}/invoice/{encodedOrderNumber}";

        var normalizedTemplate = template
            .Replace("{storeUrl}/invoice/{orderNumber}", "{invoiceUrl}")
            .Replace("{storeUrl}/invoice/{orderNum}", "{invoiceUrl}");

        var result = normalizedTemplate
            .Replace("{customerName}", customerName)
            .Replace("{customerFirstName}", customerFirstName)
            .Replace("{orderNumber}", order.OrderNumber)
            .Replace("{storeName}", storeBrandName)
            .Replace("{itemsList}", itemsSummary.ToString().TrimEnd())
            .Replace("{subTotal}", FormatMoney(subTotalVal))
            .Replace("{subtotal}", FormatMoney(subTotalVal))
            .Replace("{subTotalBeforeDiscount}", FormatMoney(subTotalVal))
            .Replace("{discountAmount}", discountText)
            .Replace("{discount}", discountText)
            .Replace("{discountPart}", discountPart)
            .Replace("{prepaidDiscount}", prepaidText)
            .Replace("{prepaidDiscountPart}", prepaidPart)
            .Replace("{subTotalAfterDiscount}", FormatMoney(subTotalAfterDiscountVal))
            .Replace("{totalAfterDiscount}", FormatMoney(subTotalAfterDiscountVal))
            .Replace("{shippingCost}", shippingText)
            .Replace("{shippingFee}", shippingText)
            .Replace("{totalAmount}", FormatMoney(totalVal))
            .Replace("{paidAmount}", FormatMoney(paidVal))
            .Replace("{remainingAmount}", FormatMoney(remainingVal))
            .Replace("{remainingPart}", remainingPart)
            .Replace("{paymentStatusPart}", paymentStatusPart)
            .Replace("{paymentStatus}", paymentStatusLabel)
            .Replace("{paymentMethod}", PaymentMethodLabel(order.PaymentMethod))
            .Replace("{fulfillmentType}", FulfillmentLabel(order.FulfillmentType))
            .Replace("{storeUrl}", cleanStoreUrl)
            .Replace("{storePhone}", StorePhone)
            .Replace("{storeAddress}", address)
            .Replace("{invoiceUrl}", invoiceLink)
            .Replace("{trackingPart}", trackingPart)
            .Replace("{trackingCode}", tracking ?? "");

        if (prepaidDiscountVal > 0 && !template.Contains("{prepaidDiscount") && !template.Contains("{prepaidDiscountPart}"))
        {
            if (result.Contains("💰 *إجمالي المطلوب:"))
            {
                result = result.Replace("💰 *إجمالي المطلوب:", $"⚡ خصم الدفع الإلكتروني المسبق: {FormatMoney(prepaidDiscountVal)}\n💰 *إجمالي المطلوب:");
            }
            else if (result.Contains("إجمالي المطلوب:"))
            {
                result = result.Replace("إجمالي المطلوب:", $"⚡ خصم الدفع الإلكتروني المسبق: {FormatMoney(prepaidDiscountVal)}\nإجمالي المطلوب:");
            }
        }

        if (isFullyPaid || isPartiallyPaid)
        {
            result = result
                .Replace("💰 *إجمالي المطلوب:", "💰 *إجمالي الفاتورة:")
                .Replace("إجمالي المطلوب:", "إجمالي الفاتورة:");
        }

        if (!string.IsNullOrEmpty(paymentStatusPart) &&
            !template.Contains("{remainingAmount}") && !template.Contains("{remainingPart}") &&
            !template.Contains("{paymentStatusPart}") && !template.Contains("{paymentStatus}"))
        {
            var paymentBlock = paymentStatusPart.TrimEnd();
            var match = System.Text.RegularExpressions.Regex.Match(result, @"(?im)^([^\n]*(?:إجمالي الفاتورة|الإجمالي)[^\n]*)$");
            if (match.Success)
            {
                result = result.Insert(match.Index + match.Length, "\n" + paymentBlock);
            }
            else
            {
                result = $"{result.TrimEnd()}\n\n{paymentBlock}";
            }
        }

        result = result.Replace("ج.م ج.م", "ج.م").Replace("EGP EGP", "EGP");
        return result;
    }

    private WaMeResult CreateLink(string phone, string message)
    {
        if (string.IsNullOrEmpty(phone)) return new WaMeResult("", "", "");

        // Clean phone: remove +, spaces, dashes
        var cleanPhone = new string(phone.Where(char.IsDigit).ToArray());
        if (!cleanPhone.StartsWith("20") && cleanPhone.Length == 11) cleanPhone = "20" + cleanPhone;

        var encodedMsg = Uri.EscapeDataString(message);
        var url = $"https://wa.me/{cleanPhone}?text={encodedMsg}";

        var lines = message.Split('\n');
        var shortMsg = lines.Length > 2 ? string.Join('\n', lines.Take(2)) + "..." : message;

        return new WaMeResult(url, message, shortMsg);
    }

    public WaMeResult OrderConfirmation(Order order)
    {
        var settings = _db.StoreInfo.AsNoTracking().FirstOrDefault(s => s.StoreConfigId == 1);
        string message = "";
        var tpl = (order.Source != OrderSource.POS && !string.IsNullOrWhiteSpace(settings?.WhatsAppWebsiteConfirmTemplate))
            ? settings.WhatsAppWebsiteConfirmTemplate
            : settings?.WhatsAppOrderTemplate;

        if (!string.IsNullOrWhiteSpace(tpl))
        {
            message = FormatTemplate(tpl, order);
        }
        else
        {
            var itemsSummary = new StringBuilder();
            foreach (var item in order.Items)
            {
                itemsSummary.AppendLine($"• {item.ProductNameAr} ({item.Size} - {item.Color}) x{item.Quantity}");
            }

            var discountPart = order.DiscountAmount > 0
                ? $"🎁 {_t.Get("WhatsApp.Discount")}: *{order.DiscountAmount:N2}*\n"
                : "";

            message = string.Format(
                _t.Get("WhatsApp.OrderConfirm"),
                CustomerFirstName(order),
                order.OrderNumber,
                itemsSummary.ToString().TrimEnd(),
                FormatMoney(order.TotalAmount),
                discountPart,
                PaymentMethodLabel(order.PaymentMethod),
                FulfillmentLabel(order.FulfillmentType),
                StoreUrl
            );

            var paidFallback = Math.Min(order.TotalAmount, Math.Max(0m, order.PaidAmount));
            if (order.PaymentStatus == PaymentStatus.Paid && paidFallback <= 0.01m && order.TotalAmount > 0.01m) paidFallback = order.TotalAmount;
            var remFallback = Math.Max(0m, Math.Round(order.TotalAmount - paidFallback, 2));
            if (order.TotalAmount > 0.01m && (order.PaymentStatus == PaymentStatus.Paid || (paidFallback > 0.01m && remFallback <= 0.01m)))
            {
                message = $"{message.TrimEnd()}\n\n✅ *حالة الدفع:* مدفوع بالكامل ({PaymentMethodLabel(order.PaymentMethod)})\n📌 *المتبقي للدفع عند الاستلام:* *0 ج.م*";
            }
            else if (paidFallback > 0.01m && remFallback > 0.01m)
            {
                message = $"{message.TrimEnd()}\n\n💵 *المدفوع مسبقاً:* *{FormatMoney(paidFallback)}*\n📌 *المتبقي للدفع عند الاستلام:* *{FormatMoney(remFallback)}*";
            }
        }

        return CreateLink(order.Customer?.Phone ?? "", message);
    }

    public WaMeResult ShippingUpdate(Order order, string? tracking = null)
    {
        var settings = _db.StoreInfo.AsNoTracking().FirstOrDefault(s => s.StoreConfigId == 1);
        string message;
        if (settings != null && !string.IsNullOrWhiteSpace(settings.WhatsAppShippingTemplate))
        {
            message = FormatTemplate(settings.WhatsAppShippingTemplate, order, tracking);
        }
        else
        {
            var trackingPart = string.IsNullOrEmpty(tracking) ? "" : $"📍 {_t.Get("WhatsApp.TrackingCode")}: *{tracking}*\n";

            message = string.Format(
                _t.Get("WhatsApp.ShippingUpdate"),
                CustomerFirstName(order),
                order.OrderNumber,
                trackingPart,
                StorePhone
            );

            var paidFallback = Math.Min(order.TotalAmount, Math.Max(0m, order.PaidAmount));
            if (order.PaymentStatus == PaymentStatus.Paid && paidFallback <= 0.01m && order.TotalAmount > 0.01m) paidFallback = order.TotalAmount;
            var remFallback = Math.Max(0m, Math.Round(order.TotalAmount - paidFallback, 2));
            if (order.TotalAmount > 0.01m && (order.PaymentStatus == PaymentStatus.Paid || (paidFallback > 0.01m && remFallback <= 0.01m)))
            {
                message = $"{message.TrimEnd()}\n\n✅ *حالة الدفع:* مدفوع بالكامل ({PaymentMethodLabel(order.PaymentMethod)})\n📌 *المتبقي للدفع عند الاستلام:* *0 ج.م*";
            }
            else if (paidFallback > 0.01m && remFallback > 0.01m)
            {
                message = $"{message.TrimEnd()}\n\n💵 *المدفوع مسبقاً:* *{FormatMoney(paidFallback)}*\n📌 *المتبقي للدفع عند الاستلام:* *{FormatMoney(remFallback)}*";
            }
        }

        return CreateLink(order.Customer?.Phone ?? "", message);
    }

    public WaMeResult ReturnConfirmation(Order order)
    {
        var settings = _db.StoreInfo.AsNoTracking().FirstOrDefault(s => s.StoreConfigId == 1);
        string message;
        if (settings != null && !string.IsNullOrWhiteSpace(settings.WhatsAppReturnTemplate))
        {
            message = FormatTemplate(settings.WhatsAppReturnTemplate, order);
        }
        else
        {
            message = string.Format(
                _t.Get("WhatsApp.ReturnConfirm"),
                CustomerFirstName(order),
                order.OrderNumber,
                order.TotalAmount
            );
        }

        return CreateLink(order.Customer?.Phone ?? "", message);
    }

    public WaMeResult OrderReady(Order order)
    {
        var settings = _db.StoreInfo.AsNoTracking().FirstOrDefault(s => s.StoreConfigId == 1);
        string message;
        if (settings != null && !string.IsNullOrWhiteSpace(settings.WhatsAppProcessingTemplate))
        {
            message = FormatTemplate(settings.WhatsAppProcessingTemplate, order);
        }
        else
        {
            var address = _config["Store:Address"] ?? "فرع Sportive الرئيسي";

            message = string.Format(
                _t.Get("WhatsApp.ReadyForPickup"),
                CustomerFirstName(order),
                order.OrderNumber,
                address,
                StorePhone
            );
        }

        return CreateLink(order.Customer?.Phone ?? "", message);
    }

    public WaMeResult PaymentReminder(Order order)
    {
        var settings = _db.StoreInfo.AsNoTracking().FirstOrDefault(s => s.StoreConfigId == 1);
        string message;
        if (settings != null && !string.IsNullOrWhiteSpace(settings.WhatsAppPaymentReminderTemplate))
        {
            message = FormatTemplate(settings.WhatsAppPaymentReminderTemplate, order);
        }
        else
        {
            message = string.Format(
                _t.Get("WhatsApp.PaymentReminder"),
                CustomerFirstName(order),
                order.OrderNumber,
                FormatMoney(order.TotalAmount),
                StorePhone
            );
        }

        return CreateLink(order.Customer?.Phone ?? "", message);
    }

    public WaMeResult CustomMessage(string phone, string message) => CreateLink(phone, message);

    public WaMeResult ProductReview(Order order)
    {
        var storeUrl = _config["Store:StoreUrl"] ?? "https://sportive-sportwear.com";
        var itemsList = "";
        if (order.Items != null && order.Items.Any())
        {
            foreach (var item in order.Items)
            {
                var productName = item.ProductVariant?.Product?.NameAr ?? item.Product?.NameAr ?? item.ProductNameAr ?? "";
                var productSlug = item.ProductVariant?.Product?.Slug ?? item.Product?.Slug ?? "";
                if (!string.IsNullOrEmpty(productName))
                {
                    var cleanBase = storeUrl.TrimEnd('/');
                    var link = string.IsNullOrEmpty(productSlug)
                        ? cleanBase
                        : $"{cleanBase}/products/{Uri.EscapeDataString(productSlug)}#reviews";
                    itemsList += $"🛍️ *{productName}*\n🔗 {link}\n\n";
                }
            }
        }
        else
        {
            itemsList = "المنتجات الخاصة بك\n";
        }

        string message = $"أهلاً {CustomerFirstName(order)} 👋\n\nنتمنى تكون منتجاتنا عجبتك! رأيك يهمنا جداً عشان نقدر نقدم لك الأفضل دايماً.\nتقدر تقيم المنتجات اللي استلمتها من خلال الروابط دي:\n\n{itemsList}شكراً لثقتك في Sportive! 🙏";

        return CreateLink(order.Customer?.Phone ?? "", message);
    }

    private string CustomerFirstName(Order order)
    {
        var name = order.Customer?.FullName?.Split(' ').FirstOrDefault();
        return !string.IsNullOrEmpty(name) ? name : _t.Get("WhatsApp.DefaultCustomer");
    }

    private string PaymentMethodLabel(PaymentMethod method) => method switch
    {
        PaymentMethod.Cash            => _t.Get("WhatsApp.Payment.Cash"),
        PaymentMethod.CreditCard      => _t.Get("WhatsApp.Payment.CreditCard"),
        PaymentMethod.Vodafone        => _t.Get("WhatsApp.Payment.Vodafone"),
        PaymentMethod.InstaPay        => _t.Get("WhatsApp.Payment.InstaPay"),
        PaymentMethod.Bank            => "تحويل بنكي",
        PaymentMethod.CustomerBalance => _t.Get("WhatsApp.Payment.CustomerBalance"),
        _                             => method.ToString()
    };

    private string FulfillmentLabel(FulfillmentType type) => type switch
    {
        FulfillmentType.Delivery => _t.Get("WhatsApp.Fulfillment.Delivery"),
        FulfillmentType.Pickup   => _t.Get("WhatsApp.Fulfillment.Pickup"),
        _                        => type.ToString()
    };
}
