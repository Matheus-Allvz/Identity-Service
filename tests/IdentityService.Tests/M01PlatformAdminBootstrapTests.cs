using System.Diagnostics;
using System.Security.Cryptography;
using IdentityService.Modules.M01Login;
using Microsoft.Extensions.Configuration;
using System.Net;
using System.Text;
using System.Text.Json;
using IdentityService.Modules.M00Transversal.Auth;
using IdentityService.Modules.M11Esquema;
using IdentityService.Tests.Fixtures;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace IdentityService.Tests;

/// <summary>NEW-10: primeiro admin da plataforma pelo serviço (analisador de hash, subcomando e, nas próximas tarefas, a criação).</summary>
[Trait("Fase", "NEW10")]
public class M01PlatformAdminBootstrapTests
{
    private static string Salt(int bytes = 16) => Convert.ToBase64String(RandomNumberGenerator.GetBytes(bytes));

    private static string Phc(string salt, string hash, string parameters = "m=19456,t=2,p=1", string version = "v=19", string algorithm = "argon2id")
        => $"${algorithm}${version}${parameters}${salt}${hash}";

    [Fact]
    public void T002_TryParse_AceitaSomenteOFormatoDoBanco()
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var digest = RandomNumberGenerator.GetBytes(32);
        var valid = Phc(Convert.ToBase64String(salt), Convert.ToBase64String(digest));

        Assert.True(PasswordHasher.TryParse(valid, out var parsedSalt, out var parsedHash));
        Assert.Equal(salt, parsedSalt);
        Assert.Equal(digest, parsedHash);

        var goodSalt = Salt();
        var goodHash = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        string?[] rejected =
        [
            null,
            "",
            "   ",
            "texto qualquer",
            $"argon2id$v=19$m=19456,t=2,p=1${goodSalt}${goodHash}",                      // sem o "$" inicial
            $"$argon2i$v=19$m=19456,t=2,p=1${goodSalt}${goodHash}",                      // algoritmo diferente
            $"$argon2id$v=16$m=19456,t=2,p=1${goodSalt}${goodHash}",                     // versão diferente
            Phc(goodSalt, goodHash, parameters: "m=65536,t=2,p=1"),                      // memória diferente
            Phc(goodSalt, goodHash, parameters: "m=19456,t=3,p=1"),                      // iterações diferentes
            Phc(goodSalt, goodHash, parameters: "m=19456,t=2,p=2"),                      // paralelismo diferente
            $"$argon2id$v=19$m=19456,t=2,p=1${goodSalt}",                                // faltam partes
            $"$argon2id$v=19$m=19456,t=2,p=1${goodSalt}${goodHash}$extra",               // partes demais
            Phc("***não-é-base64***", goodHash),                                         // sal não decodifica
            Phc(goodSalt, "###"),                                                        // hash não decodifica
            Phc("", goodHash),                                                           // sal vazio
            Phc(goodSalt, ""),                                                           // hash vazio
            Phc(Salt(8), goodHash),                                                      // sal curto (8 bytes)
            Phc(Salt(17), goodHash),                                                     // sal longo
            Phc(goodSalt, Convert.ToBase64String(RandomNumberGenerator.GetBytes(1))),    // hash truncado (1 byte)
            Phc(goodSalt, Convert.ToBase64String(RandomNumberGenerator.GetBytes(31))),   // hash 1 byte mais curto
            Phc(goodSalt, Convert.ToBase64String(RandomNumberGenerator.GetBytes(33)))    // hash mais longo
        ];

        foreach (var candidate in rejected)
        {
            var ok = true;
            var exception = Record.Exception(() => ok = PasswordHasher.TryParse(candidate, out _, out _));
            Assert.Null(exception); // nunca lança
            Assert.False(ok, $"deveria recusar: {candidate}");
        }

