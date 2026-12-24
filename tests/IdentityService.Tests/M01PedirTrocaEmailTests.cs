using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using IdentityService.Modules.M00Transversal.Auth;
using IdentityService.Modules.M01Login;
using IdentityService.Modules.M01Login.Interface;
using IdentityService.Modules.M01Login.PasswordReset;
using IdentityService.Modules.M01Login.PasswordReset.Mail;
using IdentityService.Modules.M01Login.UserCodes;
using IdentityService.Modules.M07Chaves;
using IdentityService.Modules.M07Chaves.Interface;
using IdentityService.Modules.M11Esquema.Persistence.Enums;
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

/// <summary>Gestão de usuários, T-028: EP-34 (<c>POST /api/v1/users/{user_id}/email-change</c>), REQ-007.</summary>
[Trait("Fase", "GestaoUsuarios")]
[Collection("SharedContainers")]
public class M01PedirTrocaEmailTests
{
    private readonly TestcontainersFixture _fixture;
    private readonly TestSigningKey _signingKey = new("key-2026-01");
    private static readonly string Senha = "Senha#Teste-" + Guid.NewGuid().ToString("N")[..12];
    private const string SenhaErrada = "SenhaErrada#123";
    private static readonly string Hash = new PasswordHasher().HashPassword(Senha);

    public M01PedirTrocaEmailTests(TestcontainersFixture fixture)
    {
        _fixture = fixture;
    }

    /// <summary>Dublê do envio: nenhum e-mail real sai; guarda o que seria enfileirado.</summary>
    private sealed class FakeMail : ITransactionalMail
    {
        public bool SendingEnabled { get; set; } = true;
        public ConcurrentQueue<(MailMessageKind Kind, string Email, string Code, TimeSpan Validity)> Sent { get; } = new();

        public void EnqueueCodeOrFail(MailMessageKind kind, string email, string formattedCode, TimeSpan validity) =>
            Sent.Enqueue((kind, email, formattedCode, validity));

        public bool TryEnqueueEmailChangedNotice(string oldEmail, DateTimeOffset changedAt) => true;
    }

    /// <summary>Hasher real; o gancho roda durante a conferência da senha.</summary>
    private sealed class HookHasher(Action onVerify) : IPasswordHasher
    {
        private readonly PasswordHasher _inner = new();
        public string HashPassword(string password) => _inner.HashPassword(password);
        public void VerifyPasswordDummy(string password) => _inner.VerifyPasswordDummy(password);

        public bool VerifyPassword(string password, string passwordHash)
        {
            onVerify();
            return _inner.VerifyPassword(password, passwordHash);
        }
    }

