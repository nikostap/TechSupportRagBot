using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting.StaticWebAssets;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Amazon.Runtime;
using Amazon.S3;
using TechSupportRagBot.Data;
using TechSupportRagBot.Hubs;
using TechSupportRagBot.Models;
using TechSupportRagBot.Services;

DotEnvLoader.LoadForLocalDevelopment();
var builder = WebApplication.CreateBuilder(args);

StaticWebAssetsLoader.UseStaticWebAssets(builder.Environment, builder.Configuration);

builder.Logging.ClearProviders();
builder.Logging.AddConsole();
builder.Logging.AddDebug();

var videoMaxUploadMb = builder.Configuration.GetValue("VideoProcessing:MaxUploadSizeMb", 200);
var videoMaxRequestBytes = (videoMaxUploadMb + 20) * 1024L * 1024L;
builder.WebHost.ConfigureKestrel(options =>
{
    options.Limits.MaxRequestBodySize = videoMaxRequestBytes;
});
builder.Services.Configure<FormOptions>(options =>
{
    options.MultipartBodyLengthLimit = videoMaxRequestBytes;
});
builder.Services.Configure<IISServerOptions>(options =>
{
    options.MaxRequestBodySize = videoMaxRequestBytes;
});
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    var proxyAddresses = builder.Configuration.GetSection("ReverseProxy:KnownProxies").Get<string[]>() ?? [];
    foreach (var address in proxyAddresses)
    {
        if (System.Net.IPAddress.TryParse(address, out var parsed)) options.KnownProxies.Add(parsed);
    }
});

var dataProtectionKeysPath = Path.Combine(builder.Environment.ContentRootPath, "App_Data", "DataProtectionKeys");
Directory.CreateDirectory(dataProtectionKeysPath);
builder.Services
    .AddDataProtection()
    .PersistKeysToFileSystem(new DirectoryInfo(dataProtectionKeysPath))
    .SetApplicationName("ClassEngineeringSupport");

var connectionString = builder.Configuration.GetConnectionString("DefaultConnection")
    ?? throw new InvalidOperationException("Connection string 'DefaultConnection' not found.");

var databaseProvider = builder.Configuration.GetValue("Database:Provider", "Postgres");
builder.Services.AddDbContext<ApplicationDbContext>(options =>
{
    if (databaseProvider.Equals("Sqlite", StringComparison.OrdinalIgnoreCase))
    {
        options.UseSqlite(connectionString);
    }
    else
    {
        options.UseNpgsql(connectionString);
    }

    options.ConfigureWarnings(warnings =>
        warnings.Ignore(RelationalEventId.PendingModelChangesWarning));
});

// Подключаем систему пользователей Identity.
//
// Важно:
// Используем ApplicationUser, а не IdentityUser,
// потому что ApplicationUser — это наш расширенный пользователь
// с дополнительными полями, например FullName и CreatedAt.
//
// AddRoles<IdentityRole>() добавляет поддержку ролей:
// Admin, Operator, Client.
builder.Services
    .AddDefaultIdentity<ApplicationUser>(options =>
    {
        // Пока отключаем обязательное подтверждение email,
        // чтобы на этапе разработки можно было сразу входить в систему.
        options.SignIn.RequireConfirmedAccount = false;
        options.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(15);
        options.Lockout.MaxFailedAccessAttempts = 5;
        options.Lockout.AllowedForNewUsers = true;
    })
    .AddRoles<IdentityRole>()
    .AddEntityFrameworkStores<ApplicationDbContext>();

