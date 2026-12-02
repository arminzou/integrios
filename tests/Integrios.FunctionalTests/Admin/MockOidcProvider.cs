using System.Collections.Concurrent;
using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Integrios.FunctionalTests.Admin;

internal sealed class MockOidcProvider : IAsyncDisposable
{
    public const string AliceIssuerId = "alice";
    public const string BobIssuerId = "bob";
    public const string AliceSubject = "alice-subject";
    public const string BobSubject = "bob-subject";
    public const string AliceDisplayName = "Alice Operator";
    public const string BobDisplayName = "Bob Operator";
    public const string SharedEmail = "shared@example.test";
    public const string ClientId = "integrios-admin";
    public const string ClientSecret = "integrios-admin-secret";

    private readonly RSA rsa = RSA.Create(2048);
    private readonly ConcurrentDictionary<string, Authorization> codes = new();
    private readonly ConcurrentDictionary<string, string> accessTokens = new();
    private WebApplication? app;

    public string Authority(string issuerId) => $"{app!.Urls.Single()}/{issuerId}";

    public async Task StartAsync()
    {
        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        app = builder.Build();

        foreach (string issuerId in new[] { AliceIssuerId, BobIssuerId })
        {
            var issuer = app.MapGroup($"/{issuerId}");
            issuer.MapGet("/.well-known/openid-configuration", () => Results.Json(new
            {
                issuer = Authority(issuerId),
                authorization_endpoint = $"{Authority(issuerId)}/authorize",
                token_endpoint = $"{Authority(issuerId)}/token",
                userinfo_endpoint = $"{Authority(issuerId)}/userinfo",
                jwks_uri = $"{Authority(issuerId)}/jwks",
                response_types_supported = new[] { "code" },
                subject_types_supported = new[] { "public" },
                id_token_signing_alg_values_supported = new[] { SecurityAlgorithms.RsaSha256 },
                code_challenge_methods_supported = new[] { "S256" },
            }));
            issuer.MapGet("/jwks", GetSigningKeys);
            issuer.MapGet("/authorize", (HttpRequest request) => Authorize(issuerId, request));
            issuer.MapPost("/token", (HttpRequest request) => ExchangeAsync(issuerId, request));
            issuer.MapGet("/userinfo", (HttpRequest request) =>
                accessTokens.TryGetValue(request.Headers.Authorization.ToString(), out string? tokenIssuer)
                    && tokenIssuer == issuerId
                    ? Results.Json(Profile(issuerId))
                    : Results.Unauthorized());
        }

        await app.StartAsync();
    }

    private IResult GetSigningKeys()
    {
        RSAParameters key = rsa.ExportParameters(false);
        return Results.Json(new
        {
            keys = new[]
            {
                new { kty = "RSA", kid = "test-key", n = Base64UrlEncoder.Encode(key.Modulus!), e = Base64UrlEncoder.Encode(key.Exponent!) },
            },
        });
    }

    private IResult Authorize(string issuerId, HttpRequest request)
    {
        var query = request.Query;
        string redirectUri = query["redirect_uri"].ToString();
        if (redirectUri != "https://localhost/auth/callback"
            || query["client_id"] != ClientId || query["response_type"] != "code"
            || query["code_challenge_method"] != "S256" || string.IsNullOrEmpty(query["code_challenge"])
            || string.IsNullOrEmpty(query["nonce"]))
            return Results.BadRequest();

        string code = Guid.NewGuid().ToString("N");
        codes[code] = new Authorization(issuerId, redirectUri, query["nonce"].ToString(), query["code_challenge"].ToString());
        return Results.Redirect(QueryHelpers.AddQueryString(redirectUri, new Dictionary<string, string?>
        {
            ["code"] = code,
            ["state"] = query["state"].ToString(),
        }));
    }

    private async Task<IResult> ExchangeAsync(string issuerId, HttpRequest request)
    {
        var form = await request.ReadFormAsync();
        string challenge = Base64UrlEncoder.Encode(SHA256.HashData(Encoding.ASCII.GetBytes(form["code_verifier"].ToString())));
        if (form["client_id"] != ClientId || form["client_secret"] != ClientSecret
            || form["grant_type"] != "authorization_code"
            || !codes.TryRemove(form["code"].ToString(), out Authorization? authorization)
            || authorization.IssuerId != issuerId || form["redirect_uri"] != authorization.RedirectUri
            || challenge != authorization.Challenge)
            return Results.BadRequest(new { error = "invalid_grant" });

        var claims = Profile(issuerId);
        claims["nonce"] = authorization.Nonce;
        string idToken = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = Authority(issuerId),
            Audience = ClientId,
            Subject = new ClaimsIdentity(claims.Select(claim => new Claim(claim.Key, claim.Value))),
            SigningCredentials = new SigningCredentials(new RsaSecurityKey(rsa) { KeyId = "test-key" }, SecurityAlgorithms.RsaSha256),
        });
        string accessToken = Guid.NewGuid().ToString("N");
        accessTokens[$"Bearer {accessToken}"] = issuerId;
        return Results.Json(new { access_token = accessToken, token_type = "Bearer", id_token = idToken });
    }

    private static Dictionary<string, string> Profile(string issuerId) => new()
    {
        ["sub"] = issuerId == AliceIssuerId ? AliceSubject : BobSubject,
        ["name"] = issuerId == AliceIssuerId ? AliceDisplayName : BobDisplayName,
        ["email"] = SharedEmail,
    };

    public async ValueTask DisposeAsync()
    {
        if (app is not null)
        {
            await app.StopAsync();
            await app.DisposeAsync();
        }

        rsa.Dispose();
    }

    private sealed record Authorization(string IssuerId, string RedirectUri, string Nonce, string Challenge);
}
