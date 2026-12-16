using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using IdentityService.Modules.M00Transversal.Auth;
using IdentityService.Modules.M01Login;
using IdentityService.Modules.M01Login.PasswordReset;
using IdentityService.Modules.M01Login.PasswordReset.Mail;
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

/// <summary>Gestão de usuários, T-029: EP-35 (<c>POST /api/v1/users/{user_id}/email-change/confirm</c>), REQ-007.</summary>
[Trait("Fase", "GestaoUsuarios")]
[Collection("SharedContainers")]
public class M01ConfirmarTrocaEmailTests
{
    private const string MensagemCodigo = "Código inválido ou expirado";

    private readonly TestcontainersFixture _fixture;
    private readonly TestSigningKey _signingKey = new("key-2026-01");
    private static readonly string Hash = new PasswordHasher().HashPassword("Senha#Teste-" + Guid.NewGuid().ToString("N")[..12]);

    public M01ConfirmarTrocaEmailTests(TestcontainersFixture fixture)
    {
        _fixture = fixture;
    }

    /// <summary>Dublê do envio: nenhum e-mail real sai; guarda códigos e avisos.</summary>
    private sealed class FakeMail : ITransactionalMail
    {
        public bool SendingEnabled => true;
        public bool NoticeAccepted { get; set; } = true;
        public ConcurrentQueue<(string Email, string Code)> Codes { get; } = new();
        public ConcurrentQueue<(string Email, DateTimeOffset ChangedAt)> Notices { get; } = new();

        public void EnqueueCodeOrFail(MailMessageKind kind, string email, string formattedCode, TimeSpan validity) =>
            Codes.Enqueue((email, formattedCode));

        public bool TryEnqueueEmailChangedNotice(string oldEmail, DateTimeOffset changedAt)
        {
            Notices.Enqueue((oldEmail, changedAt));
            return NoticeAccepted;
        }
    }

