namespace AuthGateway;

/// <summary>A sessão do navegador, como fica no Redis (ADR-27 §2.7). <c>CheckedAt</c> é o início da chamada ao EP-51.</summary>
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
    DateTimeOffset CreatedAt);

public sealed record ProjectView(string Slug, string Name, Uri Url, string Icon, string Role);
