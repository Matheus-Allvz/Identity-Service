namespace IdentityService.Modules.M08Acessos.Interface;

public interface IAccessQueries
{
    Task<AccessResult> CheckUserAsync(Guid userId, long? tRef, CancellationToken cancellationToken = default);
}
