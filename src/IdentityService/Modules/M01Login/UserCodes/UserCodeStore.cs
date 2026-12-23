using IdentityService.Modules.M01Login.Interface;
using IdentityService.Modules.M01Login.PasswordReset;
using StackExchange.Redis;

namespace IdentityService.Modules.M01Login.UserCodes;

/// <summary>
/// C7 (TDD §4.5): famílias de código por usuário com o mesmo esquema do <see cref="RedisPasswordResetCodeStore"/>:
/// <c>{prefixo}:code:{user_id}</c> (hash + carga) e <c>{prefixo}:attempts:{user_id}</c>, com o mesmo TTL.
/// </summary>
public sealed record UserCodeFamily(string Prefix)
{
    /// <summary>Convite (EP-54, EP-44): carga = impressão da senha.</summary>
    public static readonly UserCodeFamily Invite = new("invite");

    /// <summary>Troca de e-mail (EP-34, EP-35): carga = impressão da senha, <c>|</c> e novo e-mail; tem também o contador <c>limit</c>.</summary>
    public static readonly UserCodeFamily EmailChange = new("email-change");

    public string CodeKey(Guid userId) => $"{Prefix}:code:{userId:D}";
    public string AttemptsKey(Guid userId) => $"{Prefix}:attempts:{userId:D}";
    public string LimitKey(Guid userId) => $"{Prefix}:limit:{userId:D}";
}

/// <summary>
/// Valor guardado: <c>{hash Argon2id}|{carga}</c>. O hash nunca tem <c>|</c>, então a divisão é no primeiro <c>|</c>
/// (a carga, como um e-mail, pode ter).
/// </summary>
public sealed record StoredUserCode(string Value)
{
    public string Hash => Value[..Value.IndexOf('|')];
    public string Payload => Value[(Value.IndexOf('|') + 1)..];

    public static StoredUserCode Create(string codeHash, string payload) => new($"{codeHash}|{payload}");
}

/// <summary>Hash e conferência do código com o <see cref="IPasswordHasher"/>: o código em claro nunca vai ao Redis.</summary>
public sealed class UserCodes
{
    private readonly IPasswordHasher _hasher;

    public UserCodes(IPasswordHasher hasher)
    {
        _hasher = hasher;
    }

    public StoredUserCode Protect(string code, string payload) => StoredUserCode.Create(_hasher.HashPassword(code), payload);

    public bool Matches(StoredUserCode stored, string normalizedCode) => _hasher.VerifyPassword(normalizedCode, stored.Hash);

    public void VerifyDummy(string normalizedCode) => _hasher.VerifyPasswordDummy(normalizedCode);
}

public interface IUserCodeStore
{
    /// <summary>Grava o código, substituindo o anterior e zerando as tentativas, num script atômico.</summary>
    Task StoreAsync(UserCodeFamily family, Guid userId, StoredUserCode value, TimeSpan ttl);

    Task<StoredUserCode?> ReadAsync(UserCodeFamily family, Guid userId);

    /// <summary>Conta uma tentativa antes de verificar; acima de <paramref name="maxAttempts"/> apaga o código.</summary>
    Task<(PasswordResetAttempt Result, long Attempt)> RegisterAttemptAsync(UserCodeFamily family, Guid userId, int maxAttempts);

    /// <summary>Apaga o código e as tentativas só se o valor ainda é o lido (uso único).</summary>
    Task<bool> ConsumeAsync(UserCodeFamily family, Guid userId, StoredUserCode expected);

    /// <summary>Soma um pedido no contador <c>limit</c> (janela fixa a partir do primeiro) e devolve o total.</summary>
    Task<long> RegisterRequestAsync(UserCodeFamily family, Guid userId, TimeSpan window);
}

public sealed class RedisUserCodeStore : IUserCodeStore
{
    private const string LimitScript = """
        local n = redis.call('INCR', KEYS[1])
        if n == 1 then
            redis.call('PEXPIRE', KEYS[1], ARGV[1])
        end
        return n
        """;

    private readonly IConnectionMultiplexer _redis;

    public RedisUserCodeStore(IConnectionMultiplexer redis)
    {
        _redis = redis;
    }

    private IDatabase Database => _redis.GetDatabase();

    public async Task StoreAsync(UserCodeFamily family, Guid userId, StoredUserCode value, TimeSpan ttl)
    {
        await Database.ScriptEvaluateAsync(RedisPasswordResetCodeStore.StoreScript,
            [family.CodeKey(userId), family.AttemptsKey(userId)],
            [value.Value, (long)ttl.TotalMilliseconds]);
    }

    public async Task<StoredUserCode?> ReadAsync(UserCodeFamily family, Guid userId)
    {
        var raw = await Database.StringGetAsync(family.CodeKey(userId));
        return raw.HasValue ? new StoredUserCode(raw.ToString()) : null;
    }

    public async Task<(PasswordResetAttempt Result, long Attempt)> RegisterAttemptAsync(UserCodeFamily family, Guid userId, int maxAttempts)
    {
        var n = (long)await Database.ScriptEvaluateAsync(RedisPasswordResetCodeStore.AttemptScript,
            [family.CodeKey(userId), family.AttemptsKey(userId)],
            [maxAttempts]);

        return n switch
        {
            -1 => (PasswordResetAttempt.NoCode, 0),
            0 => (PasswordResetAttempt.Exceeded, maxAttempts + 1),
            _ => (PasswordResetAttempt.Allowed, n)
        };
    }

    public async Task<bool> ConsumeAsync(UserCodeFamily family, Guid userId, StoredUserCode expected)
    {
        var deleted = (long)await Database.ScriptEvaluateAsync(RedisPasswordResetCodeStore.ConsumeScript,
            [family.CodeKey(userId), family.AttemptsKey(userId)],
            [expected.Value]);
        return deleted == 1;
    }

    public async Task<long> RegisterRequestAsync(UserCodeFamily family, Guid userId, TimeSpan window) =>
        (long)await Database.ScriptEvaluateAsync(LimitScript, [family.LimitKey(userId)], [(long)window.TotalMilliseconds]);
}
