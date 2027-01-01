using System.Text;
using System.Text.Json;
using System.Threading.RateLimiting;
using Lensee.Host.Endpoints;
using Lensee.Host.Infrastructure;
using Lensee.Host.Services;
using Lensee.Modules.Catalog.Data;
using Lensee.Modules.Catalog.Services;
using Lensee.Modules.CRM.Data;
using Lensee.Modules.Identity.Data;
using Lensee.Modules.Inventory.Data;
using Lensee.Modules.Inventory.Services;
using Lensee.Modules.Notifications.Data;
using Lensee.Modules.Operations.Data;
using Lensee.Modules.Payments.Data;
using Lensee.Modules.Reporting.Data;
using Lensee.Modules.Reporting.Infrastructure;
using Lensee.Modules.Finance.Data;
using Lensee.SharedKernel.Abstractions;
using Lensee.SharedKernel.Data;
using Lensee.SharedKernel.Security;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi.Models;
using Npgsql;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

var builder = WebApplication.CreateBuilder(args);

var connectionString = builder.Configuration.GetConnectionString("DefaultConnection")
    ?? builder.Configuration.GetConnectionString("Default")
    ?? throw new InvalidOperationException("ConnectionStrings:DefaultConnection is not configured.");

builder.Services.AddProblemDetails();
builder.Services.AddReportingDocuments(builder.Configuration);
builder.Services.AddHttpContextAccessor();
builder.Services.AddEndpointsApiExplorer();
builder.Services.ConfigureHttpJsonOptions(options => ApiDateJsonOptions.AddConverters(options.SerializerOptions));

var otlpEndpoint = builder.Configuration["Telemetry:OtlpEndpoint"];
builder.Services.AddOpenTelemetry()
    .ConfigureResource(resource => resource.AddService("Lensee.Host"))
    .WithTracing(tracing =>
    {
        tracing.AddAspNetCoreInstrumentation()
            .AddSource("Microsoft.EntityFrameworkCore", "Npgsql");
        if (Uri.TryCreate(otlpEndpoint, UriKind.Absolute, out var endpoint))
        {
            tracing.AddOtlpExporter(options => options.Endpoint = endpoint);
        }
    })
    .WithMetrics(metrics =>
    {
        metrics.AddAspNetCoreInstrumentation()
            .AddRuntimeInstrumentation()
            .AddMeter(LenseeTelemetry.Meter.Name);
        if (Uri.TryCreate(otlpEndpoint, UriKind.Absolute, out var endpoint))
        {
            metrics.AddOtlpExporter(options => options.Endpoint = endpoint);
        }
    });

builder.Services.AddSwaggerGen(options =>
{
    options.SwaggerDoc("v1", new OpenApiInfo { Title = "Lensee API", Version = "v1" });

    options.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
    {
        Name = "Authorization",
        Type = SecuritySchemeType.Http,
        Scheme = "bearer",
        BearerFormat = "JWT",
        In = ParameterLocation.Header,
        Description = "Paste a JWT access token."
    });

    options.AddSecurityRequirement(new OpenApiSecurityRequirement
    {
        {
            new OpenApiSecurityScheme
            {
                Reference = new OpenApiReference
                {
                    Type = ReferenceType.SecurityScheme,
                    Id = "Bearer"
                }
            },
            Array.Empty<string>()
        }
    });
});

builder.Services.AddCors(options =>
{
    var configuredOrigins = builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>();
    var allowedOrigins = builder.Environment.IsProduction()
        ? ProductionConfigurationValidator.GetValidatedCorsAllowedOrigins(configuredOrigins ?? [])
        : configuredOrigins
          ?? ["http://localhost:3000", "http://localhost:3001", "http://localhost:5173", "http://localhost:8080", "http://127.0.0.1:3000", "http://127.0.0.1:3001", "http://127.0.0.1:5173", "http://127.0.0.1:8080"];
    var allowedOriginSuffixes = builder.Configuration.GetSection("Cors:AllowedOriginSuffixes").Get<string[]>()
        ?? [];

    options.AddPolicy("Spa", policy =>
    {
        policy.WithOrigins(allowedOrigins)
            .SetIsOriginAllowed(origin =>
            {
                if (allowedOrigins.Contains(origin, StringComparer.OrdinalIgnoreCase))
                {
                    return true;
                }

                if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri))
                {
                    return false;
                }

                return allowedOriginSuffixes.Any(suffix =>
                {
                    var normalizedSuffix = suffix.Trim().TrimStart('.');
                    return normalizedSuffix.Length > 0 &&
                           (uri.Host.Equals(normalizedSuffix, StringComparison.OrdinalIgnoreCase) ||
                            uri.Host.EndsWith($".{normalizedSuffix}", StringComparison.OrdinalIgnoreCase));
                });
            })
            .AllowAnyHeader()
            .AllowAnyMethod()
            .WithExposedHeaders("Content-Disposition")
            .AllowCredentials();
    });
});

var rateLimitOptions = builder.Configuration.GetSection("RateLimiting");
var anonymousPermitLimit = rateLimitOptions.GetValue("AnonymousPermitLimit", 60);
var authenticatedPermitLimit = rateLimitOptions.GetValue("AuthenticatedPermitLimit", 600);
var windowSeconds = rateLimitOptions.GetValue("WindowSeconds", 60);
var queueLimit = rateLimitOptions.GetValue("QueueLimit", 0);

builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.OnRejected = async (context, cancellationToken) =>
    {
        context.HttpContext.Response.ContentType = "application/problem+json";

        var problem = new ProblemDetails
        {
            Title = "Too many requests.",
            Detail = "Request limit exceeded. Please wait and try again.",
            Status = StatusCodes.Status429TooManyRequests,
            Instance = context.HttpContext.Request.Path
        };

        await context.HttpContext.Response.WriteAsync(JsonSerializer.Serialize(problem), cancellationToken);
    };

    options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(context =>
    {
        if (context.Request.Path.StartsWithSegments("/health") ||
            context.Request.Path.StartsWithSegments("/ready") ||
            context.Request.Path.StartsWithSegments("/api/v1/health") ||
            context.Request.Path.StartsWithSegments("/api/v1/ready") ||
            context.Request.Path.StartsWithSegments("/api/v1/integrations/shopify/webhooks") ||
            context.Request.Path.StartsWithSegments("/api/v1/integrations/shopify/legacy-webhooks"))
        {
            return RateLimitPartition.GetNoLimiter("health-or-webhook");
        }
        var userId = context.User.FindFirst("userId")?.Value
            ?? context.User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;

        var isAuthenticated = !string.IsNullOrWhiteSpace(userId);
        var partitionKey = isAuthenticated
            ? $"user:{userId}"
            : $"ip:{context.Connection.RemoteIpAddress?.ToString() ?? "unknown"}";
        var permitLimit = isAuthenticated ? authenticatedPermitLimit : anonymousPermitLimit;

        return RateLimitPartition.GetFixedWindowLimiter(
            partitionKey,
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = permitLimit,
                Window = TimeSpan.FromSeconds(windowSeconds),
                QueueLimit = queueLimit,
                QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                AutoReplenishment = true
            });
    });
    options.AddFixedWindowLimiter("shopify-webhooks", limiter =>
    {
        limiter.PermitLimit = rateLimitOptions.GetValue("ShopifyPermitLimit", 600);
        limiter.Window = TimeSpan.FromSeconds(rateLimitOptions.GetValue("ShopifyWindowSeconds", 1));
        limiter.QueueLimit = 0;
        limiter.QueueProcessingOrder = QueueProcessingOrder.OldestFirst;
    });
    options.AddFixedWindowLimiter("shopify-legacy-webhooks", limiter =>
    {
        limiter.PermitLimit = rateLimitOptions.GetValue("ShopifyLegacyPermitLimit", 20);
        limiter.Window = TimeSpan.FromSeconds(rateLimitOptions.GetValue("ShopifyLegacyWindowSeconds", 60));
        limiter.QueueLimit = 0;
        limiter.QueueProcessingOrder = QueueProcessingOrder.OldestFirst;
    });
});

