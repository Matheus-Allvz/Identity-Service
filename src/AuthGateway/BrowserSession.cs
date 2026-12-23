using System.Net;
using StackExchange.Redis;

namespace AuthGateway;

/// <param name="Cookie">O valor a gravar no navegador.</param>
public sealed record OpenedSession(GatewaySession Session, string Cookie);

/// <summary>Abre e encerra a sessão do navegador, no gateway e no Identity juntos.</summary>
public sealed class BrowserSession(
    IIdentityClient identity, IGatewaySessions sessions, PendingLogins pendings, AccountChanges changes, GatewaySettings settings,
    TimeProvider time, ILogger<BrowserSession> logger)
{
    /// <summary>
    /// O fim de todo login. Com os tokens já há uma sessão aberta no Identity: ou ela vira uma do gateway, no lugar da que o
    /// navegador tinha, ou é encerrada. Quem chama grava o cookie.
    /// </summary>
    /// <param name="ct">Cancelado antes de a sessão nascer, ela é encerrada, e a anterior continua.</param>
    public async Task<IdentityResult<OpenedSession>> OpenAsync(HttpContext context, SessionTokens tokens, CancellationToken ct)
    {
        var clientIp = context.Connection.RemoteIpAddress!;
        var now = time.GetUtcNow();
        var projects = await identity.GetProjectsAsync(tokens.AccessToken, clientIp, CancellationToken.None);
        if (projects.Value is not { } account)
        {
            await identity.EndSessionAsync(tokens, null, clientIp, time, logger);
            return new(projects.Status);
        }

        var session = new GatewaySession(account.UserId, account.Email, account.Name, account.IsAdmin,
            tokens.AccessToken, tokens.AccessExpiresAt, tokens.RefreshToken, account.Projects, CheckedAt: now, CreatedAt: now,
            MfaEnabled: account.MfaEnabled);
        GatewaySession? previous = null;
        try
        {
            ct.ThrowIfCancellationRequested();
            if (SessionCookie.Read(context.Request) is { } oldCookie)
            {
                previous = await sessions.GetAsync(oldCookie, CancellationToken.None);
                await sessions.DeleteAsync(oldCookie, CancellationToken.None);
                changes.Drop(oldCookie);
            }

            return new(IdentityStatus.Ok, new OpenedSession(session, await sessions.CreateAsync(session, CancellationToken.None)));
        }
        catch
        {
            await EndAsync(session, clientIp);
            throw;
        }
        finally
        {
            if (previous != null)
            {
                await EndAsync(previous, clientIp);
            }
        }
    }

    /// <summary>
    /// Encerra a sessão deste navegador, se houver, e esquece o que só estava na memória: o login pendente e as mudanças na
    /// conta, com os códigos deles. Redis fora lança, e o cookie da sessão fica: sem ele, ninguém mais a encerraria.
    /// </summary>
    public async Task CloseAsync(HttpContext context)
    {
        pendings.Drop(context);
        if (SessionCookie.Read(context.Request) is not { } cookie)
        {
            return;
        }

        changes.Drop(cookie);
        var session = await sessions.GetAsync(cookie, CancellationToken.None);
        if (session == null)
        {
            return; // já tinha terminado; o cookie do navegador pode ser de uma nova, aberta em outra aba durante este pedido
        }

        await sessions.DeleteAsync(cookie, CancellationToken.None);
        SessionCookie.Delete(context.Response, settings);
        await EndAsync(session, context.Connection.RemoteIpAddress!);
    }

    /// <summary>
    /// A sessão deste navegador depois de uma mudança que já valeu no Identity. Redis fora não vira erro: a sessão da conta cai
    /// na próxima conferência.
    /// </summary>
    public async Task CloseAfterChangeAsync(HttpContext context)
    {
        try
        {
            await CloseAsync(context);
        }
        catch (Exception ex) when (ex is RedisException or RedisTimeoutException)
        {
            logger.LogError("Redis fora ao encerrar a sessão depois de uma mudança na conta: {Reason}.", ex.GetType().Name);
            SessionCookie.Delete(context.Response, settings);
        }
    }

    /// <summary>Encerra uma sessão cujo cookie nunca chegou ao navegador.</summary>
    public async Task DiscardAsync(OpenedSession opened, IPAddress clientIp)
    {
        try
        {
            await sessions.DeleteAsync(opened.Cookie, CancellationToken.None);
        }
        catch (Exception ex) when (ex is RedisException or RedisTimeoutException)
        {
            // Ninguém tem o cookie: ela vence sozinha.
            logger.LogWarning("Sessão não entregue ficou no Redis: {Reason}.", ex.GetType().Name);
        }

        await EndAsync(opened.Session, clientIp);
    }

    private Task EndAsync(GatewaySession session, IPAddress clientIp) => identity.EndSessionAsync(
        new(session.AccessToken, session.AccessExpiresAt, session.RefreshToken), session.UserId, clientIp, time, logger);
}
