using GeneralExpenses.Api.Auth;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using GeneralExpenses.Api;
using GeneralExpenses.Api.Data;
using Microsoft.EntityFrameworkCore;
using System.Net;
using System.Security.Claims;
using System.Text.Json;
using System.Threading.RateLimiting;

var builder = WebApplication.CreateBuilder(args);
var allowHttp = builder.Environment.IsDevelopment() && builder.Configuration.GetValue<bool>("Auth:AllowHttp");
var proxyAddress = builder.Configuration["ReverseProxy:KnownProxy"];
if (!string.IsNullOrWhiteSpace(proxyAddress))
{
    if (!IPAddress.TryParse(proxyAddress, out var proxy))
        throw new InvalidOperationException("ReverseProxy:KnownProxy должен содержать IP-адрес Caddy.");
    builder.Services.Configure<ForwardedHeadersOptions>(options =>
    {
        options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
        options.KnownIPNetworks.Clear();
        options.KnownProxies.Clear();
        options.KnownProxies.Add(proxy);
    });
}
// Локальная разработка пишет логи в терминал, без доступа к журналу событий Windows.
builder.Logging.ClearProviders();
builder.Logging.AddConsole();
builder.Services.AddControllers();
builder.Services.AddSignalR();
builder.Services.AddSingleton<ReceiptUpdates>();
builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<ICurrentUser, CurrentUser>();
var authentication = builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme).AddCookie(options =>
{
    options.Cookie.Name = "porovnu.session";
    options.Cookie.HttpOnly = true;
    // Telegram Web может открывать Mini App во вложенном окне другого сайта.
    // Для HTTPS разрешаем такую cookie; изменения дополнительно защищены заголовком ниже.
    options.Cookie.SameSite = allowHttp
        ? SameSiteMode.Strict : SameSiteMode.None;
    options.Cookie.SecurePolicy = allowHttp
        ? CookieSecurePolicy.SameAsRequest : CookieSecurePolicy.Always;
    options.ExpireTimeSpan = TimeSpan.FromHours(8);
    options.SlidingExpiration = false;
    // API возвращает статус, а не HTML-перенаправление на страницу входа.
    options.Events.OnRedirectToLogin = context => { context.Response.StatusCode = 401; return Task.CompletedTask; };
    options.Events.OnRedirectToAccessDenied = context => { context.Response.StatusCode = 403; return Task.CompletedTask; };
});
if (TelegramWebLogin.Enabled(builder.Configuration))
    authentication.AddOAuth<Microsoft.AspNetCore.Authentication.OAuth.OAuthOptions, TelegramWebLogin>(
        TelegramWebLogin.SchemeName, options => TelegramWebLogin.Configure(options, builder.Configuration));
builder.Services.AddAuthorization(options => options.FallbackPolicy =
    new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build());
var protection = builder.Services.AddDataProtection().SetApplicationName("Porovnu");
if (builder.Configuration["Auth:KeysPath"] is { Length: > 0 } keysPath)
    protection.PersistKeysToFileSystem(new DirectoryInfo(keysPath));
// Строка подключения передаётся окружением; пароль не попадает в репозиторий.
var connection = builder.Configuration.GetConnectionString("Expenses")
    ?? throw new InvalidOperationException("Задайте ConnectionStrings__Expenses или запустите scripts/Start-Backend.ps1.");
builder.Services.AddDbContext<ExpensesDbContext>(options => options.UseNpgsql(connection));
builder.Services.AddHealthChecks().AddCheck<DatabaseHealthCheck>("postgres", timeout: TimeSpan.FromSeconds(5));
builder.Services.AddScoped<ReceiptStore>();
builder.Services.AddScoped<InvitationStore>();
builder.Services.AddScoped<EmailLogin>();
builder.Services.AddSingleton<PostboxMail>();
builder.Services.AddSingleton<VkNotifications>();
builder.Services.AddHttpClient("VkNotifications", c => c.Timeout = TimeSpan.FromSeconds(15)).RemoveAllLoggers()
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
builder.Services.AddHttpClient<IReceiptRecognizer, HaikuReceiptRecognizer>(c => c.Timeout = TimeSpan.FromSeconds(90))
    .RemoveAllLoggers().ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.AddPolicy("email-sign-in", context => RateLimitPartition.GetFixedWindowLimiter(
        context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 12, Window = TimeSpan.FromMinutes(5) }));
    options.AddPolicy("receipt-photos", context => RateLimitPartition.GetFixedWindowLimiter(
        context.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? context.Connection.RemoteIpAddress?.ToString() ?? "anonymous",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 12, Window = TimeSpan.FromMinutes(1) }));
    options.AddPolicy("receipt-invitations", context => RateLimitPartition.GetFixedWindowLimiter(
        context.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "anonymous",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 90, Window = TimeSpan.FromMinutes(1) }));
    options.AddPolicy("telegram-invitation-share", context => RateLimitPartition.GetFixedWindowLimiter(
        context.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "anonymous",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 15, Window = TimeSpan.FromMinutes(1) }));
});
builder.Services.AddScoped<TelegramInvitationShare>();
// Токен находится в URL Bot API, поэтому журналирование HttpClient отключено.
builder.Services.AddHttpClient("TelegramBot", c => c.Timeout = TimeSpan.FromSeconds(40))
    .RemoveAllLoggers().ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