var trustedProxyNetwork = builder.Configuration["Hosting:TrustedProxyNetwork"];
Microsoft.AspNetCore.HttpOverrides.IPNetwork? trustedNetwork = null;
if (!string.IsNullOrWhiteSpace(trustedProxyNetwork) && Microsoft.AspNetCore.HttpOverrides.IPNetwork.TryParse(trustedProxyNetwork, out var parsedTrustedNetwork))
{
    trustedNetwork = parsedTrustedNetwork;
}
var useForwardedHeaders = trustedNetwork is not null;
if (useForwardedHeaders)
{
    builder.Services.Configure<ForwardedHeadersOptions>(options =>
    {
        options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
        options.KnownNetworks.Add(trustedNetwork!);
    });
}

builder.Services.AddScoped(_ => new NpgsqlConnection(connectionString));

builder.Services.AddDbContext<IdentityDbContext>((services, options) =>
    options.UseNpgsql(services.GetRequiredService<NpgsqlConnection>()));

builder.Services.AddDbContext<CatalogDbContext>((services, options) =>
    options.UseNpgsql(services.GetRequiredService<NpgsqlConnection>()));

builder.Services.AddDbContext<InventoryDbContext>((services, options) =>
    options.UseNpgsql(services.GetRequiredService<NpgsqlConnection>()));

builder.Services.AddDbContext<CrmDbContext>((services, options) =>
    options.UseNpgsql(services.GetRequiredService<NpgsqlConnection>()));

builder.Services.AddDbContext<OperationsDbContext>((services, options) =>
    options.UseNpgsql(services.GetRequiredService<NpgsqlConnection>()));

builder.Services.AddDbContext<PaymentsDbContext>((services, options) =>
    options.UseNpgsql(services.GetRequiredService<NpgsqlConnection>()));

builder.Services.AddDbContext<FinanceDbContext>((services, options) =>
    options.UseNpgsql(services.GetRequiredService<NpgsqlConnection>()));

builder.Services.AddDbContext<NotificationsDbContext>((services, options) =>
    options.UseNpgsql(services.GetRequiredService<NpgsqlConnection>()));

builder.Services.AddDbContext<ReportingDbContext>((services, options) =>
    options.UseNpgsql(services.GetRequiredService<NpgsqlConnection>()));

builder.Services.AddDbContext<SharedDbContext>((services, options) =>
    options.UseNpgsql(services.GetRequiredService<NpgsqlConnection>()));

