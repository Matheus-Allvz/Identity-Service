namespace AuthGateway;

/// <summary>O que houve num login que merece atenção: a senha estava certa, e a pessoa não entrou.</summary>
public enum LoginProblem
{
    StoppedAtSecondFactor,
    SuspendedAccount,
    ExpiredTemporaryPassword,

    /// <summary>A senha temporária valeu, e a definitiva não foi criada.</summary>
    UnusedTemporaryPassword
}

public sealed record LoginHighlight(LoginProblem Problem, DateTimeOffset At, string? Ip);

/// <summary>
/// Os logins que merecem atenção numa conta, pela auditoria do Identity (ADR-27 §2.7). Duas imprecisões aceitas: quem está na
/// mesma rede da pessoa fica escondido pelo login dela, e trocar de rede entre a senha e o código dá um destaque a mais.
/// </summary>
public static class LoginHighlights
{
    private const string StoppedAtMfa = "LOGIN_MFA_REQUIRED", Success = "LOGIN_SUCCESS", Failure = "LOGIN_FAILED", PasswordChanged = "PASSWORD_CHANGED";

    /// <summary>Os tipos de registro a pedir.</summary>
    public const string Types = $"{StoppedAtMfa},{Success},{Failure},{PasswordChanged}";

    public static readonly TimeSpan Window = TimeSpan.FromDays(30);

    /// <summary>O prazo do segundo fator no Identity: antes dele, o login ainda pode terminar.</summary>
    private static readonly TimeSpan MfaDeadline = TimeSpan.FromMinutes(5);

    /// <param name="events">Os registros da conta, do mais novo ao mais antigo, com a hora em segundos inteiros.</param>
    public static IReadOnlyList<LoginHighlight> Find(IReadOnlyList<AccountEvent> events, DateTimeOffset now) =>
        [.. from e in events let problem = ProblemOf(e, events, now) where problem != null select new LoginHighlight(problem.Value, e.At, e.Ip)];

    private static LoginProblem? ProblemOf(AccountEvent e, IReadOnlyList<AccountEvent> events, DateTimeOffset now)
    {
        var deadline = e.At + MfaDeadline;
        return (e.Type, e.Reason) switch
        {
            // O registro perde a fração do segundo: o prazo só acabou com certeza no segundo seguinte.
            (StoppedAtMfa, _) when now >= deadline.AddSeconds(1)
                && !events.Any(s => s.Type == Success && s.Ip == e.Ip && s.At >= e.At && s.At <= deadline) => LoginProblem.StoppedAtSecondFactor,
            (Failure, "account_suspended") => LoginProblem.SuspendedAccount,
            (Failure, "temporary_password_expired") => LoginProblem.ExpiredTemporaryPassword,
            (Failure, "temporary_password") when !events.Any(p => p.Type == PasswordChanged && p.At >= e.At) => LoginProblem.UnusedTemporaryPassword,
            // Senha errada não tem motivo.
            _ => null
        };
    }
}
