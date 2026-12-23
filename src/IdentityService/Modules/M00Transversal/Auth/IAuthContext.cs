using IdentityService.Modules.M11Esquema.Persistence.Enums;

namespace IdentityService.Modules.M00Transversal.Auth;

public interface IAuthContext
{
    string? Jti { get; }
    Guid? UserId { get; }
    Guid? FamilyId { get; }
    long? Iat { get; }
    long? Exp { get; }
    /// <summary>Papel que o token traz, só para o <c>/auth/me</c> mostrar. Não autoriza nada: isso é do <see cref="WriteGuard"/>.</summary>
    PlatformRole? PlatformRole { get; }
    bool IsAuthenticated { get; }
    Guid CorrelationId { get; }
    string IpAddress { get; }
}
