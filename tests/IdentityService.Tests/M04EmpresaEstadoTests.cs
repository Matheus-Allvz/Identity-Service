using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using IdentityService.Modules.M00Transversal.Auth;
using IdentityService.Modules.M13Isolamento.Interface;
using IdentityService.Modules.M10EstadoUsuario;
using IdentityService.Modules.M12EstadoTenant;
using IdentityService.Modules.M11Esquema;
using IdentityService.Modules.M09Logout;
using IdentityService.Modules.M08Acessos;
using IdentityService.Modules.M07Chaves.Interface;
using IdentityService.Modules.M07Chaves;
using IdentityService.Modules.M06Impersonation;
using IdentityService.Modules.M05Membros;
using IdentityService.Modules.M03Contexto;
using IdentityService.Modules.M02Refresh;
using IdentityService.Modules.M01Login;
using IdentityService.Modules.M00Transversal;
using IdentityService.Modules.M04Tenants;
using IdentityService.Modules.M04Tenants.Interface;
using IdentityService.Modules.M11Esquema.Persistence;
using IdentityService.Modules.M11Esquema.Persistence.Entities;
using IdentityService.Modules.M11Esquema.Persistence.Enums;
using IdentityService.Modules.M13Isolamento;
using IdentityService.Modules.M14Eventos;
using IdentityService.Modules.M14Eventos.Interface;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.AspNetCore.Builder;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using IdentityService.Tests.Fixtures;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using Xunit;

namespace IdentityService.Tests;

/// <summary>NEW-12 (ADR-17 §2): interruptores do EV-06 (T-002, tronco), sem infraestrutura.</summary>
[Trait("Fase", "NEW12")]
public class M04EmpresaEstadoSettingsTests
{
    private static IConfiguration Config(params (string Key, string? Value)[] values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values.ToDictionary(v => v.Key, v => v.Value)).Build();

    private const string E = EmpresaEventSettings.EnabledVariable;
    private const string L = EmpresaEventSettings.InitialLoadVariable;

    [Fact]
    public void T002_Interruptores_AusenteOuVazioDesliga_TrueFalseUmZeroAceitos()
    {
        foreach (var raw in new string?[] { null, "", "   ", "false", "FALSE", "0" })
        {
            var settings = EmpresaEventSettings.Resolve(Config((E, raw), (L, raw)));
            Assert.False(settings.Enabled);
            Assert.False(settings.InitialLoadRequested);
        }

        foreach (var raw in new[] { "true", "True", "1" })
        {
            var settings = EmpresaEventSettings.Resolve(Config((E, raw), (L, raw)));
            Assert.True(settings.Enabled);
            Assert.True(settings.InitialLoad);
            Assert.False(settings.InitialLoadIgnored);
        }

        // Valor fora da lista: falha citando só o nome, nunca o valor.
        foreach (var variable in new[] { E, L })
        {
            foreach (var raw in new[] { "talvez", "yes", "2", "on" })
            {
                var ex = Assert.Throws<InvalidOperationException>(() => EmpresaEventSettings.Resolve(Config((variable, raw))));
                Assert.Contains(variable, ex.Message);
                Assert.DoesNotContain(raw, ex.Message);
            }
        }
    }

    [Fact]
    public void T002_CargaInicial_SoValeComAPublicacaoLigada()
    {
        var semPublicacao = EmpresaEventSettings.Resolve(Config((L, "true")));
        Assert.False(semPublicacao.InitialLoad);
        Assert.True(semPublicacao.InitialLoadIgnored);

        var comPublicacao = EmpresaEventSettings.Resolve(Config((E, "1"), (L, "1")));
        Assert.True(comPublicacao.InitialLoad);
        Assert.False(comPublicacao.InitialLoadIgnored);

        var soPublicacao = EmpresaEventSettings.Resolve(Config((E, "true")));
        Assert.False(soPublicacao.InitialLoad);
        Assert.False(soPublicacao.InitialLoadIgnored);
    }
}

/// <summary>NEW-12 (T-002, tronco): subida real com os interruptores.</summary>
[Trait("Fase", "NEW12")]
[Collection("SharedContainers")]
public class M04EmpresaEstadoStartupTests
{
    private readonly TestcontainersFixture _fixture;
    private readonly TestSigningKey _signingKey = new("key-2026-01");

    public M04EmpresaEstadoStartupTests(TestcontainersFixture fixture)
    {
        _fixture = fixture;
    }

    private sealed class CaptureProvider : ILoggerProvider
    {
        public ConcurrentQueue<(LogLevel Level, string Text)> Entries { get; } = new();
        public ILogger CreateLogger(string categoryName) => new CaptureLogger(Entries);
        public void Dispose() { }

        private sealed class CaptureLogger(ConcurrentQueue<(LogLevel, string)> entries) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
                => entries.Enqueue((logLevel, formatter(state, exception)));
        }
    }

    private WebApplicationFactory<Program> CreateFactory(CaptureProvider capture, params (string Key, string Value)[] settings) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("DB_CONNECTION_STRING", _fixture.GetConnectionString());
            builder.UseSetting("REDIS_CONNECTION_STRING", _fixture.GetRedisConnectionString());
            builder.UseSetting("KAFKA_BOOTSTRAP_SERVERS", _fixture.GetKafkaBootstrapServers());
            foreach (var (key, value) in settings)
            {
                builder.UseSetting(key, value);
            }

            builder.ConfigureTestServices(services => services.AddSingleton<ISigningKey>(_signingKey));
            builder.ConfigureLogging(logging => logging.AddProvider(capture));
        });

    private async Task<string> EmpresaAtualizadaCountAsync()
    {
        await using var c = new NpgsqlConnection(_fixture.GetConnectionString());
        await c.OpenAsync();
        await using var cmd = new NpgsqlCommand("SELECT count(*) FROM outbox_message WHERE topic = 'empresa_atualizada'", c);
        return Convert.ToString(await cmd.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture) ?? "";
    }

    [Fact(Timeout = 120000)]
    public async Task T002_CargaSemPublicacao_AvisaENadaRoda_SemEv06Gravado()
    {
        // Carga pedida sem a publicação ligada: sobe, um aviso com os nomes das variáveis, nada roda.
        var capture = new CaptureProvider();
        await using (var factory = CreateFactory(capture, (EmpresaEventSettings.InitialLoadVariable, "true")))
        {
            Assert.Equal(HttpStatusCode.OK, (await factory.CreateClient().GetAsync("/.well-known/jwks.json")).StatusCode);
            var settings = factory.Services.GetRequiredService<EmpresaEventSettings>();
            Assert.False(settings.InitialLoad);
        }

        var aviso = Assert.Single(capture.Entries, e => e.Level == LogLevel.Warning && e.Text.Contains(EmpresaEventSettings.InitialLoadVariable));
        Assert.Contains(EmpresaEventSettings.EnabledVariable, aviso.Text);

        // Com os dois ligados: sem aviso, e nenhum EV-06 é gravado nesta etapa (a gravação é da T-004).
        var ligados = new CaptureProvider();
        await using (var factory = CreateFactory(ligados, (EmpresaEventSettings.EnabledVariable, "true"), (EmpresaEventSettings.InitialLoadVariable, "true")))
        {
            Assert.Equal(HttpStatusCode.OK, (await factory.CreateClient().GetAsync("/.well-known/jwks.json")).StatusCode);
            Assert.True(factory.Services.GetRequiredService<EmpresaEventSettings>().InitialLoad);
        }

        Assert.DoesNotContain(ligados.Entries, e => e.Level == LogLevel.Warning && e.Text.Contains(EmpresaEventSettings.InitialLoadVariable));
        Assert.Equal("0", await EmpresaAtualizadaCountAsync());
    }

    private async Task<(int ExitCode, string Output)> RunServiceAsync(params (string Key, string Value)[] settings)
    {
        var psi = new ProcessStartInfo("dotnet", $"\"{typeof(Program).Assembly.Location}\"")
        {
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false
        };
        psi.Environment["ASPNETCORE_ENVIRONMENT"] = "Prod" + "uction";
        psi.Environment["ASPNETCORE_URLS"] = "http://127.0.0.1:0";
        psi.Environment["DB_CONNECTION_STRING"] = _fixture.GetConnectionString();
        psi.Environment["REDIS_CONNECTION_STRING"] = _fixture.GetRedisConnectionString();
        psi.Environment["KAFKA_BOOTSTRAP_SERVERS"] = _fixture.GetKafkaBootstrapServers();
        foreach (var (key, value) in settings)
        {
            psi.Environment[key] = value;
        }

        using var owned = OwnedProcess.Start(psi);
        var process = owned.Process;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        Assert.True(process.WaitForExit(60000), "a subida deveria encerrar com o interruptor inválido");
        return (process.ExitCode, await stdout + await stderr);
    }

    [Fact(Timeout = 240000)]
    public async Task AC_005_3_InterruptorInvalido_FalhaASubidaSemOValor()
    {
        (string Variable, string Value)[] cases =
        [
            (EmpresaEventSettings.EnabledVariable, "valor-sigiloso-do-interruptor"),
            (EmpresaEventSettings.EnabledVariable, "yes"),
            (EmpresaEventSettings.InitialLoadVariable, "carga-sigilosa")
        ];

        foreach (var (variable, value) in cases)
        {
            var (exitCode, output) = await RunServiceAsync((variable, value));
            Assert.NotEqual(0, exitCode);
            Assert.Contains(variable, output);
            Assert.DoesNotContain(value, output);
        }
    }
}

