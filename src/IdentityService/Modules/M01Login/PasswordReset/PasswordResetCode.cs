using System.Security.Cryptography;
using System.Text;
using IdentityService.Modules.M01Login.Interface;

namespace IdentityService.Modules.M01Login.PasswordReset;

/// <summary>
/// NEW-13 (ADR-18 §2.4): o código de redefinição. 8 caracteres do alfabeto Crockford base32 (0-9 e A-Z sem I, L, O e U),
/// gerados por <see cref="RandomNumberGenerator"/>: 32^8, ou 40 bits. Exibido como <c>XXXX-XXXX</c>. O código em claro só
/// existe na memória e no e-mail; nunca em log, métrica nem auditoria.
/// </summary>
public static class PasswordResetCode
{
    public const string Alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";
    public const int Length = 8;

    /// <summary>Código novo, sem formatação (8 caracteres).</summary>
    public static string Generate() => new(RandomNumberGenerator.GetItems<char>(Alphabet, Length));

    /// <summary><c>XXXX-XXXX</c>, para o e-mail.</summary>
    public static string Format(string code) => $"{code[..4]}-{code[4..]}";

    /// <summary>
    /// Normaliza o que a pessoa digitou: retira hífen e espaços, passa a maiúsculas e troca <c>O</c> por <c>0</c> e
    /// <c>I</c>/<c>L</c> por <c>1</c>. Falso se o resultado não tem <paramref name="length"/> caracteres
    /// do alfabeto (conta como código errado). O segundo fator usa a mesma leitura nos códigos de recuperação.
    /// </summary>
    public static bool TryNormalize(string? input, out string code, int length = Length)
    {
        code = string.Empty;
        if (string.IsNullOrEmpty(input) || input.Length > 64)
        {
            return false;
        }

        var builder = new StringBuilder(length);
        foreach (var raw in input)
        {
            if (raw == '-' || char.IsWhiteSpace(raw))
            {
                continue;
            }

            var c = char.ToUpperInvariant(raw) switch
            {
                'O' => '0',
                'I' or 'L' => '1',
                var other => other
            };

            if (Alphabet.IndexOf(c) < 0 || builder.Length == length)
            {
                return false;
            }

            builder.Append(c);
        }

        if (builder.Length != length)
        {
            return false;
        }

        code = builder.ToString();
        return true;
    }

    /// <summary>16 primeiros caracteres hexadecimais de sha256(password_hash atual): troca de senha invalida o código.</summary>
    public static string Fingerprint(string passwordHash) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(passwordHash)))[..16];
}

/// <summary>Valor guardado em <c>pwreset:code:{user_id}</c>: <c>{hash Argon2id}|{fp}</c>.</summary>
public sealed record StoredResetCode(string Value)
{
    public string Hash => Value[..Value.LastIndexOf('|')];
    public string Fingerprint => Value[(Value.LastIndexOf('|') + 1)..];

    public static StoredResetCode Create(string codeHash, string fingerprint) => new($"{codeHash}|{fingerprint}");
}

/// <summary>Hash e conferência do código com o <see cref="IPasswordHasher"/> (Argon2id, os mesmos parâmetros da senha).</summary>
public sealed class PasswordResetCodes
{
    private readonly IPasswordHasher _hasher;

    public PasswordResetCodes(IPasswordHasher hasher)
    {
        _hasher = hasher;
    }

    /// <summary>Valor a guardar para um código novo da conta com este hash de senha.</summary>
    public StoredResetCode Protect(string code, string currentPasswordHash) =>
        StoredResetCode.Create(_hasher.HashPassword(code), PasswordResetCode.Fingerprint(currentPasswordHash));

    /// <summary>
    /// Verdadeiro só se o código confere com o hash guardado E a senha da conta não mudou desde o pedido (<c>fp</c>).
    /// O Argon2id roda sempre, para o tempo não revelar qual das duas condições falhou.
    /// </summary>
    public bool Matches(StoredResetCode stored, string normalizedCode, string currentPasswordHash)
    {
        var codeOk = _hasher.VerifyPassword(normalizedCode, stored.Hash);
        var fpOk = CryptographicOperations.FixedTimeEquals(
            Encoding.ASCII.GetBytes(stored.Fingerprint),
            Encoding.ASCII.GetBytes(PasswordResetCode.Fingerprint(currentPasswordHash)));
        return codeOk && fpOk;
    }

    /// <summary>Mesmo custo de uma verificação, quando a conta ou o código não existem.</summary>
    public void VerifyDummy(string normalizedCode) => _hasher.VerifyPasswordDummy(normalizedCode);
}
