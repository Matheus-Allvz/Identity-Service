using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using Prometheus;

namespace IdentityService.Modules.M00Transversal.Telemetry;

/// <summary>
/// Leva os contadores do meter do serviço (identity.*) para o registro do Prometheus com nome e tipo coerentes:
/// <c>identity.tokens.issued</c> vira o counter <c>identity_tokens_issued_total</c> (sem prefixo do meter e sem
/// virar gauge, como fazia o adaptador padrão). Os nomes das etiquetas vêm das tags da medição (RN-NEW07.2: nenhuma
/// leva identificador). Chamadas inertes se nada for medido.
/// </summary>
public sealed class PrometheusMeterBridge : IDisposable
{
    private readonly MeterListener _listener = new();
    private readonly ConcurrentDictionary<Instrument, Counter> _counters = new();

    public PrometheusMeterBridge(string meterName)
    {
        _listener.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == meterName && instrument is Counter<long>)
            {
                listener.EnableMeasurementEvents(instrument);
            }
        };
        _listener.SetMeasurementEventCallback<long>(OnMeasurement);
        _listener.Start();
    }

    public static string PrometheusName(string instrumentName)
    {
        var name = instrumentName.Replace('.', '_').Replace('-', '_');
        return name.EndsWith("_total", StringComparison.Ordinal) ? name : name + "_total";
    }

    private void OnMeasurement(Instrument instrument, long value, ReadOnlySpan<KeyValuePair<string, object?>> tags, object? state)
    {
        try
        {
            var keys = new string[tags.Length];
            var values = new string[tags.Length];
            for (var i = 0; i < tags.Length; i++)
            {
                keys[i] = tags[i].Key.Replace('.', '_');
                values[i] = Convert.ToString(tags[i].Value, System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty;
            }

            var counter = _counters.GetOrAdd(instrument, i => Metrics.CreateCounter(
                PrometheusName(i.Name), i.Description ?? i.Name, new CounterConfiguration { LabelNames = keys }));
            counter.WithLabels(values).Inc(value);
        }
        catch
        {
            // RN-NEW09.5: telemetria nunca altera o resultado do pedido.
        }
    }

    public void Dispose() => _listener.Dispose();
}
