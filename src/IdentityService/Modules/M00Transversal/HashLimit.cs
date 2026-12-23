using System.Globalization;
using IdentityService.Modules.M00Transversal.Errors;
using Microsoft.AspNetCore.RateLimiting;

namespace IdentityService.Modules.M00Transversal;

/// <summary>
/// As rotas que calculam Argon2 (senha ou código), que ocupa 19 MB por conta, dividem quatro vagas e uma fila (ADR-27 §2.9).
/// Sem o limite, uma rajada de logins esgota a memória e derruba também quem já entrou. A espera é antes do handler: nenhuma
/// conexão com o banco fica presa.
/// </summary>
public static class HashLimit
{
    public const string Policy = "argon2";
    public const int Permits = 4;

    /// <summary>
    /// Medido com 2 processadores e heap de 288 MB: 9 a 10 logins por segundo. As 52 posições acabam em uns 6 s, dentro
    /// dos 10 s que o gateway espera, com folga para uma máquina mais lenta. São mais que os 40 envios que uma origem só
    /// consegue juntar na virada do minuto do limite do gateway: sozinha, ela não enche a fila.
    /// </summary>
    public const int Queue = 48;

    /// <summary>O tempo de a fila andar.</summary>
    public const int RetryAfterSeconds = 5;

    public static IServiceCollection AddHashLimit(this IServiceCollection services) => services.AddRateLimiter(options =>
    {
        options.AddConcurrencyLimiter(Policy, limiter => (limiter.PermitLimit, limiter.QueueLimit) = (Permits, Queue));
        // Quem escreve o problem é o tratador global, como em toda recusa.
        options.OnRejected = (context, _) =>
        {
            context.HttpContext.Response.Headers.RetryAfter = RetryAfterSeconds.ToString(CultureInfo.InvariantCulture);
            throw new HashQueueFullException();
        };
    });

    public static TBuilder LimitHashing<TBuilder>(this TBuilder route) where TBuilder : IEndpointConventionBuilder => route.RequireRateLimiting(Policy);
}

/// <summary>Tipo próprio para o log distinguir a fila cheia do banco ou do Redis fora.</summary>
public sealed class HashQueueFullException() : ApiErrorException("ERR-SYS-002", "Muitas conferências de senha ao mesmo tempo");
