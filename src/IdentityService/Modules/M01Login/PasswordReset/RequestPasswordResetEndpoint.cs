using System.Text.Json;
using IdentityService.Modules.M00Transversal;
using IdentityService.Modules.M00Transversal.Auth;
using IdentityService.Modules.M00Transversal.Errors;
using IdentityService.Modules.M01Login.PasswordReset.Mail;
using Microsoft.AspNetCore.Http;

namespace IdentityService.Modules.M01Login.PasswordReset;

/// <summary>
/// NEW-13, EP-24: <c>POST /api/v1/auth/password-reset/request</c>, anônimo (ignora <c>Authorization</c>, como o EP-16).
/// Corpo estrito <c>{ "email" }</c>: campo desconhecido ou ausente → 400 <c>ERR-VAL-001</c>; e-mail malformado → 422
/// <c>ERR-VAL-003</c>. Qualquer outro caso → <b>202</b> com o mesmo corpo fixo e os mesmos cabeçalhos. O caminho é
/// idêntico para todo e-mail (valida, normaliza, conta os limites, enfileira e responde): nada que dependa da conta
/// acontece aqui (ADR-18 §2.2).
/// </summary>
public static class RequestPasswordResetEndpoint
{
    public const string Path = "/api/v1/auth/password-reset/request";
    public const string FixedMessage = "Se o e-mail estiver cadastrado, enviaremos um código.";

    private static readonly string[] Keys = ["email"];

    public static async Task<IResult> HandleAsync(
        HttpContext httpContext,
        PasswordResetSettings settings,
        IPasswordResetLimiter limiter,
        PasswordResetQueue queue,
        IPasswordResetMetrics metrics,
        IAuthContext authContext,
        ILoggerFactory loggerFactory)
    {
        var root = await PasswordResetBody.ReadStrictAsync(httpContext.Request, Keys);
        var email = CredentialFormat.ValidateEmail(root.GetProperty("email").GetString()!).ToLowerInvariant();

        if (!settings.Enabled || !settings.MailConfigured)
        {
            // Desligada ou sem chave/remetente: responde igual e não enfileira (o aviso sai na subida).
            metrics.Request(PasswordResetRequestResult.Desligado);
        }
        else if (!await limiter.TryRequestAsync(email, authContext.IpAddress))
        {
            // Limite estourado ou Redis fora (falha fechada): responde igual, sem Retry-After.
            metrics.Request(PasswordResetRequestResult.Limitado);
        }
        else if (!queue.TryEnqueue(new PasswordResetWorkItem(email, authContext.IpAddress, authContext.CorrelationId)))
        {
            metrics.Email(PasswordResetEmailKind.Code, PasswordResetEmailResult.Falha);
            loggerFactory.CreateLogger(typeof(RequestPasswordResetEndpoint))
                .LogWarning("Recuperação de senha: fila cheia; pedido de {Email} descartado, correlation_id {CorrelationId}.",
                    EmailMask.Mask(email), authContext.CorrelationId);
        }

        return Results.Json(new { message = FixedMessage }, statusCode: StatusCodes.Status202Accepted);
    }
}

/// <summary>Leitura estrita do corpo JSON das rotas da recuperação (o mesmo padrão do EP-16).</summary>
public static class PasswordResetBody
{
    public static async Task<JsonElement> ReadStrictAsync(HttpRequest request, IReadOnlyCollection<string> keys)
    {
        request.EnableBuffering();
        using var reader = new StreamReader(request.Body, leaveOpen: true);
        var jsonText = await reader.ReadToEndAsync();
        request.Body.Position = 0;

        if (string.IsNullOrWhiteSpace(jsonText))
        {
            throw Invalid();
        }

        JsonDocument doc;
        try
        {
            doc = StrictJson.Parse(jsonText);
        }
        catch (JsonException)
        {
            throw Invalid();
        }

        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw Invalid();
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var prop in root.EnumerateObject())
        {
            if (!seen.Add(prop.Name) ||
                !keys.Contains(prop.Name) ||
                prop.Value.ValueKind != JsonValueKind.String ||
                prop.Value.GetString()!.Contains('\0'))
            {
                throw Invalid();
            }
        }

        if (seen.Count != keys.Count)
        {
            throw Invalid();
        }

        return root;
    }

    private static ApiErrorException Invalid() => new("ERR-VAL-001", "Pedido inválido ou malformado");
}
