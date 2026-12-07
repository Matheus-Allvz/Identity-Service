using Microsoft.Extensions.Logging.Console;
using Prometheus;

namespace IdentityService.Modules.M00Transversal.Telemetry;

public static class ObservabilityRegistration
{
    private static readonly object MeterLock = new();
    private static readonly string[] NoisyCategories =
    [
        "Microsoft.EntityFrameworkCore.Database.Command",
        "IdentityService.Modules.M14Eventos.OutboxPublisherWorker"
    ];

    private static bool _meterAdapterStarted;
    private static PrometheusMeterBridge? _bridge;

    /// <summary>
    /// NEW-09: registra o formatador JSON (usado só com LOG_FORMAT=json) e valida os interruptores. A leitura da
    /// configuração final acontece também em tempo de execução, porque hospedagens de teste só entregam algumas
    /// configurações depois do registro. Valor inválido lança e impede a subida.
    /// </summary>
    public static IServiceCollection AddObservability(this IServiceCollection services, IConfiguration configuration)
    {
        _ = ObservabilitySettings.IsMetricsEnabled(configuration);
        _ = ObservabilitySettings.IsJsonLogs(configuration);

        services.AddLogging(logging => logging.AddConsoleFormatter<JsonLogFormatter, ConsoleFormatterOptions>());
        services.AddOptions<LoggerFilterOptions>().Configure<IConfiguration>((options, runtimeConfiguration) =>
        {
            // A6: sem estas categorias o EF registra cada comando do polling da outbox (a cada 500 ms) em INFO.
            // Padrão Warning (erros continuam aparecendo); a configuração Logging:LogLevel:<categoria> prevalece.
            foreach (var category in NoisyCategories)
            {
                if (string.IsNullOrWhiteSpace(runtimeConfiguration[$"Logging:LogLevel:{category}"]))
                {
                    options.Rules.Insert(0, new LoggerFilterRule(null, category, LogLevel.Warning, null));
                }
            }
        });
        services.AddOptions<ConsoleLoggerOptions>().Configure<IConfiguration>((options, runtimeConfiguration) =>
        {
            if (ObservabilitySettings.IsJsonLogs(runtimeConfiguration))
            {
                options.FormatterName = JsonLogFormatter.FormatterName;
            }
        });

        return services;
    }

    /// <summary>Liga o adaptador do meter do serviço ao registro do Prometheus (uma vez por processo).</summary>
    public static void StartMeterAdapter()
    {
        lock (MeterLock)
        {
            if (_meterAdapterStarted)
            {
                return;
            }

            // Só o meter do serviço (identity.* sai como identity_*_total); sem coletores padrão de processo.
            Metrics.SuppressDefaultMetrics();
            _bridge = new PrometheusMeterBridge(IdentityTelemetry.MeterName);
            _meterAdapterStarted = true;
        }
    }
}
