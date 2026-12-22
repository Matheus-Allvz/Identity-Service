using IdentityService.Modules.M11Esquema.Persistence.Enums;

namespace IdentityService.Modules.M00Transversal.Auth;

public class AuthContext : IAuthContext
{
    public string? Jti { get; set; }
    public Guid? UserId { get; set; }
    public Guid? FamilyId { get; set; }
    public long? Iat { get; set; }
    public long? Exp { get; set; }
    public PlatformRole? PlatformRole { get; set; }
    public bool IsAuthenticated { get; set; }
    public Guid CorrelationId { get; set; }
    public string IpAddress { get; set; } = "0.0.0.0";
}
