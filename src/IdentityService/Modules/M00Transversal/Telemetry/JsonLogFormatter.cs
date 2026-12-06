using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging.Console;

namespace IdentityService.Modules.M00Transversal.Telemetry;

/// <summary>
/// NEW-09: uma linha JSON por registro, objeto plano com timestamp, level, service, category, message,
/// correlationId (do escopo correlation_id; omitido fora de pedido) e exception (tipo e mensagem).
/// Não despeja os demais valores do escopo (user_id, tenant_id...) nem corpos de pedido/resposta (RN-NEW09.4).
/// </summary>
public sealed class JsonLogFormatter : ConsoleFormatter
{
    public const string FormatterName = "identity-json";

    private readonly string _service;

    public JsonLogFormatter(IConfiguration configuration) : base(FormatterName)
    {
        _service = ObservabilitySettings.ServiceLabel(configuration);
    }

    private static string LevelName(LogLevel level) => level switch
    {
        LogLevel.Trace => "TRACE",
        LogLevel.Debug => "DEBUG",
        LogLevel.Information => "INFO",
        LogLevel.Warning => "WARN",
        LogLevel.Error => "ERROR",
        LogLevel.Critical => "CRITICAL",
        _ => "INFO"
    };

    public override void Write<TState>(in LogEntry<TState> logEntry, IExternalScopeProvider? scopeProvider, TextWriter textWriter)
    {
        var message = logEntry.Formatter?.Invoke(logEntry.State, logEntry.Exception);
        if (message is null && logEntry.Exception is null)
        {
            return;
        }

        string? correlationId = null;
        scopeProvider?.ForEachScope((scope, _) =>
        {
            if (scope is IEnumerable<KeyValuePair<string, object?>> pairs)
            {
                foreach (var pair in pairs)
                {
                    if (pair.Key == "correlation_id" && pair.Value is string value)
                    {
                        correlationId = value;
                    }
                }
            }
        }, 0);

        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("timestamp", DateTimeOffset.UtcNow.ToString("O"));
            writer.WriteString("level", LevelName(logEntry.LogLevel));
            writer.WriteString("service", _service);
            writer.WriteString("category", logEntry.Category);
            writer.WriteString("message", message);
            if (correlationId is not null)
            {
                writer.WriteString("correlationId", correlationId);
            }
            if (logEntry.Exception is not null)
            {
                writer.WriteString("exception", $"{logEntry.Exception.GetType().FullName}: {logEntry.Exception.Message}");
            }
            writer.WriteEndObject();
        }

        textWriter.WriteLine(System.Text.Encoding.UTF8.GetString(stream.ToArray()));
    }
}
