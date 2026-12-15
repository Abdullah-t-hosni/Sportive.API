using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Sportive.API.Data;
using Sportive.API.Models;

namespace Sportive.API.Utils;

/// <summary>
/// Normalizes customer phone inputs (including Arabic-Indic numerals and international/local formats)
/// and generates deterministic lookup candidates compatible with encrypted PhoneHash search.
/// </summary>
public static class PhoneNumberHelper
{
    private sealed record CountryPhoneRule(
        string CountryCode,
        string DialCode,
        string NameAr,
        string NameEn,
        bool HasTrunkZero,
        int ExpectedMobileLocalLen,
        int ExpectedMobileIntlLen,
        Regex NationalRegex,
        string LocalExample,
        string IntlExample);

    public sealed record PhoneValidationResult(bool IsValid, string Message, string CleanPhone);

    private static readonly IReadOnlyDictionary<string, string> CountryDialCodes =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["EG"] = "20",
            ["SA"] = "966",
            ["AE"] = "971",
            ["KW"] = "965",
            ["QA"] = "974",
            ["BH"] = "973",
            ["OM"] = "968",
            ["JO"] = "962",
        };

    // Ordered longest-first so prefix detection matches 3-digit GCC/Levant codes cleanly.
    private static readonly string[] SupportedDialCodes =
    {
        "966", "971", "965", "974", "973", "968", "962", "20"
    };

    private static readonly CountryPhoneRule[] CountryRules =
    {
        new("SA", "966", "السعودية", "Saudi Arabia", true, 10, 9,
            new Regex(@"^(?:5\d{8}|1[1-7]\d{7}|9200\d{5}|800\d{7})$", RegexOptions.Compiled),
            "0501234567", "+966501234567"),
        new("EG", "20", "مصر", "Egypt", true, 11, 10,
            new Regex(@"^1[0125]\d{8}$", RegexOptions.Compiled),
            "01012345678", "+201012345678"),
        new("AE", "971", "الإمارات", "UAE", true, 10, 9,
            new Regex(@"^(?:5\d{8}|[234679]\d{7})$", RegexOptions.Compiled),
            "0501234567", "+971501234567"),
        new("KW", "965", "الكويت", "Kuwait", false, 8, 8,
            new Regex(@"^(?:[2569]\d{7}|18\d{5})$", RegexOptions.Compiled),
            "99123456", "+96599123456"),
        new("QA", "974", "قطر", "Qatar", false, 8, 8,
            new Regex(@"^[34567]\d{7}$", RegexOptions.Compiled),
            "55123456", "+97455123456"),
        new("BH", "973", "البحرين", "Bahrain", false, 8, 8,
            new Regex(@"^[1367]\d{7}$", RegexOptions.Compiled),
            "39123456", "+97339123456"),
        new("OM", "968", "عُمان", "Oman", false, 8, 8,
            new Regex(@"^[279]\d{7}$", RegexOptions.Compiled),
            "92123456", "+96892123456"),
        new("JO", "962", "الأردن", "Jordan", true, 10, 9,
            new Regex(@"^(?:7[789]\d{7}|[2356]\d{7})$", RegexOptions.Compiled),
            "0791234567", "+962791234567"),
    };

    private static readonly Regex ValidPhonePattern =
        new(@"^\+?[0-9\s\-()]{6,25}$", RegexOptions.Compiled);

    /// <summary>
    /// Converts Arabic-Indic (٠-٩) and Persian (۰-۹) digits to ASCII '0'-'9', removes directional marks, and trims.
    /// Non-digit characters such as letters, '+', '-', '(', ')' are preserved.
    /// </summary>
    public static string NormalizeDigits(string? input)
    {
        if (string.IsNullOrWhiteSpace(input)) return string.Empty;

        var sb = new StringBuilder(input.Length);
        foreach (var ch in input)
        {
            if (ch >= '\u0660' && ch <= '\u0669')
            {
                sb.Append((char)('0' + (ch - '\u0660')));
            }
            else if (ch >= '\u06F0' && ch <= '\u06F9')
            {
                sb.Append((char)('0' + (ch - '\u06F0')));
            }
            else if (ch == '\u00A0')
            {
                sb.Append(' ');
            }
            else if (ch == '\u200E' || ch == '\u200F' ||
                     (ch >= '\u202A' && ch <= '\u202E') ||
                     (ch >= '\u2066' && ch <= '\u2069'))
            {
                continue;
            }
            else
            {
                sb.Append(ch);
            }
        }

        return sb.ToString().Trim();
    }

    /// <summary>
    /// Extracts only ASCII digits after normalizing Arabic-Indic and Persian numerals.
    /// </summary>
    public static string ExtractAsciiDigits(string? input)
    {
        var norm = NormalizeDigits(input);
        if (norm.Length == 0) return string.Empty;
        return new string(norm.Where(c => c >= '0' && c <= '9').ToArray());
    }

    /// <summary>
    /// Normalizes a phone number for clean storage while keeping leading '+' if present.
    /// </summary>
    public static string NormalizeForStorage(string? rawPhone)
    {
        var norm = NormalizeDigits(rawPhone);
        if (norm.Length == 0) return string.Empty;

        bool isPhoneLike = norm.All(c => (c >= '0' && c <= '9') || c == '+' || c == '-' || c == '(' || c == ')' || char.IsWhiteSpace(c));
        if (!isPhoneLike) return norm;

        var digits = ExtractAsciiDigits(norm);
        if (digits.Length == 0) return string.Empty;

        return norm.StartsWith('+') ? "+" + digits : digits;
    }

    /// <summary>
    /// Validates phone format and exact national digit counts per country (blocking missing/extra digits).
    /// </summary>
    public static PhoneValidationResult ValidatePhoneNumber(
        string? rawPhone,
        string? defaultCountryCode = null,
        bool required = false,
        string lang = "ar")
    {
        var norm = NormalizeDigits(rawPhone);
        bool isAr = !string.Equals(lang, "en", StringComparison.OrdinalIgnoreCase);

        if (norm.Length == 0)
        {
            if (required)
                return new PhoneValidationResult(false, isAr ? "يرجى إدخال رقم الهاتف" : "Please enter a phone number", string.Empty);
            return new PhoneValidationResult(true, string.Empty, string.Empty);
        }

        if (!ValidPhonePattern.IsMatch(norm))
        {
            return new PhoneValidationResult(false,
                isAr ? "يرجى إدخال رقم هاتف صحيح بالأرقام فقط" : "Please enter a valid numeric phone number",
                NormalizeForStorage(norm));
        }

        var digits = ExtractAsciiDigits(norm);
        if (digits.Length == 0 || digits.All(c => c == '0'))
        {
            return new PhoneValidationResult(false,
                isAr ? "يرجى إدخال رقم هاتف صحيح" : "Please enter a valid phone number",
                NormalizeForStorage(norm));
        }

        var cleanPhone = NormalizeForStorage(norm);
        bool hasPlus = norm.StartsWith('+');
        bool hasDoubleZero = digits.StartsWith("00", StringComparison.Ordinal);

        if (hasPlus || hasDoubleZero)
        {
            var intlBody = hasDoubleZero ? digits.Substring(2) : digits;
            if (intlBody.StartsWith('0'))
            {
                return new PhoneValidationResult(false,
                    isAr
                        ? "رقم الهاتف لا يمكن أن يبدأ بثلاثة أصفار (000) أو بصفر بعد +"
                        : "Phone number cannot start with 000 or +0",
                    cleanPhone);
            }

            var explicitRule = CountryRules.FirstOrDefault(r => intlBody.StartsWith(r.DialCode, StringComparison.Ordinal));
            if (explicitRule != null)
            {
                var afterDial = intlBody.Substring(explicitRule.DialCode.Length);
                return ValidateWithCountryRule(explicitRule, afterDial, isInternationalInput: true, cleanPhone, isAr);
            }

            if (hasDoubleZero && !hasPlus)
            {
                return new PhoneValidationResult(false,
                    isAr
                        ? "تم إدخال صفرين (00) في بداية الرقم: للرقم المحلي ابدأ بصفر واحد فقط، وللدولي خارج المنطقة استخدم + مع مفتاح الدولة"
                        : "Do not start local numbers with 00; use a single 0 for local numbers or + with country code for international numbers",
                    cleanPhone);
            }

            if (intlBody.StartsWith('1') && !Regex.IsMatch(intlBody, @"^1[2-9]\d{2}[2-9]\d{6}$"))
            {
                return new PhoneValidationResult(false,
                    isAr
                        ? "رقم أمريكا/كندا (+1) يجب أن يتكون من 11 رقماً (مثال: +14155552671)"
                        : "North America (+1) number must follow +1NXXNXXXXXX (11 digits total)",
                    cleanPhone);
            }

            if (intlBody.Length < 9 || intlBody.Length > 15)
            {
                return new PhoneValidationResult(false,
                    isAr
                        ? $"الرقم الدولي يجب أن يتكون من 9 إلى 15 رقماً بعد مفتاح الدولة (أدخلت {intlBody.Length} أرقام)"
                        : $"International number must have 9 to 15 digits after + (entered {intlBody.Length})",
                    cleanPhone);
            }

            return new PhoneValidationResult(true, string.Empty, cleanPhone);
        }

        // Unprefixed explicit dial code (e.g. 966501234567, 201099422002)
        if (!digits.StartsWith('0'))
        {
            var rawDialRule = CountryRules.FirstOrDefault(r =>
                digits.StartsWith(r.DialCode, StringComparison.Ordinal) &&
                digits.Length >= r.DialCode.Length + 7 &&
                (r.DialCode != "20" || digits.Length >= 11));
            if (rawDialRule != null)
            {
                var afterDial = digits.Substring(rawDialRule.DialCode.Length);
                return ValidateWithCountryRule(rawDialRule, afterDial, isInternationalInput: true, cleanPhone, isAr);
            }
        }

        var normalizedCountry = CountryPricingHelper.NormalizeCountryCode(defaultCountryCode);
        var tenantRule = normalizedCountry != null
            ? CountryRules.FirstOrDefault(r => string.Equals(r.CountryCode, normalizedCountry, StringComparison.OrdinalIgnoreCase))
            : null;

        if (tenantRule != null)
        {
            return ValidateLocalWithCountryRule(tenantRule, digits, cleanPhone, isAr);
        }

        if (digits.Length < 8 || digits.Length > 15)
        {
            return new PhoneValidationResult(false,
                isAr
                    ? $"رقم الهاتف غير مكتمل أو غير صحيح: أدخلت {digits.Length} أرقام والمطلوب 8 إلى 15 رقماً"
                    : $"Phone number must be 8 to 15 digits (entered {digits.Length})",
                cleanPhone);
        }

        return new PhoneValidationResult(true, string.Empty, cleanPhone);
    }

    private static PhoneValidationResult ValidateWithCountryRule(
        CountryPhoneRule rule,
        string afterDial,
        bool isInternationalInput,
        string cleanPhone,
        bool isAr)
    {
        if (afterDial.StartsWith('0'))
        {
            return new PhoneValidationResult(false,
                isAr
                    ? (rule.HasTrunkZero
                        ? $"لا تضع 0 بعد مفتاح الدولة (+{rule.DialCode}) لرقم {rule.NameAr}؛ اكتب {rule.ExpectedMobileIntlLen} أرقام مباشرة (مثال: {rule.IntlExample})"
                        : $"رقم {rule.NameAr} لا يبدأ بصفر بعد +{rule.DialCode} ويجب أن يتكون من {rule.ExpectedMobileIntlLen} أرقام (مثال: {rule.IntlExample})")
                    : $"Do not include leading 0 after +{rule.DialCode} for {rule.NameEn}; enter {rule.ExpectedMobileIntlLen} digits (e.g. {rule.IntlExample})",
                cleanPhone);
        }

        if (!rule.NationalRegex.IsMatch(afterDial))
        {
            var hint = string.Equals(rule.CountryCode, "EG", StringComparison.OrdinalIgnoreCase)
                ? (isAr ? "ويبدأ بـ 10/11/12/15 " : "starting with 10/11/12/15 ")
                : string.Empty;
            return new PhoneValidationResult(false,
                isAr
                    ? $"رقم {rule.NameAr} بعد +{rule.DialCode} غير مكتمل أو غير صحيح {hint}(أدخلت {afterDial.Length} أرقام، والمطلوب {rule.ExpectedMobileIntlLen} أرقام — مثال: {rule.IntlExample})"
                    : $"Invalid {rule.NameEn} number after +{rule.DialCode}: entered {afterDial.Length} digits, expected {rule.ExpectedMobileIntlLen} {hint}(e.g. {rule.IntlExample})",
                cleanPhone);
        }

        return new PhoneValidationResult(true, string.Empty, cleanPhone);
    }

    private static PhoneValidationResult ValidateLocalWithCountryRule(
        CountryPhoneRule rule,
        string digits,
        string cleanPhone,
        bool isAr)
    {
        if (rule.HasTrunkZero)
        {
            if (!digits.StartsWith('0'))
            {
                return new PhoneValidationResult(false,
                    isAr
                        ? $"رقم {rule.NameAr} المحلي يجب أن يبدأ بـ 0 ويتكون من {rule.ExpectedMobileLocalLen} أرقام (مثال: {rule.LocalExample}) أو بمفتاح الدولة ({rule.IntlExample})"
                        : $"Local {rule.NameEn} number must start with 0 and have {rule.ExpectedMobileLocalLen} digits (e.g. {rule.LocalExample}) or country code ({rule.IntlExample})",
                    cleanPhone);
            }

            var withoutZero = digits.Substring(1);
            if (!rule.NationalRegex.IsMatch(withoutZero))
            {
                var egPrefixHint = string.Equals(rule.CountryCode, "EG", StringComparison.OrdinalIgnoreCase)
                    ? (isAr ? "ويبدأ بـ 010 أو 011 أو 012 أو 015 " : "starting with 010/011/012/015 ")
                    : string.Empty;
                return new PhoneValidationResult(false,
                    isAr
                        ? $"رقم {rule.NameAr} يجب أن يتكون من {rule.ExpectedMobileLocalLen} أرقام صحيحة {egPrefixHint}(أدخلت {digits.Length} أرقام — مثال: {rule.LocalExample})"
                        : $"Invalid {rule.NameEn} number: entered {digits.Length} digits, expected {rule.ExpectedMobileLocalLen} {egPrefixHint}(e.g. {rule.LocalExample})",
                    cleanPhone);
            }

            return new PhoneValidationResult(true, string.Empty, cleanPhone);
        }

        if (digits.StartsWith('0'))
        {
            return new PhoneValidationResult(false,
                isAr
                    ? $"رقم {rule.NameAr} لا يبدأ بـ 0 ويتكون من {rule.ExpectedMobileLocalLen} أرقام (مثال: {rule.LocalExample})"
                    : $"{rule.NameEn} number should not start with 0 and must be {rule.ExpectedMobileLocalLen} digits (e.g. {rule.LocalExample})",
                cleanPhone);
        }

        if (!rule.NationalRegex.IsMatch(digits))
        {
            return new PhoneValidationResult(false,
                isAr
                    ? $"رقم {rule.NameAr} يجب أن يتكون من {rule.ExpectedMobileLocalLen} أرقام صحيحة (أدخلت {digits.Length} أرقام — مثال: {rule.LocalExample})"
                    : $"Invalid {rule.NameEn} number: entered {digits.Length} digits, expected {rule.ExpectedMobileLocalLen} (e.g. {rule.LocalExample})",
                cleanPhone);
        }

        return new PhoneValidationResult(true, string.Empty, cleanPhone);
    }

    /// <summary>
    /// Validates optional/entered phone string after normalizing Arabic-Indic numerals.
    /// </summary>
    public static bool IsValidPhoneNumber(string? rawPhone)
        => ValidatePhoneNumber(rawPhone, defaultCountryCode: null, required: false).IsValid;

    /// <summary>
    /// Produces a safe local-part for synthetic fallback customer emails.
    /// </summary>
    public static string SanitizeEmailLocalPart(string? rawPhone)
    {
        var norm = NormalizeForStorage(rawPhone);
        if (norm.Length == 0) return "customer";

        var sb = new StringBuilder(norm.Length);
        foreach (var ch in norm)
        {
            if ((ch >= '0' && ch <= '9') ||
                (ch >= 'a' && ch <= 'z') ||
                (ch >= 'A' && ch <= 'Z') ||
                ch == '.' || ch == '_' || ch == '-' || ch == '+')
            {
                sb.Append(ch);
            }
        }

        return sb.Length > 0 ? sb.ToString() : "customer";
    }

    public static string? GetDialCode(string? countryCode)
    {
        var normalized = CountryPricingHelper.NormalizeCountryCode(countryCode);
        if (normalized == null) return null;
        return CountryDialCodes.TryGetValue(normalized, out var dial) ? dial : null;
    }

    public static async Task<string> ResolveTenantCountryAsync(AppDbContext db)
    {
        var storeInfo = await db.StoreInfo
            .AsNoTracking()
            .Select(s => new StoreInfo
            {
                CurrencyCode = s.CurrencyCode,
                CurrencySymbol = s.CurrencySymbol,
                SiteKeywords = s.SiteKeywords
            })
            .FirstOrDefaultAsync();
        return CountryPricingHelper.ResolveTenantCountry(storeInfo);
    }

    /// <summary>
    /// Builds candidate phone strings for customer/order search (supports local/international formats across all countries).
    /// </summary>
    public static IReadOnlyList<string> BuildSearchVariants(string? rawPhone, string? defaultCountryCode = null)
        => BuildVariants(rawPhone, defaultCountryCode, isSearchMode: true);

    /// <summary>
    /// Builds candidate phone strings for uniqueness checks (avoids false cross-country local collisions).
    /// </summary>
    public static IReadOnlyList<string> BuildDuplicateVariants(string? rawPhone, string? defaultCountryCode = null)
        => BuildVariants(rawPhone, defaultCountryCode, isSearchMode: false);

    public static List<string> ComputeLookupHashes(
        EncryptionHelper? helper,
        string? rawPhone,
        string? defaultCountryCode = null,
        bool forDuplicateCheck = false)
    {
        if (helper == null || string.IsNullOrWhiteSpace(rawPhone))
            return new List<string>();

        var variants = forDuplicateCheck
            ? BuildDuplicateVariants(rawPhone, defaultCountryCode)
            : BuildSearchVariants(rawPhone, defaultCountryCode);

        return variants
            .Select(helper.ComputeSearchHash)
            .Where(h => !string.IsNullOrEmpty(h))
            .Distinct()
            .ToList();
    }

    private static IReadOnlyList<string> BuildVariants(string? rawPhone, string? defaultCountryCode, bool isSearchMode)
    {
        if (string.IsNullOrWhiteSpace(rawPhone))
            return Array.Empty<string>();

        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var rawTrimmed = rawPhone.Trim();
        var norm = NormalizeDigits(rawTrimmed);

        if (rawTrimmed.Length > 0) result.Add(rawTrimmed.ToLowerInvariant());
        if (norm.Length > 0) result.Add(norm.ToLowerInvariant());

        var digitsOnly = ExtractAsciiDigits(norm);
        if (digitsOnly.Length == 0 || norm.Contains('@') || norm.Any(char.IsLetter))
            return result.ToList();

        result.Add(digitsOnly);

        if (digitsOnly.Length < 5)
            return result.ToList();

        bool hasPlus = norm.StartsWith('+');
        bool hasDoubleZero = digitsOnly.StartsWith("00", StringComparison.Ordinal) && digitsOnly.Length > 4;
        var tenantDial = GetDialCode(defaultCountryCode);

        if (hasPlus || hasDoubleZero)
        {
            var intlBody = hasDoubleZero ? digitsOnly.Substring(2) : digitsOnly;
            AddInternationalPair(result, intlBody);

            if (TryStripDialCode(intlBody, out var dialCode, out var national))
            {
                bool allowLocalExpansion = isSearchMode || tenantDial == null || string.Equals(dialCode, tenantDial, StringComparison.Ordinal);
                AddNationalAndDialVariants(result, dialCode, national, allowLocalExpansion);
            }

            return result.ToList();
        }

        if (TryStripDialCode(digitsOnly, out var detectedDial, out var detectedNational))
        {
            AddInternationalPair(result, digitsOnly);
            bool allowLocalExpansion = isSearchMode || tenantDial == null || string.Equals(detectedDial, tenantDial, StringComparison.Ordinal);
            AddNationalAndDialVariants(result, detectedDial, detectedNational, allowLocalExpansion);
            return result.ToList();
        }

        result.Add("+" + digitsOnly);

        var nationalNoZero = digitsOnly.TrimStart('0');
        if (nationalNoZero.Length >= 6)
        {
            result.Add(nationalNoZero);
            var localWithZero = "0" + nationalNoZero;
            result.Add(localWithZero);

            if (tenantDial != null)
            {
                AddDialExpandedVariants(result, tenantDial, nationalNoZero, localWithZero);
            }
            else if (isSearchMode)
            {
                foreach (var dial in SupportedDialCodes)
                {
                    AddDialExpandedVariants(result, dial, nationalNoZero, localWithZero);
                }
            }
        }

        return result.ToList();
    }

    private static bool TryStripDialCode(string digits, out string dialCode, out string national)
    {
        foreach (var code in SupportedDialCodes)
        {
            if (digits.StartsWith(code, StringComparison.Ordinal))
            {
                var rest = digits.Substring(code.Length);
                if (rest.Length >= 7)
                {
                    dialCode = code;
                    national = rest;
                    return true;
                }
            }
        }

        dialCode = string.Empty;
        national = string.Empty;
        return false;
    }

    private static void AddInternationalPair(HashSet<string> result, string intlBody)
    {
        if (string.IsNullOrEmpty(intlBody)) return;
        result.Add(intlBody);
        result.Add("+" + intlBody);
        result.Add("00" + intlBody);
    }

    private static void AddNationalAndDialVariants(HashSet<string> result, string dialCode, string national, bool includeLocal)
    {
        var noZero = national.TrimStart('0');
        if (noZero.Length < 6) return;

        var withZero = "0" + noZero;

        AddDialExpandedVariants(result, dialCode, noZero, withZero);

        if (includeLocal)
        {
            result.Add(noZero);
            result.Add(withZero);
        }
    }

    private static void AddDialExpandedVariants(HashSet<string> result, string dialCode, string nationalNoZero, string localWithZero)
    {
        var intl = dialCode + nationalNoZero;
        result.Add(intl);
        result.Add("+" + intl);
        result.Add("00" + intl);

        var intlWithZero = dialCode + localWithZero;
        result.Add(intlWithZero);
        result.Add("+" + intlWithZero);
    }

    public static IReadOnlyList<string> BuildPartialPhonePatterns(
        string? query,
        string? defaultCountryCode = null,
        int minDigits = 2)
    {
        if (string.IsNullOrWhiteSpace(query))
            return Array.Empty<string>();

        var norm = NormalizeDigits(query);
        if (norm.Length == 0 || norm.Contains('@') || norm.Any(char.IsLetter))
            return Array.Empty<string>();

        var digits = ExtractAsciiDigits(norm);
        if (digits.Length < minDigits)
            return Array.Empty<string>();

        var patterns = new HashSet<string>(StringComparer.Ordinal) { digits };

        var working = digits;
        if (working.StartsWith("00", StringComparison.Ordinal) && working.Length - 2 >= minDigits)
        {
            working = working.Substring(2);
            patterns.Add(working);
        }

        foreach (var dial in SupportedDialCodes)
        {
            if (working.StartsWith(dial, StringComparison.Ordinal) && working.Length - dial.Length >= minDigits)
            {
                var afterDial = working.Substring(dial.Length);
                patterns.Add(afterDial);
                var afterDialNoZero = afterDial.TrimStart('0');
                if (afterDialNoZero.Length >= minDigits)
                    patterns.Add(afterDialNoZero);
                break;
            }
        }

        var tenantDial = GetDialCode(defaultCountryCode);
        if (!string.IsNullOrEmpty(tenantDial) &&
            working.StartsWith(tenantDial, StringComparison.Ordinal) &&
            working.Length - tenantDial.Length >= minDigits)
        {
            var afterTenantDial = working.Substring(tenantDial.Length);
            patterns.Add(afterTenantDial);
            var afterTenantNoZero = afterTenantDial.TrimStart('0');
            if (afterTenantNoZero.Length >= minDigits)
                patterns.Add(afterTenantNoZero);
        }

        var noZero = digits.TrimStart('0');
        if (noZero.Length >= minDigits)
        {
            patterns.Add(noZero);
        }

        return patterns.ToList();
    }

    public static int MatchPartialPhone(string? decryptedPhone, IReadOnlyList<string> patterns)
    {
        if (string.IsNullOrWhiteSpace(decryptedPhone) || patterns.Count == 0)
            return 0;

        var phoneDigits = ExtractAsciiDigits(decryptedPhone);
        if (phoneDigits.Length == 0)
            return 0;

        var phoneNoZero = phoneDigits.TrimStart('0');

        string? phoneNational = null;
        var intlCandidate = phoneDigits.StartsWith("00", StringComparison.Ordinal) && phoneDigits.Length > 4
            ? phoneDigits.Substring(2)
            : phoneDigits;
        foreach (var dial in SupportedDialCodes)
        {
            if (intlCandidate.StartsWith(dial, StringComparison.Ordinal) && intlCandidate.Length - dial.Length >= 6)
            {
                phoneNational = intlCandidate.Substring(dial.Length).TrimStart('0');
                break;
            }
        }

        for (int i = 0; i < patterns.Count; i++)
        {
            var p = patterns[i];
            if (phoneDigits.StartsWith(p, StringComparison.Ordinal) ||
                phoneNoZero.StartsWith(p, StringComparison.Ordinal) ||
                (phoneNational != null && phoneNational.StartsWith(p, StringComparison.Ordinal)))
            {
                return 2;
            }
        }

        for (int i = 0; i < patterns.Count; i++)
        {
            if (phoneDigits.Contains(patterns[i], StringComparison.Ordinal))
            {
                return 1;
            }
        }

        return 0;
    }

    public static async Task<List<int>> FindMatchingCustomerIdsByPartialPhoneAsync(
        IQueryable<Customer> customerQuery,
        EncryptionHelper? encryptionHelper,
        string? search,
        string? tenantCountry = null,
        int minDigits = 2,
        int maxMatches = 500)
    {
        var partialPatterns = BuildPartialPhonePatterns(search, tenantCountry, minDigits);
        if (partialPatterns.Count == 0)
            return new List<int>();

        var phoneCandidates = await customerQuery
            .Where(c => (c.PhoneEncrypted != null && c.PhoneEncrypted != "") || (c.SecondaryPhone != null && c.SecondaryPhone != ""))
            .OrderByDescending(c => c.CreatedAt)
            .Select(c => new { c.Id, c.PhoneEncrypted, c.SecondaryPhone })
            .ToListAsync();

        var prefixMatches = new List<int>();
        var containsMatches = new List<int>();

        foreach (var cand in phoneCandidates)
        {
            var decryptedPhone = !string.IsNullOrEmpty(cand.PhoneEncrypted)
                ? (encryptionHelper != null ? encryptionHelper.Decrypt(cand.PhoneEncrypted) : cand.PhoneEncrypted)
                : null;

            var score = Math.Max(
                MatchPartialPhone(decryptedPhone, partialPatterns),
                MatchPartialPhone(cand.SecondaryPhone, partialPatterns));

            if (score == 2)
            {
                prefixMatches.Add(cand.Id);
                if (prefixMatches.Count >= maxMatches) break;
            }
            else if (score == 1 && containsMatches.Count < maxMatches)
            {
                containsMatches.Add(cand.Id);
            }
        }

        if (prefixMatches.Count >= maxMatches)
            return prefixMatches;

        if (containsMatches.Count == 0)
            return prefixMatches;

        return prefixMatches.Concat(containsMatches).Take(maxMatches).ToList();
    }

    /// <summary>
    /// Formats a phone number into clean E.164 digits without '+' or '00' for WhatsApp wa.me links and gateways.
    /// </summary>
    public static string FormatWhatsAppPhone(string? phone, string? defaultCountryCode = null)
    {
        if (string.IsNullOrWhiteSpace(phone)) return string.Empty;

        var norm = NormalizeDigits(phone).Trim();
        if (string.IsNullOrEmpty(norm)) return string.Empty;

        bool hasPlus = norm.StartsWith('+');
        var digits = ExtractAsciiDigits(norm);
        if (digits.Length == 0 || digits.All(c => c == '0')) return string.Empty;

        var normalizedCountry = CountryPricingHelper.NormalizeCountryCode(defaultCountryCode);
        var tenantRule = normalizedCountry != null
            ? CountryRules.FirstOrDefault(r => string.Equals(r.CountryCode, normalizedCountry, StringComparison.OrdinalIgnoreCase))
            : null;

        if (digits.StartsWith("00", StringComparison.Ordinal))
        {
            var afterDoubleZero = digits.Substring(2);
            if (afterDoubleZero.StartsWith('0'))
            {
                digits = "0" + afterDoubleZero.TrimStart('0');
            }
            else
            {
                var explicitRule = CountryRules.FirstOrDefault(r => afterDoubleZero.StartsWith(r.DialCode, StringComparison.Ordinal));
                if (explicitRule != null)
                {
                    var cleanNational = afterDoubleZero.Substring(explicitRule.DialCode.Length).TrimStart('0');
                    if (cleanNational.Length >= 6)
                    {
                        return explicitRule.DialCode + cleanNational;
                    }
                }

                if (Regex.IsMatch(afterDoubleZero, @"^1[0125]\d{8}$"))
                {
                    return "20" + afterDoubleZero;
                }

                if (tenantRule != null && tenantRule.HasTrunkZero && tenantRule.NationalRegex.IsMatch(afterDoubleZero))
                {
                    return tenantRule.DialCode + afterDoubleZero;
                }

                return afterDoubleZero;
            }
        }

        if (hasPlus && !digits.StartsWith('0'))
        {
            var explicitRule = CountryRules.FirstOrDefault(r => digits.StartsWith(r.DialCode, StringComparison.Ordinal));
            if (explicitRule != null)
            {
                var cleanNational = digits.Substring(explicitRule.DialCode.Length).TrimStart('0');
                if (cleanNational.Length >= 6)
                {
                    return explicitRule.DialCode + cleanNational;
                }
            }
            return digits;
        }

        if (!digits.StartsWith('0'))
        {
            var rawDialRule = CountryRules.FirstOrDefault(r =>
                digits.StartsWith(r.DialCode, StringComparison.Ordinal) &&
                digits.Length >= r.DialCode.Length + 7 &&
                (r.DialCode != "20" || digits.Length >= 11));
            if (rawDialRule != null)
            {
                var cleanNational = digits.Substring(rawDialRule.DialCode.Length).TrimStart('0');
                if (cleanNational.Length >= 6)
                {
                    return rawDialRule.DialCode + cleanNational;
                }
            }
        }

        if (digits.Length == 11 && Regex.IsMatch(digits, @"^01[0125]\d{8}$"))
        {
            return "2" + digits;
        }

        if (tenantRule != null)
        {
            if (digits.StartsWith('0'))
            {
                var withoutZero = digits.TrimStart('0');
                if (withoutZero.Length >= 7)
                {
                    return tenantRule.DialCode + withoutZero;
                }
            }
            else if (digits.Length >= 7 && digits.Length <= 10)
            {
                return tenantRule.DialCode + digits;
            }
        }

        if (tenantRule == null && Regex.IsMatch(digits, @"^1[0125]\d{8}$"))
        {
            return "20" + digits;
        }

        return digits;
    }

    /// <summary>
    /// Resolves the preferred WhatsApp phone number for a customer,
    /// prioritizing SecondaryPhone (dedicated WhatsApp / secondary number) over primary Phone.
    /// </summary>
    public static string ResolveCustomerWhatsAppPhone(string? primaryPhone, string? secondaryPhone, string? defaultCountryCode = null)
    {
        if (!string.IsNullOrWhiteSpace(secondaryPhone) &&
            !string.IsNullOrEmpty(FormatWhatsAppPhone(secondaryPhone, defaultCountryCode)))
        {
            return secondaryPhone.Trim();
        }

        return string.IsNullOrWhiteSpace(primaryPhone) ? string.Empty : primaryPhone.Trim();
    }
}
