namespace IdentityService.Modules.M08Acessos.Interface;

public record AccessResult(bool Ok, string? ErrorCode)
{
    public static AccessResult Success() => new(true, null);
    public static AccessResult Failure(string errorCode) => new(false, errorCode);
}