        // O Verify existente mantém o comportamento: formato inválido é falso, sem exceção.
        var hasher = new PasswordHasher();
        Assert.False(hasher.VerifyPassword("qualquer", "texto qualquer"));
        Assert.False(hasher.VerifyPassword("qualquer", ""));
        var hash = hasher.HashPassword("Senha#Teste-123");
        Assert.True(hasher.VerifyPassword("Senha#Teste-123", hash));
        Assert.False(hasher.VerifyPassword("outra-senha", hash));
        Assert.True(PasswordHasher.TryParse(hash, out _, out _));
    }

    [Fact]
    public void T002_HashPassword_GeraHashQueOVerifyAceita()
    {
        var password = "Senha#Gerada-" + Guid.NewGuid().ToString("N");

        var output = new StringWriter();
        var error = new StringWriter();
        var code = HashPasswordCommand.Run(new StringReader(password + "\r\n"), output, error, interactive: false);

        Assert.Equal(0, code);
        var hash = output.ToString().Trim();
        Assert.True(new PasswordHasher().VerifyPassword(password, hash));
        Assert.True(PasswordHasher.TryParse(hash, out _, out _));
        // Só o hash na saída: sem a senha, em nenhum dos dois fluxos.
        Assert.DoesNotContain(password, output.ToString());
        Assert.DoesNotContain(password, error.ToString());
        Assert.Equal(string.Empty, error.ToString());

        // Dois usos geram hashes diferentes (sal aleatório) para a mesma senha.
        var again = new StringWriter();
        HashPasswordCommand.Run(new StringReader(password), again, new StringWriter(), interactive: false);
        Assert.NotEqual(hash, again.ToString().Trim());

        // Sem senha: erro, nada na saída.
        var emptyOut = new StringWriter();
        var emptyErr = new StringWriter();
        Assert.Equal(1, HashPasswordCommand.Run(new StringReader(string.Empty), emptyOut, emptyErr, interactive: false));
        Assert.Equal(string.Empty, emptyOut.ToString());
        Assert.NotEqual(string.Empty, emptyErr.ToString());

        // Com terminal: lê sem eco pela função de leitura oculta (o pedido de senha vai para o stderr).
        var ttyOut = new StringWriter();
        var ttyErr = new StringWriter();
        Assert.Equal(0, HashPasswordCommand.Run(TextReader.Null, ttyOut, ttyErr, interactive: true, readHidden: () => password));
        Assert.True(new PasswordHasher().VerifyPassword(password, ttyOut.ToString().Trim()));
        Assert.DoesNotContain(password, ttyErr.ToString());
    }

    [Fact(Timeout = 60000)]
    public async Task T002_HashPassword_ProcessoReal_PorPipe_NaoSobeOServidor()
    {
        var password = "Senha#Pipe-" + Guid.NewGuid().ToString("N");
        var psi = new ProcessStartInfo("dotnet", $"\"{typeof(Program).Assembly.Location}\" {HashPasswordCommand.Name}")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        // Sem variáveis de banco: se o servidor tentasse subir, falharia com a mensagem de variáveis obrigatórias.
        psi.Environment["ASPNETCORE_ENVIRONMENT"] = "Testing";

        using var process = Process.Start(psi)!;
        await process.StandardInput.WriteLineAsync(password);
        process.StandardInput.Close();
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        Assert.True(process.WaitForExit(30000), "o subcomando deveria sair sozinho");

        Assert.Equal(0, process.ExitCode);
        var hash = (await stdout).Trim();
        Assert.True(new PasswordHasher().VerifyPassword(password, hash));
        Assert.DoesNotContain(password, hash);
        Assert.DoesNotContain(password, await stderr);
    }

    // ---- T-003: leitura e validação das variáveis ----

    private static Microsoft.Extensions.Configuration.IConfiguration Config(params (string Key, string? Value)[] values)
        => new Microsoft.Extensions.Configuration.ConfigurationBuilder()
            .AddInMemoryCollection(values.ToDictionary(v => v.Key, v => v.Value)).Build();

    private static string NewHash() => new PasswordHasher().HashPassword("Senha#Teste-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void AC_001_4_Email_NormalizadoEmMinusculasSemEspacos()
    {
        var result = PlatformAdminBootstrapSettings.Resolve(Config(
            (PlatformAdminBootstrapSettings.EmailVariable, "  Admin.Plataforma@Exemplo.COM.br \t"),
            (PlatformAdminBootstrapSettings.PasswordHashVariable, NewHash())));

        Assert.Equal(PlatformAdminBootstrapStatus.Valid, result.Status);
        Assert.Equal("admin.plataforma@exemplo.com.br", result.Email);
        // Sem nome: valor padrão (AC-001.5).
        Assert.Equal("Administrador da plataforma", result.Name);
    }

    [Fact]
    public void T003_Configuracao_ClassificaSemVariaveisValidaEInvalida()
    {
        var hash = NewHash();
        const string E = PlatformAdminBootstrapSettings.EmailVariable;
        const string H = PlatformAdminBootstrapSettings.PasswordHashVariable;
        const string N = PlatformAdminBootstrapSettings.NameVariable;

        // Sem as variáveis obrigatórias: "sem variáveis", sem erro (o nome sozinho não conta; branco = ausente).
        foreach (var config in new[]
        {
            Config(),
            Config((N, "Alguém")),
            Config((E, ""), (H, "  ")),
            Config((E, null), (H, null))
        })
        {
            var result = PlatformAdminBootstrapSettings.Resolve(config);
            Assert.Equal(PlatformAdminBootstrapStatus.NotConfigured, result.Status);
            Assert.Empty(result.Problems);
            Assert.False(result.IsValid);
        }

        // Válida, com nome informado (trim aplicado).
        var valid = PlatformAdminBootstrapSettings.Resolve(Config((E, "a@b.co"), (H, hash), (N, "  Fulana de Tal  ")));
        Assert.Equal(PlatformAdminBootstrapStatus.Valid, valid.Status);
        Assert.Equal("Fulana de Tal", valid.Name);
        Assert.Equal(hash, valid.PasswordHash);
        Assert.True(valid.IsValid);

        // Nome nos limites (2 e 160 após o trim) é aceito.
        Assert.True(PlatformAdminBootstrapSettings.Resolve(Config((E, "a@b.co"), (H, hash), (N, " ab "))).IsValid);
        Assert.True(PlatformAdminBootstrapSettings.Resolve(Config((E, "a@b.co"), (H, hash), (N, new string('x', 160)))).IsValid);

        // Inválidas: cada caso cita o NOME da variável e nunca o valor.
        const string secretEmail = "pessoa.sigilosa@exemplo.test";
        const string secretName = "Nome Sigiloso Da Pessoa";
        var cases = new (Microsoft.Extensions.Configuration.IConfiguration Config, string Variable)[]
        {
            (Config((E, "a@b.co")), H),                                              // só o e-mail
            (Config((H, hash)), E),                                                  // só o hash
            (Config((E, "isto-nao-e-email"), (H, hash)), E),
            (Config((E, "a@b"), (H, hash)), E),                                      // curto demais (4)
            (Config((E, new string('a', 320) + "@x.co"), (H, hash)), E),             // longo demais
            (Config((E, secretEmail), (H, "$argon2id$v=19$m=65536,t=2,p=1$c2Fs$aGFzaA")), H),   // parâmetros diferentes
            (Config((E, secretEmail), (H, "texto")), H),
            (Config((E, secretEmail), (H, "$argon2id$v=19$m=19456,t=2,p=1$" + Salt() + "$" + Convert.ToBase64String(RandomNumberGenerator.GetBytes(1)))), H), // hash truncado
            (Config((E, secretEmail), (H, hash), (N, "x")), N),                      // nome curto
            (Config((E, secretEmail), (H, hash), (N, secretName + new string('y', 160))), N) // nome longo
        };

        foreach (var (config, variable) in cases)
        {
            var result = PlatformAdminBootstrapSettings.Resolve(config);
            Assert.Equal(PlatformAdminBootstrapStatus.Invalid, result.Status);
            Assert.Contains(result.Problems, p => p.Variable == variable);
            Assert.Null(result.Email);
            Assert.Null(result.PasswordHash);

            var text = result.Describe();
            Assert.Contains(variable, text);
            Assert.DoesNotContain(secretEmail, text);
            Assert.DoesNotContain(secretName, text);
            Assert.DoesNotContain("argon2id$v=19$m=65536", text);
            Assert.DoesNotContain(hash, text);
        }
    }
}