builder.Services.AddScoped<IClock, SystemClock>();
builder.Services.AddScoped<ICurrentUser, CurrentUser>();
builder.Services.AddScoped<IAuditLogWriter, AuditLogWriter>();
builder.Services.AddScoped<IAppEventPublisher, OutboxAppEventPublisher>();
builder.Services.AddScoped<IAppEventHandler<PaymentWorkflowChangedEvent>, PaymentWorkflowNotificationHandler>();
builder.Services.AddScoped<IAppEventHandler<OperationCorrectionChangedEvent>, OperationCorrectionNotificationHandler>();
builder.Services.AddScoped<IPasswordHasher, PasswordHasher>();
builder.Services.AddScoped<ITokenService, TokenService>();
builder.Services.AddScoped<RefreshTokenSessionService>();
builder.Services.AddScoped<CategoryTreeService>();
builder.Services.AddScoped<SkuCodeGenerator>();
builder.Services.AddScoped<CatalogMutationTransaction>();
builder.Services.AddScoped<SerializeSkuCodeChangesFilter>();
builder.Services.AddScoped<FinanceLedgerService>();
builder.Services.AddScoped<DailyFinanceMetricsService>();
builder.Services.AddScoped<SupplyFinanceLogService>();
builder.Services.AddScoped<ReconciliationImportService>();
if (builder.Environment.IsEnvironment("Testing"))
{
    // Contract fixtures deliberately replace only the context under test.  The
    // PostgreSQL suite exercises the durable publisher against a real database.
    builder.Services.AddScoped<ICatalogEventPublisher, NoOpCatalogEventPublisher>();
}
else
{
    builder.Services.AddScoped<ICatalogEventPublisher, TransactionalCatalogEventPublisher>();
}
builder.Services.AddScoped<StockLedgerService>();
builder.Services.AddScoped<StockCommitmentProjection>();
builder.Services.AddScoped<IReservedPackAllocationReader>(services => services.GetRequiredService<StockCommitmentProjection>());
builder.Services.AddScoped<InventoryReceiptCommandService>();
builder.Services.AddScoped<PaymentIdempotencyService>();
builder.Services.AddScoped<StocktakeBalanceLockService>();
builder.Services.AddScoped<MerchantBalanceService>();
builder.Services.AddScoped<MerchantAccountService>();
builder.Services.AddScoped<DocumentExportJobService>();
builder.Services.AddScoped<OperationCompletionService>();
builder.Services.AddScoped<MerchantBatchHistoryService>();
builder.Services.AddScoped<MerchantExpiryRecallService>();
builder.Services.AddScoped<IReturnWorkflowPersistenceService, ReturnWorkflowPersistenceService>();
builder.Services.AddScoped<TargetReplenishmentService>();
builder.Services.AddScoped<OperationCorrectionService>();
builder.Services.AddScoped<OutboxOperationsService>();
builder.Services.AddScoped<OperationalAlertScheduler>();
builder.Services.AddScoped<IAuthorizationHandler, OnlineIntakeAuthorizationHandler>();
builder.Services.AddSingleton<NavigationReferenceService>();
builder.Services.AddScoped<BusinessReferenceResolver>();
if (!builder.Environment.IsEnvironment("Testing"))
{
    builder.Services.AddHostedService<OutboxWorker>();
    builder.Services.AddHostedService<DocumentExportJobWorker>();
}
builder.Services.AddOptions<ShopifyOptions>()
    .Bind(builder.Configuration.GetSection("Shopify"))
    .Validate(options => !options.Enabled ||
        ((!string.IsNullOrWhiteSpace(options.WebhookSecret) ||
          (!builder.Environment.IsProduction() && !string.IsNullOrWhiteSpace(options.LegacyWebhookPathSecret) && options.LegacyWebhookPathSecret.Length is >= 32 and <= 128 && options.LegacyWebhookPathSecret.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_'))) &&
         !string.IsNullOrWhiteSpace(options.StoreDomain) &&
         (!builder.Environment.IsProduction() || options.StoreDomain.Trim().EndsWith(".myshopify.com", StringComparison.OrdinalIgnoreCase)) &&
         options.OnlineLocationId != Guid.Empty &&
         options.MaxBodyBytes > 0 &&
         options.PayloadRetentionDays > 0),
        "Enabled Shopify integration requires a signed webhook secret, store domain, Online location, body limit, and payload retention. Production requires the permanent myshopify.com domain.")
    .Validate(options => !options.Enabled || !builder.Environment.IsProduction() || string.IsNullOrWhiteSpace(options.LegacyWebhookPathSecret),
        "Production Shopify intake uses signed webhooks only; clear Shopify:LegacyWebhookPathSecret.")
    .Validate(options => !options.Enabled || !options.ReconciliationEnabled || !string.IsNullOrWhiteSpace(options.AdminAccessToken),
        "Shopify reconciliation requires Shopify:AdminAccessToken. Add it to secret storage or disable reconciliation.")
    .ValidateOnStart();
builder.Services.AddScoped<ShopifyIntegrationService>();
builder.Services.AddScoped<ShopifyOrderReviewService>();
builder.Services.AddHttpClient("shopify-reconciliation", client => client.Timeout = TimeSpan.FromSeconds(30))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
builder.Services.AddScoped<ShopifyReconciliationService>();
builder.Services.AddHostedService<ShopifyReconciliationWorker>();
builder.Services.AddHostedService<ShopifyWebhookWorker>();
builder.Services.AddHostedService<ShopifyPayloadRetentionWorker>();
if (!builder.Environment.IsEnvironment("Testing"))
{
    builder.Services.AddHostedService<MerchantExpiryRecallWorker>();
    builder.Services.AddHostedService<OperationalScheduleWorker>();
}

builder.Services.AddHealthChecks()
    .AddCheck<DatabaseHealthCheck>("postgresql", tags: ["live", "ready"])
    .AddCheck<PendingMigrationsHealthCheck>("pending-migrations", tags: ["ready"]);

var jwtSecret = builder.Configuration["Jwt:Secret"]
    ?? throw new InvalidOperationException("Jwt:Secret is not configured.");

var jwtIssuer = builder.Configuration["Jwt:Issuer"] ?? "Lensee";
var jwtAudience = builder.Configuration["Jwt:Audience"] ?? "Lensee.App";

ValidateProductionConfiguration(builder.Environment, builder.Configuration, connectionString, jwtSecret);

var dataProtection = builder.Services.AddDataProtection()
    .SetApplicationName("Lensee");
if (builder.Environment.IsProduction())
{
    var keyRingPath = builder.Configuration["DataProtection:KeyRingPath"]!;
    Directory.CreateDirectory(keyRingPath);
    dataProtection.PersistKeysToFileSystem(new DirectoryInfo(keyRingPath));
}

builder.Services
    .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidIssuer = jwtIssuer,
            ValidateAudience = true,
            ValidAudience = jwtAudience,
            ValidateIssuerSigningKey = true,
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtSecret)),
            ValidateLifetime = true,
            ClockSkew = TimeSpan.FromSeconds(30)
        };
        options.Events = new JwtBearerEvents
        {
            OnMessageReceived = context =>
            {
                if (string.IsNullOrWhiteSpace(context.Token) &&
                    context.Request.Cookies.TryGetValue("lensee.access", out var accessCookie))
                {
                    context.Token = accessCookie;
                }

                return Task.CompletedTask;
            },
            OnTokenValidated = async context =>
            {
                var userIdValue = context.Principal?.FindFirst(LenseeClaims.UserId)?.Value;
                if (!Guid.TryParse(userIdValue, out var userId))
                {
                    context.Fail("The access token does not identify a user.");
                    return;
                }

                var identityDbContext = context.HttpContext.RequestServices.GetRequiredService<IdentityDbContext>();
                var accountIsActive = await identityDbContext.Users.AsNoTracking()
                    .AnyAsync(user => user.Id == userId && user.IsActive, context.HttpContext.RequestAborted);
                if (!accountIsActive)
                {
                    context.Fail("The account is no longer active.");
                }
            }
        };
    });

