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
using IdentityService.Modules.M07Chaves;
using IdentityService.Modules.M07Chaves.Interface;
using IdentityService.Modules.M11Esquema.Persistence.Enums;
using IdentityService.Tests.Fixtures;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using StackExchange.Redis;
using Xunit;

namespace IdentityService.Tests;

/// <summary>
/// T-014a (ADR-27 §2.4): dar, devolver ou facilitar o acesso de outro administrador pede a senha de quem faz; cortar, não, salvo
/// anonimizar, que não tem volta e libera o e-mail.
/// Na conta comum ela não é pedida, e mandá-la dá 400.
/// </summary>
[Collection("SharedContainers")]
public sealed class PessoalCredencialDeAdministradorTests(TestcontainersFixture fixture) : IAsyncLifetime
{
    private const string Temporaria = "POST temporary-password", SegundoFatorDele = "DELETE mfa", Email = "POST email-change",
        Convite = "POST invite", Restaurar = "POST restore", Reativar = "PATCH status", Destravar = "POST unlock", Anonimizar = "POST anonymize";
    private const string Senha = "SenhaDoAdmin#Teste-2026", SenhaErrada = "SenhaErrada#123";
    private static readonly string Hash = new PasswordHasher().HashPassword(Senha);

    public static readonly TheoryData<string> PedemSenha = [Temporaria, SegundoFatorDele, Email, Convite, Restaurar, Reativar, Destravar, Anonimizar];

    private readonly TestSigningKey _signingKey = new("key-2026-01");
    private readonly FakeMail _mail = new();
    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _client = null!;

    private sealed class FakeMail : ITransactionalMail
    {
        public bool SendingEnabled => true;
        public ConcurrentQueue<string> Sent { get; } = new();
        public void EnqueueCodeOrFail(MailMessageKind kind, string email, string formattedCode, TimeSpan validity) => Sent.Enqueue(email);
        public bool TryEnqueueEmailChangedNotice(string oldEmail, DateTimeOffset changedAt) => true;
    }