// Подключаем Razor Pages.
// На них будем делать админку, кабинет клиента и кабинет оператора.
builder.Services.AddRazorPages();
builder.Services.AddControllers();
builder.Services.AddSignalR();
builder.Services.Configure<RagOptions>(builder.Configuration.GetSection("Rag"));
builder.Services.Configure<OpenAiOptions>(builder.Configuration.GetSection("OpenAI"));
builder.Services.Configure<DeepSeekOptions>(builder.Configuration.GetSection("DeepSeek"));
builder.Services.Configure<QwenOptions>(builder.Configuration.GetSection("Qwen"));
builder.Services.Configure<AiTunnelOptions>(builder.Configuration.GetSection("AiTunnel"));
builder.Services.Configure<LibreTranslateOptions>(builder.Configuration.GetSection("LibreTranslate"));
builder.Services.Configure<FastTextLanguageOptions>(builder.Configuration.GetSection("FastTextLanguage"));
builder.Services.Configure<VideoProcessingOptions>(builder.Configuration.GetSection("VideoProcessing"));
builder.Services.Configure<StorageOptions>(builder.Configuration.GetSection("Storage"));
builder.Services.AddSingleton<IAmazonS3>(services =>
{
    var options = services.GetRequiredService<Microsoft.Extensions.Options.IOptions<StorageOptions>>().Value.S3;
    AWSCredentials credentials = string.IsNullOrWhiteSpace(options.AccessKey) || string.IsNullOrWhiteSpace(options.SecretKey)
        ? new AnonymousAWSCredentials()
        : new BasicAWSCredentials(options.AccessKey, options.SecretKey);
    return new AmazonS3Client(credentials, new AmazonS3Config
    {
        ServiceURL = options.ServiceUrl,
        AuthenticationRegion = options.Region,
        ForcePathStyle = true
    });
});
builder.Services.AddHttpClient<OllamaClient>();
builder.Services.AddHttpClient<QdrantKnowledgeClient>();
builder.Services.AddHttpClient<ChatTranslationService>();
builder.Services.AddHttpClient("Recaptcha", client => client.Timeout = TimeSpan.FromSeconds(5));
builder.Services.AddSingleton<LanguageDetectionService>();
builder.Services.AddScoped<DocumentTextExtractor>();
builder.Services.AddScoped<DocumentEnrichmentService>();
builder.Services.AddSingleton<DocumentTypeDetector>();
builder.Services.AddScoped<KnowledgeIngestionService>();
builder.Services.AddScoped<ComponentCatalogService>();
builder.Services.AddScoped<SupportBotService>();
builder.Services.AddSingleton<BotTestProgressStore>();
builder.Services.AddScoped<TicketDeletionService>();
builder.Services.AddScoped<AccountDeactivationService>();
builder.Services.AddScoped<ChatMessageDeletionService>();
builder.Services.AddScoped<KnowledgeFtsService>();
builder.Services.AddScoped<SmtpEmailSender>();
builder.Services.AddScoped<IEmailSender>(services => services.GetRequiredService<SmtpEmailSender>());
builder.Services.AddScoped<AccountWelcomeEmailService>();
builder.Services.AddScoped<LicenseMailService>();
builder.Services.AddScoped<ClientAutomationService>();
builder.Services.AddMemoryCache();
builder.Services.AddSingleton<PasswordRecoveryThrottle>();
builder.Services.AddScoped<PasswordRecoveryService>();
builder.Services.AddScoped<SystemSettingsService>();
builder.Services.AddScoped<ResolvedTicketKnowledgeService>();
builder.Services.AddScoped<TicketClosingService>();
builder.Services.AddScoped<TicketWritingService>();
builder.Services.AddScoped<TicketBotService>();
builder.Services.AddScoped<QAService>();
builder.Services.AddScoped<OperatorTimeTrackingService>();
builder.Services.AddHttpClient<WorkCalendarService>(client => client.Timeout = TimeSpan.FromSeconds(20));
builder.Services.AddScoped<EmailNotificationService>();
builder.Services.AddScoped<BrowserPushService>();
builder.Services.AddScoped<EmailNotificationRulesService>();
builder.Services.AddScoped<AccessProfileService>();
builder.Services.AddScoped<FileStorageService>();
builder.Services.AddSingleton<FileUploadValidationService>();
builder.Services.AddScoped<LegacyFileStorageMigrationService>();
builder.Services.AddScoped<ChatTicketAccessService>();
builder.Services.AddScoped<IVideoProcessingService, VideoProcessingService>();
builder.Services.AddSingleton<IBackgroundTaskQueue, BackgroundTaskQueue>();
builder.Services.AddSingleton<RagAuditLogger>();
builder.Services.AddSingleton<PreparedManualService>();
builder.Services.AddScoped<ApiUsageService>();
builder.Services.AddScoped<IRagSearchService, RagSearchService>();
builder.Services.AddHostedService<TicketAutoCloseService>();
builder.Services.AddHostedService<TicketBotBackgroundService>();
builder.Services.AddHostedService<VideoProcessingBackgroundService>();
builder.Services.AddHostedService<DocumentIndexBackgroundService>();
builder.Services.AddHostedService<QaIndexRetryBackgroundService>();
builder.Services.AddHostedService<EmbeddingIndexBackgroundService>();
builder.Services.AddHostedService<EmailNotificationBackgroundService>();

