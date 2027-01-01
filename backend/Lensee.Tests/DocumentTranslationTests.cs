using Lensee.Modules.Reporting.Application;
using Xunit;

namespace Lensee.Tests;

public sealed class DocumentTranslationTests
{
    [Theory]
    [InlineData("Supplier product subtotal")]
    [InlineData("Allocated import cost")]
    [InlineData("Import cost total")]
    [InlineData("Landed cost total")]
    [InlineData("Cost unavailable")]
    public void SupplyCostLabelsHaveArabicTranslations(string label)
    {
        Assert.NotEqual(label, DocumentTranslations.Arabic(label));
    }

    [Theory]
    [InlineData("Return note", "إشعار مرتجع")]
    [InlineData("Online sale receipt", "إيصال بيع إلكتروني")]
    [InlineData("Retail sale receipt", "إيصال بيع قطاعي")]
    [InlineData("Return valuation and physical receipt evidence", "تقييم المرتجع وإثبات الاستلام الفعلي")]
    [InlineData("Sale and payment status receipt", "إيصال حالة البيع والسداد")]
    [InlineData("Official operation document", "مستند العملية الرسمي")]
    [InlineData("Collection receipt", "إيصال تحصيل")]
    [InlineData("Refund receipt", "إيصال استرداد")]
    [InlineData("Adjustment voucher", "سند تسوية مالية")]
    [InlineData("Reference", "المرجع")]
    [InlineData("External reference", "المرجع الخارجي")]
    [InlineData("Payment reference", "مرجع الدفع")]
    [InlineData("Allocations", "التوزيعات")]
    public void OperationDocumentLabelsHaveArabicTranslations(string label, string expected)
    {
        Assert.Equal(expected, DocumentTranslations.Arabic(label));
    }
}
