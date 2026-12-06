using System.Diagnostics;
using Prometheus;

namespace IdentityService.Modules.M00Transversal.Telemetry;

/// <summary>
/// NEW-09: http_requests_total e http_request_duration_seconds (guia da infraestrutura). path = template da rota
/// (ou "unmatched"), nunca o caminho real; nenhuma etiqueta leva identificador (RN-NEW09.3). Não conta /metrics nem
/// /health/*. Falha de métrica nunca altera a resposta (RN-NEW09.5).
/// </summary>
public class HttpMetricsMiddleware
{
    public const string Unmatched = "unmatched";

    private readonly RequestDelegate _next;
    private readonly string _service;
    private readonly Counter _requests;
    private readonly Histogram _duration;

    public HttpMetricsMiddleware(RequestDelegate next, IConfiguration configuration)
    {
        _next = next;
        _service = ObservabilitySettings.ServiceLabel(configuration);
        _requests = Metrics.CreateCounter("http_requests_total", "Total de pedidos HTTP",
            new CounterConfiguration { LabelNames = ["service", "method", "path", "status_code"] });
        _duration = Metrics.CreateHistogram("http_request_duration_seconds", "Duração dos pedidos HTTP em segundos",
            new HistogramConfiguration { LabelNames = ["service", "method", "path"] });
    }

    public async Task InvokeAsync(HttpContext context)
    {
        var requestPath = context.Request.Path;
        if (requestPath.StartsWithSegments("/metrics") || requestPath.StartsWithSegments("/health"))
        {
            await _next(context);
            return;
        }

        var start = Stopwatch.GetTimestamp();
        try
        {
            await _next(context);
        }
        finally
        {
            Record(context, start);
        }
    }

    private void Record(HttpContext context, long start)
    {
        try
        {
            var path = (context.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText ?? Unmatched;
            var method = context.Request.Method.ToUpperInvariant();
            var status = context.Response.StatusCode.ToString(System.Globalization.CultureInfo.InvariantCulture);
            _requests.WithLabels(_service, method, path, status).Inc();
            _duration.WithLabels(_service, method, path).Observe(Stopwatch.GetElapsedTime(start).TotalSeconds);
        }
        catch
        {
            // RN-NEW09.5: telemetria nunca altera o resultado do pedido.
        }
    }
}
