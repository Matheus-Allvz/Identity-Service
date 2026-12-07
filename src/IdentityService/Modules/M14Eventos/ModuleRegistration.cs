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
        }

        services.TryAddSingleton<IProducer<string, string>>(sp =>
        {
            var config = configuration ?? sp.GetRequiredService<IConfiguration>();
            var bootstrapServers = config["KAFKA_BOOTSTRAP_SERVERS"] ?? "localhost:9092";

            var producerConfig = new ProducerConfig
            {
                BootstrapServers = bootstrapServers,
                Acks = Acks.All,
                MessageTimeoutMs = 3000,
                EnableIdempotence = true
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

        return services;
    }
}
