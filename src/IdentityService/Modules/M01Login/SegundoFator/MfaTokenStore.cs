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
    private const int WrongCodesLimit = 100;
    private static readonly TimeSpan Ttl = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan WrongCodesTtl = TimeSpan.FromHours(24);
    private const int RequestsPerOrigin = 20;
    private static readonly TimeSpan RequestsWindow = TimeSpan.FromMinutes(15);

    // Grava o segredo só se o token ainda não tem um, sem mudar o prazo, e devolve o valor que vale.
    private const string SecretScript = """
        if redis.call('GET', KEYS[1]) == ARGV[1] then
            redis.call('SET', KEYS[1], ARGV[2], 'KEEPTTL')
        end
        return redis.call('GET', KEYS[1])
        """;

    private IDatabase Database => redis.GetDatabase();

    /// <summary>
    /// Conta um pedido da origem (a do <see cref="LoginThrottle"/>) na cota do segundo fator, uma só para as rotas do login e da gestão. Falso se passou dela. Redis fora do ar
    /// lança (503), como no login.
    /// </summary>
    public async Task<bool> TryRequestAsync(string ip) =>
        (long)await Database.ScriptEvaluateAsync(RedisPasswordResetLimiter.CountScript, [$"mfa:rl:ip:{LoginThrottle.Origin(ip)}"],
            [(long)RequestsWindow.TotalMilliseconds, RequestsPerOrigin]) == 1;

    public async Task<string> IssueAsync(UserAccount user)
    {
        var token = Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(32));
        var enroll = user.MfaEnabledAt == null;
        await Database.ScriptEvaluateAsync(RedisPasswordResetCodeStore.StoreScript, Keys(token),
            [$"{user.Id:D}|{PasswordResetCode.Fingerprint(user.PasswordHash)}|{(enroll ? 1 : 0)}|", (long)Ttl.TotalMilliseconds]);
        return token;
    }

    public async Task<PendingLogin?> ReadAsync(string token) => Parse((string?)await Database.StringGetAsync(Keys(token)[0]));

    private static PendingLogin? Parse(string? raw)
    {
        if (raw == null)
        {
            return null;
        }

        var parts = raw.Split('|');
        return new PendingLogin(raw, Guid.Parse(parts[0]), parts[1], parts[2] == "1", parts[3] == "" ? null : Convert.FromBase64String(parts[3]));
    }

    /// <summary>
    /// Guarda o segredo pendente, sem mudar prazo nem tentativas. Se outro pedido guardou antes, vale o dele: é o do QR
    /// que a pessoa pode já ter lido. Devolve o que vale, ou nada se o token já não serve.
    /// </summary>
    public async Task<PendingLogin?> SetSecretAsync(string token, PendingLogin pending, byte[] secretEnc) =>
        Parse((string?)await Database.ScriptEvaluateAsync(SecretScript, [Keys(token)[0]], [pending.Raw, pending.Raw + Convert.ToBase64String(secretEnc)]));

    /// <summary>Conta a tentativa antes de conferir o código. Devolve o número dela, ou 0 se não pode conferir.</summary>
    public async Task<long> RegisterAttemptAsync(string token) =>
        Math.Max(0, (long)await Database.ScriptEvaluateAsync(RedisPasswordResetCodeStore.AttemptScript, Keys(token), [MaxAttempts]));

    /// <summary>Encerra o token. Falso se outro pedido o usou.</summary>
    public async Task<bool> ConsumeAsync(string token, PendingLogin pending) =>
        (long)await Database.ScriptEvaluateAsync(RedisPasswordResetCodeStore.ConsumeScript, Keys(token), [pending.Raw]) == 1;

    /// <summary>
    /// Códigos errados da conta, somados entre tokens. O prazo, longo, recomeça a cada erro: quem erra pouco e
    /// espera também acaba somando falhas. Passado o teto, o prazo não recomeça, e o bloqueio sempre acaba.
    /// </summary>
    public async Task<long> CountWrongCodeAsync(Guid userId)
    {
        var count = await Database.StringIncrementAsync(WrongCodesKey(userId));
        if (count <= WrongCodesLimit)
        {
            await Database.KeyExpireAsync(WrongCodesKey(userId), WrongCodesTtl);
        }

        return count;
    }

    /// <summary>A conta chegou ao teto de códigos errados e não aceita TOTP até o prazo vencer ou o contador ser zerado.</summary>
    public async Task<bool> IsTotpBlockedAsync(Guid userId) =>
        (long)await Database.StringGetAsync(WrongCodesKey(userId)) >= WrongCodesLimit;

    /// <summary>Zera os códigos errados: código certo ou ação do administrador. Verdadeiro se havia o que zerar.</summary>
    public Task<bool> ForgetWrongCodesAsync(Guid userId) => Database.KeyDeleteAsync(WrongCodesKey(userId));

    internal static RedisKey WrongCodesKey(Guid userId) => $"mfa:wrong:{userId:D}";

    // Aparelho em cadastro numa sessão aberta. Chave própria, por conta: nada que as rotas anônimas recebam chega nela.
    // Quem chama tem a conta travada, então leitura, tentativa e troca não correm entre si.

    /// <summary>Guarda o segredo pendente, cifrado, por 5 minutos e 5 tentativas. Vale só para <paramref name="owner"/>.</summary>
    public Task StoreDeviceAsync(Guid userId, string owner, byte[] secretEnc) =>
        Database.ScriptEvaluateAsync(RedisPasswordResetCodeStore.StoreScript, DeviceKeys(userId),
            [$"{owner}|{Convert.ToBase64String(secretEnc)}", (long)Ttl.TotalMilliseconds]);

    /// <summary>O segredo pendente, ou nada se venceu ou se é de outro <paramref name="owner"/>.</summary>
    public async Task<byte[]?> ReadDeviceAsync(Guid userId, string owner) =>
        (string?)await Database.StringGetAsync(DeviceKeys(userId)[0]) is { } raw && raw.StartsWith(owner + "|", StringComparison.Ordinal)
            ? Convert.FromBase64String(raw[(owner.Length + 1)..])
            : null;

    /// <summary>Como <see cref="RegisterAttemptAsync"/>, para o aparelho em cadastro.</summary>
    public async Task<long> RegisterDeviceAttemptAsync(Guid userId) =>
        Math.Max(0, (long)await Database.ScriptEvaluateAsync(RedisPasswordResetCodeStore.AttemptScript, DeviceKeys(userId), [MaxAttempts]));

    public Task DeleteDeviceAsync(Guid userId) => Database.KeyDeleteAsync(DeviceKeys(userId));

    internal static RedisKey[] DeviceKeys(Guid userId) => [$"mfa:device:{userId:D}", $"mfa:device-attempts:{userId:D}"];

    private static RedisKey[] Keys(string token)
    {
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
        return [$"mfa:token:{hash}", $"mfa:attempts:{hash}"];
    }
}
