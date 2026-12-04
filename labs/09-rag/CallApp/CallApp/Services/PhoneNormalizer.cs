using System.Text;

namespace CallApp.Services;

public static class PhoneNormalizer
{
    private const string DefaultCountryCode = "48";

    /// <summary>
    /// Normalizuje różne zapisy numerów telefonów (np. "000-000-101", "0048000000102",
    /// "+48 (000) 000 102", "48000000201", "+48000000201") do kanonicznego formatu "+48XXXXXXXXX".
    /// </summary>
    public static string Normalize(string rawPhone)
    {
        if (string.IsNullOrWhiteSpace(rawPhone))
        {
            return string.Empty;
        }

        var trimmed = rawPhone.Trim();
        var hasLeadingPlus = trimmed.StartsWith('+');

        var digitsBuilder = new StringBuilder(trimmed.Length);
        foreach (var ch in trimmed)
        {
            if (char.IsAsciiDigit(ch))
            {
                digitsBuilder.Append(ch);
            }
        }

        var digits = digitsBuilder.ToString();
        if (digits.Length == 0)
        {
            return string.Empty;
        }

        // Prefiks międzynarodowy 0048 + 9 cyfr (np. 0048000000102)
        if (digits.StartsWith($"00{DefaultCountryCode}", StringComparison.Ordinal) && digits.Length == 13)
        {
            return $"+{digits[2..]}";
        }

        // Prefiks kraju 48 + 9 cyfr (np. +48 000 000 101, 48000000201, +48 (000) 000 102)
        if (digits.StartsWith(DefaultCountryCode, StringComparison.Ordinal) && digits.Length == 11)
        {
            return $"+{digits}";
        }

        // Lokalny numer 9-cyfrowy (np. 000-000-101, 000 000 301, 000000999)
        if (digits.Length == 9)
        {
            return $"+{DefaultCountryCode}{digits}";
        }

        // Inny numer międzynarodowy z prefiksem 00
        if (digits.StartsWith("00", StringComparison.Ordinal) && digits.Length > 2)
        {
            return $"+{digits[2..]}";
        }

        return hasLeadingPlus ? $"+{digits}" : digits;
    }
}
