using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using IdentityService.Modules.M00Transversal.Auth;
using IdentityService.Modules.M01Login;
using IdentityService.Modules.M01Login.PasswordReset;
using IdentityService.Modules.M01Login.UserCodes;
using IdentityService.Modules.M07Chaves;
using IdentityService.Modules.M07Chaves.Interface;
using IdentityService.Modules.M11Esquema.Persistence.Enums;
using IdentityService.Modules.M14Eventos;
using IdentityService.Tests.Fixtures;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using StackExchange.Redis;
using Xunit;

namespace IdentityService.Tests;

/// <summary>Gestão de usuários, T-027: C7 (códigos no Redis) e EP-33 (<c>PATCH /api/v1/users/{user_id}</c>), REQ-007.</summary>
[Trait("Fase", "GestaoUsuarios")]
[Collection("SharedContainers")]
public class M01EditarNomeTests
{
    private readonly TestcontainersFixture _fixture;
    private readonly TestSigningKey _signingKey = new("key-2026-01");
    private static readonly string Hash = new PasswordHasher().HashPassword("Senha#Teste-" + Guid.NewGuid().ToString("N")[..12]);

    public M01EditarNomeTests(TestcontainersFixture fixture)
    {
        _fixture = fixture;
    }

    private WebApplicationFactory<Program> Criar() =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("DB_CONNECTION_STRING", _fixture.GetConnectionString());
            builder.UseSetting("REDIS_CONNECTION_STRING", _fixture.GetRedisConnectionString());
            builder.UseSetting("KAFKA_BOOTSTRAP_SERVERS", _fixture.GetKafkaBootstrapServers());
            builder.UseSetting(UsuarioEventSettings.EnabledVariable, "true");
            builder.ConfigureTestServices(s => s.AddSingleton<ISigningKey>(_signingKey));
        });

    private async Task<Guid> SeedAsync(string status = "ACTIVE", string platformRole = "NONE", string name = "Nome Antigo Teste")
    {
        var id = Guid.NewGuid();
        await using var c = new NpgsqlConnection(_fixture.GetConnectionString());
        await c.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            "INSERT INTO user_account (id, email, password_hash, name, status, platform_role, failed_login_attempts, " +
            "must_change_password, deleted_at, status_before_delete, created_at, updated_at) " +
            "VALUES (@id, @e, @h, @n, @s, @r, 0, false, CASE WHEN @s = 'DELETED' THEN now() END, CASE WHEN @s = 'DELETED' THEN 'ACTIVE' END, now(), now())", c);
        cmd.Parameters.AddWithValue("id", id);
        cmd.Parameters.AddWithValue("e", $"nome.{id:N}@example.test");
        cmd.Parameters.AddWithValue("h", Hash);
        cmd.Parameters.AddWithValue("n", name);
        cmd.Parameters.AddWithValue("s", status);
        cmd.Parameters.AddWithValue("r", platformRole);
        await cmd.ExecuteNonQueryAsync();
        return id;
    }

    private string Token(Guid userId, PlatformRole role = PlatformRole.NONE, ActorClaim? act = null)
    {
        var issuer = new TokenIssuer(_signingKey, TimeProvider.System, new ConfigurationBuilder().Build());
        return issuer.Issue(new AccessTokenClaims(
            Sub: userId,
            FamilyId: act == null ? Guid.NewGuid() : null,
            PlatformRole: role,
            ViewMode: ViewMode.NONE,
            GroupId: null,
            TenantId: null,
            AllowedTenants: [],
            ActiveScope: null,
            Roles: [],
            Permissions: [],
            Act: act)).AccessToken;
    }

    private static Task<HttpResponseMessage> Patch(HttpClient client, string bearer, Guid target, string json)
    {
        var req = new HttpRequestMessage(HttpMethod.Patch, $"/api/v1/users/{target:D}")
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        return client.SendAsync(req);
    }

    private static async Task Is(HttpResponseMessage r, HttpStatusCode status, string? code = null)
    {
        var body = await r.Content.ReadAsStringAsync();
        Assert.True(r.StatusCode == status, $"esperado {(int)status}, veio {(int)r.StatusCode}: {body}");
        if (code != null)
        {
            using var doc = JsonDocument.Parse(body);
            Assert.Equal(code, doc.RootElement.GetProperty("code").GetString());
        }
    }

    private async Task<string> NameAsync(Guid id)
    {
        await using var c = new NpgsqlConnection(_fixture.GetConnectionString());
        await c.OpenAsync();
        await using var cmd = new NpgsqlCommand("SELECT name FROM user_account WHERE id = @id", c);
        cmd.Parameters.AddWithValue("id", id);
        return (string)(await cmd.ExecuteScalarAsync())!;
    }

    private async Task<List<string>> RowsAsync(string sql, Guid id)
    {
        var rows = new List<string>();
        await using var c = new NpgsqlConnection(_fixture.GetConnectionString());
        await c.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, c);
        cmd.Parameters.AddWithValue("id", id);
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync())
        {
            rows.Add(r.GetString(0));
        }

        return rows;
    }

    private Task<List<string>> AuditAsync(Guid id) =>
        RowsAsync("SELECT metadata::text FROM auth_audit_log WHERE user_id = @id AND event_type::text = 'USER_UPDATED'", id);

    private Task<List<string>> EventsAsync(Guid id) =>
        RowsAsync("SELECT payload::text FROM outbox_message WHERE topic = 'usuario_atualizado' AND partition_key = @id::text", id);

    // AC-007.10: auditoria com valores anterior e novo, EV-07 PROFILE_UPDATED sem dado pessoal; o PLATFORM_ADMIN também edita.
    [Fact(Timeout = 120000)]
    public async Task AC_007_1_TitularEPlatformAdmin_AtualizamNome_AuditamEPublicamEvento()
    {
        var titular = await SeedAsync();
        var admin = await SeedAsync(platformRole: "PLATFORM_ADMIN");
        await using var factory = Criar();
        var client = factory.CreateClient();

        var resp = await Patch(client, Token(titular), titular, """{"name":"  Nome Novo Teste  "}""");
        await Is(resp, HttpStatusCode.OK);
        using (var body = JsonDocument.Parse(await resp.Content.ReadAsStringAsync()))
        {
            var root = body.RootElement;
            Assert.Equal(titular.ToString("D"), root.GetProperty("user_id").GetString());
            Assert.Equal($"nome.{titular:N}@example.test", root.GetProperty("email").GetString());
            Assert.Equal("Nome Novo Teste", root.GetProperty("name").GetString());
            Assert.Equal("ACTIVE", root.GetProperty("status").GetString());
            Assert.True(root.TryGetProperty("updated_at", out _));
            Assert.Equal(5, root.EnumerateObject().Count());
        }

        Assert.Equal("Nome Novo Teste", await NameAsync(titular));
        var audit = Assert.Single(await AuditAsync(titular));
        using (var meta = JsonDocument.Parse(audit))
        {
            Assert.Equal("name", meta.RootElement.GetProperty("field").GetString());
            Assert.Equal("Nome Antigo Teste", meta.RootElement.GetProperty("old_name").GetString());
            Assert.Equal("Nome Novo Teste", meta.RootElement.GetProperty("new_name").GetString());
        }

        var evento = Assert.Single(await EventsAsync(titular));
        Assert.Contains("\"PROFILE_UPDATED\"", evento);
        Assert.DoesNotContain("Nome Novo Teste", evento);

        // Mesmo nome → 200 sem nova auditoria nem evento.
        await Is(await Patch(client, Token(titular), titular, """{"name":"Nome Novo Teste"}"""), HttpStatusCode.OK);
        Assert.Single(await AuditAsync(titular));
        Assert.Single(await EventsAsync(titular));

        await Is(await Patch(client, Token(admin, PlatformRole.PLATFORM_ADMIN), titular, """{"name":"Nome Pelo Admin"}"""), HttpStatusCode.OK);
        Assert.Equal("Nome Pelo Admin", await NameAsync(titular));
        Assert.Equal(2, (await AuditAsync(titular)).Count);
    }

    [Fact(Timeout = 120000)]
    public async Task AC_007_2_NomeInvalidoOuCorpoForaDoContrato_400SemGravar()
    {
        var titular = await SeedAsync();
        await using var factory = Criar();
        var client = factory.CreateClient();
        var token = Token(titular);

        string[] corpos =
        [
            "",
            "{}",
            """{"name":""}""",
            """{"name":"   "}""",
            """{"name":" A "}""",
            $$"""{"name":"{{new string('a', 161)}}"}""",
            """{"name":123}""",
            """{"name":null}""",
            """{"email":"outro@example.test"}""",
            """{"name":"Nome Valido","email":"outro@example.test"}""",
            """{"name":"Nome Valido","name":"Outro Nome"}""",
            """["Nome Valido"]""",
            "{"
        ];
        foreach (var corpo in corpos)
        {
            await Is(await Patch(client, token, titular, corpo), HttpStatusCode.BadRequest, "ERR-VAL-001");
        }

        Assert.Equal("Nome Antigo Teste", await NameAsync(titular));
        Assert.Empty(await AuditAsync(titular));

        // Limites aceitos: 2 e 160 caracteres.
        await Is(await Patch(client, token, titular, """{"name":"Ab"}"""), HttpStatusCode.OK);
        await Is(await Patch(client, token, titular, $$"""{"name":"{{new string('b', 160)}}"}"""), HttpStatusCode.OK);
    }

    // AC-007.12: token com act → 403 mesmo sendo o titular. Conta excluída → 404.
    [Fact(Timeout = 120000)]
    public async Task AC_007_11_TerceiroSemPapelOuAct_403_ContaExcluida_404()
    {
        var titular = await SeedAsync();
        var terceiro = await SeedAsync();
        var admin = await SeedAsync(platformRole: "PLATFORM_ADMIN");
        var excluida = await SeedAsync(status: "DELETED");
        await using var factory = Criar();
        var client = factory.CreateClient();

        await Is(await Patch(client, Token(terceiro), titular, """{"name":"Nome Do Terceiro"}"""), HttpStatusCode.Forbidden, "ERR-CTX-007");
        var act = new ActorClaim(admin, "TCK-123");
        await Is(await Patch(client, Token(titular, act: act), titular, """{"name":"Nome Com Act"}"""), HttpStatusCode.Forbidden, "ERR-CTX-007");
        Assert.Equal("Nome Antigo Teste", await NameAsync(titular));
        Assert.Empty(await AuditAsync(titular));

        await Is(await Patch(client, Token(admin, PlatformRole.PLATFORM_ADMIN), excluida, """{"name":"Nome Novo"}"""), HttpStatusCode.NotFound, "ERR-CTX-008");
        await Is(await Patch(client, Token(admin, PlatformRole.PLATFORM_ADMIN), Guid.NewGuid(), """{"name":"Nome Novo"}"""), HttpStatusCode.NotFound, "ERR-CTX-008");
    }

    [Fact(Timeout = 120000)]
    public async Task C7_Armazenamento_SoHashNoRedis_TtlETentativasPorFamilia()
    {
        var redis = await ConnectionMultiplexer.ConnectAsync(_fixture.GetRedisConnectionString());
        var store = new RedisUserCodeStore(redis);
        var codes = new UserCodes(new PasswordHasher());
        var db = redis.GetDatabase();
        var userId = Guid.NewGuid();
        var code = PasswordResetCode.Generate();
        var novoEmail = $"a|b.{Guid.NewGuid():N}@example.test";

        var stored = codes.Protect(code, novoEmail);
        await store.StoreAsync(UserCodeFamily.EmailChange, userId, stored, TimeSpan.FromMinutes(30));

        var raw = (string)(await db.StringGetAsync($"email-change:code:{userId:D}"))!;
        Assert.DoesNotContain(code, raw);
        var lido = (await store.ReadAsync(UserCodeFamily.EmailChange, userId))!;
        Assert.Equal(novoEmail, lido.Payload);
        Assert.True(codes.Matches(lido, code));
        Assert.False(codes.Matches(lido, PasswordResetCode.Generate()));
        var ttl = await db.KeyTimeToLiveAsync($"email-change:code:{userId:D}");
        Assert.InRange(ttl!.Value, TimeSpan.FromMinutes(29), TimeSpan.FromMinutes(30));
        Assert.NotNull(await db.KeyTimeToLiveAsync($"email-change:attempts:{userId:D}"));

        // Família de convite separada; tentativas acima do máximo apagam o código; consumo é de uso único.
        Assert.Null(await store.ReadAsync(UserCodeFamily.Invite, userId));
        await store.StoreAsync(UserCodeFamily.Invite, userId, codes.Protect(code, "fp"), TimeSpan.FromHours(72));
        Assert.Equal((PasswordResetAttempt.Allowed, 1), await store.RegisterAttemptAsync(UserCodeFamily.Invite, userId, 1));
        Assert.Equal(PasswordResetAttempt.Exceeded, (await store.RegisterAttemptAsync(UserCodeFamily.Invite, userId, 1)).Result);
        Assert.Null(await store.ReadAsync(UserCodeFamily.Invite, userId));
        Assert.True(await store.ConsumeAsync(UserCodeFamily.EmailChange, userId, lido));
        Assert.False(await store.ConsumeAsync(UserCodeFamily.EmailChange, userId, lido));

        // Contador de pedidos com janela.
        Assert.Equal(1, await store.RegisterRequestAsync(UserCodeFamily.EmailChange, userId, TimeSpan.FromHours(1)));
        Assert.Equal(2, await store.RegisterRequestAsync(UserCodeFamily.EmailChange, userId, TimeSpan.FromHours(1)));
        Assert.NotNull(await db.KeyTimeToLiveAsync($"email-change:limit:{userId:D}"));

        // As chaves batem com as que a exclusão apaga.
        var pendentes = RedisUserPendingCodes.Keys(userId).Select(k => k.ToString()).ToHashSet();
        foreach (var family in new[] { UserCodeFamily.Invite, UserCodeFamily.EmailChange })
        {
            Assert.Contains(family.CodeKey(userId), pendentes);
            Assert.Contains(family.AttemptsKey(userId), pendentes);
        }

        Assert.Contains(UserCodeFamily.EmailChange.LimitKey(userId), pendentes);
    }

    [Fact]
    public void C7_Ttls_PadraoFaixaEInvalido()
    {
        static IConfiguration Config(string? invite, string? email) => new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { [UserCodeTtls.InviteVariable] = invite, [UserCodeTtls.EmailChangeVariable] = email }
                .Where(p => p.Value != null)).Build();

        Assert.Equal(new UserCodeTtls(TimeSpan.FromHours(72), TimeSpan.FromMinutes(30)), UserCodeTtls.Resolve(Config(null, null)));
        Assert.Equal(new UserCodeTtls(TimeSpan.FromHours(1), TimeSpan.FromMinutes(120)), UserCodeTtls.Resolve(Config("1", "120")));
        Assert.Equal(new UserCodeTtls(TimeSpan.FromHours(168), TimeSpan.FromMinutes(5)), UserCodeTtls.Resolve(Config("168", "5")));
        foreach (var (invite, email) in new (string?, string?)[] { ("0", null), ("169", null), ("abc", null), (null, "4"), (null, "121"), (null, "-5") })
        {
            Assert.Throws<InvalidOperationException>(() => UserCodeTtls.Resolve(Config(invite, email)));
        }
    }
}
