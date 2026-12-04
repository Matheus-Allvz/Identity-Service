namespace IdentityService.Modules.M01Login.Interface;

public interface ITemporaryPasswordGenerator
{
    /// <summary>Gera uma senha temporária pela estratégia do modo. Modo desconhecido lança <see cref="ArgumentException"/>.</summary>
    string Generate(string credentialMode);
}