builder.Services.AddAuthorization(options =>
{
    options.AddPolicy("users.read", policy =>
        policy.RequireClaim("permission", LenseePermissions.UsersRead));

    options.AddPolicy("users.write", policy =>
        policy.RequireClaim("permission", LenseePermissions.UsersWrite));

    options.AddPolicy("users.create", policy =>
        policy.RequireRole(LenseeRoles.Admin)
            .RequireClaim("permission", LenseePermissions.UsersWrite));

    options.AddPolicy("users.password.write", policy =>
        policy.RequireRole(LenseeRoles.Admin)
            .RequireClaim("permission", LenseePermissions.UsersPasswordWrite));

    options.AddPolicy("users.delete", policy =>
        policy.RequireRole(LenseeRoles.Admin)
            .RequireClaim("permission", LenseePermissions.UsersDelete));

    options.AddPolicy("primary-admin", policy =>
        policy.RequireRole(LenseeRoles.Admin)
            .RequireClaim("permission", LenseePermissions.UsersWrite));

    options.AddPolicy("catalog.read", policy =>
        policy.RequireClaim("permission", LenseePermissions.CatalogRead));

    options.AddPolicy("catalog.write", policy =>
        policy.RequireClaim("permission", LenseePermissions.CatalogWrite));

    options.AddPolicy("inventory.read", policy =>
        policy.RequireClaim("permission", LenseePermissions.InventoryRead));

    options.AddPolicy("inventory.write", policy =>
        policy.RequireRole(LenseeRoles.Admin, LenseeRoles.ERPAdmin)
            .RequireClaim("permission", LenseePermissions.InventoryWrite));

    options.AddPolicy("operations.read", policy =>
        policy.RequireClaim("permission", LenseePermissions.OperationsRead));

    options.AddPolicy("operations.write", policy =>
        policy.RequireClaim("permission", LenseePermissions.OperationsWrite));

    options.AddPolicy("crm.write", policy =>
        policy.RequireRole(LenseeRoles.Admin, LenseeRoles.ERPAdmin)
            .RequireClaim("permission", LenseePermissions.OperationsWrite));

    options.AddPolicy("operations.corrections.request", policy =>
        policy.RequireRole(LenseeRoles.Admin, LenseeRoles.ERPAdmin, LenseeRoles.Accountant)
            .RequireClaim("permission", LenseePermissions.OperationsCorrectionsRequest));

    options.AddPolicy("operations.corrections.approve", policy =>
        policy.RequireRole(LenseeRoles.Admin, LenseeRoles.ERPAdmin)
            .RequireClaim("permission", LenseePermissions.OperationsCorrectionsApprove));

    options.AddPolicy("merchant-recalls.read", policy =>
        policy.RequireRole(LenseeRoles.Admin, LenseeRoles.ERPAdmin, LenseeRoles.CLevel, LenseeRoles.WarehouseClerk)
            .RequireClaim("permission", LenseePermissions.OperationsRead));

    options.AddPolicy("merchant-recalls.manage", policy =>
        policy.RequireRole(LenseeRoles.Admin, LenseeRoles.ERPAdmin, LenseeRoles.WarehouseClerk)
            .RequireClaim("permission", LenseePermissions.OperationsWrite));

    options.AddPolicy("merchant-recalls.approve", policy =>
        policy.RequireRole(LenseeRoles.Admin, LenseeRoles.ERPAdmin)
            .RequireClaim("permission", LenseePermissions.OperationsWrite));

    options.AddPolicy("payments.read", policy =>
        policy.RequireClaim("permission", LenseePermissions.PaymentsRead));

    options.AddPolicy("payments.kpis.read", policy =>
        policy.RequireRole(LenseeRoles.Admin, LenseeRoles.CLevel, LenseeRoles.Accountant)
            .RequireClaim("permission", LenseePermissions.PaymentsRead));

    options.AddPolicy("payments.write", policy =>
        policy.RequireRole(LenseeRoles.Admin, LenseeRoles.ERPAdmin, LenseeRoles.Accountant)
            .RequireClaim("permission", LenseePermissions.PaymentsWrite));

    options.AddPolicy("payments.draft", policy =>
        policy.RequireRole(LenseeRoles.Admin, LenseeRoles.ERPAdmin, LenseeRoles.Accountant)
            .RequireClaim("permission", LenseePermissions.PaymentsDraft));

    options.AddPolicy("payments.approve", policy =>
        policy.RequireRole(LenseeRoles.Admin, LenseeRoles.ERPAdmin, LenseeRoles.Accountant)
            .RequireClaim("permission", LenseePermissions.PaymentsApprove));

    options.AddPolicy("payments.adjustments.request", policy =>
        policy.RequireRole(LenseeRoles.Admin, LenseeRoles.ERPAdmin, LenseeRoles.Accountant)
            .RequireClaim("permission", LenseePermissions.PaymentsAdjustmentsRequest));

    options.AddPolicy("payments.adjustments.approve", policy =>
        policy.RequireRole(LenseeRoles.Admin, LenseeRoles.ERPAdmin, LenseeRoles.CLevel, LenseeRoles.Accountant)
            .RequireClaim("permission", LenseePermissions.PaymentsAdjustmentsApprove));

    options.AddPolicy("payments.adjustments.payout", policy =>
        policy.RequireAssertion(context =>
            (context.User.IsInRole(LenseeRoles.Admin) || context.User.IsInRole(LenseeRoles.ERPAdmin) || context.User.IsInRole(LenseeRoles.CLevel)) &&
                context.User.HasClaim("permission", LenseePermissions.PaymentsAdjustmentsPayout) ||
            context.User.IsInRole(LenseeRoles.Accountant) &&
                context.User.HasClaim("permission", LenseePermissions.PaymentsAdjustmentsApprove)));

    options.AddPolicy("finance.read", policy =>
        policy.RequireRole(LenseeRoles.Admin, LenseeRoles.CLevel, LenseeRoles.Accountant).RequireClaim("permission", LenseePermissions.FinanceRead));
    options.AddPolicy("finance.expense.create", policy =>
        policy.RequireRole(LenseeRoles.Admin).RequireClaim("permission", LenseePermissions.FinanceExpenseCreate));
    options.AddPolicy("finance.expense.approve", policy =>
        policy.RequireRole(LenseeRoles.Admin).RequireClaim("permission", LenseePermissions.FinanceExpenseApprove));
    options.AddPolicy("finance.withdrawal.create", policy =>
        policy.RequireRole(LenseeRoles.Admin).RequireClaim("permission", LenseePermissions.FinanceWithdrawalCreate));
    options.AddPolicy("finance.withdrawal.assign", policy =>
        policy.RequireRole(LenseeRoles.Admin).RequireClaim("permission", LenseePermissions.FinanceWithdrawalAssign));
    options.AddPolicy("finance.withdrawal.approve", policy =>
        policy.RequireRole(LenseeRoles.Admin).RequireClaim("permission", LenseePermissions.FinanceWithdrawalApprove));
    options.AddPolicy("finance.accounts.manage", policy =>
        policy.RequireRole(LenseeRoles.Admin).RequireClaim("permission", LenseePermissions.FinanceAccountsManage));
    options.AddPolicy("finance.reconcile", policy =>
        policy.RequireRole(LenseeRoles.Admin).RequireClaim("permission", LenseePermissions.FinanceReconcile));
    options.AddPolicy("finance.opening.create", policy =>
        policy.RequireRole(LenseeRoles.Admin, LenseeRoles.Accountant).RequireClaim("permission", LenseePermissions.FinanceOpeningCreate));
    options.AddPolicy("finance.opening.correct", policy =>
        policy.RequireRole(LenseeRoles.Admin, LenseeRoles.Accountant).RequireClaim("permission", LenseePermissions.FinanceOpeningCorrect));
    options.AddPolicy("reports.executive.read", policy =>
        policy.RequireRole(LenseeRoles.Admin, LenseeRoles.CLevel).RequireClaim("permission", LenseePermissions.ExecutiveSummaryRead));

    options.AddPolicy("reports.read", policy =>
        policy.RequireClaim("permission", LenseePermissions.ReportsRead));

    options.AddPolicy("reports.financial.read", policy =>
        policy.RequireRole(LenseeRoles.Admin, LenseeRoles.ERPAdmin, LenseeRoles.CLevel, LenseeRoles.Accountant)
            .RequireClaim("permission", LenseePermissions.ReportsRead));

    options.AddPolicy("audit.read", policy =>
        policy.RequireRole(LenseeRoles.Admin, LenseeRoles.ERPAdmin)
            .RequireClaim("permission", LenseePermissions.AuditRead));

    options.AddPolicy("supply.read", policy =>
        policy.RequireRole(LenseeRoles.Admin, LenseeRoles.CLevel, LenseeRoles.ERPAdmin, LenseeRoles.WarehouseClerk)
            .RequireClaim("permission", LenseePermissions.SupplyRead));

    options.AddPolicy("supply.costs.read", policy =>
        policy.RequireRole(LenseeRoles.Admin, LenseeRoles.CLevel, LenseeRoles.Accountant)
            .RequireClaim("permission", LenseePermissions.SupplyRead));

    options.AddPolicy("supply.write", policy =>
        policy.RequireRole(LenseeRoles.Admin, LenseeRoles.ERPAdmin)
            .RequireClaim("permission", LenseePermissions.SupplyWrite));

    options.AddPolicy("supply.receive", policy =>
        policy.RequireAssertion(context =>
        {
            var role = context.User.FindFirst(System.Security.Claims.ClaimTypes.Role)?.Value;
            var hasReceive = context.User.HasClaim("permission", LenseePermissions.SupplyReceive);
            var legacySupplyWriter = (role == LenseeRoles.Admin || role == LenseeRoles.ERPAdmin) && context.User.HasClaim("permission", LenseePermissions.SupplyWrite);
            return (role == LenseeRoles.Admin || role == LenseeRoles.ERPAdmin || role == LenseeRoles.WarehouseClerk) && (hasReceive || legacySupplyWriter);
        }));

    options.AddPolicy("supply.payments.approve", policy =>
        policy.RequireRole(LenseeRoles.Admin, LenseeRoles.ERPAdmin)
            .RequireClaim("permission", LenseePermissions.SupplyPaymentsApprove));

    options.AddPolicy("settings.write", policy =>
        policy.RequireRole(LenseeRoles.Admin, LenseeRoles.ERPAdmin)
            .RequireClaim("permission", LenseePermissions.SettingsWrite));

    options.AddPolicy("integrations.shopify.read", policy =>
        policy.Requirements.Add(new OnlineIntakeRequirement(manage: false)));

    options.AddPolicy("integrations.shopify.manage", policy =>
        policy.Requirements.Add(new OnlineIntakeRequirement(manage: true)));
});

