using System.Security.Cryptography;
using System.Text;
using StackExchange.Redis;

namespace IdentityService.Modules.M01Login.PasswordReset;

/// <summary>Janelas dos limites (ADR-18 §2.3): 1 hora para os pedidos e 15 minutos para a redefinição.</summary>
public sealed record PasswordResetLimitWindows(TimeSpan Request, TimeSpan Confirm)
{
    public static readonly PasswordResetLimitWindows Default = new(TimeSpan.FromHours(1), TimeSpan.FromMinutes(15));
}

/// <summary>
/// NEW-13 (ADR-18 §2.3): limites por contagem com janela no Redis. Falha fechada: com o Redis indisponível, a resposta é
/// "limitado" e nada lança. Nenhum sinal sai daqui para a resposta HTTP (a resposta igual é da rota).
/// </summary>
public interface IPasswordResetLimiter
{
    /// <summary>
    /// Conta um pedido (EP-24) por IP, por e-mail e no global, em cascata: o que é recusado num nível não conta nos
    /// seguintes. Falso se algum passou do limite.
    /// </summary>
    Task<bool> TryRequestAsync(string normalizedEmail, string? ip);

    /// <summary>Conta uma tentativa de redefinição (EP-25) por IP. Falso se passou do limite.</summary>
    Task<bool> TryConfirmAsync(string? ip);
}

public sealed class RedisPasswordResetLimiter : IPasswordResetLimiter
{
    // Em cascata, na ordem de KEYS: INCR e, na primeira contagem (ou sem TTL), PEXPIRE com a janela. Na primeira chave
    // acima do limite, recusa SEM tocar nas seguintes. Para o pedido a ordem é IP, e-mail, global: um IP já barrado não
    // gasta o limite do e-mail da vítima nem o teto global (que protege a cota do Resend), e um e-mail barrado não gasta
    // o global. ARGV[1] = janela (ms); ARGV[2..] = limite de cada chave, na ordem de KEYS.
    internal const string CountScript = """
        for i, key in ipairs(KEYS) do
            local n = redis.call('INCR', key)
            if n == 1 or redis.call('PTTL', key) < 0 then
                redis.call('PEXPIRE', key, ARGV[1])
            end
            if n > tonumber(ARGV[i + 1]) then
                return 0
            end
        end
        return 1
        """;

    private const string UnknownIp = "desconhecido";

    private readonly IConnectionMultiplexer _redis;
    private readonly PasswordResetSettings _settings;
    private readonly PasswordResetLimitWindows _windows;
    private readonly ILogger<RedisPasswordResetLimiter> _logger;

    public RedisPasswordResetLimiter(
        IConnectionMultiplexer redis,
        PasswordResetSettings settings,
        ILogger<RedisPasswordResetLimiter> logger,
        PasswordResetLimitWindows? windows = null)
    {
        _redis = redis;
        _settings = settings;
        _logger = logger;
        _windows = windows ?? PasswordResetLimitWindows.Default;
    }

    /// <summary>A chave do e-mail leva só o hash: o e-mail nunca fica em claro no Redis.</summary>
    public static string EmailKey(string normalizedEmail) =>
        $"pwreset:rl:email:{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(normalizedEmail)))}";

    public static string IpKey(string? ip) => $"pwreset:rl:ip:{Ip(ip)}";
    public static string ConfirmIpKey(string? ip) => $"pwreset:rl:confirm:ip:{Ip(ip)}";
    public const string GlobalKey = "pwreset:rl:global";

    private static string Ip(string? ip) => string.IsNullOrWhiteSpace(ip) ? UnknownIp : ip.Trim();

    public Task<bool> TryRequestAsync(string normalizedEmail, string? ip) =>
        CountAsync(
            [IpKey(ip), EmailKey(normalizedEmail), GlobalKey],
            _windows.Request,
            [_settings.LimitPerIp, _settings.LimitPerEmail, _settings.LimitGlobal]);

    public Task<bool> TryConfirmAsync(string? ip) =>
        CountAsync([ConfirmIpKey(ip)], _windows.Confirm, [_settings.LimitConfirmPerIp]);

    private async Task<bool> CountAsync(RedisKey[] keys, TimeSpan window, int[] limits)
    {
        try
        {
            var values = new RedisValue[limits.Length + 1];
            values[0] = (long)window.TotalMilliseconds;
            for (var i = 0; i < limits.Length; i++)
            {
                values[i + 1] = limits[i];
            }

            var allowed = (long)await _redis.GetDatabase().ScriptEvaluateAsync(CountScript, keys, values);
            return allowed == 1;
        }
        catch (Exception ex) when (ex is RedisException or TimeoutException or ObjectDisposedException)
        {
            // Falha fechada: o limite não se contorna derrubando o Redis. Sem e-mail, IP nem chave no log.
            _logger.LogWarning("Recuperação de senha: limite indisponível ({Error}); tratado como limitado.", ex.GetType().Name);
            return false;
        }
    }
}
