using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace IdentityService.Modules.M01Login.SegundoFator;

/// <summary>TOTP da RFC 6238 (ADR-27 §2.6): SHA-1, 6 dígitos, passo de 30 s e 1 passo de tolerância.</summary>
public static class Totp
{
    public const int StepSeconds = 30;

    public static string Compute(ReadOnlySpan<byte> secret, long step)
    {
        Span<byte> counter = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(counter, step);
        Span<byte> hash = stackalloc byte[HMACSHA1.HashSizeInBytes];
        HMACSHA1.HashData(secret, counter, hash);

        // Truncamento dinâmico (RFC 4226 §5.3).
        var value = BinaryPrimitives.ReadInt32BigEndian(hash[(hash[^1] & 0x0F)..]) & 0x7FFFFFFF;
        return (value % 1_000_000).ToString("D6", CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// O passo aceito, sempre maior que <paramref name="lastStep"/>, ou nada. Se dois passos da tolerância têm o mesmo
    /// código, devolve o maior: com o menor, o código ainda valeria de novo. O espaço comum é ignorado: os aplicativos
    /// mostram <c>123 456</c>.
    /// </summary>
    public static long? Match(ReadOnlySpan<byte> secret, string code, DateTimeOffset now, long lastStep)
    {
        var given = Encoding.UTF8.GetBytes(code.Replace(" ", ""));
        var current = now.ToUnixTimeSeconds() / StepSeconds;
        long? accepted = null;
        for (var step = current - 1; step <= current + 1; step++)
        {
            if (CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(Compute(secret, step)), given) && step > lastStep)
            {
                accepted = step;
            }
        }

        return accepted;
    }

    /// <summary>Base32 da RFC 4648, sem preenchimento, como os aplicativos autenticadores leem.</summary>
    public static string ToBase32(ReadOnlySpan<byte> data)
    {
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
        var text = new StringBuilder();
        var (buffer, bits) = (0, 0);
        foreach (var b in data)
        {
            buffer = (buffer << 8 | b) & 0xFFF; // sobram no máximo 4 bits do byte anterior
            for (bits += 8; bits >= 5; bits -= 5)
            {
                text.Append(alphabet[buffer >> (bits - 5) & 31]);
            }
        }

        return bits == 0 ? text.ToString() : text.Append(alphabet[buffer << (5 - bits) & 31]).ToString();
    }
}