/// <summary>
/// NEW-12 (T-004, trilha A): leitura do estado completo do tenant (IF-10.x) e gravação do EV-06 na outbox (IF-07.7 do
/// ADR-17). Sem Kafka: a mensagem é lida de <c>outbox_message</c> depois do <c>SaveChanges</c>.
/// </summary>
[Trait("Fase", "NEW12")]
[Collection("SharedContainers")]
public class M04EmpresaEstadoPayloadTests : IAsyncLifetime
{
    private readonly TestcontainersFixture _fixture;
    private readonly TestSigningKey _signingKey = new("key-2026-01");

    // As linhas da outbox que estes testes gravam saem no fim: o banco é compartilhado, e outros testes (a subida do
    // tronco) conferem que nenhum EV-06 existe. A coleção roda em série, então não há corrida.
    private readonly List<Guid> _createdOutboxIds = [];

    public M04EmpresaEstadoPayloadTests(TestcontainersFixture fixture)
    {
        _fixture = fixture;
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        if (_createdOutboxIds.Count == 0)
        {
            return;
        }

        await using var conn = new NpgsqlConnection(_fixture.GetConnectionString());
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand("DELETE FROM outbox_message WHERE id = ANY(@ids)", conn);
        cmd.Parameters.AddWithValue("ids", _createdOutboxIds.ToArray());
        await cmd.ExecuteNonQueryAsync();
    }

    private sealed record Seeded(Guid GroupId, Guid TenantId, string Cnpj, string LegalName, DateTimeOffset InMemoryUpdatedAt);

    private static AuthContext NewAuth(Guid tenantId) => new()
    {
        BypassTenantFilter = true,
        UserId = Guid.NewGuid(),
        ActorUserId = Guid.NewGuid(),
        ActiveScope = OperationalScope.TENANT_ADMIN,
        AllowedTenants = [tenantId],
        CorrelationId = Guid.NewGuid()
    };

    // Tenant com os 4 escopos, um deles inativo, e UpdatedAt com mais precisão que o banco guarda (microssegundos).
    private async Task<Seeded> SeedAsync(string? legalName = null, EntityStatus status = EntityStatus.ACTIVE)
    {
        var groupId = Guid.NewGuid();
        var tenantId = Guid.NewGuid();
        var cnpj = Random.Shared.NextInt64(10_000_000_000_000, 99_999_999_999_999).ToString();
        var name = legalName ?? $"Empresa Gerada {Guid.NewGuid():N}";
        var inMemory = new DateTimeOffset(2026, 12, 8, 10, 30, 15, TimeSpan.Zero).AddTicks(1234567);

        await using var db = _fixture.CreateDbContext(new AuthContext { BypassTenantFilter = true });
        db.EconomicGroups.Add(new EconomicGroup
        {
            Id = groupId, Name = $"Grupo {groupId:N}", Status = EntityStatus.ACTIVE, CreatedAt = inMemory, UpdatedAt = inMemory
        });
        db.Tenants.Add(new Tenant
        {
            Id = tenantId, GroupId = groupId, Cnpj = cnpj, LegalName = name, BranchType = BranchType.BRANCH,
            GeoLat = -15.793889m, GeoLng = -47.882778m, Status = status, CreatedAt = inMemory, UpdatedAt = inMemory
        });
        foreach (var (scope, active) in new[]
                 {
                     (OperationalScope.BUYER, true), (OperationalScope.SUPPLIER, false),
                     (OperationalScope.CARRIER, true), (OperationalScope.TENANT_ADMIN, true)
                 })
        {
            db.TenantScopes.Add(new TenantScope { Id = Guid.CreateVersion7(), TenantId = tenantId, Scope = scope, IsActive = active, CreatedAt = inMemory });
        }

        await db.SaveChangesAsync();
        return new Seeded(groupId, tenantId, cnpj, name, inMemory);
    }

    /// <summary>Lê o estado do banco (IF-10.x) e grava o EV-06; devolve a mensagem da outbox como ela ficou no banco.</summary>
    private async Task<(Guid EventId, JsonElement Payload, Dictionary<string, string> Headers, string Topic, string Key)> PublishAsync(
        Seeded seed, AuthContext auth, TestTimeProvider? time = null)
    {
        await using var db = _fixture.CreateDbContext(auth);
        var reader = new TenantStateReader(db, new TenantIsolation());
        var state = await reader.GetTenantStateAsync(seed.TenantId);
        Assert.NotNull(state);

        var outbox = new EventOutbox(db, auth, _signingKey, time ?? new TestTimeProvider());
        var eventId = outbox.EnqueueTenantState(state!);
        _createdOutboxIds.Add(eventId);
        await db.SaveChangesAsync();

        await using var read = _fixture.CreateDbContext(new AuthContext { BypassTenantFilter = true });
        var row = await read.OutboxMessages.AsNoTracking().SingleAsync(m => m.Id == eventId);
        var root = JsonDocument.Parse(row.Payload).RootElement.Clone();
        var headers = JsonSerializer.Deserialize<Dictionary<string, string>>(row.Headers)!;
        return (eventId, root, headers, row.Topic, row.PartitionKey);
    }