var miniAppAddress = builder.Configuration["Telegram:MiniAppUrl"];
var runTelegramWorkers = builder.Configuration.GetValue("Telegram:RunWorkers", !string.IsNullOrWhiteSpace(miniAppAddress));
if (runTelegramWorkers)
{
    if (!Uri.TryCreate(miniAppAddress, UriKind.Absolute, out var telegramApp) || telegramApp.Scheme != Uri.UriSchemeHttps ||
        string.IsNullOrWhiteSpace(builder.Configuration["Telegram:BotToken"]))
        throw new InvalidOperationException("Для запуска Telegram задайте BotToken и HTTPS-адрес MiniAppUrl.");
    builder.Services.AddHostedService<TelegramChatBot>();
}
if (runTelegramWorkers || !string.IsNullOrWhiteSpace(builder.Configuration["Postbox:User"]) ||
    !string.IsNullOrWhiteSpace(builder.Configuration["Vk:SendToken"]))
    builder.Services.AddHostedService<SettlementSender>();
builder.Services.AddProblemDetails();
var app = builder.Build();
// Миграции выполняются явной командой, а не при каждом HTTP-запуске.
await using (var scope = app.Services.CreateAsyncScope())
{
    var db = scope.ServiceProvider.GetRequiredService<ExpensesDbContext>();
    if (args.Contains("--migrate"))
    {
        await db.Database.MigrateAsync();
        return;
    }
    var importIndex = Array.IndexOf(args, "--import-receipt");
    ReceiptDto? import = null;
    if (importIndex >= 0)
    {
        if (!app.Environment.IsDevelopment()) throw new InvalidOperationException("Команда --import-receipt доступна в Development.");
        if (importIndex + 1 >= args.Length) throw new ArgumentException("Укажите путь к JSON чека.");
        import = JsonSerializer.Deserialize<ReceiptDto>(await File.ReadAllTextAsync(args[importIndex + 1]),
            new JsonSerializerOptions(JsonSerializerDefaults.Web)) ?? throw new ArgumentException("Пустой JSON чека.");
    }
    if (app.Environment.IsDevelopment()) await ReceiptStore.InitializeAsync(db, import);
    else if ((await db.Database.GetPendingMigrationsAsync()).Any())
        throw new InvalidOperationException("Примените миграции командой --migrate перед запуском API.");
    if (importIndex >= 0) return;
}
if (!string.IsNullOrWhiteSpace(proxyAddress)) app.UseForwardedHeaders();
app.UseExceptionHandler();
// В режиме Telegram preview --webroot указывает на результат сборки React.
// Стартовая страница нужна до входа, поэтому статика подключается до авторизации API.
if (Directory.Exists(app.Environment.WebRootPath))
{
    app.UseDefaultFiles();
    app.UseStaticFiles();
}
// Браузер не может отправить этот заголовок с чужого сайта без разрешения CORS.
// CORS не включён: интерфейс и API обслуживаются с одного origin (в dev — proxy Vite).
const string receiptHubPath = "/hubs/receipts";
var miniAppOrigin = Uri.TryCreate(miniAppAddress, UriKind.Absolute, out var miniAppUrl)
    ? miniAppUrl.GetLeftPart(UriPartial.Authority) : null;
app.Use(async (context, next) =>
{
    // CORS не проверяет WebSocket. Разрешаем браузеру подключиться только с адреса приложения.
    // У Telegram-предпросмотра внешний HTTPS заканчивается на туннеле.
    if (context.Request.Path.StartsWithSegments(receiptHubPath) &&
        context.Request.Headers.TryGetValue("Origin", out var origins))
    {
        var origin = origins.ToString();
        if (origin != $"{context.Request.Scheme}://{context.Request.Host}" && origin != miniAppOrigin)
        {
            context.Response.StatusCode = 403;
            return;
        }
    }
    if (context.Request.Path.StartsWithSegments("/api"))
    {
        context.Response.Headers.CacheControl = "no-store";
        if (context.Request.Path != "/api/notifications/vk/callback" &&
            !HttpMethods.IsGet(context.Request.Method) && !HttpMethods.IsHead(context.Request.Method) &&
            context.Request.Headers["X-Requested-With"] != "Porovnu")
        {
            context.Response.StatusCode = 403;
            await context.Response.WriteAsJsonAsync(new { title = "Запрос должен поступать из приложения." });
            return;
        }
    }
    await next();
});
app.UseAuthentication();
app.UseAuthorization();
app.UseRateLimiter();
app.MapHealthChecks("/health").AllowAnonymous();
app.MapControllers();
app.MapHub<ReceiptHub>(receiptHubPath, options => options.CloseOnAuthenticationExpiration = true);
app.Run();
