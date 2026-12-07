using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using IdentityService.Modules.M00Transversal.Auth;
using IdentityService.Modules.M01Login;
using IdentityService.Modules.M11Esquema;
using IdentityService.Tests.Fixtures;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Npgsql;
using Xunit;

namespace IdentityService.Tests;

/// <summary>
/// NEW-10 (T-010): a carga das personas do seed só por HTTP (EP-19, EP-06, EP-15, EP-07 e EP-16), a partir do admin criado
/// pela subida, com retomada por um arquivo de estado local. Senhas, e-mails e CNPJ são gerados dentro do teste; nenhum
/// UUID do seed é usado (os ids dos papéis, que vêm das migrações, são lidos do banco por nome).
/// </summary>
[Trait("Fase", "NEW10")]
[Collection("SharedContainers")]
public class CargaContasTesteTests
{
    private readonly TestcontainersFixture _fixture;
    private readonly TestSigningKey _signingKey = new("key-2026-01");

    public CargaContasTesteTests(TestcontainersFixture fixture)
    {
        _fixture = fixture;
    }

    // ---- A carga (o que o Postman da T-011 repete) ----

    /// <summary>Carga interrompida: um passo sem id no estado recebeu 409 (a API não tem rota de consulta).</summary>
    private sealed class CargaInterrompidaException(string message) : Exception(message);

    private sealed record Persona(string Key, string Email, string Name, string TenantKey, string Role, bool IsOwner, bool CanViewGroup, string Password);

    private sealed record Plano(
        string GroupName,
        (string Key, string LegalName, string Cnpj, string BranchType, string[] Scopes)[] Tenants,
        Persona[] Personas,
        IReadOnlyDictionary<string, string> RoleIds);

    // Estado local da carga: ids capturados (grupo, tenants, usuários) e marcas de passos concluídos. Fica fora do repositório.
    private sealed class Estado
    {
        public Dictionary<string, string> Ids { get; set; } = new();

        public static Estado Ler(string path) =>
            File.Exists(path) ? JsonSerializer.Deserialize<Estado>(File.ReadAllText(path)) ?? new Estado() : new Estado();

        public void Gravar(string path) => File.WriteAllText(path, JsonSerializer.Serialize(this));
    }

    private sealed class Carga(HttpClient admin, Plano plano, string statePath)
    {
        // Rotas realmente chamadas nesta rodada (a segunda rodada não deve chamar nenhuma).
        public List<string> Chamadas { get; } = [];

        private Estado _estado = Estado.Ler(statePath);