var app = builder.Build();

app.UseForwardedHeaders();

// Не показываем посетителям страницы исключений ни в одной среде.
// Подробности остаются в серверном журнале.
app.UseExceptionHandler("/Error");
if (!app.Environment.IsDevelopment())
{
    app.UseHsts();
}

// Перенаправляем HTTP на HTTPS.
// Для локального публичного теста за роутером можно отключить через:
// Security__UseHttpsRedirection=false
if (builder.Configuration.GetValue("Security:UseHttpsRedirection", true))
{
    app.UseHttpsRedirection();
}

// Старое публичное хранилище больше никогда не должно обслуживаться как статика.
app.Use(async (context, next) =>
{
    if (context.Request.Path.StartsWithSegments("/uploads"))
    {
        context.Response.StatusCode = StatusCodes.Status404NotFound;
        return;
    }

    await next();
});

// Подключаем маршрутизацию.
app.UseStaticFiles();

app.Use(async (context, next) =>
{
    var isMultipartPost = HttpMethods.IsPost(context.Request.Method)
        && (context.Request.ContentType?.Contains("multipart/form-data", StringComparison.OrdinalIgnoreCase) ?? false);

    try
    {
        await next();
    }
    catch (Exception ex) when (isMultipartPost)
    {
        var auditLogger = context.RequestServices.GetRequiredService<RagAuditLogger>();
        await auditLogger.WriteAsync("MultipartUploadException", new
        {
            path = context.Request.Path.Value,
            query = context.Request.QueryString.Value,
            contentType = context.Request.ContentType,
            contentLength = context.Request.ContentLength,
            exceptionType = ex.GetType().FullName,
            message = ex.Message
        }, context.TraceIdentifier);
        throw;
    }
    finally
    {
        if (isMultipartPost && context.Response.StatusCode >= 400)
        {
            var auditLogger = context.RequestServices.GetRequiredService<RagAuditLogger>();
            await auditLogger.WriteAsync("MultipartUploadRejected", new
            {
                path = context.Request.Path.Value,
                query = context.Request.QueryString.Value,
                contentType = context.Request.ContentType,
                contentLength = context.Request.ContentLength,
                statusCode = context.Response.StatusCode
            }, context.TraceIdentifier);
        }
    }
});

app.UseStatusCodePagesWithReExecute("/Identity/Account/AccessDenied");
app.Use(async (context, next) =>
{
    await next();
    var feature = context.Features.Get<IStatusCodePagesFeature>();
    if (feature != null && (context.Response.StatusCode != StatusCodes.Status403Forbidden
        || IsJsonRequest(context.Request) || context.Request.Path.StartsWithSegments("/api")
        || context.Request.Path.StartsWithSegments("/hubs")))
        feature.Enabled = false;
});

app.UseRouting();

// Подключаем аутентификацию.
// Она должна идти перед авторизацией, чтобы приложение знало, кто вошёл в систему.
app.UseAuthentication();

// Подключаем авторизацию.
// Без этого атрибуты [Authorize] работать не будут.
app.UseAuthorization();

