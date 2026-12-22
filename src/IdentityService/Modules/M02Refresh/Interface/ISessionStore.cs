namespace IdentityService.Modules.M02Refresh.Interface;

public record NewSession(string RefreshToken, Guid FamilyId, DateTimeOffset ExpiresAt);

public interface ISessionStore
{
    Task<NewSession> CreateFamilyAsync(Guid userId, string? originIp, CancellationToken cancellationToken = default);

    /// <summary>Famílias distintas que ainda têm linha ACTIVE ou CONSUMED: a <paramref name="familyId"/>, ou todas do usuário (usado pelo C4 para contar sessões, não linhas).</summary>
    Task<IReadOnlyList<Guid>> GetRevocableFamilyIdsAsync(Guid userId, Guid? familyId, CancellationToken cancellationToken = default);
    Task<int> RevokeFamilyAsync(Guid familyId, CancellationToken cancellationToken = default);
    Task<int> RevokeByUserAsync(Guid userId, CancellationToken cancellationToken = default);
}
