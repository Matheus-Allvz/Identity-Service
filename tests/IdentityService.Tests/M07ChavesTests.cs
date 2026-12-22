using System.Net;
using System.Text.Json;
using IdentityService.Modules.M00Transversal.Auth;
using IdentityService.Modules.M00Transversal.Errors;
using IdentityService.Modules.M07Chaves;
using IdentityService.Modules.M07Chaves.Interface;
using IdentityService.Modules.M11Esquema.Persistence.Enums;
using IdentityService.Tests.Fixtures;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using Xunit;

namespace IdentityService.Tests;

[Trait("Fase", "F00")]
public class M07ChavesTests
{
    private readonly TestSigningKey _signingKey = new("key-2026-01");
    private readonly TestTimeProvider _timeProvider = new(new DateTimeOffset(2026, 11, 2, 22, 0, 0, TimeSpan.Zero));
    private readonly IConfiguration _configuration = new ConfigurationBuilder().Build();

    private TokenIssuer CreateIssuer(ISigningKey? signingKey = null)
    {
        return new TokenIssuer(signingKey ?? _signingKey, _timeProvider, _configuration);
    }

    [Fact(Timeout = 60000)]
    public async Task CA_11_1_Borda_EmissaoTokenAcesso()
    {
        var issuer = CreateIssuer();
        var sub = Guid.NewGuid();
        var familyId = Guid.NewGuid();

        var claims = new AccessTokenClaims(Sub: sub, FamilyId: familyId, PlatformRole: PlatformRole.NONE);

        var token = issuer.Issue(claims);

        Assert.NotNull(token.AccessToken);
        Assert.Equal(token.Iat + 900, token.Exp);

        var parts = token.AccessToken.Split('.');
        using var headerDoc = JsonDocument.Parse(Base64UrlEncoder.Decode(parts[0]));
        using var payloadDoc = JsonDocument.Parse(Base64UrlEncoder.Decode(parts[1]));

        Assert.Equal("RS256", headerDoc.RootElement.GetProperty("alg").GetString());
        Assert.Equal("key-2026-01", headerDoc.RootElement.GetProperty("kid").GetString());
        Assert.True(headerDoc.RootElement.TryGetProperty("typ", out var typElem) && typElem.GetString() == "JWT", headerDoc.RootElement.GetRawText());
        Assert.Equal(sub.ToString("D"), payloadDoc.RootElement.GetProperty("sub").GetString());
        Assert.Equal(token.Jti, payloadDoc.RootElement.GetProperty("jti").GetString());
        Assert.Equal(token.Iat, payloadDoc.RootElement.GetProperty("iat").GetInt64());
        Assert.Equal(token.Exp, payloadDoc.RootElement.GetProperty("exp").GetInt64());
        Assert.Equal("NONE", payloadDoc.RootElement.GetProperty("platform_role").GetString());
        await Task.CompletedTask;
    }

    [Fact(Timeout = 60000)]
    public async Task CA_11_5_Borda_ValidacaoInvariantes_TokenOrdinario()
    {
        var issuer = CreateIssuer();

        var familyId = Guid.NewGuid();
        var validClaims = new AccessTokenClaims(Sub: Guid.NewGuid(), FamilyId: familyId, PlatformRole: PlatformRole.NONE);
        var token = issuer.Issue(validClaims);
        var parts = token.AccessToken.Split('.');
        using var payloadDoc = JsonDocument.Parse(Base64UrlEncoder.Decode(parts[1]));

        Assert.Equal(familyId.ToString("D"), payloadDoc.RootElement.GetProperty("fid").GetString());
        Assert.False(payloadDoc.RootElement.TryGetProperty("act", out _));
        await Task.CompletedTask;
    }

    [Fact(Timeout = 60000)]
    public async Task CA_11_7_Borda_RejeicaoChaveAssinaturaInvalida_OuIndisponivel()
    {
        var brokenKey = new TestSigningKey("broken-key") { ThrowOnKeyAccess = true };
        var issuer = CreateIssuer(brokenKey);

        var claims = new AccessTokenClaims(Sub: Guid.NewGuid(), FamilyId: Guid.NewGuid(), PlatformRole: PlatformRole.NONE);

        var ex = Assert.Throws<System.Security.Cryptography.CryptographicException>(() => issuer.Issue(claims));
        Assert.NotNull(ex);
        await Task.CompletedTask;
    }

    [Fact(Timeout = 60000)]
    public async Task CA_11_8_Borda_ExposicaoChavesPublicas_EndpointJwks()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddRouting();
        builder.Services.AddSingleton<ISigningKey>(_signingKey);
        builder.Services.AddM07Chaves();

        await using var app = builder.Build();
        app.UseRouting();
        app.MapM07Chaves();
        await app.StartAsync();

        var client = app.GetTestClient();
        var response = await client.GetAsync("/.well-known/jwks.json");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("public, max-age=3600, stale-while-revalidate=86400", response.Headers.CacheControl?.ToString());

        var json = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(json);
        var keys = doc.RootElement.GetProperty("keys");
        Assert.Equal(1, keys.GetArrayLength());

        var key = keys[0];
        Assert.Equal("RSA", key.GetProperty("kty").GetString());
        Assert.Equal("sig", key.GetProperty("use").GetString());
        Assert.Equal("RS256", key.GetProperty("alg").GetString());
        Assert.Equal("key-2026-01", key.GetProperty("kid").GetString());
        Assert.False(string.IsNullOrEmpty(key.GetProperty("n").GetString()));
        Assert.False(string.IsNullOrEmpty(key.GetProperty("e").GetString()));
    }
}
