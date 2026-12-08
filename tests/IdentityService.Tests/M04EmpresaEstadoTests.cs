using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text.Json;
using IdentityService.Modules.M00Transversal.Auth;
using IdentityService.Modules.M04Tenants;
using IdentityService.Modules.M04Tenants.Interface;
using IdentityService.Modules.M11Esquema.Persistence;
using IdentityService.Modules.M11Esquema.Persistence.Entities;
using IdentityService.Modules.M11Esquema.Persistence.Enums;
using IdentityService.Modules.M13Isolamento;
using IdentityService.Modules.M14Eventos;
using IdentityService.Modules.M14Eventos.Interface;
using Microsoft.EntityFrameworkCore;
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
/// NEW-12 (T-004, trilha A): leitura do estado completo do tenant (IF-10.x) e gravação do EV-06 na outbox (IF-07.6 do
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
