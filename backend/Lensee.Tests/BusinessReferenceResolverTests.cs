using Lensee.Host.Infrastructure;
using Lensee.Modules.CRM.Data;
using Lensee.Modules.Finance.Data;
using Lensee.Modules.Notifications.Data;
using Lensee.Modules.Operations.Data;
using Lensee.Modules.Payments.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lensee.Tests;

public sealed class BusinessReferenceResolverTests
{
    [Fact]
    public void TryDecodeFriendlyReferenceSuffix_RoundTripsAuditFriendlyReference()
    {
        var id = Guid.Parse("11223344-5566-7788-99aa-bbccddeeff00");
        var token = AuditEventPayload.FriendlyReference("Operation", id);

        var ok = BusinessReferenceResolver.TryDecodeFriendlyReferenceSuffix(token, out var prefix, out var suffix20);

        Assert.True(ok);
        Assert.Equal("OP", prefix);
        Assert.Equal(id.ToString("N")[12..], suffix20);
    }

    [Fact]
    public async Task RewriteSyntheticTokensAsync_ReplacesLegacyBase32TokensWithCanonicalCodes()
    {
        var services = new ServiceCollection();
        var dbSuffix = Guid.NewGuid().ToString("N");
        services.AddDbContext<OperationsDbContext>(o => o.UseInMemoryDatabase($"ops-{dbSuffix}"));
        services.AddDbContext<PaymentsDbContext>(o => o.UseInMemoryDatabase($"pay-{dbSuffix}"));
        services.AddScoped<BusinessReferenceResolver>();

        await using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        var opsDb = scope.ServiceProvider.GetRequiredService<OperationsDbContext>();
        var payDb = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
        var resolver = scope.ServiceProvider.GetRequiredService<BusinessReferenceResolver>();

        var opId = Guid.NewGuid();
        opsDb.OperationLogs.Add(new OperationLog
        {
            Id = opId,
            OperationNumber = "OP-20261230143000-900",
            OperationType = "Sale",
            Status = "Confirmed",
            CreatedBy = Guid.NewGuid(),
            CreatedAt = DateTime.UtcNow
        });
        await opsDb.SaveChangesAsync();

        var payId = Guid.NewGuid();
        payDb.MainPaymentLogs.Add(new MainPaymentLog
        {
            Id = payId,
            OperationId = opId,
            PaymentMethod = "Cash",
            Status = "Completed",
            TotalAmount = 520m,
            Reference = "PAY-000000000042"
        });
        await payDb.SaveChangesAsync();

        var legacyOpToken = AuditEventPayload.FriendlyReference("Operation", opId);
        var legacyPayToken = AuditEventPayload.FriendlyReference("Payment", payId);
        var input = $"Approved payment {legacyPayToken}. Linked operation: {legacyOpToken}";

        var rewritten = await resolver.RewriteSyntheticTokensAsync(input);

        Assert.Equal("Approved payment PAY-000000000042. Linked operation: OP-20261230143000-900", rewritten);
    }

