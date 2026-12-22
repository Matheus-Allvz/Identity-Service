using IdentityService.Modules.M11Esquema.Persistence.Enums;

namespace IdentityService.Modules.M07Chaves.Interface;

public record AccessTokenClaims(Guid Sub, Guid FamilyId, PlatformRole PlatformRole);
