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
}
