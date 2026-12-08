using System.IdentityModel.Tokens.Jwt;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using GeneralExpenses.Api.Data;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OAuth;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;

namespace GeneralExpenses.Api.Auth;

public sealed class TelegramWebLogin(IOptionsMonitor<OAuthOptions> options, ILoggerFactory logger, UrlEncoder encoder)
    : OAuthHandler<OAuthOptions>(options, logger, encoder)
{
    public const string SchemeName = "TelegramWeb";
    private const string Issuer = "https://oauth.telegram.org";

    public static bool Enabled(IConfiguration configuration) =>
        !string.IsNullOrWhiteSpace(configuration["Auth:TelegramClientId"]) &&
        !string.IsNullOrWhiteSpace(configuration["Auth:TelegramClientSecret"]);

    public static void Configure(OAuthOptions options, IConfiguration configuration)
    {
        options.SignInScheme = CookieAuthenticationDefaults.AuthenticationScheme;
        options.ClientId = configuration["Auth:TelegramClientId"]!;
        options.ClientSecret = configuration["Auth:TelegramClientSecret"]!;
        options.CallbackPath = "/signin-telegram";
        options.AuthorizationEndpoint = Issuer + "/auth";
        options.TokenEndpoint = Issuer + "/token";
        options.UsePkce = true;
        options.Scope.Add("openid");
        options.Scope.Add("profile");
        options.Scope.Add("telegram:bot_access");
        options.Events.OnRemoteFailure = context =>
        {
            context.HandleResponse();
            context.Response.Redirect(context.Properties?.RedirectUri == "/?notify=telegram"
                ? "/?notify=telegram&login=telegram-failed" : "/?login=telegram-failed");
            return Task.CompletedTask;
        };
    }

    protected override async Task<OAuthTokenResponse> ExchangeCodeAsync(OAuthCodeExchangeContext context)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, Options.TokenEndpoint);
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes(Options.ClientId + ":" + Options.ClientSecret)));
        request.Content = new FormUrlEncodedContent(new Dictionary<string, string?>
        {
            ["grant_type"] = "authorization_code", ["code"] = context.Code, ["client_id"] = Options.ClientId,
            ["redirect_uri"] = context.RedirectUri, ["code_verifier"] = context.Properties.Items[OAuthConstants.CodeVerifierKey]
        });
        using var response = await Backchannel.SendAsync(request, Context.RequestAborted);
        return response.IsSuccessStatusCode
            ? OAuthTokenResponse.Success(JsonDocument.Parse(await response.Content.ReadAsStringAsync(Context.RequestAborted)))
            : OAuthTokenResponse.Failed(new AuthenticationFailureException("Telegram не подтвердил вход."));
    }

    protected override async Task<AuthenticationTicket> CreateTicketAsync(ClaimsIdentity identity,
        AuthenticationProperties properties, OAuthTokenResponse tokens)
    {
        var ct = Context.RequestAborted;
        var jwks = new JsonWebKeySet(await Backchannel.GetStringAsync(Issuer + "/.well-known/jwks.json", ct));
        if (tokens.Response is null || !tokens.Response.RootElement.TryGetProperty("id_token", out var jwt))
            throw new AuthenticationFailureException("Telegram не прислал данные аккаунта.");
        var principal = new JwtSecurityTokenHandler { MapInboundClaims = false }.ValidateToken(jwt.GetString(),
            new TokenValidationParameters
            {
                ValidAudience = Options.ClientId, ValidIssuer = Issuer, IssuerSigningKeys = jwks.GetSigningKeys(),
                ValidAlgorithms = [SecurityAlgorithms.RsaSha256, SecurityAlgorithms.EcdsaSha256],
                ClockSkew = TimeSpan.FromMinutes(1)
            }, out _);
        if (!long.TryParse(principal.FindFirstValue("id"), out var id) || id <= 0)
            throw new AuthenticationFailureException("Telegram не прислал ID аккаунта.");
        var db = Context.RequestServices.GetRequiredService<ExpensesDbContext>();
        await TelegramUsers.SaveAsync(db, new VerifiedTelegramUser(id, principal.FindFirstValue("name") ?? "Участник",
            principal.FindFirstValue("preferred_username")), ct);
        identity.AddClaim(new Claim(ClaimTypes.NameIdentifier, id.ToString()));
        return new AuthenticationTicket(new ClaimsPrincipal(identity), properties, Scheme.Name);
    }
}