    [Fact]
    public async Task InMemoryDbContexts_AssignCanonicalSequentialAndTimestampReferences()
    {
        var dbSuffix = Guid.NewGuid().ToString("N");

        await using var priorCrmDb = new CrmDbContext(new DbContextOptionsBuilder<CrmDbContext>().UseInMemoryDatabase($"crm-prior-{dbSuffix}").Options);
        priorCrmDb.Merchants.Add(new Merchant { Id = Guid.NewGuid(), BusinessName = "Prior Optics", ContactPersonName = "Prior", BusinessType = "Retail", Status = "Active", PhoneNumbers = [], CreatedAt = DateTime.UtcNow });
        priorCrmDb.Representatives.Add(new Representative { Id = Guid.NewGuid(), Name = "Prior Rep", Type = "Sales", Status = "Active", PhoneNumbers = [] });
        await priorCrmDb.SaveChangesAsync();

        var crmOptions = new DbContextOptionsBuilder<CrmDbContext>().UseInMemoryDatabase($"crm-{dbSuffix}").Options;
        await using var crmDb = new CrmDbContext(crmOptions);
        var merchant = new Merchant { Id = Guid.NewGuid(), BusinessName = "Optics Co", ContactPersonName = "Owner", BusinessType = "Retail", Status = "Active", PhoneNumbers = [], CreatedAt = DateTime.UtcNow };
        var rep = new Representative { Id = Guid.NewGuid(), Name = "Ali", Type = "Sales", Status = "Active", PhoneNumbers = [] };
        crmDb.Merchants.Add(merchant);
        crmDb.Representatives.Add(rep);
        await crmDb.SaveChangesAsync();

        Assert.Equal("MER-000000000001", merchant.Reference);
        Assert.Equal("REP-000000000001", rep.Reference);

        await using var secondCrmDb = new CrmDbContext(crmOptions);
        var secondMerchant = new Merchant { Id = Guid.NewGuid(), BusinessName = "Second Optics", ContactPersonName = "Owner 2", BusinessType = "Retail", Status = "Active", PhoneNumbers = [], CreatedAt = DateTime.UtcNow };
        var secondRep = new Representative { Id = Guid.NewGuid(), Name = "Sara", Type = "Sales", Status = "Active", PhoneNumbers = [] };
        secondCrmDb.Merchants.Add(secondMerchant);
        secondCrmDb.Representatives.Add(secondRep);
        await secondCrmDb.SaveChangesAsync();

        Assert.Equal("MER-000000000002", secondMerchant.Reference);
        Assert.Equal("REP-000000000002", secondRep.Reference);

        await using var opsDb = new OperationsDbContext(new DbContextOptionsBuilder<OperationsDbContext>().UseInMemoryDatabase($"ops2-{dbSuffix}").Options);
        var session = new StocktakeSession { Id = Guid.NewGuid(), LocationId = Guid.NewGuid(), PerformedBy = Guid.NewGuid(), Purpose = "CycleCount", Status = "Draft", CreatedAt = new DateTime(2026, 12, 31, 1, 2, 3, DateTimeKind.Utc) };
        var recall = new MerchantExpiryRecall { Id = Guid.NewGuid(), MerchantId = merchant.Id, SkuId = Guid.NewGuid(), ExpiryDate = new DateOnly(2027, 1, 1), Status = "Active", CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
        opsDb.StocktakeSessions.Add(session);
        opsDb.MerchantExpiryRecalls.Add(recall);
        await opsDb.SaveChangesAsync();

        Assert.StartsWith("STK-20261231010203-", session.SessionNumber);
        Assert.Equal("MRC-000000000001", recall.Reference);

        await using var notifDb = new NotificationsDbContext(new DbContextOptionsBuilder<NotificationsDbContext>().UseInMemoryDatabase($"ntf-{dbSuffix}").Options);
        var notif = new NotificationLog { Id = Guid.NewGuid(), AlertType = "PaymentCompleted", Message = "Done", Channel = "InApp", CreatedAt = DateTime.UtcNow };
        notifDb.NotificationLogs.Add(notif);
        await notifDb.SaveChangesAsync();

        Assert.Equal("NTF-000000000001", notif.NotificationNumber);

        await using var finDb = new FinanceDbContext(new DbContextOptionsBuilder<FinanceDbContext>().UseInMemoryDatabase($"fin-{dbSuffix}").Options);
        var account = new FinanceAccount { Id = Guid.NewGuid(), Name = "Main Safe", Type = "CashOnHand", CreatedBy = Guid.NewGuid(), CreatedAt = DateTime.UtcNow };
        finDb.FinanceAccounts.Add(account);
        await finDb.SaveChangesAsync();

        Assert.Equal("ACC-000000000001", account.AccountCode);
    }
}