app.Use(async (context, next) =>
{
    if (context.User.Identity?.IsAuthenticated == true)
    {
        var userManager = context.RequestServices.GetRequiredService<UserManager<ApplicationUser>>();
        var currentUser = await userManager.GetUserAsync(context.User);
        if (currentUser == null || AccountDeactivationService.IsDisabled(currentUser))
        {
            await context.SignOutAsync(IdentityConstants.ApplicationScheme);
            context.Response.Redirect("/Identity/Account/Login");
            return;
        }

        var permission = AccessProfileService.PermissionForPath(context.Request.Path);
        if (!string.IsNullOrWhiteSpace(permission))
        {
            var access = context.RequestServices.GetRequiredService<AccessProfileService>();
            if (!await access.IsAllowedAsync(context.User, permission, context.RequestAborted))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                if (IsJsonRequest(context.Request))
                    await context.Response.WriteAsJsonAsync(new { ok = false, error = UiText.T(context, "AccessDenied") },
                        context.RequestAborted);
                return;
            }
        }
    }

    await next();
});

app.Use(async (context, next) =>
{
    if (context.User.Identity?.IsAuthenticated == true)
    {
        var path = context.Request.Path;
        var isAllowedPath = path.StartsWithSegments("/Identity/Account/ChangePassword")
            || path.StartsWithSegments("/Identity/Account/Logout")
            || path.StartsWithSegments("/Identity/Account/AccessDenied")
            || path.StartsWithSegments("/css")
            || path.StartsWithSegments("/js")
            || path.StartsWithSegments("/lib")
            || path.StartsWithSegments("/favicon.ico");

        if (!isAllowedPath)
        {
            var userManager = context.RequestServices.GetRequiredService<UserManager<ApplicationUser>>();
            var user = await userManager.GetUserAsync(context.User);
            if (user?.MustChangePassword == true)
            {
                context.Response.Redirect("/Identity/Account/ChangePassword");
                return;
            }
        }
    }

    await next();
});

// Подключаем статические файлы и Razor Pages.
app.MapStaticAssets();

app.MapRazorPages()
   .WithStaticAssets();

app.MapControllers();
app.MapHub<ChatHub>("/hubs/chat");

// Перед запуском приложения создаём стартовые роли и администратора.
// Это выполнится один раз при первом запуске,
// а при последующих запусках просто проверит, что всё уже существует.
using (var scope = app.Services.CreateScope())
{
    var services = scope.ServiceProvider;

    await services.GetRequiredService<ApplicationDbContext>().Database.MigrateAsync();
    await services.GetRequiredService<LegacyFileStorageMigrationService>().MigrateAsync();
    await TechSupportRagBot.Services.DbInitializer.SeedAsync(services);
    await services.GetRequiredService<SystemSettingsService>().SeedDefaultsAsync();
    var accessProfiles = services.GetRequiredService<AccessProfileService>();
    await accessProfiles.SaveProfilesAsync(await accessProfiles.GetProfilesAsync());
    await accessProfiles.MigrateClientProfilesAsync();
    await accessProfiles.FillMissingUserProfilesAsync();
    await services.GetRequiredService<KnowledgeIngestionService>().EnsureVectorIndexCompatibleAsync();
    if (builder.Configuration.GetValue("Rag:RebuildFtsOnStartup", false))
    {
        await services.GetRequiredService<KnowledgeFtsService>().RebuildAsync();
    }
    if (builder.Configuration.GetValue("Rag:ReindexOnStartup", false))
    {
        await services.GetRequiredService<KnowledgeIngestionService>().ReindexAllDocumentsAsync();
    }
}

// Запускаем веб-приложение.
app.Run();


static bool IsJsonRequest(HttpRequest request) =>
    request.Headers.Accept.ToString().Contains("application/json", StringComparison.OrdinalIgnoreCase)
    || string.Equals(request.Headers.XRequestedWith, "XMLHttpRequest", StringComparison.OrdinalIgnoreCase);