    [Fact(Timeout = 120000)]
    public async Task AC_001_1_Payload_TrazTodosOsCamposNasDuasGrafias()
    {
        var seed = await SeedAsync();
        var (eventId, p, _, _, _) = await PublishAsync(seed, NewAuth(seed.TenantId));

        // camelCase
        Assert.Equal(seed.TenantId.ToString("D"), p.GetProperty("tenantId").GetString());
        Assert.Equal(seed.GroupId.ToString("D"), p.GetProperty("groupId").GetString());
        Assert.Equal(seed.Cnpj, p.GetProperty("cnpj").GetString());
        Assert.Equal(seed.LegalName, p.GetProperty("legalName").GetString());
        Assert.Equal("BRANCH", p.GetProperty("branchType").GetString());
        Assert.Equal(-15.793889m, p.GetProperty("geoLat").GetDecimal());
        Assert.Equal(-47.882778m, p.GetProperty("geoLng").GetDecimal());
        Assert.Equal("ACTIVE", p.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Array, p.GetProperty("scopes").ValueKind);
        Assert.True(p.TryGetProperty("updatedAt", out _));
        Assert.True(p.TryGetProperty("occurredAt", out _));
        Assert.Equal(1, p.GetProperty("schemaVersion").GetInt32());

        // snake_case
        Assert.Equal(eventId.ToString("D"), p.GetProperty("event_id").GetString());
        Assert.Equal(seed.TenantId.ToString("D"), p.GetProperty("tenant_id").GetString());
        Assert.Equal(seed.GroupId.ToString("D"), p.GetProperty("group_id").GetString());
        Assert.Equal(seed.LegalName, p.GetProperty("legal_name").GetString());
        Assert.Equal("BRANCH", p.GetProperty("branch_type").GetString());
        Assert.Equal(-15.793889m, p.GetProperty("geo_lat").GetDecimal());
        Assert.Equal(-47.882778m, p.GetProperty("geo_lng").GetDecimal());
        Assert.Equal(p.GetProperty("updatedAt").GetString(), p.GetProperty("updated_at").GetString());
        Assert.Equal(p.GetProperty("occurredAt").GetString(), p.GetProperty("occurred_at").GetString());
        Assert.Equal(1, p.GetProperty("schema_version").GetInt32());

        // cnpj, status e scopes iguais nas duas (uma única chave de cada); datas ISO 8601 com fuso.
        foreach (var key in new[] { "updated_at", "occurred_at" })
        {
            Assert.True(DateTimeOffset.TryParseExact(p.GetProperty(key).GetString(), "O", null, System.Globalization.DateTimeStyles.RoundtripKind, out _));
        }
    }

    [Fact(Timeout = 120000)]
    public async Task AC_001_2_Scopes_ListaCompletaComTenantAdminEInativos()
    {
        var seed = await SeedAsync();
        var (_, p, _, _, _) = await PublishAsync(seed, NewAuth(seed.TenantId));

        var scopes = p.GetProperty("scopes").EnumerateArray().ToList();
        Assert.Equal(4, scopes.Count);
        // Ordem estável (alfabética pelo nome do escopo) e itens {scope, is_active, isActive} nas duas grafias.
        Assert.Equal(new[] { "BUYER", "CARRIER", "SUPPLIER", "TENANT_ADMIN" }, scopes.Select(s => s.GetProperty("scope").GetString()!).ToArray());
        Assert.Equal([true, true, false, true], scopes.Select(s => s.GetProperty("is_active").GetBoolean()).ToArray());
        Assert.Equal(scopes.Select(s => s.GetProperty("is_active").GetBoolean()), scopes.Select(s => s.GetProperty("isActive").GetBoolean()));

        // O leitor também lê com o escopo ativo do chamador sem o tenant na lista permitida (liberação local).
        await using var db = _fixture.CreateDbContext(new AuthContext { AllowedTenants = [] });
        var state = await new TenantStateReader(db, new TenantIsolation()).GetTenantStateAsync(seed.TenantId);
        Assert.NotNull(state);
        Assert.Equal(4, state!.Scopes.Count);
        Assert.Contains(state.Scopes, s => s.Scope == OperationalScope.TENANT_ADMIN && s.IsActive);
        Assert.Contains(state.Scopes, s => s.Scope == OperationalScope.SUPPLIER && !s.IsActive);

        // Tenant inexistente devolve null.
        Assert.Null(await new TenantStateReader(db, new TenantIsolation()).GetTenantStateAsync(Guid.NewGuid()));
    }

    [Fact(Timeout = 120000)]
    public async Task AC_001_3_Evento_TopicoEChave()
    {
        var seed = await SeedAsync();
        var (eventId, p, _, topic, key) = await PublishAsync(seed, NewAuth(seed.TenantId));

        Assert.Equal("empresa_atualizada", topic);
        Assert.Equal(seed.TenantId.ToString("D"), key);
        Assert.Equal("empresa_atualizada", p.GetProperty("eventType").GetString());
        Assert.Equal(seed.TenantId.ToString("D"), p.GetProperty("aggregateId").GetString());
        Assert.Equal(eventId.ToString("D"), p.GetProperty("eventId").GetString());
    }

    [Fact(Timeout = 120000)]
    public async Task AC_001_4_Evento_MesmosCabecalhosDoEv01ComContextJwsValido()
    {
        var seed = await SeedAsync();
        var auth = NewAuth(seed.TenantId);
        var (eventId, _, headers, _, _) = await PublishAsync(seed, auth);

        // O EV-01, com o mesmo contexto, traz exatamente o mesmo conjunto de cabeçalhos (nenhum cabeçalho novo).
        Guid ev01Id;
        await using (var db = _fixture.CreateDbContext(auth))
        {
            var outbox = new EventOutbox(db, auth, _signingKey, new TestTimeProvider());
            ev01Id = outbox.EnqueueTenantCreated(new TenantCreatedPayload(seed.TenantId, seed.GroupId, seed.Cnpj, seed.LegalName,
                BranchType.BRANCH, -15.793889m, -47.882778m, [OperationalScope.BUYER], DateTimeOffset.UtcNow));
            _createdOutboxIds.Add(ev01Id);
            await db.SaveChangesAsync();
        }

        await using var read = _fixture.CreateDbContext(new AuthContext { BypassTenantFilter = true });
        var ev01Headers = JsonSerializer.Deserialize<Dictionary<string, string>>(
            (await read.OutboxMessages.AsNoTracking().SingleAsync(m => m.Id == ev01Id)).Headers)!;
        Assert.Equal(ev01Headers.Keys.OrderBy(k => k), headers.Keys.OrderBy(k => k));
        Assert.Equal(["acting_scope", "actor_user_id", "context_jws", "correlation_id", "event_id", "group_id", "initiator_user_id", "tenant_id"],
            headers.Keys.OrderBy(k => k).ToArray());

        Assert.Equal(eventId.ToString("D"), headers["event_id"]);
        Assert.Equal(seed.TenantId.ToString("D"), headers["tenant_id"]);
        Assert.Equal(seed.GroupId.ToString("D"), headers["group_id"]);
        Assert.Equal(auth.UserId!.Value.ToString("D"), headers["initiator_user_id"]);
        Assert.Equal(auth.ActorUserId!.Value.ToString("D"), headers["actor_user_id"]);
        Assert.Equal("TENANT_ADMIN", headers["acting_scope"]);
        Assert.Equal(auth.CorrelationId.ToString("D"), headers["correlation_id"]);

        // context_jws: RS256, verificável pela chave pública, com os claims do contexto.
        var validation = await new JsonWebTokenHandler().ValidateTokenAsync(headers["context_jws"], new TokenValidationParameters
        {
            ValidateIssuer = false,
            ValidateAudience = false,
            ValidateLifetime = false,
            IssuerSigningKey = _signingKey.SigningKey
        });
        Assert.True(validation.IsValid, validation.Exception?.Message);
        Assert.Equal("RS256", ((JsonWebToken)validation.SecurityToken).Alg);
        Assert.Equal(eventId.ToString("D"), validation.Claims["event_id"]);
        Assert.Equal(seed.TenantId.ToString("D"), validation.Claims["tenant_id"]);
        Assert.Equal(seed.GroupId.ToString("D"), validation.Claims["group_id"]);
    }

