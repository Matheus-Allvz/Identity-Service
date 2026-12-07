using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using IdentityService.Modules.M00Transversal.Auth;
using IdentityService.Modules.M01Login;
using IdentityService.Modules.M11Esquema;
using IdentityService.Modules.M16ContasServico;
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

/// <summary>
/// T-015 (D-35, ADR-15 §8): contas de serviço criadas na subida a partir de <c>SERVICE_ACCOUNT_BOOTSTRAP_&lt;n&gt;_*</c>.
/// A role de login de teste não é dona das tabelas nem tem BYPASSRLS e tem SELECT, INSERT e UPDATE diretos, como a
/// svc_usuarios da AWS; é membro de identity_app sem herdar (o serviço usa SET ROLE só no tempo de execução).
/// </summary>
[Trait("Fase", "NEW10")]
[Collection("SharedContainers")]
public class M16ContasServicoBootstrapTests
{
    private static readonly Guid RoleBuyerOperator = Guid.Parse("01900000-0000-7000-8000-000000000001");
    private const string RealEnvironment = "Prod" + "uction";

    private readonly TestcontainersFixture _fixture;
    private readonly TestSigningKey _signingKey = new("key-2026-01");

    public M16ContasServicoBootstrapTests(TestcontainersFixture fixture)
    {
        _fixture = fixture;
    }

    private static string V(int n, string suffix) => ServiceAccountBootstrapSettings.Variable(n, suffix);

    private static string NewSecret() => "segredo-de-servico-" + Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");

    private static (string Key, string? Value)[] Account(int n, string clientId, Guid tenantId, string hash, Guid? roleId = null) =>
    [
        (V(n, ServiceAccountBootstrapSettings.ClientIdSuffix), clientId),
        (V(n, ServiceAccountBootstrapSettings.TenantIdSuffix), tenantId.ToString()),
        (V(n, ServiceAccountBootstrapSettings.RoleIdSuffix), (roleId ?? RoleBuyerOperator).ToString()),
        (V(n, ServiceAccountBootstrapSettings.SecretHashSuffix), hash)
    ];

    // ---- banco e roles ----

    private async Task<string> NewDatabaseAsync()
    {
        var master = _fixture.GetConnectionString();
        var name = $"identity_svcboot_{Guid.NewGuid():N}";
        await ExecAsync(master, $"CREATE DATABASE \"{name}\"");
        var cs = new NpgsqlConnectionStringBuilder(master) { Database = name, Pooling = false }.ConnectionString;
        await SchemaMigrator.MigrateAsync(cs);
        return cs;
    }