var app = builder.Build();

if (args.Contains("--migrate", StringComparer.OrdinalIgnoreCase))
{
    await RunDatabaseMigrationsWithAdvisoryLockAsync(app);
    return;
}

// Contract tests replace the application DbContexts with in-memory providers after
// the host is built. Initializing here would connect to the production-style
// connection before those replacements are applied.
if (!app.Environment.IsEnvironment("Testing"))
{
    await InitializeDatabaseAsync(app);
}

app.UseExceptionHandler(errorApp =>
{
    errorApp.Run(async context =>
    {
        var exception = context.Features.Get<IExceptionHandlerFeature>()?.Error;
        var (status, title) = exception switch
        {
            DbUpdateConcurrencyException => (StatusCodes.Status409Conflict, "The record was changed or removed before your update could be saved."),
            StockWriteConflictException => (StatusCodes.Status409Conflict, "Inventory changed while your stock write was being processed. Reload and retry."),
            DbUpdateException => (StatusCodes.Status400BadRequest, "The requested database change could not be saved."),
            DocumentRenderCapacityException => (StatusCodes.Status429TooManyRequests, "Document rendering is busy. Retry shortly."),
            DocumentRenderingException => (StatusCodes.Status500InternalServerError, "The requested document could not be generated."),
            InvalidOperationException => (StatusCodes.Status400BadRequest, "The request cannot be completed in the current state."),
            _ => (StatusCodes.Status500InternalServerError, "An unexpected error occurred.")
        };
        if (exception is DocumentRenderCapacityException)
        {
            context.Response.Headers.RetryAfter = "10";
        }
        if (exception is DocumentRenderingException && context.Request.Query["language"] is var language &&
            (language == "ar" || language == "bi"))
        {
            title = language == "bi"
                ? "تعذر إنشاء المستند المطلوب. / The requested document could not be generated."
                : "تعذر إنشاء المستند المطلوب.";
        }

        var detail = app.Environment.IsDevelopment() || app.Environment.IsEnvironment("Testing")
            ? exception?.Message
            : null;
        if (app.Environment.IsEnvironment("Testing") && exception is DbUpdateConcurrencyException concurrencyException)
        {
            var entries = string.Join(", ", concurrencyException.Entries.Select(entry => $"{entry.Entity.GetType().Name}:{entry.State}"));
            detail = string.IsNullOrWhiteSpace(entries) ? detail : $"{detail} Entries: {entries}.";
        }

        var problem = new ProblemDetails
        {
            Title = title,
            Detail = detail,
            Status = status,
            Instance = context.Request.Path
        };

        context.Response.StatusCode = problem.Status.Value;
        context.Response.ContentType = "application/problem+json";

        await context.Response.WriteAsync(JsonSerializer.Serialize(problem));
    });
});

if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

if (!app.Environment.IsDevelopment() && !app.Environment.IsEnvironment("Testing"))
{
    app.UseHsts();
}
if (useForwardedHeaders)
{
    app.UseForwardedHeaders();
}
if (!app.Environment.IsEnvironment("Testing"))
{
    app.UseHttpsRedirection();
}

app.Use(async (context, next) =>
{
    context.Response.Headers.TryAdd("X-Content-Type-Options", "nosniff");
    context.Response.Headers.TryAdd("Referrer-Policy", "strict-origin-when-cross-origin");
    context.Response.Headers.TryAdd("X-Frame-Options", "DENY");
    context.Response.Headers.TryAdd("Content-Security-Policy", "default-src 'self'; frame-ancestors 'none'; object-src 'none'; base-uri 'self'");
    await next();
});

app.UseCors("Spa");
app.UseMiddleware<ApiDateQueryNormalizationMiddleware>();
app.Use(async (context, next) =>
{
    var isUnsafeMethod = !HttpMethods.IsGet(context.Request.Method) &&
                         !HttpMethods.IsHead(context.Request.Method) &&
                         !HttpMethods.IsOptions(context.Request.Method);
    var hasCookieSession = context.Request.Cookies.ContainsKey("lensee.access") ||
                           context.Request.Cookies.ContainsKey("lensee.refresh");
    if (isUnsafeMethod && hasCookieSession &&
        !string.Equals(context.Request.Headers["X-Lensee-Request"], "fetch", StringComparison.Ordinal))
    {
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        await context.Response.WriteAsJsonAsync(new { title = "A trusted browser request header is required." });
        return;
    }

    await next();
});
app.UseAuthentication();
app.UseRateLimiter();
app.UseAuthorization();
app.UseMiddleware<AuditMutationMiddleware>();

