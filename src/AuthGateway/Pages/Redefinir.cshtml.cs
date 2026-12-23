using Microsoft.AspNetCore.Antiforgery;

namespace AuthGateway.Pages;

/// <summary>EP-25: senha nova com o código pedido em <c>/esqueci</c>.</summary>
public class RedefinirModel(IAntiforgery antiforgery, GatewaySettings settings, BrowserSession browser, IIdentityClient identity, ILogger<RedefinirModel> logger)
    : PasswordPageModel(antiforgery, settings, browser, logger)
{
    protected override string Refusal =>
        "E-mail ou código incorretos, ou o código venceu ou já foi usado. Confira o e-mail mais recente ou peça outro código.";

    protected override Task<IdentityResult<string>> SendAsync(string email, string proof, string password) =>
        identity.ResetPasswordAsync(email, proof, password, ClientIp, CancellationToken.None);
}
