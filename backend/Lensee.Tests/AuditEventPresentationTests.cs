using Lensee.Host.Infrastructure;
using Lensee.Modules.Identity.Data;
using Xunit;

namespace Lensee.Tests;

public sealed class AuditEventPresentationTests
{
    [Theory]
    [InlineData("Login", "Signed in")]
    [InlineData("Logout", "Signed out")]
    public void AuthenticationEventsUseExplicitSessionLanguage(string action, string expectedPhrase)
    {
        var audit = new AuditLog
        {
            EntityType = "User",
            EntityId = Guid.NewGuid(),
            Action = action,
            ChangedFields = "{\"username\":\"operator\"}"
        };

        var presentation = AuditEventPresentation.From(audit);

        Assert.Equal($"{expectedPhrase} operator.", presentation.Summary);
    }

    [Fact]
    public void LegacySyntheticReplenishmentScheduleOperationIsPresentedAsSystemSetting()
    {
        var audit = new AuditLog
        {
            EntityType = "Operation",
            EntityId = Guid.NewGuid(),
            Action = "Updated",
            ChangedFields = """{"summary":"Updated operation OP-E59X-WCMM-5LHS-8XBR.","recordName":"operation OP-E59X-WCMM-5LHS-8XBR","changes":[{"field":"Enabled","after":"False"}]}"""
        };

        var presentation = AuditEventPresentation.From(audit);

        Assert.Equal("SystemSetting", presentation.EffectiveEntityType);
        Assert.Equal("Automatic replenishment schedule", presentation.RecordName);
        Assert.Equal("Disabled automatic replenishment schedule.", presentation.Summary);
    }

    [Fact]
    public void ResolvedOperationKeepsItsCanonicalReferenceAndEntityType()
    {
        var entityId = Guid.NewGuid();
        var syntheticReference = AuditEventPayload.FriendlyReference("Operation", entityId);
        var audit = new AuditLog
        {
            EntityType = "Operation",
            EntityId = entityId,
            Action = "Created",
            ChangedFields = $$"""{"recordName":"operation {{syntheticReference}}","changes":[{"field":"Enabled","after":"False"}]}"""
        };

        var presentation = AuditEventPresentation.From(audit, "OP-20270101123456-123");

        Assert.Equal("Operation", presentation.EffectiveEntityType);
        Assert.Contains("OP-20270101123456-123", presentation.RecordName);
    }

    [Fact]
    public void RequestPayloadWithoutEntityReferenceDoesNotFormatSyntheticGuid()
    {
        var payload = System.Text.Json.JsonSerializer.Serialize(AuditEventPayload.FromRequest(
            "Updated", "SystemSetting", Guid.NewGuid(), "{\"enabled\":false}", includeEntityReference: false));

        Assert.Contains("system setting", payload);
        Assert.DoesNotContain("OP-", payload);
        Assert.DoesNotContain("REF-", payload);
    }

    [Fact]
    public void LegacyExportUsesItsReportTypeEvenWhenExportLogResolves()
    {
        var audit = new AuditLog
        {
            EntityType = "Export",
            EntityId = Guid.NewGuid(),
            Action = "Created",
            ChangedFields = """{"summary":"Created report export REF-2345-6789-ABCD-EFGH.","recordName":"report export REF-2345-6789-ABCD-EFGH","changes":[{"field":"Report Type","after":"stock.csv"}]}"""
        };

        var presentation = AuditEventPresentation.From(audit, "stock.csv");

        Assert.Equal("stock.csv", presentation.RecordName);
        Assert.Equal("Exported stock.csv.", presentation.Summary);
    }
}
