namespace IdentityService.Modules.M00Transversal.Telemetry;

/// <summary>
/// NEW-09 (ADR-14): registra se a exportação OTLP está ativa. O <c>traceparent</c> dos eventos só é gravado com ela
/// ativa; sem ela o hosting do ASP.NET Core ainda cria um Activity por pedido, mas isso não pode mudar o evento.
/// </summary>
public sealed class TelemetryState
{
    public TelemetryState(bool otlpActive)
    {
        OtlpActive = otlpActive;
    }

    public bool OtlpActive { get; }
}
