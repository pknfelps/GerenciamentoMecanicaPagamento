using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace GerenciamentoMecanicaPagamento.Infrastructure;

internal static class InternalServiceTransport
{
    internal static SocketsHttpHandler Create(IConfiguration configuration)
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false
        };

        var caFile = configuration["InternalTls:CaFile"];
        if (string.IsNullOrWhiteSpace(caFile))
            return handler;

        var policy = new X509ChainPolicy
        {
            TrustMode = X509ChainTrustMode.CustomRootTrust,
            RevocationMode = X509RevocationMode.NoCheck,
            DisableCertificateDownloads = true
        };
        policy.ApplicationPolicy.Add(new Oid("1.3.6.1.5.5.7.3.1"));
        policy.CustomTrustStore.ImportFromPemFile(caFile);
        if (policy.CustomTrustStore.Count == 0)
            throw new InvalidOperationException("O arquivo da CA interna deve conter um certificado PEM.");

        handler.SslOptions.CertificateChainPolicy = policy;
        return handler;
    }
}