app.MapHealthChecks("/health", new HealthCheckOptions { ResponseWriter = WriteHealthResponseAsync });
app.MapHealthChecks("/api/v1/health", new HealthCheckOptions { ResponseWriter = WriteHealthResponseAsync });
app.MapHealthChecks("/ready", new HealthCheckOptions
{
    Predicate = check => check.Tags.Contains("ready"),
    ResponseWriter = WriteHealthResponseAsync
});
app.MapHealthChecks("/api/v1/ready", new HealthCheckOptions
{
    Predicate = check => check.Tags.Contains("ready"),
    ResponseWriter = WriteHealthResponseAsync
});

app.MapGet("/api/v1", () => Results.Ok(new
{
    name = "Lensee API",
    version = "v1",
    serverTime = DateTimeOffset.UtcNow
}))
.AllowAnonymous()
.WithTags("Platform");

app.MapAuthEndpoints();
app.MapNavigationReferenceEndpoints();
app.MapAuditEndpoints();
app.MapUserEndpoints();
app.MapCatalogEndpoints();
app.MapCrmEndpoints();
app.MapMerchantExpiryRecallEndpoints();
app.MapInventoryEndpoints();
app.MapOperationsEndpoints();
app.MapPaymentsEndpoints();
app.MapFinanceEndpoints();
app.MapSupplyFinanceEndpoints();
app.MapReconciliationImportEndpoints();
app.MapOutboxEndpoints();
app.MapShopifyEndpoints();
app.MapShopifyReconciliationEndpoints();
app.MapNotificationsEndpoints();
app.MapReportsEndpoints();
app.MapStocktakeEndpoints();
app.MapSupplyEndpoints();

app.Run();

static async Task InitializeDatabaseAsync(WebApplication app)
{
    using var scope = app.Services.CreateScope();
    var services = scope.ServiceProvider;

    var logger = services.GetRequiredService<ILoggerFactory>()
        .CreateLogger("DatabaseStartup");

    // App instances validate only.  Schema mutation is performed by the explicit
    // --migrate command under the PostgreSQL advisory lock.
    var autoMigrate = app.Configuration.GetValue("Database:AutoMigrate", false);
    if (!autoMigrate)
    {
        await ValidatePendingMigrationsAsync(app, services);
        await ValidateRequiredSchemaAsync(services);
        await ValidateShopifyStartupConfigurationAsync(services);
        return;
    }

    try
    {
        var sharedDbContext = services.GetRequiredService<SharedDbContext>();

        await sharedDbContext.Database.ExecuteSqlRawAsync("""
            create extension if not exists "uuid-ossp";

            create schema if not exists identity;
            create schema if not exists catalog;
            create schema if not exists inventory;
            create schema if not exists crm;
            create schema if not exists operations;
            create schema if not exists payments;
            create schema if not exists finance;
            create schema if not exists notifications;
            create schema if not exists reporting;
        """);

        var baselineExistingSchema = app.Configuration.GetValue("Database:BaselineExistingSchema", app.Environment.IsDevelopment());
        if (baselineExistingSchema)
        {
            await BaselineExistingSchemaAsync(services);
        }

        await EnsurePreMigrationCompatibilityAsync(services);

        await services.GetRequiredService<IdentityDbContext>().Database.MigrateAsync();
        await services.GetRequiredService<CatalogDbContext>().Database.MigrateAsync();
        await services.GetRequiredService<InventoryDbContext>().Database.MigrateAsync();
        await services.GetRequiredService<CrmDbContext>().Database.MigrateAsync();
        await services.GetRequiredService<FinanceDbContext>().Database.MigrateAsync();
        await services.GetRequiredService<OperationsDbContext>().Database.MigrateAsync();
        await services.GetRequiredService<PaymentsDbContext>().Database.MigrateAsync();
        await services.GetRequiredService<NotificationsDbContext>().Database.MigrateAsync();
        await services.GetRequiredService<ReportingDbContext>().Database.MigrateAsync();
        await services.GetRequiredService<SharedDbContext>().Database.MigrateAsync();

        await DatabaseCompatibility.EnsureSchemaAsync(services);
        var closedSettledLogs = await FailedDeliveryReturnFinanceRepairService.RepairUnclosedSettledLogsAsync(
            services.GetRequiredService<PaymentsDbContext>(),
            services.GetRequiredService<IClock>(),
            CancellationToken.None);
        if (closedSettledLogs > 0)
        {
            logger.LogInformation("Closed {Count} payment log(s) left open by fully settled return entitlements.", closedSettledLogs);
        }
        await ValidateShopifyStartupConfigurationAsync(services);
    }
    catch (Exception exception)
    {
        logger.LogError(exception, "Failed to initialize the database.");
        throw;
    }
}

static async Task RunDatabaseMigrationsWithAdvisoryLockAsync(WebApplication app)
{
    using var scope = app.Services.CreateScope();
    var services = scope.ServiceProvider;
    var logger = services.GetRequiredService<ILoggerFactory>()
        .CreateLogger("DatabaseMigrationCommand");
    var sharedDbContext = services.GetRequiredService<SharedDbContext>();

    await sharedDbContext.Database.OpenConnectionAsync();
    try
    {
        await sharedDbContext.Database.ExecuteSqlRawAsync("select pg_advisory_lock(726733381);");
        logger.LogInformation("Acquired PostgreSQL advisory lock for database migrations.");

        await sharedDbContext.Database.ExecuteSqlRawAsync("""
            create extension if not exists "uuid-ossp";

            create schema if not exists identity;
            create schema if not exists catalog;
            create schema if not exists inventory;
            create schema if not exists crm;
            create schema if not exists operations;
            create schema if not exists payments;
            create schema if not exists finance;
            create schema if not exists notifications;
            create schema if not exists reporting;
            create schema if not exists shared;
        """);

        await EnsureNoHistoricalPendingPaymentIdempotencyKeysAsync(services);
        await EnsurePreMigrationCompatibilityAsync(services);

        await services.GetRequiredService<SharedDbContext>().Database.MigrateAsync();
        await services.GetRequiredService<IdentityDbContext>().Database.MigrateAsync();
        await services.GetRequiredService<CatalogDbContext>().Database.MigrateAsync();
        await services.GetRequiredService<InventoryDbContext>().Database.MigrateAsync();
        await services.GetRequiredService<CrmDbContext>().Database.MigrateAsync();
        await services.GetRequiredService<FinanceDbContext>().Database.MigrateAsync();
        await services.GetRequiredService<OperationsDbContext>().Database.MigrateAsync();
        await services.GetRequiredService<PaymentsDbContext>().Database.MigrateAsync();
        await services.GetRequiredService<NotificationsDbContext>().Database.MigrateAsync();
        await services.GetRequiredService<ReportingDbContext>().Database.MigrateAsync();

        await DatabaseCompatibility.EnsureSchemaAsync(services);
        var repairedFailedDeliveryClaims = await FailedDeliveryReturnFinanceRepairService.RepairHistoricalUnpaidClaimsAsync(
            services.GetRequiredService<OperationsDbContext>(),
            services.GetRequiredService<PaymentsDbContext>(),
            services.GetRequiredService<IClock>(),
            CancellationToken.None);
        if (repairedFailedDeliveryClaims > 0)
        {
            logger.LogInformation("Cancelled {Count} historic failed-delivery return entitlement(s) with no confirmed collection.", repairedFailedDeliveryClaims);
        }
        var closedSettledLogs = await FailedDeliveryReturnFinanceRepairService.RepairUnclosedSettledLogsAsync(
            services.GetRequiredService<PaymentsDbContext>(),
            services.GetRequiredService<IClock>(),
            CancellationToken.None);
        if (closedSettledLogs > 0)
        {
            logger.LogInformation("Closed {Count} payment log(s) left open by fully settled return entitlements.", closedSettledLogs);
        }
        await ValidateShopifyStartupConfigurationAsync(services);
    }
    finally
    {
        await sharedDbContext.Database.ExecuteSqlRawAsync("select pg_advisory_unlock(726733381);");
        await sharedDbContext.Database.CloseConnectionAsync();
    }
}

