using IdentityService.Modules.M00Transversal.Errors;

namespace IdentityService.Modules.M01Login;

/// <summary>
/// Subcomando <c>hash-password</c> da imagem: lê a senha da entrada padrão e imprime só o hash Argon2id, para gerar
/// o valor de <c>PLATFORM_ADMIN_BOOTSTRAP_PASSWORD_HASH</c> sem que a senha passe por argumento, variável de ambiente
/// ou log. Sem terminal (pipe, <c>docker run -i</c>) lê uma linha; com terminal, lê sem eco.
/// </summary>
public static class HashPasswordCommand
{
    public const string Name = "hash-password";

    /// <summary>Devolve o código de saída: 0 com o hash em <paramref name="output"/>; 1 sem senha ou com senha que o login recusaria.</summary>
    public static int Run(TextReader input, TextWriter output, TextWriter error, bool interactive, Func<string?>? readHidden = null)
    {
        string? password;
        if (interactive)
        {
            error.Write("Senha (sem eco): ");
            password = (readHidden ?? ReadHiddenFromConsole)();
            error.WriteLine();
        }
        else
        {
            password = input.ReadLine();
        }

        password = password?.TrimEnd('\r', '\n');
        if (string.IsNullOrEmpty(password))
        {
            error.WriteLine("hash-password: informe a senha pela entrada padrão (uma linha, não vazia).");
            return 1;
        }

        try
        {
            CredentialFormat.ValidatePasswordPolicy(password);
        }
        catch (ApiErrorException)
        {
            error.WriteLine("hash-password: senha fora da política, o login a recusaria: 12 a 128 caracteres, com maiúscula, minúscula, dígito e caractere especial.");
            return 1;
        }

        output.WriteLine(new PasswordHasher().HashPassword(password));
        return 0;
    }

    /// <summary>Ponto de entrada do processo: usa o console real.</summary>
    public static int RunWithConsole() =>
        Run(Console.In, Console.Out, Console.Error, interactive: !Console.IsInputRedirected);

    private static string? ReadHiddenFromConsole()
    {
        var buffer = new System.Text.StringBuilder();
        while (true)
        {
            var key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter)
            {
                return buffer.ToString();
            }

            if (key.Key == ConsoleKey.Backspace)
            {
                if (buffer.Length > 0)
                {
                    buffer.Length--;
                }

                continue;
            }

            if (!char.IsControl(key.KeyChar))
            {
                buffer.Append(key.KeyChar);
            }
        }
    }
}
