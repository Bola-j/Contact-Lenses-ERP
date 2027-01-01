using Lensee.Modules.Reporting.Application.Models;

namespace Lensee.Modules.Reporting.Application;

public sealed record ReportDescriptor(
    string Key,
    DocumentTemplateKind Template,
    IReadOnlySet<ExportFormat> Formats,
    IReadOnlySet<DocumentLanguage> Languages,
    IReadOnlyList<string> Filters,
    string AuthorizationPolicy,
    bool LocationScoped,
    bool IsDocument = false)
{
    public IReadOnlySet<ReportItemGroupingLevel> GroupingLevels { get; init; } = new HashSet<ReportItemGroupingLevel>();
}

public interface IReportCatalog
{
    IReadOnlyList<ReportDescriptor> All { get; }

    bool TryGet(string key, out ReportDescriptor descriptor);
}

public sealed class ReportCatalog : IReportCatalog
{
    private static readonly IReadOnlySet<DocumentLanguage> AllLanguages =
        new HashSet<DocumentLanguage>(Enum.GetValues<DocumentLanguage>());

    private static readonly ExportFormat[] AnalyticalFormats = [ExportFormat.Pdf, ExportFormat.Excel, ExportFormat.Csv];

    public IReadOnlyList<ReportDescriptor> All { get; } =
    [
        Report("financial-summary", DocumentTemplateKind.Analytical, [ExportFormat.Pdf, ExportFormat.Excel], authorizationPolicy: "reports.executive.read"),
        Report("stock", DocumentTemplateKind.Analytical, AnalyticalFormats, ["locationId"], locationScoped: true, itemGrouping: true),
        Report("operations", DocumentTemplateKind.Analytical, AnalyticalFormats, ["from", "to", "operationType"], itemGrouping: true),
        Report("payments", DocumentTemplateKind.Analytical, AnalyticalFormats),
        Report("supply", DocumentTemplateKind.Analytical, AnalyticalFormats, ["from", "to", "status"], itemGrouping: true),
        Report("merchant-balances", DocumentTemplateKind.Analytical, AnalyticalFormats),
        Report("merchant-expiry-recalls", DocumentTemplateKind.Analytical, AnalyticalFormats, itemGrouping: true),
        Document("operation-bill", DocumentTemplateKind.Transactional, [ExportFormat.Pdf, ExportFormat.Excel], itemGrouping: true),
        Document("payment-receipt", DocumentTemplateKind.Transactional, [ExportFormat.Pdf]),
        Document("cash-receipt", DocumentTemplateKind.Transactional, [ExportFormat.Pdf]),
        Document("supply-landed-cost", DocumentTemplateKind.Analytical, [ExportFormat.Pdf, ExportFormat.Excel], itemGrouping: true),
        Document("merchant-statement", DocumentTemplateKind.Analytical, [ExportFormat.Pdf, ExportFormat.Excel]),
        Document("stocktake-summary", DocumentTemplateKind.Operational, [ExportFormat.Pdf, ExportFormat.Excel], itemGrouping: true)
    ];

    public bool TryGet(string key, out ReportDescriptor descriptor)
    {
        descriptor = All.FirstOrDefault(item => string.Equals(item.Key, key, StringComparison.OrdinalIgnoreCase))!;
        return descriptor is not null;
    }

    private static ReportDescriptor Report(
        string key,
        DocumentTemplateKind template,
        IReadOnlyList<ExportFormat> formats,
        IReadOnlyList<string>? filters = null,
        bool locationScoped = false,
        string authorizationPolicy = "reports.read",
        bool itemGrouping = false) =>
        new(key, template, new HashSet<ExportFormat>(formats), AllLanguages, filters ?? [], authorizationPolicy, locationScoped, false)
        {
            GroupingLevels = itemGrouping ? AllGroupingLevels : new HashSet<ReportItemGroupingLevel>()
        };

    private static ReportDescriptor Document(
        string key,
        DocumentTemplateKind template,
        IReadOnlyList<ExportFormat> formats,
        bool itemGrouping = false) =>
        new(key, template, new HashSet<ExportFormat>(formats), AllLanguages, [], "reports.read", false, true)
        {
            GroupingLevels = itemGrouping ? AllGroupingLevels : new HashSet<ReportItemGroupingLevel>()
        };

    private static readonly IReadOnlySet<ReportItemGroupingLevel> AllGroupingLevels =
        new HashSet<ReportItemGroupingLevel>(Enum.GetValues<ReportItemGroupingLevel>());
}
