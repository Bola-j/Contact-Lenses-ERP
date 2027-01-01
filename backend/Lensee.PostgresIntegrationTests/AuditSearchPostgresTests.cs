using System.Net;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Encodings.Web;
using Lensee.Host.Infrastructure;
using Lensee.Modules.Identity.Data;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Testcontainers.PostgreSql;
using Xunit;

namespace Lensee.PostgresIntegrationTests;

public sealed class AuditSearchPostgresTests : IAsyncLifetime
{
    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder("postgres:17-alpine")
        .WithDatabase("lensee")
        .WithUsername("lensee_user")
        .WithPassword("SomeStrongPassword123!")
        .Build();

    private AuditSearchPostgresFactory _factory = null!;

    public async Task InitializeAsync()
    {
        await _postgres.StartAsync();
        _factory = new AuditSearchPostgresFactory(_postgres.GetConnectionString());
        await using var scope = _factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IdentityDbContext>().Database.MigrateAsync();
    }

    public async Task DisposeAsync()
    {
        await _factory.DisposeAsync();
        await _postgres.DisposeAsync();
    }

    [PostgreSqlIntegrationFact]
    public async Task AuditSearch_CanSearchJsonbChangedFieldsAndTextFields()
    {
        var marker = $"audit-json-50%-only-{Guid.NewGuid():N}";
        using (var scope = _factory.Services.CreateScope())
        {
            var identity = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
            identity.AuditLogs.Add(new AuditLog
            {
                Id = Guid.NewGuid(),
                EntityType = "User",
                EntityId = Guid.NewGuid(),
                Action = "Update",
                ActorType = "Admin",
                ActorName = "Audit Search Example",
                ChangedFields = JsonSerializer.Serialize(new { value = marker }),
                CreatedAt = DateTime.SpecifyKind(DateTime.UtcNow, DateTimeKind.Unspecified)
            });
            await identity.SaveChangesAsync();
        }

        using var client = _factory.CreateClient();

        var jsonFieldSearch = await client.GetAsync($"/api/v1/audit?page=1&pageSize=25&search={Uri.EscapeDataString(marker)}");
        Assert.Equal(HttpStatusCode.OK, jsonFieldSearch.StatusCode);
        using var jsonBody = JsonDocument.Parse(await jsonFieldSearch.Content.ReadAsStringAsync());
        Assert.Equal(1, jsonBody.RootElement.GetProperty("totalCount").GetInt32());
        Assert.Equal("Audit Search Example", jsonBody.RootElement.GetProperty("items")[0].GetProperty("actorName").GetString());

        var actorSearch = await client.GetAsync("/api/v1/audit?page=1&pageSize=25&search=search%20example");
        Assert.Equal(HttpStatusCode.OK, actorSearch.StatusCode);
        using var actorBody = JsonDocument.Parse(await actorSearch.Content.ReadAsStringAsync());
        Assert.Contains(actorBody.RootElement.GetProperty("items").EnumerateArray(),
            item => item.GetProperty("actorName").GetString() == "Audit Search Example");
    }
}

internal sealed class AuditSearchPostgresFactory : WebApplicationFactory<Program>
{
    private readonly string _connectionString;

    public AuditSearchPostgresFactory(string connectionString)
    {
        _connectionString = connectionString;
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.ConfigureAppConfiguration(configuration =>
        {
            configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:DefaultConnection"] = _connectionString,
                ["Database:AutoMigrate"] = "false",
                ["Jwt:Secret"] = "AuditSearchPostgresTestsNeedASecret123!",
                ["Jwt:Issuer"] = "Lensee",
                ["Jwt:Audience"] = "Lensee.App",
                ["Shopify:Enabled"] = "false"
            });
        });
        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<NpgsqlConnection>();
            services.AddScoped(_ => new NpgsqlConnection(_connectionString));
            services.RemoveAll<IHostedService>();
            services.AddAuthentication(options =>
            {
                options.DefaultAuthenticateScheme = AuditSearchTestAuthHandler.SchemeName;
                options.DefaultChallengeScheme = AuditSearchTestAuthHandler.SchemeName;
                options.DefaultForbidScheme = AuditSearchTestAuthHandler.SchemeName;
            }).AddScheme<AuthenticationSchemeOptions, AuditSearchTestAuthHandler>(AuditSearchTestAuthHandler.SchemeName, _ => { });
        });
    }
}

internal sealed class AuditSearchTestAuthHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "AuditSearchPostgresTest";

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var claims = new[]
        {
            new Claim(ClaimTypes.NameIdentifier, Guid.NewGuid().ToString()),
            new Claim(ClaimTypes.Name, "Audit Search Test"),
            new Claim(ClaimTypes.Role, "Admin"),
            new Claim("permission", "audit.read")
        };
        var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, SchemeName));
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(principal, SchemeName)));
    }
}