/// <summary>NEW-10 (T-004): criação do primeiro admin na subida, com subida real, banco e Redis reais.</summary>
[Trait("Fase", "NEW10")]
[Collection("SharedContainers")]
public class M01PlatformAdminBootstrapE2ETests
{
    private readonly TestcontainersFixture _fixture;
    private readonly TestSigningKey _signingKey = new("key-2026-01");

    public M01PlatformAdminBootstrapE2ETests(TestcontainersFixture fixture)
    {
        _fixture = fixture;
    }

    private const string E = PlatformAdminBootstrapSettings.EmailVariable;
    private const string H = PlatformAdminBootstrapSettings.PasswordHashVariable;
    private const string N = PlatformAdminBootstrapSettings.NameVariable;

    // Banco novo e migrado por teste: nenhuma conta de outro teste interfere na contagem de admins.
    private async Task<string> NewDatabaseAsync()
    {
        var master = _fixture.GetConnectionString();
        var name = $"identity_boot_{Guid.NewGuid():N}";
        await ExecAsync(master, $"CREATE DATABASE \"{name}\"");
        var cs = new NpgsqlConnectionStringBuilder(master) { Database = name }.ConnectionString;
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

    private WebApplicationFactory<Program> CreateFactory(string connectionString, params (string Key, string? Value)[] settings) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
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
        });

    private static string NewPassword() => "Senha#Admin-" + Guid.NewGuid().ToString("N");

    private static Task<HttpResponseMessage> LoginAsync(HttpClient client, string email, string password) =>
        client.PostAsync("/api/v1/auth/login",
            new StringContent(JsonSerializer.Serialize(new { email, password }), Encoding.UTF8, "application/json"));

    private static Task<string> AdminCount(string cs) =>
        ScalarAsync(cs, "SELECT count(*) FROM user_account WHERE platform_role = 'PLATFORM_ADMIN'");

    private static Task<string> BootstrapAuditCount(string cs) =>
        ScalarAsync(cs, "SELECT count(*) FROM auth_audit_log WHERE event_type = 'USER_CREATED' AND metadata->>'origin' = 'bootstrap'");

    [Fact(Timeout = 120000)]
    public async Task AC_001_1_SemAdminComVariaveisValidas_CriaPlatformAdmin()
    {
        var cs = await NewDatabaseAsync();
        var hash = new PasswordHasher().HashPassword(NewPassword());
        await using var factory = CreateFactory(cs, (E, "  Primeiro.Admin@Exemplo.test "), (H, hash), (N, "Fulana Admin"));
        _ = factory.CreateClient();

        Assert.Equal("1", await AdminCount(cs));
        var row = await ScalarAsync(cs,
            "SELECT email||'|'||name||'|'||status||'|'||platform_role||'|'||must_change_password::text||'|'||coalesce(temporary_password_expires_at::text,'null')||'|'||(password_hash = '" + hash + "')::text " +
            "FROM user_account WHERE platform_role = 'PLATFORM_ADMIN'");
        Assert.Equal("primeiro.admin@exemplo.test|Fulana Admin|ACTIVE|PLATFORM_ADMIN|false|null|true", row);
    }

    [Fact(Timeout = 120000)]
    public async Task AC_001_2_ContaCriada_LoginComASenhaDoHash_200()
    {
        var cs = await NewDatabaseAsync();
        var password = NewPassword();
        await using var factory = CreateFactory(cs, (E, "login.admin@exemplo.test"), (H, new PasswordHasher().HashPassword(password)));
        var client = factory.CreateClient();

        var ok = await LoginAsync(client, "login.admin@exemplo.test", password);
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        var wrong = await LoginAsync(client, "login.admin@exemplo.test", password + "x");
        Assert.NotEqual(HttpStatusCode.OK, wrong.StatusCode);
    }

    [Fact(Timeout = 120000)]
    public async Task AC_001_3_ContaCriada_SemVinculoATenant()
    {
        var cs = await NewDatabaseAsync();
        await using var factory = CreateFactory(cs, (E, "sem.tenant@exemplo.test"), (H, new PasswordHasher().HashPassword(NewPassword())));
        _ = factory.CreateClient();

        Assert.Equal("1", await AdminCount(cs));
        Assert.Equal("0", await ScalarAsync(cs, "SELECT count(*) FROM tenant_member"));
    }

    [Fact(Timeout = 120000)]
    public async Task AC_001_5_SemNome_GravaNomePadrao()
    {
        var cs = await NewDatabaseAsync();
        await using var factory = CreateFactory(cs, (E, "sem.nome@exemplo.test"), (H, new PasswordHasher().HashPassword(NewPassword())));
        _ = factory.CreateClient();

        Assert.Equal("Administrador da plataforma",
            await ScalarAsync(cs, "SELECT name FROM user_account WHERE platform_role = 'PLATFORM_ADMIN'"));
    }

    [Fact(Timeout = 120000)]
    public async Task AC_002_1_JaExisteAdmin_NaoCriaNemAltera()
    {
        var cs = await NewDatabaseAsync();
        var originalHash = new PasswordHasher().HashPassword(NewPassword());
        // Admin existente, em qualquer status (aqui, suspenso).
        await ExecAsync(cs,
            "INSERT INTO user_account (id, email, password_hash, name, status, platform_role, failed_login_attempts, must_change_password, created_at, updated_at) " +
            $"VALUES (gen_random_uuid(), 'antigo.admin@exemplo.test', '{originalHash}', 'Admin Antigo', 'SUSPENDED', 'PLATFORM_ADMIN', 0, false, now(), now())");

        await using var factory = CreateFactory(cs, (E, "novo.admin@exemplo.test"), (H, new PasswordHasher().HashPassword(NewPassword())));
        _ = factory.CreateClient();

        Assert.Equal("1", await AdminCount(cs));
        Assert.Equal("1", await ScalarAsync(cs, "SELECT count(*) FROM user_account"));
        Assert.Equal("antigo.admin@exemplo.test|SUSPENDED|true",
            await ScalarAsync(cs, $"SELECT email||'|'||status||'|'||(password_hash = '{originalHash}')::text FROM user_account"));
        Assert.Equal("0", await BootstrapAuditCount(cs));
    }

    [Fact(Timeout = 120000)]
    public async Task AC_002_2_SemVariaveis_NaoCriaESegueComoHoje()
    {
        var cs = await NewDatabaseAsync();
        await using var factory = CreateFactory(cs);
        var client = factory.CreateClient();

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/.well-known/jwks.json")).StatusCode);
        Assert.Equal("0", await ScalarAsync(cs, "SELECT count(*) FROM user_account"));
        Assert.Equal("0", await BootstrapAuditCount(cs));
    }

    [Fact(Timeout = 180000)]
    public async Task AC_002_4_Reinicio_NaoCriaNemTrocaHash()
    {
        var cs = await NewDatabaseAsync();
        var firstHash = new PasswordHasher().HashPassword(NewPassword());
        await using (var first = CreateFactory(cs, (E, "reinicio@exemplo.test"), (H, firstHash)))
        {
            _ = first.CreateClient();
        }

        // Reinício com as variáveis ainda definidas, até com outro hash: nada é criado nem trocado.
        await using (var second = CreateFactory(cs, (E, "reinicio@exemplo.test"), (H, new PasswordHasher().HashPassword(NewPassword()))))
        {
            _ = second.CreateClient();
        }

        Assert.Equal("1", await AdminCount(cs));
        Assert.Equal("true", await ScalarAsync(cs, $"SELECT (password_hash = '{firstHash}')::text FROM user_account"));
        Assert.Equal("1", await BootstrapAuditCount(cs));
    }

    [Fact(Timeout = 180000)]
    public async Task AC_003_1_DuasInstanciasJuntas_UmaContaDeAdmin()
    {
        var cs = await NewDatabaseAsync();
        var hash = new PasswordHasher().HashPassword(NewPassword());
        await using var a = CreateFactory(cs, (E, "corrida@exemplo.test"), (H, hash));
        await using var b = CreateFactory(cs, (E, "corrida@exemplo.test"), (H, hash));

        // As duas sobem juntas, sem erro.
        await Task.WhenAll(Task.Run(() => a.CreateClient()), Task.Run(() => b.CreateClient()));

        Assert.Equal("1", await AdminCount(cs));
        Assert.Equal("1", await BootstrapAuditCount(cs));
    }

    [Fact(Timeout = 120000)]
    public async Task AC_003_2_PerdeACorrida_TrataComoJaExisteEUmaAuditoria()
    {
        var cs = await NewDatabaseAsync();
        var settings = Configuration((E, "perde@exemplo.test"), (H, new PasswordHasher().HashPassword(NewPassword())));
        var services = BuildServices(cs);

        // Outro processo (sem a trava) grava um admin com o mesmo e-mail depois das verificações e antes da gravação:
        // a gravação perde com 23505, o bootstrapper refaz a verificação em outra transação e trata como "já existe".
        var result = await PlatformAdminBootstrapper.RunAsync(services, settings, NullLogger.Instance, afterChecks: () =>
            ExecAsync(cs,
                "INSERT INTO user_account (id, email, password_hash, name, status, platform_role, failed_login_attempts, must_change_password, created_at, updated_at) " +
                $"VALUES (gen_random_uuid(), 'perde@exemplo.test', '{new PasswordHasher().HashPassword(NewPassword())}', 'Outro Processo', 'ACTIVE', 'PLATFORM_ADMIN', 0, false, now(), now())"));

        Assert.Equal(PlatformAdminBootstrapOutcome.AlreadyExists, result.Outcome);
        Assert.Equal("1", await AdminCount(cs));
        Assert.Equal("1", await ScalarAsync(cs, "SELECT count(*) FROM user_account"));
        // O perdedor não deixa auditoria nem conta parcial (a transação foi desfeita).
        Assert.Equal("0", await BootstrapAuditCount(cs));
    }

    [Fact(Timeout = 120000)]
    public async Task AC_004_2_Criacao_GravaAuditoriaSemDadosPessoais()
    {
        var cs = await NewDatabaseAsync();
        const string email = "auditoria.sigilosa@exemplo.test";
        const string name = "Nome Sigiloso Do Admin";
        var hash = new PasswordHasher().HashPassword(NewPassword());
        await using var factory = CreateFactory(cs, (E, email), (H, hash), (N, name));
        _ = factory.CreateClient();

        var userId = await ScalarAsync(cs, "SELECT id::text FROM user_account WHERE platform_role = 'PLATFORM_ADMIN'");
        Assert.Equal("1", await ScalarAsync(cs, "SELECT count(*) FROM auth_audit_log WHERE event_type = 'USER_CREATED'"));
        var audit = await ScalarAsync(cs,
            "SELECT (user_id::text)||'|'||coalesce(actor_user_id::text,'null')||'|'||coalesce(tenant_id::text,'null')||'|'||coalesce(group_id::text,'null')||'|'||ip_address::text||'|'||(correlation_id <> '00000000-0000-0000-0000-000000000000')::text " +
            "FROM auth_audit_log WHERE event_type = 'USER_CREATED'");
        Assert.Equal($"{userId}|null|null|null|0.0.0.0|true", audit);

        var everything = await ScalarAsync(cs, "SELECT row_to_json(a)::text FROM auth_audit_log a WHERE event_type = 'USER_CREATED'");
        Assert.DoesNotContain(email, everything);
        Assert.DoesNotContain("sigiloso", everything, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(hash, everything);
        Assert.DoesNotContain("argon2", everything);
    }

    [Fact(Timeout = 120000)]
    public async Task AC_004_3_Auditoria_DistingueCriadoPelaSubida()
    {
        var cs = await NewDatabaseAsync();
        await using var factory = CreateFactory(cs, (E, "origem@exemplo.test"), (H, new PasswordHasher().HashPassword(NewPassword())));
        _ = factory.CreateClient();

        var metadata = await ScalarAsync(cs, "SELECT metadata::text FROM auth_audit_log WHERE event_type = 'USER_CREATED'");
        using var doc = JsonDocument.Parse(metadata);
        Assert.Equal("bootstrap", doc.RootElement.GetProperty("origin").GetString());
        Assert.Single(doc.RootElement.EnumerateObject());
        // Criada pela subida, e não por um administrador: sem ator.
        Assert.Equal("null", await ScalarAsync(cs, "SELECT coalesce(actor_user_id::text,'null') FROM auth_audit_log WHERE event_type = 'USER_CREATED'"));
    }

    [Fact(Timeout = 120000)]
    public async Task AC_004_4_Criacao_NaoGravaEventoNaOutbox()
    {
        var cs = await NewDatabaseAsync();
        await using var factory = CreateFactory(cs, (E, "sem.evento@exemplo.test"), (H, new PasswordHasher().HashPassword(NewPassword())));
        _ = factory.CreateClient();

        Assert.Equal("1", await AdminCount(cs));
        Assert.Equal("0", await ScalarAsync(cs, "SELECT count(*) FROM outbox_message"));
    }

    // Usuário de aplicação sem privilégio próprio nas tabelas (só membro de identity_app, sem herdar os privilégios, como o svc_usuarios na AWS),
    // sem CREATE no schema e sem BYPASSRLS: a criação só funciona se o serviço fizer SET ROLE identity_app e não tentar DDL.
    private async Task<string> ProbeConnectionStringAsync(string adminCs)
    {
        var role = $"probe_{Guid.NewGuid():N}";
        await ExecAsync(adminCs,
            $"CREATE ROLE {role} LOGIN PASSWORD 'probe-test-pwd' NOSUPERUSER NOCREATEDB NOBYPASSRLS NOINHERIT; " +
            $"GRANT identity_app TO {role}; GRANT USAGE ON SCHEMA public TO {role}; " +
            $"GRANT SELECT ON \"__EFMigrationsHistory\" TO {role};");
        return new NpgsqlConnectionStringBuilder(adminCs) { Username = role, Password = "probe-test-pwd", Pooling = false }.ConnectionString;
    }

    [Fact(Timeout = 120000)]
    public async Task AC_005_1_AutoMigrateFalse_SemPendentes_CriaSemDdl()
    {
        var adminCs = await NewDatabaseAsync();
        var probeCs = await ProbeConnectionStringAsync(adminCs);
        var tablesBefore = await ScalarAsync(adminCs, "SELECT count(*) FROM information_schema.tables WHERE table_schema = 'public'");

        await using var factory = CreateFactory(probeCs, ("AUTO_MIGRATE", "false"),
            (E, "sem.ddl@exemplo.test"), (H, new PasswordHasher().HashPassword(NewPassword())));
        _ = factory.CreateClient();

        Assert.Equal("1", await AdminCount(adminCs));
        Assert.Equal(tablesBefore, await ScalarAsync(adminCs, "SELECT count(*) FROM information_schema.tables WHERE table_schema = 'public'"));
        Assert.Equal("3", await ScalarAsync(adminCs, "SELECT count(*) FROM \"__EFMigrationsHistory\""));
    }

    [Fact(Timeout = 120000)]
    public async Task AC_005_2_Criacao_UsaIdentityAppSemBypassRls()
    {
        var adminCs = await NewDatabaseAsync();
        var probeCs = await ProbeConnectionStringAsync(adminCs);

        // O usuário da conexão não tem privilégio próprio na tabela: sem SET ROLE identity_app a gravação seria negada.
        await Assert.ThrowsAsync<PostgresException>(() => ExecAsync(probeCs, "SELECT 1 FROM user_account LIMIT 1"));
        Assert.Equal("false", await ScalarAsync(adminCs, "SELECT rolbypassrls::text FROM pg_roles WHERE rolname = 'identity_app'"));

        var services = BuildServices(probeCs);
        var result = await PlatformAdminBootstrapper.RunAsync(
            services,
            Configuration((E, "identity.app@exemplo.test"), (H, new PasswordHasher().HashPassword(NewPassword()))),
            NullLogger.Instance);

        Assert.Equal(PlatformAdminBootstrapOutcome.Created, result.Outcome);
        Assert.Equal("1", await AdminCount(adminCs));
    }

    private static Microsoft.Extensions.Configuration.IConfiguration Configuration(params (string Key, string? Value)[] values)
        => new Microsoft.Extensions.Configuration.ConfigurationBuilder()
            .AddInMemoryCollection(values.ToDictionary(v => v.Key, v => v.Value)).Build();

    // Provedor mínimo, igual ao do serviço no que o bootstrapper usa: contexto de autorização, auditoria e o DbContext com RLS.
    private IServiceProvider BuildServices(string connectionString)
    {
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(TimeProvider.System);
        services.AddLogging();
        services.AddScoped<IAuthContext, AuthContext>();
        services.AddScoped<IdentityService.Modules.M00Transversal.Audit.IAuditLog, IdentityService.Modules.M00Transversal.Audit.AuditLog>();
        services.AddSingleton<IdentityService.Modules.M13Isolamento.Interface.ITenantIsolation, IdentityService.Modules.M13Isolamento.TenantIsolation>();
        services.AddDbContext<IdentityService.Modules.M11Esquema.Persistence.IdentityDbContext>((sp, options) =>
        {
            var isolation = sp.GetRequiredService<IdentityService.Modules.M13Isolamento.Interface.ITenantIsolation>();
            options.UseNpgsql(connectionString)
                .UseSnakeCaseNamingConvention()
                .AddInterceptors(isolation.CreateInterceptors(sp));
        });
        return services.BuildServiceProvider();
    }
}
