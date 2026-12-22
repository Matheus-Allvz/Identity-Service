using IdentityService.Modules.M11Esquema.Persistence.Enums;

namespace IdentityService.Modules.M00Transversal.Auth;

public interface IAuthContext
{
    string? Jti { get; }
    Guid? UserId { get; }
    Guid? FamilyId { get; }
    long? Iat { get; }
    long? Exp { get; }
    PlatformRole? PlatformRole { get; }
    bool IsAuthenticated { get; }
    Guid CorrelationId { get; }
    string IpAddress { get; }
}
