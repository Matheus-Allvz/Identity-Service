using System.Buffers.Text;
using System.Security.Cryptography;

namespace AuthGateway;

/// <summary>O que o primeiro envio do código certo produziu, para o envio repetido receber o mesmo.</summary>
/// <param name="Opened">Nulo: o código valeu, mas a sessão não abriu.</param>
public sealed record FirstAnswer(string Code, OpenedSession? Opened, IReadOnlyList<string>? RecoveryCodes);

/// <summary>Um login com a senha certa à espera do segundo fator.</summary>
public sealed class PendingLogin(MfaChallenge challenge, DateTimeOffset expiresAt)
{
    private const int Waiting = 0, Delivered = 1, Discarded = 2;
    private int _state;
    private readonly CancellationTokenSource _gone = new();
    private Func<Task>? _discard;

    public MfaChallenge Challenge => challenge;

    /// <summary>Um pedido por vez mexe no que vem abaixo.</summary>
    public SemaphoreSlim Turn { get; } = new(1, 1);
    public MfaEnrollment? Enrollment { get; set; }
    public int Refusals { get; set; }

    /// <summary>Um envio ficou sem resposta: o Identity pode já ter cadastrado o aparelho.</summary>
    public bool Unsure { get; set; }

    public FirstAnswer? Answer { get; private set; }

    /// <summary>Cancelado quando o login sai da memória: a pessoa desistiu, saiu, começou outro ou o prazo acabou.</summary>
    public CancellationToken Gone => _gone.Token;

    internal DateTimeOffset ExpiresAt { get; set; } = expiresAt;

    internal void Finish(FirstAnswer answer, Func<Task> discard) => (_discard, Answer) = (discard, answer);

    /// <summary>A sessão vai para o navegador. Falso: já foi encerrada.</summary>
    public bool Deliver() => Interlocked.CompareExchange(ref _state, Delivered, Waiting) != Discarded;

    internal void Discard()
    {
        _gone.Cancel();
        if (_discard != null && Interlocked.CompareExchange(ref _state, Discarded, Waiting) == Waiting)
        {
            _ = _discard();
        }
    }
}

/// <summary>
/// Os logins entre a senha e o código (ADR-27 §2.7): só na memória, sob um cookie próprio de 5 minutos, que não vale como
/// sessão. Reiniciar o gateway os perde, e a pessoa volta ao login.
/// </summary>
// ponytail: em memória, porque há uma instância só; com mais de uma, precisaria de afinidade ou de guardá-los cifrados.
public sealed class PendingLogins : IDisposable
{
    public const int Capacity = 1000;
    public static readonly TimeSpan MaxAge = TimeSpan.FromMinutes(5);

    /// <summary>Por quanto tempo o envio repetido recebe a mesma resposta.</summary>
    public static readonly TimeSpan RepeatWindow = TimeSpan.FromSeconds(60);

    // __Host-: só este endereço grava o cookie; outro subdomínio não consegue plantar um.
    private const string Name = "__Host-ma_entrada";

    private static readonly CookieOptions Options = new()
    {
        Path = "/", Secure = true, HttpOnly = true, SameSite = SameSiteMode.Lax, MaxAge = MaxAge
    };

    private readonly Dictionary<string, PendingLogin> _logins = new(StringComparer.Ordinal);
    private readonly TimeProvider _time;
    private readonly ITimer _timer;

    public PendingLogins(TimeProvider time)
    {
        _time = time;
        // Segredo e códigos não ficam na memória à espera do próximo acesso.
        _timer = time.CreateTimer(_ => Sweep(), null, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30));
    }

    /// <param name="since">A hora em que o login foi enviado: o prazo do gateway acaba antes do prazo do Identity.</param>
    public void Start(HttpResponse response, MfaChallenge challenge, DateTimeOffset since)
    {
        var cookie = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
        Sweep();
        lock (_logins)
        {
            // Só entra aqui quem acertou uma senha. Cheio, sai o que vence antes: recusar barraria todo mundo.
            if (_logins.Count >= Capacity)
            {
                Remove(_logins.MinBy(l => l.Value.ExpiresAt).Key);
            }

            _logins[cookie] = new PendingLogin(challenge, since + MaxAge);
        }

        response.Cookies.Append(Name, cookie, Options);
    }

    public PendingLogin? Find(HttpRequest request)
    {
        Sweep();
        lock (_logins)
        {
            return SessionCookie.Read(request, Name) is { } cookie ? _logins.GetValueOrDefault(cookie) : null;
        }
    }

    /// <summary>Guarda a resposta de um login concluído para o envio repetido. Falso: o login já não estava aqui.</summary>
    /// <param name="discard">Encerra a sessão, se ninguém a receber até o login pendente sumir.</param>
    public bool Keep(PendingLogin login, FirstAnswer answer, Func<Task> discard)
    {
        lock (_logins)
        {
            if (!_logins.ContainsValue(login))
            {
                return false;
            }

            login.Finish(answer, discard);
            login.ExpiresAt = _time.GetUtcNow() + RepeatWindow;
            return true;
        }
    }

    /// <summary>
    /// Esquece o login pendente deste navegador, se houver, e apaga o cookie. Se ele já tinha saído, o navegador pode ter
    /// começado outro em outra aba: a resposta de um envio antigo não apaga o cookie do novo.
    /// </summary>
    public void Drop(HttpContext context)
    {
        if (SessionCookie.Read(context.Request, Name) is not { } cookie)
        {
            return;
        }

        lock (_logins)
        {
            if (!Remove(cookie))
            {
                return;
            }
        }

        context.Response.Cookies.Delete(Name, Options);
    }

    public void Dispose() => _timer.Dispose();

    private void Sweep()
    {
        lock (_logins)
        {
            foreach (var (cookie, login) in _logins)
            {
                if (login.ExpiresAt <= _time.GetUtcNow())
                {
                    Remove(cookie); // o Dictionary permite tirar itens durante a leitura
                }
            }
        }
    }

    private bool Remove(string cookie)
    {
        if (!_logins.Remove(cookie, out var login))
        {
            return false;
        }

        login.Discard();
        return true;
    }
}
