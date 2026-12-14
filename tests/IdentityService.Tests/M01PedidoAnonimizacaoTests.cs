using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using IdentityService.Modules.M00Transversal;
using IdentityService.Modules.M00Transversal.Auth;
using IdentityService.Modules.M01Login;
using IdentityService.Modules.M07Chaves;
using IdentityService.Modules.M07Chaves.Interface;
using IdentityService.Modules.M11Esquema;
using IdentityService.Modules.M11Esquema.Persistence;
using IdentityService.Modules.M11Esquema.Persistence.Entities;
using IdentityService.Modules.M11Esquema.Persistence.Enums;
using IdentityService.Modules.M13Isolamento;
using IdentityService.Modules.M13Isolamento.Interface;
using IdentityService.Tests.Fixtures;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IdentityService.Tests;

/// <summary>EP-46 — registrar pedido de anonimização (REQ-015, T-040).</summary>
[Trait("Fase", "GestaoUsuarios")]
[Collection("SharedContainers")]
public class M01PedidoAnonimizacaoTests
{
    private const string Password = "PasswordSegura123!";
    private readonly TestcontainersFixture _fixture;
    private readonly TestSigningKey _signingKey = new("key-2026-01");
    private readonly TestTimeProvider _timeProvider = new(new DateTimeOffset(2026, 4, 19, 12, 0, 0, TimeSpan.Zero));

    public M01PedidoAnonimizacaoTests(TestcontainersFixture fixture) => _fixture = fixture;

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
        builder.Services.AddDbContext<IdentityDbContext>((sp, options) =>
        {
            var isolation = sp.GetRequiredService<ITenantIsolation>();
            options.UseNpgsql(builder.Configuration["DB_CONNECTION_STRING"])
                .UseSnakeCaseNamingConvention()
                .AddInterceptors(isolation.CreateInterceptors(sp));
            foreach (var interceptor in sp.GetServices<IInterceptor>())
                options.AddInterceptors(interceptor);
        });
        builder.Services.AddM11Esquema(builder.Configuration);
        builder.Services.AddM13Isolamento();

