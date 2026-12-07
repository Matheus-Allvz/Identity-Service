using System.Diagnostics;
using System.Security.Cryptography;
using IdentityService.Modules.M01Login;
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
            Phc(goodSalt, "")                                                            // hash vazio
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
}
