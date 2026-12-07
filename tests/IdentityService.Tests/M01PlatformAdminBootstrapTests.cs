using System.Diagnostics;
using System.Security.Cryptography;
using IdentityService.Modules.M01Login;
using Microsoft.Extensions.Configuration;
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
