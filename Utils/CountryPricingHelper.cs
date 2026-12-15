using System;
using System.Linq;
using Sportive.API.Models;

namespace Sportive.API.Utils;

public sealed record CountryCurrencyMeta(
    string CountryCode,
    string CurrencyCode,
    string CurrencySymbol,
    decimal RateVsUsd,
    decimal DefaultVatRatePercent = 14m,
    TaxAuthorityType DefaultTaxAuthorityType = TaxAuthorityType.EgyptETA,
    string DefaultTimeZoneId = "Egypt Standard Time",
    string DefaultAllowedPayments = "Cash,Vodafone,InstaPay");

public static class CountryPricingHelper
{
    public static CountryCurrencyMeta GetMeta(string? countryCode)
    {
        var code = NormalizeCountryCode(countryCode) ?? "EG";
        return code switch
        {
            "EG" => new("EG", "EGP", "ج.م", 48.5m, 14m, TaxAuthorityType.EgyptETA, "Egypt Standard Time", "Cash,Vodafone,InstaPay"),
            "SA" => new("SA", "SAR", "ر.س", 3.75m, 15m, TaxAuthorityType.SaudiZATCA, "Arab Standard Time", "Cash,Mada,ApplePay,Visa"),
            "AE" => new("AE", "AED", "د.إ", 3.67m, 5m, TaxAuthorityType.None, "Arabian Standard Time", "Cash,ApplePay,Visa"),
            "KW" => new("KW", "KWD", "د.ك", 0.31m, 0m, TaxAuthorityType.None, "Arab Standard Time", "Cash,KNET,Visa"),
            "QA" => new("QA", "QAR", "ر.ق", 3.64m, 0m, TaxAuthorityType.None, "Arab Standard Time", "Cash,QPay,Visa"),
            "BH" => new("BH", "BHD", "د.ب", 0.38m, 10m, TaxAuthorityType.None, "Arab Standard Time", "Cash,BenefitPay,Visa"),
            "OM" => new("OM", "OMR", "ر.ع", 0.38m, 5m, TaxAuthorityType.None, "Arabian Standard Time", "Cash,Thawani,Visa"),
            "JO" => new("JO", "JOD", "د.أ", 0.71m, 16m, TaxAuthorityType.None, "Jordan Standard Time", "Cash,CliQ,Visa"),
            "GLOBAL" => new("GLOBAL", "USD", "$", 1.0m, 10m, TaxAuthorityType.None, "UTC", "Cash,Card,BankTransfer"),
            _ => new("EG", "EGP", "ج.م", 48.5m, 14m, TaxAuthorityType.EgyptETA, "Egypt Standard Time", "Cash,Vodafone,InstaPay")
        };
    }

    public static string? NormalizeCountryCode(string? rawCountry)
    {
        if (string.IsNullOrWhiteSpace(rawCountry)) return null;
        var val = rawCountry.Trim().ToUpperInvariant();

        return val switch
        {
            "EG" or "EGY" or "EGYPT" or "مصر" or "جمهورية مصر العربية" => "EG",
            "SA" or "KSA" or "SAU" or "SAUDI" or "SAUDI ARABIA" or "السعودية" or "المملكة العربية السعودية" => "SA",
            "AE" or "ARE" or "UAE" or "UNITED ARAB EMIRATES" or "الإمارات" or "الامارات" => "AE",
            "KW" or "KWT" or "KUWAIT" or "الكويت" => "KW",
            "QA" or "QAT" or "QATAR" or "قطر" => "QA",
            "BH" or "BHR" or "BAHRAIN" or "البحرين" => "BH",
            "OM" or "OMN" or "OMAN" or "عمان" or "عُمان" or "سلطنة عمان" => "OM",
            "JO" or "JOR" or "JORDAN" or "الأردن" or "الاردن" => "JO",
            "GLOBAL" or "US" or "USA" or "GB" or "UK" or "INTERNATIONAL" => "GLOBAL",
            _ => val.Length <= 8 ? val : null
        };
    }

    public static string? ResolveCountryCodeFromCurrency(string? currencyCode, string? currencySymbol = null)
    {
        var cur = currencyCode?.Trim().ToUpperInvariant();
        var mapped = cur switch
        {
            "EGP" => "EG",
            "SAR" => "SA",
            "AED" => "AE",
            "KWD" => "KW",
            "QAR" => "QA",
            "BHD" => "BH",
            "OMR" => "OM",
            "JOD" => "JO",
            "USD" => "GLOBAL",
            _ => null
        };
        if (mapped != null) return mapped;

        if (!string.IsNullOrWhiteSpace(currencySymbol))
        {
            var sym = currencySymbol.Trim();
            if (sym.Contains("ج.م") || sym.Contains("جنيه")) return "EG";
            if (sym.Contains("ر.س") || sym.Contains("ريال")) return "SA";
            if (sym.Contains("د.إ") || sym.Contains("درهم")) return "AE";
            if (sym.Contains("د.ك")) return "KW";
            if (sym.Contains("ر.ق")) return "QA";
            if (sym.Contains("د.ب")) return "BH";
            if (sym.Contains("ر.ع")) return "OM";
            if (sym.Contains("د.أ")) return "JO";
            if (sym.Contains("$")) return "GLOBAL";
        }

        return null;
    }

    public static string ResolveTenantCountry(StoreInfo? info)
    {
        if (info == null) return "EG";

        var keywords = info.SiteKeywords ?? string.Empty;
        var idx = keywords.IndexOf("||__COUNTRY__:", StringComparison.OrdinalIgnoreCase);
        if (idx >= 0)
        {
            var after = keywords.Substring(idx + "||__COUNTRY__:".Length);
            var token = after.Split(new[] { '|', ' ', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            var kwCountry = NormalizeCountryCode(token);
            if (kwCountry != null) return kwCountry;
        }

        var currencyCountry = ResolveCountryCodeFromCurrency(info.CurrencyCode, info.CurrencySymbol);
        return currencyCountry ?? "EG";
    }
}
