using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.Diagnostics;

namespace AuthGateway;

/// <summary>
/// Antes de qualquer tela (ADR-27 §2.7): o IP do cliente, que só o Caddy informa, e o <c>Origin</c> dos envios, porque
/// <c>SameSite=Lax</c> não separa subdomínios.
/// </summary>
public sealed class RequestGuard(RequestDelegate next, GatewaySettings settings)
{
    public async Task InvokeAsync(HttpContext context)
    {
        // A tela de erro refaz o caminho depois de o pedido já ter sido recusado.
        var showingError = context.Features.Get<IStatusCodeReExecuteFeature>() != null || context.Features.Get<IExceptionHandlerFeature>() != null;
        if (showingError || context.Request.Path == "/health")
        {
            await next(context);
            return;
        }

        if (ClientIp(context) is not { } clientIp)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        // Daqui em diante, o IP da conexão é o do cliente, como faria o ForwardedHeaders do ASP.NET.
        context.Connection.RemoteIpAddress = clientIp;

        var readOnly = HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method);
        if (!readOnly && context.Request.Headers.Origin != settings.PublicOrigin)
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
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

    private IPAddress? ClientIp(HttpContext context)
    {
        // Rede em IPv4 com escuta em IPv6 chega como ::ffff:a.b.c.d.
        if (context.Connection.RemoteIpAddress is not { } peer || !settings.TrustedProxy.Contains(Unmap(peer)))
        {
            return null;
        }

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

    private static IPAddress Unmap(IPAddress ip) => ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip;
}
