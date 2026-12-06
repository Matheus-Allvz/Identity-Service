namespace IdentityService.Modules.M00Transversal.Telemetry;

/// <summary>
/// NEW-09: interruptores de observabilidade. Ausentes = comportamento anterior (RN-NEW09.1).
/// Valor inválido lança <see cref="InvalidOperationException"/> e impede a subida (RN-NEW09.6).
/// </summary>
public static class ObservabilitySettings
{
    public const string MetricsEnabledVariable = "METRICS_ENABLED";
    public const string LogFormatVariable = "LOG_FORMAT";
    public const string DefaultServiceLabel = "usuarios-service";

    public static bool IsMetricsEnabled(IConfiguration configuration)
    {
        var raw = configuration[MetricsEnabledVariable];
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        return raw.Trim().ToLowerInvariant() switch
        {
            "true" => true,
            "false" => false,
            _ => throw new InvalidOperationException($"{MetricsEnabledVariable} inválida: use true ou false.")
        };
    }

    public static bool IsJsonLogs(IConfiguration configuration)
    {
        var raw = configuration[LogFormatVariable];
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        return raw.Trim().ToLowerInvariant() switch
        {
            "json" => true,
            "text" => false,
            _ => throw new InvalidOperationException($"{LogFormatVariable} inválida: use text ou json.")
        };
    }

    /// <summary>Valor da etiqueta <c>service</c> das métricas HTTP (não é o service.name do OTel).</summary>
    public static string ServiceLabel(IConfiguration configuration)
    {
        var name = configuration["OTEL_SERVICE_NAME"];
        return string.IsNullOrWhiteSpace(name) ? DefaultServiceLabel : name.Trim();
    }
}