    [Fact(Timeout = 120000)]
    public async Task AC_001_5_UpdatedAtEhOValorDoBancoEOccurredAtOInstanteDaGravacao()
    {
        var seed = await SeedAsync();
        var writeInstant = new DateTimeOffset(2026, 12, 8, 18, 0, 0, TimeSpan.Zero);
        var (_, p, _, _, _) = await PublishAsync(seed, NewAuth(seed.TenantId), new TestTimeProvider(writeInstant));

        // O valor que o banco guarda (microssegundos), lido por SQL, é o que vai no evento.
        await using var conn = new NpgsqlConnection(_fixture.GetConnectionString());
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand($"SELECT updated_at FROM tenant WHERE id = '{seed.TenantId}'", conn);
        var dbValue = (DateTime)(await cmd.ExecuteScalarAsync())!;
        var dbOffset = new DateTimeOffset(DateTime.SpecifyKind(dbValue, DateTimeKind.Utc));

        var updated = DateTimeOffset.Parse(p.GetProperty("updated_at").GetString()!, null, System.Globalization.DateTimeStyles.RoundtripKind);
        Assert.Equal(dbOffset, updated);
        // Nunca o da entidade em memória (que tinha 100 ns a mais do que o banco guarda).
        Assert.NotEqual(seed.InMemoryUpdatedAt, updated);

        // occurred_at é o instante da gravação do evento, não o de updated_at.
        var occurred = DateTimeOffset.Parse(p.GetProperty("occurred_at").GetString()!, null, System.Globalization.DateTimeStyles.RoundtripKind);
        Assert.Equal(writeInstant, occurred);
        Assert.NotEqual(updated, occurred);
    }

    [Fact(Timeout = 120000)]
    public async Task AC_001_6_Payload_SemDadosDeUsuarioSenhaOuToken()
    {
        var seed = await SeedAsync();
        var auth = NewAuth(seed.TenantId);
        var (_, p, headers, _, _) = await PublishAsync(seed, auth);

        // Só as chaves do contrato, nas duas grafias; nenhuma outra.
        var allowed = new HashSet<string>
        {
            // envelope
            "eventId", "eventType", "eventVersion", "timestamp", "source", "correlationId", "aggregateId", "payload",
            // camelCase
            "tenantId", "groupId", "cnpj", "legalName", "branchType", "geoLat", "geoLng", "status", "scopes", "updatedAt", "occurredAt", "schemaVersion",
            // snake_case
            "event_id", "tenant_id", "group_id", "legal_name", "branch_type", "geo_lat", "geo_lng", "updated_at", "occurred_at", "schema_version"
        };
        Assert.All(p.EnumerateObject().Select(o => o.Name), name => Assert.Contains(name, allowed));
        Assert.All(p.GetProperty("payload").EnumerateObject().Select(o => o.Name), name => Assert.Contains(name, allowed));

        // Nenhum valor de usuário nem credencial no texto do evento (o initiator só existe nos cabeçalhos).
        var text = p.GetRawText();
        Assert.DoesNotContain(auth.UserId!.Value.ToString("D"), text);
        Assert.DoesNotContain(auth.ActorUserId!.Value.ToString("D"), text);
        foreach (var forbidden in new[] { "password", "senha", "token", "email", "hash", "secret", "user" })
        {
            Assert.DoesNotContain(forbidden, text, StringComparison.OrdinalIgnoreCase);
        }

        Assert.DoesNotContain(headers.Keys, k => k.Contains("password", StringComparison.OrdinalIgnoreCase));
    }

    [Fact(Timeout = 120000)]
    public async Task AC_001_7_LegalName_Completo()
    {
        // Razão social no tamanho máximo da coluna (200): vai inteira, sem corte, nas duas grafias.
        var longName = string.Concat(Enumerable.Repeat("Razão Social Longa ", 12))[..200];
        Assert.Equal(200, longName.Length);

        var seed = await SeedAsync(longName);
        var (_, p, _, _, _) = await PublishAsync(seed, NewAuth(seed.TenantId));

        Assert.Equal(longName, p.GetProperty("legalName").GetString());
        Assert.Equal(longName, p.GetProperty("legal_name").GetString());
        Assert.Equal(200, p.GetProperty("legal_name").GetString()!.Length);

        var state = await new TenantStateReader(_fixture.CreateDbContext(new AuthContext { BypassTenantFilter = true }), new TenantIsolation())
            .GetTenantStateAsync(seed.TenantId);
        Assert.Equal(longName, state!.LegalName);
    }
}

/// <summary>
/// NEW-12 (T-005, trilha A): o EP-06 <c>POST /api/v1/tenants</c> grava o EV-06 na mesma transação, só com o interruptor
/// ligado. Sem Kafka: as mensagens são lidas de <c>outbox_message</c>.
/// </summary>
[Trait("Fase", "NEW12")]
[Collection("SharedContainers")]
public class M04EmpresaEstadoEp06Tests : IAsyncLifetime
{
    private const string FakeHash = "$argon2id$v=19$m=19456,t=2,p=1$c29tZXNhbHQ$c29tZWhhc2g";
    private const string SixTopics =
        "topic IN ('empresa_cadastrada','tenant_bloqueado','usuario_bloqueado','sessao_comprometida','usuario_cadastrado','empresa_atualizada','usuario_atualizado')";
    private const string FiveTopics =
        "topic IN ('empresa_cadastrada','tenant_bloqueado','usuario_bloqueado','sessao_comprometida','usuario_cadastrado')";

    private readonly TestcontainersFixture _fixture;
    private readonly TestSigningKey _signingKey = new("key-2026-01");
    private readonly TestTimeProvider _timeProvider = new(new DateTimeOffset(2026, 12, 8, 14, 0, 0, TimeSpan.Zero));

    public M04EmpresaEstadoEp06Tests(TestcontainersFixture fixture)
    {
        _fixture = fixture;
    }

    public Task InitializeAsync() => Task.CompletedTask;

    // O banco é compartilhado: restaura a restrição de 6 tópicos (se um teste a trocou) e limpa as linhas deste teste, para
    // não deixar nenhum EV-06 que o teste de subida do tronco não espera.
    public async Task DisposeAsync()
    {
        await ExecAsync("ALTER TABLE outbox_message DROP CONSTRAINT IF EXISTS ck_outbox_message_topic");
        await _fixture.CleanDatabaseAsync();
        await ExecAsync($"ALTER TABLE outbox_message ADD CONSTRAINT ck_outbox_message_topic CHECK ({SixTopics})");
    }

    private sealed class FailOnEv06Interceptor : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (eventData.Context?.ChangeTracker.Entries<OutboxMessage>().Any(e => e.Entity.Topic == "empresa_atualizada") == true)
            {
                throw new InvalidOperationException("Falha simulada depois do EV-06");
            }

            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    // Observa o momento em que o EV-06 vai ser gravado: dentro da transação do pedido, com o tenant ainda INVISÍVEL para
    // outra conexão (a mudança não foi confirmada). (O xmin não serve: o EF cria um savepoint por SaveChanges.)
    private sealed class ObserveEv06Interceptor(string connectionString) : SaveChangesInterceptor
    {
        public bool SawEv06 { get; private set; }
        public bool InsideTransaction { get; private set; }
        public long TenantsVisibleToOthers { get; private set; } = -1;

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            var context = eventData.Context;
            if (context?.ChangeTracker.Entries<OutboxMessage>().Any(e => e.Entity.Topic == "empresa_atualizada") == true)
            {
                SawEv06 = true;
                InsideTransaction = context.Database.CurrentTransaction is not null;
                await using var other = new NpgsqlConnection(connectionString);
                await other.OpenAsync(cancellationToken);
                await using var cmd = new NpgsqlCommand("SELECT count(*) FROM tenant", other);
                TenantsVisibleToOthers = (long)(await cmd.ExecuteScalarAsync(cancellationToken))!;
            }

            return await base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    // enabled: null = interruptor não registrado (como nos apps de teste anteriores à NEW-12); senão o valor lido por Resolve.
    private WebApplication CreateApp(string? enabledSetting, bool registerSettings = true, bool failOnEv06 = false, SaveChangesInterceptor? observer = null)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddRouting();

        builder.Configuration["DB_CONNECTION_STRING"] = _fixture.GetConnectionString();
        builder.Configuration["REDIS_CONNECTION_STRING"] = _fixture.GetRedisConnectionString();
        builder.Configuration["KAFKA_BOOTSTRAP_SERVERS"] = _fixture.GetKafkaBootstrapServers();
        if (enabledSetting is not null)
        {
            builder.Configuration[EmpresaEventSettings.EnabledVariable] = enabledSetting;
        }

