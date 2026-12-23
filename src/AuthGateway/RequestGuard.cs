using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.Diagnostics;

namespace AuthGateway;

/// <summary>
/// Antes de qualquer tela (ADR-27 §2.7): o IP do cliente, que só o Caddy informa, e o <c>Origin</c> dos envios, porque
/// <c>SameSite=Lax</c> não separa subdomínios.
/// </summary>
public sealed class RequestGuard(RequestDelegate next, GatewaySettings settings, TimeProvider time, ILogger<RequestGuard> logger)
{
    private readonly Dictionary<string, DateTimeOffset> _logged = [];

    public async Task InvokeAsync(HttpContext context)
    {
        // A tela de erro refaz o caminho depois de o pedido já ter sido recusado.
        var showingError = context.Features.Get<IStatusCodeReExecuteFeature>() != null || context.Features.Get<IExceptionHandlerFeature>() != null;
        if (showingError || context.Request.Path == "/health")
        {
            await next(context);
            return;
        }

        if (context.Connection.RemoteIpAddress is not { } peer || !settings.TrustedProxy.Contains(Unmap(peer)))
        {
            Refuse(context, StatusCodes.Status400BadRequest, "a conexão não vem da rede do TRUSTED_PROXY");
            return;
        }

        if (ClientIp(context) is not { } clientIp)
        {
            Refuse(context, StatusCodes.Status400BadRequest, "o X-Real-IP falta ou não é um IP");
            return;
        }

        // Daqui em diante, o IP da conexão é o do cliente, como faria o ForwardedHeaders do ASP.NET.
        context.Connection.RemoteIpAddress = clientIp;

        var readOnly = HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method);
        if (!readOnly && context.Request.Headers.Origin != settings.PublicOrigin)
        {
            Refuse(context, StatusCodes.Status403Forbidden, "o Origin do envio não é o do portal");
            return;
        }

        await next(context);
    }

    /// <summary>A origem para o limite de envios, a mesma do Identity (ADR-27 §2.5): o IPv4, ou o /48 do IPv6.</summary>
    public static string Origin(IPAddress clientIp)
    {
        if (clientIp.AddressFamily == AddressFamily.InterNetwork)
        {
            return clientIp.ToString();
        }

        var bytes = clientIp.GetAddressBytes();
        Array.Clear(bytes, 6, 10);
        return new IPAddress(bytes).ToString();
    }

    /// <summary>Uma linha por motivo e por minuto, sem nada do pedido: quem manda milhares não enche o log.</summary>
    private void Refuse(HttpContext context, int status, string reason)
    {
        context.Response.StatusCode = status;
        var now = time.GetUtcNow();
        lock (_logged)
        {
            // Hora no futuro não vale: se o relógio do servidor voltar, o motivo não some do log.
            if (_logged.TryGetValue(reason, out var last) && now - last is var age && age >= TimeSpan.Zero && age < TimeSpan.FromMinutes(1))
            {
                return;
            }

            _logged[reason] = now;
        }

        logger.LogWarning("Pedido recusado com {Status}: {Reason}. As próximas recusas iguais, por 1 minuto, não entram no log.", status, reason);
    }

    private static IPAddress? ClientIp(HttpContext context)
    {
        var raw = context.Request.Headers["X-Real-IP"].ToString();
        if (!IPAddress.TryParse(raw, out var parsed))
        {
            return null;
        }

        // O TryParse aceita número solto como IPv4 e, no IPv6, colchetes com porta e zona.
        var plain = parsed.AddressFamily == AddressFamily.InterNetwork ? parsed.ToString() == raw : !raw.AsSpan().ContainsAny("[]%");
        var ip = Unmap(parsed);
        return plain && !ip.Equals(IPAddress.Any) && !ip.Equals(IPAddress.IPv6Any) ? ip : null;
    }

    /// <summary>Rede em IPv4 com escuta em IPv6 chega como <c>::ffff:a.b.c.d</c>.</summary>
    private static IPAddress Unmap(IPAddress ip) => ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip;
}
