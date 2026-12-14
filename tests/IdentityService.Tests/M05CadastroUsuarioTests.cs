using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using IdentityService.Modules.M00Transversal;
using IdentityService.Modules.M00Transversal.Auth;
using IdentityService.Modules.M01Login;
using IdentityService.Modules.M01Login.Interface;
using IdentityService.Modules.M01Login.PasswordReset;
using IdentityService.Modules.M01Login.PasswordReset.Mail;
using IdentityService.Modules.M01Login.UserCodes;
using IdentityService.Modules.M02Refresh;
using IdentityService.Modules.M03Contexto;
using IdentityService.Modules.M04Tenants;
using IdentityService.Modules.M05Membros;
using IdentityService.Modules.M06Impersonation;
using IdentityService.Modules.M07Chaves;
using IdentityService.Modules.M07Chaves.Interface;
using IdentityService.Modules.M08Acessos;
using IdentityService.Modules.M09Logout;
using IdentityService.Modules.M11Esquema;
using IdentityService.Modules.M11Esquema.Persistence;
using IdentityService.Modules.M11Esquema.Persistence.Entities;
using IdentityService.Modules.M11Esquema.Persistence.Enums;
using IdentityService.Modules.M13Isolamento;
using IdentityService.Modules.M13Isolamento.Interface;
using IdentityService.Modules.M14Eventos;
using IdentityService.Tests.Fixtures;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Xunit;
using M11Module = IdentityService.Modules.M11Esquema.ModuleRegistration;

namespace IdentityService.Tests;

/// <summary>NEW-08 (cadastro de usuário): testes de esquema e migração; os de endpoint entram nas tarefas seguintes.</summary>
[Trait("Fase", "NEW08")]
[Collection("SharedContainers")]
public class M05CadastroUsuarioTests
{
    private const string ServiceAccountMigration = "20261117001520_AddServiceAccount";
    // Estes testes verificam a AddUserProvisioning: migram até ela, sem aplicar as migrações que vieram depois (NEW-12 em diante).
    private const string UserProvisioningMigration = "20261204004614_AddUserProvisioning";
    private const string GroupManagerId = "01900000-0000-7000-8000-000000000004";
    private const string Hash = "$argon2id$v=19$m=19456,t=2,p=1$c2FsdHNhbHQ$aGFzaGhhc2hoYXNoaGFzaA";

    private readonly TestcontainersFixture _fixture;

    public M05CadastroUsuarioTests(TestcontainersFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact(Timeout = 120000)]
    public async Task CA_NEW08_15_Migracao_AplicaEmBaseExistenteEConcedePermissao()
    {
        var connStr = await CreateDatabaseAsync();
        await MigrateToAsync(connStr, ServiceAccountMigration);

        // Base que já tem as migrações anteriores e dados.
        await ExecAsync(connStr,
            $"INSERT INTO user_account (id, email, password_hash, name, created_at, updated_at) " +
            $"VALUES ('01900000-0000-7000-8000-0000000000a1','pessoa@example.test','{Hash}','Pessoa Teste', now(), now())");

        await MigrateToAsync(connStr, UserProvisioningMigration);

        // Dados existentes preservados, com os defaults novos.
        Assert.Equal("false|", await ScalarAsync(connStr,
            "SELECT must_change_password::text || '|' || coalesce(temporary_password_expires_at::text,'') FROM user_account WHERE email='pessoa@example.test'"));

        // Colunas novas existem com o tipo e a nulidade esperados.
        Assert.Equal("boolean|NO|timestamp with time zone|YES", await ScalarAsync(connStr,
            "SELECT (SELECT data_type||'|'||is_nullable FROM information_schema.columns WHERE table_name='user_account' AND column_name='must_change_password' AND table_schema=current_schema()) " +
            "|| '|' || (SELECT data_type||'|'||is_nullable FROM information_schema.columns WHERE table_name='user_account' AND column_name='temporary_password_expires_at' AND table_schema=current_schema())"));

        // CHECK de senha temporária: rejeita estado incoerente.
        await Assert.ThrowsAsync<PostgresException>(() => ExecAsync(connStr,
            "UPDATE user_account SET must_change_password = true WHERE email='pessoa@example.test'"));
        await ExecAsync(connStr,
            "UPDATE user_account SET must_change_password = true, temporary_password_expires_at = now() + interval '1 day' WHERE email='pessoa@example.test'");

        // CHECKs de auditoria (16 valores) e de tópico (5 valores).
        foreach (var type in new[] { "USER_CREATED", "PASSWORD_CHANGED", "TEMP_PASSWORD_REISSUED" })
        {
            Assert.Contains($"'{type}'", await ScalarAsync(connStr,
                "SELECT pg_get_constraintdef(oid) FROM pg_constraint WHERE conname='ck_auth_audit_log_event_type'"));
        }
        Assert.Equal("16", await ScalarAsync(connStr,
            "SELECT count(*)::text FROM regexp_matches((SELECT pg_get_constraintdef(oid) FROM pg_constraint WHERE conname='ck_auth_audit_log_event_type'), '''[A-Z_]+''', 'g')"));
        Assert.Equal("5", await ScalarAsync(connStr,
            "SELECT count(*)::text FROM regexp_matches((SELECT pg_get_constraintdef(oid) FROM pg_constraint WHERE conname='ck_outbox_message_topic'), '''[a-z_]+''', 'g')"));

        // GROUP_MANAGER com usuario:criar, em ordem alfabética.
        Assert.Equal("{mapa:visualizar,membro:listar,membro:vincular,tenant:criar,tenant:listar,usuario:criar,usuario:suspender}",
            await ScalarAsync(connStr, $"SELECT permissions::text FROM role WHERE id='{GroupManagerId}'"));
    }

    [Fact(Timeout = 120000)]
    public async Task CA_NEW08_15b_ScriptDba_EhIdempotente()
    {
        var script = await File.ReadAllTextAsync(FindRepoFile("Docs/DDL-AWS-AddUserProvisioning.sql"));

        // O script não cria papel nem concede privilégio.
        var upper = script.ToUpperInvariant();
        Assert.DoesNotContain("GRANT ", upper);
        Assert.DoesNotContain("CREATE ROLE", upper);
        Assert.DoesNotContain("CREATE USER", upper);
        Assert.Contains("BEGIN;", script);
        Assert.Contains("COMMIT;", script);

        var viaScript = await CreateDatabaseAsync();
        await MigrateToAsync(viaScript, ServiceAccountMigration);

        await ExecAsync(viaScript, script);
        var afterFirst = await SchemaFingerprintAsync(viaScript);
        await ExecAsync(viaScript, script); // segunda vez: sem erro
        var afterSecond = await SchemaFingerprintAsync(viaScript);
        Assert.Equal(afterFirst, afterSecond);

        // O resultado do script é igual ao da migração EF.
        var viaEf = await CreateDatabaseAsync();
        await MigrateToAsync(viaEf, UserProvisioningMigration);
        Assert.Equal(await SchemaFingerprintAsync(viaEf), afterFirst);

        // O histórico tem a migração uma única vez, com o ID real.
        Assert.Equal("1", await ScalarAsync(viaScript,
            "SELECT count(*)::text FROM \"__EFMigrationsHistory\" WHERE migration_id LIKE '%_AddUserProvisioning'"));
        var realId = new IdentityDbContext(new DbContextOptionsBuilder<IdentityDbContext>()
                .UseNpgsql(viaScript).UseSnakeCaseNamingConvention().Options)
            .GetService<IMigrationsAssembly>().Migrations.Keys.Single(k => k.EndsWith("_AddUserProvisioning"));
        Assert.Equal(realId, await ScalarAsync(viaScript,
            "SELECT migration_id FROM \"__EFMigrationsHistory\" WHERE migration_id LIKE '%_AddUserProvisioning'"));
        Assert.Contains(realId, script);
    }

    // ---- EP-15 (T-007) ----
    private readonly TestSigningKey _signingKey = new("key-2026-01");
    private readonly TestTimeProvider _timeProvider = new(new DateTimeOffset(2026, 11, 2, 22, 0, 0, TimeSpan.Zero));

    private static readonly Guid BuyerRoleId = Guid.Parse("01900000-0000-7000-8000-000000000001");
    private static readonly Guid CarrierRoleId = Guid.Parse("01900000-0000-7000-8000-000000000003");
    private const string FakeHash = "$argon2id$v=19$m=19456,t=2,p=1$c29tZXNhbHQ$c29tZWhhc2g";

    private sealed record Seed(Guid GroupId, Guid TenantId, Guid AdminUserId, Guid PlatformAdminId);

    private WebApplication CreateTestApp(Action<IServiceCollection>? configureServices = null)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddRouting();

        builder.Configuration["DB_CONNECTION_STRING"] = _fixture.GetConnectionString();
        builder.Configuration["REDIS_CONNECTION_STRING"] = _fixture.GetRedisConnectionString();
        builder.Configuration["KAFKA_BOOTSTRAP_SERVERS"] = _fixture.GetKafkaBootstrapServers();

        builder.Services.AddSingleton<ISigningKey>(_signingKey);
        builder.Services.AddSingleton<TimeProvider>(_timeProvider);

        builder.Services.AddM00Transversal(builder.Configuration);
        builder.Services.AddM01Login();
        builder.Services.AddM02Refresh();
        builder.Services.AddM03Contexto();
        builder.Services.AddM04Tenants();
        builder.Services.AddM05Membros();
        builder.Services.AddM06Impersonation();
        builder.Services.AddM07Chaves();
        builder.Services.AddM08Acessos();
        builder.Services.AddM09Logout();
        builder.Services.AddDbContext<IdentityDbContext>((sp, options) =>
        {
            var isolation = sp.GetRequiredService<ITenantIsolation>();
            options.UseNpgsql(builder.Configuration["DB_CONNECTION_STRING"])
                .UseSnakeCaseNamingConvention()
                .AddInterceptors(isolation.CreateInterceptors(sp));
            foreach (var interceptor in sp.GetServices<IInterceptor>())
            {
                options.AddInterceptors(interceptor);
            }
        });
        builder.Services.AddM13Isolamento();
        builder.Services.AddM14Eventos(builder.Configuration);

        configureServices?.Invoke(builder.Services);

