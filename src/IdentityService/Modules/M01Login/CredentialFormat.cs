using System.Net.Mail;
using System.Text.RegularExpressions;
using IdentityService.Modules.M00Transversal.Errors;

namespace IdentityService.Modules.M01Login;

/// <summary>Validação de formato de e-mail e política de senha, compartilhada pelo login (EP-01) e pela troca de senha (EP-16).</summary>
public static partial class CredentialFormat
{
    // Controle, formatação, espaço de qualquer tipo, código sem letra e as "letras" que não desenham nada.
    [GeneratedRegex(@"[\p{C}\p{Z}\u034F\u115F\u1160\u17B4\u17B5\u180B-\u180D\u180F\u2800\u3164\uFE00-\uFE0F\uFFA0]")]
    private static partial Regex Invisible();

    /// <summary>
    /// E-mail que ainda não é de conta nenhuma (criar conta, trocar o e-mail): além de <see cref="ValidateEmail"/>, recusa o que não se
    /// vê, para dois endereços iguais na tela não serem contas diferentes. Quem já tem conta assim continua entrando.
    /// </summary>
    public static string ValidateNewEmail(string rawEmail)
    {
        var email = ValidateEmail(rawEmail);
        return Invisible().IsMatch(email)
            ? throw new ApiErrorException("ERR-VAL-003", "Formato de e-mail ou política de palavra-passe violada")
            : email;
    }

    /// <summary>Trim, 5 a 320 caracteres, endereço válido e igual ao interpretado. Devolve o e-mail aparado (sem normalizar caixa).</summary>
    public static string ValidateEmail(string rawEmail)
    {
        var trimmedEmail = rawEmail.Trim();
        if (trimmedEmail.Length is < 5 or > 320)
        {
            throw new ApiErrorException("ERR-VAL-003", "Formato de e-mail ou política de palavra-passe violada");
        }

        if (!MailAddress.TryCreate(trimmedEmail, out var parsedAddress) || parsedAddress.Address != trimmedEmail)
        {
            throw new ApiErrorException("ERR-VAL-003", "Formato de e-mail ou política de palavra-passe violada");
        }

        return trimmedEmail;
    }

    /// <summary>Sem trim: 12 a 128 caracteres e 4 classes ([A-Z], [a-z], [0-9], especial).</summary>
    public static void ValidatePasswordPolicy(string rawPassword)
    {
        if (rawPassword.Length is < 12 or > 128)
        {
            throw new ApiErrorException("ERR-VAL-003", "Formato de e-mail ou política de palavra-passe violada");
        }

        var hasUpper = rawPassword.Any(char.IsUpper);
        var hasLower = rawPassword.Any(char.IsLower);
        var hasDigit = rawPassword.Any(char.IsDigit);
        var hasSpecial = rawPassword.Any(c => !char.IsLetterOrDigit(c));

        if (!hasUpper || !hasLower || !hasDigit || !hasSpecial)
        {
            throw new ApiErrorException("ERR-VAL-003", "Formato de e-mail ou política de palavra-passe violada");
        }
    }
}