        builder.Services.AddSingleton<ISigningKey>(_signingKey);
        builder.Services.AddSingleton<TimeProvider>(_timeProvider);
        if (registerSettings)
        {
            builder.Services.AddSingleton(EmpresaEventSettings.Resolve(builder.Configuration));
        }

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

            if (failOnEv06)
            {
                options.AddInterceptors(new FailOnEv06Interceptor());
            }

            if (observer is not null)
            {
                options.AddInterceptors(observer);
            }
        });
        builder.Services.AddM13Isolamento();
        builder.Services.AddM14Eventos(builder.Configuration);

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

    private sealed record Scenario(Guid GroupId, string Token);

    private async Task<Scenario> SeedAsync()
    {
        await _fixture.CleanDatabaseAsync();
        var now = _timeProvider.GetUtcNow();
        var adminId = Guid.NewGuid();
        var groupId = Guid.NewGuid();

        await using (var db = _fixture.CreateDbContext())
        {
            db.EconomicGroups.Add(new EconomicGroup { Id = groupId, Name = $"Grupo {groupId:N}", Status = EntityStatus.ACTIVE, CreatedAt = now, UpdatedAt = now });
            db.UserAccounts.Add(new UserAccount
            {
                Id = adminId, Email = $"platform-{adminId:N}@example.test", PasswordHash = FakeHash, Name = "Platform Teste",
                PlatformRole = PlatformRole.PLATFORM_ADMIN, CreatedAt = now, UpdatedAt = now
            });
            await db.SaveChangesAsync();
        }

        var token = new TokenIssuer(_signingKey, _timeProvider, new ConfigurationBuilder().Build()).Issue(new AccessTokenClaims(
            Sub: adminId, FamilyId: Guid.NewGuid(), PlatformRole: PlatformRole.PLATFORM_ADMIN, ViewMode: ViewMode.NONE,
            GroupId: null, TenantId: null, AllowedTenants: [], ActiveScope: null, Roles: [], Permissions: [], Act: null)).AccessToken;
        return new Scenario(groupId, token);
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

        var cnpj = string.Concat(digits);
        Assert.True(CnpjValidator.IsValid(cnpj));
        return cnpj;
    }

    private static async Task<HttpResponseMessage> PostTenantAsync(WebApplication app, Scenario sc, string cnpj, string[] scopes)
    {
        var client = app.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", sc.Token);
        var body = JsonSerializer.Serialize(new
        {
            group_id = sc.GroupId.ToString("D"), cnpj, legal_name = "Empresa Gerada de Teste", branch_type = "HQ",
            geo_lat = -23.55052m, geo_lng = -46.633308m, scopes
        });
        return await client.PostAsync("/api/v1/tenants", new StringContent(body, Encoding.UTF8, "application/json"));
    }

    private async Task ExecAsync(string sql)
    {
        await using var conn = new NpgsqlConnection(_fixture.GetConnectionString());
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

    private async Task<(JsonElement Payload, Dictionary<string, string> Headers, string Key)?> OutboxAsync(string topic)
    {
        await using var db = _fixture.CreateDbContext(new AuthContext { BypassTenantFilter = true });
        var row = await db.OutboxMessages.AsNoTracking().Where(m => m.Topic == topic).OrderBy(m => m.CreatedAt).FirstOrDefaultAsync();
        if (row is null)
        {
            return null;
        }

        return (JsonDocument.Parse(row.Payload).RootElement.Clone(), JsonSerializer.Deserialize<Dictionary<string, string>>(row.Headers)!, row.PartitionKey);
    }

    [Fact(Timeout = 120000)]
    public async Task AC_002_1_CadastroDeTenant_GravaEv06ActiveComEscopos()
    {
        var sc = await SeedAsync();
        await using var app = CreateApp("true");
        await app.StartAsync();

        var cnpj = NewCnpj();
        var response = await PostTenantAsync(app, sc, cnpj, ["BUYER", "SUPPLIER"]);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var tenantId = Guid.Parse(JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetString()!);

        Assert.Equal("1", await ScalarAsync("SELECT count(*) FROM outbox_message WHERE topic = 'empresa_atualizada'"));
        var ev06 = await OutboxAsync("empresa_atualizada");
        Assert.NotNull(ev06);
        var p = ev06!.Value.Payload;
        Assert.Equal(tenantId.ToString("D"), ev06.Value.Key);
        Assert.Equal("ACTIVE", p.GetProperty("status").GetString());
        Assert.Equal(cnpj, p.GetProperty("cnpj").GetString());
        Assert.Equal(new[] { "BUYER", "SUPPLIER" }, p.GetProperty("scopes").EnumerateArray().Select(x => x.GetProperty("scope").GetString()!).ToArray());
        Assert.All(p.GetProperty("scopes").EnumerateArray(), x => Assert.True(x.GetProperty("is_active").GetBoolean()));

        // updated_at do evento = created_at do tenant como gravado no banco.
        var dbCreated = DateTime.SpecifyKind((DateTime)await ScalarObjectAsync($"SELECT created_at FROM tenant WHERE id = '{tenantId}'"), DateTimeKind.Utc);
        var updated = DateTimeOffset.Parse(p.GetProperty("updated_at").GetString()!, null, System.Globalization.DateTimeStyles.RoundtripKind);
        Assert.Equal(new DateTimeOffset(dbCreated), updated);
    }

    private async Task<object> ScalarObjectAsync(string sql)
    {
        await using var conn = new NpgsqlConnection(_fixture.GetConnectionString());
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        return (await cmd.ExecuteScalarAsync())!;
    }

    [Fact(Timeout = 120000)]
    public async Task AC_002_4_TransacaoDesfeita_NaoDeixaEvento()
    {
        var sc = await SeedAsync();
        await using var app = CreateApp("true", failOnEv06: true);
        await app.StartAsync();

        var cnpj = NewCnpj();
        var response = await PostTenantAsync(app, sc, cnpj, ["BUYER"]);
        Assert.False(response.IsSuccessStatusCode);

        // Falha forçada depois do EV-06: nada ficou (nem tenant, escopos, EV-01, EV-06 ou auditoria).
        Assert.Equal("0", await ScalarAsync($"SELECT count(*) FROM tenant WHERE cnpj = '{cnpj}'"));
        Assert.Equal("0", await ScalarAsync("SELECT count(*) FROM tenant_scope"));
        Assert.Equal("0", await ScalarAsync("SELECT count(*) FROM outbox_message"));
        Assert.Equal("0", await ScalarAsync("SELECT count(*) FROM auth_audit_log WHERE event_type = 'TENANT_CREATED'"));
    }

    [Fact(Timeout = 120000)]
    public async Task AC_002_5_Evento_NaMesmaTransacaoDaMudanca()
    {
        var sc = await SeedAsync();
        var observer = new ObserveEv06Interceptor(_fixture.GetConnectionString());
        await using var app = CreateApp("true", observer: observer);
        await app.StartAsync();

        var response = await PostTenantAsync(app, sc, NewCnpj(), ["CARRIER"]);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        // O EV-06 foi gravado dentro da transação do pedido, quando o tenant ainda não era visível a outra conexão:
        // a mensagem não foi gravada depois do commit nem em outra transação.
        Assert.True(observer.SawEv06);
        Assert.True(observer.InsideTransaction);
        Assert.Equal(0, observer.TenantsVisibleToOthers);

        // Depois do commit, o tenant e as duas mensagens existem juntos.
        Assert.Equal("1", await ScalarAsync("SELECT count(*) FROM tenant"));
        Assert.Equal("1", await ScalarAsync("SELECT count(*) FROM outbox_message WHERE topic = 'empresa_cadastrada'"));
        Assert.Equal("1", await ScalarAsync("SELECT count(*) FROM outbox_message WHERE topic = 'empresa_atualizada'"));
    }

    [Fact(Timeout = 120000)]
    public async Task AC_003_1_Ep06_Ev01Inalterado()
    {
        // O EV-01 é o mesmo com o interruptor ligado e desligado: tópico, chave, cabeçalhos e conjunto de campos.
        var results = new List<(string Topic, string Key, string TenantId, JsonElement Payload, Dictionary<string, string> Headers)>();
        foreach (var setting in new[] { "false", "true" })
        {
            var sc = await SeedAsync();
            await using var app = CreateApp(setting);
            await app.StartAsync();
            var response = await PostTenantAsync(app, sc, NewCnpj(), ["BUYER", "SUPPLIER"]);
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            var tenantId = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetString()!;
            var ev01 = await OutboxAsync("empresa_cadastrada");
            Assert.NotNull(ev01);
            results.Add(("empresa_cadastrada", ev01!.Value.Key, tenantId, ev01.Value.Payload, ev01.Value.Headers));
        }

        var (off, on) = (results[0], results[1]);
        Assert.Equal(off.TenantId, off.Key);
        Assert.Equal(on.TenantId, on.Key);
        Assert.Equal(off.Headers.Keys.OrderBy(k => k), on.Headers.Keys.OrderBy(k => k));
        Assert.Equal(off.Payload.EnumerateObject().Select(o => o.Name).OrderBy(n => n), on.Payload.EnumerateObject().Select(o => o.Name).OrderBy(n => n));
        Assert.Equal("empresa_cadastrada", on.Payload.GetProperty("eventType").GetString());
        Assert.Equal("ACTIVE", on.Payload.GetProperty("status").GetString());
        Assert.Equal(new[] { "BUYER", "SUPPLIER" }, on.Payload.GetProperty("scopes").EnumerateArray().Select(x => x.GetString()!).ToArray());
        Assert.True(on.Payload.TryGetProperty("createdAt", out _));
        Assert.False(on.Payload.TryGetProperty("updatedAt", out _)); // campo do EV-06; o EV-01 não o ganha
        Assert.False(on.Payload.TryGetProperty("schemaVersion", out _));
        // Só há um EV-01 e o EV-06 só existe quando ligado (a última rodada é a ligada).
        Assert.Equal("1", await ScalarAsync("SELECT count(*) FROM outbox_message WHERE topic = 'empresa_cadastrada'"));
    }

    [Fact(Timeout = 120000)]
    public async Task AC_003_4_Ep06_RespostaHttpInalterada()
    {
        var shapes = new List<(HttpStatusCode Status, string[] HeaderNames, string[] BodyKeys, string ContentType, string LocationShape)>();
        foreach (var setting in new[] { "false", "true" })
        {
            var sc = await SeedAsync();
            await using var app = CreateApp(setting);
            await app.StartAsync();
            var response = await PostTenantAsync(app, sc, NewCnpj(), ["BUYER"]);
            var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
            Assert.Matches(@"^/api/v1/tenants/[0-9a-f-]{36}$", response.Headers.Location!.ToString());
            shapes.Add((
                response.StatusCode,
                response.Headers.Select(h => h.Key).Concat(response.Content.Headers.Select(h => h.Key))
                    .Where(h => !h.Equals("Date", StringComparison.OrdinalIgnoreCase)).OrderBy(h => h, StringComparer.OrdinalIgnoreCase).ToArray(),
                body.EnumerateObject().Select(o => o.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray(),
                response.Content.Headers.ContentType!.ToString(),
                "location"));
        }

        Assert.Equal(HttpStatusCode.Created, shapes[1].Status);
        Assert.Equal(shapes[0].Status, shapes[1].Status);
        Assert.Equal(shapes[0].HeaderNames, shapes[1].HeaderNames);
        Assert.Equal(shapes[0].BodyKeys, shapes[1].BodyKeys);
        Assert.Equal(shapes[0].ContentType, shapes[1].ContentType);
        Assert.Equal(["branch_type", "cnpj", "created_at", "geo_lat", "geo_lng", "group_id", "id", "legal_name", "scopes", "status"], shapes[1].BodyKeys);
    }

    [Fact(Timeout = 120000)]
    public async Task AC_005_1_InterruptorDesligado_NaoGravaEvento_NemComBancoSemOTopico()
    {
        // O banco ainda NÃO tem o tópico novo: restaura a lista antiga de 5 tópicos (o Dispose repõe os 6).
        await ExecAsync("ALTER TABLE outbox_message DROP CONSTRAINT IF EXISTS ck_outbox_message_topic");
        await ExecAsync($"ALTER TABLE outbox_message ADD CONSTRAINT ck_outbox_message_topic CHECK ({FiveTopics})");

        // Ausente (nem registrado), vazio, falso e zero: nenhum EV-06, e o cadastro funciona como antes.
        var variants = new (string? Setting, bool Registered)[] { (null, false), (null, true), ("", true), ("false", true), ("0", true) };
        foreach (var (setting, registered) in variants)
        {
            var sc = await SeedAsync();
            await using var app = CreateApp(setting, registered);
            await app.StartAsync();

            var response = await PostTenantAsync(app, sc, NewCnpj(), ["BUYER", "TENANT_ADMIN"]);
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            Assert.Equal("0", await ScalarAsync("SELECT count(*) FROM outbox_message WHERE topic = 'empresa_atualizada'"));
            Assert.Equal("1", await ScalarAsync("SELECT count(*) FROM outbox_message WHERE topic = 'empresa_cadastrada'"));
            Assert.Equal("1", await ScalarAsync("SELECT count(*) FROM tenant"));
        }

        // Prova de que a restrição antiga está valendo: o banco recusaria o tópico novo.
        await Assert.ThrowsAsync<PostgresException>(() => ExecAsync(
            "INSERT INTO outbox_message (id, topic, partition_key, headers, payload, status, retry_count, created_at) " +
            $"VALUES ('{Guid.NewGuid()}', 'empresa_atualizada', '{Guid.NewGuid()}', '{{}}'::jsonb, '{{}}'::jsonb, 'PENDING', 0, now())"));
    }
}

/// <summary>
/// NEW-12 (T-006, trilha A): o EP-08 <c>PATCH /api/v1/tenants/{id}/status</c> grava o EV-06 na suspensão e na reativação,
/// só quando o status muda de fato e com o interruptor ligado. O EV-02 não muda. Sem Kafka: lê <c>outbox_message</c>.
/// </summary>
[Trait("Fase", "NEW12")]
[Collection("SharedContainers")]
public class M04EmpresaEstadoEp08Tests : IAsyncLifetime
{
    private const string FakeHash = "$argon2id$v=19$m=19456,t=2,p=1$c29tZXNhbHQ$c29tZWhhc2g";
    private const string SixTopics =
        "topic IN ('empresa_cadastrada','tenant_bloqueado','usuario_bloqueado','sessao_comprometida','usuario_cadastrado','empresa_atualizada','usuario_atualizado')";
    private const string FiveTopics =
        "topic IN ('empresa_cadastrada','tenant_bloqueado','usuario_bloqueado','sessao_comprometida','usuario_cadastrado')";

    private readonly TestcontainersFixture _fixture;
    private readonly TestSigningKey _signingKey = new("key-2026-01");
    private readonly TestTimeProvider _timeProvider = new(new DateTimeOffset(2026, 12, 8, 14, 0, 0, TimeSpan.Zero));

    public M04EmpresaEstadoEp08Tests(TestcontainersFixture fixture)
    {
        _fixture = fixture;
    }

    public Task InitializeAsync() => Task.CompletedTask;

    // Banco compartilhado: repõe a restrição de 6 tópicos e limpa as linhas deste teste (nenhum EV-06 sobra).
    public async Task DisposeAsync()
    {
        await ExecAsync("ALTER TABLE outbox_message DROP CONSTRAINT IF EXISTS ck_outbox_message_topic");
        await _fixture.CleanDatabaseAsync();
        await ExecAsync($"ALTER TABLE outbox_message ADD CONSTRAINT ck_outbox_message_topic CHECK ({SixTopics})");
    }

    private WebApplication CreateApp(string? enabledSetting, bool registerSettings = true)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddRouting();

        builder.Configuration["DB_CONNECTION_STRING"] = _fixture.GetConnectionString();
        builder.Configuration["REDIS_CONNECTION_STRING"] = _fixture.GetRedisConnectionString();
        builder.Configuration["KAFKA_BOOTSTRAP_SERVERS"] = _fixture.GetKafkaBootstrapServers();
        if (enabledSetting is not null)
        {
            builder.Configuration[EmpresaEventSettings.EnabledVariable] = enabledSetting;
        }

        builder.Services.AddSingleton<ISigningKey>(_signingKey);
        builder.Services.AddSingleton<TimeProvider>(_timeProvider);
        if (registerSettings)
        {
            builder.Services.AddSingleton(EmpresaEventSettings.Resolve(builder.Configuration));
        }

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
            options.UseNpgsql(builder.Configuration["DB_CONNECTION_STRING"])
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
        app.MapM02Refresh();
        app.MapM03Contexto();
        app.MapM04Tenants();
        app.MapM05Membros();
        app.MapM06Impersonation();
        app.MapM07Chaves();
        app.MapM09Logout();
        app.MapM10EstadoUsuario();
        app.MapM12EstadoTenant();
        return app;
    }

    private sealed record Scenario(Guid TenantId, Guid GroupId, string Token);

    private async Task<Scenario> SeedAsync(EntityStatus initial)
    {
        await _fixture.CleanDatabaseAsync();
        var now = _timeProvider.GetUtcNow();
        var groupId = Guid.NewGuid();
        var tenantId = Guid.NewGuid();
        var adminId = Guid.NewGuid();
        var cnpj = Random.Shared.NextInt64(10_000_000_000_000, 99_999_999_999_999).ToString();

        await using (var db = _fixture.CreateDbContext(new AuthContext { BypassTenantFilter = true }))
        {
            db.EconomicGroups.Add(new EconomicGroup { Id = groupId, Name = $"Grupo {groupId:N}", Status = EntityStatus.ACTIVE, CreatedAt = now, UpdatedAt = now });
            db.Tenants.Add(new Tenant
            {
                Id = tenantId, GroupId = groupId, Cnpj = cnpj, LegalName = "Empresa Gerada de Teste", BranchType = BranchType.HQ,
                GeoLat = -15.793889m, GeoLng = -47.882778m, Status = initial, CreatedAt = now, UpdatedAt = now
            });
            db.TenantScopes.Add(new TenantScope { Id = Guid.CreateVersion7(), TenantId = tenantId, Scope = OperationalScope.BUYER, IsActive = true, CreatedAt = now });
            db.TenantScopes.Add(new TenantScope { Id = Guid.CreateVersion7(), TenantId = tenantId, Scope = OperationalScope.TENANT_ADMIN, IsActive = true, CreatedAt = now });
            db.UserAccounts.Add(new UserAccount
            {
                Id = adminId, Email = $"platform-{adminId:N}@example.test", PasswordHash = FakeHash, Name = "Platform Teste",
                PlatformRole = PlatformRole.PLATFORM_ADMIN, CreatedAt = now, UpdatedAt = now
            });
            await db.SaveChangesAsync();
        }

        var token = new TokenIssuer(_signingKey, _timeProvider, new ConfigurationBuilder().Build()).Issue(new AccessTokenClaims(
            Sub: adminId, FamilyId: Guid.NewGuid(), PlatformRole: PlatformRole.PLATFORM_ADMIN, ViewMode: ViewMode.NONE,
            GroupId: null, TenantId: null, AllowedTenants: [], ActiveScope: null, Roles: [], Permissions: [], Act: null)).AccessToken;
        return new Scenario(tenantId, groupId, token);
    }

    private static async Task<HttpResponseMessage> PatchAsync(WebApplication app, Scenario sc, string status)
    {
        var client = app.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", sc.Token);
        var body = JsonSerializer.Serialize(new { status, reason = "Motivo de teste do estado" });
        return await client.PatchAsync($"/api/v1/tenants/{sc.TenantId:D}/status", new StringContent(body, Encoding.UTF8, "application/json"));
    }

    private async Task ExecAsync(string sql)
    {
        await using var conn = new NpgsqlConnection(_fixture.GetConnectionString());
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        await cmd.ExecuteNonQueryAsync();
    }

    private async Task<long> CountAsync(string topic)
    {
        await using var conn = new NpgsqlConnection(_fixture.GetConnectionString());
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand($"SELECT count(*) FROM outbox_message WHERE topic = '{topic}'", conn);
        return (long)(await cmd.ExecuteScalarAsync())!;
    }

    private sealed record Message(JsonElement Payload, Dictionary<string, string> Headers, string Key);

    private async Task<List<Message>> MessagesAsync(string topic)
    {
        await using var db = _fixture.CreateDbContext(new AuthContext { BypassTenantFilter = true });
        var rows = await db.OutboxMessages.AsNoTracking().Where(m => m.Topic == topic).OrderBy(m => m.CreatedAt).ThenBy(m => m.Id).ToListAsync();
        return rows.Select(r => new Message(JsonDocument.Parse(r.Payload).RootElement.Clone(),
            JsonSerializer.Deserialize<Dictionary<string, string>>(r.Headers)!, r.PartitionKey)).ToList();
    }

    private static DateTimeOffset At(JsonElement payload, string key) =>
        DateTimeOffset.Parse(payload.GetProperty(key).GetString()!, null, System.Globalization.DateTimeStyles.RoundtripKind);

    [Fact(Timeout = 120000)]
    public async Task AC_002_2_Suspensao_GravaEv06Suspended()
    {
        var sc = await SeedAsync(EntityStatus.ACTIVE);
        await using var app = CreateApp("true");
        await app.StartAsync();

        Assert.Equal(HttpStatusCode.OK, (await PatchAsync(app, sc, "SUSPENDED")).StatusCode);

        var ev06 = Assert.Single(await MessagesAsync("empresa_atualizada"));
        Assert.Equal(sc.TenantId.ToString("D"), ev06.Key);
        Assert.Equal("SUSPENDED", ev06.Payload.GetProperty("status").GetString());
        Assert.Equal(["BUYER", "TENANT_ADMIN"], ev06.Payload.GetProperty("scopes").EnumerateArray().Select(x => x.GetProperty("scope").GetString()!).ToArray());
        // O EV-02 continua saindo junto, como hoje.
        var ev02 = Assert.Single(await MessagesAsync("tenant_bloqueado"));
        Assert.Equal("SUSPENDED", ev02.Payload.GetProperty("status").GetString());
    }

    [Fact(Timeout = 120000)]
    public async Task AC_002_3_Reativacao_GravaEv06Active()
    {
        var sc = await SeedAsync(EntityStatus.SUSPENDED);
        await using var app = CreateApp("true");
        await app.StartAsync();

        Assert.Equal(HttpStatusCode.OK, (await PatchAsync(app, sc, "ACTIVE")).StatusCode);

        var ev06 = Assert.Single(await MessagesAsync("empresa_atualizada"));
        Assert.Equal("ACTIVE", ev06.Payload.GetProperty("status").GetString());
        Assert.Equal(sc.TenantId.ToString("D"), ev06.Payload.GetProperty("tenant_id").GetString());
    }

    [Fact(Timeout = 120000)]
    public async Task AC_002_6_SuspensaoEReativacao_UpdatedAtCresce()
    {
        var sc = await SeedAsync(EntityStatus.ACTIVE);
        await using var app = CreateApp("true");
        await app.StartAsync();

        Assert.Equal(HttpStatusCode.OK, (await PatchAsync(app, sc, "SUSPENDED")).StatusCode);
        _timeProvider.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal(HttpStatusCode.OK, (await PatchAsync(app, sc, "ACTIVE")).StatusCode);

        var events = await MessagesAsync("empresa_atualizada");
        Assert.Equal(2, events.Count);
        Assert.Equal(["SUSPENDED", "ACTIVE"], events.Select(e => e.Payload.GetProperty("status").GetString()!).ToArray());
        // O updated_at do segundo evento (reativação) é maior que o do primeiro (suspensão): é a versão do estado.
        Assert.True(At(events[1].Payload, "updated_at") > At(events[0].Payload, "updated_at"));
        Assert.True(At(events[1].Payload, "occurred_at") > At(events[0].Payload, "occurred_at"));
    }

    [Fact(Timeout = 120000)]
    public async Task AC_002_7_StatusRepetido_NaoGravaEv06()
    {
        var sc = await SeedAsync(EntityStatus.ACTIVE);
        await using var app = CreateApp("true");
        await app.StartAsync();

        // ACTIVE sobre ACTIVE: nada muda, nenhum EV-06 (e a reativação repetida também não grava EV-02).
        Assert.Equal(HttpStatusCode.OK, (await PatchAsync(app, sc, "ACTIVE")).StatusCode);
        Assert.Equal(0, await CountAsync("empresa_atualizada"));

        // SUSPENDED sobre ACTIVE muda: um EV-06. Repetir SUSPENDED não grava outro EV-06, mas o EV-02 é reenviado (Q-17/D-26).
        Assert.Equal(HttpStatusCode.OK, (await PatchAsync(app, sc, "SUSPENDED")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await PatchAsync(app, sc, "SUSPENDED")).StatusCode);
        Assert.Equal(1, await CountAsync("empresa_atualizada"));
        Assert.Equal(2, await CountAsync("tenant_bloqueado"));
    }

    [Fact(Timeout = 120000)]
    public async Task AC_003_2_Ep08Suspensao_Ev02Inalterado()
    {
        var results = new List<Message>();
        foreach (var setting in new[] { "false", "true" })
        {
            var sc = await SeedAsync(EntityStatus.ACTIVE);
            await using var app = CreateApp(setting);
            await app.StartAsync();
            Assert.Equal(HttpStatusCode.OK, (await PatchAsync(app, sc, "SUSPENDED")).StatusCode);
            results.Add(Assert.Single(await MessagesAsync("tenant_bloqueado")));
            Assert.Equal(sc.TenantId.ToString("D"), results[^1].Key);
        }

        // Mesmo conjunto de cabeçalhos e de campos, com e sem o interruptor.
        Assert.Equal(results[0].Headers.Keys.OrderBy(k => k), results[1].Headers.Keys.OrderBy(k => k));
        Assert.Equal(results[0].Payload.EnumerateObject().Select(o => o.Name).OrderBy(n => n),
            results[1].Payload.EnumerateObject().Select(o => o.Name).OrderBy(n => n));
        Assert.Equal("tenant_bloqueado", results[1].Payload.GetProperty("eventType").GetString());
        Assert.Equal("Motivo de teste do estado", results[1].Payload.GetProperty("reason").GetString());
        Assert.False(results[1].Payload.TryGetProperty("schemaVersion", out _)); // campo do EV-06, não do EV-02
    }

    [Fact(Timeout = 120000)]
    public async Task AC_003_3_Reativacao_NaoGravaEv01NemEv02()
    {
        var sc = await SeedAsync(EntityStatus.SUSPENDED);
        await using var app = CreateApp("true");
        await app.StartAsync();

        Assert.Equal(HttpStatusCode.OK, (await PatchAsync(app, sc, "ACTIVE")).StatusCode);

        Assert.Equal(0, await CountAsync("empresa_cadastrada"));
        Assert.Equal(0, await CountAsync("tenant_bloqueado"));
        Assert.Equal(1, await CountAsync("empresa_atualizada"));
    }

    [Fact(Timeout = 120000)]
    public async Task AC_003_4_Ep08_RespostaHttpInalterada()
    {
        foreach (var (initial, target) in new[] { (EntityStatus.ACTIVE, "SUSPENDED"), (EntityStatus.SUSPENDED, "ACTIVE") })
        {
            var shapes = new List<(HttpStatusCode Status, string[] Headers, string[] BodyKeys, string Status2, string ContentType)>();
            foreach (var setting in new[] { "false", "true" })
            {
                var sc = await SeedAsync(initial);
                await using var app = CreateApp(setting);
                await app.StartAsync();
                var response = await PatchAsync(app, sc, target);
                var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
                shapes.Add((
                    response.StatusCode,
                    response.Headers.Select(h => h.Key).Concat(response.Content.Headers.Select(h => h.Key))
                        .Where(h => !h.Equals("Date", StringComparison.OrdinalIgnoreCase)).OrderBy(h => h, StringComparer.OrdinalIgnoreCase).ToArray(),
                    body.EnumerateObject().Select(o => o.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray(),
                    body.GetProperty("status").GetString()!,
                    response.Content.Headers.ContentType!.ToString()));
            }

            Assert.Equal(HttpStatusCode.OK, shapes[1].Status);
            Assert.Equal(shapes[0].Status, shapes[1].Status);
            Assert.Equal(shapes[0].Headers, shapes[1].Headers);
            Assert.Equal(shapes[0].BodyKeys, shapes[1].BodyKeys);
            Assert.Equal(shapes[0].Status2, shapes[1].Status2);
            Assert.Equal(shapes[0].ContentType, shapes[1].ContentType);
            Assert.Equal(["status", "tenant_id", "updated_at"], shapes[1].BodyKeys);
            Assert.Equal(target, shapes[1].Status2);
        }
    }

    [Fact(Timeout = 120000)]
    public async Task AC_005_2_InterruptorLigado_GravaEv06EmCadaMudancaPrevista()
    {
        // Desligado, com o banco ainda na restrição antiga de 5 tópicos: nenhuma mudança grava EV-06 e o EP-08 funciona.
        await ExecAsync("ALTER TABLE outbox_message DROP CONSTRAINT IF EXISTS ck_outbox_message_topic");
        await ExecAsync($"ALTER TABLE outbox_message ADD CONSTRAINT ck_outbox_message_topic CHECK ({FiveTopics})");
        foreach (var (setting, registered) in new (string? Setting, bool Registered)[] { (null, false), ("", true), ("false", true), ("0", true) })
        {
            var sc = await SeedAsync(EntityStatus.ACTIVE);
            await using var app = CreateApp(setting, registered);
            await app.StartAsync();
            Assert.Equal(HttpStatusCode.OK, (await PatchAsync(app, sc, "SUSPENDED")).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await PatchAsync(app, sc, "ACTIVE")).StatusCode);
            Assert.Equal(0, await CountAsync("empresa_atualizada"));
        }

        await ExecAsync("ALTER TABLE outbox_message DROP CONSTRAINT IF EXISTS ck_outbox_message_topic");
        await ExecAsync($"ALTER TABLE outbox_message ADD CONSTRAINT ck_outbox_message_topic CHECK ({SixTopics})");

        // Ligado: cada mudança prevista (suspender e reativar) grava um EV-06, nenhuma a mais.
        var on = await SeedAsync(EntityStatus.ACTIVE);
        await using var app2 = CreateApp("1");
        await app2.StartAsync();
        Assert.Equal(HttpStatusCode.OK, (await PatchAsync(app2, on, "SUSPENDED")).StatusCode);
        Assert.Equal(1, await CountAsync("empresa_atualizada"));
        _timeProvider.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(HttpStatusCode.OK, (await PatchAsync(app2, on, "ACTIVE")).StatusCode);
        Assert.Equal(2, await CountAsync("empresa_atualizada"));
    }
}
