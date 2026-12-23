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

/// <summary>Gestão de usuários, T-029: EP-35 (<c>POST /api/v1/users/{user_id}/email-change/confirm</c>), REQ-007.</summary>
[Trait("Fase", "GestaoUsuarios")]
[Collection("SharedContainers")]
public class M01ConfirmarTrocaEmailTests
{
    private const string MensagemCodigo = "Código inválido ou expirado";

    private readonly TestcontainersFixture _fixture;
    private readonly TestSigningKey _signingKey = new("key-2026-01");
    private static readonly string Senha = "Senha#Teste-" + Guid.NewGuid().ToString("N")[..12];
    private const string SenhaNova = "OutraSenha#2026";
    private static readonly string Hash = new PasswordHasher().HashPassword(Senha);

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
            builder.UseSetting(PasswordResetSettings.EnabledVariable, "true");
            builder.UseSetting(PasswordResetSettings.PortalUrlVariable, "https://portal.example.test");
            builder.UseSetting(PasswordResetSettings.ApiKeyVariable, "re_teste");
            builder.UseSetting(PasswordResetSettings.EmailFromVariable, "Remetente Teste <nao-responda@example.test>");
            builder.ConfigureTestServices(s =>
            {
                s.AddSingleton<ISigningKey>(_signingKey);
                s.AddSingleton<ITransactionalMail>(mail);
                s.AddSingleton<IPasswordResetMailer>(new NoopPasswordResetMailer());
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

    /// <summary>Sessão (família de refresh) do usuário.</summary>
    private async Task SeedRefreshAsync(Guid userId)
    {
        await using var c = new NpgsqlConnection(_fixture.GetConnectionString());
        await c.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            "INSERT INTO refresh_token (id, family_id, user_id, token_hash, status, expires_at, created_at) " +
            $"VALUES ('{Guid.NewGuid()}', '{Guid.NewGuid()}', '{userId}', '{Guid.NewGuid():N}{Guid.NewGuid():N}', 'ACTIVE', now() + interval '1 day', now());", c);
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

    private Task<List<string>> ActiveRefreshAsync(Guid id) =>
        RowsAsync("SELECT id::text FROM refresh_token WHERE user_id = @id AND status::text = 'ACTIVE'", id);

    private async Task<IDatabase> RedisAsync() =>
        (await ConnectionMultiplexer.ConnectAsync(_fixture.GetRedisConnectionString())).GetDatabase();

    private string Token(Guid userId, PlatformRole role = PlatformRole.NONE)
    {
        var issuer = new TokenIssuer(_signingKey, TimeProvider.System, new ConfigurationBuilder().Build());
        return issuer.Issue(new AccessTokenClaims(Sub: userId, FamilyId: _fixture.OpenSession(userId), PlatformRole: role)).AccessToken;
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
            JsonSerializer.Serialize(new { new_email = newEmail, current_password = Senha })), HttpStatusCode.Accepted);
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
    // sem dado pessoal; corpo fora do contrato → 400; PLATFORM_ADMIN → 403 (só o titular confirma).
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
    }