    public async Task InitializeAsync()
    {
        await fixture.CleanDatabaseAsync();
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("DB_CONNECTION_STRING", fixture.GetConnectionString());
            builder.UseSetting("REDIS_CONNECTION_STRING", fixture.GetRedisConnectionString());
            builder.ConfigureTestServices(s =>
            {
                s.AddSingleton<ISigningKey>(_signingKey);
                s.AddSingleton<ITransactionalMail>(_mail);
            });
        });
        _client = _factory.CreateClient();
    }

    public async Task DisposeAsync() => await _factory.DisposeAsync();

    private async Task<string> SqlAsync(string sql)
    {
        await using var conn = new NpgsqlConnection(fixture.GetConnectionString());
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        return Convert.ToString(await cmd.ExecuteScalarAsync()) ?? "";
    }

    /// <summary>Conta com segundo fator, sessão aberta e, por padrão, senha ainda por definir: toda ação tem o que fazer.</summary>
    private async Task<Guid> CriarAsync(string papel, string status = "ACTIVE", bool pendente = true)
    {
        var id = Guid.NewGuid();
        await SqlAsync(
            "INSERT INTO user_account (id, email, password_hash, name, status, platform_role, must_change_password, temporary_password_expires_at, " +
            "totp_secret_enc, mfa_enabled_at, failed_login_attempts, locked_until, deleted_at, status_before_delete, created_at, updated_at) VALUES " +
            $"('{id}', 'cred.{id:N}@example.test', '{Hash}', 'Conta Teste', '{status}', '{papel}', {pendente}, {(pendente ? "now() + interval '1 day'" : "NULL")}, " +
            $"'\\x01', now(), {(status == "LOCKED" ? "50, now() + interval '15 minutes'" : "0, NULL")}, {(status == "DELETED" ? "now(), 'ACTIVE'" : "NULL, NULL")}, now(), now())");
        fixture.OpenSession(id);
        return id;
    }

    /// <summary>Quem age: administrador com a senha definida; o token abre a sessão dele.</summary>
    private async Task<(Guid Id, string Token)> AgenteAsync()
    {
        var id = await CriarAsync("PLATFORM_ADMIN", pendente: false);
        var issuer = new TokenIssuer(_signingKey, TimeProvider.System, new ConfigurationBuilder().Build());
        return (id, issuer.Issue(new AccessTokenClaims(Sub: id, FamilyId: fixture.OpenSession(id), PlatformRole: PlatformRole.PLATFORM_ADMIN)).AccessToken);
    }

    /// <summary>Alvo no estado em que a ação muda alguma coisa.</summary>
    private Task<Guid> AlvoAsync(string acao, string papel = "PLATFORM_ADMIN") =>
        CriarAsync(papel, acao switch { Restaurar => "DELETED", Reativar => "SUSPENDED", Destravar => "LOCKED", _ => "ACTIVE" });

    private Task<string> AgirAsync(string acao, string token, Guid alvo, object? senha = null, string? ip = null)
    {
        var body = new Dictionary<string, object>();
        if (acao == Email) body["new_email"] = $"novo.{Guid.NewGuid():N}@example.test";
        if (acao == Reativar) (body["status"], body["reason"]) = ("ACTIVE", "motivo do teste");
        if (senha != null) body["current_password"] = senha;
        var parts = acao.Split(' ');
        // Sem senha, estas três continuam sem corpo.
        return EnviarAsync(parts[0], $"/api/v1/users/{alvo}/{parts[1]}", token,
            acao is SegundoFatorDele or Restaurar or Destravar && senha == null ? null : body, ip);
    }

    private Task<string> EntrarAsync(Guid id, string? ip = null) => EnviarAsync("POST", "/api/v1/auth/login", null,
        new() { ["email"] = $"cred.{id:N}@example.test", ["password"] = Senha }, ip);

    private async Task<string> EnviarAsync(string metodo, string caminho, string? token, Dictionary<string, object>? body, string? ip = null)
    {
        var request = new HttpRequestMessage(new HttpMethod(metodo), caminho);
        if (body != null) request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        if (token != null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Add("X-Forwarded-For", ip ?? SegundoFator.NovoIp());
        using var response = await _client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        if (response.IsSuccessStatusCode) return $"{(int)response.StatusCode}";
        var problem = JsonSerializer.Deserialize<JsonElement>(text);
        return $"{(int)response.StatusCode} {problem.GetProperty("code").GetString()} {problem.GetProperty("detail").GetString()}";
    }

    /// <summary>A conta, as sessões e os eventos dela, os envios e o que o Redis guarda dela.</summary>
    private async Task<string> EstadoAsync(Guid id)
    {
        var redis = _factory.Services.GetRequiredService<IConnectionMultiplexer>();
        var keys = redis.GetServer(redis.GetEndPoints()[0]).Keys(pattern: $"*{id}*").Select(k => k.ToString()).Order();
        return await SqlAsync($"SELECT to_jsonb(u)::text || (SELECT count(*) FROM refresh_token WHERE user_id = u.id AND status = 'ACTIVE') || " +
            $"(SELECT count(*) FROM auth_audit_log WHERE user_id = u.id) FROM user_account u WHERE id = '{id}'") + string.Join(',', keys) + _mail.Sent.Count;
    }

    private static string Sucesso(string acao) => acao switch { Email or Convite => "202", SegundoFatorDele or Anonimizar => "204", _ => "200" };

    private static string Lugar(string acao) => acao switch
    {
        Temporaria => "temporary_password", SegundoFatorDele => "mfa_reset", Email => "email_change", Convite => "invite_resend",
        Restaurar => "user_restore", Reativar => "user_reactivation", Anonimizar => "user_anonymization", _ => "user_unlock"
    };

    // Sem a senha, 400; fora da política, 422; errada, 401. Igual para o alvo ativo, já com senha definida, suspenso ou excluído,
    // que com a senha certa respondem cada um de um jeito. Nada muda no alvo nem sai, e a sessão de quem age continua.
    [Theory(Timeout = 120000)]
    [MemberData(nameof(PedemSenha))]
    public async Task T014a_SemASenhaCerta_NadaMudaENadaSeSabeDoOutroAdministrador(string acao)
    {
        var (id, token) = await AgenteAsync();
        var alvos = new[]
        {
            await CriarAsync("PLATFORM_ADMIN"), await CriarAsync("PLATFORM_ADMIN", pendente: false),
            await CriarAsync("PLATFORM_ADMIN", "SUSPENDED"), await CriarAsync("PLATFORM_ADMIN", "DELETED")
        };

        foreach (var alvo in alvos)
        {
            var antes = await EstadoAsync(alvo);
            Assert.Equal("400 ERR-VAL-001 Pedido inválido ou malformado", await AgirAsync(acao, token, alvo));
            Assert.Equal("400 ERR-VAL-001 Pedido inválido ou malformado", await AgirAsync(acao, token, alvo, 1));
            Assert.StartsWith("422 ERR-VAL-003 ", await AgirAsync(acao, token, alvo, "curta"));
            Assert.Equal("401 ERR-AUTH-001 Credenciais inválidas", await AgirAsync(acao, token, alvo, SenhaErrada));
            Assert.Equal(antes, await EstadoAsync(alvo));
        }

        Assert.Equal("4:ACTIVE", await SqlAsync($"SELECT failed_login_attempts || ':' || status FROM user_account WHERE id = '{id}'"));
        Assert.Equal("4", await SqlAsync($"SELECT count(*) FROM auth_audit_log WHERE event_type = 'LOGIN_FAILED' AND user_id = '{id}' AND metadata ->> 'origin' = '{Lugar(acao)}'"));

        Assert.StartsWith(acao switch { Restaurar => "200", Anonimizar => "204", _ => "404 ERR-CTX-008 " }, await AgirAsync(acao, token, alvos[3], Senha));
        Assert.Equal(Sucesso(acao), await AgirAsync(acao, token, alvos[0], Senha));
    }

    // A 5.ª senha errada bloqueia a origem, que então recusa a certa; de outra origem ela vale.
    [Theory(Timeout = 120000)]
    [MemberData(nameof(PedemSenha))]
    public async Task T014a_SenhaErradaContaNaOrigem(string acao)
    {
        const string atacante = "203.0.113.7";
        var (_, token) = await AgenteAsync();
        var alvo = await AlvoAsync(acao);
        var antes = await EstadoAsync(alvo);

        for (var i = 0; i < 5; i++)
            Assert.StartsWith("401 ERR-AUTH-001 ", await AgirAsync(acao, token, alvo, SenhaErrada, atacante));
        Assert.StartsWith("401 ERR-AUTH-001 ", await AgirAsync(acao, token, alvo, Senha, atacante));

        Assert.Equal(antes, await EstadoAsync(alvo));
        Assert.Equal(Sucesso(acao), await AgirAsync(acao, token, alvo, Senha, "198.51.100.20"));
        Assert.NotEqual(antes, await EstadoAsync(alvo));
    }

    // Rodada 3: as rotas que zeram a contagem recusam a própria conta. Se não, quem só tem a sessão erraria 4 vezes, zeraria e
    // repetiria, sem nunca bloquear a origem.
    [Theory(Timeout = 120000)]
    [InlineData("POST", "unlock", null)]
    [InlineData("PATCH", "status", """{"status":"ACTIVE","reason":"motivo do teste"}""")]
    [InlineData("PATCH", "status", """{"status":"SUSPENDED","reason":"motivo do teste"}""")]
    public async Task T014a_ZerarAPropriaContagem_409_EAOrigemTerminaBloqueada(string metodo, string rota, string? corpo)
    {
        const string atacante = "203.0.113.7";
        var (id, token) = await AgenteAsync();
        await AgenteAsync(); // outro administrador ativo: a recusa é por ser a própria conta, não por ser o último
        var alvo = await CriarAsync("PLATFORM_ADMIN");
        var codigosErrados = _factory.Services.GetRequiredService<IConnectionMultiplexer>().GetDatabase();
        await codigosErrados.StringSetAsync($"mfa:wrong:{id}", 7, TimeSpan.FromHours(1));

        for (var i = 1; i <= 8; i++)
        {
            Assert.StartsWith("401 ERR-AUTH-001 ", await AgirAsync(Temporaria, token, alvo, SenhaErrada, atacante));
            if (i % 4 != 0) continue;
            var request = new HttpRequestMessage(new HttpMethod(metodo), $"/api/v1/users/{id}/{rota}");
            if (corpo != null) request.Content = new StringContent(corpo, Encoding.UTF8, "application/json");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var response = await _client.SendAsync(request);
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
            Assert.Contains("ERR-CTX-009", await response.Content.ReadAsStringAsync());
        }

        Assert.StartsWith("401 ERR-AUTH-001 ", await AgirAsync(Temporaria, token, alvo, Senha, atacante));
        Assert.Equal("5:ACTIVE", await SqlAsync($"SELECT failed_login_attempts || ':' || status FROM user_account WHERE id = '{id}'"));
        Assert.Equal("7", (string?)await codigosErrados.StringGetAsync($"mfa:wrong:{id}"));
        Assert.Equal("0", await SqlAsync("SELECT count(*) FROM auth_audit_log WHERE event_type IN ('USER_UNLOCKED', 'USER_STATUS_CHANGED')"));

        // A sessão continua, e de outra origem a senha certa vale.
        Assert.Equal("200", await AgirAsync(Temporaria, token, alvo, Senha, "198.51.100.20"));
    }

    [Theory(Timeout = 120000)]
    [MemberData(nameof(PedemSenha))]
    public async Task T014a_ContaComum_SegueSemSenha_E400ComEla(string acao)
    {
        var (id, token) = await AgenteAsync();
        var alvo = await AlvoAsync(acao, "NONE");
        var antes = await EstadoAsync(alvo);

        Assert.StartsWith("400 ERR-VAL-001 ", await AgirAsync(acao, token, alvo, Senha));
        Assert.Equal(antes, await EstadoAsync(alvo));

        Assert.Equal(Sucesso(acao), await AgirAsync(acao, token, alvo));
        Assert.Equal("0", await SqlAsync($"SELECT failed_login_attempts FROM user_account WHERE id = '{id}'"));
    }

    // ---- Rodada 4: o acesso já cortado não volta só com a sessão ----

    // Sem a senha: null se a rota a pede quando o alvo é administrador, senão a resposta que ela dá.
    private static readonly Dictionary<string, (string? Body, string? SemSenha)> RotasSobreOutraConta = new()
    {
        // Dão, devolvem ou facilitam o acesso.
        ["POST /api/v1/users"] = ("""{"email":"nova@example.test","name":"Nova","platform_role":"PLATFORM_ADMIN"}""", null),
        ["POST /api/v1/users/{user_id}/invite"] = ("{}", null),
        ["POST /api/v1/users/{user_id}/temporary-password"] = ("{}", null),
        ["POST /api/v1/users/{user_id}/email-change"] = ("""{"new_email":"outro@example.test"}""", null),
        ["DELETE /api/v1/users/{user_id}/mfa"] = (null, null),
        ["PATCH /api/v1/users/{user_id}/status"] = ("""{"status":"ACTIVE","reason":"motivo do teste"}""", null),
        ["POST /api/v1/users/{user_id}/restore"] = (null, null),
        ["POST /api/v1/users/{user_id}/unlock"] = (null, null),
        // Corta sem volta e libera o e-mail.
        ["POST /api/v1/users/{user_id}/anonymize"] = ("{}", null),
        // Cortam. Suspender, que divide a rota com reativar, está no teste.
        ["DELETE /api/v1/users/{user_id}"] = ("{}", "204"),
        ["DELETE /api/v1/users/{user_id}/sessions"] = (null, "200"),
        ["DELETE /api/v1/users/{user_id}/sessions/{session_id}"] = (null, "204"),
        ["DELETE /api/v1/projects/{id}/access/{user_id}"] = (null, "204"),
        // Não mexem em como a conta entra.
        ["PATCH /api/v1/users/{user_id}"] = ("""{"name":"Outro Nome"}""", "200"),
        ["PUT /api/v1/projects/{id}/access/{user_id}"] = ("""{"role":"USER"}""", "200"),
        // Só o titular.
        ["POST /api/v1/users/{user_id}/email-change/confirm"] = ("""{"code":"ABCD-2345"}""", "403 ERR-CTX-007 Permissão insuficiente"),
        ["POST /api/v1/users/{user_id}/anonymization-request"] = (null, "403 ERR-CTX-007 Permissão insuficiente"),
    };

    // As outras rotas de escrita do app: não agem na conta de outra pessoa.
    private static readonly string[] RotasSemOutraConta =
    [
        // Quem entra, com a própria senha ou o próprio código.
        "POST /api/v1/auth/login", "POST /api/v1/auth/mfa/enroll", "POST /api/v1/auth/mfa/confirm", "POST /api/v1/auth/mfa/verify",
        "POST /api/v1/auth/change-password", "POST /api/v1/auth/password-reset/request", "POST /api/v1/auth/password-reset/confirm",
        "POST /api/v1/auth/invite/accept",
        // A própria sessão e o próprio segundo fator.
        "POST /api/v1/auth/refresh", "POST /api/v1/auth/logout", "POST /api/v1/auth/me/mfa/enroll", "POST /api/v1/auth/me/mfa/confirm",
        "POST /api/v1/auth/me/mfa/recovery-codes", "DELETE /api/v1/auth/me/mfa",
        // Projetos.
        "POST /api/v1/projects", "PATCH /api/v1/projects/{id}"
    ];

    // As rotas saem do app: qualquer rota de escrita nova quebra o teste até alguém a classificar em uma das duas listas.
    [Fact(Timeout = 120000)]
    public async Task T014a_TodaRotaQueEscreveEmOutraConta_EstaClassificada_EAsQueDaoAcessoPedemASenha()
    {
        // Sem método declarado, a rota aceita todos: entra como escrita.
        var rotas = _factory.Services.GetRequiredService<EndpointDataSource>().Endpoints
            .SelectMany(e => (e.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods is { Count: > 0 } metodos ? metodos : ["*"])
                .Where(m => m is not ("GET" or "HEAD"))
                .Select(m => $"{m} {(e as RouteEndpoint)?.RoutePattern.RawText ?? e.DisplayName}"));
        Assert.Equal(RotasSobreOutraConta.Keys.Concat(RotasSemOutraConta).Order(), rotas.Order());

        var (_, token) = await AgenteAsync();
        var projeto = await SqlAsync("INSERT INTO project (id, slug, name, url, icon, sort_order, status, created_at, updated_at) VALUES " +
            "(gen_random_uuid(), 'proj-teste', 'Projeto', 'https://x.example.test', '', 0, 'ACTIVE', now(), now()) RETURNING id");
        foreach (var (rota, (json, semSenha)) in RotasSobreOutraConta)
        {
            var parts = rota.Split(' ');
            var alvo = await AlvoAsync($"{parts[0]} {parts[1].Split('/')[^1]}");
            var sessao = await SqlAsync($"SELECT family_id FROM refresh_token WHERE user_id = '{alvo}'");
            var caminho = parts[1].Replace("{user_id}", $"{alvo}").Replace("{id}", projeto).Replace("{session_id}", sessao);
            var body = json == null ? null : JsonSerializer.Deserialize<Dictionary<string, object>>(json);
            var antes = await EstadoAsync(alvo);

            var resposta = await EnviarAsync(parts[0], caminho, token, body);
            Assert.True((semSenha ?? "400 ERR-VAL-001 Pedido inválido ou malformado") == resposta, $"{rota}: {resposta}");
            if (semSenha != null) continue;

            // A recusa era só pela senha.
            Assert.Equal(antes, await EstadoAsync(alvo));
            resposta = await EnviarAsync(parts[0], caminho, token, new(body ?? []) { ["current_password"] = Senha });
            Assert.True(resposta.StartsWith('2'), $"{rota}: {resposta}");
        }

        // Suspender não pede, e a senha que não é pedida é recusada.
        var suspenso = await CriarAsync("PLATFORM_ADMIN");
        Dictionary<string, object> suspender = new() { ["status"] = "SUSPENDED", ["reason"] = "motivo do teste" };
        Assert.StartsWith("400 ERR-VAL-001 ", await EnviarAsync("PATCH", $"/api/v1/users/{suspenso}/status", token, new(suspender) { ["current_password"] = Senha }));
        Assert.Equal("200", await EnviarAsync("PATCH", $"/api/v1/users/{suspenso}/status", token, suspender));
    }

    // Quem age tem só a sessão, e conhece a senha do administrador que foi cortado.
    [Theory(Timeout = 120000)]
    [InlineData(Reativar, "SUSPENDED", "403 ERR-AUTH-004 ")]
    [InlineData(Restaurar, "DELETED", "401 ERR-AUTH-001 ")]
    public async Task T014a_AdministradorCortado_NaoVoltaAEntrarSemASenhaDeQuemAge(string acao, string status, string recusa)
    {
        var (_, token) = await AgenteAsync();
        var cortado = await CriarAsync("PLATFORM_ADMIN", status, pendente: false);

        await AgirAsync(acao, token, cortado);
        await AgirAsync(acao, token, cortado, SenhaErrada);
        Assert.StartsWith(recusa, await EntrarAsync(cortado));

        // Com a senha, a volta funciona.
        Assert.Equal("200", await AgirAsync(acao, token, cortado, Senha));
        Assert.Equal("200", await EntrarAsync(cortado));
    }

    // Rodada 5: anonimizar libera o e-mail, e uma conta comum criada com ele passaria pelo dono nos projetos que o reconhecem assim.
    [Theory(Timeout = 120000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task T014a_SessaoRoubada_NaoTomaOEmailDeOutroAdministrador(bool excluirAntes)
    {
        var (_, token) = await AgenteAsync();
        var vitima = await CriarAsync("PLATFORM_ADMIN", pendente: false);
        var email = $"cred.{vitima:N}@example.test";
        Task<string> CriarImpostorAsync() => EnviarAsync("POST", "/api/v1/users", token,
            new() { ["email"] = email, ["name"] = "Impostor", ["platform_role"] = "NONE" });
        Task<string> DonosAsync() => SqlAsync($"SELECT string_agg(id::text, ',') FROM user_account WHERE email = '{email}'");

        // Excluir é corte e segue sem senha, mas não libera o e-mail.
        if (excluirAntes) Assert.Equal("204", await EnviarAsync("DELETE", $"/api/v1/users/{vitima}", token, null));
        await AgirAsync(Anonimizar, token, vitima);
        await AgirAsync(Anonimizar, token, vitima, SenhaErrada);
        var criar = await CriarImpostorAsync();
        Assert.Equal($"{vitima}", await DonosAsync());
        Assert.StartsWith("409 ERR-CTX-005 ", criar);
        Assert.StartsWith(excluirAntes ? "401 ERR-AUTH-001 " : "200", await EntrarAsync(vitima));

        // Com a senha de quem anonimiza, o e-mail fica livre.
        Assert.Equal("204", await AgirAsync(Anonimizar, token, vitima, Senha));
        Assert.Equal("201", await CriarImpostorAsync());
    }

    [Fact(Timeout = 120000)]
    public async Task T014a_ConvitePendenteDeAdministradorExcluido_NaoERestauradoNemReenviadoSemASenha()
    {
        var (_, token) = await AgenteAsync();
        var convidado = await CriarAsync("PLATFORM_ADMIN", "DELETED");

        await AgirAsync(Restaurar, token, convidado);
        await AgirAsync(Convite, token, convidado);
        Assert.Empty(_mail.Sent);
        Assert.Equal("DELETED", await SqlAsync($"SELECT status FROM user_account WHERE id = '{convidado}'"));

        // Restaurado por quem tem a senha, o convite ainda pede a dela.
        Assert.Equal("200", await AgirAsync(Restaurar, token, convidado, Senha));
        await AgirAsync(Convite, token, convidado);
        Assert.Empty(_mail.Sent);
    }

    [Fact(Timeout = 120000)]
    public async Task T014a_DestravarACada4Erros_NaoLivraAOrigemQueAdivinhaASenhaDeOutroAdministrador()
    {
        const string atacante = "203.0.113.7";
        var (_, token) = await AgenteAsync();
        var alvo = await CriarAsync("PLATFORM_ADMIN", pendente: false);
        for (var i = 1; i <= 8; i++)
        {
            await EnviarAsync("POST", "/api/v1/auth/login", null, new() { ["email"] = $"cred.{alvo:N}@example.test", ["password"] = SenhaErrada }, atacante);
            if (i % 4 == 0) await AgirAsync(Destravar, token, alvo);
        }

        Assert.StartsWith("401 ERR-AUTH-001 ", await EntrarAsync(alvo, atacante));
        Assert.Equal("200", await EntrarAsync(alvo));
    }

    /// <summary>Anota se havia trava da plataforma no banco enquanto um hash era calculado.</summary>
    private sealed class HasherQueOlhaATrava(string connectionString) : IPasswordHasher
    {
        private readonly PasswordHasher _real = new();
        public ConcurrentQueue<bool> HashComTrava { get; } = new();

        public string HashPassword(string password)
        {
            using var conn = new NpgsqlConnection(connectionString);
            conn.Open();
            using var cmd = new NpgsqlCommand("SELECT EXISTS (SELECT 1 FROM pg_locks WHERE locktype = 'advisory' AND database = (SELECT oid FROM pg_database WHERE datname = current_database()))", conn);
            HashComTrava.Enqueue((bool)cmd.ExecuteScalar()!);
            return _real.HashPassword(password);
        }

        public bool VerifyPassword(string password, string hash) => _real.VerifyPassword(password, hash);
        public void VerifyPasswordDummy(string password) => _real.VerifyPasswordDummy(password);
    }

    // O Argon2 da senha gerada e o do código custam caro: com a trava da plataforma presa, parariam quem corta acesso.
    [Theory(Timeout = 120000)]
    [InlineData(Temporaria, 1)]
    [InlineData(Email, 1)]
    [InlineData(Convite, 2)]
    [InlineData(Anonimizar, 1)]
    public async Task T014a_OHashCaroNaoRodaComATravaDaPlataformaPresa(string acao, int hashes)
    {
        var hasher = new HasherQueOlhaATrava(fixture.GetConnectionString());
        await using var factory = _factory.WithWebHostBuilder(b => b.ConfigureTestServices(s => s.AddSingleton<IPasswordHasher>(hasher)));
        _client = factory.CreateClient();
        var (_, token) = await AgenteAsync();
        var alvo = await AlvoAsync(acao);

        Assert.Equal(Sucesso(acao), await AgirAsync(acao, token, alvo, Senha));

        Assert.Equal(Enumerable.Repeat(false, hashes), hasher.HashComTrava);
    }

    // Rodada 5: se a inexistente respondesse antes dos hashes, o tempo diria qual conta comum excluída existe.
    [Fact(Timeout = 120000)]
    public async Task T014a_ReenvioDeConvite_ContaInexistenteCustaOMesmoQueAExcluida()
    {
        var hasher = new HasherQueOlhaATrava(fixture.GetConnectionString());
        await using var factory = _factory.WithWebHostBuilder(b => b.ConfigureTestServices(s => s.AddSingleton<IPasswordHasher>(hasher)));
        _client = factory.CreateClient();
        var (_, token) = await AgenteAsync();

        foreach (var alvo in new[] { await CriarAsync("NONE", "DELETED"), Guid.NewGuid() })
        {
            Assert.StartsWith("404 ERR-CTX-008 ", await AgirAsync(Convite, token, alvo));
            Assert.Equal(2, hasher.HashComTrava.Count);
            hasher.HashComTrava.Clear();
        }
    }
}
