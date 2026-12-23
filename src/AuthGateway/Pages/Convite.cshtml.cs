using Microsoft.AspNetCore.Antiforgery;

namespace AuthGateway.Pages;

/// <summary>EP-44: o convidado define a primeira senha.</summary>
public class ConviteModel(IAntiforgery antiforgery, GatewaySettings settings, BrowserSession browser, IIdentityClient identity, ILogger<ConviteModel> logger)
    : PasswordPageModel(antiforgery, settings, browser, logger)
{
    protected override string Refusal =>
        "E-mail ou código incorretos, ou o convite venceu ou já foi aceito. Se já criou a senha, entre com ela; senão, peça outro convite a quem administra o portal.";

    protected override Task<IdentityResult<string>> SendAsync(string email, string proof, string password) =>
        identity.AcceptInviteAsync(email, proof, password, ClientIp, CancellationToken.None);
}
