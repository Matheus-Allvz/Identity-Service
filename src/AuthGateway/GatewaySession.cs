namespace AuthGateway;

/// <summary>A sessão do navegador, como fica no Redis (ADR-27 §2.7).</summary>
/// <param name="CheckedAt">O início da última chamada ao EP-51 que deu certo.</param>
/// <param name="FailedAt">A última vez em que o Identity não respondeu; nulo depois de uma conferência que deu certo.</param>
/// <param name="MfaEnabled">Se a conta tem segundo fator; falso nas sessões gravadas antes de o campo existir, até a conferência seguinte.</param>
public sealed record GatewaySession(
    Guid UserId,
    string Email,
    string Name,
    bool IsAdmin,
    string AccessToken,
    DateTimeOffset AccessExpiresAt,
    string RefreshToken,
    IReadOnlyList<ProjectView> Projects,
    DateTimeOffset CheckedAt,
    DateTimeOffset CreatedAt,
    DateTimeOffset? FailedAt = null,
    bool MfaEnabled = false);

public sealed record ProjectView(string Slug, string Name, Uri Url, string Icon, string Role);
