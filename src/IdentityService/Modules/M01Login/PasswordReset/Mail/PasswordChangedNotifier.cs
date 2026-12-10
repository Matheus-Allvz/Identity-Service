using System.Diagnostics;
using System.Threading.Channels;
using Microsoft.Extensions.Hosting;

namespace IdentityService.Modules.M01Login.PasswordReset.Mail;

/// <summary>Um aviso de senha alterada aceito pelo EP-25, para o trabalhador do aviso.</summary>
public sealed record PasswordChangedWorkItem(string Email, DateTimeOffset ChangedAt, string? CorrelationId);

/// <summary>
/// NEW-13 (ADR-18 §2.6 passo 8 e §2.10, T-010): o EP-25 chama depois do commit; aqui só se enfileira (fila em memória
/// limitada a 100 itens) e se volta na hora, sem esperar o envio e sem lançar. Fila cheia: o aviso é descartado com log
/// do e-mail mascarado. Num reinício os itens se perdem, como os pedidos de código (ADR-18 §4).
/// </summary>
public sealed class ChannelPasswordChangedNotifier : IPasswordChangedNotifier
{
    public const int Capacity = 100;

    private readonly Channel<PasswordChangedWorkItem> _channel = Channel.CreateBounded<PasswordChangedWorkItem>(
        new BoundedChannelOptions(Capacity) { FullMode = BoundedChannelFullMode.Wait, SingleReader = true, SingleWriter = false });

    private readonly IPasswordResetMetrics _metrics;
    private readonly ILogger<ChannelPasswordChangedNotifier> _logger;

    public ChannelPasswordChangedNotifier(IPasswordResetMetrics metrics, ILogger<ChannelPasswordChangedNotifier> logger)
    {
        _metrics = metrics;
        _logger = logger;
    }

    public ChannelReader<PasswordChangedWorkItem> Reader => _channel.Reader;

    public void NotifyPasswordChanged(string email, DateTimeOffset changedAt)
    {
        // O mesmo correlation_id que o middleware põe na atividade da requisição, quando houver.
        var correlationId = Activity.Current?.GetTagItem("correlation.id") as string;
        if (!_channel.Writer.TryWrite(new PasswordChangedWorkItem(email, changedAt, correlationId)))
        {
            _metrics.Email(PasswordResetEmailKind.Changed, PasswordResetEmailResult.Falha);
            _logger.LogWarning("Recuperação de senha: fila do aviso cheia; aviso para {Email} descartado, correlation_id {CorrelationId}.",
                EmailMask.Mask(email), correlationId);
        }
    }
}

/// <summary>
/// NEW-13 (T-010): consome os avisos e chama <see cref="IPasswordResetMailer.SendPasswordChangedAsync"/> uma vez, sem
/// reenvio. A falha fica isolada aqui (o <c>204</c> já saiu): conta <c>emails{kind=changed,result=falha}</c> e registra
/// log com o e-mail mascarado. O escopo de log leva o <c>correlation_id</c> para o log do cliente também.
/// </summary>
public sealed class PasswordChangedNotifierWorker : BackgroundService
{
    private readonly ChannelPasswordChangedNotifier _notifier;
    private readonly IPasswordResetMailer _mailer;
    private readonly IPasswordResetMetrics _metrics;
    private readonly ILogger<PasswordChangedNotifierWorker> _logger;

    public PasswordChangedNotifierWorker(
        ChannelPasswordChangedNotifier notifier,
        IPasswordResetMailer mailer,
        IPasswordResetMetrics metrics,
        ILogger<PasswordChangedNotifierWorker> logger)
    {
        _notifier = notifier;
        _mailer = mailer;
        _metrics = metrics;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await foreach (var item in _notifier.Reader.ReadAllAsync(stoppingToken))
            {
                await ProcessAsync(item, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    /// <summary>Envia um aviso. Público para os testes chamarem sem a fila. Nunca lança, exceto no cancelamento do host.</summary>
    public async Task ProcessAsync(PasswordChangedWorkItem item, CancellationToken cancellationToken = default)
    {
        using var scope = _logger.BeginScope(new Dictionary<string, object?> { ["correlation_id"] = item.CorrelationId });
        bool accepted;
        try
        {
            accepted = await _mailer.SendPasswordChangedAsync(item.Email, item.ChangedAt, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _metrics.Email(PasswordResetEmailKind.Changed, PasswordResetEmailResult.Falha);
            _logger.LogWarning("Recuperação de senha: envio do aviso de senha alterada para {Email} falhou ({Error}), correlation_id {CorrelationId}.",
                EmailMask.Mask(item.Email), ex.GetType().Name, item.CorrelationId);
            return;
        }

        _metrics.Email(PasswordResetEmailKind.Changed, accepted ? PasswordResetEmailResult.Ok : PasswordResetEmailResult.Falha);
        if (!accepted)
        {
            _logger.LogWarning("Recuperação de senha: aviso de senha alterada para {Email} não foi aceito, correlation_id {CorrelationId}.",
                EmailMask.Mask(item.Email), item.CorrelationId);
        }
    }
}
