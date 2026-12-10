using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using IdentityService.Modules.M00Transversal;
using IdentityService.Modules.M00Transversal.Auth;
using IdentityService.Modules.M01Login;
using IdentityService.Modules.M02Refresh;
using IdentityService.Modules.M03Contexto;
using IdentityService.Modules.M04Tenants;
using IdentityService.Modules.M05Membros;
using IdentityService.Modules.M06Impersonation;
using IdentityService.Modules.M07Chaves;
using IdentityService.Modules.M07Chaves.Interface;
using IdentityService.Modules.M08Acessos;
using IdentityService.Modules.M09Logout;
using IdentityService.Modules.M10EstadoUsuario;
using IdentityService.Modules.M11Esquema;
using IdentityService.Modules.M11Esquema.Persistence;
using IdentityService.Modules.M11Esquema.Persistence.Entities;
using IdentityService.Modules.M11Esquema.Persistence.Enums;
using IdentityService.Modules.M12EstadoTenant;
using IdentityService.Modules.M13Isolamento;
using IdentityService.Modules.M13Isolamento.Interface;
using IdentityService.Modules.M14Eventos;
using IdentityService.Tests.Fixtures;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Npgsql;
using Xunit;

namespace IdentityService.Tests;

/// <summary>
/// NEW-12 (T-008, ADR-17 §2 "Carga inicial"): carga inicial do EV-06 por variável na subida. Banco compartilhado: cada teste
/// começa e termina com o banco limpo, então nenhuma linha <c>empresa_atualizada</c> sobra para os outros testes.
/// </summary>
[Trait("Fase", "NEW12")]
[Collection("SharedContainers")]
public class EmpresaEstadoCargaTests : IAsyncLifetime
{
    private const string FakeHash = "$argon2id$v=19$m=19456,t=2,p=1$c29tZXNhbHQ$c29tZWhhc2g";
    private const string FailTrigger = "trg_t008_falha_tenant";

    private readonly TestcontainersFixture _fixture;
    private readonly TestSigningKey _signingKey = new("key-2026-01");

    // Instante com frações abaixo do microssegundo: o banco guarda 6 casas, a memória 7.
    private readonly TestTimeProvider _timeProvider =
        new(new DateTimeOffset(2026, 12, 8, 14, 0, 0, TimeSpan.Zero).AddTicks(1_234_567));

    public EmpresaEstadoCargaTests(TestcontainersFixture fixture)
    {
        _fixture = fixture;
    }

    public Task InitializeAsync() => _fixture.CleanDatabaseAsync();

    public async Task DisposeAsync()
    {
        await ExecAsync($"DROP TRIGGER IF EXISTS {FailTrigger} ON outbox_message; DROP FUNCTION IF EXISTS {FailTrigger}_fn()");
        await _fixture.CleanDatabaseAsync();
    }

    // ---- infraestrutura do teste ----

    private sealed class CaptureProvider : ILoggerProvider
    {
        public ConcurrentQueue<(string Category, LogLevel Level, string Text)> Entries { get; } = new();
        public ILogger CreateLogger(string categoryName) => new CaptureLogger(categoryName, Entries);
        public void Dispose() { }