        public async Task ExecutarAsync()
        {
            // 1) grupo (EP-19)
            var groupId = await PassoAsync("group", "o grupo econômico",
                () => Post("/api/v1/economic-groups", new { name = plano.GroupName }), r => r.GetProperty("group_id").GetString()!);

            // 2) tenants (EP-06)
            foreach (var t in plano.Tenants)
            {
                await PassoAsync($"tenant:{t.Key}", $"o tenant '{t.Key}'",
                    () => Post("/api/v1/tenants", new
                    {
                        group_id = groupId,
                        cnpj = t.Cnpj,
                        legal_name = t.LegalName,
                        branch_type = t.BranchType,
                        geo_lat = -15.79,
                        geo_lng = -47.88,
                        scopes = t.Scopes
                    }), r => r.GetProperty("id").GetString()!);
            }

            // 3) usuários e vínculos (EP-15); o comprador também na filial (EP-07); 4) troca de senha (EP-16)
            foreach (var p in plano.Personas)
            {
                var tenantId = _estado.Ids[$"tenant:{p.TenantKey}"];
                string? temporary = null;
                var userId = await PassoAsync($"user:{p.Key}", $"o usuário '{p.Key}'",
                    () => Post($"/api/v1/tenants/{tenantId}/users", new
                    {
                        email = p.Email,
                        name = p.Name,
                        credential_mode = "TEMPORARY_PASSWORD",
                        role_ids = new[] { plano.RoleIds[p.Role] },
                        is_owner = p.IsOwner,
                        can_view_group = p.CanViewGroup
                    }),
                    r =>
                    {
                        temporary = r.GetProperty("temporary_password").GetString();
                        return r.GetProperty("user_id").GetString()!;
                    });

                if (p.Key == "comprador")
                {
                    var filialId = _estado.Ids["tenant:filial"];
                    await PassoAsync("link:comprador-filial", "o vínculo do comprador na filial",
                        () => Post($"/api/v1/tenants/{filialId}/members", new
                        {
                            user_id = userId,
                            is_owner = false,
                            can_view_group = true,
                            role_ids = new[] { plano.RoleIds["BUYER_OPERATOR"] }
                        }),
                        r => r.GetProperty("member_id").GetString()!);
                }

                if (!_estado.Ids.ContainsKey($"senha:{p.Key}"))
                {
                    // O usuário já existia no estado mas a troca não foi feita: reemite a temporária (EP-17) para continuar.
                    if (temporary is null)
                    {
                        var reissued = await Post($"/api/v1/tenants/{tenantId}/users/{userId}/temporary-password", new { });
                        temporary = (await ReadAsync(reissued)).GetProperty("temporary_password").GetString();
                    }

                    var change = await anonymousChange(p.Email, temporary!, p.Password);
                    Assert.True(change.IsSuccessStatusCode, $"troca de senha de {p.Key}: {(int)change.StatusCode}");
                    _estado.Ids[$"senha:{p.Key}"] = "trocada";
                    _estado.Gravar(statePath);
                }
            }
        }

        public Func<string, string, string, Task<HttpResponseMessage>> anonymousChange { get; set; } = null!;

        // Passo com id no estado é pulado (sem chamar a rota); sem id, chama, captura e grava. Um 409 sem id interrompe.
        private async Task<string> PassoAsync(string key, string description, Func<Task<HttpResponseMessage>> call, Func<JsonElement, string> capture)
        {
            if (_estado.Ids.TryGetValue(key, out var known))
            {
                return known;
            }

            var response = await call();
            if (response.StatusCode == HttpStatusCode.Conflict)
            {
                throw new CargaInterrompidaException(
                    $"409 ao criar {description}: já existe, mas o estado da carga não tem o id '{key}'. " +
                    "Não há rota de consulta de grupo, tenant ou usuário: preencha o id no arquivo de estado e rode de novo.");
            }

            Assert.True(response.StatusCode is HttpStatusCode.Created or HttpStatusCode.OK,
                $"{description}: {(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");
            var id = capture(await ReadAsync(response));
            _estado.Ids[key] = id;
            _estado.Gravar(statePath);
            return id;
        }

        private async Task<HttpResponseMessage> Post(string url, object body)
        {
            Chamadas.Add(url);
            return await admin.PostAsync(url, new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"));
        }

        private static async Task<JsonElement> ReadAsync(HttpResponseMessage response)
        {
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            return doc.RootElement.Clone();
        }
    }

    // ---- Montagem do cenário ----

    private sealed record Ambiente(WebApplicationFactory<Program> Factory, HttpClient Admin, string ConnectionString, Plano Plano, string StatePath);

    private static string Digits(Random random, int n) => string.Concat(Enumerable.Range(0, n).Select(_ => random.Next(10)));

    // CNPJ com dígitos verificadores válidos (módulo 11): raiz de 8 dígitos + filial 0001.
    private static string ValidCnpj(Random random)
    {
        var digits = (Digits(random, 8) + "0001").Select(c => c - '0').ToList();
        int[] w1 = [5, 4, 3, 2, 9, 8, 7, 6, 5, 4, 3, 2];
        int[] w2 = [6, 5, 4, 3, 2, 9, 8, 7, 6, 5, 4, 3, 2];
        int Check(List<int> d, int[] w)
        {
            var sum = d.Select((x, i) => x * w[i]).Sum() % 11;
            return sum < 2 ? 0 : 11 - sum;
        }

        digits.Add(Check(digits, w1));
        digits.Add(Check(digits, w2));
        return string.Concat(digits);
    }

