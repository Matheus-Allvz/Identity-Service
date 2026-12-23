using System.Security.Cryptography;
using System.Text;
using IdentityService.Modules.M01Login.PasswordReset;
using IdentityService.Modules.M11Esquema.Persistence.Entities;
using Microsoft.IdentityModel.Tokens;
using StackExchange.Redis;

namespace IdentityService.Modules.M01Login.SegundoFator;

/// <summary>
/// Login com a senha certa à espera do segundo fator. <paramref name="Enroll"/>: a conta ainda vai cadastrá-lo, e
/// <paramref name="SecretEnc"/> é o segredo pendente, já cifrado. <paramref name="Raw"/> é o valor lido do Redis.
/// </summary>
public sealed record PendingLogin(string Raw, Guid UserId, string PasswordFingerprint, bool Enroll, byte[]? SecretEnc);

/// <summary>
/// O <c>mfa_token</c> (ADR-27 §2.6): 256 bits, só como hash no Redis, por 5 minutos e 5 tentativas. Usa os scripts do
/// código de redefinição: tentativa contada de forma atômica e consumo por comparação.
/// </summary>
public sealed class MfaTokenStore(IConnectionMultiplexer redis)
{
    public const int MaxAttempts = 5;
    private static readonly TimeSpan Ttl = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan WrongCodesTtl = TimeSpan.FromMinutes(15);

    private IDatabase Database => redis.GetDatabase();

    public async Task<string> IssueAsync(UserAccount user)
    {
        var token = Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(32));
        var enroll = user.MfaEnabledAt == null;
        await Database.ScriptEvaluateAsync(RedisPasswordResetCodeStore.StoreScript, Keys(token),
            [$"{user.Id:D}|{PasswordResetCode.Fingerprint(user.PasswordHash)}|{(enroll ? 1 : 0)}|", (long)Ttl.TotalMilliseconds]);
        return token;
    }

    public async Task<PendingLogin?> ReadAsync(string token)
    {
        var raw = (string?)await Database.StringGetAsync(Keys(token)[0]);
        if (raw == null)
        {
            return null;
        }

        var parts = raw.Split('|');
        return new PendingLogin(raw, Guid.Parse(parts[0]), parts[1], parts[2] == "1", parts[3] == "" ? null : Convert.FromBase64String(parts[3]));
    }

    /// <summary>Guarda o segredo pendente no lugar do anterior, sem mudar prazo nem tentativas. Falso se o token já não vale.</summary>
    public Task<bool> SetSecretAsync(string token, PendingLogin pending, byte[] secretEnc) =>
        Database.StringSetAsync(Keys(token)[0], pending.Raw[..(pending.Raw.LastIndexOf('|') + 1)] + Convert.ToBase64String(secretEnc),
            expiry: null, keepTtl: true, when: When.Exists);

    /// <summary>Conta a tentativa antes de conferir o código. Devolve o número dela, ou 0 se não pode conferir.</summary>
    public async Task<long> RegisterAttemptAsync(string token) =>
        Math.Max(0, (long)await Database.ScriptEvaluateAsync(RedisPasswordResetCodeStore.AttemptScript, Keys(token), [MaxAttempts]));

    /// <summary>Encerra o token. Falso se outro pedido o usou ou trocou o segredo pendente.</summary>
    public async Task<bool> ConsumeAsync(string token, PendingLogin pending) =>
        (long)await Database.ScriptEvaluateAsync(RedisPasswordResetCodeStore.ConsumeScript, Keys(token), [pending.Raw]) == 1;

    /// <summary>
    /// Códigos errados da conta, somados entre tokens. O prazo recomeça a cada erro e é maior que o do token, então os 5
    /// erros de um mesmo token sempre contam seguidos.
    /// </summary>
    public async Task<long> CountWrongCodeAsync(Guid userId)
    {
        RedisKey key = $"mfa:wrong:{userId:D}";
        var count = await Database.StringIncrementAsync(key);
        await Database.KeyExpireAsync(key, WrongCodesTtl);
        return count;
    }

    private static RedisKey[] Keys(string token)
    {
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
        return [$"mfa:token:{hash}", $"mfa:attempts:{hash}"];
    }
}