        private sealed class CaptureLogger(string category, ConcurrentQueue<(string, LogLevel, string)> entries) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
                => entries.Enqueue((category, logLevel, formatter(state, exception)));
        }
    }

    private WebApplication CreateApp(string? enabled = "true", string? initialLoad = null, CaptureProvider? capture = null, string? connectionString = null)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddRouting();
        if (capture is not null)
        {
            builder.Logging.AddProvider(capture);
        }

        var cs = connectionString ?? _fixture.GetConnectionString();
        builder.Configuration["DB_CONNECTION_STRING"] = cs;
        builder.Configuration["REDIS_CONNECTION_STRING"] = _fixture.GetRedisConnectionString();
        builder.Configuration["KAFKA_BOOTSTRAP_SERVERS"] = _fixture.GetKafkaBootstrapServers();
        if (enabled is not null)
        {
            builder.Configuration[EmpresaEventSettings.EnabledVariable] = enabled;
        }

        if (initialLoad is not null)
        {
            builder.Configuration[EmpresaEventSettings.InitialLoadVariable] = initialLoad;
        }

        builder.Services.AddSingleton<ISigningKey>(_signingKey);
        builder.Services.AddSingleton<TimeProvider>(_timeProvider);
        builder.Services.AddSingleton(EmpresaEventSettings.Resolve(builder.Configuration));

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
        builder.Services.AddM10EstadoUsuario();
        builder.Services.AddDbContext<IdentityDbContext>((sp, options) =>
        {
            var isolation = sp.GetRequiredService<ITenantIsolation>();
            options.UseNpgsql(cs)
                .UseSnakeCaseNamingConvention()
                .AddInterceptors(isolation.CreateInterceptors(sp));
            foreach (var interceptor in sp.GetServices<IInterceptor>())
            {
                options.AddInterceptors(interceptor);
            }
        });
        builder.Services.AddM11Esquema(builder.Configuration);
        builder.Services.AddM12EstadoTenant();
        builder.Services.AddM13Isolamento();
        builder.Services.AddM14Eventos(builder.Configuration);

        var app = builder.Build();
        app.UseM00Transversal();
        app.MapM01Login();
        app.MapM04Tenants();
        app.MapM12EstadoTenant();
        return app;
    }

    private static Task<EmpresaEstadoCargaResult> RunLoadAsync(WebApplication app) =>
        app.Services.GetRequiredService<EmpresaEstadoCarga>().RunAsync();

    private sealed record Seeded(Guid TenantId, Guid GroupId, string Cnpj, string LegalName);

    private async Task<List<Seeded>> SeedTenantsAsync(int count, EntityStatus status = EntityStatus.ACTIVE)
    {
        var now = _timeProvider.GetUtcNow();
        var groupId = Guid.NewGuid();
        var seeded = new List<Seeded>();
        await using var db = _fixture.CreateDbContext(new AuthContext { BypassTenantFilter = true });
        db.EconomicGroups.Add(new EconomicGroup { Id = groupId, Name = $"Grupo {groupId:N}", Status = EntityStatus.ACTIVE, CreatedAt = now, UpdatedAt = now });
        for (var i = 0; i < count; i++)
        {
            var tenantId = Guid.NewGuid();
            var cnpj = Random.Shared.NextInt64(10_000_000_000_000, 99_999_999_999_999).ToString();
            var legalName = $"Razao Sentinela {tenantId:N}";
            db.Tenants.Add(new Tenant
            {
                Id = tenantId, GroupId = groupId, Cnpj = cnpj, LegalName = legalName, BranchType = BranchType.HQ,
                GeoLat = -15.793889m, GeoLng = -47.882778m, Status = status, CreatedAt = now, UpdatedAt = now
            });
            db.TenantScopes.Add(new TenantScope { Id = Guid.CreateVersion7(), TenantId = tenantId, Scope = OperationalScope.BUYER, IsActive = true, CreatedAt = now });
            db.TenantScopes.Add(new TenantScope { Id = Guid.CreateVersion7(), TenantId = tenantId, Scope = OperationalScope.SUPPLIER, IsActive = false, CreatedAt = now });
            db.TenantScopes.Add(new TenantScope { Id = Guid.CreateVersion7(), TenantId = tenantId, Scope = OperationalScope.TENANT_ADMIN, IsActive = true, CreatedAt = now });
            seeded.Add(new Seeded(tenantId, groupId, cnpj, legalName));
        }

        await db.SaveChangesAsync();
        return seeded;
    }

    private async Task<string> SeedPlatformAdminTokenAsync()
    {
        var now = _timeProvider.GetUtcNow();
        var adminId = Guid.NewGuid();
        await using (var db = _fixture.CreateDbContext())
        {
            db.UserAccounts.Add(new UserAccount
            {
                Id = adminId, Email = $"platform-{adminId:N}@example.test", PasswordHash = FakeHash, Name = "Platform Teste",
                PlatformRole = PlatformRole.PLATFORM_ADMIN, CreatedAt = now, UpdatedAt = now
            });
            await db.SaveChangesAsync();
        }

        return new TokenIssuer(_signingKey, _timeProvider, new ConfigurationBuilder().Build()).Issue(new AccessTokenClaims(
            Sub: adminId, FamilyId: Guid.NewGuid(), PlatformRole: PlatformRole.PLATFORM_ADMIN, ViewMode: ViewMode.NONE,
            GroupId: null, TenantId: null, AllowedTenants: [], ActiveScope: null, Roles: [], Permissions: [], Act: null)).AccessToken;
    }

    private static async Task<HttpResponseMessage> PatchStatusAsync(WebApplication app, string token, Guid tenantId, string status)
    {
        var client = app.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var body = JsonSerializer.Serialize(new { status, reason = "Motivo de teste do estado" });
        return await client.PatchAsync($"/api/v1/tenants/{tenantId:D}/status", new StringContent(body, Encoding.UTF8, "application/json"));
    }

    private async Task ExecAsync(string sql, string? connectionString = null)
    {
        await using var conn = new NpgsqlConnection(connectionString ?? _fixture.GetConnectionString());
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        await cmd.ExecuteNonQueryAsync();
    }

    private async Task<string> ScalarAsync(string sql)
    {
        await using var conn = new NpgsqlConnection(_fixture.GetConnectionString());
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        return Convert.ToString(await cmd.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture) ?? "";
    }

    private sealed record Message(JsonElement Payload, Dictionary<string, string> Headers, string Key, string Status);

    private async Task<List<Message>> MessagesAsync()
    {
        await using var db = _fixture.CreateDbContext(new AuthContext { BypassTenantFilter = true });
        var rows = await db.OutboxMessages.AsNoTracking().Where(m => m.Topic == "empresa_atualizada")
            .OrderBy(m => m.CreatedAt).ThenBy(m => m.Id).ToListAsync();
        return rows.Select(r => new Message(JsonDocument.Parse(r.Payload).RootElement.Clone(),
            JsonSerializer.Deserialize<Dictionary<string, string>>(r.Headers)!, r.PartitionKey, r.Status.ToString())).ToList();
    }

    private static DateTimeOffset At(JsonElement payload, string key) =>
        DateTimeOffset.Parse(payload.GetProperty(key).GetString()!, null, System.Globalization.DateTimeStyles.RoundtripKind);

    private async Task<DateTimeOffset> DbUpdatedAtAsync(Guid tenantId)
    {
        await using var db = _fixture.CreateDbContext(new AuthContext { BypassTenantFilter = true });
        return await db.Tenants.AsNoTracking().Where(t => t.Id == tenantId).Select(t => t.UpdatedAt).SingleAsync();
    }

    // ---- AC-006 ----

    [Fact(Timeout = 120000)]
    public async Task AC_006_1_Carga_GravaUmEv06PorTenantExistente()
    {
        var active = await SeedTenantsAsync(2);
        var suspended = await SeedTenantsAsync(1, EntityStatus.SUSPENDED);
        var all = active.Concat(suspended).ToList();

        // Disparo real: a variável na subida, com a publicação ligada; a tarefa roda sozinha 5 s depois.
        await using var app = CreateApp("true", "true");
        await app.StartAsync();

        var deadline = DateTime.UtcNow.AddSeconds(60);
        while (await ScalarAsync("SELECT count(*) FROM outbox_message WHERE topic = 'empresa_atualizada'") != "3" && DateTime.UtcNow < deadline)
        {
            await Task.Delay(250);
        }

        var messages = await MessagesAsync();
        Assert.Equal(3, messages.Count);
        Assert.Equal(all.Select(s => s.TenantId.ToString("D")).OrderBy(x => x), messages.Select(m => m.Key).OrderBy(x => x));

        foreach (var seed in all)
        {
            var m = Assert.Single(messages, x => x.Key == seed.TenantId.ToString("D"));
            Assert.Equal(suspended.Contains(seed) ? "SUSPENDED" : "ACTIVE", m.Payload.GetProperty("status").GetString());
            Assert.Equal(["BUYER:True", "SUPPLIER:False", "TENANT_ADMIN:True"],
                m.Payload.GetProperty("scopes").EnumerateArray()
                    .Select(x => $"{x.GetProperty("scope").GetString()}:{x.GetProperty("is_active").GetBoolean()}").ToArray());
            // A versão é o updated_at como está no banco (6 casas), não o valor em memória (7 casas).
            Assert.Equal(await DbUpdatedAtAsync(seed.TenantId), At(m.Payload, "updated_at"));
            Assert.NotEqual(_timeProvider.GetUtcNow(), At(m.Payload, "updated_at"));
        }
    }

    [Fact(Timeout = 120000)]
    public async Task AC_006_2_CargaRepetida_NaoGravaParaOTenantComAMesmaVersao()
    {
        var seeds = await SeedTenantsAsync(2);
        await using var app = CreateApp();

        Assert.Equal(new EmpresaEstadoCargaResult(2, 0, 0), await RunLoadAsync(app));
        Assert.Equal(new EmpresaEstadoCargaResult(0, 2, 0), await RunLoadAsync(app));
        Assert.Equal("2", await ScalarAsync("SELECT count(*) FROM outbox_message WHERE topic = 'empresa_atualizada'"));

        // Uma linha FAILED não conta como publicada: a próxima execução grava o tenant de novo.
        await ExecAsync($"UPDATE outbox_message SET status = 'FAILED', retry_count = 5, processed_at = now() WHERE topic = 'empresa_atualizada' AND partition_key = '{seeds[0].TenantId:D}'");
        Assert.Equal(new EmpresaEstadoCargaResult(1, 1, 0), await RunLoadAsync(app));
        Assert.Equal("3", await ScalarAsync("SELECT count(*) FROM outbox_message WHERE topic = 'empresa_atualizada'"));
    }

    [Fact(Timeout = 120000)]
    public async Task AC_006_2b_UltimoEv06VeioDoEp08_CargaNaoRegrava()
    {
        var seed = (await SeedTenantsAsync(1)).Single();
        var token = await SeedPlatformAdminTokenAsync();
        await using var app = CreateApp();
        await app.StartAsync();

        // Suspensão pelo EP-08 com um instante de 7 casas: o EV-06 leva o updated_at do banco (microssegundos).
        _timeProvider.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(HttpStatusCode.OK, (await PatchStatusAsync(app, token, seed.TenantId, "SUSPENDED")).StatusCode);
        var ev06 = Assert.Single(await MessagesAsync());

        // O texto do payload difere do texto do timestamptz: só a comparação como data reconhece a mesma versão.
        var dbText = await ScalarAsync($"SELECT updated_at::text FROM tenant WHERE id = '{seed.TenantId:D}'");
        Assert.NotEqual(dbText, ev06.Payload.GetProperty("updated_at").GetString());
        Assert.Equal(await DbUpdatedAtAsync(seed.TenantId), At(ev06.Payload, "updated_at"));

        Assert.Equal(new EmpresaEstadoCargaResult(0, 1, 0), await RunLoadAsync(app));
        Assert.Single(await MessagesAsync());
    }

    [Fact(Timeout = 180000)]
    public async Task AC_006_3_DuasInstanciasJuntas_UmEventoPorTenantEVersao()
    {
        // Mais de um lote (100), para as duas instâncias se alternarem lote a lote.
        var seeds = await SeedTenantsAsync(150);
        await using var first = CreateApp();
        await using var second = CreateApp();

        var results = await Task.WhenAll(RunLoadAsync(first), RunLoadAsync(second));

        Assert.Equal(150, results.Sum(r => r.Published));
        Assert.All(results, r => Assert.Equal(0, r.Failed));
        Assert.Equal(300, results.Sum(r => r.Published + r.Skipped));
        Assert.Equal("150", await ScalarAsync("SELECT count(*) FROM outbox_message WHERE topic = 'empresa_atualizada'"));
        Assert.Equal("0", await ScalarAsync(
            "SELECT count(*) FROM (SELECT partition_key, (payload->>'updated_at')::timestamptz FROM outbox_message " +
            "WHERE topic = 'empresa_atualizada' GROUP BY 1, 2 HAVING count(*) > 1) d"));
        Assert.Equal(seeds.Count.ToString(), await ScalarAsync(
            "SELECT count(DISTINCT partition_key) FROM outbox_message WHERE topic = 'empresa_atualizada'"));
    }

    [Fact(Timeout = 120000)]
    public async Task AC_006_3_TravaOcupadaAlemDoTimeoutDeComando_CargaEsperaENaoAborta()
    {
        // A trava é bloqueante: a outra instância pode segurá-la por um lote inteiro, mais que o timeout de comando.
        await SeedTenantsAsync(1);
        var shortTimeoutCs = new NpgsqlConnectionStringBuilder(_fixture.GetConnectionString()) { CommandTimeout = 1 }.ConnectionString;
        await using var app = CreateApp(connectionString: shortTimeoutCs);

        await using var holder = new NpgsqlConnection(_fixture.GetConnectionString());
        await holder.OpenAsync();
        await using var tx = await holder.BeginTransactionAsync();
        await using (var cmd = new NpgsqlCommand($"SELECT pg_advisory_xact_lock({EmpresaEstadoCarga.LockKey})", holder, tx))
        {
            await cmd.ExecuteNonQueryAsync();
        }

        var load = RunLoadAsync(app);
        await Task.Delay(TimeSpan.FromSeconds(3));
        Assert.False(load.IsCompleted, "a carga deveria esperar a trava");
        await tx.CommitAsync();

        Assert.Equal(new EmpresaEstadoCargaResult(1, 0, 0), await load);
    }

    [Fact(Timeout = 120000)]
    public async Task AC_006_4_TenantMudaDepoisDaCarga_GravaEventoComVersaoMaior()
    {
        var seed = (await SeedTenantsAsync(1)).Single();
        var token = await SeedPlatformAdminTokenAsync();
        await using var app = CreateApp();
        await app.StartAsync();

        Assert.Equal(new EmpresaEstadoCargaResult(1, 0, 0), await RunLoadAsync(app));

        _timeProvider.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal(HttpStatusCode.OK, (await PatchStatusAsync(app, token, seed.TenantId, "SUSPENDED")).StatusCode);

        var events = await MessagesAsync();
        Assert.Equal(2, events.Count);
        Assert.Equal(["ACTIVE", "SUSPENDED"], events.Select(e => e.Payload.GetProperty("status").GetString()!).ToArray());
        Assert.True(At(events[1].Payload, "updated_at") > At(events[0].Payload, "updated_at"));

        // A carga depois da mudança encontra a versão nova já gravada e não regrava.
        Assert.Equal(new EmpresaEstadoCargaResult(0, 1, 0), await RunLoadAsync(app));
        Assert.Equal(2, (await MessagesAsync()).Count);
    }

    [Fact(Timeout = 120000)]
    public async Task AC_006_5_FalhaNumTenant_SeguePeloDemaisESemDadosDaEmpresaNoLog()
    {
        var seeds = await SeedTenantsAsync(3);
        var broken = seeds.OrderBy(s => s.TenantId).ElementAt(1);

        // Falha real do banco na gravação de um tenant só (SQLSTATE P0001).
        await ExecAsync(
            $"CREATE FUNCTION {FailTrigger}_fn() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN " +
            $"IF NEW.topic = 'empresa_atualizada' AND NEW.partition_key = '{broken.TenantId:D}' THEN RAISE EXCEPTION 'falha de teste'; END IF; " +
            "RETURN NEW; END $$; " +
            $"CREATE TRIGGER {FailTrigger} BEFORE INSERT ON outbox_message FOR EACH ROW EXECUTE FUNCTION {FailTrigger}_fn();");

        var capture = new CaptureProvider();
        await using var app = CreateApp(capture: capture);

        Assert.Equal(new EmpresaEstadoCargaResult(2, 0, 1), await RunLoadAsync(app));
        var keys = (await MessagesAsync()).Select(m => m.Key).ToList();
        Assert.Equal(2, keys.Count);
        Assert.DoesNotContain(broken.TenantId.ToString("D"), keys);

        var warning = Assert.Single(capture.Entries, e => e.Level == LogLevel.Warning && e.Category == typeof(EmpresaEstadoCarga).FullName);
        Assert.Contains(broken.TenantId.ToString("D"), warning.Text);
        Assert.Contains("P0001", warning.Text);
        foreach (var seed in seeds)
        {
            Assert.DoesNotContain(capture.Entries, e => e.Text.Contains(seed.Cnpj) || e.Text.Contains(seed.LegalName));
        }

        // Na próxima execução, sem a falha, o tenant é gravado e os outros são ignorados.
        await ExecAsync($"DROP TRIGGER {FailTrigger} ON outbox_message; DROP FUNCTION {FailTrigger}_fn()");
        Assert.Equal(new EmpresaEstadoCargaResult(1, 2, 0), await RunLoadAsync(app));
        Assert.Contains(broken.TenantId.ToString("D"), (await MessagesAsync()).Select(m => m.Key));
    }

    [Fact(Timeout = 120000)]
    public async Task AC_006_6_SemVariavel_CargaNaoRoda()
    {
        await SeedTenantsAsync(2);

        // Publicação ligada sem a carga; carga pedida sem a publicação; nenhuma das duas roda a carga.
        await using var semCarga = CreateApp("true", null);
        await using var semPublicacao = CreateApp("false", "true");
        await semCarga.StartAsync();
        await semPublicacao.StartAsync();

        await Task.Delay(EmpresaEstadoCargaWorker.StartDelay + TimeSpan.FromSeconds(3));
        Assert.Equal("0", await ScalarAsync("SELECT count(*) FROM outbox_message WHERE topic = 'empresa_atualizada'"));
    }

    [Fact(Timeout = 120000)]
    public async Task AC_006_7_CargaSemToken_CabecalhosDoContrato()
    {
        var seeds = await SeedTenantsAsync(2);
        await using var app = CreateApp();
        await RunLoadAsync(app);

        var messages = await MessagesAsync();
        Assert.Equal(2, messages.Count);
        foreach (var m in messages)
        {
            var seed = Assert.Single(seeds, s => s.TenantId.ToString("D") == m.Key);
            Assert.Equal(["acting_scope", "context_jws", "correlation_id", "event_id", "group_id", "initiator_user_id", "tenant_id"],
                m.Headers.Keys.OrderBy(k => k).ToArray());
            Assert.Equal(seed.TenantId.ToString("D"), m.Headers["tenant_id"]);
            Assert.Equal(seed.GroupId.ToString("D"), m.Headers["group_id"]);
            Assert.Equal(seed.TenantId.ToString("D"), m.Headers["initiator_user_id"]);
            Assert.Equal("NONE", m.Headers["acting_scope"]);

            var validation = await new JsonWebTokenHandler().ValidateTokenAsync(m.Headers["context_jws"], new TokenValidationParameters
            {
                ValidateIssuer = false,
                ValidateAudience = false,
                ValidateLifetime = false,
                IssuerSigningKey = _signingKey.SigningKey
            });
            Assert.True(validation.IsValid, validation.Exception?.Message);
            var claims = JsonDocument.Parse(Base64UrlEncoder.Decode(((JsonWebToken)validation.SecurityToken).EncodedPayload)).RootElement;
            Assert.Equal(seed.TenantId.ToString("D"), claims.GetProperty("initiator_user_id").GetString());
            Assert.Equal(JsonValueKind.Null, claims.GetProperty("actor_user_id").ValueKind);
            Assert.Equal("NONE", claims.GetProperty("acting_scope").GetString());
            Assert.Equal("NONE", claims.GetProperty("view_mode").GetString());
            Assert.Equal(0, claims.GetProperty("allowed_tenants").GetArrayLength());
            Assert.Equal(m.Headers["correlation_id"], claims.GetProperty("correlation_id").GetString());
        }

        // correlation_id novo por execução, o mesmo em todos os eventos da execução.
        Assert.Single(messages.Select(m => m.Headers["correlation_id"]).Distinct());
        await ExecAsync("UPDATE outbox_message SET status = 'FAILED', retry_count = 5, processed_at = now() WHERE topic = 'empresa_atualizada'");
        await RunLoadAsync(app);
        var second = (await MessagesAsync()).Where(m => m.Status != "FAILED").ToList();
        Assert.Equal(2, second.Count);
        Assert.NotEqual(messages[0].Headers["correlation_id"], second[0].Headers["correlation_id"]);
    }

    // ---- AC-007 ----

    [Fact(Timeout = 120000)]
    public async Task AC_007_3_CargaTerminada_LogComQuantidades()
    {
        await SeedTenantsAsync(2);
        var capture = new CaptureProvider();
        await using var app = CreateApp(capture: capture);

        await RunLoadAsync(app);
        await RunLoadAsync(app);

        var lines = capture.Entries
            .Where(e => e.Category == typeof(EmpresaEstadoCarga).FullName && e.Level == LogLevel.Information)
            .Select(e => e.Text).ToList();
        Assert.Equal(2, lines.Count);
        Assert.Contains("2 publicados, 0 ignorados, 0 com erro", lines[0]);
        Assert.Contains("0 publicados, 2 ignorados, 0 com erro", lines[1]);
    }

    [Fact(Timeout = 120000)]
    public async Task AC_007_4_CargaSemTenantCnpjNemRazaoSocialComoEtiqueta()
    {
        var seeds = await SeedTenantsAsync(2);
        var forbidden = seeds.SelectMany(s => new[] { s.TenantId.ToString("D"), s.TenantId.ToString("N"), s.Cnpj, s.LegalName }).ToList();

        var tags = new ConcurrentBag<KeyValuePair<string, object?>>();
        using var listener = new MeterListener
        {
            InstrumentPublished = (instrument, l) => l.EnableMeasurementEvents(instrument)
        };
        listener.SetMeasurementEventCallback<long>((_, _, t, _) => { foreach (var kv in t) tags.Add(kv); });
        listener.SetMeasurementEventCallback<int>((_, _, t, _) => { foreach (var kv in t) tags.Add(kv); });
        listener.SetMeasurementEventCallback<double>((_, _, t, _) => { foreach (var kv in t) tags.Add(kv); });
        listener.Start();

        var capture = new CaptureProvider();
        await using var app = CreateApp(capture: capture);
        Assert.Equal(new EmpresaEstadoCargaResult(2, 0, 0), await RunLoadAsync(app));
        listener.RecordObservableInstruments();

        // Nenhuma etiqueta de métrica com tenant, CNPJ ou razão social.
        Assert.DoesNotContain(tags, kv => kv.Key.Contains("tenant", StringComparison.OrdinalIgnoreCase)
            || kv.Key.Contains("cnpj", StringComparison.OrdinalIgnoreCase)
            || kv.Key.Contains("legal", StringComparison.OrdinalIgnoreCase)
            || forbidden.Contains(Convert.ToString(kv.Value, System.Globalization.CultureInfo.InvariantCulture) ?? ""));

        // Nenhum log da carga com tenant, CNPJ ou razão social (sem falha, não há o aviso por tenant).
        var loadLogs = capture.Entries.Where(e => e.Category.StartsWith(typeof(EmpresaEstadoCarga).FullName!, StringComparison.Ordinal)).ToList();
        Assert.NotEmpty(loadLogs);
        Assert.DoesNotContain(loadLogs, e => forbidden.Any(f => e.Text.Contains(f, StringComparison.OrdinalIgnoreCase)));
        Assert.DoesNotContain(capture.Entries, e => seeds.Any(s => e.Text.Contains(s.Cnpj) || e.Text.Contains(s.LegalName)));
    }

    // ---- AC-009 ----

    [Fact(Timeout = 180000)]
    public async Task AC_009_1_CadastroStatusECarga_ComRoleSemPermissaoForaDoSchema()
    {
        // Usuário de aplicação como o svc_usuarios da AWS: só membro de identity_app (sem herdar), sem BYPASSRLS, sem CREATE,
        // e nenhum privilégio fora do schema do Identity.
        var role = $"probe_{Guid.NewGuid():N}";
        await ExecAsync(
            $"CREATE ROLE {role} LOGIN PASSWORD 'probe-test-pwd' NOSUPERUSER NOCREATEDB NOBYPASSRLS NOINHERIT; " +
            $"GRANT identity_app TO {role}; GRANT USAGE ON SCHEMA public TO {role}; " +
            $"GRANT SELECT ON \"__EFMigrationsHistory\" TO {role};");
        var probeCs = new NpgsqlConnectionStringBuilder(_fixture.GetConnectionString())
        {
            Username = role, Password = "probe-test-pwd", Pooling = false
        }.ConnectionString;

        try
        {
            Assert.Equal("false", await ScalarAsync("SELECT rolbypassrls::text FROM pg_roles WHERE rolname = 'identity_app'"));
            Assert.Equal("0", await ScalarAsync(
                "SELECT count(*) FROM information_schema.role_table_grants WHERE grantee = 'identity_app' AND table_schema <> 'public'"));
            await Assert.ThrowsAsync<PostgresException>(() => ExecAsync("SELECT 1 FROM tenant LIMIT 1", probeCs));

            var existing = (await SeedTenantsAsync(1)).Single();
            var token = await SeedPlatformAdminTokenAsync();

            await using (var app = CreateApp(connectionString: probeCs))
            {
                await app.StartAsync();

                // Cadastro (EP-06).
                var client = app.GetTestClient();
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
                var body = JsonSerializer.Serialize(new
                {
                    group_id = existing.GroupId.ToString("D"), cnpj = NewCnpj(), legal_name = "Empresa Gerada de Teste", branch_type = "BRANCH",
                    geo_lat = -23.55052m, geo_lng = -46.633308m, scopes = new[] { "BUYER" }
                });
                var created = await client.PostAsync("/api/v1/tenants", new StringContent(body, Encoding.UTF8, "application/json"));
                Assert.Equal(HttpStatusCode.Created, created.StatusCode);

                // Mudança de status (EP-08).
                _timeProvider.Advance(TimeSpan.FromMinutes(1));
                Assert.Equal(HttpStatusCode.OK, (await PatchStatusAsync(app, token, existing.TenantId, "SUSPENDED")).StatusCode);

                // Carga: os dois tenants já têm EV-06 da versão atual; nenhum erro com a role restrita.
                Assert.Equal(new EmpresaEstadoCargaResult(0, 2, 0), await RunLoadAsync(app));

                // Um tenant sem EV-06 é gravado pela carga com a mesma role.
                await ExecAsync($"DELETE FROM outbox_message WHERE topic = 'empresa_atualizada' AND partition_key = '{existing.TenantId:D}'");
                Assert.Equal(new EmpresaEstadoCargaResult(1, 1, 0), await RunLoadAsync(app));
            }

            Assert.Equal("2", await ScalarAsync("SELECT count(*) FROM outbox_message WHERE topic = 'empresa_atualizada'"));
        }
        finally
        {
            NpgsqlConnection.ClearAllPools();
            await ExecAsync($"DROP OWNED BY {role}; DROP ROLE {role};");
        }
    }

    // CNPJ com os dois dígitos verificadores corretos, gerado na hora.
    private static string NewCnpj()
    {
        int[] w1 = [5, 4, 3, 2, 9, 8, 7, 6, 5, 4, 3, 2];
        int[] w2 = [6, 5, 4, 3, 2, 9, 8, 7, 6, 5, 4, 3, 2];
        var digits = new List<int>();
        for (var i = 0; i < 8; i++)
        {
            digits.Add(Random.Shared.Next(1, 10));
        }

        digits.AddRange([0, 0, 0, 1]);
        foreach (var w in new[] { w1, w2 })
        {
            var sum = digits.Select((d, i) => d * w[i]).Sum();
            var r = sum % 11;
            digits.Add(r < 2 ? 0 : 11 - r);
        }

        return string.Concat(digits);
    }
}