    // AC-007.5: errado, sem pedido, vencido, esgotado (5 tentativas) → 400 com a mesma mensagem; e-mail tomado nesse
    // meio-tempo → 409. Em todos, o e-mail continua o antigo, sem auditoria.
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
        }

        Assert.Empty(mail.Notices);
    }

    // AC-007.8: a troca revoga todas as sessões e grava denylist:user (o access token antigo deixa de valer).
    [Fact(Timeout = 120000)]
    public async Task AC_007_8_TrocaDeEmail_EncerraTodasAsSessoes()
    {
        var titular = await SeedAsync();
        await SeedRefreshAsync(titular.Id);
        await SeedRefreshAsync(titular.Id);
        await SeedRefreshAsync(titular.Id);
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

    // ---- pedido pendente que deixou de valer (T-014a) ----

    private async Task ExecAsync(string sql)
    {
        await using var c = new NpgsqlConnection(_fixture.GetConnectionString());
        await c.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, c);
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<HttpResponseMessage> Send(HttpClient client, HttpMethod method, string path, object? body, string? bearer = null)
    {
        var req = new HttpRequestMessage(method, path);
        if (body != null)
        {
            req.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        }

        req.Headers.Add("X-Forwarded-For", SegundoFator.NovoIp());
        if (bearer != null)
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        }

        return await client.SendAsync(req);
    }

    // Quem pediu com a sessão ou a senha antiga não confirma depois que a pessoa as cortou, mesmo com o código certo e uma
    // sessão nova. O pedido do administrador segue a mesma regra.
    [Theory(Timeout = 120000)]
    [InlineData("redefinir a senha")]
    [InlineData("trocar a senha temporária")]
    [InlineData("aceitar o convite")]
    [InlineData("revogar todas as sessões")]
    [InlineData("suspender e reativar")]
    public async Task T014a_PedidoAnteriorAoCorte_NaoPodeSerConfirmado(string corte)
    {
        var titular = await SeedAsync();
        var admin = await SeedAsync(platformRole: "PLATFORM_ADMIN");
        var mail = new FakeMail();
        await using var factory = Criar(mail);
        var client = factory.CreateClient();
        var adminToken = Token(admin.Id, PlatformRole.PLATFORM_ADMIN);
        var user = $"/api/v1/users/{titular.Id:D}";
        var reset = PasswordResetCode.Generate();
        var resetBody = new { email = titular.Email, code = PasswordResetCode.Format(reset), new_password = SenhaNova };

        string code;
        if (corte is "trocar a senha temporária" or "aceitar o convite")
        {
            // Quem ainda não trocou a senha não tem sessão: o pedido é do administrador.
            await ExecAsync($"UPDATE user_account SET must_change_password = true, temporary_password_expires_at = now() + interval '1 day' WHERE id = '{titular.Id}'");
            await Is(await Send(client, HttpMethod.Post, $"{user}/email-change", new { new_email = NovoEmail() }, adminToken), HttpStatusCode.Accepted);
            code = mail.Codes.Last().Code;
        }
        else
        {
            code = await PedirAsync(client, mail, titular.Id, NovoEmail());
        }

        switch (corte)
        {
            case "redefinir a senha":
                await factory.Services.GetRequiredService<IPasswordResetCodeStore>().StoreAsync(
                    titular.Id, new PasswordResetCodes(new PasswordHasher()).Protect(reset, Hash), TimeSpan.FromMinutes(30));
                await Is(await Send(client, HttpMethod.Post, "/api/v1/auth/password-reset/confirm", resetBody), HttpStatusCode.NoContent);
                break;
            case "trocar a senha temporária":
                await Is(await Send(client, HttpMethod.Post, "/api/v1/auth/change-password",
                    new { email = titular.Email, current_password = Senha, new_password = SenhaNova }), HttpStatusCode.NoContent);
                break;
            case "aceitar o convite":
                await factory.Services.GetRequiredService<IUserCodeStore>().StoreAsync(UserCodeFamily.Invite, titular.Id,
                    StoredUserCode.Create(new PasswordHasher().HashPassword(reset), PasswordResetCode.Fingerprint(Hash)), TimeSpan.FromMinutes(30));
                await Is(await Send(client, HttpMethod.Post, "/api/v1/auth/invite/accept", resetBody), HttpStatusCode.NoContent);
                break;
            case "revogar todas as sessões":
                await Is(await Send(client, HttpMethod.Delete, $"{user}/sessions", null, Token(titular.Id)), HttpStatusCode.OK);
                break;
            default:
                foreach (var status in new[] { "SUSPENDED", "ACTIVE" })
                {
                    await Is(await Send(client, HttpMethod.Patch, $"{user}/status", new { status, reason = "motivo do teste" }, adminToken), HttpStatusCode.OK);
                }

                break;
        }

        await Task.Delay(1100); // a denylist corta os tokens emitidos até o segundo do corte
        await Is(await Confirmar(client, Token(titular.Id), titular.Id, code), HttpStatusCode.BadRequest, "ERR-VAL-001", MensagemCodigo);
        Assert.Equal(titular.Email, await EmailAsync(titular.Id));
        Assert.Empty(await AuditAsync(titular.Id));
        Assert.Empty(mail.Notices);
    }

    // Código de redefinição pedido antes da troca foi para o endereço antigo: some com ela, e só ele. Confirmação recusada não o apaga.
    [Fact(Timeout = 120000)]
    public async Task T014a_TrocaConfirmada_ApagaOCodigoDeRedefinicaoPendente()
    {
        var titular = await SeedAsync();
        var mail = new FakeMail();
        await using var factory = Criar(mail);
        var client = factory.CreateClient();
        var redis = await RedisAsync();
        var novo = NovoEmail();
        var code = await PedirAsync(client, mail, titular.Id, novo);
        var reset = PasswordResetCode.Generate();
        await factory.Services.GetRequiredService<IPasswordResetCodeStore>().StoreAsync(
            titular.Id, new PasswordResetCodes(new PasswordHasher()).Protect(reset, Hash), TimeSpan.FromMinutes(30));
        RedisKey[] chaves = [RedisPasswordResetCodeStore.CodeKey(titular.Id), RedisPasswordResetCodeStore.AttemptsKey(titular.Id)];

        await Is(await Confirmar(client, Token(titular.Id), titular.Id, "ZZZZ-ZZZZ"), HttpStatusCode.BadRequest, "ERR-VAL-001");
        Assert.Equal(2, await redis.KeyExistsAsync(chaves));

        await Is(await Confirmar(client, Token(titular.Id), titular.Id, code), HttpStatusCode.OK);

        Assert.Equal(0, await redis.KeyExistsAsync(chaves));
        Assert.True(await redis.KeyExistsAsync($"email-change:limit:{titular.Id:D}"), "o limite de pedidos por hora continua");
        await Is(await Send(client, HttpMethod.Post, "/api/v1/auth/password-reset/confirm",
            new { email = novo, code = PasswordResetCode.Format(reset), new_password = SenhaNova }), HttpStatusCode.Unauthorized, "ERR-AUTH-001");
    }

    private sealed class PendingCodesFora : IUserPendingCodes
    {
        public Task DeletePasswordResetAsync(Guid userId) => throw new RedisTimeoutException("Redis fora", CommandStatus.Unknown);
        public Task DeleteAllAsync(Guid userId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    [Fact(Timeout = 120000)]
    public async Task T014a_RedisCaiAoApagarOCodigoDeRedefinicao_503_EmailIntacto()
    {
        var titular = await SeedAsync();
        await SeedRefreshAsync(titular.Id);
        var mail = new FakeMail();
        await using var raiz = Criar(mail);
        await using var factory = raiz.WithWebHostBuilder(b => b.ConfigureTestServices(s => s.AddSingleton<IUserPendingCodes, PendingCodesFora>()));
        var client = factory.CreateClient();
        var code = await PedirAsync(client, mail, titular.Id, NovoEmail());
        var access = Token(titular.Id);
        var sessoes = (await ActiveRefreshAsync(titular.Id)).Count;

        await Is(await Confirmar(client, access, titular.Id, code), HttpStatusCode.ServiceUnavailable, "ERR-SYS-002");

        Assert.Equal(titular.Email, await EmailAsync(titular.Id));
        Assert.Equal(sessoes, (await ActiveRefreshAsync(titular.Id)).Count);
        Assert.Empty(await AuditAsync(titular.Id));
        Assert.Empty(mail.Notices);
    }

    /// <summary>Segura a conta travada, espera o pedido ficar na fila, roda <paramref name="corte"/> e solta.</summary>
    private async Task<HttpResponseMessage> NaFilaDaContaAsync(Guid userId, Func<Task<HttpResponseMessage>> pedido, Func<NpgsqlConnection, Task> corte)
    {
        await using var c = new NpgsqlConnection(_fixture.GetConnectionString());
        await c.OpenAsync();
        await using var tx = await c.BeginTransactionAsync();
        await using (var cmd = new NpgsqlCommand($"SELECT id FROM user_account WHERE id = '{userId}' FOR NO KEY UPDATE", c, tx))
        {
            await cmd.ExecuteNonQueryAsync();
        }

        var pendente = pedido();
        for (var i = 0; ; i++)
        {
            var fila = await RowsAsync($"SELECT count(*) FROM pg_stat_activity WHERE {c.ProcessID} = ANY (pg_blocking_pids(pid)) AND @id IS NOT NULL", userId);
            if (fila[0] != "0")
            {
                break;
            }

            Assert.True(!pendente.IsCompleted && i < 200, "o pedido não esperou a trava da conta");
            await Task.Delay(50);
        }

        await corte(c);
        await tx.CommitAsync();
        return await pendente;
    }

    // Confirmação já conferida, à espera da conta que está trocando a senha: vale a troca.
    [Fact(Timeout = 120000)]
    public async Task T014a_SenhaTrocadaDuranteAConfirmacao_400_EmailIntacto()
    {
        var titular = await SeedAsync();
        var mail = new FakeMail();
        await using var factory = Criar(mail);
        var client = factory.CreateClient();
        var code = await PedirAsync(client, mail, titular.Id, NovoEmail());

        var response = await NaFilaDaContaAsync(titular.Id, () => Confirmar(client, Token(titular.Id), titular.Id, code), async c =>
        {
            await using var cmd = new NpgsqlCommand($"UPDATE user_account SET password_hash = password_hash || 'x' WHERE id = '{titular.Id}'", c);
            await cmd.ExecuteNonQueryAsync();
        });

        await Is(response, HttpStatusCode.BadRequest, "ERR-VAL-001", MensagemCodigo);
        Assert.Equal(titular.Email, await EmailAsync(titular.Id));
    }

    // Revogação em curso apaga o pedido com a conta travada: a confirmação na fila já não o encontra.
    [Fact(Timeout = 120000)]
    public async Task T014a_PedidoApagadoDuranteAConfirmacao_400_EmailIntacto()
    {
        var titular = await SeedAsync();
        var mail = new FakeMail();
        await using var factory = Criar(mail);
        var client = factory.CreateClient();
        var code = await PedirAsync(client, mail, titular.Id, NovoEmail());

        var response = await NaFilaDaContaAsync(titular.Id, () => Confirmar(client, Token(titular.Id), titular.Id, code),
            async _ => Assert.True(await (await RedisAsync()).KeyDeleteAsync(UserCodeFamily.EmailChange.CodeKey(titular.Id))));

        await Is(response, HttpStatusCode.BadRequest, "ERR-VAL-001", MensagemCodigo);
        Assert.Equal(titular.Email, await EmailAsync(titular.Id));
    }

    // O pedido só é gravado com a conta travada: não nasce no meio de uma revogação que já o teria apagado.
    [Fact(Timeout = 120000)]
    public async Task T014a_PedidoEsperaAContaTravada_ParaGravarOCodigo()
    {
        var titular = await SeedAsync();
        var admin = await SeedAsync(platformRole: "PLATFORM_ADMIN");
        var mail = new FakeMail();
        await using var factory = Criar(mail);
        var client = factory.CreateClient();
        var redis = await RedisAsync();

        var response = await NaFilaDaContaAsync(titular.Id,
            () => Send(client, HttpMethod.Post, $"/api/v1/users/{titular.Id:D}/email-change", new { new_email = NovoEmail() }, Token(admin.Id, PlatformRole.PLATFORM_ADMIN)),
            async _ => Assert.False(await redis.KeyExistsAsync(UserCodeFamily.EmailChange.CodeKey(titular.Id))));

        await Is(response, HttpStatusCode.Accepted);
        Assert.True(await redis.KeyExistsAsync(UserCodeFamily.EmailChange.CodeKey(titular.Id)));
    }
}
