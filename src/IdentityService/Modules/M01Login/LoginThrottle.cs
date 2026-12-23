using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using IdentityService.Modules.M11Esquema.Persistence.Entities;

namespace IdentityService.Modules.M01Login;

/// <summary>
/// Falhas de login dos últimos 15 minutos, por origem e somadas na conta (ADR-27 §2.5): 5 bloqueiam a origem para aquela
/// conta, 50 travam a conta. Ficam na própria linha da conta (<c>login_failures</c>), e quem grava a tem travada: a contagem
/// é atômica e confirma junto com a auditoria. Zerar tudo é gravar nulo.
/// </summary>
public static class LoginThrottle
{
    public const int OriginLimit = 5;
    public const int AccountLimit = 50;
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(15);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true
    };

    private sealed record OriginState(List<DateTimeOffset> Failures, DateTimeOffset? BlockedUntil);

    private sealed record State(List<DateTimeOffset> Account, Dictionary<string, OriginState> Origins);

    /// <summary>Com <paramref name="logger"/>, avisa se a contagem guardada está ilegível.</summary>
    public static bool IsBlocked(UserAccount user, string? ip, DateTimeOffset now, ILogger? logger = null) =>
        Read(user, now, logger).Origins.GetValueOrDefault(Origin(ip))?.BlockedUntil != null;

    /// <summary>
    /// A soma da conta está no teto. Só decide na conta suspensa, que não vira <c>LOCKED</c>: nas outras, quem decide é a trava.
    /// </summary>
    public static bool IsAtAccountLimit(UserAccount user, DateTimeOffset now) => Read(user, now).Account.Count >= AccountLimit;

    /// <summary>Soma uma falha de uma origem que não está bloqueada. Verdadeiro se foi a que a bloqueou.</summary>
    public static bool AddFailure(UserAccount user, string? ip, DateTimeOffset now)
    {
        var state = Read(user, now);
        state.Account.Add(now);
        if (state.Account.Count >= AccountLimit)
        {
            // As que levaram ao teto valem a partir da última: ele dura 15 minutos inteiros e acaba de uma vez, como a trava.
            state = state with { Account = [.. Enumerable.Repeat(now, AccountLimit)] };
        }

        var origin = Origin(ip);
        var failures = state.Origins.GetValueOrDefault(origin)?.Failures ?? [];
        failures.Add(now);
        var blocked = failures.Count >= OriginLimit;
        // As falhas saem da janela antes de o bloqueio acabar: depois dele a contagem é outra.
        state.Origins[origin] = blocked ? new OriginState([], now + Window) : new OriginState(failures, null);

        Write(user, state);
        return blocked;
    }

    /// <summary>Acerto: zera a contagem desta origem e a soma da conta. O que é de outras origens continua.</summary>
    public static void Forget(UserAccount user, string? ip, DateTimeOffset now)
    {
        var state = Read(user, now);
        state.Account.Clear();
        state.Origins.Remove(Origin(ip));
        Write(user, state);
    }

    /// <summary>IPv4, também quando vem mapeado em IPv6, ou o prefixo /48 do IPv6: quem tem um /48 tem 65.536 redes /64. Sem IP, uma origem só.</summary>
    public static string Origin(string? ip)
    {
        if (!IPAddress.TryParse(ip, out var address))
        {
            return "unknown";
        }

        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        if (address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any))
        {
            return "unknown";
        }

        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            return address.ToString();
        }

        var bytes = address.GetAddressBytes();
        Array.Clear(bytes, 6, 10);
        return $"{new IPAddress(bytes)}/48";
    }

    /// <summary>
    /// O que ainda vale: falhas dentro da janela e bloqueios no prazo. Conteúdo ilegível, que só nasce de escrita manual, vale
    /// como contagem vazia: um erro aqui deixaria a conta sem login.
    /// </summary>
    private static State Read(UserAccount user, DateTimeOffset now, ILogger? logger = null)
    {
        if (user.LoginFailures == null)
        {
            return new State([], []);
        }

        State? state = null;
        try
        {
            state = JsonSerializer.Deserialize<State>(user.LoginFailures, JsonOptions);
        }
        catch (JsonException)
        {
            // Segue como nulo. A mensagem da exceção pode citar o conteúdo.
        }

        if (state == null || state.Origins.ContainsValue(null!))
        {
            logger?.LogWarning("Contagem de falhas de login ilegível na conta {UserId}; tratada como vazia.", user.Id);
            return new State([], []);
        }

        state.Account.RemoveAll(Expired);
        foreach (var (origin, value) in state.Origins.ToList())
        {
            value.Failures.RemoveAll(Expired);
            if (value.BlockedUntil <= now)
            {
                state.Origins[origin] = value with { BlockedUntil = null };
            }

            if (value.Failures.Count == 0 && state.Origins[origin].BlockedUntil == null)
            {
                state.Origins.Remove(origin);
            }
        }

        return state;

        bool Expired(DateTimeOffset at) => at <= now - Window;
    }

    private static void Write(UserAccount user, State state)
    {
        // O teto é o do check do banco: conta destravada por UPDATE manual, sem apagar as falhas, passaria dele.
        user.FailedLoginAttempts = Math.Min(state.Account.Count, AccountLimit);
        user.LoginFailures = state.Account.Count == 0 && state.Origins.Count == 0 ? null : JsonSerializer.Serialize(state, JsonOptions);
    }
}
