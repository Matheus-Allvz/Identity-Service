using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using IdentityService.Modules.M00Transversal;
using IdentityService.Modules.M00Transversal.Auth;
using IdentityService.Modules.M00Transversal.Redis;
using IdentityService.Modules.M01Login;
using IdentityService.Modules.M02Refresh;
using IdentityService.Modules.M07Chaves;
using IdentityService.Modules.M07Chaves.Interface;
using IdentityService.Modules.M08Acessos;
using IdentityService.Modules.M11Esquema;
using IdentityService.Modules.M11Esquema.Persistence.Enums;
using IdentityService.Tests.Fixtures;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IdentityService.Tests;

// QW-02 / EP-11: GET /api/v1/auth/me
[Trait("Fase", "F06")]
[Collection("SharedContainers")]
public class AuthMeTests
{
    private readonly TestcontainersFixture _fixture;
    private readonly TestSigningKey _signingKey = new("key-2026-01");
    private readonly TestTimeProvider _timeProvider = new(new DateTimeOffset(2026, 11, 2, 22, 0, 0, TimeSpan.Zero));

    public AuthMeTests(TestcontainersFixture fixture)
    {
        _fixture = fixture;
    }

    private WebApplication CreateTestApp()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddRouting();

        builder.Configuration["DB_CONNECTION_STRING"] = _fixture.GetConnectionString();
        builder.Configuration["REDIS_CONNECTION_STRING"] = _fixture.GetRedisConnectionString();

        builder.Services.AddSingleton<ISigningKey>(_signingKey);
        builder.Services.AddSingleton<TimeProvider>(_timeProvider);

        builder.Services.AddM00Transversal(builder.Configuration);
        builder.Services.AddM01Login();
        builder.Services.AddM02Refresh();
        builder.Services.AddM07Chaves();
        builder.Services.AddM08Acessos();
        builder.Services.AddM11Esquema(builder.Configuration);

        var app = builder.Build();
        app.UseM00Transversal();
        app.MapM01Login();
        return app;
    }

    private IssuedToken Issue(AccessTokenClaims claims) =>
        new TokenIssuer(_signingKey, _timeProvider, new ConfigurationBuilder().Build()).Issue(claims);

    private static async Task<(HttpResponseMessage Response, JsonElement Body)> GetMeAsync(HttpClient client, string? token, string path = "/api/v1/auth/me")
    {
        var req = new HttpRequestMessage(HttpMethod.Get, path);
        if (token != null)
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        var response = await client.SendAsync(req);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        return (response, body);
    }

    [Theory(Timeout = 60000)]
    [InlineData(PlatformRole.NONE)]
    [InlineData(PlatformRole.PLATFORM_ADMIN)]
    public async Task CA_QW02_1_DevolveClaimsDoTokenENoStore(PlatformRole role)
    {
        var userId = Guid.NewGuid();
        var issued = Issue(new AccessTokenClaims(userId, Guid.NewGuid(), role));

        await using var app = CreateTestApp();
        await app.StartAsync();
        var (response, body) = await GetMeAsync(app.GetTestClient(), issued.AccessToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl!.NoStore);
        Assert.Equal(["sub", "platform_role", "jti", "iat", "exp"], body.EnumerateObject().Select(p => p.Name));
        Assert.Equal(userId.ToString("D"), body.GetProperty("sub").GetString());
        Assert.Equal(role.ToString(), body.GetProperty("platform_role").GetString());
        Assert.Equal(issued.Jti, body.GetProperty("jti").GetString());
        Assert.Equal(issued.Iat, body.GetProperty("iat").GetInt64());
        Assert.Equal(issued.Exp, body.GetProperty("exp").GetInt64());
    }

    [Theory(Timeout = 60000)]
    [InlineData("/api/v1/auth/me")]
    [InlineData("/api/v1/auth/me/")]
    public async Task CA_QW02_4_SemAuthorization_Devolve401Problem(string path)
    {
        await using var app = CreateTestApp();
        await app.StartAsync();
        var (response, body) = await GetMeAsync(app.GetTestClient(), null, path);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType!.MediaType);
        Assert.Equal("ERR-AUTH-002", body.GetProperty("code").GetString());
    }

    [Fact(Timeout = 60000)]
    public async Task CA_QW02_5_JtiRevogado_Devolve401()
    {
        var issued = Issue(new AccessTokenClaims(Guid.NewGuid(), Guid.NewGuid(), PlatformRole.NONE));

        await using var app = CreateTestApp();
        await app.StartAsync();
        using (var scope = app.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<IDenylist>().RevokeJtiAsync(issued.Jti, issued.Exp);
        }

        var (response, body) = await GetMeAsync(app.GetTestClient(), issued.AccessToken);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("ERR-AUTH-002", body.GetProperty("code").GetString());
    }
}
