using System.Security.Cryptography;

namespace IdentityService.Modules.M01Login.SegundoFator;

/// <summary>
/// Cifra do segredo do segundo fator (ADR-27 §2.6). A conta entra como dado associado: o segredo de uma conta não abre
/// em outra. Dado alterado, de outra conta ou de outra chave: <see cref="CryptographicException"/> (503).
/// </summary>
public interface ISecretProtector
{
    byte[] Protect(byte[] plain, Guid userId);
    byte[] Unprotect(byte[] data, Guid userId);
}

/// <summary>AES-256-GCM. O resultado é nonce (12 bytes, novo a cada cifra), marca de autenticação (16) e texto cifrado.</summary>
public sealed class AesGcmSecretProtector : ISecretProtector
{
    public const string KeyVariable = "MFA_ENCRYPTION_KEY";
    private const int KeySize = 32;
    private const int NonceSize = 12;
    private const int TagSize = 16;

    private readonly byte[] _key;

    private AesGcmSecretProtector(byte[] key)
    {
        _key = key;
    }

    /// <summary>Ausente ou inválida, a aplicação não sobe. A mensagem cita só o nome da variável, nunca o valor.</summary>
    public static AesGcmSecretProtector Resolve(IConfiguration configuration)
    {
        var key = new byte[KeySize];
        return Convert.TryFromBase64String(configuration[KeyVariable]?.Trim() ?? "", key, out var written) && written == KeySize
            ? new AesGcmSecretProtector(key)
            : throw new InvalidOperationException($"{KeyVariable} ausente ou inválida: informe {KeySize} bytes em base64.");
    }

    public byte[] Protect(byte[] plain, Guid userId)
    {
        var data = new byte[NonceSize + TagSize + plain.Length];
        var (nonce, tag, cipher) = (data.AsMemory(0, NonceSize), data.AsMemory(NonceSize, TagSize), data.AsMemory(NonceSize + TagSize));
        RandomNumberGenerator.Fill(nonce.Span);
        using var aes = new AesGcm(_key, TagSize);
        aes.Encrypt(nonce.Span, plain, cipher.Span, tag.Span, userId.ToByteArray());
        return data;
    }

    public byte[] Unprotect(byte[] data, Guid userId)
    {
        if (data.Length < NonceSize + TagSize)
        {
            throw new CryptographicException("Segredo cifrado incompleto.");
        }

        var plain = new byte[data.Length - NonceSize - TagSize];
        using var aes = new AesGcm(_key, TagSize);
        aes.Decrypt(data.AsSpan(0, NonceSize), data.AsSpan(NonceSize + TagSize), data.AsSpan(NonceSize, TagSize), plain, userId.ToByteArray());
        return plain;
    }
}
