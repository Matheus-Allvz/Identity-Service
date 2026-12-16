using System.Globalization;
using Microsoft.Extensions.Configuration;

namespace IdentityService.Modules.M01Login.UserCodes;

/// <summary>
/// TTLs dos códigos da C7 (TDD §4.5): <c>INVITE_CODE_TTL_HOURS</c> (padrão 72, 1 a 168) e
/// <c>EMAIL_CHANGE_CODE_TTL_MINUTES</c> (padrão 30, 5 a 120). Ausente → padrão; presente e inválida → a aplicação não sobe.
/// </summary>
public sealed record UserCodeTtls(TimeSpan Invite, TimeSpan EmailChange)
{
    public const string InviteVariable = "INVITE_CODE_TTL_HOURS";
    public const string EmailChangeVariable = "EMAIL_CHANGE_CODE_TTL_MINUTES";

    public static UserCodeTtls Resolve(IConfiguration configuration) => new(
        TimeSpan.FromHours(Read(configuration, InviteVariable, 72, 1, 168, "horas")),
        TimeSpan.FromMinutes(Read(configuration, EmailChangeVariable, 30, 5, 120, "minutos")));

    private static int Read(IConfiguration configuration, string name, int fallback, int min, int max, string unit)
    {
        var raw = configuration[name];
        if (raw == null)
        {
            return fallback;
        }

        if (!int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var value) || value < min || value > max)
        {
            throw new InvalidOperationException($"{name} inválida: informe um inteiro de {min} a {max} ({unit}).");
        }

        return value;
    }
}
