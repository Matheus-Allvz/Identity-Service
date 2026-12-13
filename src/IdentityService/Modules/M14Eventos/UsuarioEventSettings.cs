namespace IdentityService.Modules.M14Eventos;

/// <summary>
/// C12 (ADR-24): interruptor do EV-07 <c>usuario_atualizado</c>. <c>USUARIO_EVENT_ENABLED</c> ausente ou vazio =
/// desligado (nada é gravado no outbox); aceita <c>true/false/1/0</c> (sem diferenciar maiúsculas); outro valor lança
/// <see cref="InvalidOperationException"/> citando só o nome da variável, nunca o valor.
/// </summary>
public sealed record UsuarioEventSettings(bool Enabled)
{
    public const string EnabledVariable = "USUARIO_EVENT_ENABLED";

    public static UsuarioEventSettings Resolve(IConfiguration configuration)
    {
        var raw = configuration[EnabledVariable];
        if (string.IsNullOrWhiteSpace(raw))
        {
            return new UsuarioEventSettings(false);
        }

        return raw.Trim().ToLowerInvariant() switch
        {
            "true" or "1" => new UsuarioEventSettings(true),
            "false" or "0" => new UsuarioEventSettings(false),
            _ => throw new InvalidOperationException($"{EnabledVariable} inválida: use true, false, 1 ou 0.")
        };
    }
}