static async Task ValidateShopifyStartupConfigurationAsync(IServiceProvider services)
{
    var options = services.GetRequiredService<IOptions<ShopifyOptions>>().Value;
    if (!options.Enabled)
    {
        return;
    }

    var locationIsReady = await services.GetRequiredService<InventoryDbContext>().Locations
        .AnyAsync(location => location.Id == options.OnlineLocationId && location.IsActive &&
            (location.LocationType == "Online" || location.LocationType == "SubWarehouse"));
    if (!locationIsReady)
    {
        throw new InvalidOperationException("Shopify:OnlineLocationId must identify an active Online location or designated SubWarehouse before the enabled integration can start.");
    }
    await ShopifyActivation.EnsureAsync(services.GetRequiredService<OperationsDbContext>(),
        services.GetRequiredService<IClock>(), options, CancellationToken.None);
}

static async Task ValidatePendingMigrationsAsync(WebApplication app, IServiceProvider services)
{
    var contexts = new (string Name, DbContext Context)[]
    {
        ("identity", services.GetRequiredService<IdentityDbContext>()),
        ("catalog", services.GetRequiredService<CatalogDbContext>()),
        ("inventory", services.GetRequiredService<InventoryDbContext>()),
        ("crm", services.GetRequiredService<CrmDbContext>()),
        ("operations", services.GetRequiredService<OperationsDbContext>()),
        ("payments", services.GetRequiredService<PaymentsDbContext>()),
        ("finance", services.GetRequiredService<FinanceDbContext>()),
        ("notifications", services.GetRequiredService<NotificationsDbContext>()),
        ("reporting", services.GetRequiredService<ReportingDbContext>()),
        ("shared", services.GetRequiredService<SharedDbContext>())
    };

    var pending = new List<string>();
    foreach (var (name, context) in contexts)
    {
        if (!context.Database.IsRelational())
        {
            continue;
        }

        var migrations = await context.Database.GetPendingMigrationsAsync();
        pending.AddRange(migrations.Select(migration => $"{name}:{migration}"));
    }

    if (pending.Count > 0)
    {
        throw new InvalidOperationException($"Database has pending EF migrations and Database:AutoMigrate is disabled: {string.Join(", ", pending)}.");
    }
}

static async Task ValidateRequiredSchemaAsync(IServiceProvider services)
{
    var operations = services.GetRequiredService<OperationsDbContext>();
    var payments = services.GetRequiredService<PaymentsDbContext>();
    if (!operations.Database.IsRelational() || !payments.Database.IsRelational())
    {
        return;
    }

    var missing = new List<string>();
    // The scoped DbContexts share this DI-owned connection. Disposing it here
    // prevents the following Shopify startup validation from querying its context.
    var connection = payments.Database.GetDbConnection();
    if (connection.State != System.Data.ConnectionState.Open)
    {
        await connection.OpenAsync();
    }

    await using var command = connection.CreateCommand();
    command.CommandText = """
        select required.table_schema || '.' || required.table_name || '.' || required.column_name
        from (values
            ('payments','cash_records','merchant_id'),
            ('payments','cash_records','finance_account_id'),
            ('payments','installment_sub_logs','finance_account_id')
        ) required(table_schema, table_name, column_name)
        where not exists (
            select 1 from information_schema.columns c
            where c.table_schema = required.table_schema
              and c.table_name = required.table_name
              and c.column_name = required.column_name
        );
        """;

    await using var reader = await command.ExecuteReaderAsync();
    while (await reader.ReadAsync())
    {
        missing.Add(reader.GetString(0));
    }

    if (missing.Count > 0)
    {
        throw new InvalidOperationException(
            "Database schema is missing required financial workflow objects. Apply the latest Operations and Payments migrations before starting the host: "
            + string.Join(", ", missing));
    }
}

static async Task EnsurePreMigrationCompatibilityAsync(IServiceProvider services)
{
    var catalogDbContext = services.GetRequiredService<CatalogDbContext>();
    var operationsDbContext = services.GetRequiredService<OperationsDbContext>();

    await catalogDbContext.Database.ExecuteSqlRawAsync("""
        do $$
        begin
            if exists (
                select 1
                from information_schema.columns
                where table_schema = 'catalog'
                  and table_name = 'products'
                  and column_name = 'sealed_expiry_rate'
            ) and not exists (
                select 1
                from information_schema.columns
                where table_schema = 'catalog'
                  and table_name = 'products'
                  and column_name = 'opened_expiry_rate'
            ) then
                alter table catalog.products rename column sealed_expiry_rate to opened_expiry_rate;
            end if;
        end $$;

        alter table if exists catalog.products
            drop constraint if exists chk_products_sealed_expiry_rate;

        alter table if exists catalog.products
            drop constraint if exists chk_products_opened_expiry_rate;

        alter table if exists catalog.products
            add constraint chk_products_opened_expiry_rate
            check (opened_expiry_rate is null or opened_expiry_rate in ('Daily','Monthly','Annual'));
        """);

    await operationsDbContext.Database.ExecuteSqlRawAsync("""
        alter table if exists operations.stocktake_adjustment_lines
            add column if not exists lot_number character varying(100);

        alter table if exists operations.stocktake_adjustment_lines
            add column if not exists expiry_date date;
        """);

    // Fresh databases must let EF migrations create payments.financial_adjustments.
    // Legacy databases are handled by post-migration compatibility.
}

