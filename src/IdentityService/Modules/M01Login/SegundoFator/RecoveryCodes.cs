using System.Security.Cryptography;
using System.Text;
using IdentityService.Modules.M01Login.PasswordReset;

namespace IdentityService.Modules.M01Login.SegundoFator;

/// <summary>
/// Códigos de recuperação (ADR-27 §2.6): 10 por conta, <c>XXXX-XXXX-XXXX-XXXX</c>, com 80 bits cada. Com essa entropia,
/// SHA-256 basta no banco, como no refresh token.
/// </summary>
public static class RecoveryCodes
{
    public const int Count = 10;
    private const int Length = 16;

    /// <summary>Códigos novos, para mostrar à pessoa uma vez.</summary>
    public static string[] Generate() => Enumerable.Range(0, Count)
        .Select(_ => string.Join('-', RandomNumberGenerator.GetItems<char>(PasswordResetCode.Alphabet, Length).Chunk(4).Select(c => new string(c))))
        .ToArray();

    /// <summary>Hash do que a pessoa digitou (hífen, espaço e minúscula são aceitos), ou nada se não tem forma de código.</summary>
    public static string? Hash(string input) => PasswordResetCode.TryNormalize(input, out var code, Length)
        ? Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes(code)))
        : null;
}