        var app = builder.Build();
        app.UseM00Transversal();
        app.MapM00Auditoria();
        app.MapPost(AnonymizationRequestEndpoint.Path, AnonymizationRequestEndpoint.HandleAsync);
        return app;
    }

    private string CreateToken(Guid userId, PlatformRole platformRole = PlatformRole.NONE, OperationalScope? scope = null,
        Guid? tenantId = null, IReadOnlyList<string>? permissions = null, ActorClaim? act = null)
    {
        var issuer = new TokenIssuer(_signingKey, _timeProvider, new ConfigurationBuilder().Build());
        return issuer.Issue(new AccessTokenClaims(
            Sub: userId, FamilyId: act is null ? Guid.NewGuid() : null, PlatformRole: platformRole,
            ViewMode: tenantId.HasValue ? ViewMode.SINGLE : ViewMode.NONE, GroupId: tenantId.HasValue ? Guid.NewGuid() : null, TenantId: tenantId,
            AllowedTenants: tenantId.HasValue ? [tenantId.Value] : [],
            ActiveScope: scope, Roles: [], Permissions: permissions ?? [], Act: act)).AccessToken;
    }

    private sealed record Scenario(Guid PlatformAdmin, Guid Target, Guid Other);

    private async Task<Scenario> SeedAsync()
    {
        await _fixture.CleanDatabaseAsync();
        var now = _timeProvider.GetUtcNow();
        var hash = new PasswordHasher().HashPassword(Password);
        var (pa, target, other) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await using var db = _fixture.CreateDbContext();
        foreach (var (id, email, role) in new[] { (pa, "pa@example.test", PlatformRole.PLATFORM_ADMIN), (target, "alvo@example.test", PlatformRole.NONE), (other, "outro@example.test", PlatformRole.NONE) })
            db.UserAccounts.Add(new UserAccount { Id = id, Email = email, PasswordHash = hash, Name = "Nome " + email, Status = UserStatus.ACTIVE, PlatformRole = role, CreatedAt = now, UpdatedAt = now });
        await db.SaveChangesAsync();
        return new Scenario(pa, target, other);
    }

    private HttpClient Client(WebApplication app, string token)
    {
        var client = app.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static string Url(Guid userId) => $"/api/v1/users/{userId:D}/anonymization-request";

    private static StringContent Json(string json) => new(json, System.Text.Encoding.UTF8, "application/json");

    private async Task<string[]> RequestRowsAsync(Guid userId)
    {
        await using var db = _fixture.CreateDbContext();
        return await db.AuthAuditLogs.AsNoTracking()
            .Where(a => a.EventType == AuditEventType.ANONYMIZATION_REQUESTED && a.UserId == userId)
            .OrderBy(a => a.CreatedAt).Select(a => a.Metadata!).ToArrayAsync();
    }

    [Fact(Timeout = 120000)]
    public async Task AC_015_4_TitularPede_202_UmaLinhaSemNota_RepetidoEm24hNaoDuplica_AdminAchaPeloEp39()
    {
        var s = await SeedAsync();
        await using var app = CreateTestApp();
        await app.StartAsync();
        var self = Client(app, CreateToken(s.Target));

        // Primeiro pedido, com nota: 202, uma linha e a nota não aparece em lugar nenhum.
        Assert.Equal(HttpStatusCode.Accepted, (await self.PostAsync(Url(s.Target), Json("{\"note\":\"apaguem tudo, CPF 123\"}"))).StatusCode);
        var rows = await RequestRowsAsync(s.Target);
        var row = Assert.Single(rows);
        Assert.DoesNotContain("CPF", row);
        Assert.Empty(JsonDocument.Parse(row).RootElement.EnumerateObject());

        // Repetido dentro de 24 h (sem corpo): 202 sem nova linha; depois de 24 h, nova linha.
        _timeProvider.Advance(TimeSpan.FromHours(23));
        Assert.Equal(HttpStatusCode.Accepted, (await Client(app, CreateToken(s.Target)).PostAsync(Url(s.Target), null)).StatusCode);
        Assert.Single(await RequestRowsAsync(s.Target));
        _timeProvider.Advance(TimeSpan.FromHours(2));
        var later = Client(app, CreateToken(s.Target));
        Assert.Equal(HttpStatusCode.Accepted, (await later.PostAsync(Url(s.Target), Json("{}"))).StatusCode);
        Assert.Equal(2, (await RequestRowsAsync(s.Target)).Length);

        // O PLATFORM_ADMIN encontra os pedidos pelo EP-39.
        var platform = Client(app, CreateToken(s.PlatformAdmin, PlatformRole.PLATFORM_ADMIN));
        var list = await platform.GetAsync($"/api/v1/users/{s.Target:D}/audit-events?event_type=ANONYMIZATION_REQUESTED");
        var listBody = JsonDocument.Parse(await list.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal(2, listBody.GetProperty("total_items").GetInt64());

        // Corpo inválido: 400 sem linha nova.
        foreach (var bad in new[] { "{\"note\":\"\"}", "{\"note\":\"" + new string('x', 501) + "\"}", "{\"motivo\":\"x\"}", "[]", "{" })
            Assert.Equal(HttpStatusCode.BadRequest, (await later.PostAsync(Url(s.Target), Json(bad))).StatusCode);
        Assert.Equal(2, (await RequestRowsAsync(s.Target)).Length);
    }

    [Fact(Timeout = 120000)]
    public async Task AC_015_4_TerceiroPlatformAdminOuAct_403_SemRegistrar()
    {
        var s = await SeedAsync();
        await using var app = CreateTestApp();
        await app.StartAsync();

        Assert.Equal(HttpStatusCode.Forbidden, (await Client(app, CreateToken(s.Other)).PostAsync(Url(s.Target), null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Client(app, CreateToken(s.PlatformAdmin, PlatformRole.PLATFORM_ADMIN)).PostAsync(Url(s.Target), null)).StatusCode);
        var impersonated = Client(app, CreateToken(s.Target, act: new ActorClaim(s.PlatformAdmin, "TICKET-1")));
        Assert.Equal(HttpStatusCode.Forbidden, (await impersonated.PostAsync(Url(s.Target), null)).StatusCode);
        Assert.Empty(await RequestRowsAsync(s.Target));
    }
}
