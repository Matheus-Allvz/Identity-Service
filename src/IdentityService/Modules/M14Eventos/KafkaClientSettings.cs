using Confluent.Kafka;

namespace IdentityService.Modules.M14Eventos;

/// <summary>
/// Segurança do cliente Kafka a partir de variáveis de ambiente. Sem nenhuma variável, nada é acrescentado à
/// configuração (PLAINTEXT, como antes). Valor inválido ou combinação incompleta lança
/// <see cref="InvalidOperationException"/> com mensagem clara, sem jamais incluir a senha.
/// </summary>
public static class KafkaClientSettings
{
    public const string SecurityProtocolVariable = "KAFKA_SECURITY_PROTOCOL";
    public const string SaslMechanismVariable = "KAFKA_SASL_MECHANISM";
    public const string SaslUsernameVariable = "KAFKA_SASL_USERNAME";
    public const string SaslPasswordVariable = "KAFKA_SASL_PASSWORD";
    public const string SslCaFileVariable = "KAFKA_SSL_CAFILE";

    public static void Apply(ClientConfig target, IConfiguration configuration)
    {
        var protocolRaw = Read(configuration, SecurityProtocolVariable);
        var mechanismRaw = Read(configuration, SaslMechanismVariable);
        var username = Read(configuration, SaslUsernameVariable);
        var password = configuration[SaslPasswordVariable];
        var caFile = Read(configuration, SslCaFileVariable);

        SecurityProtocol? protocol = null;
        if (protocolRaw is not null)
        {
            protocol = protocolRaw.ToUpperInvariant() switch
            {
                "PLAINTEXT" => SecurityProtocol.Plaintext,
                "SSL" => SecurityProtocol.Ssl,
                "SASL_PLAINTEXT" => SecurityProtocol.SaslPlaintext,
                "SASL_SSL" => SecurityProtocol.SaslSsl,
                _ => throw new InvalidOperationException(
                    $"{SecurityProtocolVariable} inválida: use PLAINTEXT, SSL, SASL_PLAINTEXT ou SASL_SSL.")
            };
        }

        SaslMechanism? mechanism = null;
        if (mechanismRaw is not null)
        {
            mechanism = mechanismRaw.ToUpperInvariant() switch
            {
                "PLAIN" => SaslMechanism.Plain,
                "SCRAM-SHA-256" => SaslMechanism.ScramSha256,
                "SCRAM-SHA-512" => SaslMechanism.ScramSha512,
                _ => throw new InvalidOperationException(
                    $"{SaslMechanismVariable} inválida: use PLAIN, SCRAM-SHA-256 ou SCRAM-SHA-512.")
            };
        }

        var usesSasl = protocol is SecurityProtocol.SaslPlaintext or SecurityProtocol.SaslSsl;
        var usesSsl = protocol is SecurityProtocol.Ssl or SecurityProtocol.SaslSsl;

        if (usesSasl)
        {
            if (mechanism is null || username is null || string.IsNullOrEmpty(password))
            {
                throw new InvalidOperationException(
                    $"{SecurityProtocolVariable}={protocolRaw} exige {SaslMechanismVariable}, " +
                    $"{SaslUsernameVariable} e {SaslPasswordVariable}.");
            }
        }
        else if (mechanism is not null || username is not null || !string.IsNullOrEmpty(password))
        {
            throw new InvalidOperationException(
                $"{SaslMechanismVariable}/{SaslUsernameVariable}/{SaslPasswordVariable} só valem com " +
                $"{SecurityProtocolVariable}=SASL_PLAINTEXT ou SASL_SSL.");
        }

        if (caFile is not null && !usesSsl)
        {
            throw new InvalidOperationException(
                $"{SslCaFileVariable} só vale com {SecurityProtocolVariable}=SSL ou SASL_SSL.");
        }

        if (protocol is not null)
        {
            target.SecurityProtocol = protocol;
        }
        if (usesSasl)
        {
            target.SaslMechanism = mechanism;
            target.SaslUsername = username;
            target.SaslPassword = password;
        }
        if (caFile is not null)
        {
            target.SslCaLocation = caFile;
        }
    }

    private static string? Read(IConfiguration configuration, string key)
    {
        var value = configuration[key];
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }
}
