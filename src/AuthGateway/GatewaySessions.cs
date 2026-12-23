using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using StackExchange.Redis;

namespace AuthGateway;

public interface IGatewaySessions
{
    /// <summary>Guarda uma sessão nova e devolve o valor do cookie.</summary>
    Task<string> CreateAsync(GatewaySession s, CancellationToken ct);

    /// <summary>A sessão, com o prazo sem uso renovado; nulo se não existe ou venceu.</summary>
    Task<GatewaySession?> GetAsync(string cookie, CancellationToken ct);

    /// <summary>Atualiza a sessão se ela ainda existir: nunca recria uma já apagada. Falso: ela não existe mais.</summary>
    Task<bool> SaveAsync(string cookie, GatewaySession s, CancellationToken ct);

    Task DeleteAsync(string cookie, CancellationToken ct);
}

/// <summary>
/// Sessões no Redis (ADR-27 §2.7): <c>gw:sess:{sha256(cookie)}</c>, com 7 dias sem uso ou 30 no total. Quem lê o Redis não
/// consegue montar o cookie.
/// </summary>
public sealed class GatewaySessions(IConnectionMultiplexer redis, TimeProvider time) : IGatewaySessions
{
    public static readonly TimeSpan MaxAge = TimeSpan.FromDays(30);
    private static readonly TimeSpan MaxIdle = TimeSpan.FromDays(7);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true
    };

    public async Task<string> CreateAsync(GatewaySession s, CancellationToken ct)
    {
        var cookie = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
        await redis.GetDatabase().StringSetAsync(Key(cookie), JsonSerializer.Serialize(s, JsonOptions), TimeLeft(s)).WaitAsync(ct);
        return cookie;
    }

    public async Task<GatewaySession?> GetAsync(string cookie, CancellationToken ct)
    {
        var db = redis.GetDatabase();
        var stored = await db.StringGetAsync(Key(cookie)).WaitAsync(ct);
        if (stored.IsNull || Read(stored.ToString()) is not { } session || TimeLeft(session) is not { Ticks: > 0 } timeLeft)
        {
            return null;
        }

        await db.KeyExpireAsync(Key(cookie), timeLeft).WaitAsync(ct);
        return session;
    }

    public async Task<bool> SaveAsync(string cookie, GatewaySession s, CancellationToken ct) =>
        // XX: só grava por cima do que existe. Uma saída no meio do caminho continua valendo.
        TimeLeft(s) is { Ticks: > 0 } timeLeft
        && await redis.GetDatabase().StringSetAsync(Key(cookie), JsonSerializer.Serialize(s, JsonOptions), timeLeft, When.Exists).WaitAsync(ct);

    public Task DeleteAsync(string cookie, CancellationToken ct) => redis.GetDatabase().KeyDeleteAsync(Key(cookie)).WaitAsync(ct);

    private static RedisKey Key(string cookie) => "gw:sess:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(cookie)));

    /// <summary>Os 7 dias sem uso, ou o que falta para os 30 se for menos.</summary>
    private TimeSpan TimeLeft(GatewaySession s)
    {
        var total = s.CreatedAt + MaxAge - time.GetUtcNow();
        return total < MaxIdle ? total : MaxIdle;
    }

    /// <summary>Conteúdo que esta versão não entende vale como sessão ausente: a pessoa entra de novo.</summary>
    private static GatewaySession? Read(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<GatewaySession>(json, JsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
