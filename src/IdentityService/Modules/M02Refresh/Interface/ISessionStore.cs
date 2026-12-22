namespace IdentityService.Modules.M02Refresh.Interface;

public record NewSession(string RefreshToken, Guid FamilyId, DateTimeOffset ExpiresAt);

public interface ISessionStore
{
    Task<NewSession> CreateFamilyAsync(Guid userId, string? originIp, CancellationToken cancellationToken = default);

    /// <summary>Famílias distintas que ainda têm linha ACTIVE ou CONSUMED: a <paramref name="familyId"/>, ou todas do usuário (usado pelo C4 para contar sessões, não linhas).</summary>
    Task<IReadOnlyList<Guid>> GetRevocableFamilyIdsAsync(Guid userId, Guid? familyId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Revoga a família. Esta e <see cref="RevokeByUserAsync"/> travam a linha da conta até o fim da transação de quem
    /// chama, para entrar em fila com o refresh: chamar sempre dentro de uma transação.
    /// </summary>
    Task<int> RevokeFamilyAsync(Guid familyId, CancellationToken cancellationToken = default);
    Task<int> RevokeByUserAsync(Guid userId, CancellationToken cancellationToken = default);
}
