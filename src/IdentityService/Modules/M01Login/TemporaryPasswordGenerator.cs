using System.Security.Cryptography;
using IdentityService.Modules.M01Login.Interface;

namespace IdentityService.Modules.M01Login;

/// <summary>Uma estratégia de geração por <c>credential_mode</c>. Hoje só existe TEMPORARY_PASSWORD.</summary>
public interface ITemporaryPasswordStrategy
{
    string CredentialMode { get; }
    string Generate();
}

public sealed class RandomTemporaryPasswordStrategy : ITemporaryPasswordStrategy
{
    public const int Length = 20;

    // Sem caracteres ambíguos (0/O, 1/l/I) e sem aspas, barra invertida nem espaço.
    private const string Upper = "ABCDEFGHJKLMNPQRSTUVWXYZ";
    private const string Lower = "abcdefghijkmnpqrstuvwxyz";
    private const string Digits = "23456789";
    private const string Special = "!#$%&*+-=?@^_";
    private const string All = Upper + Lower + Digits + Special;

    public string CredentialMode => "TEMPORARY_PASSWORD";

    public string Generate()
    {
        var chars = new char[Length];
        chars[0] = Pick(Upper);
        chars[1] = Pick(Lower);
        chars[2] = Pick(Digits);
        chars[3] = Pick(Special);
        for (var i = 4; i < Length; i++)
        {
            chars[i] = Pick(All);
        }

        // Fisher-Yates com RNG criptográfico: as posições obrigatórias não ficam previsíveis.
        for (var i = Length - 1; i > 0; i--)
        {
            var j = RandomNumberGenerator.GetInt32(i + 1);
            (chars[i], chars[j]) = (chars[j], chars[i]);
        }

        return new string(chars);
    }

    private static char Pick(string alphabet) => alphabet[RandomNumberGenerator.GetInt32(alphabet.Length)];
}

public sealed class TemporaryPasswordGenerator : ITemporaryPasswordGenerator
{
    private readonly Dictionary<string, ITemporaryPasswordStrategy> _strategies;

    public TemporaryPasswordGenerator(IEnumerable<ITemporaryPasswordStrategy> strategies)
    {
        _strategies = strategies.ToDictionary(s => s.CredentialMode, StringComparer.Ordinal);
    }

    public string Generate(string credentialMode)
    {
        if (credentialMode == null || !_strategies.TryGetValue(credentialMode, out var strategy))
        {
            throw new ArgumentException("credential_mode não suportado.", nameof(credentialMode));
        }

        return strategy.Generate();
    }
}