    private static string NewPassword() => "Definitiva#" + Guid.NewGuid().ToString("N");

    private async Task<Ambiente> SetupAsync()
    {
        var master = _fixture.GetConnectionString();
        var name = $"identity_carga_{Guid.NewGuid():N}";
        await using (var c = new NpgsqlConnection(master))
        {
            await c.OpenAsync();
            await using var cmd = new NpgsqlCommand($"CREATE DATABASE \"{name}\"", c);
            await cmd.ExecuteNonQueryAsync();
        }

        var cs = new NpgsqlConnectionStringBuilder(master) { Database = name, Pooling = false }.ConnectionString;
        await SchemaMigrator.MigrateAsync(cs);

        // Os papéis vêm das migrações; os ids são lidos por nome (não há rota de consulta de papéis).
        var roleIds = new Dictionary<string, string>();
        foreach (var role in new[] { "GROUP_MANAGER", "SUPPLIER_SALES", "BUYER_OPERATOR", "CARRIER_DISPATCHER" })
        {
            await using var c = new NpgsqlConnection(cs);
            await c.OpenAsync();
            await using var cmd = new NpgsqlCommand("SELECT id::text FROM role WHERE name = @n", c);
            cmd.Parameters.AddWithValue("n", role);
            roleIds[role] = (string)(await cmd.ExecuteScalarAsync())!;
        }

        var suffix = Guid.NewGuid().ToString("N")[..10];
        var random = new Random();
        var adminEmail = $"primeiro.admin.{suffix}@exemplo.test";
        var adminPassword = NewPassword();

        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("DB_CONNECTION_STRING", cs);
            builder.UseSetting("REDIS_CONNECTION_STRING", _fixture.GetRedisConnectionString());
            builder.UseSetting("KAFKA_BOOTSTRAP_SERVERS", _fixture.GetKafkaBootstrapServers());
            builder.UseSetting(PlatformAdminBootstrapSettings.EmailVariable, adminEmail);
            builder.UseSetting(PlatformAdminBootstrapSettings.PasswordHashVariable, new PasswordHasher().HashPassword(adminPassword));
            builder.ConfigureTestServices(services => services.AddSingleton<ISigningKey>(_signingKey));
        });

        var anonymous = factory.CreateClient();
        var login = await anonymous.PostAsync("/api/v1/auth/login", Json(new { email = adminEmail, password = adminPassword }));
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        using var loginDoc = JsonDocument.Parse(await login.Content.ReadAsStringAsync());
        var admin = factory.CreateClient();
        admin.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", loginDoc.RootElement.GetProperty("access_token").GetString());

        Persona P(string key, string tenant, string role, bool owner, bool view) =>
            new(key, $"{key}.{suffix}@exemplo.test", $"Persona {key}", tenant, role, owner, view, NewPassword());

        var plano = new Plano(
            $"Grupo De Teste {suffix}",
            [
                ("matriz", $"Matriz De Teste {suffix}", ValidCnpj(random), "HQ", ["BUYER", "SUPPLIER", "TENANT_ADMIN"]),
                ("filial", $"Filial De Teste {suffix}", ValidCnpj(random), "BRANCH", ["BUYER"]),
                ("transportadora", $"Transportadora De Teste {suffix}", ValidCnpj(random), "HQ", ["CARRIER"])
            ],
            [
                P("administrador", "matriz", "GROUP_MANAGER", owner: true, view: true),
                P("fornecedor", "matriz", "SUPPLIER_SALES", owner: false, view: false),
                P("comprador", "matriz", "BUYER_OPERATOR", owner: false, view: true),
                P("transportador", "transportadora", "CARRIER_DISPATCHER", owner: false, view: false)
            ],
            roleIds);

