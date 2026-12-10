using Microsoft.Extensions.Hosting;

namespace IdentityService.Modules.M14Eventos;

/// <summary>
/// NEW-12 (ADR-17 §2, "Carga inicial"): tarefa única em segundo plano que roda a <see cref="EmpresaEstadoCarga"/> 5 s depois
/// da subida, só com <c>EMPRESA_EVENT_INITIAL_LOAD=true</c> e <c>EMPRESA_EVENT_ENABLED=true</c>. Não bloqueia a prontidão.
/// Uma falha geral (banco fora) vira aviso sem dado da empresa; a variável fica e a próxima subida tenta de novo.
/// </summary>
public sealed class EmpresaEstadoCargaWorker : BackgroundService
{
    public static readonly TimeSpan StartDelay = TimeSpan.FromSeconds(5);

    private readonly IServiceProvider _services;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<EmpresaEstadoCargaWorker> _logger;

    public EmpresaEstadoCargaWorker(IServiceProvider services, TimeProvider timeProvider, ILogger<EmpresaEstadoCargaWorker> logger)
    {
        _services = services;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Apps sem os interruptores registrados (como os montados à mão nos testes) não rodam a carga.
        if (_services.GetService<EmpresaEventSettings>()?.InitialLoad != true)
        {
            return;
        }

        try
        {
            await Task.Delay(StartDelay, _timeProvider, stoppingToken);
            await _services.GetRequiredService<EmpresaEstadoCarga>().RunAsync(stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Carga inicial do EV-06 interrompida ({Error}); a próxima subida com a variável tenta de novo.",
                ex.GetType().Name);
        }
    }
}
