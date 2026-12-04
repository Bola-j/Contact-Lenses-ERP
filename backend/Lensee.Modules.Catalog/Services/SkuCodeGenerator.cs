using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Lensee.Modules.Catalog.Data;

namespace Lensee.Modules.Catalog.Services;

public sealed class SkuCodeGenerator
{
    public string Generate(Product product, SkuCodeInput input)
    {
        var brandCode = IsSolution(product.ProductType) ? ToCategoryCode(product.Brand.Name) : ToBrandCode(product.Brand.Name);
        var categoryCode = ToCategoryCode(product.Category.Name);

        if (IsSolution(product.ProductType))
        {
            return JoinParts(brandCode, categoryCode, ToCode(input.Size, 8));
        }

        return JoinParts(
            brandCode,
            string.Equals(input.ColorName?.Trim(), "Plain", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(input.ColorName?.Trim(), "Blue Tint", StringComparison.OrdinalIgnoreCase)
                ? "BT"
                : ToCode(input.ColorName, int.MaxValue),
            FormatPower(input.PowerSign, input.PowerValue),
            ToCode(Regex.Replace(input.Size?.Trim() ?? "", @"\s*\d+\s*$", ""), int.MaxValue) + product.PiecesPerPack);
    }

    private static bool IsSolution(string productType) =>
        string.Equals(productType, CatalogValidation.Solution, StringComparison.OrdinalIgnoreCase);

    private static string ToCategoryCode(string? value)
    {
        var wordCode = ToWordInitials(value, 3);
        return wordCode.Length >= 2 ? wordCode : ToCode(value, 3);
    }

    private static string ToBrandCode(string? value)
    {
        if (string.Equals(value?.Trim(), "Orion", StringComparison.OrdinalIgnoreCase)) return "ORION";
        var wordCode = ToWordInitials(value, 3);
        return wordCode.Length >= 2 ? wordCode : ToCode(value, 3);
    }

    private static string ToWordInitials(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return "NA";
        }

        var parts = value
            .Split(new[] { ' ', '/', '-', '_' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(part => !string.Equals(part, "and", StringComparison.OrdinalIgnoreCase))
            .Where(part => !string.Equals(part, "of", StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (parts.Count <= 1)
        {
            return string.Empty;
        }

        return ToCode(string.Concat(parts.Select(part => part[0])), maxLength);
    }

    private static string ToCode(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return "NA";
        }

        var builder = new StringBuilder();
        foreach (var character in value.Normalize(NormalizationForm.FormD))
        {
            var category = CharUnicodeInfo.GetUnicodeCategory(character);
            if (category == UnicodeCategory.NonSpacingMark)
            {
                continue;
            }

            if (char.IsLetterOrDigit(character))
            {
                builder.Append(char.ToUpperInvariant(character));
            }
        }

        var code = builder.ToString();
        if (code.Length == 0)
        {
            return "NA";
        }

        return code.Length <= maxLength ? code : code[..maxLength];
    }

    private static string ToOptionalCode(string? value, int maxLength) =>
        string.IsNullOrWhiteSpace(value) ? string.Empty : ToCode(value, maxLength);

    private static string FormatPower(string? powerSign, decimal? powerValue)
    {
        var normalized = decimal.Round(powerValue ?? 0, 2).ToString("0.00", CultureInfo.InvariantCulture);
        return $"({(powerValue == 0 ? "" : powerSign)}{normalized})";
    }

    private static string ToOpenedExpiryDurationCode(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var parts = value.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length < 2 || !int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var amount))
        {
            return ToCode(value, 8);
        }

        var unit = parts[1].ToLowerInvariant();
        var prefix = unit switch
        {
            "day" or "days" => "D",
            "month" or "months" => "M",
            "year" or "years" => "Y",
            _ => string.Empty
        };

        return string.IsNullOrWhiteSpace(prefix)
            ? ToCode(value, 8)
            : $"{prefix}{amount:00}";
    }

    private static string ToOpenedExpiryRateCode(string? value) =>
        ToOptionalCode(value, 12);

    private static string JoinParts(params string[] parts) =>
        string.Join("-", parts.Where(part => !string.IsNullOrWhiteSpace(part)).Select(part => part.Trim('-')));
}

public sealed record SkuCodeInput(
    string? PowerSign,
    decimal? PowerValue,
    string? ColorName,
    string? Size);
