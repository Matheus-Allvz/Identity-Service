using System.Security.Cryptography;
using System.Text.Json;

namespace AuthGateway;

/// <summary>No que uma tela da conta mexe: envios do mesmo assunto entram um por vez.</summary>
public enum AccountSubject
{
    Device,
    RecoveryCodes,
    Disable,
    Email
}

/// <summary>O que um envio aceito deu: outra tela ou os códigos de recuperação, que o Identity só mostra uma vez.</summary>
public sealed record ChangeAnswer(string? Destination, IReadOnlyList<string>? RecoveryCodes = null);

/// <summary>O que uma sessão está mudando na própria conta.</summary>
public sealed class AccountChange : ShortLived
{
    private (byte[] Form, ChangeAnswer Answer)? _accepted;

    /// <summary>Um pedido por vez mexe no que vem abaixo.</summary>
    public SemaphoreSlim Turn { get; } = new(1, 1);

    /// <summary>O aparelho à espera do primeiro código.</summary>
    public MfaEnrollment? Enrollment { get; set; }

    /// <summary>Os códigos que o Identity já recusou neste cadastro.</summary>
    public int Refusals { get; set; }

    /// <summary>Um código ficou sem resposta: o Identity pode já ter trocado o aparelho.</summary>
    public bool Unsure { get; set; }

    internal void Accept(byte[] form, ChangeAnswer answer) => _accepted = (form, answer);

    /// <summary>A resposta do último envio aceito, se este for igual a ele.</summary>
    public ChangeAnswer? Repeated(byte[] form) =>
        _accepted is { } accepted && CryptographicOperations.FixedTimeEquals(accepted.Form, form) ? accepted.Answer : null;
}

/// <summary>As mudanças em andamento em <c>/conta</c> (ADR-27 §2.7), só na memória e ligadas ao cookie da sessão.</summary>
public sealed class AccountChanges(TimeProvider time) : ShortMemory<(string Cookie, AccountSubject Subject), AccountChange>(time)
{
    private static readonly byte[] Key = RandomNumberGenerator.GetBytes(32);

    /// <summary>A impressão de um envio, para reconhecer o repetido sem guardar a senha.</summary>
    public static byte[] Fingerprint(IEnumerable<string?> fields) => HMACSHA256.HashData(Key, JsonSerializer.SerializeToUtf8Bytes(fields));

    public AccountChange? Find(string cookie, AccountSubject subject) => Get((cookie, subject));

    /// <summary>Só para sessão já conferida: um cookie inventado não ocupa lugar.</summary>
    public AccountChange FindOrStart(string cookie, AccountSubject subject)
    {
        lock (Items)
        {
            if (Get((cookie, subject)) is { } known)
            {
                return known;
            }

            var change = new AccountChange { ExpiresAt = Time.GetUtcNow() + MaxAge };
            Put((cookie, subject), change);
            return change;
        }
    }

    /// <summary>
    /// Guarda a resposta de um envio aceito até <paramref name="expiresAt"/> ou, sem ele, pelo prazo do envio repetido. O que já
    /// saiu da memória, porque a pessoa saiu durante a chamada, não volta.
    /// </summary>
    public void Accept(AccountChange change, byte[] form, ChangeAnswer answer, DateTimeOffset? expiresAt = null)
    {
        lock (Items)
        {
            change.Accept(form, answer);
            change.ExpiresAt = expiresAt ?? Time.GetUtcNow() + RepeatWindow;
        }
    }

    /// <summary>
    /// A sessão acabou: esquece o segredo e os códigos dela. Os outros assuntos só guardam para onde ir, e o envio repetido do
    /// que encerrou a sessão ainda precisa disso.
    /// </summary>
    public void Drop(string cookie)
    {
        Remove((cookie, AccountSubject.Device));
        Remove((cookie, AccountSubject.RecoveryCodes));
    }
}