        var statePath = Path.Combine(Path.GetTempPath(), $"carga-teste-{suffix}.json");
        return new Ambiente(factory, admin, cs, plano, statePath);
    }

    private static StringContent Json(object body) => new(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

    private Carga NewCarga(Ambiente env)
    {
        var anonymous = env.Factory.CreateClient();
        return new Carga(env.Admin, env.Plano, env.StatePath)
        {
            anonymousChange = (email, current, next) =>
                anonymous.PostAsync("/api/v1/auth/change-password", Json(new { email, current_password = current, new_password = next }))
        };
    }

    private static async Task<string> ScalarAsync(string cs, string sql)
    {
        await using var c = new NpgsqlConnection(cs);
        await c.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, c);
        return Convert.ToString(await cmd.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture) ?? "";
    }

    private static async Task<string> CountsAsync(string cs) =>
        await ScalarAsync(cs,
            "SELECT (SELECT count(*) FROM economic_group)||','||(SELECT count(*) FROM tenant)||','||(SELECT count(*) FROM tenant_scope)||','||" +
            "(SELECT count(*) FROM user_account)||','||(SELECT count(*) FROM tenant_member)||','||(SELECT count(*) FROM member_role)");

    private async Task AssertAllLoginAsync(Ambiente env)
    {
        var anonymous = env.Factory.CreateClient();
        foreach (var p in env.Plano.Personas)
        {
            var response = await anonymous.PostAsync("/api/v1/auth/login", Json(new { email = p.Email, password = p.Password }));
            Assert.True(response.StatusCode == HttpStatusCode.OK, $"login de {p.Key}: {(int)response.StatusCode}");
        }
    }

    // grupo, tenants, escopos (3+1+1), usuários (admin do bootstrap + 4), vínculos (4 + comprador na filial), papéis (idem)
    private const string ExpectedCounts = "1,3,5,5,5,5";

    [Fact(Timeout = 300000)]
    public async Task AC_007_2_CargaEmBaseNova_CriaTodasAsPersonasELoginFunciona()
    {
        var env = await SetupAsync();
        await using var factory = env.Factory;
        try
        {
            await NewCarga(env).ExecutarAsync();

            Assert.Equal(ExpectedCounts, await CountsAsync(env.ConnectionString));
            await AssertAllLoginAsync(env);

            // Os papéis certos nos vínculos certos: o comprador está na matriz e na filial.
            Assert.Equal("2", await ScalarAsync(env.ConnectionString,
                $"SELECT count(*) FROM tenant_member m JOIN user_account u ON u.id = m.user_id WHERE u.email = '{env.Plano.Personas[2].Email}'"));
            Assert.Equal("5", await ScalarAsync(env.ConnectionString,
                "SELECT count(*) FROM tenant_scope WHERE is_active"));
        }
        finally
        {
            File.Delete(env.StatePath);
        }
    }

    [Fact(Timeout = 300000)]
    public async Task AC_007_3_CargaRepetida_RetomaPeloEstadoGuardadoSemDuplicar()
    {
        var env = await SetupAsync();
        await using var factory = env.Factory;
        try
        {
            await NewCarga(env).ExecutarAsync();
            var before = await CountsAsync(env.ConnectionString);
            Assert.Equal(ExpectedCounts, before);
            Assert.True(File.Exists(env.StatePath));

            // Segunda rodada: objeto novo, sem a memória da primeira; só lê o arquivo de estado.
            var second = NewCarga(env);
            await second.ExecutarAsync();

            Assert.Empty(second.Chamadas); // cada passo com id no estado foi pulado, sem chamar a rota
            Assert.Equal(before, await CountsAsync(env.ConnectionString));
            await AssertAllLoginAsync(env); // as senhas definitivas continuam valendo
        }
        finally
        {
            File.Delete(env.StatePath);
        }
    }

    [Fact(Timeout = 300000)]
    public async Task AC_007_3b_CargaSemEstado_409InterrompeComMensagemSemDuplicar()
    {
        var env = await SetupAsync();
        await using var factory = env.Factory;
        try
        {
            await NewCarga(env).ExecutarAsync();
            var before = await CountsAsync(env.ConnectionString);

            // Estado perdido: o 409 do grupo interrompe a carga e diz qual id falta.
            File.Delete(env.StatePath);
            var withoutState = NewCarga(env);
            var ex = await Assert.ThrowsAsync<CargaInterrompidaException>(() => withoutState.ExecutarAsync());

            Assert.Contains("409", ex.Message);
            Assert.Contains("'group'", ex.Message);
            Assert.Contains("grupo", ex.Message);
            Assert.Contains("estado", ex.Message);
            Assert.Equal(["/api/v1/economic-groups"], withoutState.Chamadas); // parou no primeiro 409
            Assert.Equal(before, await CountsAsync(env.ConnectionString)); // nada duplicado

            // Estado parcial (só o grupo): o próximo passo sem id (o primeiro tenant) dá 409 e a mensagem diz qual id falta.
            var partial = new Estado();
            partial.Ids["group"] = await ScalarAsync(env.ConnectionString, "SELECT id::text FROM economic_group");
            partial.Gravar(env.StatePath);
            var withPartialState = NewCarga(env);
            var tenantEx = await Assert.ThrowsAsync<CargaInterrompidaException>(() => withPartialState.ExecutarAsync());
            Assert.Contains("'tenant:matriz'", tenantEx.Message);
            Assert.Equal(before, await CountsAsync(env.ConnectionString));
        }
        finally
        {
            File.Delete(env.StatePath);
        }
    }

    [Fact(Timeout = 300000)]
    public async Task AC_007_4_CadaTenantCriado_GravaEv01ComContextJws()
    {
        var env = await SetupAsync();
        await using var factory = env.Factory;
        try
        {
            await NewCarga(env).ExecutarAsync();

            var tenantIds = new List<string>();
            await using (var c = new NpgsqlConnection(env.ConnectionString))
            {
                await c.OpenAsync();
                await using var cmd = new NpgsqlCommand("SELECT id::text FROM tenant", c);
                await using var reader = await cmd.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                {
                    tenantIds.Add(reader.GetString(0));
                }
            }

            Assert.Equal(3, tenantIds.Count);
            Assert.Equal("3", await ScalarAsync(env.ConnectionString, "SELECT count(*) FROM outbox_message WHERE topic = 'empresa_cadastrada'"));

            var handler = new JsonWebTokenHandler();
            var parameters = new TokenValidationParameters
            {
                ValidateIssuer = false,
                ValidateAudience = false,
                ValidateLifetime = false, // o exp é de 5 minutos a partir da gravação; a assinatura é o que se confere
                IssuerSigningKey = _signingKey.SigningKey,
                ValidAlgorithms = [SecurityAlgorithms.RsaSha256]
            };

            foreach (var tenantId in tenantIds)
            {
                var headersJson = await ScalarAsync(env.ConnectionString,
                    $"SELECT headers FROM outbox_message WHERE topic = 'empresa_cadastrada' AND partition_key = '{tenantId}'");
                Assert.NotEmpty(headersJson);
                var headers = JsonSerializer.Deserialize<Dictionary<string, string>>(headersJson)!;
                var result = await handler.ValidateTokenAsync(headers["context_jws"], parameters);
                Assert.True(result.IsValid, $"context_jws do tenant {tenantId} inválido: {result.Exception?.Message}");
                Assert.Equal(tenantId, headers["tenant_id"]);
            }
        }
        finally
        {
            File.Delete(env.StatePath);
        }
    }
}
