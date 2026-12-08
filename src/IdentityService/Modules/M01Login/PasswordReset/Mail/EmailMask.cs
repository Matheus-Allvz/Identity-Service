namespace IdentityService.Modules.M01Login.PasswordReset.Mail;

/// <summary>
/// NEW-13 (ADR-18 §2.7): e-mail mascarado para log, no formato <c>j***@d***.dev</c>: a primeira letra do usuário, a
/// primeira do domínio e o sufixo final. Nunca devolve o e-mail completo; entrada sem <c>@</c> vira <c>***</c>.
/// </summary>
public static class EmailMask
{
    public static string Mask(string? email)
    {
        if (string.IsNullOrWhiteSpace(email))
        {
            return "***";
        }

        var trimmed = email.Trim();
        var at = trimmed.LastIndexOf('@');
        if (at <= 0 || at == trimmed.Length - 1)
        {
            return "***";
        }

        var local = trimmed[..at];
        var domain = trimmed[(at + 1)..];
        var lastDot = domain.LastIndexOf('.');
        var maskedDomain = lastDot > 0 && lastDot < domain.Length - 1
            ? $"{domain[0]}***{domain[lastDot..]}"
            : $"{domain[0]}***";

        return $"{local[0]}***@{maskedDomain}";
    }
}
