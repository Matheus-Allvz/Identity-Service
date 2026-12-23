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

    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    private sealed record OriginState(List<DateTimeOffset> Failures, DateTimeOffset? BlockedUntil);

    private sealed record State(List<DateTimeOffset> Account, Dictionary<string, OriginState> Origins);

    public static bool IsBlocked(UserAccount user, string? ip, DateTimeOffset now) =>
        Read(user, now).Origins.GetValueOrDefault(Origin(ip))?.BlockedUntil != null;

    /// <summary>Soma uma falha de uma origem que não está bloqueada. Verdadeiro se foi a que a bloqueou.</summary>
    public static bool AddFailure(UserAccount user, string? ip, DateTimeOffset now)
    {
        var state = Read(user, now);
        state.Account.Add(now);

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

    /// <summary>IPv4, também quando vem mapeado em IPv6, ou o prefixo /64 do IPv6. Sem IP, uma origem só.</summary>
    private static string Origin(string? ip)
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
        Array.Clear(bytes, 8, 8);
        return $"{new IPAddress(bytes)}/64";
    }

    /// <summary>O que ainda vale: falhas dentro da janela e bloqueios no prazo.</summary>
    private static State Read(UserAccount user, DateTimeOffset now)
    {
        if (user.LoginFailures == null)
        {
            return new State([], []);
        }

        var state = JsonSerializer.Deserialize<State>(user.LoginFailures, JsonOptions)!;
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