static async Task EnsureNoHistoricalPendingPaymentIdempotencyKeysAsync(IServiceProvider services)
{
    var paymentsDbContext = services.GetRequiredService<PaymentsDbContext>();
    if (!paymentsDbContext.Database.IsRelational())
    {
        return;
    }

    var connection = paymentsDbContext.Database.GetDbConnection();
    var openedHere = connection.State != System.Data.ConnectionState.Open;
    if (openedHere)
    {
        await connection.OpenAsync();
    }

    try
    {
        await using var command = connection.CreateCommand();
        command.CommandText = """
            select id, scope, created_at, last_seen_at
            from payments.payment_idempotency_keys
            where status = 'Pending'
            order by created_at, id
            limit 20;
            """;
        var pending = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            pending.Add($"id={reader.GetGuid(0)}, scope={reader.GetString(1)}, created_at={reader.GetDateTime(2):O}, last_seen_at={reader.GetDateTime(3):O}");
        }

        if (pending.Count > 0)
        {
            throw new InvalidOperationException(
                "Migration aborted because historical payment idempotency keys are Pending. " +
                "Resolve them explicitly using the payment idempotency reconciliation runbook before retrying: " +
                string.Join("; ", pending));
        }
    }
    catch (PostgresException exception) when (exception.SqlState == "42P01")
    {
        // The payment idempotency table is created by a later migration on a fresh database.
    }
    finally
    {
        if (openedHere)
        {
            await connection.CloseAsync();
        }
    }
}

static async Task BaselineExistingSchemaAsync(IServiceProvider services)
{
    await BaselineInitialMigrationsIfObjectExistsAsync(
        services.GetRequiredService<SharedDbContext>(),
        "shared.system_settings");
    await BaselineInitialMigrationsIfObjectExistsAsync(
        services.GetRequiredService<IdentityDbContext>(),
        "identity.roles_permissions");
    await BaselineInitialMigrationsIfObjectExistsAsync(
        services.GetRequiredService<CatalogDbContext>(),
        "catalog.products");
    await BaselineInitialMigrationsIfObjectExistsAsync(
        services.GetRequiredService<InventoryDbContext>(),
        "inventory.locations");
    await BaselineInitialMigrationsIfObjectExistsAsync(
        services.GetRequiredService<CrmDbContext>(),
        "crm.merchants");
    await BaselineInitialMigrationsIfObjectExistsAsync(
        services.GetRequiredService<OperationsDbContext>(),
        "operations.operation_logs");
    await BaselineMigrationIfObjectExistsAsync(
        services.GetRequiredService<OperationsDbContext>(),
        "20260722170716_AddSupplyShipments",
        "operations.supply_shipments");
    await BaselineInitialMigrationsIfObjectExistsAsync(
        services.GetRequiredService<PaymentsDbContext>(),
        "payments.main_payment_logs");
    await BaselineInitialMigrationsIfObjectExistsAsync(
        services.GetRequiredService<NotificationsDbContext>(),
        "notifications.notification_logs");
    await BaselineInitialMigrationsIfObjectExistsAsync(
        services.GetRequiredService<ReportingDbContext>(),
        "reporting.export_logs");
}

static async Task BaselineInitialMigrationsIfObjectExistsAsync(DbContext dbContext, string markerObject)
{
    var initialMigrations = dbContext.Database.GetMigrations()
        .Where(migration => migration.Contains("_Initial", StringComparison.OrdinalIgnoreCase))
        .ToArray();

    if (initialMigrations.Length == 0)
    {
        return;
    }

    await dbContext.Database.ExecuteSqlRawAsync("""
        create table if not exists "__EFMigrationsHistory" (
            "MigrationId" character varying(150) not null primary key,
            "ProductVersion" character varying(32) not null
        );
        """);

    foreach (var migration in initialMigrations)
    {
        await dbContext.Database.ExecuteSqlInterpolatedAsync($"""
            insert into "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
            select {migration}, '8.0.27'
            where to_regclass({markerObject}) is not null
            on conflict ("MigrationId") do nothing;
            """);
    }
}

static async Task BaselineMigrationIfObjectExistsAsync(DbContext dbContext, string migration, string markerObject)
{
    await dbContext.Database.ExecuteSqlRawAsync("""
        create table if not exists "__EFMigrationsHistory" (
            "MigrationId" character varying(150) not null primary key,
            "ProductVersion" character varying(32) not null
        );
        """);

    await dbContext.Database.ExecuteSqlInterpolatedAsync($"""
        insert into "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
        select {migration}, '8.0.27'
        where to_regclass({markerObject}) is not null
        on conflict ("MigrationId") do nothing;
        """);
}

static Task WriteHealthResponseAsync(HttpContext context, Microsoft.Extensions.Diagnostics.HealthChecks.HealthReport report)
{
    context.Response.ContentType = "application/json";
    context.Response.Headers.CacheControl = "no-store, no-cache, must-revalidate, proxy-revalidate";
    context.Response.Headers.Pragma = "no-cache";
    context.Response.Headers.Expires = "0";

    var payload = new
    {
        status = report.Status.ToString(),
        checks = report.Entries.Select(entry => new
        {
            name = entry.Key,
            status = entry.Value.Status.ToString(),
            description = entry.Value.Description
        })
    };

    return context.Response.WriteAsync(JsonSerializer.Serialize(payload));
}

static void ValidateProductionConfiguration(IHostEnvironment environment, IConfiguration configuration, string connectionString, string jwtSecret)
{
    if (!environment.IsProduction())
    {
        return;
    }

    var weakSecretMarkers = new[]
    {
        "replace-with",
        "change-me",
        "x7kP9mQw2nRjLvBsYdHcZeAuFgTiWoNp"
    };

    if (jwtSecret.Length < 32 ||
        weakSecretMarkers.Any(marker => jwtSecret.Contains(marker, StringComparison.OrdinalIgnoreCase)))
    {
        throw new InvalidOperationException("Production Jwt:Secret must be a strong unique secret of at least 32 characters.");
    }

    var weakConnectionMarkers = new[]
    {
        "SomeStrongPassword123!",
        "change-me",
        "replace-with"
    };

    if (weakConnectionMarkers.Any(marker => connectionString.Contains(marker, StringComparison.OrdinalIgnoreCase)))
    {
        throw new InvalidOperationException("Production database connection string contains a development placeholder password.");
    }

    var keyRingPath = configuration["DataProtection:KeyRingPath"];
    if (string.IsNullOrWhiteSpace(keyRingPath) || !Path.IsPathFullyQualified(keyRingPath))
    {
        throw new InvalidOperationException("Production DataProtection:KeyRingPath must be an absolute path backed by durable storage.");
    }

    ProductionConfigurationValidator.GetValidatedCorsAllowedOrigins(
        configuration.GetSection("Cors:AllowedOrigins").Get<string[]>() ?? []);
}

public partial class Program;
