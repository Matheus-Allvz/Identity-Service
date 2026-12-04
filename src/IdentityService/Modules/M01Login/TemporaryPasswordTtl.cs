using Microsoft.Extensions.Configuration;

namespace IdentityService.Modules.M01Login;

/// <summary>Validade da senha temporária (Q-177): 72 h por padrão; TEMP_PASSWORD_TTL_HOURS aceita inteiros de 1 a 168.</summary>
public sealed record TemporaryPasswordTtl(TimeSpan Value)
{
    public const string VariableName = "TEMP_PASSWORD_TTL_HOURS";
    public const int DefaultHours = 72;
    public const int MinHours = 1;
    public const int MaxHours = 168;

    /// <summary>Ausente → 72 h. Presente e inválida → <see cref="InvalidOperationException"/> (a aplicação não sobe).</summary>
    public static TemporaryPasswordTtl Resolve(IConfiguration configuration)
    {
        var raw = configuration[VariableName];
        if (raw == null)
        {
            return new TemporaryPasswordTtl(TimeSpan.FromHours(DefaultHours));
        }

        if (!int.TryParse(raw, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var hours)
            || hours is < MinHours or > MaxHours)
        {
            throw new InvalidOperationException(
                $"{VariableName} inválida: informe um inteiro de {MinHours} a {MaxHours} (horas).");
        }

        return new TemporaryPasswordTtl(TimeSpan.FromHours(hours));
    }
}
