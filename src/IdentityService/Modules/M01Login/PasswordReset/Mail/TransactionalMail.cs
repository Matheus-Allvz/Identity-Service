using IdentityService.Modules.M00Transversal.Auth;
using IdentityService.Modules.M00Transversal.Errors;
using IdentityService.Modules.M00Transversal.Telemetry;

namespace IdentityService.Modules.M01Login.PasswordReset.Mail;

/// <summary>
/// T-026 (C6, TDD §4.6.6, ADR-22): porta de entrada das rotas autenticadas para a fila de e-mail do esqueci-senha.
/// Mesmo interruptor e remetente do esqueci-senha, mais o endereço do portal (<c>PORTAL_URL</c>), que só o convite usa: "envio desligado" = <c>PASSWORD_RESET_ENABLED</c>
/// falso ou chave/remetente ausentes. Quem chama já gerou e guardou o código.
/// </summary>
public interface ITransactionalMail
{
    /// <summary>Ligado e com chave e remetente. Desligado, as rotas que dependem do envio respondem <c>503</c>.</summary>
    bool SendingEnabled { get; }

    /// <summary>
    /// Enfileira um e-mail com código (<see cref="MailMessageKind.InviteCode"/> ou
    /// <see cref="MailMessageKind.EmailChangeCode"/>). Envio desligado ou fila cheia → <c>503 ERR-SYS-002</c>; chamar
    /// antes do commit, para nada ficar gravado e o admin tentar de novo.
    /// </summary>
    void EnqueueCodeOrFail(MailMessageKind kind, string email, string formattedCode, TimeSpan validity);

    /// <summary>
    /// Aviso ao endereço antigo (<see cref="MailMessageKind.EmailChangedNotice"/>), melhor esforço: nunca lança. Fila
    /// cheia ou envio desligado → log de aviso (e-mail mascarado) e métrica de falha; devolve <c>false</c>.
    /// </summary>
    bool TryEnqueueEmailChangedNotice(string oldEmail, DateTimeOffset changedAt);
}

public sealed class TransactionalMail : ITransactionalMail
{
    private readonly PasswordResetQueue _queue;
    private readonly PasswordResetSettings _settings;
    private readonly IPasswordResetMetrics _metrics;
    private readonly IAuthContext _authContext;
    private readonly ILogger<TransactionalMail> _logger;

    public TransactionalMail(
        PasswordResetQueue queue,
        PasswordResetSettings settings,
        IPasswordResetMetrics metrics,
        IAuthContext authContext,
        ILogger<TransactionalMail> logger)
    {
        _queue = queue;
        _settings = settings;
        _metrics = metrics;
        _authContext = authContext;
        _logger = logger;
    }

    public bool SendingEnabled => _settings.Enabled && _settings.MailConfigured;

    public void EnqueueCodeOrFail(MailMessageKind kind, string email, string formattedCode, TimeSpan validity)
    {
        if (kind is not (MailMessageKind.InviteCode or MailMessageKind.EmailChangeCode))
        {
            throw new ArgumentOutOfRangeException(nameof(kind));
        }

        if (!SendingEnabled)
        {
            throw new ApiErrorException("ERR-SYS-002", "Dependência indisponível");
        }

        var item = new PasswordResetWorkItem(
            email, _authContext.IpAddress, _authContext.CorrelationId, kind, formattedCode, validity);
        if (!_queue.TryEnqueue(item))
        {
            IdentityTelemetry.MailQueueFull(KindLabel(kind));
            _metrics.Email(PasswordResetWorkItem.MetricKind(kind), PasswordResetEmailResult.Falha);
            _logger.LogWarning("E-mail {Kind}: fila cheia; envio para {Email} recusado com 503, correlation_id {CorrelationId}.",
                kind, EmailMask.Mask(email), _authContext.CorrelationId);
            throw new ApiErrorException("ERR-SYS-002", "Dependência indisponível");
        }

        IdentityTelemetry.MailEnqueued(KindLabel(kind));
    }

    private static string KindLabel(MailMessageKind kind) => kind switch
    {
        MailMessageKind.InviteCode => "invite_code",
        MailMessageKind.EmailChangeCode => "email_change_code",
        _ => "email_changed_notice"
    };

    public bool TryEnqueueEmailChangedNotice(string oldEmail, DateTimeOffset changedAt)
    {
        const MailMessageKind kind = MailMessageKind.EmailChangedNotice;
        if (SendingEnabled && _queue.TryEnqueue(new PasswordResetWorkItem(
                oldEmail, _authContext.IpAddress, _authContext.CorrelationId, kind, OccurredAt: changedAt)))
        {
            IdentityTelemetry.MailEnqueued(KindLabel(kind));
            return true;
        }

        if (SendingEnabled)
        {
            IdentityTelemetry.MailQueueFull(KindLabel(kind));
        }

        _metrics.Email(PasswordResetEmailKind.EmailChangedNotice, PasswordResetEmailResult.Falha);
        _logger.LogWarning("E-mail {Kind}: aviso para {Email} não enfileirado ({Reason}), correlation_id {CorrelationId}.",
            kind, EmailMask.Mask(oldEmail), SendingEnabled ? "fila cheia" : "envio desligado", _authContext.CorrelationId);
        return false;
    }
}