        var app = builder.Build();
        app.UseM00Transversal();
        app.MapM01Login();
        app.MapM02Refresh();
        app.MapM03Contexto();
        app.MapM04Tenants();
        app.MapM05Membros();
        app.MapM06Impersonation();
        app.MapM07Chaves();
        app.MapM09Logout();
        return app;
    }

    private async Task<Seed> SeedAsync(bool carrierScopeActive = false)
    {
        await _fixture.CleanDatabaseAsync();
        var now = _timeProvider.GetUtcNow();
        var seed = new Seed(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());

        await using var db = _fixture.CreateDbContext();
        db.EconomicGroups.Add(new EconomicGroup { Id = seed.GroupId, Name = "GRP-N8", Status = EntityStatus.ACTIVE, CreatedAt = now, UpdatedAt = now });
        db.Tenants.Add(new Tenant { Id = seed.TenantId, GroupId = seed.GroupId, Cnpj = "99000001000199", LegalName = "Tenant NEW08", BranchType = BranchType.HQ, GeoLat = 0, GeoLng = 0, Status = EntityStatus.ACTIVE, CreatedAt = now, UpdatedAt = now });
        db.TenantScopes.Add(new TenantScope { Id = Guid.NewGuid(), TenantId = seed.TenantId, Scope = OperationalScope.BUYER, IsActive = true, CreatedAt = now });
        db.TenantScopes.Add(new TenantScope { Id = Guid.NewGuid(), TenantId = seed.TenantId, Scope = OperationalScope.TENANT_ADMIN, IsActive = true, CreatedAt = now });
        if (carrierScopeActive)
        {
            db.TenantScopes.Add(new TenantScope { Id = Guid.NewGuid(), TenantId = seed.TenantId, Scope = OperationalScope.CARRIER, IsActive = true, CreatedAt = now });
        }

        db.UserAccounts.Add(new UserAccount { Id = seed.AdminUserId, Email = "admin-n8@example.test", PasswordHash = FakeHash, Name = "Admin NEW08", CreatedAt = now, UpdatedAt = now });
        db.UserAccounts.Add(new UserAccount { Id = seed.PlatformAdminId, Email = "platform-n8@example.test", PasswordHash = FakeHash, Name = "Platform NEW08", PlatformRole = PlatformRole.PLATFORM_ADMIN, CreatedAt = now, UpdatedAt = now });
        await db.SaveChangesAsync();
        return seed;
    }

    private string TenantAdminToken(Seed seed, string[]? permissions = null, OperationalScope scope = OperationalScope.TENANT_ADMIN,
        Guid? tenantId = null, ActorClaim? act = null) =>
        new TokenIssuer(_signingKey, _timeProvider, new ConfigurationBuilder().Build()).Issue(new AccessTokenClaims(
            Sub: seed.AdminUserId, FamilyId: act == null ? Guid.NewGuid() : null, PlatformRole: PlatformRole.NONE, ViewMode: ViewMode.SINGLE,
            GroupId: seed.GroupId, TenantId: tenantId ?? seed.TenantId, AllowedTenants: [tenantId ?? seed.TenantId],
            ActiveScope: scope, Roles: ["GROUP_MANAGER"], Permissions: permissions ?? ["usuario:criar"], Act: act)).AccessToken;

    private string PlatformAdminToken(Seed seed) =>
        new TokenIssuer(_signingKey, _timeProvider, new ConfigurationBuilder().Build()).Issue(new AccessTokenClaims(
            Sub: seed.PlatformAdminId, FamilyId: Guid.NewGuid(), PlatformRole: PlatformRole.PLATFORM_ADMIN, ViewMode: ViewMode.NONE,
            GroupId: null, TenantId: null, AllowedTenants: [], ActiveScope: null, Roles: [], Permissions: [], Act: null)).AccessToken;

    private static StringContent Body(object? email = null, string? name = null, string mode = "TEMPORARY_PASSWORD", Guid[]? roles = null,
        bool isOwner = false, bool canViewGroup = false) =>
        new(JsonSerializer.Serialize(new
        {
            email = email ?? "nova.pessoa@example.test",
            name = name ?? "Nova Pessoa",
            credential_mode = mode,
            role_ids = (roles ?? [BuyerRoleId]).Select(r => r.ToString("D")).ToArray(),
            is_owner = isOwner,
            can_view_group = canViewGroup
        }), Encoding.UTF8, "application/json");

    private static HttpClient ClientWith(WebApplication app, string? token)
    {
        var client = app.GetTestClient();
        if (token != null)
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        return client;
    }

    private async Task<long> CountUsersAsync(string email = "nova.pessoa@example.test")
    {
        await using var db = _fixture.CreateDbContext();
        return await db.UserAccounts.LongCountAsync(u => u.Email == email);
    }

    private static async Task<string> ErrorCodeAsync(HttpResponseMessage r)
    {
        using var doc = JsonDocument.Parse(await r.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("code").GetString()!;
    }

    private sealed class FailOnMemberRoleInterceptor : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (eventData.Context?.ChangeTracker.Entries<MemberRole>().Any() == true)
            {
                throw new InvalidOperationException("Simulated persistence failure in member_role");
            }

            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    [Fact(Timeout = 120000)]
    public async Task CA_NEW08_1_TenantAdminComPermissao_Cadastra201ComSenhaTemporaria()
    {
        var seed = await SeedAsync();
        await using var app = CreateTestApp();
        await app.StartAsync();
        var client = ClientWith(app, TenantAdminToken(seed));

        var response = await client.PostAsync($"/api/v1/tenants/{seed.TenantId:D}/users",
            Body(email: "  Nova.Pessoa@Example.Test ", name: "  Nova Pessoa  ", isOwner: false, canViewGroup: true));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        Assert.Contains("no-cache", response.Headers.Pragma.ToString());

        var text = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(text);
        var root = doc.RootElement;
        Assert.Equal(new[]
        {
            "can_view_group", "created_at", "email", "is_owner", "member_id", "must_change_password", "name", "platform_role",
            "roles", "status", "temporary_password", "temporary_password_expires_at", "tenant_id", "user_id"
        }, root.EnumerateObject().Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray());
        Assert.DoesNotContain("argon2", text);
        Assert.DoesNotContain("password_hash", text);

        Assert.Equal("nova.pessoa@example.test", root.GetProperty("email").GetString());
        Assert.Equal("Nova Pessoa", root.GetProperty("name").GetString());
        Assert.Equal("ACTIVE", root.GetProperty("status").GetString());
        Assert.Equal("NONE", root.GetProperty("platform_role").GetString());
        Assert.True(root.GetProperty("must_change_password").GetBoolean());
        Assert.Equal(20, root.GetProperty("temporary_password").GetString()!.Length);
        Assert.Equal(_timeProvider.GetUtcNow().AddHours(72).ToString("yyyy-MM-ddTHH:mm:ssZ"),
            root.GetProperty("temporary_password_expires_at").GetString());
        Assert.True(root.GetProperty("can_view_group").GetBoolean());
        Assert.False(root.GetProperty("is_owner").GetBoolean());
        var memberId = root.GetProperty("member_id").GetString();
        Assert.Equal($"/api/v1/tenants/{seed.TenantId:D}/members/{memberId}", response.Headers.Location?.OriginalString);

        await using var db = _fixture.CreateDbContext();
        var user = await db.UserAccounts.AsNoTracking().SingleAsync(u => u.Email == "nova.pessoa@example.test");
        Assert.True(user.MustChangePassword);
        Assert.NotNull(user.TemporaryPasswordExpiresAt);
        Assert.Equal(UserStatus.ACTIVE, user.Status);
        Assert.Equal(PlatformRole.NONE, user.PlatformRole);
        Assert.StartsWith("$argon2id$", user.PasswordHash);

        // A senha devolvida é a da conta: o login responde 403 ERR-AUTH-011 (troca pendente), não 401.
        var login = await app.GetTestClient().PostAsync("/api/v1/auth/login", new StringContent(
            JsonSerializer.Serialize(new { email = "nova.pessoa@example.test", password = root.GetProperty("temporary_password").GetString() }),
            Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.Forbidden, login.StatusCode);
        Assert.Equal("ERR-AUTH-011", await ErrorCodeAsync(login));
    }

    [Fact(Timeout = 120000)]
    public async Task CA_NEW08_2_UsuarioCriado_EhMembroComPapeisPedidos()
    {
        var seed = await SeedAsync(carrierScopeActive: true);
        await using var app = CreateTestApp();
        await app.StartAsync();
        var client = ClientWith(app, TenantAdminToken(seed));

        var response = await client.PostAsync($"/api/v1/tenants/{seed.TenantId:D}/users",
            Body(roles: [CarrierRoleId, BuyerRoleId], isOwner: true, canViewGroup: true));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(new[] { "BUYER_OPERATOR", "CARRIER_DISPATCHER" },
            doc.RootElement.GetProperty("roles").EnumerateArray().Select(r => r.GetString()).ToArray());
        var userId = Guid.Parse(doc.RootElement.GetProperty("user_id").GetString()!);

        await using var db = _fixture.CreateDbContext();
        var member = await db.TenantMembers.Include(m => m.MemberRoles).SingleAsync(m => m.UserId == userId);
        Assert.Equal(seed.TenantId, member.TenantId);
        Assert.True(member.IsOwner);
        Assert.True(member.CanViewGroup);
        Assert.Equal(EntityStatus.ACTIVE, member.Status);
        Assert.Equal(new[] { BuyerRoleId, CarrierRoleId }.OrderBy(x => x), member.MemberRoles.Select(r => r.RoleId).OrderBy(x => x));

        Assert.True(await db.AuthAuditLogs.AnyAsync(a => a.UserId == userId && a.EventType == AuditEventType.USER_CREATED && a.ActorUserId == seed.AdminUserId));
        Assert.True(await db.AuthAuditLogs.AnyAsync(a => a.UserId == userId && a.EventType == AuditEventType.MEMBER_ADDED && a.ActorUserId == seed.AdminUserId));
        // EV-05 gravado na mesma transação (o conteúdo é verificado na T-008).
        Assert.True(await db.OutboxMessages.AnyAsync(o => o.Topic == "usuario_cadastrado" && o.PartitionKey == userId.ToString("D")));
    }

    [Fact(Timeout = 120000)]
    public async Task CA_NEW08_3_PapelInexistente_404ENenhumUsuarioCriado()
    {
        var seed = await SeedAsync();
        await using var app = CreateTestApp();
        await app.StartAsync();
        var client = ClientWith(app, TenantAdminToken(seed));

        var response = await client.PostAsync($"/api/v1/tenants/{seed.TenantId:D}/users", Body(roles: [Guid.NewGuid()]));
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("ERR-CTX-008", await ErrorCodeAsync(response));
        Assert.Equal(0, await CountUsersAsync());

        // Falha ao vincular (simulada) também não deixa user_account nem evento.
        await using var failing = CreateTestApp(s => s.AddSingleton<IInterceptor>(new FailOnMemberRoleInterceptor()));
        await failing.StartAsync();
        var failed = await ClientWith(failing, TenantAdminToken(seed)).PostAsync($"/api/v1/tenants/{seed.TenantId:D}/users", Body());
        Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
        Assert.Equal(0, await CountUsersAsync());
        await using var db = _fixture.CreateDbContext();
        Assert.False(await db.OutboxMessages.AnyAsync(o => o.Topic == "usuario_cadastrado"));
        Assert.False(await db.AuthAuditLogs.AnyAsync(a => a.EventType == AuditEventType.USER_CREATED));
    }

    [Fact(Timeout = 120000)]
    public async Task CA_NEW08_3b_EscopoInativo_422ENenhumUsuarioCriado()
    {
        var seed = await SeedAsync(); // sem escopo CARRIER ativo
        await using var app = CreateTestApp();
        await app.StartAsync();
        var client = ClientWith(app, TenantAdminToken(seed));

        var response = await client.PostAsync($"/api/v1/tenants/{seed.TenantId:D}/users", Body(roles: [CarrierRoleId]));
        Assert.Equal((HttpStatusCode)422, response.StatusCode);
        Assert.Equal("ERR-CTX-006", await ErrorCodeAsync(response));
        Assert.Equal(0, await CountUsersAsync());
    }

    [Fact(Timeout = 120000)]
    public async Task CA_NEW08_4_PlatformAdmin_CadastraEmQualquerTenant_E404TenantInexistente()
    {
        var seed = await SeedAsync();
        await using var app = CreateTestApp();
        await app.StartAsync();
        var client = ClientWith(app, PlatformAdminToken(seed));

        var ok = await client.PostAsync($"/api/v1/tenants/{seed.TenantId:D}/users", Body());
        Assert.Equal(HttpStatusCode.Created, ok.StatusCode);
        Assert.Equal(1, await CountUsersAsync());

        var missing = await client.PostAsync($"/api/v1/tenants/{Guid.NewGuid():D}/users", Body(email: "outra@example.test"));
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Equal("ERR-CTX-008", await ErrorCodeAsync(missing));
        Assert.Equal(0, await CountUsersAsync("outra@example.test"));
    }

    [Fact(Timeout = 120000)]
    public async Task CA_NEW08_7_EmailRepetidoComMaiusculas_409()
    {
        var seed = await SeedAsync();
        await using var app = CreateTestApp();
        await app.StartAsync();
        var client = ClientWith(app, TenantAdminToken(seed));
        var url = $"/api/v1/tenants/{seed.TenantId:D}/users";

        Assert.Equal(HttpStatusCode.Created, (await client.PostAsync(url, Body(email: "repetido@example.test"))).StatusCode);

        // Mesmo e-mail com maiúsculas e espaços, e também o e-mail de uma conta já existente (seed).
        foreach (var email in new[] { "  REPETIDO@Example.Test ", "Admin-N8@example.test" })
        {
            var response = await client.PostAsync(url, Body(email: email));
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
            Assert.Equal("ERR-CTX-005", await ErrorCodeAsync(response));
        }

        Assert.Equal(1, await CountUsersAsync("repetido@example.test"));
        await using var db = _fixture.CreateDbContext();
        Assert.Equal(1, await db.OutboxMessages.CountAsync(o => o.Topic == "usuario_cadastrado"));
        Assert.Equal(1, await db.AuthAuditLogs.CountAsync(a => a.EventType == AuditEventType.USER_CREATED));
    }

    [Fact(Timeout = 120000)]
    public async Task CA_NEW08_7b_CorridaDeEmail_ApenasUmCadastra_OutroRecebe409()
    {
        var seed = await SeedAsync();
        await using var app = CreateTestApp();
        await app.StartAsync();
        var url = $"/api/v1/tenants/{seed.TenantId:D}/users";
        var token = TenantAdminToken(seed);

        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ =>
            ClientWith(app, token).PostAsync(url, Body(email: "corrida@example.test"))));

        Assert.Equal(1, results.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.Equal(3, results.Count(r => r.StatusCode == HttpStatusCode.Conflict));
        Assert.Equal(1, await CountUsersAsync("corrida@example.test"));
        await using var db = _fixture.CreateDbContext();
        Assert.Equal(1, await db.TenantMembers.CountAsync(m => m.TenantId == seed.TenantId && m.User.Email == "corrida@example.test"));
        Assert.Equal(1, await db.OutboxMessages.CountAsync(o => o.Topic == "usuario_cadastrado"));
    }

    [Theory(Timeout = 120000)]
    [InlineData("nao-e-email")]
    [InlineData("a@b")]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("Nome <pessoa@example.test>")]
    [InlineData("pessoa@@example.test")]
    public async Task CA_NEW08_8_EmailMalformado_422(string email)
    {
        var seed = await SeedAsync();
        await using var app = CreateTestApp();
        await app.StartAsync();
        var client = ClientWith(app, TenantAdminToken(seed));

        var response = await client.PostAsync($"/api/v1/tenants/{seed.TenantId:D}/users", Body(email: email));

        Assert.Equal((HttpStatusCode)422, response.StatusCode);
        Assert.Equal("ERR-VAL-003", await ErrorCodeAsync(response));
        await using var db = _fixture.CreateDbContext();
        Assert.Equal(2, await db.UserAccounts.CountAsync()); // só as do seed
    }

    [Fact(Timeout = 120000)]
    public async Task CA_NEW08_9_CamposProibidosModoConviteNomeForaDosLimites_400()
    {
        var seed = await SeedAsync();
        await using var app = CreateTestApp();
        await app.StartAsync();
        var client = ClientWith(app, TenantAdminToken(seed));
        var url = $"/api/v1/tenants/{seed.TenantId:D}/users";
        var role = BuyerRoleId.ToString("D");

        string Json(string extra = "", string email = "\"e@example.test\"", string name = "\"Pessoa Nova\"",
            string mode = "\"TEMPORARY_PASSWORD\"", string roles = null!, string isOwner = "false", string canView = "false") =>
            "{" + $"\"email\":{email},\"name\":{name},\"credential_mode\":{mode},\"role_ids\":{roles ?? $"[\"{role}\"]"}," +
            $"\"is_owner\":{isOwner},\"can_view_group\":{canView}" + extra + "}";

        var cases = new Dictionary<string, string>
        {
            ["platform_role proibido"] = Json(extra: ",\"platform_role\":\"PLATFORM_ADMIN\""),
            ["status proibido"] = Json(extra: ",\"status\":\"ACTIVE\""),
            ["password proibido"] = Json(extra: ",\"password\":\"SenhaEscolhida123!\""),
            ["EMAIL_INVITE"] = Json(mode: "\"EMAIL_INVITE\""),
            ["modo desconhecido"] = Json(mode: "\"OUTRO\""),
            ["modo minúsculo"] = Json(mode: "\"temporary_password\""),
            ["modo nulo"] = Json(mode: "null"),
            ["nome com 1 caractere"] = Json(name: "\"A\""),
            ["nome só espaços"] = Json(name: "\"     \""),
            ["nome com 161"] = Json(name: "\"" + new string('x', 161) + "\""),
            ["nome numérico"] = Json(name: "123"),
            ["nome com NUL"] = Json(name: "\"Pessoa\\u0000Nova\""),
            ["role_ids vazio"] = Json(roles: "[]"),
            ["role_ids repetido"] = Json(roles: $"[\"{role}\",\"{role}\"]"),
            ["role_ids com 11"] = Json(roles: "[" + string.Join(",", Enumerable.Range(0, 11).Select(_ => $"\"{Guid.NewGuid():D}\"")) + "]"),
            ["role_ids não UUID"] = Json(roles: "[\"abc\"]"),
            ["is_owner string"] = Json(isOwner: "\"false\""),
            ["can_view_group nulo"] = Json(canView: "null"),
            ["chave duplicada"] = Json(extra: ",\"name\":\"Outro Nome\""),
            ["chave ausente"] = "{\"email\":\"e@example.test\",\"name\":\"Pessoa Nova\",\"credential_mode\":\"TEMPORARY_PASSWORD\",\"role_ids\":[\"" + role + "\"],\"is_owner\":false}",
            ["corpo vazio"] = "",
            ["não é objeto"] = "[]",
            ["JSON inválido"] = "{",
        };

        foreach (var (label, body) in cases)
        {
            var response = await client.PostAsync(url, new StringContent(body, Encoding.UTF8, "application/json"));
            Assert.True(response.StatusCode == HttpStatusCode.BadRequest, $"{label}: esperado 400, veio {(int)response.StatusCode}");
            Assert.Equal("ERR-VAL-001", await ErrorCodeAsync(response));
        }

        // tenant_id do path que não é UUID.
        var badPath = await client.PostAsync("/api/v1/tenants/nao-uuid/users", Body());
        Assert.Equal(HttpStatusCode.BadRequest, badPath.StatusCode);

        await using var db = _fixture.CreateDbContext();
        Assert.Equal(2, await db.UserAccounts.CountAsync()); // nenhum cadastro inválido cria user_account
        Assert.False(await db.OutboxMessages.AnyAsync());
    }

    [Fact(Timeout = 120000)]
    public async Task CA_NEW08_13_Cadastro_GravaEv05ComContextJwsSemDadosPessoais()
    {
        var seed = await SeedAsync();
        await using var app = CreateTestApp();
        await app.StartAsync();
        var client = ClientWith(app, TenantAdminToken(seed));

        const string email = "ev05.pessoa@example.test";
        const string name = "Nome Sigiloso Silva";
        var response = await client.PostAsync($"/api/v1/tenants/{seed.TenantId:D}/users", Body(email: email, name: name));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        using var created = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var userId = created.RootElement.GetProperty("user_id").GetString()!;
        var password = created.RootElement.GetProperty("temporary_password").GetString()!;

        await using var db = _fixture.CreateDbContext();
        var message = await db.OutboxMessages.AsNoTracking().SingleAsync(o => o.Topic == "usuario_cadastrado");
        Assert.Equal(userId, message.PartitionKey);
        Assert.Equal(OutboxStatus.PENDING, message.Status);

        // Sem e-mail, nome, senha nem papéis em nenhum lugar da mensagem.
        var everything = message.Payload + message.Headers;
        Assert.DoesNotContain(email, everything);
        Assert.DoesNotContain("Sigiloso", everything);
        Assert.DoesNotContain(password, everything);
        Assert.DoesNotContain("BUYER_OPERATOR", everything);
        Assert.DoesNotContain("role", message.Payload, StringComparison.OrdinalIgnoreCase);

        // Payload: seis chaves em snake_case e as mesmas em camelCase, tanto no envelope quanto na raiz.
        using var payload = JsonDocument.Parse(message.Payload);
        var inner = payload.RootElement.GetProperty("payload");
        foreach (var obj in new[] { inner, payload.RootElement })
        {
            Assert.Equal(userId, obj.GetProperty("user_id").GetString());
            Assert.Equal(userId, obj.GetProperty("userId").GetString());
            Assert.Equal(seed.TenantId.ToString("D"), obj.GetProperty("tenant_id").GetString());
            Assert.Equal(seed.TenantId.ToString("D"), obj.GetProperty("tenantId").GetString());
            Assert.Equal(seed.GroupId.ToString("D"), obj.GetProperty("group_id").GetString());
            Assert.Equal(seed.GroupId.ToString("D"), obj.GetProperty("groupId").GetString());
            Assert.Equal(seed.AdminUserId.ToString("D"), obj.GetProperty("created_by_user_id").GetString());
            Assert.Equal(seed.AdminUserId.ToString("D"), obj.GetProperty("createdByUserId").GetString());
            Assert.Equal(message.Id.ToString("D"), obj.GetProperty("event_id").GetString());
            var expectedAt = _timeProvider.GetUtcNow().UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ");
            Assert.Equal(expectedAt, obj.GetProperty("created_at").GetString());
            Assert.Equal(expectedAt, obj.GetProperty("createdAt").GetString());
        }

        Assert.Equal("usuario_cadastrado", payload.RootElement.GetProperty("eventType").GetString());
        Assert.Equal(message.Id.ToString("D"), payload.RootElement.GetProperty("eventId").GetString());

        // Headers comuns e context_jws válido (RS256) do chamador.
        using var headers = JsonDocument.Parse(message.Headers);
        var h = headers.RootElement;
        Assert.Equal(message.Id.ToString("D"), h.GetProperty("event_id").GetString());
        Assert.Equal(seed.TenantId.ToString("D"), h.GetProperty("tenant_id").GetString());
        Assert.Equal(seed.GroupId.ToString("D"), h.GetProperty("group_id").GetString());
        Assert.Equal(seed.AdminUserId.ToString("D"), h.GetProperty("initiator_user_id").GetString());
        Assert.False(h.TryGetProperty("actor_user_id", out _));
        Assert.Equal("TENANT_ADMIN", h.GetProperty("acting_scope").GetString());

        var validation = await new Microsoft.IdentityModel.JsonWebTokens.JsonWebTokenHandler().ValidateTokenAsync(
            h.GetProperty("context_jws").GetString()!, new Microsoft.IdentityModel.Tokens.TokenValidationParameters
            {
                ValidateIssuer = false,
                ValidateAudience = false,
                ValidateLifetime = false,
                IssuerSigningKey = _signingKey.SigningKey
            });
        Assert.True(validation.IsValid);
        var jws = (Microsoft.IdentityModel.JsonWebTokens.JsonWebToken)validation.SecurityToken;
        using var jwsPayload = JsonDocument.Parse(Microsoft.IdentityModel.Tokens.Base64UrlEncoder.DecodeBytes(jws.EncodedPayload));
        Assert.Equal(seed.TenantId.ToString("D"), jwsPayload.RootElement.GetProperty("tenant_id").GetString());
        Assert.Equal(seed.AdminUserId.ToString("D"), jwsPayload.RootElement.GetProperty("initiator_user_id").GetString());
        Assert.Equal(long.Parse(jws.GetClaim("iat").Value) + 300, long.Parse(jws.GetClaim("exp").Value));
        Assert.DoesNotContain(email, jwsPayload.RootElement.GetRawText());
    }

    [Fact(Timeout = 120000)]
    public async Task CA_NEW08_14a_Cadastro_GravaUserCreatedEMemberAddedSemDadosPessoais()
    {
        var seed = await SeedAsync();
        await using var app = CreateTestApp();
        await app.StartAsync();
        var client = ClientWith(app, TenantAdminToken(seed));

        const string email = "audit.pessoa@example.test";
        var response = await client.PostAsync($"/api/v1/tenants/{seed.TenantId:D}/users", Body(email: email, name: "Pessoa Auditada"));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        using var created = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var userId = Guid.Parse(created.RootElement.GetProperty("user_id").GetString()!);
        var password = created.RootElement.GetProperty("temporary_password").GetString()!;

        await using var db = _fixture.CreateDbContext();
        var logs = await db.AuthAuditLogs.AsNoTracking()
            .Where(a => a.UserId == userId).ToListAsync();
        Assert.Equal(2, logs.Count);

        foreach (var type in new[] { AuditEventType.USER_CREATED, AuditEventType.MEMBER_ADDED })
        {
            var log = Assert.Single(logs, l => l.EventType == type);
            Assert.Equal(seed.AdminUserId, log.ActorUserId);
            Assert.Equal(seed.TenantId, log.TenantId);
            Assert.Equal(seed.GroupId, log.GroupId);
            Assert.Null(log.TicketId);
            Assert.Equal("{}", log.Metadata);
            var all = log.Metadata + log.TicketId + log.IpAddress;
            Assert.DoesNotContain(email, all);
            Assert.DoesNotContain("Pessoa Auditada", all);
            Assert.DoesNotContain(password, all);
        }
    }

    [Fact(Timeout = 120000)]
    public async Task CA_NEW08_5_SemPermissaoOutroTenantBuyerOuAct_403()
    {
        var seed = await SeedAsync();
        await using var app = CreateTestApp();
        await app.StartAsync();
        var url = $"/api/v1/tenants/{seed.TenantId:D}/users";

        // Sem a permissão usuario:criar.
        var noPermission = await ClientWith(app, TenantAdminToken(seed, permissions: ["membro:vincular"])).PostAsync(url, Body());
        // Outro tenant: TENANT_ADMIN ativo em outro tenant tentando cadastrar neste.
        var otherTenant = await ClientWith(app, TenantAdminToken(seed, tenantId: Guid.NewGuid())).PostAsync(url, Body());
        // Escopo BUYER, mesmo com a permissão no token.
        var buyer = await ClientWith(app, TenantAdminToken(seed, scope: OperationalScope.BUYER)).PostAsync(url, Body());
        // Token de impersonation (act), mesmo com permissão e tenant corretos.
        var act = await ClientWith(app, TenantAdminToken(seed, act: new ActorClaim(seed.PlatformAdminId, "TCK-123"))).PostAsync(url, Body());

        foreach (var r in new[] { noPermission, otherTenant, buyer, act })
        {
            Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode);
            Assert.Equal("ERR-CTX-007", await ErrorCodeAsync(r));
        }

        Assert.Equal(0, await CountUsersAsync());
    }

    [Fact(Timeout = 120000)]
    public async Task CA_NEW08_6_SemToken_401()
    {
        var seed = await SeedAsync();
        await using var app = CreateTestApp();
        await app.StartAsync();

        var response = await ClientWith(app, null).PostAsync($"/api/v1/tenants/{seed.TenantId:D}/users", Body());
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("ERR-AUTH-002", await ErrorCodeAsync(response));
        Assert.Equal(0, await CountUsersAsync());
    }

    // ---- EP-17 (T-009) ----
    private string AdminTokenFor(Guid sub, Guid groupId, Guid tenantId, string[]? permissions = null) =>
        new TokenIssuer(_signingKey, _timeProvider, new ConfigurationBuilder().Build()).Issue(new AccessTokenClaims(
            Sub: sub, FamilyId: Guid.NewGuid(), PlatformRole: PlatformRole.NONE, ViewMode: ViewMode.SINGLE,
            GroupId: groupId, TenantId: tenantId, AllowedTenants: [tenantId], ActiveScope: OperationalScope.TENANT_ADMIN,
            Roles: ["GROUP_MANAGER"], Permissions: permissions ?? ["usuario:criar"], Act: null)).AccessToken;

    /// <summary>Cadastra uma pessoa pelo EP-15 (como PLATFORM_ADMIN) e devolve id e senha temporária.</summary>
    private async Task<(Guid UserId, string Email, string Password)> RegisterAsync(WebApplication app, Seed seed, string email)
    {
        var response = await ClientWith(app, PlatformAdminToken(seed))
            .PostAsync($"/api/v1/tenants/{seed.TenantId:D}/users", Body(email: email));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return (Guid.Parse(doc.RootElement.GetProperty("user_id").GetString()!), email,
            doc.RootElement.GetProperty("temporary_password").GetString()!);
    }

    private static Task<HttpResponseMessage> ReissueAsync(HttpClient client, Guid tenantId, Guid userId, string body = "{}") =>
        client.PostAsync($"/api/v1/tenants/{tenantId:D}/users/{userId:D}/temporary-password",
            new StringContent(body, Encoding.UTF8, "application/json"));

    private static Task<HttpResponseMessage> PostJsonAsync(HttpClient client, string url, object body) =>
        client.PostAsync(url, new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"));

    private async Task<UserAccount> LoadUserAsync(Guid userId)
    {
        await using var db = _fixture.CreateDbContext();
        return await db.UserAccounts.AsNoTracking().SingleAsync(u => u.Id == userId);
    }

    private async Task ExecSqlAsync(string sql)
    {
        await using var conn = new NpgsqlConnection(_fixture.GetConnectionString());
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync();
    }

    /// <summary>Segundo grupo com um tenant; vincula o usuário a ele (qualquer estado).</summary>
    private async Task<(Guid GroupId, Guid TenantId)> LinkToOtherGroupAsync(Guid userId, string status = "ACTIVE")
    {
        var now = _timeProvider.GetUtcNow();
        var groupId = Guid.NewGuid();
        var tenantId = Guid.NewGuid();
        await using var db = _fixture.CreateDbContext();
        db.EconomicGroups.Add(new EconomicGroup { Id = groupId, Name = "GRP-OUTRO", Status = EntityStatus.ACTIVE, CreatedAt = now, UpdatedAt = now });
        db.Tenants.Add(new Tenant { Id = tenantId, GroupId = groupId, Cnpj = "99000001000288", LegalName = "Tenant Outro Grupo", BranchType = BranchType.HQ, GeoLat = 0, GeoLng = 0, Status = EntityStatus.ACTIVE, CreatedAt = now, UpdatedAt = now });
        db.TenantScopes.Add(new TenantScope { Id = Guid.NewGuid(), TenantId = tenantId, Scope = OperationalScope.BUYER, IsActive = true, CreatedAt = now });
        db.TenantScopes.Add(new TenantScope { Id = Guid.NewGuid(), TenantId = tenantId, Scope = OperationalScope.TENANT_ADMIN, IsActive = true, CreatedAt = now });
        await db.SaveChangesAsync();

        var memberId = Guid.NewGuid();
        await using var db2 = _fixture.CreateDbContext();
        db2.TenantMembers.Add(new TenantMember { Id = memberId, TenantId = tenantId, UserId = userId, Status = status == "ACTIVE" ? EntityStatus.ACTIVE : EntityStatus.SUSPENDED, CreatedAt = now, UpdatedAt = now });
        db2.MemberRoles.Add(new MemberRole { Id = Guid.NewGuid(), TenantId = tenantId, TenantMemberId = memberId, RoleId = BuyerRoleId, CreatedAt = now });
        await db2.SaveChangesAsync();
        return (groupId, tenantId);
    }

    [Fact(Timeout = 120000)]
    public async Task CA_NEW08_16_Reemissao_TenantAdminEPlatformAdmin_200NovaSenha72h()
    {
        var seed = await SeedAsync();
        await using var app = CreateTestApp();
        await app.StartAsync();
        var (userId, _, original) = await RegisterAsync(app, seed, "reemite@example.test");

        _timeProvider.Advance(TimeSpan.FromHours(10));
        var asTenantAdmin = await ReissueAsync(ClientWith(app, TenantAdminToken(seed)), seed.TenantId, userId);
        Assert.Equal(HttpStatusCode.OK, asTenantAdmin.StatusCode);
        Assert.Equal("no-store", asTenantAdmin.Headers.CacheControl?.ToString());
        using var first = JsonDocument.Parse(await asTenantAdmin.Content.ReadAsStringAsync());
        Assert.Equal(new[] { "must_change_password", "temporary_password", "temporary_password_expires_at", "user_id" },
            first.RootElement.EnumerateObject().Select(x => x.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray());
        var second = first.RootElement.GetProperty("temporary_password").GetString()!;
        Assert.NotEqual(original, second);
        Assert.Equal(20, second.Length);
        Assert.True(first.RootElement.GetProperty("must_change_password").GetBoolean());
        Assert.Equal(userId.ToString("D"), first.RootElement.GetProperty("user_id").GetString());
        Assert.Equal(_timeProvider.GetUtcNow().AddHours(72).ToString("yyyy-MM-ddTHH:mm:ssZ"),
            first.RootElement.GetProperty("temporary_password_expires_at").GetString());

        var asPlatformAdmin = await ReissueAsync(ClientWith(app, PlatformAdminToken(seed)), seed.TenantId, userId);
        Assert.Equal(HttpStatusCode.OK, asPlatformAdmin.StatusCode);
        using var third = JsonDocument.Parse(await asPlatformAdmin.Content.ReadAsStringAsync());
        Assert.NotEqual(second, third.RootElement.GetProperty("temporary_password").GetString());

        // PLATFORM_ADMIN com tenant inexistente ou alvo sem vínculo → 404.
        var noTenant = await ReissueAsync(ClientWith(app, PlatformAdminToken(seed)), Guid.NewGuid(), userId);
        Assert.Equal(HttpStatusCode.NotFound, noTenant.StatusCode);
        var noLink = await ReissueAsync(ClientWith(app, PlatformAdminToken(seed)), seed.TenantId, seed.AdminUserId);
        Assert.Equal(HttpStatusCode.NotFound, noLink.StatusCode);
        Assert.Equal("ERR-CTX-008", await ErrorCodeAsync(noLink));
        // TENANT_ADMIN sem vínculo do alvo no tenant → 403 (não revela existência).
        var tenantNoLink = await ReissueAsync(ClientWith(app, TenantAdminToken(seed)), seed.TenantId, Guid.NewGuid());
        Assert.Equal(HttpStatusCode.Forbidden, tenantNoLink.StatusCode);

        // Corpo: só {}.
        var withKey = await ReissueAsync(ClientWith(app, TenantAdminToken(seed)), seed.TenantId, userId, "{\"x\":1}");
        Assert.Equal(HttpStatusCode.BadRequest, withKey.StatusCode);
        Assert.Equal("ERR-VAL-001", await ErrorCodeAsync(withKey));
        var badId = await ClientWith(app, TenantAdminToken(seed)).PostAsync(
            $"/api/v1/tenants/{seed.TenantId:D}/users/nao-uuid/temporary-password", new StringContent("{}", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, badId.StatusCode);
    }

    [Fact(Timeout = 120000)]
    public async Task CA_NEW08_17_Reemissao_InvalidaSenhaAnteriorNoLoginENoEp16()
    {
        var seed = await SeedAsync();
        await using var app = CreateTestApp();
        await app.StartAsync();
        var client = app.GetTestClient();
        var (userId, email, original) = await RegisterAsync(app, seed, "invalida@example.test");

        var reissue = await ReissueAsync(ClientWith(app, TenantAdminToken(seed)), seed.TenantId, userId);
        Assert.Equal(HttpStatusCode.OK, reissue.StatusCode);
        using var doc = JsonDocument.Parse(await reissue.Content.ReadAsStringAsync());
        var fresh = doc.RootElement.GetProperty("temporary_password").GetString()!;

        // A anterior deixa de valer no login (401, não 403) e no EP-16.
        var oldLogin = await PostJsonAsync(client, "/api/v1/auth/login", new { email, password = original });
        Assert.Equal(HttpStatusCode.Unauthorized, oldLogin.StatusCode);
        Assert.Equal("ERR-AUTH-001", await ErrorCodeAsync(oldLogin));
        var oldChange = await PostJsonAsync(client, "/api/v1/auth/change-password",
            new { email, current_password = original, new_password = "NovaSenhaForte456#" });
        Assert.Equal(HttpStatusCode.Unauthorized, oldChange.StatusCode);

        // A nova vale: login pede a troca (403 ERR-AUTH-011) e o EP-16 troca (204).
        var newLogin = await PostJsonAsync(client, "/api/v1/auth/login", new { email, password = fresh });
        Assert.Equal(HttpStatusCode.Forbidden, newLogin.StatusCode);
        Assert.Equal("ERR-AUTH-011", await ErrorCodeAsync(newLogin));
        var change = await PostJsonAsync(client, "/api/v1/auth/change-password",
            new { email, current_password = fresh, new_password = "NovaSenhaForte456#" });
        Assert.Equal(HttpStatusCode.NoContent, change.StatusCode);
    }

    [Fact(Timeout = 120000)]
    public async Task CA_NEW08_18_Reemissao_ContaSemTrocaPendenteOuSuspensa_403NadaMuda()
    {
        var seed = await SeedAsync();
        await using var app = CreateTestApp();
        await app.StartAsync();
        var admin = ClientWith(app, TenantAdminToken(seed));

        // Sem troca pendente: a pessoa já trocou a senha.
        var (doneId, doneEmail, doneTemp) = await RegisterAsync(app, seed, "ja-trocou@example.test");
        Assert.Equal(HttpStatusCode.NoContent, (await PostJsonAsync(app.GetTestClient(), "/api/v1/auth/change-password",
            new { email = doneEmail, current_password = doneTemp, new_password = "NovaSenhaForte456#" })).StatusCode);
        var before = await LoadUserAsync(doneId);
        var noPending = await ReissueAsync(admin, seed.TenantId, doneId);
        Assert.Equal(HttpStatusCode.Forbidden, noPending.StatusCode);
        Assert.Equal("ERR-CTX-007", await ErrorCodeAsync(noPending));
        var after = await LoadUserAsync(doneId);
        Assert.Equal(before.PasswordHash, after.PasswordHash);
        Assert.Equal(before.UpdatedAt, after.UpdatedAt);

        // Suspensa com troca pendente.
        var (suspId, _, _) = await RegisterAsync(app, seed, "suspensa@example.test");
        await ExecSqlAsync($"UPDATE user_account SET status = 'SUSPENDED' WHERE id = '{suspId}'");
        var beforeS = await LoadUserAsync(suspId);
        var suspended = await ReissueAsync(admin, seed.TenantId, suspId);
        Assert.Equal(HttpStatusCode.Forbidden, suspended.StatusCode);
        var afterS = await LoadUserAsync(suspId);
        Assert.Equal(beforeS.PasswordHash, afterS.PasswordHash);
        Assert.Equal(UserStatus.SUSPENDED, afterS.Status);

        await using var db = _fixture.CreateDbContext();
        Assert.False(await db.AuthAuditLogs.AnyAsync(a => a.EventType == AuditEventType.TEMP_PASSWORD_REISSUED));
    }

    [Fact(Timeout = 120000)]
    public async Task CA_NEW08_19_Reemissao_SemPermissaoOutroTenantAct_403_SemToken_401()
    {
        var seed = await SeedAsync();
        await using var app = CreateTestApp();
        await app.StartAsync();
        var (userId, _, _) = await RegisterAsync(app, seed, "alvo19@example.test");
        var hashBefore = (await LoadUserAsync(userId)).PasswordHash;

        var responses = new[]
        {
            await ReissueAsync(ClientWith(app, TenantAdminToken(seed, permissions: ["membro:vincular"])), seed.TenantId, userId),
            await ReissueAsync(ClientWith(app, TenantAdminToken(seed, tenantId: Guid.NewGuid())), seed.TenantId, userId),
            await ReissueAsync(ClientWith(app, TenantAdminToken(seed, scope: OperationalScope.BUYER)), seed.TenantId, userId),
            await ReissueAsync(ClientWith(app, TenantAdminToken(seed, act: new ActorClaim(seed.PlatformAdminId, "TCK-123"))), seed.TenantId, userId),
        };
        foreach (var r in responses)
        {
            Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode);
            Assert.Equal("ERR-CTX-007", await ErrorCodeAsync(r));
        }

        var noToken = await ReissueAsync(ClientWith(app, null), seed.TenantId, userId);
        Assert.Equal(HttpStatusCode.Unauthorized, noToken.StatusCode);
        Assert.Equal("ERR-AUTH-002", await ErrorCodeAsync(noToken));

        Assert.Equal(hashBefore, (await LoadUserAsync(userId)).PasswordHash);
    }

    [Fact(Timeout = 120000)]
    public async Task CA_NEW08_20_Reemissao_PessoaComVinculoEmOutroGrupo_403ParaAdmins_200PlatformAdmin()
    {
        var seed = await SeedAsync();
        await using var app = CreateTestApp();
        await app.StartAsync();
        var (userId, _, _) = await RegisterAsync(app, seed, "dois-grupos@example.test");
        var other = await LinkToOtherGroupAsync(userId);
        var hashBefore = (await LoadUserAsync(userId)).PasswordHash;

        // TENANT_ADMIN do grupo A (tenant A) e do grupo B (tenant B): ambos 403.
        var adminA = await ReissueAsync(ClientWith(app, TenantAdminToken(seed)), seed.TenantId, userId);
        var adminB = await ReissueAsync(ClientWith(app, AdminTokenFor(Guid.NewGuid(), other.GroupId, other.TenantId)), other.TenantId, userId);
        foreach (var r in new[] { adminA, adminB })
        {
            Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode);
            Assert.Equal("ERR-CTX-007", await ErrorCodeAsync(r));
        }

        Assert.Equal(hashBefore, (await LoadUserAsync(userId)).PasswordHash);

        // PLATFORM_ADMIN reemite normalmente.
        var platform = await ReissueAsync(ClientWith(app, PlatformAdminToken(seed)), seed.TenantId, userId);
        Assert.Equal(HttpStatusCode.OK, platform.StatusCode);
        Assert.NotEqual(hashBefore, (await LoadUserAsync(userId)).PasswordHash);
    }

    [Fact(Timeout = 120000)]
    public async Task CA_NEW08_21_Reemissao_ContaLockedComVinculoEmOutroGrupo_403ContinuaLocked()
    {
        var seed = await SeedAsync();
        await using var app = CreateTestApp();
        await app.StartAsync();
        var (userId, _, _) = await RegisterAsync(app, seed, "locked-fora@example.test");
        await LinkToOtherGroupAsync(userId, status: "SUSPENDED"); // C17 olha vínculos em qualquer estado
        await ExecSqlAsync($"UPDATE user_account SET status = 'LOCKED', failed_login_attempts = 5, locked_until = '{_timeProvider.GetUtcNow().AddMinutes(15):O}' WHERE id = '{userId}'");

        var response = await ReissueAsync(ClientWith(app, TenantAdminToken(seed)), seed.TenantId, userId);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        var user = await LoadUserAsync(userId);
        Assert.Equal(UserStatus.LOCKED, user.Status);
        Assert.Equal(5, user.FailedLoginAttempts);
        Assert.NotNull(user.LockedUntil);
    }

    [Fact(Timeout = 120000)]
    public async Task NEW08_Reemissao_ContaLockedDoProprioGrupo_VoltaActive()
    {
        var seed = await SeedAsync();
        await using var app = CreateTestApp();
        await app.StartAsync();
        var (userId, email, _) = await RegisterAsync(app, seed, "locked-dentro@example.test");
        await ExecSqlAsync($"UPDATE user_account SET status = 'LOCKED', failed_login_attempts = 5, locked_until = '{_timeProvider.GetUtcNow().AddMinutes(15):O}' WHERE id = '{userId}'");

        var response = await ReissueAsync(ClientWith(app, TenantAdminToken(seed)), seed.TenantId, userId);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var user = await LoadUserAsync(userId);
        Assert.Equal(UserStatus.ACTIVE, user.Status);
        Assert.Equal(0, user.FailedLoginAttempts);
        Assert.Null(user.LockedUntil);

        // E a nova senha já funciona (login pede a troca, em vez de 401 por bloqueio).
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var login = await PostJsonAsync(app.GetTestClient(), "/api/v1/auth/login",
            new { email, password = doc.RootElement.GetProperty("temporary_password").GetString() });
        Assert.Equal(HttpStatusCode.Forbidden, login.StatusCode);
        Assert.Equal("ERR-AUTH-011", await ErrorCodeAsync(login));
    }

    [Fact(Timeout = 120000)]
    public async Task NEW08_Reemissao_Auditoria_TempPasswordReissuedSemSenha()
    {
        var seed = await SeedAsync();
        await using var app = CreateTestApp();
        await app.StartAsync();
        var (userId, email, _) = await RegisterAsync(app, seed, "audit17@example.test");

        var response = await ReissueAsync(ClientWith(app, TenantAdminToken(seed)), seed.TenantId, userId);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var password = doc.RootElement.GetProperty("temporary_password").GetString()!;

        await using var db = _fixture.CreateDbContext();
        var log = await db.AuthAuditLogs.AsNoTracking().SingleAsync(a => a.EventType == AuditEventType.TEMP_PASSWORD_REISSUED);
        Assert.Equal(userId, log.UserId);
        Assert.Equal(seed.AdminUserId, log.ActorUserId);
        Assert.Equal(seed.TenantId, log.TenantId);
        Assert.Equal(seed.GroupId, log.GroupId);
        Assert.Equal("{}", log.Metadata);
        var all = log.Metadata + log.TicketId;
        Assert.DoesNotContain(password, all);
        Assert.DoesNotContain(email, all);
        // Sem evento Kafka nesta operação: só o do cadastro está na outbox.
        Assert.Equal(1, await db.OutboxMessages.CountAsync());
    }

    [Fact(Timeout = 120000)]
    public async Task NEW08_IF023_QuatroDesfechos_ContraOBanco()
    {
        var seed = await SeedAsync();
        await using var app = CreateTestApp();
        await app.StartAsync();
        var (pendingId, _, _) = await RegisterAsync(app, seed, "if023@example.test");

        async Task<ReissueResult> CallAsync(Guid id)
        {
            using var scope = app.Services.CreateScope();
            return await scope.ServiceProvider.GetRequiredService<IdentityService.Modules.M01Login.Interface.IUserAccountProvisioner>()
                .ReissueTemporaryPasswordAsync(id);
        }

        // Ok: LOCKED pendente volta a ACTIVE, com novo hash e nova validade.
        await ExecSqlAsync($"UPDATE user_account SET status = 'LOCKED', failed_login_attempts = 5, locked_until = '{_timeProvider.GetUtcNow().AddMinutes(15):O}' WHERE id = '{pendingId}'");
        var before = await LoadUserAsync(pendingId);
        _timeProvider.Advance(TimeSpan.FromHours(5));
        var ok = await CallAsync(pendingId);
        Assert.Equal(IdentityService.Modules.M01Login.Interface.ReissueOutcome.Ok, ok.Outcome);
        Assert.Equal(20, ok.TemporaryPassword!.Length);
        var after = await LoadUserAsync(pendingId);
        Assert.NotEqual(before.PasswordHash, after.PasswordHash);
        Assert.Equal(_timeProvider.GetUtcNow().AddHours(72), after.TemporaryPasswordExpiresAt);
        Assert.Equal(ok.TemporaryPasswordExpiresAt, after.TemporaryPasswordExpiresAt);
        Assert.Equal((UserStatus.ACTIVE, 0, true), (after.Status, after.FailedLoginAttempts, after.MustChangePassword));
        Assert.Null(after.LockedUntil);

        // NotPending: conta sem troca pendente; nada muda.
        var (doneId, _, _) = await RegisterAsync(app, seed, "if023-done@example.test");
        await ExecSqlAsync($"UPDATE user_account SET must_change_password = false, temporary_password_expires_at = NULL WHERE id = '{doneId}'");
        var doneBefore = await LoadUserAsync(doneId);
        var notPending = await CallAsync(doneId);
        Assert.Equal(IdentityService.Modules.M01Login.Interface.ReissueOutcome.NotPending, notPending.Outcome);
        Assert.Null(notPending.TemporaryPassword);
        var doneAfter = await LoadUserAsync(doneId);
        Assert.Equal(doneBefore.PasswordHash, doneAfter.PasswordHash);
        Assert.Equal(doneBefore.UpdatedAt, doneAfter.UpdatedAt);

        // Suspended: conta suspensa com troca pendente; nada muda.
        var (suspId, _, _) = await RegisterAsync(app, seed, "if023-susp@example.test");
        await ExecSqlAsync($"UPDATE user_account SET status = 'SUSPENDED' WHERE id = '{suspId}'");
        var suspBefore = await LoadUserAsync(suspId);
        var suspended = await CallAsync(suspId);
        Assert.Equal(IdentityService.Modules.M01Login.Interface.ReissueOutcome.Suspended, suspended.Outcome);
        var suspAfter = await LoadUserAsync(suspId);
        Assert.Equal((suspBefore.PasswordHash, UserStatus.SUSPENDED), (suspAfter.PasswordHash, suspAfter.Status));

        // NotFound.
        var notFound = await CallAsync(Guid.NewGuid());
        Assert.Equal(IdentityService.Modules.M01Login.Interface.ReissueOutcome.NotFound, notFound.Outcome);
        Assert.Null(notFound.TemporaryPassword);
    }

    private async Task<string> CreateDatabaseAsync()
    {
        var master = _fixture.GetConnectionString();
        var name = $"identity_test_new08_{Guid.NewGuid():N}";
        await ExecAsync(master, $"CREATE DATABASE \"{name}\"");
        return new NpgsqlConnectionStringBuilder(master) { Database = name }.ConnectionString;
    }

    private static async Task MigrateToAsync(string connStr, string migrationId)
    {
        var options = new DbContextOptionsBuilder<IdentityDbContext>()
            .UseNpgsql(connStr).UseSnakeCaseNamingConvention().Options;
        await using var db = new IdentityDbContext(options);
        await db.GetService<IMigrator>().MigrateAsync(migrationId);
    }

    private static async Task ExecAsync(string connStr, string sql)
    {
        await using var conn = new NpgsqlConnection(connStr);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<string> ScalarAsync(string connStr, string sql)
    {
        await using var conn = new NpgsqlConnection(connStr);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToString(await cmd.ExecuteScalarAsync())!;
    }

    private static Task<string> SchemaFingerprintAsync(string connStr) => ScalarAsync(connStr,
        "SELECT (SELECT string_agg(table_name||'.'||column_name||':'||data_type||':'||is_nullable||':'||coalesce(column_default,''), ';' ORDER BY table_name, column_name) " +
        "FROM information_schema.columns WHERE table_schema=current_schema()) " +
        "|| '#' || (SELECT string_agg(conname||'='||pg_get_constraintdef(oid), ';' ORDER BY conname) FROM pg_constraint WHERE contype='c') " +
        $"|| '#' || (SELECT permissions::text FROM role WHERE id='{GroupManagerId}')");

    private static string FindRepoFile(string relative)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "IdentityService.slnx"))) dir = dir.Parent;
        Assert.NotNull(dir);
        return Path.Combine(dir!.FullName, relative);
    }

    // ---- T-036: EP-15 com convite (REQ-014). Envio sempre por dublê, nunca o Resend. ----

    private sealed class InviteMailer : IPasswordResetMailer
    {
        public System.Collections.Concurrent.ConcurrentQueue<(MailMessageKind Kind, string Email, PasswordResetEmailContent Content)> Messages { get; } = new();
        public int ResetCodes;

        public Task<bool> SendCodeAsync(string email, string code, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref ResetCodes);
            return Task.FromResult(true);
        }

        public Task<bool> SendPasswordChangedAsync(string email, DateTimeOffset changedAt, CancellationToken cancellationToken = default) =>
            Task.FromResult(true);

        public Task<bool> SendMessageAsync(MailMessageKind kind, string email, PasswordResetEmailContent content, CancellationToken cancellationToken = default)
        {
            Messages.Enqueue((kind, email, content));
            return Task.FromResult(true);
        }
    }

    /// <summary>App de teste com o esqueci-senha real (fila, worker, rotas) e o envio por dublê.</summary>
    private WebApplication CreateInviteApp(InviteMailer mailer, bool sendingEnabled = true) => CreateTestApp(services =>
    {
        services.AddSingleton<IPasswordResetMailer>(mailer);
        services.AddM01PasswordReset(PasswordResetSettings.Resolve(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [PasswordResetSettings.EnabledVariable] = sendingEnabled ? "true" : "false",
            [PasswordResetSettings.ApiKeyVariable] = "re_teste_" + Guid.NewGuid().ToString("N"),
            [PasswordResetSettings.EmailFromVariable] = "Remetente Teste <nao-responda@example.test>"
        }).Build()));
    });

    private static async Task WaitUntil(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "condição não atingida a tempo");
            await Task.Delay(50);
        }
    }

    private async Task<(JsonElement Body, Guid UserId)> CreateInviteAsync(WebApplication app, Seed seed, string email)
    {
        var response = await ClientWith(app, TenantAdminToken(seed)).PostAsync($"/api/v1/tenants/{seed.TenantId:D}/users",
            Body(email: email, name: "Pessoa Convidada", mode: "INVITE"));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();
        return (body, Guid.Parse(body.GetProperty("user_id").GetString()!));
    }

    [Fact(Timeout = 120000)]
    public async Task AC_014_2_AC_014_7_Convite_201SemSenha_CodigoNoRedisEPorEmail_AuditoriaInviteSent()
    {
        var seed = await SeedAsync();
        var mailer = new InviteMailer();
        await using var app = CreateInviteApp(mailer);
        await app.StartAsync();
        const string email = "convidada@example.test";

        var (body, userId) = await CreateInviteAsync(app, seed, email);

        var expires = _timeProvider.GetUtcNow().AddHours(72).ToString("yyyy-MM-ddTHH:mm:ssZ");
        Assert.Equal(new[]
        {
            "can_view_group", "created_at", "credential_mode", "email", "invite_expires_at", "is_owner", "member_id", "must_change_password",
            "name", "platform_role", "roles", "status", "temporary_password_expires_at", "tenant_id", "user_id"
        }, body.EnumerateObject().Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray());
        Assert.Equal("INVITE", body.GetProperty("credential_mode").GetString());
        Assert.Equal(expires, body.GetProperty("invite_expires_at").GetString());

        await using var db = _fixture.CreateDbContext();
        var user = await db.UserAccounts.AsNoTracking().SingleAsync(u => u.Id == userId);
        Assert.True(user.MustChangePassword);
        Assert.Equal(expires, user.TemporaryPasswordExpiresAt!.Value.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ"));
        Assert.StartsWith("$argon2id$", user.PasswordHash);

        // AC-014.2: o e-mail de convite chega ao dublê, com o código guardado (hash) em invite:code:{user_id}.
        await WaitUntil(() => !mailer.Messages.IsEmpty);
        var mail = Assert.Single(mailer.Messages);
        Assert.Equal(MailMessageKind.InviteCode, mail.Kind);
        Assert.Equal(email, mail.Email);
        Assert.Equal("Seu convite para o Portal B2B", mail.Content.Subject);
        Assert.Contains("vale por 72 horas", mail.Content.Text);
        var match = System.Text.RegularExpressions.Regex.Match(mail.Content.Text, "[0-9A-Z]{4}-[0-9A-Z]{4}");
        Assert.True(match.Success);
        Assert.True(PasswordResetCode.TryNormalize(match.Value, out var code));
        var stored = await app.Services.GetRequiredService<IUserCodeStore>().ReadAsync(UserCodeFamily.Invite, userId);
        Assert.NotNull(stored);
        Assert.True(app.Services.GetRequiredService<UserCodes>().Matches(stored!, code));
        Assert.Equal(PasswordResetCode.Fingerprint(user.PasswordHash), stored!.Payload);

        // AC-014.7: INVITE_SENT com só {resend:false}, além do cadastro e do vínculo; nada de e-mail, nome nem código.
        var logs = await db.AuthAuditLogs.AsNoTracking().Where(a => a.UserId == userId).ToListAsync();
        Assert.Equal(
            new[] { AuditEventType.INVITE_SENT, AuditEventType.MEMBER_ADDED, AuditEventType.USER_CREATED },
            logs.Select(l => l.EventType).OrderBy(t => t.ToString(), StringComparer.Ordinal).ToArray());
        var invite = Assert.Single(logs, l => l.EventType == AuditEventType.INVITE_SENT);
        Assert.Equal(seed.AdminUserId, invite.ActorUserId);
        Assert.Equal(seed.TenantId, invite.TenantId);
        Assert.Equal("{\"resend\": false}", invite.Metadata);
        Assert.DoesNotContain(email, string.Concat(logs.Select(l => l.Metadata)));
        Assert.DoesNotContain(match.Value, string.Concat(logs.Select(l => l.Metadata)));
    }

    [Fact(Timeout = 120000)]
    public async Task AC_014_1_Convite_SemSenhaUtilizavel_EsqueciSenhaJaRecusaTrocaPendente()
    {
        var seed = await SeedAsync();
        var mailer = new InviteMailer();
        await using var app = CreateInviteApp(mailer);
        await app.StartAsync();
        const string email = "sem.senha@example.test";
        var (_, userId) = await CreateInviteAsync(app, seed, email);
        await WaitUntil(() => !mailer.Messages.IsEmpty);
        var inviteCode = System.Text.RegularExpressions.Regex.Match(Assert.Single(mailer.Messages).Content.Text, "[0-9A-Z]{4}-[0-9A-Z]{4}").Value;

        await using var db = _fixture.CreateDbContext();
        var hashBefore = (await db.UserAccounts.AsNoTracking().SingleAsync(u => u.Id == userId)).PasswordHash;

        // Ninguém recebeu senha: o login com qualquer senha válida no formato falha como credencial inválida.
        foreach (var password in new[] { "Qualquer-Senha-1!", "Outra-Senha-Forte-2#" })
        {
            var login = await app.GetTestClient().PostAsync("/api/v1/auth/login", new StringContent(
                JsonSerializer.Serialize(new { email, password }), Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.Unauthorized, login.StatusCode);
        }

        // Regressão (S-1, sem mudar o esqueci-senha): o pedido de reset da conta convidada não gera código nem envio...
        var worker = app.Services.GetServices<IHostedService>().OfType<PasswordResetWorker>().Single();
        await worker.ProcessAsync(new PasswordResetWorkItem(email, null, Guid.NewGuid()));
        Assert.Null(await app.Services.GetRequiredService<IPasswordResetCodeStore>().ReadAsync(userId));
        Assert.Equal(0, mailer.ResetCodes);

        // ...e a confirmação do reset não aceita o código do convite.
        var confirm = await app.GetTestClient().PostAsync("/api/v1/auth/password-reset/confirm", new StringContent(
            JsonSerializer.Serialize(new { email, code = inviteCode, new_password = "Nova-Senha-Forte-1!" }), Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.Unauthorized, confirm.StatusCode);
        Assert.Equal("ERR-AUTH-001", await ErrorCodeAsync(confirm));

        var after = await db.UserAccounts.AsNoTracking().SingleAsync(u => u.Id == userId);
        Assert.Equal(hashBefore, after.PasswordHash);
        Assert.True(after.MustChangePassword);
    }

    [Fact(Timeout = 120000)]
    public async Task AC_014_6_Convite_EnvioDesligado_503ErrSys002_NadaCriado()
    {
        var seed = await SeedAsync();
        var mailer = new InviteMailer();
        await using var app = CreateInviteApp(mailer, sendingEnabled: false);
        await app.StartAsync();

        var response = await ClientWith(app, TenantAdminToken(seed)).PostAsync($"/api/v1/tenants/{seed.TenantId:D}/users",
            Body(mode: "INVITE"));

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("ERR-SYS-002", await ErrorCodeAsync(response));
        Assert.Equal(0, await CountUsersAsync());
        await using var db = _fixture.CreateDbContext();
        Assert.False(await db.AuthAuditLogs.AnyAsync());
        Assert.False(await db.OutboxMessages.AnyAsync());
        Assert.Empty(mailer.Messages);

        // A senha temporária segue funcionando com o envio desligado.
        var temporary = await ClientWith(app, TenantAdminToken(seed)).PostAsync($"/api/v1/tenants/{seed.TenantId:D}/users", Body());
        Assert.Equal(HttpStatusCode.Created, temporary.StatusCode);
    }

    [Fact(Timeout = 120000)]
    public async Task AC_014_8_Convite_AutorizacaoEIsolamentoDoEp15_403SemCriarNemEnviar()
    {
        var seed = await SeedAsync();
        var mailer = new InviteMailer();
        await using var app = CreateInviteApp(mailer);
        await app.StartAsync();
        var url = $"/api/v1/tenants/{seed.TenantId:D}/users";

        var tokens = new[]
        {
            TenantAdminToken(seed, permissions: ["membro:vincular"]),
            TenantAdminToken(seed, tenantId: Guid.NewGuid()),
            TenantAdminToken(seed, scope: OperationalScope.BUYER),
            TenantAdminToken(seed, act: new ActorClaim(seed.PlatformAdminId, "TCK-123"))
        };
        foreach (var token in tokens)
        {
            var r = await ClientWith(app, token).PostAsync(url, Body(mode: "INVITE"));
            Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode);
            Assert.Equal("ERR-CTX-007", await ErrorCodeAsync(r));
        }

        Assert.Equal(0, await CountUsersAsync());

        // PLATFORM_ADMIN segue podendo, como no EP-15.
        var platform = await ClientWith(app, PlatformAdminToken(seed)).PostAsync(url, Body(mode: "INVITE"));
        Assert.Equal(HttpStatusCode.Created, platform.StatusCode);
        await WaitUntil(() => mailer.Messages.Count == 1);
    }
    // ---- T-037: EP-43 reenviar convite (REQ-014). ----

    private static string InviteUrl(Seed seed, Guid userId) => $"/api/v1/tenants/{seed.TenantId:D}/users/{userId:D}/invite";

    private static StringContent EmptyObject() => new("{}", Encoding.UTF8, "application/json");

    private static string CodeIn(PasswordResetEmailContent content) =>
        System.Text.RegularExpressions.Regex.Match(content.Text, "[0-9A-Z]{4}-[0-9A-Z]{4}").Value;

    private async Task<Guid> CreateTemporaryAsync(WebApplication app, Seed seed, string email)
    {
        var response = await ClientWith(app, TenantAdminToken(seed)).PostAsync($"/api/v1/tenants/{seed.TenantId:D}/users", Body(email: email));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return Guid.Parse(JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("user_id").GetString()!);
    }

    [Fact(Timeout = 120000)]
    public async Task AC_014_5_AC_014_7_Reenvio_202NovoCodigoENovoPrazo_CodigoAntigoNaoVale_InviteSentResendTrue()
    {
        var seed = await SeedAsync();
        var mailer = new InviteMailer();
        await using var app = CreateInviteApp(mailer);
        await app.StartAsync();
        const string email = "reenvio@example.test";
        var (_, userId) = await CreateInviteAsync(app, seed, email);
        await WaitUntil(() => mailer.Messages.Count == 1);
        var oldCode = CodeIn(mailer.Messages.Single().Content);

        _timeProvider.Advance(TimeSpan.FromHours(1));
        var response = await ClientWith(app, TenantAdminToken(seed)).PostAsync(InviteUrl(seed, userId), EmptyObject());
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.Accepted, $"{response.StatusCode}: {text}");
        var expires = _timeProvider.GetUtcNow().AddHours(72).ToString("yyyy-MM-ddTHH:mm:ssZ");
        var body = JsonDocument.Parse(text).RootElement;
        Assert.Equal(["invite_expires_at"], body.EnumerateObject().Select(p => p.Name));
        Assert.Equal(expires, body.GetProperty("invite_expires_at").GetString());

        // Novo e-mail de convite com outro código; só o novo confere com o guardado, preso à nova impressão.
        await WaitUntil(() => mailer.Messages.Count == 2);
        var mail = mailer.Messages.Last();
        Assert.Equal((MailMessageKind.InviteCode, email), (mail.Kind, mail.Email));
        var newCode = CodeIn(mail.Content);
        Assert.NotEqual(oldCode, newCode);
        await using var db = _fixture.CreateDbContext();
        var user = await db.UserAccounts.AsNoTracking().SingleAsync(u => u.Id == userId);
        Assert.True(user.MustChangePassword);
        Assert.Equal(expires, user.TemporaryPasswordExpiresAt!.Value.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ"));
        var stored = await app.Services.GetRequiredService<IUserCodeStore>().ReadAsync(UserCodeFamily.Invite, userId);
        var codes = app.Services.GetRequiredService<UserCodes>();
        Assert.True(PasswordResetCode.TryNormalize(newCode, out var normalizedNew));
        Assert.True(PasswordResetCode.TryNormalize(oldCode, out var normalizedOld));
        Assert.True(codes.Matches(stored!, normalizedNew));
        Assert.False(codes.Matches(stored!, normalizedOld));
        Assert.Equal(PasswordResetCode.Fingerprint(user.PasswordHash), stored!.Payload);

        // AC-014.7: duas linhas INVITE_SENT, a do reenvio com só {resend:true}.
        var invites = await db.AuthAuditLogs.AsNoTracking()
            .Where(a => a.UserId == userId && a.EventType == AuditEventType.INVITE_SENT)
            .OrderBy(a => a.CreatedAt).Select(a => a.Metadata).ToListAsync();
        Assert.Equal(["{\"resend\": false}", "{\"resend\": true}"], invites);
    }

    [Fact(Timeout = 120000)]
    public async Task AC_014_5_Reenvio_SemTrocaPendente404_ActEOutroTenant403_SemEnviar()
    {
        var seed = await SeedAsync();
        var mailer = new InviteMailer();
        await using var app = CreateInviteApp(mailer);
        await app.StartAsync();
        var userId = await CreateTemporaryAsync(app, seed, "ativa@example.test");
        await using (var db = _fixture.CreateDbContext())
        {
            await db.UserAccounts.Where(u => u.Id == userId).ExecuteUpdateAsync(s => s
                .SetProperty(u => u.MustChangePassword, false)
                .SetProperty(u => u.TemporaryPasswordExpiresAt, (DateTimeOffset?)null));
        }

        var notPending = await ClientWith(app, TenantAdminToken(seed)).PostAsync(InviteUrl(seed, userId), EmptyObject());
        Assert.Equal(HttpStatusCode.NotFound, notPending.StatusCode);
        Assert.Equal("ERR-CTX-008", await ErrorCodeAsync(notPending));
        Assert.Equal(HttpStatusCode.NotFound, (await ClientWith(app, PlatformAdminToken(seed)).PostAsync(InviteUrl(seed, Guid.NewGuid()), EmptyObject())).StatusCode);

        foreach (var token in new[]
                 {
                     TenantAdminToken(seed, act: new ActorClaim(seed.PlatformAdminId, "TCK-1")),
                     TenantAdminToken(seed, tenantId: Guid.NewGuid()),
                     TenantAdminToken(seed, permissions: ["membro:vincular"])
                 })
        {
            var r = await ClientWith(app, token).PostAsync(InviteUrl(seed, userId), EmptyObject());
            Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode);
        }

        await using var check = _fixture.CreateDbContext();
        Assert.False(await check.AuthAuditLogs.AnyAsync(a => a.EventType == AuditEventType.INVITE_SENT));
        Assert.Null(await app.Services.GetRequiredService<IUserCodeStore>().ReadAsync(UserCodeFamily.Invite, userId));
        Assert.Empty(mailer.Messages);
    }

    [Fact(Timeout = 120000)]
    public async Task AC_014_5_Reenvio_EnvioDesligado_503ErrSys002_NadaMuda()
    {
        var seed = await SeedAsync();
        var mailer = new InviteMailer();
        await using var app = CreateInviteApp(mailer, sendingEnabled: false);
        await app.StartAsync();
        var userId = await CreateTemporaryAsync(app, seed, "desligado@example.test");
        await using var db = _fixture.CreateDbContext();
        var before = await db.UserAccounts.AsNoTracking().SingleAsync(u => u.Id == userId);

        var response = await ClientWith(app, TenantAdminToken(seed)).PostAsync(InviteUrl(seed, userId), EmptyObject());
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("ERR-SYS-002", await ErrorCodeAsync(response));
        var after = await db.UserAccounts.AsNoTracking().SingleAsync(u => u.Id == userId);
        Assert.Equal((before.PasswordHash, before.TemporaryPasswordExpiresAt), (after.PasswordHash, after.TemporaryPasswordExpiresAt));
        Assert.False(await db.AuthAuditLogs.AnyAsync(a => a.EventType == AuditEventType.INVITE_SENT));
        Assert.Empty(mailer.Messages);
    }

    [Fact(Timeout = 120000)]
    public async Task AC_014_5_ReemissaoDeSenhaNumaContaConvidada_ApagaOConviteEDevolveASenha()
    {
        var seed = await SeedAsync();
        var mailer = new InviteMailer();
        await using var app = CreateInviteApp(mailer);
        await app.StartAsync();
        var (_, userId) = await CreateInviteAsync(app, seed, "troca.modo@example.test");
        var store = app.Services.GetRequiredService<IUserCodeStore>();
        Assert.NotNull(await store.ReadAsync(UserCodeFamily.Invite, userId));

        var response = await ClientWith(app, TenantAdminToken(seed)).PostAsync(
            $"/api/v1/tenants/{seed.TenantId:D}/users/{userId:D}/temporary-password", EmptyObject());
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.False(string.IsNullOrEmpty(body.GetProperty("temporary_password").GetString()));
        Assert.Null(await store.ReadAsync(UserCodeFamily.Invite, userId));
    }

    // ---- T-038: EP-44 aceitar convite (REQ-014) ----

    private const string AcceptPath = "/api/v1/auth/invite/accept";

    private static Task<HttpResponseMessage> AcceptAsync(HttpClient client, string email, string code, string password) =>
        client.PostAsync(AcceptPath, new StringContent(
            JsonSerializer.Serialize(new { email, code, new_password = password }), Encoding.UTF8, "application/json"));

    private static async Task<string> InviteCodeAsync(InviteMailer mailer)
    {
        await WaitUntil(() => !mailer.Messages.IsEmpty);
        return System.Text.RegularExpressions.Regex.Match(mailer.Messages.Last().Content.Text, "[0-9A-Z]{4}-[0-9A-Z]{4}").Value;
    }

    [Fact(Timeout = 120000)]
    public async Task AC_014_3_AC_014_7_AceitarConvite_GravaSenha_LoginFuncionaEAuditaSemSegredo()
    {
        var seed = await SeedAsync();
        var mailer = new InviteMailer();
        await using var app = CreateInviteApp(mailer);
        await app.StartAsync();
        const string email = "aceita@example.test";
        const string password = "Senha-Do-Convite-1!";
        var (_, userId) = await CreateInviteAsync(app, seed, email);
        var code = await InviteCodeAsync(mailer);
        var client = app.GetTestClient();

        var response = await AcceptAsync(client, email, code, password);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);

        var user = await LoadUserAsync(userId);
        Assert.False(user.MustChangePassword);
        Assert.Null(user.TemporaryPasswordExpiresAt);
        Assert.Null(await app.Services.GetRequiredService<IUserCodeStore>().ReadAsync(UserCodeFamily.Invite, userId));

        var login = await client.PostAsync("/api/v1/auth/login", new StringContent(
            JsonSerializer.Serialize(new { email, password }), Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);

        // Código de uso único: a repetição é o 401 genérico.
        var replay = await AcceptAsync(client, email, code, "Outra-Senha-Forte-2#");
        Assert.Equal(HttpStatusCode.Unauthorized, replay.StatusCode);

        await using var db = _fixture.CreateDbContext();
        var accepted = Assert.Single(await db.AuthAuditLogs.AsNoTracking()
            .Where(a => a.UserId == userId && a.EventType == AuditEventType.INVITE_ACCEPTED).ToListAsync());
        Assert.Equal("{}", accepted.Metadata);
    }

    [Fact(Timeout = 120000)]
    public async Task AC_014_4_AceitarConvite_CodigoErradoVencidoEsgotadoOuContaExcluida_401Generico()
    {
        var seed = await SeedAsync();
        var mailer = new InviteMailer();
        await using var app = CreateInviteApp(mailer);
        await app.StartAsync();
        var client = app.GetTestClient();
        const string password = "Senha-Do-Convite-1!";

        var (_, wrongId) = await CreateInviteAsync(app, seed, "errado@example.test");
        var wrongCode = await InviteCodeAsync(mailer);
        var other = wrongCode.StartsWith('0') ? "1" + wrongCode[1..] : "0" + wrongCode[1..];
        var hashBefore = (await LoadUserAsync(wrongId)).PasswordHash;

        // Código errado; conta inexistente; senha fora da política (422 antes de consultar qualquer coisa).
        var wrong = await AcceptAsync(client, "errado@example.test", other, password);
        Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
        Assert.Equal("ERR-AUTH-001", await ErrorCodeAsync(wrong));
        var unknown = await AcceptAsync(client, "ninguem@example.test", wrongCode, password);
        Assert.Equal("ERR-AUTH-001", await ErrorCodeAsync(unknown));
        var weak = await AcceptAsync(client, "errado@example.test", wrongCode, "curta");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, weak.StatusCode);
        Assert.Equal("ERR-VAL-003", await ErrorCodeAsync(weak));

        // Esgotado: depois do máximo de tentativas o código certo também falha.
        for (var i = 0; i < 6; i++)
        {
            await AcceptAsync(client, "errado@example.test", other, password);
        }

        Assert.Equal(HttpStatusCode.Unauthorized, (await AcceptAsync(client, "errado@example.test", wrongCode, password)).StatusCode);

        // Vencido: sem código no Redis.
        var (_, expiredId) = await CreateInviteAsync(app, seed, "vencido@example.test");
        var expiredCode = await InviteCodeAsync(mailer);
        var store = app.Services.GetRequiredService<IUserCodeStore>();
        await store.ConsumeAsync(UserCodeFamily.Invite, expiredId, (await store.ReadAsync(UserCodeFamily.Invite, expiredId))!);
        Assert.Equal(HttpStatusCode.Unauthorized, (await AcceptAsync(client, "vencido@example.test", expiredCode, password)).StatusCode);

        // Conta excluída com convite pendente.
        var (_, deletedId) = await CreateInviteAsync(app, seed, "excluida@example.test");
        var deletedCode = await InviteCodeAsync(mailer);
        await ExecSqlAsync($"UPDATE user_account SET status = 'DELETED', status_before_delete = 'ACTIVE', deleted_at = now(), deleted_by = '{seed.PlatformAdminId}' WHERE id = '{deletedId}'");
        var deleted = await AcceptAsync(client, "excluida@example.test", deletedCode, password);
        Assert.Equal(HttpStatusCode.Unauthorized, deleted.StatusCode);
        Assert.Equal("ERR-AUTH-001", await ErrorCodeAsync(deleted));

        // Nada mudou nas contas recusadas.
        Assert.Equal(hashBefore, (await LoadUserAsync(wrongId)).PasswordHash);
        Assert.True((await LoadUserAsync(wrongId)).MustChangePassword);
        Assert.True((await LoadUserAsync(deletedId)).MustChangePassword);
        await using var db = _fixture.CreateDbContext();
        Assert.False(await db.AuthAuditLogs.AnyAsync(a => a.EventType == AuditEventType.INVITE_ACCEPTED));
    }
}
