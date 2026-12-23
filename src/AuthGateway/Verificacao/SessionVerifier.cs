using System.Collections.Concurrent;
using System.Net;

namespace AuthGateway.Verificacao;

/// <param name="Session">A sessão, com a lista de projetos que vale agora; nula se a pessoa não entrou ou não pode ser conferida.</param>
/// <param name="Unavailable">Há sessão, mas o Identity está fora há tempo demais para confiar nela: <c>503</c>.</param>
public readonly record struct VerifiedSession(GatewaySession? Session, bool Unavailable = false);

/// <summary>
/// Confere a sessão com o Identity a cada 60 s (ADR-27 §2.7). Serve ao <c>/verificar</c>, ao portal e à tela de login; as telas
/// da conta conferem sempre. Redis fora lança, e o <c>Program</c> responde <c>503</c>.
/// </summary>
public sealed class SessionVerifier(IGatewaySessions sessions, TimeProvider time, ILogger<SessionVerifier> logger)
{
    private static readonly TimeSpan Validity = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan MaxWithoutIdentity = TimeSpan.FromHours(1);

    // ponytail: conferência única em memória, porque há uma instância só; com mais de uma, trocar por trava no Redis.
    private readonly ConcurrentDictionary<string, Lazy<Task<VerifiedSession>>> _running = new(StringComparer.Ordinal);

    /// <param name="always">
    /// Pergunta ao Identity mesmo dentro dos 60 s: a sessão volta com o estado de agora e um token que serve para agir. Se ele
    /// não respondeu, volta com <see cref="GatewaySession.FailedAt"/>.
    /// </param>
    public async Task<VerifiedSession> VerifyAsync(HttpContext context, bool always = false)
    {
        if (SessionCookie.Read(context.Request) is not { } cookie || await sessions.GetAsync(cookie, context.RequestAborted) is not { } session)
        {
            return default;
        }

        if (!always && WithoutAsking(session) is { } known)
        {
            return known;
        }

        // Tirados do pedido agora: a conferência pode durar mais que ele.
        var identity = context.RequestServices.GetRequiredService<IIdentityClient>();
        var clientIp = context.Connection.RemoteIpAddress!;
        Lazy<Task<VerifiedSession>> mine = new(() => AskAsync(cookie, identity, clientIp, always)), running;
        VerifiedSession result;
        do
        {
            running = _running.GetOrAdd(cookie, mine);
            // Fechar a página cancela só esta espera; as outras requisições seguem contando com o resultado.
            result = await running.Value.WaitAsync(context.RequestAborted);
        }
        while (always && running != mine); // a que já corria pode ter lido antes da última mudança

        return result;
    }

    private async Task<VerifiedSession> AskAsync(string cookie, IIdentityClient identity, IPAddress clientIp, bool always)
    {
        try
        {
            // Lida de novo: quem leu a sessão antes de a conferência anterior gravar chega aqui com a lista e os tokens antigos.
            if (await sessions.GetAsync(cookie, CancellationToken.None) is not { } session)
            {
                return default;
            }

            if (!always && WithoutAsking(session) is { } known)
            {
                return known;
            }

            if (session.AccessExpiresAt - time.GetUtcNow() < TimeSpan.FromSeconds(60))
            {
                var renewed = await identity.RefreshAsync(session.RefreshToken, clientIp, CancellationToken.None);
                if (renewed.Value is not { } tokens)
                {
                    return await WithoutAnswerAsync(cookie, session, renewed);
                }

                // Gravados já: o refresh token usado só é tolerado de novo por 30 s; depois, derruba a sessão (ADR-27 §2.5).
                session = session with { AccessToken = tokens.AccessToken, AccessExpiresAt = tokens.AccessExpiresAt, RefreshToken = tokens.RefreshToken };
                if (!await sessions.SaveAsync(cookie, session, CancellationToken.None))
                {
                    return default;
                }
            }

            var start = time.GetUtcNow();
            var answer = await identity.GetProjectsAsync(session.AccessToken, clientIp, CancellationToken.None);
            if (answer.Value is not { } account)
            {
                return await WithoutAnswerAsync(cookie, session, answer);
            }

            session = session with
            {
                Email = account.Email, Name = account.Name, IsAdmin = account.IsAdmin, Projects = account.Projects, CheckedAt = start, FailedAt = null,
                MfaEnabled = account.MfaEnabled
            };
            // Falso: a pessoa saiu durante a conferência.
            return await sessions.SaveAsync(cookie, session, CancellationToken.None) ? new(session) : default;
        }
        finally
        {
            _running.TryRemove(cookie, out _);
        }
    }

    private async Task<VerifiedSession> WithoutAnswerAsync<T>(string cookie, GatewaySession session, IdentityResult<T> answer) where T : class
    {
        if (answer.Status == IdentityStatus.Refused)
        {
            logger.LogWarning("Sessão da conta {UserId} encerrada: o Identity respondeu {Code}. Correlação: {CorrelationId}.",
                session.UserId, answer.Code, answer.CorrelationId);
            await sessions.DeleteAsync(cookie, CancellationToken.None);
            return default;
        }

        session = session with { FailedAt = time.GetUtcNow() };
        return await sessions.SaveAsync(cookie, session, CancellationToken.None) ? WhileDown(session) : default;
    }

    /// <summary>A resposta que a sessão guardada já dá; nulo se é hora de perguntar ao Identity.</summary>
    private VerifiedSession? WithoutAsking(GatewaySession session) =>
        IsWithin(session.CheckedAt, Validity) ? new(session)
        : IsWithin(session.FailedAt, RetryDelay) ? WhileDown(session)
        : null;

    private VerifiedSession WhileDown(GatewaySession session) =>
        IsWithin(session.CheckedAt, MaxWithoutIdentity) ? new(session) : new(null, Unavailable: true);

    /// <summary>Hora no futuro não vale: se o relógio do servidor voltar, a lista não pode durar mais que o prazo.</summary>
    private bool IsWithin(DateTimeOffset? since, TimeSpan limit) =>
        time.GetUtcNow() - since is { } age && age >= TimeSpan.Zero && age < limit;
}