    private WebApplicationFactory<Program> Criar(FakeMail mail, IPasswordHasher? hasher = null) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("DB_CONNECTION_STRING", _fixture.GetConnectionString());
            builder.UseSetting("REDIS_CONNECTION_STRING", _fixture.GetRedisConnectionString());
            builder.ConfigureTestServices(s =>
            {
                s.AddSingleton<ISigningKey>(_signingKey);
                s.AddSingleton<ITransactionalMail>(mail);
                if (hasher != null)
                {
                    s.AddSingleton(hasher);
                }
            });
        });

    private static string NovoEmail() => $"novo.{Guid.NewGuid():N}@example.test";

    private async Task<(Guid Id, string Email)> SeedAsync(string status = "ACTIVE", string platformRole = "NONE")
    {
        var id = Guid.NewGuid();
        var email = $"troca.{id:N}@example.test";
        await using var c = new NpgsqlConnection(_fixture.GetConnectionString());
        await c.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            "INSERT INTO user_account (id, email, password_hash, name, status, platform_role, failed_login_attempts, " +
            "must_change_password, deleted_at, status_before_delete, created_at, updated_at) " +
            "VALUES (@id, @e, @h, 'Conta Teste', @s, @r, 0, false, CASE WHEN @s = 'DELETED' THEN now() END, " +
            "CASE WHEN @s = 'DELETED' THEN 'ACTIVE' END, now(), now())", c);
        cmd.Parameters.AddWithValue("id", id);
        cmd.Parameters.AddWithValue("e", email);
        cmd.Parameters.AddWithValue("h", Hash);
        cmd.Parameters.AddWithValue("s", status);
        cmd.Parameters.AddWithValue("r", platformRole);
        await cmd.ExecuteNonQueryAsync();
        return (id, email);
    }

    private string Token(Guid userId, PlatformRole role = PlatformRole.NONE)
    {
        var issuer = new TokenIssuer(_signingKey, TimeProvider.System, new ConfigurationBuilder().Build());
        return issuer.Issue(new AccessTokenClaims(Sub: userId, FamilyId: _fixture.OpenSession(userId), PlatformRole: role)).AccessToken;
    }

    private static Task<HttpResponseMessage> Pedir(HttpClient client, string bearer, Guid target, string json, string? ip = null)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/users/{target:D}/email-change")
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        if (ip != null)
        {
            req.Headers.Add("X-Forwarded-For", ip);
        }

        return client.SendAsync(req);
    }

    /// <summary>Corpo do titular: a troca do próprio e-mail pede a senha.</summary>
    private static string Corpo(string email, string? senha = null) => JsonSerializer.Serialize(new { new_email = email, current_password = senha ?? Senha });

    /// <summary>Corpo de quem administra a conta de outra pessoa: sem senha.</summary>
    private static string CorpoSemSenha(string email) => JsonSerializer.Serialize(new { new_email = email });

    private static async Task<string> Is(HttpResponseMessage r, HttpStatusCode status, string? code = null)
    {
        var body = await r.Content.ReadAsStringAsync();
        Assert.True(r.StatusCode == status, $"esperado {(int)status}, veio {(int)r.StatusCode}: {body}");
        if (code != null)
        {
            using var doc = JsonDocument.Parse(body);
            Assert.Equal(code, doc.RootElement.GetProperty("code").GetString());
        }

        return body;
    }

    private async Task<List<string>> AuditAsync(Guid id)
    {
        var rows = new List<string>();
        await using var c = new NpgsqlConnection(_fixture.GetConnectionString());
        await c.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            "SELECT metadata::text FROM auth_audit_log WHERE user_id = @id AND event_type::text = 'EMAIL_CHANGE_REQUESTED' ORDER BY created_at", c);
        cmd.Parameters.AddWithValue("id", id);
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync())
        {
            rows.Add(r.GetString(0));
        }

        return rows;
    }

    private async Task<string?> RedisCodeAsync(Guid id)
    {
        var redis = await ConnectionMultiplexer.ConnectAsync(_fixture.GetRedisConnectionString());
        var raw = await redis.GetDatabase().StringGetAsync(UserCodeFamily.EmailChange.CodeKey(id));
        return raw.HasValue ? raw.ToString() : null;
    }

    // AC-007.3: código para o NOVO endereço, só hash no Redis, pedido novo substitui o anterior, auditoria com new_email;
    // o PLATFORM_ADMIN também pede; o 4º pedido na hora → 429.
    [Fact(Timeout = 120000)]
    public async Task AC_007_3_PedidoValido_EnfileiraCodigoAoNovoEndereco_SubstituiAnterior_E4oNaHora429()
    {
        var titular = await SeedAsync();
        var admin = await SeedAsync(platformRole: "PLATFORM_ADMIN");
        var mail = new FakeMail();
        await using var factory = Criar(mail);
        var client = factory.CreateClient();
        var primeiro = NovoEmail();

        var body = await Is(await Pedir(client, Token(titular.Id), titular.Id, Corpo("  " + primeiro.ToUpperInvariant() + " ")), HttpStatusCode.Accepted);
        Assert.Equal("", body);

        var (kind, email, code, validity) = Assert.Single(mail.Sent);
        Assert.Equal(MailMessageKind.EmailChangeCode, kind);
        Assert.Equal(primeiro, email);
        Assert.Equal(TimeSpan.FromMinutes(30), validity);

        var raw = await RedisCodeAsync(titular.Id);
        Assert.NotNull(raw);
        Assert.True(PasswordResetCode.TryNormalize(code, out var normalized));
        Assert.DoesNotContain(normalized, raw);
        var codes = new UserCodes(new PasswordHasher());
        var stored = new StoredUserCode(raw!);
        Assert.Equal($"{PasswordResetCode.Fingerprint(Hash)}|{primeiro}", stored.Payload);
        Assert.True(codes.Matches(stored, normalized));

        var audit = Assert.Single(await AuditAsync(titular.Id));
        using (var meta = JsonDocument.Parse(audit))
        {
            Assert.Equal(primeiro, meta.RootElement.GetProperty("new_email").GetString());
        }

        // Pedido novo substitui o anterior: o código antigo deixa de valer.
        var segundo = NovoEmail();
        await Is(await Pedir(client, Token(titular.Id), titular.Id, Corpo(segundo)), HttpStatusCode.Accepted);
        var trocado = new StoredUserCode((await RedisCodeAsync(titular.Id))!);
        Assert.Equal($"{PasswordResetCode.Fingerprint(Hash)}|{segundo}", trocado.Payload);
        Assert.False(codes.Matches(trocado, normalized));

        await Is(await Pedir(client, Token(admin.Id, PlatformRole.PLATFORM_ADMIN), titular.Id, CorpoSemSenha(NovoEmail())), HttpStatusCode.Accepted);
        Assert.Equal(3, mail.Sent.Count);

        await Is(await Pedir(client, Token(titular.Id), titular.Id, Corpo(NovoEmail())), HttpStatusCode.TooManyRequests, "ERR-REQ-005");
        Assert.Equal(3, mail.Sent.Count);
        Assert.Equal(3, (await AuditAsync(titular.Id)).Count);
    }

    // E-mail de outra conta, ativa ou excluída (não anonimizada) → 409 com a mesma resposta; igual ao atual → 400;
    // os 409 contam no limite por hora (enumeração).
    [Fact(Timeout = 120000)]
    public async Task AC_007_6_EmailDeOutraContaInclusiveExcluida_409Generico_IgualAoAtual400_409ContaNoLimite()
    {
        var titular = await SeedAsync();
        var ativa = await SeedAsync();
        var excluida = await SeedAsync(status: "DELETED");
        var mail = new FakeMail();
        await using var factory = Criar(mail);
        var client = factory.CreateClient();
        var token = Token(titular.Id);

        var r1 = await Is(await Pedir(client, token, titular.Id, Corpo(ativa.Email)), HttpStatusCode.Conflict, "ERR-CTX-005");
        var r2 = await Is(await Pedir(client, token, titular.Id, Corpo(excluida.Email.ToUpperInvariant())), HttpStatusCode.Conflict, "ERR-CTX-005");
        Assert.DoesNotContain(ativa.Id.ToString("D"), r1);
        Assert.DoesNotContain(excluida.Id.ToString("D"), r2);
        using (var d1 = JsonDocument.Parse(r1))
        using (var d2 = JsonDocument.Parse(r2))
        {
            Assert.Equal(d1.RootElement.GetProperty("detail").GetString(), d2.RootElement.GetProperty("detail").GetString());
        }

        await Is(await Pedir(client, token, titular.Id, Corpo(titular.Email)), HttpStatusCode.BadRequest, "ERR-VAL-001");

        // Os 409 contam no limite de 3 por hora: o 3º 409 esgota a hora e o pedido seguinte, mesmo válido, → 429.
        await Is(await Pedir(client, token, titular.Id, Corpo(ativa.Email.ToUpperInvariant())), HttpStatusCode.Conflict, "ERR-CTX-005");
        await Is(await Pedir(client, token, titular.Id, Corpo(NovoEmail())), HttpStatusCode.TooManyRequests, "ERR-REQ-005");

        Assert.Empty(mail.Sent);
        Assert.Null(await RedisCodeAsync(titular.Id));
        Assert.Empty(await AuditAsync(titular.Id));
    }

    // Formato inválido → 422; corpo fora do contrato → 400; terceiro → 403; envio desligado → 503; conta excluída → 404.
    [Fact(Timeout = 120000)]
    public async Task AC_007_7_FormatoInvalido422_CorpoInvalido400_Terceiro403_EnvioDesligado503()
    {
        var titular = await SeedAsync();
        var terceiro = await SeedAsync();
        var admin = await SeedAsync(platformRole: "PLATFORM_ADMIN");
        var excluida = await SeedAsync(status: "DELETED");
        var mail = new FakeMail();
        await using var factory = Criar(mail);
        var client = factory.CreateClient();
        var token = Token(titular.Id);

        foreach (var invalido in new[] { "sem-arroba", "a@", "@example.test", "dois@@example.test",
                     "dois\u200B@example.test", "\"dois\u00A0nomes\"@example.test", "dois\u0007@example.test" })
        {
            await Is(await Pedir(client, token, titular.Id, Corpo(invalido)), HttpStatusCode.UnprocessableEntity, "ERR-VAL-003");
        }

        foreach (var corpo in new[] { "", "{}", $$"""{"new_email":1,"current_password":"{{Senha}}"}""",
                     $$"""{"email":"x@example.test","current_password":"{{Senha}}"}""",
                     $$"""{"new_email":"{{NovoEmail()}}","current_password":"{{Senha}}","name":"X"}""" })
        {
            await Is(await Pedir(client, token, titular.Id, corpo), HttpStatusCode.BadRequest, "ERR-VAL-001");
        }

        await Is(await Pedir(client, Token(terceiro.Id), titular.Id, CorpoSemSenha(NovoEmail())), HttpStatusCode.Forbidden, "ERR-CTX-007");
        await Is(await Pedir(client, Token(admin.Id, PlatformRole.PLATFORM_ADMIN), excluida.Id, CorpoSemSenha(NovoEmail())), HttpStatusCode.NotFound, "ERR-CTX-008");

        mail.SendingEnabled = false;
        await Is(await Pedir(client, token, titular.Id, Corpo(NovoEmail())), HttpStatusCode.ServiceUnavailable, "ERR-SYS-002");

        Assert.Empty(mail.Sent);
        Assert.Null(await RedisCodeAsync(titular.Id));
        Assert.Empty(await AuditAsync(titular.Id));
    }

    // ---- a senha do titular (T-014a, ADR-27 §2.5) ----

    private async Task<string> SqlAsync(string sql)
    {
        await using var c = new NpgsqlConnection(_fixture.GetConnectionString());
        await c.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, c);
        return Convert.ToString(await cmd.ExecuteScalarAsync()) ?? "";
    }

    private Task<string> FalhasAsync(Guid id) => SqlAsync($"SELECT failed_login_attempts || ':' || status FROM user_account WHERE id = '{id}'");

    private Task<string> SessoesAbertasAsync(Guid id) => SqlAsync($"SELECT count(*) FROM refresh_token WHERE user_id = '{id}' AND status = 'ACTIVE'");

    private Task<string> SenhaErradaNaTrocaAsync(Guid id) => SqlAsync(
        $"SELECT count(*) FROM auth_audit_log WHERE user_id = '{id}' AND event_type = 'LOGIN_FAILED' AND metadata ->> 'origin' = 'email_change'");

    private async Task AssertNadaPedidoAsync(FakeMail mail, Guid id)
    {
        Assert.Empty(mail.Sent);
        Assert.Null(await RedisCodeAsync(id));
        Assert.Empty(await AuditAsync(id));
    }

    // Sem a senha, ou com ela em outro tipo, o titular recebe 400, também o administrador na própria conta. Senha que a
    // política recusa → 422. Nada disso conta falha.
    [Theory(Timeout = 120000)]
    [InlineData("NONE", PlatformRole.NONE)]
    [InlineData("PLATFORM_ADMIN", PlatformRole.PLATFORM_ADMIN)]
    public async Task T014a_TitularSemSenha_400_InclusiveAdministradorNaPropriaConta(string papel, PlatformRole role)
    {
        var titular = await SeedAsync(platformRole: papel);
        var mail = new FakeMail();
        await using var factory = Criar(mail);
        var client = factory.CreateClient();
        var token = Token(titular.Id, role);

        await Is(await Pedir(client, token, titular.Id, CorpoSemSenha(NovoEmail())), HttpStatusCode.BadRequest, "ERR-VAL-001");
        await Is(await Pedir(client, token, titular.Id, $$"""{"new_email":"{{NovoEmail()}}","current_password":1}"""), HttpStatusCode.BadRequest, "ERR-VAL-001");
        await Is(await Pedir(client, token, titular.Id, Corpo(NovoEmail(), "curta")), HttpStatusCode.UnprocessableEntity, "ERR-VAL-003");

        await AssertNadaPedidoAsync(mail, titular.Id);
        Assert.Equal("0:ACTIVE", await FalhasAsync(titular.Id));

        await Is(await Pedir(client, token, titular.Id, Corpo(NovoEmail())), HttpStatusCode.Accepted);
        Assert.Single(mail.Sent);
    }

    // O administrador não manda senha para a conta de outra pessoa: nem a dele nem a dela.
    [Fact(Timeout = 120000)]
    public async Task T014a_AdministradorNaContaDeOutraPessoa_202SemSenha_E400ComSenha()
    {
        var titular = await SeedAsync();
        var admin = await SeedAsync(platformRole: "PLATFORM_ADMIN");
        var mail = new FakeMail();
        await using var factory = Criar(mail);
        var client = factory.CreateClient();
        var token = Token(admin.Id, PlatformRole.PLATFORM_ADMIN);

        await Is(await Pedir(client, token, titular.Id, Corpo(NovoEmail())), HttpStatusCode.BadRequest, "ERR-VAL-001");
        await AssertNadaPedidoAsync(mail, titular.Id);

        await Is(await Pedir(client, token, titular.Id, CorpoSemSenha(NovoEmail())), HttpStatusCode.Accepted);
        Assert.Single(mail.Sent);
        Assert.Equal("0:ACTIVE", await FalhasAsync(titular.Id));
        Assert.Equal("0:ACTIVE", await FalhasAsync(admin.Id));
    }

    // Senha errada: a mesma resposta com e-mail livre, em uso ou igual ao atual, nada sai e as sessões continuam. Conta
    // como no login: a 5.ª bloqueia a origem, que então recusa a senha certa aqui e no login; de outra origem ela vale.
    // As recusas não gastam os 3 pedidos por hora.
    [Theory(Timeout = 120000)]
    [InlineData("NONE", PlatformRole.NONE)]
    [InlineData("PLATFORM_ADMIN", PlatformRole.PLATFORM_ADMIN)]
    public async Task T014a_SenhaErrada_401IgualParaQualquerEmail_ContaNaOrigem_SemDerrubarSessao(string papel, PlatformRole role)
    {
        const string atacante = "203.0.113.7";
        const string casa = "198.51.100.20";
        var titular = await SeedAsync(platformRole: papel);
        var outra = await SeedAsync();
        var mail = new FakeMail();
        await using var factory = Criar(mail);
        var client = factory.CreateClient();
        var token = Token(titular.Id, role);

        var detalhes = new HashSet<string>();
        foreach (var email in new[] { NovoEmail(), outra.Email, titular.Email, outra.Email, NovoEmail() })
        {
            var body = await Is(await Pedir(client, token, titular.Id, Corpo(email, SenhaErrada), atacante), HttpStatusCode.Unauthorized, "ERR-AUTH-001");
            detalhes.Add(JsonDocument.Parse(body).RootElement.GetProperty("detail").GetString()!);
        }

        Assert.Single(detalhes);
        Assert.Equal("5:ACTIVE", await FalhasAsync(titular.Id));
        Assert.Equal("5", await SenhaErradaNaTrocaAsync(titular.Id));
        Assert.Equal("1", await SqlAsync($$"""SELECT count(*) FROM auth_audit_log WHERE user_id = '{{titular.Id}}' AND metadata @> '{"origin_blocked": true}'"""));

        // Origem bloqueada: nem com a senha certa, e sem dizer se o e-mail está em uso.
        await Is(await Pedir(client, token, titular.Id, Corpo(outra.Email), atacante), HttpStatusCode.Unauthorized, "ERR-AUTH-001");
        await Is(await Pedir(client, token, titular.Id, Corpo(NovoEmail()), atacante), HttpStatusCode.Unauthorized, "ERR-AUTH-001");
        var login = new HttpRequestMessage(HttpMethod.Post, "/api/v1/auth/login")
        {
            Content = new StringContent(JsonSerializer.Serialize(new { email = titular.Email, password = Senha }), Encoding.UTF8, "application/json")
        };
        login.Headers.Add("X-Forwarded-For", atacante);
        await Is(await client.SendAsync(login), HttpStatusCode.Unauthorized, "ERR-AUTH-001");

        Assert.Equal("5:ACTIVE", await FalhasAsync(titular.Id));
        Assert.Equal("1", await SessoesAbertasAsync(titular.Id));
        await AssertNadaPedidoAsync(mail, titular.Id);

        // A mesma sessão, de outra origem, com a senha certa.
        await Is(await Pedir(client, token, titular.Id, Corpo(outra.Email), casa), HttpStatusCode.Conflict, "ERR-CTX-005");
        await Is(await Pedir(client, token, titular.Id, Corpo(NovoEmail()), casa), HttpStatusCode.Accepted);
        Assert.Single(mail.Sent);
    }

    // A 50.ª falha da conta a trava; travada, recusa a senha certa. As sessões continuam.
    [Fact(Timeout = 120000)]
    public async Task T014a_FalhaNaTrocaSomaNaTravaDaConta_ContaTravadaRecusaASenhaCerta()
    {
        var titular = await SeedAsync();
        await _fixture.SeedLoginFailuresAsync(titular.Id, 49, DateTimeOffset.UtcNow);
        var mail = new FakeMail();
        await using var factory = Criar(mail);
        var client = factory.CreateClient();
        var token = Token(titular.Id);

        await Is(await Pedir(client, token, titular.Id, Corpo(NovoEmail(), SenhaErrada), "203.0.113.7"), HttpStatusCode.Unauthorized, "ERR-AUTH-001");
        Assert.Equal("50:LOCKED", await FalhasAsync(titular.Id));
        await Is(await Pedir(client, token, titular.Id, Corpo(NovoEmail()), "198.51.100.20"), HttpStatusCode.Unauthorized, "ERR-AUTH-001");

        Assert.Equal("1", await SessoesAbertasAsync(titular.Id));
        await AssertNadaPedidoAsync(mail, titular.Id);
    }

    // Sessões revogadas ou senha trocada durante a conferência: o pedido não passa.
    [Theory(Timeout = 120000)]
    [InlineData("UPDATE refresh_token SET status = 'REVOKED', revoked_at = now() WHERE user_id = '{0}'", "ERR-AUTH-002")]
    [InlineData("UPDATE user_account SET password_hash = password_hash || 'x' WHERE id = '{0}'", "ERR-AUTH-001")]
    public async Task T014a_CorteDuranteAConferenciaDaSenha_401_SemPedido(string corte, string code)
    {
        var titular = await SeedAsync();
        var mail = new FakeMail();
        await using var factory = Criar(mail, new HookHasher(() => SqlAsync(string.Format(corte, titular.Id)).GetAwaiter().GetResult()));
        var client = factory.CreateClient();

        await Is(await Pedir(client, Token(titular.Id), titular.Id, Corpo(NovoEmail())), HttpStatusCode.Unauthorized, code);
        await AssertNadaPedidoAsync(mail, titular.Id);
    }
}
