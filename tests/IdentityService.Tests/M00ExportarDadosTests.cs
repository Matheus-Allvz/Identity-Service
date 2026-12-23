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
using IdentityService.Tests.Fixtures;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IdentityService.Tests;

/// <summary>EP-45 — exportar meus dados (REQ-015, T-039).</summary>
[Trait("Fase", "GestaoUsuarios")]
[Collection("SharedContainers")]
public class M00ExportarDadosTests
{
    private const string Password = "PasswordSegura123!";
    private const string IpDaPessoa = "203.0.113.9";
    private const string IpDeQuemAgiu = "198.51.100.77";
    private static readonly Guid ProjectId = Guid.Parse("01900000-0000-7000-8000-0000000000f1");
    private readonly TestcontainersFixture _fixture;
    private readonly TestSigningKey _signingKey = new("key-2026-01");
    private readonly TestTimeProvider _timeProvider = new(new DateTimeOffset(2026, 4, 19, 12, 0, 0, TimeSpan.Zero));

    public M00ExportarDadosTests(TestcontainersFixture fixture) => _fixture = fixture;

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
        builder.Services.AddM11Esquema(builder.Configuration);

        var app = builder.Build();
        app.UseM00Transversal();
        app.MapM00Auditoria();
        return app;
    }

    private string CreateToken(Guid userId, PlatformRole platformRole = PlatformRole.NONE)
    {
        var issuer = new TokenIssuer(_signingKey, _timeProvider, new ConfigurationBuilder().Build());
        return issuer.Issue(new AccessTokenClaims(Sub: userId, FamilyId: _fixture.OpenSession(userId), PlatformRole: platformRole)).AccessToken;
    }

    private sealed record Scenario(Guid PlatformAdmin, Guid Target, Guid Other, string TargetHash);

    // Três linhas de auditoria do alvo (uma como ator) e uma só do outro.
    private async Task<Scenario> SeedAsync()
    {
        await _fixture.CleanDatabaseAsync();
        var now = _timeProvider.GetUtcNow();
        var hash = new PasswordHasher().HashPassword(Password);
        var (pa, target, other) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await using var db = _fixture.CreateDbContext();
        foreach (var (id, email, role) in new[] { (pa, "pa@example.test", PlatformRole.PLATFORM_ADMIN), (target, "alvo@example.test", PlatformRole.NONE), (other, "outro@example.test", PlatformRole.NONE) })
            db.UserAccounts.Add(new UserAccount { Id = id, Email = email, PasswordHash = hash, Name = "Nome " + email, Status = UserStatus.ACTIVE, PlatformRole = role, CreatedAt = now, UpdatedAt = now });

        Audit(db, AuditEventType.LOGIN_SUCCESS, target, null, now.AddMinutes(-3), "{\"code\":\"123\"}");
        Audit(db, AuditEventType.USER_UPDATED, target, pa, now.AddMinutes(-2),
            "{\"field\":\"name\",\"old_name\":\"A\",\"new_name\":\"B\",\"password_hash\":\"h\",\"token\":\"t\"}", ProjectId);
        Audit(db, AuditEventType.SESSIONS_LISTED, other, target, now.AddMinutes(-1), "{\"sessions_count\":1}");
        Audit(db, AuditEventType.LOGIN_SUCCESS, other, null, now.AddMinutes(-1), "{}");
        await db.SaveChangesAsync();
        return new Scenario(pa, target, other, hash);
    }

    private static void Audit(IdentityDbContext db, AuditEventType type, Guid? user, Guid? actor, DateTimeOffset at, string metadata, Guid? project = null) =>
        db.AuthAuditLogs.Add(new AuthAuditLog
        {
            Id = Guid.CreateVersion7(at), EventType = type, UserId = user, ActorUserId = actor, ProjectId = project,
            IpAddress = actor is null || actor == user ? IpDaPessoa : IpDeQuemAgiu, CorrelationId = Guid.NewGuid(), Metadata = metadata, CreatedAt = at
        });

    private HttpClient Client(WebApplication app, string token)
    {
        var client = app.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static string Url(Guid userId) => $"/api/v1/users/{userId:D}/data-export";

    private async Task<string[]> ExportAuditAsync(Guid userId)
    {
        await using var db = _fixture.CreateDbContext();
        var metadata = await db.AuthAuditLogs.AsNoTracking()
            .Where(a => a.EventType == AuditEventType.DATA_EXPORTED && a.UserId == userId)
            .OrderBy(a => a.CreatedAt).ThenBy(a => a.Id)
            .Select(a => a.Metadata!).ToListAsync();
        return metadata.Select(m => JsonDocument.Parse(m).RootElement.GetProperty("requested_by").GetString()!).ToArray();
    }

    [Fact(Timeout = 120000)]
    public async Task AC_015_1_TitularExporta_ContaEAuditoriaComIp_DownloadEAuditoriaSelf()
    {
        var s = await SeedAsync();
        await using var app = CreateTestApp();
        await app.StartAsync();

        var response = await Client(app, CreateToken(s.Target)).GetAsync(Url(s.Target));
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{response.StatusCode}: {text}");
        Assert.Equal("attachment", response.Content.Headers.ContentDisposition?.DispositionType);
        Assert.Contains("application/json", response.Content.Headers.ContentType?.ToString());

        var body = JsonDocument.Parse(text).RootElement;
        Assert.Equal(["generated_at", "user", "project_access", "audit_events", "audit_events_truncated"], body.EnumerateObject().Select(p => p.Name));
        Assert.Equal("2026-04-19T12:00:00Z", body.GetProperty("generated_at").GetString());
        var user = body.GetProperty("user");
        Assert.Equal(["created_at", "email", "mfa_enabled", "name", "platform_role", "status", "updated_at", "user_id"], user.EnumerateObject().Select(p => p.Name).Order());
        Assert.Equal("alvo@example.test", user.GetProperty("email").GetString());

        var events = body.GetProperty("audit_events").EnumerateArray().ToArray();
        Assert.Equal(["SESSIONS_LISTED", "USER_UPDATED", "LOGIN_SUCCESS"], events.Select(e => e.GetProperty("event_type").GetString()));
        // SESSIONS_LISTED a própria pessoa gerou, sobre outra conta; USER_UPDATED é do administrador; LOGIN_SUCCESS não tem ator.
        Assert.Equal([IpDeQuemAgiu, null, IpDaPessoa], events.Select(e => e.GetProperty("ip_address").GetString()));
        Assert.Equal([null, ProjectId.ToString("D"), null], events.Select(e => e.GetProperty("project_id").GetString()));
        Assert.False(body.GetProperty("audit_events_truncated").GetBoolean());

        Assert.Equal(["SELF"], await ExportAuditAsync(s.Target));
    }

    [Fact(Timeout = 120000)]
    public async Task AC_015_2_Exportacao_SemHashTokenCodigoNemSegredo()
    {
        var s = await SeedAsync();
        await using var app = CreateTestApp();
        await app.StartAsync();

        var text = await (await Client(app, CreateToken(s.Target)).GetAsync(Url(s.Target))).Content.ReadAsStringAsync();
        foreach (var forbidden in new[] { s.TargetHash, "password", "\"token\"", "\"code\"", "secret", "outro@example.test" })
            Assert.DoesNotContain(forbidden, text);
        var updated = JsonDocument.Parse(text).RootElement.GetProperty("audit_events").EnumerateArray()
            .Single(e => e.GetProperty("event_type").GetString() == "USER_UPDATED").GetProperty("metadata");
        Assert.Equal(["field", "new_name", "old_name"], updated.EnumerateObject().Select(p => p.Name).Order());
    }

    [Fact(Timeout = 120000)]
    public async Task AC_015_3_Terceiro403_PlatformAdminExportaComRequestedBy()
    {
        var s = await SeedAsync();
        await using var app = CreateTestApp();
        await app.StartAsync();

        Assert.Equal(HttpStatusCode.Forbidden, (await Client(app, CreateToken(s.Other)).GetAsync(Url(s.Target))).StatusCode);
        Assert.Empty(await ExportAuditAsync(s.Target));

        var platform = Client(app, CreateToken(s.PlatformAdmin, PlatformRole.PLATFORM_ADMIN));
        Assert.Equal(HttpStatusCode.OK, (await platform.GetAsync(Url(s.Target))).StatusCode);
        Assert.Equal(["PLATFORM_ADMIN"], await ExportAuditAsync(s.Target));
        Assert.Equal(HttpStatusCode.NotFound, (await platform.GetAsync(Url(Guid.NewGuid()))).StatusCode);
    }

    // T-014a: o IP sai só do que a própria pessoa fez ou do que não tem ator, também quando quem exporta é o administrador.
    [Fact(Timeout = 120000)]
    public async Task T014a_Exportacao_NaoMostraOIpDeOutroAtor_EOEventoContinuaNaLista()
    {
        var s = await SeedAsync();
        await using (var db = _fixture.CreateDbContext())
        {
            Audit(db, AuditEventType.SESSION_REVOKED, s.Target, s.Target, _timeProvider.GetUtcNow(), "{\"scope\":\"ALL\"}");
            Audit(db, AuditEventType.USER_STATUS_CHANGED, s.Target, s.PlatformAdmin, _timeProvider.GetUtcNow(), "{\"status\":\"ACTIVE\"}");
            await db.SaveChangesAsync();
        }

        await using var app = CreateTestApp();
        await app.StartAsync();
        foreach (var token in new[] { CreateToken(s.Target), CreateToken(s.PlatformAdmin, PlatformRole.PLATFORM_ADMIN) })
        {
            var text = await (await Client(app, token).GetAsync(Url(s.Target))).Content.ReadAsStringAsync();
            var ips = JsonDocument.Parse(text).RootElement.GetProperty("audit_events").EnumerateArray()
                .Where(e => e.GetProperty("event_type").GetString() != "DATA_EXPORTED")
                .ToDictionary(e => e.GetProperty("event_type").GetString()!, e => e.GetProperty("ip_address").GetString());
            Assert.Equal(5, ips.Count);
            Assert.Equal(IpDaPessoa, ips["LOGIN_SUCCESS"]);
            Assert.Equal(IpDaPessoa, ips["SESSION_REVOKED"]);
            Assert.Equal(IpDeQuemAgiu, ips["SESSIONS_LISTED"]);
            Assert.Null(ips["USER_UPDATED"]);
            Assert.Null(ips["USER_STATUS_CHANGED"]);
        }
    }

    // T-014a: os acessos atuais da pessoa, sem quem os deu e sem os de outra conta. Projeto suspenso continua sendo acesso.
    [Fact(Timeout = 120000)]
    public async Task T014a_Exportacao_TrazOsAcessosAtuais_SemQuemDeu()
    {
        var s = await SeedAsync();
        await using var app = CreateTestApp();
        await app.StartAsync();
        var client = Client(app, CreateToken(s.Target));
        async Task<JsonElement> AcessosAsync() =>
            JsonDocument.Parse(await (await client.GetAsync(Url(s.Target))).Content.ReadAsStringAsync()).RootElement.GetProperty("project_access");

        Assert.Equal(0, (await AcessosAsync()).GetArrayLength());

        var now = _timeProvider.GetUtcNow();
        await using (var db = _fixture.CreateDbContext())
        {
            foreach (var (slug, status, user, role) in new[]
                     {
                         ("alfa", ProjectStatus.ACTIVE, s.Target, ProjectRole.USER), ("beta", ProjectStatus.SUSPENDED, s.Target, ProjectRole.ADMIN),
                         ("gama", ProjectStatus.ACTIVE, s.Other, ProjectRole.USER)
                     })
            {
                var id = Guid.NewGuid();
                db.Projects.Add(new Project { Id = id, Slug = slug, Name = "Projeto " + slug, Url = $"https://{slug}.example.test", Icon = "x", Status = status, CreatedAt = now, UpdatedAt = now });
                db.ProjectAccesses.Add(new ProjectAccess { ProjectId = id, UserId = user, Role = role, CreatedAt = now.AddDays(-2), CreatedBy = s.PlatformAdmin });
            }

            await db.SaveChangesAsync();
        }

        var acessos = await AcessosAsync();
        Assert.Equal(
            """[{"slug":"alfa","name":"Projeto alfa","role":"USER","created_at":"2026-04-17T12:00:00Z"},{"slug":"beta","name":"Projeto beta","role":"ADMIN","created_at":"2026-04-17T12:00:00Z"}]""",
            acessos.GetRawText());
    }
}
