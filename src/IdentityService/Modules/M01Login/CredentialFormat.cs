using System.Net.Mail;
using IdentityService.Modules.M00Transversal.Errors;

namespace IdentityService.Modules.M01Login;

/// <summary>Validação de formato de e-mail e política de senha, compartilhada pelo login (EP-01) e pela troca de senha (EP-16).</summary>
public static class CredentialFormat
{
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