    private WebApplicationFactory<Program> Criar(FakeMail mail) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("DB_CONNECTION_STRING", _fixture.GetConnectionString());
            builder.UseSetting("REDIS_CONNECTION_STRING", _fixture.GetRedisConnectionString());
            builder.UseSetting("KAFKA_BOOTSTRAP_SERVERS", _fixture.GetKafkaBootstrapServers());
            builder.UseSetting(UsuarioEventSettings.EnabledVariable, "true");
            builder.ConfigureTestServices(s =>
            {
                s.AddSingleton<ISigningKey>(_signingKey);
                s.AddSingleton<ITransactionalMail>(mail);
            });
        });

    private static string NovoEmail() => $"novo.{Guid.NewGuid():N}@example.test";

    private async Task<(Guid Id, string Email)> SeedAsync(string platformRole = "NONE", string? email = null)
    {
        var id = Guid.NewGuid();
        email ??= $"conf.{id:N}@example.test";
        await using var c = new NpgsqlConnection(_fixture.GetConnectionString());
        await c.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            "INSERT INTO user_account (id, email, password_hash, name, status, platform_role, failed_login_attempts, " +
            "must_change_password, created_at, updated_at) VALUES (@id, @e, @h, 'Conta Teste', 'ACTIVE', @r, 0, false, now(), now())", c);
        cmd.Parameters.AddWithValue("id", id);
        cmd.Parameters.AddWithValue("e", email);
        cmd.Parameters.AddWithValue("h", Hash);
        cmd.Parameters.AddWithValue("r", platformRole);
        await cmd.ExecuteNonQueryAsync();
        return (id, email);
    }

    /// <summary>Sessão (família de refresh) do usuário: sem tenant ou presa a um tenant novo, num grupo novo.</summary>
    private async Task SeedRefreshAsync(Guid userId, bool comTenant)
    {
        var groupId = Guid.NewGuid();
        var tenantId = Guid.NewGuid();
        await using var c = new NpgsqlConnection(_fixture.GetConnectionString());
        await c.OpenAsync();
        var sql = comTenant
            ? $"INSERT INTO economic_group (id, name, status, created_at, updated_at) VALUES ('{groupId}', 'Grupo Teste', 'ACTIVE', now(), now());" +
              "INSERT INTO tenant (id, group_id, cnpj, legal_name, branch_type, geo_lat, geo_lng, status, created_at, updated_at) " +
              $"VALUES ('{tenantId}', '{groupId}', '{Random.Shared.NextInt64(10_000_000_000_000, 99_999_999_999_999)}', 'Empresa Teste', 'HQ', 0, 0, 'ACTIVE', now(), now());" +
              "INSERT INTO refresh_token (id, family_id, user_id, token_hash, status, view_mode, group_id, active_tenant_id, active_scope, allowed_tenants, expires_at, created_at) " +
              $"VALUES ('{Guid.NewGuid()}', '{Guid.NewGuid()}', '{userId}', '{Guid.NewGuid():N}{Guid.NewGuid():N}', 'ACTIVE', 'SINGLE', '{groupId}', '{tenantId}', 'BUYER', ARRAY['{tenantId}']::uuid[], now() + interval '1 day', now());"
            : "INSERT INTO refresh_token (id, family_id, user_id, token_hash, status, view_mode, allowed_tenants, expires_at, created_at) " +
              $"VALUES ('{Guid.NewGuid()}', '{Guid.NewGuid()}', '{userId}', '{Guid.NewGuid():N}{Guid.NewGuid():N}', 'ACTIVE', 'NONE', '{{}}', now() + interval '1 day', now());";
        await using var cmd = new NpgsqlCommand(sql, c);
        await cmd.ExecuteNonQueryAsync();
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
            rows.Add(r.GetValue(0).ToString()!);
        }

        return rows;
    }

    private async Task<string> EmailAsync(Guid id) => Assert.Single(await RowsAsync("SELECT email FROM user_account WHERE id = @id", id));

    private Task<List<string>> AuditAsync(Guid id) =>
        RowsAsync("SELECT metadata::text FROM auth_audit_log WHERE user_id = @id AND event_type::text = 'USER_UPDATED'", id);

    private Task<List<string>> EventsAsync(Guid id) =>
        RowsAsync("SELECT payload::text FROM outbox_message WHERE topic = 'usuario_atualizado' AND partition_key = @id::text", id);

    private Task<List<string>> ActiveRefreshAsync(Guid id) =>
        RowsAsync("SELECT id::text FROM refresh_token WHERE user_id = @id AND status::text = 'ACTIVE'", id);

    private async Task<IDatabase> RedisAsync() =>
        (await ConnectionMultiplexer.ConnectAsync(_fixture.GetRedisConnectionString())).GetDatabase();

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

    private static Task<HttpResponseMessage> Post(HttpClient client, string bearer, string path, string json)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        return client.SendAsync(req);
    }

    private static Task<HttpResponseMessage> Confirmar(HttpClient client, string bearer, Guid target, string code) =>
        Post(client, bearer, $"/api/v1/users/{target:D}/email-change/confirm", JsonSerializer.Serialize(new { code }));

    /// <summary>Pede a troca pelo EP-34 e devolve o código que o dublê recebeu para o novo endereço.</summary>
    private async Task<string> PedirAsync(HttpClient client, FakeMail mail, Guid userId, string newEmail)
    {
        await Is(await Post(client, Token(userId), $"/api/v1/users/{userId:D}/email-change",
            JsonSerializer.Serialize(new { new_email = newEmail })), HttpStatusCode.Accepted);
        var last = mail.Codes.Last();
        Assert.Equal(newEmail, last.Email);
        return last.Code;
    }

    private static async Task<string> Is(HttpResponseMessage r, HttpStatusCode status, string? code = null, string? detail = null)
    {
        var body = await r.Content.ReadAsStringAsync();
        Assert.True(r.StatusCode == status, $"esperado {(int)status}, veio {(int)r.StatusCode}: {body}");
        if (code != null || detail != null)
        {
            using var doc = JsonDocument.Parse(body);
            if (code != null)
            {
                Assert.Equal(code, doc.RootElement.GetProperty("code").GetString());
            }

            if (detail != null)
            {
                Assert.Equal(detail, doc.RootElement.GetProperty("detail").GetString());
            }
        }

        return body;
    }

    // AC-007.4: código certo troca o e-mail, apaga o código, audita {field, old_email, new_email} e publica PROFILE_UPDATED
    // sem dado pessoal; corpo fora do contrato → 400; PLATFORM_ADMIN e act → 403 (só o titular confirma).
    [Fact(Timeout = 120000)]
    public async Task AC_007_4_CodigoCorreto_TrocaEmail_AuditaEPublica_SoOTitular()
    {
        var titular = await SeedAsync();
        var admin = await SeedAsync(platformRole: "PLATFORM_ADMIN");
        var mail = new FakeMail();
        await using var factory = Criar(mail);
        var client = factory.CreateClient();
        var novo = NovoEmail();
        var code = await PedirAsync(client, mail, titular.Id, novo);

        await Is(await Post(client, Token(titular.Id), $"/api/v1/users/{titular.Id:D}/email-change/confirm", """{"code":"x","y":1}"""),
            HttpStatusCode.BadRequest, "ERR-VAL-001");
        await Is(await Confirmar(client, Token(admin.Id, PlatformRole.PLATFORM_ADMIN), titular.Id, code), HttpStatusCode.Forbidden, "ERR-CTX-007");
        await Is(await Confirmar(client, Token(titular.Id, act: new ActorClaim(admin.Id, "TCK-123")), titular.Id, code),
            HttpStatusCode.Forbidden, "ERR-CTX-007");

        var body = await Is(await Confirmar(client, Token(titular.Id), titular.Id, code.ToLowerInvariant()), HttpStatusCode.OK);
        using (var doc = JsonDocument.Parse(body))
        {
            Assert.Equal(titular.Id.ToString("D"), doc.RootElement.GetProperty("user_id").GetString());
            Assert.Equal(novo, doc.RootElement.GetProperty("email").GetString());
            Assert.True(doc.RootElement.TryGetProperty("updated_at", out _));
        }

        Assert.Equal(novo, await EmailAsync(titular.Id));
        Assert.False(await (await RedisAsync()).KeyExistsAsync(UserCodeFamily.EmailChange.CodeKey(titular.Id)), "o código é de uso único");

        using (var meta = JsonDocument.Parse(Assert.Single(await AuditAsync(titular.Id))))
        {
            Assert.Equal("email", meta.RootElement.GetProperty("field").GetString());
            Assert.Equal(titular.Email, meta.RootElement.GetProperty("old_email").GetString());
            Assert.Equal(novo, meta.RootElement.GetProperty("new_email").GetString());
        }

        var evento = Assert.Single(await EventsAsync(titular.Id));
        Assert.Contains("\"PROFILE_UPDATED\"", evento);
        Assert.DoesNotContain("@", evento);
    }

    // AC-007.5: errado, sem pedido, vencido, esgotado (5 tentativas) → 400 com a mesma mensagem; e-mail tomado nesse
    // meio-tempo → 409. Em todos, o e-mail continua o antigo, sem auditoria nem evento.
    [Fact(Timeout = 120000)]
    public async Task AC_007_5_CodigoErradoVencidoEsgotadoOuInexistente_400_EmailTomado409_EmailIntacto()
    {
        var esgotado = await SeedAsync();
        var vencido = await SeedAsync();
        var semPedido = await SeedAsync();
        var corrida = await SeedAsync();
        var mail = new FakeMail();
        await using var factory = Criar(mail);
        var client = factory.CreateClient();
        var redis = await RedisAsync();

        await Is(await Confirmar(client, Token(semPedido.Id), semPedido.Id, "ABCD-2345"), HttpStatusCode.BadRequest, "ERR-VAL-001", MensagemCodigo);

        // Errado 5 vezes: a última apaga o código, e o certo já não vale.
        var code = await PedirAsync(client, mail, esgotado.Id, NovoEmail());
        for (var i = 0; i < ConfirmEmailChangeEndpoint.MaxAttempts; i++)
        {
            await Is(await Confirmar(client, Token(esgotado.Id), esgotado.Id, i == 0 ? "nada" : "ZZZZ-ZZZZ"), HttpStatusCode.BadRequest, "ERR-VAL-001", MensagemCodigo);
        }

        await Is(await Confirmar(client, Token(esgotado.Id), esgotado.Id, code), HttpStatusCode.BadRequest, "ERR-VAL-001", MensagemCodigo);

        // Vencido: o TTL do Redis acaba (o mesmo efeito de passar os 30 minutos).
        var codeVencido = await PedirAsync(client, mail, vencido.Id, NovoEmail());
        Assert.True(await redis.KeyExpireAsync(UserCodeFamily.EmailChange.CodeKey(vencido.Id), TimeSpan.FromMilliseconds(1)));
        await Task.Delay(50);
        await Is(await Confirmar(client, Token(vencido.Id), vencido.Id, codeVencido), HttpStatusCode.BadRequest, "ERR-VAL-001", MensagemCodigo);

        // Outra conta passa a usar o novo e-mail entre o pedido e a confirmação.
        var alvo = NovoEmail();
        var codeCorrida = await PedirAsync(client, mail, corrida.Id, alvo);
        await SeedAsync(email: alvo);
        await Is(await Confirmar(client, Token(corrida.Id), corrida.Id, codeCorrida), HttpStatusCode.Conflict, "ERR-CTX-005");

        foreach (var conta in new[] { esgotado, vencido, semPedido, corrida })
        {
            Assert.Equal(conta.Email, await EmailAsync(conta.Id));
            Assert.Empty(await AuditAsync(conta.Id));
            Assert.Empty(await EventsAsync(conta.Id));
        }

        Assert.Empty(mail.Notices);
    }

    // AC-007.8: a troca revoga as sessões em todos os tenants e grava denylist:user (o access token antigo deixa de valer).
    [Fact(Timeout = 120000)]
    public async Task AC_007_8_TrocaDeEmail_EncerraSessoesEmTodosOsTenants()
    {
        var titular = await SeedAsync();
        await SeedRefreshAsync(titular.Id, comTenant: true);
        await SeedRefreshAsync(titular.Id, comTenant: true);
        await SeedRefreshAsync(titular.Id, comTenant: false);
        Assert.Equal(3, (await ActiveRefreshAsync(titular.Id)).Count);

        var mail = new FakeMail();
        await using var factory = Criar(mail);
        var client = factory.CreateClient();
        var code = await PedirAsync(client, mail, titular.Id, NovoEmail());
        var access = Token(titular.Id);

        await Is(await Confirmar(client, access, titular.Id, code), HttpStatusCode.OK);

        Assert.Empty(await ActiveRefreshAsync(titular.Id));
        Assert.True(await (await RedisAsync()).KeyExistsAsync($"denylist:user:{titular.Id:D}"));
        var me = new HttpRequestMessage(HttpMethod.Get, "/api/v1/auth/me");
        me.Headers.Authorization = new AuthenticationHeaderValue("Bearer", access);
        await Is(await client.SendAsync(me), HttpStatusCode.Forbidden, "ERR-AUTH-004");
    }

    // AC-007.9: depois da troca, aviso ao endereço ANTIGO; se o aviso não entra na fila, a troca continua valendo.
    [Fact(Timeout = 120000)]
    public async Task AC_007_9_TrocaDeEmail_AvisaEnderecoAntigo_MelhorEsforco()
    {
        var titular = await SeedAsync();
        var outro = await SeedAsync();
        var mail = new FakeMail();
        await using var factory = Criar(mail);
        var client = factory.CreateClient();

        var novo = NovoEmail();
        await Is(await Confirmar(client, Token(titular.Id), titular.Id, await PedirAsync(client, mail, titular.Id, novo)), HttpStatusCode.OK);
        var (email, changedAt) = Assert.Single(mail.Notices);
        Assert.Equal(titular.Email, email);
        Assert.True(changedAt > DateTimeOffset.UtcNow.AddMinutes(-5));

        // Fila cheia ou envio desligado: o aviso falha e a troca fica.
        mail.NoticeAccepted = false;
        var novoOutro = NovoEmail();
        await Is(await Confirmar(client, Token(outro.Id), outro.Id, await PedirAsync(client, mail, outro.Id, novoOutro)), HttpStatusCode.OK);
        Assert.Equal(2, mail.Notices.Count);
        Assert.Equal(novoOutro, await EmailAsync(outro.Id));
    }
}
