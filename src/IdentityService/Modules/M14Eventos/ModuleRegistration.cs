using Confluent.Kafka;
using IdentityService.Modules.M14Eventos.Interface;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace IdentityService.Modules.M14Eventos;

public static class ModuleRegistration
{
    public static IServiceCollection AddM14Eventos(this IServiceCollection services, IConfiguration? configuration = null)
    {
        if (configuration is not null)
        {
            // Falha cedo (antes de subir) se a segurança do Kafka estiver mal configurada.
            KafkaClientSettings.Apply(new ProducerConfig(), configuration);
            _ = ReadMessageTimeoutMs(configuration);
        }

        services.TryAddSingleton<IProducer<string, string>>(sp =>
        {
            var config = configuration ?? sp.GetRequiredService<IConfiguration>();
            var bootstrapServers = config["KAFKA_BOOTSTRAP_SERVERS"] ?? "localhost:9092";

            var producerConfig = new ProducerConfig
            {
                BootstrapServers = bootstrapServers,
                Acks = Acks.All,
                // A-01: o timeout de entrega cobre as retentativas internas do librdkafka; uma tentativa da outbox
                // (das 5 da RF-14) só conta como falha quando o producer desistiu de entregar.
                MessageTimeoutMs = ReadMessageTimeoutMs(config),
                EnableIdempotence = true,
                MaxInFlight = 5
            };

            KafkaClientSettings.Apply(producerConfig, config);

            // Logs do librdkafka pelo ILogger (senão saem em texto no stderr, fora do formato JSON).
            var kafkaLogger = sp.GetService<ILoggerFactory>()?.CreateLogger("Confluent.Kafka");
            var builder = new ProducerBuilder<string, string>(producerConfig);
            if (kafkaLogger is not null)
            {
                builder.SetLogHandler((_, message) => kafkaLogger.Log(
                    message.Level switch
                    {
                        SyslogLevel.Emergency or SyslogLevel.Alert or SyslogLevel.Critical => LogLevel.Critical,
                        SyslogLevel.Error => LogLevel.Error,
                        SyslogLevel.Warning => LogLevel.Warning,
                        SyslogLevel.Notice or SyslogLevel.Info => LogLevel.Information,
                        _ => LogLevel.Debug
                    },
                    "{Facility}: {Message}", message.Facility, message.Message));
            }

            return builder.Build();
        });

        services.AddScoped<IEventOutbox, EventOutbox>();
        services.AddHostedService<OutboxPublisherWorker>();

        // NEW-12 (ADR-17 §2): carga inicial do EV-06; o worker só roda com EMPRESA_EVENT_INITIAL_LOAD e EMPRESA_EVENT_ENABLED.
        services.TryAddSingleton<EmpresaEstadoCarga>();
        services.AddHostedService<EmpresaEstadoCargaWorker>();

        return services;
    }

    public const int DefaultMessageTimeoutMs = 30000;

    /// <summary>KAFKA_MESSAGE_TIMEOUT_MS (1000 a 300000, padrão 30000). Valor inválido impede a subida.</summary>
    public static int ReadMessageTimeoutMs(IConfiguration configuration)
    {
        var raw = configuration["KAFKA_MESSAGE_TIMEOUT_MS"];
        if (string.IsNullOrWhiteSpace(raw))
        {
            return DefaultMessageTimeoutMs;
        }

        if (int.TryParse(raw.Trim(), out var value) && value is >= 1000 and <= 300000)
        {
            return value;
        }

        throw new InvalidOperationException("KAFKA_MESSAGE_TIMEOUT_MS inválida: use um inteiro de 1000 a 300000 (ms).");
    }
}
