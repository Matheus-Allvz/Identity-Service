using StackExchange.Redis;

namespace IdentityService.Modules.M01Login.PasswordReset;

/// <summary>Resultado de registrar uma tentativa contra o código de uma conta.</summary>
public enum PasswordResetAttempt
{
    /// <summary>Não há código para a conta (nunca pedido, vencido, consumido ou esgotado).</summary>
    NoCode,

    /// <summary>Passou do máximo: o código foi apagado.</summary>
    Exceeded,

    /// <summary>Tentativa aceita para verificação.</summary>
    Allowed
}

/// <summary>
/// NEW-13 (ADR-18 §2.4 e §2.6): o código no Redis, sem tabela nem migração. <c>pwreset:code:{user_id}</c> guarda
/// <c>{hash}|{fp}</c> com TTL; <c>pwreset:attempts:{user_id}</c> conta as tentativas com o mesmo TTL.
/// </summary>
public interface IPasswordResetCodeStore
{
    /// <summary>Grava o código da conta, substituindo o anterior e zerando as tentativas, num script atômico.</summary>
    Task StoreAsync(Guid userId, StoredResetCode value, TimeSpan ttl);

    /// <summary>Lê o valor guardado, ou <c>null</c>.</summary>
    Task<StoredResetCode?> ReadAsync(Guid userId);

    /// <summary>
    /// Conta uma tentativa (antes de verificar). Acima de <paramref name="maxAttempts"/> apaga o código. Devolve também o
    /// número da tentativa: o chamador apaga o código se a tentativa <c>maxAttempts</c> errar (<see cref="ConsumeAsync"/>).
    /// </summary>
    Task<(PasswordResetAttempt Result, long Attempt)> RegisterAttemptAsync(Guid userId, int maxAttempts);

    /// <summary>Apaga o código e as tentativas só se o valor ainda é o lido. Só um consumo simultâneo vence.</summary>
    Task<bool> ConsumeAsync(Guid userId, StoredResetCode expected);
}

public sealed class RedisPasswordResetCodeStore : IPasswordResetCodeStore
{
    // Substitui o código e zera as tentativas, com o mesmo TTL.
    internal const string StoreScript = """
        redis.call('SET', KEYS[1], ARGV[1], 'PX', ARGV[2])
        redis.call('SET', KEYS[2], '0', 'PX', ARGV[2])
        return 1
        """;

    // -1 = sem código; 0 = passou do máximo (código apagado); n >= 1 = número da tentativa.
    internal const string AttemptScript = """
        local ttl = redis.call('PTTL', KEYS[1])
        if ttl <= 0 then
            redis.call('DEL', KEYS[2])
            return -1
        end
        local n = redis.call('INCR', KEYS[2])
        redis.call('PEXPIRE', KEYS[2], ttl)
        if n > tonumber(ARGV[1]) then
            redis.call('DEL', KEYS[1], KEYS[2])
            return 0
        end
        return n
        """;

    // Compara e apaga: uso único, inclusive com dois pedidos ao mesmo tempo.
    internal const string ConsumeScript = """
        if redis.call('GET', KEYS[1]) == ARGV[1] then
            redis.call('DEL', KEYS[1], KEYS[2])
            return 1
        end
        return 0
        """;

    private readonly IConnectionMultiplexer _redis;

    public RedisPasswordResetCodeStore(IConnectionMultiplexer redis)
    {
        _redis = redis;
    }

    public static string CodeKey(Guid userId) => $"pwreset:code:{userId:D}";
    public static string AttemptsKey(Guid userId) => $"pwreset:attempts:{userId:D}";

    private IDatabase Database => _redis.GetDatabase();

    public async Task StoreAsync(Guid userId, StoredResetCode value, TimeSpan ttl)
    {
        await Database.ScriptEvaluateAsync(StoreScript,
            [CodeKey(userId), AttemptsKey(userId)],
            [value.Value, (long)ttl.TotalMilliseconds]);
    }

    public async Task<StoredResetCode?> ReadAsync(Guid userId)
    {
        var raw = await Database.StringGetAsync(CodeKey(userId));
        return raw.HasValue ? new StoredResetCode(raw.ToString()) : null;
    }

    public async Task<(PasswordResetAttempt Result, long Attempt)> RegisterAttemptAsync(Guid userId, int maxAttempts)
    {
        var n = (long)await Database.ScriptEvaluateAsync(AttemptScript,
            [CodeKey(userId), AttemptsKey(userId)],
            [maxAttempts]);

        return n switch
        {
            -1 => (PasswordResetAttempt.NoCode, 0),
            0 => (PasswordResetAttempt.Exceeded, maxAttempts + 1),
            _ => (PasswordResetAttempt.Allowed, n)
        };
    }

    public async Task<bool> ConsumeAsync(Guid userId, StoredResetCode expected)
    {
        var deleted = (long)await Database.ScriptEvaluateAsync(ConsumeScript,
            [CodeKey(userId), AttemptsKey(userId)],
            [expected.Value]);
        return deleted == 1;
    }
}
