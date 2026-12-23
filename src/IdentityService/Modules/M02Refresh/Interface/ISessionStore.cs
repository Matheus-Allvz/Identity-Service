namespace IdentityService.Modules.M02Refresh.Interface;

public record NewSession(string RefreshToken, Guid FamilyId, DateTimeOffset ExpiresAt);

public interface ISessionStore
{
    Task<NewSession> CreateFamilyAsync(Guid userId, string? originIp, CancellationToken cancellationToken = default);

    /// <summary>
    /// Revoga a família e devolve o número de linhas. Esta e <see cref="RevokeByUserAsync"/> travam a conta até o fim da
    /// transação de quem chama, para entrar em fila com o login e o refresh: chamar sempre dentro de uma transação.
    /// </summary>
    Task<int> RevokeFamilyAsync(Guid familyId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Revoga todas as famílias da pessoa, menos <paramref name="keepFamilyId"/>, e devolve quantas <b>famílias</b>
    /// (sessões) caíram, não linhas.
    /// </summary>
    Task<int> RevokeByUserAsync(Guid userId, CancellationToken cancellationToken = default, Guid? keepFamilyId = null);
}
