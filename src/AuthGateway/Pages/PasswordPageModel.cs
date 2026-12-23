using System.Net.Mail;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Mvc;
using StackExchange.Redis;

namespace AuthGateway.Pages;

/// <summary>
/// As três telas que gravam uma senha nova com outra prova no lugar da sessão: a senha temporária ou um código do e-mail. Todas
/// terminam no login, sem entrar sozinhas.
/// </summary>
public abstract class PasswordPageModel(
    IAntiforgery antiforgery, GatewaySettings settings, BrowserSession browser, ILogger logger) : AccessPageModel(antiforgery, settings)
{
    public const string Regra = "De 12 a 128 caracteres, com letra maiúscula, minúscula, número e símbolo.";

    /// <summary>O código digitado volta para a tela: uma senha fraca não o gasta.</summary>
    public string? Codigo { get; private set; }

    /// <summary>O nome do campo com a prova.</summary>
    protected virtual string ProofField => nameof(Codigo);

    /// <summary>Uma resposta só para tudo o que o Identity recusa sem dizer o motivo.</summary>
    protected abstract string Refusal { get; }

    protected abstract Task<IdentityResult<string>> SendAsync(string email, string proof, string password);

    // Sem o cancelamento do pedido: fechar a página não deixa a troca pela metade.
    public async Task<IActionResult> OnPostAsync()
    {
        if (await ReadFormAsync() is not { } form)
        {
            return Page();
        }

        string? proof = form[ProofField], password = form["Nova"];
        Codigo = form[nameof(Codigo)];
        if (string.IsNullOrWhiteSpace(Email) || string.IsNullOrWhiteSpace(proof) || string.IsNullOrEmpty(password))
        {
            return Reject(StatusCodes.Status422UnprocessableEntity, "Preencha todos os campos.");
        }

        var answer = await SendAsync(Email, proof, password);
        if (answer.Status == IdentityStatus.Unavailable)
        {
            return Reject(StatusCodes.Status503ServiceUnavailable, Unavailable);
        }

        if (answer.Status == IdentityStatus.Refused)
        {
            return answer.Code == IdentityClient.InvalidFormat
                ? RejectFormat(proof, password)
                : Reject(StatusCodes.Status401Unauthorized, Refusal);
        }

        await CloseSessionAsync();
        return Redirect(To("/entrar", "senha-nova"));
    }

    /// <summary>O Identity usa um código só para e-mail, senha fraca e senha repetida: aqui se escolhe o campo a apontar.</summary>
    private IActionResult RejectFormat(string proof, string password)
    {
        if (!MailAddress.TryCreate(Email!.Trim(), out var address) || address.Address != Email.Trim())
        {
            return Reject(StatusCodes.Status422UnprocessableEntity, "Confira o e-mail.", "Email");
        }

        // Senha temporária fora da regra é senha errada.
        return ProofField == "Atual" && FollowsRule(password) && password != proof
            ? Reject(StatusCodes.Status401Unauthorized, Refusal)
            : Reject(StatusCodes.Status422UnprocessableEntity, "Esta senha não serve: siga a regra acima e não repita a senha atual.", "Nova");
    }

    private static bool FollowsRule(string password) => password.Length is >= 12 and <= 128
        && password.Any(char.IsUpper) && password.Any(char.IsLower) && password.Any(char.IsDigit) && password.Any(c => !char.IsLetterOrDigit(c));

    /// <summary>
    /// A sessão deste navegador, que pode ser de outra conta, levaria ao portal em vez do login. A senha já mudou: Redis fora não
    /// vira erro, e a sessão da conta cai na próxima conferência.
    /// </summary>
    private async Task CloseSessionAsync()
    {
        try
        {
            await browser.CloseAsync(HttpContext);
        }
        catch (Exception ex) when (ex is RedisException or RedisTimeoutException)
        {
            logger.LogError("Redis fora ao encerrar a sessão depois da senha nova: {Reason}.", ex.GetType().Name);
            SessionCookie.Delete(Response, Settings);
        }
    }
}
