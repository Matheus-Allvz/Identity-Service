using System.Security.Cryptography;
using Microsoft.IdentityModel.Tokens;

namespace IdentityService.Modules.M00Transversal.Auth;

public class SigningKeyProvider : ISigningKey
{
    public const int MinimumKeySizeBits = 2048;

    private readonly RSA _rsa;
    private readonly RsaSecurityKey _signingKey;
    private readonly string _modulus;
    private readonly string _exponent;

    public string KeyId { get; }
    public RsaSecurityKey SigningKey => _signingKey;
    public string Modulus => _modulus;
    public string Exponent => _exponent;

    public SigningKeyProvider(IConfiguration configuration, IHostEnvironment environment)
    {
        KeyId = configuration["JWT_KEY_ID"] ?? "key-2026-01";
        var pem = configuration["JWT_RSA_PRIVATE_KEY_PEM"];

        if (!string.IsNullOrWhiteSpace(pem))
        {
            pem = pem.Replace("\\r\\n", "\n").Replace("\\n", "\n");
            _rsa = RSA.Create();
            try
            {
                _rsa.ImportFromPem(pem);
            }
            catch (Exception ex) when (ex is CryptographicException or ArgumentException)
            {
                // Mensagem fixa: nunca ecoa o conteúdo da chave.
                throw new InvalidOperationException(
                    "JWT_RSA_PRIVATE_KEY_PEM inválida: não é uma chave privada RSA em PEM legível.");
            }

            if (_rsa.KeySize < MinimumKeySizeBits && !(environment.IsDevelopment() || environment.IsEnvironment("Testing")))
            {
                throw new InvalidOperationException(
                    $"JWT_RSA_PRIVATE_KEY_PEM inválida: a chave RSA tem {_rsa.KeySize} bits; o mínimo é {MinimumKeySizeBits}.");
            }
        }
        else
        {
            if (environment.IsDevelopment() || environment.IsEnvironment("Testing"))
            {
                _rsa = RSA.Create(2048);
            }
            else
            {
                throw new InvalidOperationException("JWT_RSA_PRIVATE_KEY_PEM is mandatory in non-development/testing environments.");
            }
        }

        _signingKey = new RsaSecurityKey(_rsa) { KeyId = KeyId };
        var parameters = _rsa.ExportParameters(false);
        _modulus = Base64UrlEncoder.Encode(parameters.Modulus);
        _exponent = Base64UrlEncoder.Encode(parameters.Exponent);
    }
}