    private static async Task ExecAsync(string cs, string sql)
    {
        await using var c = new NpgsqlConnection(cs);
        await c.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, c);
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<string> ScalarAsync(string cs, string sql)
    {
        await using var c = new NpgsqlConnection(cs);
        await c.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, c);
        return Convert.ToString(await cmd.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture) ?? "";
    }

    /// <summary>Role de login como a svc_usuarios: privilégios diretos, sem BYPASSRLS, não dona. Sem INSERT em service_account se pedido.</summary>
    private static async Task<(string Cs, string Role)> LoginRoleAsync(string adminCs, bool insertOnServiceAccount = true)
    {
        var role = $"svc_{Guid.NewGuid():N}";
        var serviceAccountGrant = insertOnServiceAccount ? "SELECT, INSERT, UPDATE" : "SELECT";
        await ExecAsync(adminCs,
            $"CREATE ROLE {role} LOGIN PASSWORD 'svc-test-pwd' NOSUPERUSER NOCREATEDB NOBYPASSRLS NOINHERIT; " +
            $"GRANT identity_app TO {role}; GRANT USAGE ON SCHEMA public TO {role}; " +
            $"GRANT SELECT ON \"__EFMigrationsHistory\" TO {role}; " +
            $"GRANT SELECT, INSERT, UPDATE ON economic_group, tenant, tenant_scope, role, user_account TO {role}; " +
            $"GRANT {serviceAccountGrant} ON service_account TO {role}; " +
            $"GRANT SELECT, INSERT ON auth_audit_log TO {role};");
        var cs = new NpgsqlConnectionStringBuilder(adminCs) { Username = role, Password = "svc-test-pwd", Pooling = false }.ConnectionString;
        return (cs, role);
    }

    private static async Task<(Guid GroupId, Guid TenantId)> SeedTenantAsync(
        string adminCs, string tenantStatus = "ACTIVE", string groupStatus = "ACTIVE", bool scopeActive = true)
    {
        var groupId = Guid.NewGuid();
        var tenantId = Guid.NewGuid();
        var cnpj = string.Concat(Enumerable.Range(0, 14).Select(_ => Random.Shared.Next(10)));
        await ExecAsync(adminCs,
            $"INSERT INTO economic_group (id, name, status, created_at, updated_at) VALUES ('{groupId}', 'Grupo T015', '{groupStatus}', now(), now()); " +
            "INSERT INTO tenant (id, group_id, cnpj, legal_name, branch_type, geo_lat, geo_lng, status, created_at, updated_at) " +
            $"VALUES ('{tenantId}', '{groupId}', '{cnpj}', 'Tenant T015', 'HQ', 0, 0, '{tenantStatus}', now(), now()); " +
            $"INSERT INTO tenant_scope (id, tenant_id, scope, is_active, created_at) VALUES (gen_random_uuid(), '{tenantId}', 'BUYER', {(scopeActive ? "true" : "false")}, now());");
        return (groupId, tenantId);
    }

    private static Task<string> AccountCount(string cs) => ScalarAsync(cs, "SELECT count(*) FROM service_account");

    private static Task<string> BootstrapAuditCount(string cs) =>
        ScalarAsync(cs, "SELECT count(*) FROM auth_audit_log WHERE event_type = 'USER_CREATED' AND metadata->>'entity' = 'service_account'");

    // ---- subida ----

    private sealed class CaptureProvider : ILoggerProvider
    {
        public ConcurrentQueue<(LogLevel Level, string Text)> Entries { get; } = new();
        public ILogger CreateLogger(string categoryName) => new CaptureLogger(Entries);
        public void Dispose() { }
        public string All => string.Join('\n', Entries.Select(e => e.Text));
    }

    private sealed class CaptureLogger(ConcurrentQueue<(LogLevel, string)> entries) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => entries.Enqueue((logLevel, formatter(state, exception) + (exception is null ? "" : " " + exception)));
    }

    private WebApplicationFactory<Program> CreateFactory(
        string connectionString, CaptureProvider? capture = null, string environment = "Testing", params (string Key, string? Value)[] settings) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment(environment);
            builder.UseSetting("DB_CONNECTION_STRING", connectionString);
            builder.UseSetting("REDIS_CONNECTION_STRING", _fixture.GetRedisConnectionString());
            builder.UseSetting("KAFKA_BOOTSTRAP_SERVERS", _fixture.GetKafkaBootstrapServers());
            foreach (var (key, value) in settings)
            {
                if (value is not null)
                {
                    builder.UseSetting(key, value);
                }
            }

            builder.ConfigureTestServices(services => services.AddSingleton<ISigningKey>(_signingKey));
            if (capture != null)
            {
                builder.ConfigureLogging(logging => logging.AddProvider(capture));
            }
        });

    private static IConfiguration Configuration(params (string Key, string? Value)[] values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values.ToDictionary(v => v.Key, v => v.Value)).Build();

    private async Task<(int ExitCode, string Output)> RunServiceAsync(string connectionString, params (string Key, string? Value)[] settings)
    {
        using var rsa = System.Security.Cryptography.RSA.Create(2048);
        var psi = new System.Diagnostics.ProcessStartInfo("dotnet", $"\"{typeof(Program).Assembly.Location}\"")
        {
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false
        };
        psi.Environment["ASPNETCORE_ENVIRONMENT"] = RealEnvironment;
        psi.Environment["ASPNETCORE_URLS"] = "http://127.0.0.1:0";
        psi.Environment["DB_CONNECTION_STRING"] = connectionString;
        psi.Environment["REDIS_CONNECTION_STRING"] = _fixture.GetRedisConnectionString();
        psi.Environment["KAFKA_BOOTSTRAP_SERVERS"] = _fixture.GetKafkaBootstrapServers();
        psi.Environment["JWT_RSA_PRIVATE_KEY_PEM"] = rsa.ExportPkcs8PrivateKeyPem();
        foreach (var (key, value) in settings)
        {
            if (value is not null)
            {
                psi.Environment[key] = value;
            }
        }

        using var process = System.Diagnostics.Process.Start(psi)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(90000))
        {
            process.Kill(entireProcessTree: true);
            Assert.Fail("a subida deveria encerrar sozinha com a configuração inválida");
        }

        return (process.ExitCode, await stdout + await stderr);
    }

    private static Task<HttpResponseMessage> TokenAsync(HttpClient client, string clientId, string secret) =>
        client.PostAsync("/api/v1/auth/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "client_credentials",
            ["client_id"] = clientId,
            ["client_secret"] = secret
        }));

    // ---- testes ----

    [Fact(Timeout = 120000)]
    public async Task T015_VariaveisValidas_CriaContaEEmiteToken()
    {
        var adminCs = await NewDatabaseAsync();
        var (appCs, _) = await LoginRoleAsync(adminCs);
        var (_, tenantId) = await SeedTenantAsync(adminCs);
        var secret = NewSecret();
        var hash = new PasswordHasher().HashPassword(secret);

        await using var factory = CreateFactory(appCs, settings: Account(1, "order-service", tenantId, hash));
        var client = factory.CreateClient();

        Assert.Equal($"ACTIVE|{tenantId}|{RoleBuyerOperator}|true|true",
            await ScalarAsync(adminCs,
                $"SELECT status||'|'||tenant_id||'|'||role_id||'|'||(client_secret_hash = '{hash}')::text||'|'||(created_at = updated_at)::text " +
                "FROM service_account WHERE client_id = 'order-service'"));

        var ok = await TokenAsync(client, "order-service", secret);
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        using var body = JsonDocument.Parse(await ok.Content.ReadAsStringAsync());
        Assert.False(string.IsNullOrEmpty(body.RootElement.GetProperty("access_token").GetString()));

        Assert.NotEqual(HttpStatusCode.OK, (await TokenAsync(client, "order-service", secret + "x")).StatusCode);
    }

    [Fact(Timeout = 180000)]
    public async Task T015_ClientIdExistente_NaoAlteraNemEmReinicio()
    {
        var adminCs = await NewDatabaseAsync();
        var (appCs, _) = await LoginRoleAsync(adminCs);
        var (_, tenantId) = await SeedTenantAsync(adminCs);
        var firstHash = new PasswordHasher().HashPassword(NewSecret());

        await using (var first = CreateFactory(appCs, settings: Account(1, "catalog-service", tenantId, firstHash)))
        {
            _ = first.CreateClient();
        }

        await ExecAsync(adminCs, "UPDATE service_account SET status = 'SUSPENDED'");
        var capture = new CaptureProvider();
        // Reinício com as variáveis ainda definidas, até com outro hash: nada é alterado.
        await using (var second = CreateFactory(appCs, capture, settings: Account(1, "catalog-service", tenantId, new PasswordHasher().HashPassword(NewSecret()))))
        {
            _ = second.CreateClient();
        }

        Assert.Equal("1", await AccountCount(adminCs));
        Assert.Equal("SUSPENDED|true", await ScalarAsync(adminCs, $"SELECT status||'|'||(client_secret_hash = '{firstHash}')::text FROM service_account"));
        Assert.Equal("1", await BootstrapAuditCount(adminCs));
        Assert.Contains(capture.Entries, e => e.Text == "Conta de serviço catalog-service: já existe.");
    }

    [Fact(Timeout = 180000)]
    public async Task T015_DuasInstanciasJuntas_UmaContaEUmaAuditoria()
    {
        var adminCs = await NewDatabaseAsync();
        var (appCs, _) = await LoginRoleAsync(adminCs);
        var (_, tenantA) = await SeedTenantAsync(adminCs);
        var (_, tenantB) = await SeedTenantAsync(adminCs);
        (string Key, string? Value)[] settings =
        [
            .. Account(1, "order-service", tenantA, new PasswordHasher().HashPassword(NewSecret())),
            .. Account(2, "catalog-service", tenantB, new PasswordHasher().HashPassword(NewSecret()))
        ];

        await using var a = CreateFactory(appCs, settings: settings);
        await using var b = CreateFactory(appCs, settings: settings);
        await Task.WhenAll(Task.Run(() => a.CreateClient()), Task.Run(() => b.CreateClient()));

        Assert.Equal("1", await ScalarAsync(adminCs, "SELECT count(*) FROM service_account WHERE client_id = 'order-service'"));
        Assert.Equal("1", await ScalarAsync(adminCs, "SELECT count(*) FROM service_account WHERE client_id = 'catalog-service'"));
        Assert.Equal("2", await BootstrapAuditCount(adminCs));
        Assert.Equal("1", await ScalarAsync(adminCs, "SELECT count(*) FROM auth_audit_log WHERE metadata->>'client_id' = 'order-service'"));
    }

    [Fact(Timeout = 120000)]
    public async Task T015_SemPermissaoDeInsert_SobeERegistraErro()
    {
        var adminCs = await NewDatabaseAsync();
        var (appCs, _) = await LoginRoleAsync(adminCs, insertOnServiceAccount: false);
        var (_, tenantId) = await SeedTenantAsync(adminCs);
        var capture = new CaptureProvider();

        await using var factory = CreateFactory(appCs, capture, settings: Account(1, "order-service", tenantId, new PasswordHasher().HashPassword(NewSecret())));
        var client = factory.CreateClient();

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/.well-known/jwks.json")).StatusCode);
        Assert.Equal("0", await AccountCount(adminCs));
        Assert.Equal("0", await BootstrapAuditCount(adminCs));
        Assert.Contains(capture.Entries, e => e.Level == LogLevel.Error && e.Text.Contains("order-service") && e.Text.Contains("sem permissão"));
    }

    [Fact(Timeout = 600000)]
    public async Task T015_ConfiguracaoInvalida_ForaDeDevFalha_EmDevAlerta()
    {
        var adminCs = await NewDatabaseAsync();
        var (appCs, _) = await LoginRoleAsync(adminCs);
        var (_, active) = await SeedTenantAsync(adminCs);
        var (_, suspended) = await SeedTenantAsync(adminCs, tenantStatus: "SUSPENDED");
        var (_, groupSuspended) = await SeedTenantAsync(adminCs, groupStatus: "SUSPENDED");
        var (_, scopeInactive) = await SeedTenantAsync(adminCs, scopeActive: false);
        var hash = new PasswordHasher().HashPassword(NewSecret());
        var tenantVar = V(1, ServiceAccountBootstrapSettings.TenantIdSuffix);
        var roleVar = V(1, ServiceAccountBootstrapSettings.RoleIdSuffix);
        var clientVar = V(1, ServiceAccountBootstrapSettings.ClientIdSuffix);

        (string Variable, (string Key, string? Value)[] Settings)[] cases =
        [
            (clientVar, Account(1, "Order_Service", active, hash)),                              // formato do client_id
            (V(1, ServiceAccountBootstrapSettings.SecretHashSuffix), Account(1, "order-service", active, "$argon2id$v=19$m=19456,t=2,p=1$curto$curto")),
            (roleVar, Account(1, "order-service", active, hash).Where(s => s.Key != roleVar).ToArray()), // <n> incompleto
            (tenantVar, Account(1, "order-service", Guid.NewGuid(), hash)),                     // tenant inexistente
            (tenantVar, Account(1, "order-service", suspended, hash)),                          // tenant suspenso
            (tenantVar, Account(1, "order-service", groupSuspended, hash)),                     // grupo suspenso
            (roleVar, Account(1, "order-service", scopeInactive, hash))                         // escopo do papel inativo
        ];

        foreach (var (variable, settings) in cases)
        {
            var (exitCode, output) = await RunServiceAsync(appCs, settings);
            Assert.Equal(1, exitCode);
            Assert.Contains(variable, output);
            Assert.DoesNotContain(hash, output);
            Assert.DoesNotContain("curto$curto", output);
        }

        Assert.Equal("0", await AccountCount(adminCs));

        // Em Development e Testing: sobe e só alerta, com o nome da variável e sem valores.
        foreach (var environment in new[] { "Testing", "Development" })
        {
            foreach (var (variable, settings) in new[] { cases[0], cases[4] })
            {
                var capture = new CaptureProvider();
                await using var factory = CreateFactory(appCs, capture, environment, settings);
                Assert.Equal(HttpStatusCode.OK, (await factory.CreateClient().GetAsync("/.well-known/jwks.json")).StatusCode);
                var alert = Assert.Single(capture.Entries, e => e.Level == LogLevel.Warning && e.Text.StartsWith("Contas de serviço: configuração inválida"));
                Assert.Contains(variable, alert.Text);
                Assert.DoesNotContain(hash, capture.All);
            }
        }

        Assert.Equal("0", await AccountCount(adminCs));
    }

    [Fact(Timeout = 120000)]
    public async Task T015_Rls_LimitadaAoTenantDaConta_SemAuthFlow()
    {
        var adminCs = await NewDatabaseAsync();
        var (appCs, role) = await LoginRoleAsync(adminCs);
        var (_, tenantId) = await SeedTenantAsync(adminCs);
        var (_, otherTenant) = await SeedTenantAsync(adminCs);
        var settings = Configuration(Account(1, "order-service", tenantId, new PasswordHasher().HashPassword(NewSecret())));

        string? seen = null;
        var result = await ServiceAccountBootstrapper.RunAsync(appCs, settings, new CaptureLogger(new()), async (connection, transaction, _) =>
        {
            await using (var read = new NpgsqlCommand(
                "SELECT current_user||'|'||coalesce(current_setting('app.auth_flow', true),'')||'|'||current_setting('app.allowed_tenants', true)||'|'||current_setting('app.write_tenants', true)",
                connection, transaction))
            {
                seen = (string?)await read.ExecuteScalarAsync();
            }

            // A sessão passa a liberar outro tenant: a linha (tenant da variável) não bate e a RLS recusa a gravação.
            await using var change = new NpgsqlCommand(
                $"SELECT set_config('app.allowed_tenants', '{otherTenant}', true), set_config('app.write_tenants', '{otherTenant}', true)",
                connection, transaction);
            await change.ExecuteNonQueryAsync();
        });

        // Sem SET ROLE (a role de login grava), sem auth_flow e só o tenant da conta liberado.
        Assert.Equal($"{role}|false|{tenantId}|{tenantId}", seen);
        Assert.Equal(ServiceAccountOutcome.NoPermission, Assert.Single(result.Accounts).Outcome);
        Assert.Equal("0", await AccountCount(adminCs));
        Assert.Equal("0", await BootstrapAuditCount(adminCs));

        // Sem a troca, a mesma configuração grava.
        var ok = await ServiceAccountBootstrapper.RunAsync(appCs, settings, new CaptureLogger(new()));
        Assert.Equal(ServiceAccountOutcome.Created, Assert.Single(ok.Accounts).Outcome);
        Assert.Equal(tenantId.ToString(), await ScalarAsync(adminCs, "SELECT tenant_id::text FROM service_account"));
    }

    [Fact(Timeout = 120000)]
    public async Task T015_Criacao_AuditoriaComOrigemSemEventoESemHashNoLog()
    {
        var adminCs = await NewDatabaseAsync();
        var (appCs, _) = await LoginRoleAsync(adminCs);
        var (groupId, tenantId) = await SeedTenantAsync(adminCs);
        var secret = NewSecret();
        var hash = new PasswordHasher().HashPassword(secret);
        var capture = new CaptureProvider();

        await using var factory = CreateFactory(appCs, capture, settings: Account(1, "order-service", tenantId, hash));
        _ = factory.CreateClient();

        Assert.Equal("1", await BootstrapAuditCount(adminCs));
        Assert.Equal($"null|null|{tenantId}|{groupId}|0.0.0.0|true",
            await ScalarAsync(adminCs,
                "SELECT coalesce(user_id::text,'null')||'|'||coalesce(actor_user_id::text,'null')||'|'||tenant_id||'|'||group_id||'|'||ip_address||'|'||(correlation_id <> '00000000-0000-0000-0000-000000000000')::text " +
                "FROM auth_audit_log WHERE event_type = 'USER_CREATED'"));
        using (var metadata = JsonDocument.Parse(await ScalarAsync(adminCs, "SELECT metadata::text FROM auth_audit_log WHERE event_type = 'USER_CREATED'")))
        {
            Assert.Equal("bootstrap", metadata.RootElement.GetProperty("origin").GetString());
            Assert.Equal("service_account", metadata.RootElement.GetProperty("entity").GetString());
            Assert.Equal("order-service", metadata.RootElement.GetProperty("client_id").GetString());
            Assert.Equal(3, metadata.RootElement.EnumerateObject().Count());
        }

        Assert.Equal("0", await ScalarAsync(adminCs, "SELECT count(*) FROM outbox_message"));
        Assert.Contains(capture.Entries, e => e.Text == "Conta de serviço order-service: criada.");
        var all = capture.All + await ScalarAsync(adminCs, "SELECT row_to_json(a)::text FROM auth_audit_log a");
        Assert.DoesNotContain(hash, all);
        Assert.DoesNotContain(hash.Split('$')[^1], all);
        Assert.DoesNotContain(hash.Split('$')[^2], all);
        Assert.DoesNotContain(secret, all);
        Assert.DoesNotContain("argon2", all);
    }

    [Fact(Timeout = 180000)]
    public async Task T015_RoleQueIgnoraRls_SuperusuariaOuDona_NaoGravaESobe()
    {
        var adminCs = await NewDatabaseAsync();
        var (_, tenantId) = await SeedTenantAsync(adminCs);
        var settings = Account(1, "order-service", tenantId, new PasswordHasher().HashPassword(NewSecret()));
        Assert.Equal("true", await ScalarAsync(adminCs, "SELECT rolsuper::text FROM pg_roles WHERE rolname = current_user"));

        // Superusuária (e dona, como o usuário do contêiner na VPS e no compose local): sobe, nada é gravado.
        var capture = new CaptureProvider();
        await using (var factory = CreateFactory(adminCs, capture, settings: settings))
        {
            Assert.Equal(HttpStatusCode.OK, (await factory.CreateClient().GetAsync("/.well-known/jwks.json")).StatusCode);
        }

        Assert.Contains(capture.Entries, e => e.Text.Contains("role ignora a RLS; contas de serviço não criadas"));
        Assert.Equal("0", await AccountCount(adminCs));

        // Dona da tabela, sem ser superusuária nem ter BYPASSRLS.
        var owner = $"owner_{Guid.NewGuid():N}";
        await ExecAsync(adminCs,
            $"CREATE ROLE {owner} LOGIN PASSWORD 'owner-test-pwd' NOSUPERUSER NOBYPASSRLS; GRANT USAGE ON SCHEMA public TO {owner}; " +
            $"ALTER TABLE service_account OWNER TO {owner};");
        var ownerCs = new NpgsqlConnectionStringBuilder(adminCs) { Username = owner, Password = "owner-test-pwd", Pooling = false }.ConnectionString;
        var ownerLog = new CaptureProvider();
        var result = await ServiceAccountBootstrapper.RunAsync(ownerCs, Configuration(settings), ownerLog.CreateLogger("t"));

        Assert.Equal(ServiceAccountBootstrapOutcome.RlsBypassed, result.Outcome);
        Assert.Contains(ownerLog.Entries, e => e.Text.Contains("role ignora a RLS; contas de serviço não criadas"));
        Assert.Equal("0", await AccountCount(adminCs));
        Assert.Equal("0", await BootstrapAuditCount(adminCs));
    }

    [Fact(Timeout = 120000)]
    public async Task T015_ClientIdNoutroTenant_23505_DesfechoProprioSemAlterar()
    {
        var adminCs = await NewDatabaseAsync();
        var (appCs, _) = await LoginRoleAsync(adminCs);
        var (_, tenantA) = await SeedTenantAsync(adminCs);
        var (_, tenantB) = await SeedTenantAsync(adminCs);
        var originalHash = new PasswordHasher().HashPassword(NewSecret());
        await ExecAsync(adminCs,
            "INSERT INTO service_account (id, client_id, client_secret_hash, tenant_id, role_id, status, created_at, updated_at) " +
            $"VALUES (gen_random_uuid(), 'order-service', '{originalHash}', '{tenantB}', '{RoleBuyerOperator}', 'ACTIVE', now(), now())");

        var log = new CaptureProvider();
        var result = await ServiceAccountBootstrapper.RunAsync(appCs,
            Configuration(Account(1, "order-service", tenantA, new PasswordHasher().HashPassword(NewSecret()))), log.CreateLogger("t"));

        Assert.Equal(ServiceAccountBootstrapOutcome.Completed, result.Outcome);
        Assert.Equal(ServiceAccountOutcome.ExistsInOtherTenant, Assert.Single(result.Accounts).Outcome);
        Assert.Equal($"1|{tenantB}|true",
            await ScalarAsync(adminCs, $"SELECT count(*)||'|'||max(tenant_id::text)||'|'||bool_and(client_secret_hash = '{originalHash}')::text FROM service_account"));
        Assert.Equal("0", await BootstrapAuditCount(adminCs));
        var line = Assert.Single(log.Entries, e => e.Text.Contains("order-service")).Text;
        Assert.Equal("Conta de serviço order-service: client_id já existe, possivelmente noutro tenant; nada alterado.", line);
        Assert.DoesNotContain(log.Entries, e => e.Text.EndsWith(": já existe."));
    }
}
