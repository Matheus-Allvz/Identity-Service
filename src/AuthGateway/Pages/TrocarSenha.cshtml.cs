using Microsoft.AspNetCore.Antiforgery;

namespace AuthGateway.Pages;

/// <summary>EP-16: troca a senha temporária. O Identity recusa quem não tem uma, e a tela aponta o caminho por e-mail.</summary>
public class TrocarSenhaModel(IAntiforgery antiforgery, GatewaySettings settings, BrowserSession browser, IIdentityClient identity, ILogger<TrocarSenhaModel> logger)
    : PasswordPageModel(antiforgery, settings, browser, logger)
{
    protected override string ProofField => "Atual";
    protected override string Refusal =>
        "E-mail ou senha temporária incorretos, ou esta senha temporária venceu, já foi trocada ou está bloqueada no momento. "
        + "Se a sua senha não é temporária, use o código por e-mail.";

    protected override Task<IdentityResult<string>> SendAsync(string email, string proof, string password) =>
        identity.ChangePasswordAsync(email, proof, password, ClientIp, CancellationToken.None);
}
