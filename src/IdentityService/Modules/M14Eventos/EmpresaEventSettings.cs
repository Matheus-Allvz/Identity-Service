namespace IdentityService.Modules.M14Eventos;

/// <summary>
/// NEW-12 (ADR-17 §2): interruptores do EV-06 <c>empresa_atualizada</c>. <c>EMPRESA_EVENT_ENABLED</c> liga a publicação;
/// <c>EMPRESA_EVENT_INITIAL_LOAD</c> dispara a carga inicial e só vale com a publicação ligada. Ausente ou vazia =
/// <c>false</c>; aceitam <c>true/false/1/0</c> (sem diferenciar maiúsculas); outro valor lança
/// <see cref="InvalidOperationException"/> citando só o nome da variável, nunca o valor.
/// </summary>
public sealed record EmpresaEventSettings(bool Enabled, bool InitialLoadRequested)
{
    public const string EnabledVariable = "EMPRESA_EVENT_ENABLED";
    public const string InitialLoadVariable = "EMPRESA_EVENT_INITIAL_LOAD";

    /// <summary>A carga inicial roda só com a publicação ligada.</summary>
    public bool InitialLoad => Enabled && InitialLoadRequested;

    /// <summary>Carga pedida com a publicação desligada: um aviso na subida e nada roda.</summary>
    public bool InitialLoadIgnored => InitialLoadRequested && !Enabled;

    public static EmpresaEventSettings Resolve(IConfiguration configuration) =>
        new(ReadFlag(configuration, EnabledVariable), ReadFlag(configuration, InitialLoadVariable));

    private static bool ReadFlag(IConfiguration configuration, string variable)
    {
        var raw = configuration[variable];
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        return raw.Trim().ToLowerInvariant() switch
        {
            "true" or "1" => true,
            "false" or "0" => false,
            _ => throw new InvalidOperationException($"{variable} inválida: use true, false, 1 ou 0.")
        };
    }
}
