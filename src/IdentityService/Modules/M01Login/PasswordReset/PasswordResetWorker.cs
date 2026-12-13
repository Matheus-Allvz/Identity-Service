using IdentityService.Modules.M00Transversal.Auth;
using IdentityService.Modules.M11Esquema.Persistence;
using IdentityService.Modules.M11Esquema.Persistence.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;

namespace IdentityService.Modules.M01Login.PasswordReset;

/// <summary>
/// NEW-13 (ADR-18 §2.2 e §2.5): consome os pedidos do EP-24 fora da requisição. Busca a conta, confere a elegibilidade,
/// gera e guarda o código e chama o <see cref="IPasswordResetMailer"/> uma vez, sem reenvio. O pedido não grava
/// auditoria: só um log estruturado com <c>user_id</c>, resultado e <c>correlation_id</c> (nunca o e-mail, o código nem o
/// IP) e a métrica. Falha do envio vai para o log com o e-mail mascarado.
/// </summary>
public sealed class PasswordResetWorker : BackgroundService
{
    private readonly PasswordResetQueue _queue;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IPasswordResetCodeStore _store;
    private readonly PasswordResetCodes _codes;
    private readonly IPasswordResetMailer _mailer;
    private readonly IPasswordResetMetrics _metrics;
    private readonly PasswordResetSettings _settings;
    private readonly ILogger<PasswordResetWorker> _logger;

    public PasswordResetWorker(
        PasswordResetQueue queue,
        IServiceScopeFactory scopeFactory,
        IPasswordResetCodeStore store,
        PasswordResetCodes codes,
        IPasswordResetMailer mailer,
        IPasswordResetMetrics metrics,
        PasswordResetSettings settings,
        ILogger<PasswordResetWorker> logger)
    {
        _queue = queue;
        _scopeFactory = scopeFactory;
        _store = store;
        _codes = codes;
        _mailer = mailer;
        _metrics = metrics;
        _settings = settings;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await foreach (var item in _queue.Reader.ReadAllAsync(stoppingToken))
            {
                try
                {
                    await ProcessAsync(item, stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    // Um item com problema (banco ou Redis fora) não para o trabalhador.
                    _logger.LogWarning("Recuperação de senha: falha ao processar pedido de {Email} ({Error}), correlation_id {CorrelationId}.",
                        PasswordResetMask.Email(item.Email), ex.GetType().Name, item.CorrelationId);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    /// <summary>Processa um pedido. Público para os testes chamarem sem a fila.</summary>
    public async Task ProcessAsync(PasswordResetWorkItem item, CancellationToken cancellationToken = default)
    {
        if (item.Kind != MailMessageKind.ResetCode)
        {
            await SendMessageAsync(item, cancellationToken);
            return;
        }

        Guid userId;
        string passwordHash;
        UserStatus status;
        bool mustChange;

        using (var scope = _scopeFactory.CreateScope())
        {
            // Contexto explícito, sem tenants e sem bypass; user_account não tem RLS.
            var authContext = (AuthContext)scope.ServiceProvider.GetRequiredService<IAuthContext>();
            authContext.BypassTenantFilter = false;
            authContext.IsAuthenticated = false;
            authContext.AllowedTenants = [];
            authContext.CorrelationId = item.CorrelationId;

            var db = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
            var user = await db.UserAccounts.AsNoTracking()
                .Where(u => u.Email == item.Email)
                .Select(u => new { u.Id, u.PasswordHash, u.Status, u.MustChangePassword })
                .FirstOrDefaultAsync(cancellationToken);

            if (user is null)
            {
                // Sem conta: nada (nem auditoria, nem log com o e-mail).
                return;
            }

            (userId, passwordHash, status, mustChange) = (user.Id, user.PasswordHash, user.Status, user.MustChangePassword);
        }

        // C1: SUSPENDED e DELETED não recebem código (mesma resposta neutra no endpoint, AC-005.11).
        var ineligible = !AccountStatusRule.CanReceiveCode(status) ? $"ineligible:{status.ToString().ToLowerInvariant()}"
            : mustChange ? "ineligible:pending_change"
            : null;
        if (ineligible is not null)
        {
            _metrics.Request(PasswordResetRequestResult.Inelegivel);
            _logger.LogInformation("Recuperação de senha: pedido de user_id {UserId}: {Result}, correlation_id {CorrelationId}.",
                userId, ineligible, item.CorrelationId);
            return;
        }

        // ACTIVE ou LOCKED sem troca pendente: código novo substitui o anterior e zera as tentativas.
        var code = PasswordResetCode.Generate();
        await _store.StoreAsync(userId, _codes.Protect(code, passwordHash), _settings.CodeTtl);
        _metrics.Request(PasswordResetRequestResult.Enviado);
        _logger.LogInformation("Recuperação de senha: pedido de user_id {UserId}: {Result}, correlation_id {CorrelationId}.",
            userId, "sent", item.CorrelationId);

        bool accepted;
        try
        {
            // Uma chamada só, sem reenvio (o tempo máximo é do cliente, ADR-18 §2.7).
            accepted = await _mailer.SendCodeAsync(item.Email, PasswordResetCode.Format(code), cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning("Recuperação de senha: envio do código para {Email} falhou ({Error}), correlation_id {CorrelationId}.",
                PasswordResetMask.Email(item.Email), ex.GetType().Name, item.CorrelationId);
            _metrics.Email(PasswordResetEmailKind.Code, PasswordResetEmailResult.Falha);
            return;
        }

        _metrics.Email(PasswordResetEmailKind.Code, accepted ? PasswordResetEmailResult.Ok : PasswordResetEmailResult.Falha);
        if (!accepted)
        {
            _logger.LogWarning("Recuperação de senha: envio do código para {Email} não foi aceito, correlation_id {CorrelationId}.",
                PasswordResetMask.Email(item.Email), item.CorrelationId);
        }
    }

    /// <summary>
    /// T-026 (C6): convite, código de troca de e-mail e aviso de e-mail trocado. Quem enfileira já gerou e guardou o
    /// código; aqui só se escolhe o modelo pelo tipo e se envia uma vez, sem reenvio. Falha vai para o log (e-mail
    /// mascarado, nunca o código) e para a métrica.
    /// </summary>
    private async Task SendMessageAsync(PasswordResetWorkItem item, CancellationToken cancellationToken)
    {
        var metricKind = PasswordResetWorkItem.MetricKind(item.Kind);
        bool accepted;
        try
        {
            var content = Mail.PasswordResetEmailTemplates.Compose(item.Kind, item.Code, item.Validity, item.OccurredAt);
            accepted = await _mailer.SendMessageAsync(item.Kind, item.Email, content, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning("E-mail {Kind}: envio para {Email} falhou ({Error}), correlation_id {CorrelationId}.",
                item.Kind, PasswordResetMask.Email(item.Email), ex.GetType().Name, item.CorrelationId);
            _metrics.Email(metricKind, PasswordResetEmailResult.Falha);
            return;
        }

        _metrics.Email(metricKind, accepted ? PasswordResetEmailResult.Ok : PasswordResetEmailResult.Falha);
        if (!accepted)
        {
            _logger.LogWarning("E-mail {Kind}: envio para {Email} não foi aceito, correlation_id {CorrelationId}.",
                item.Kind, PasswordResetMask.Email(item.Email), item.CorrelationId);
        }
    }
}
