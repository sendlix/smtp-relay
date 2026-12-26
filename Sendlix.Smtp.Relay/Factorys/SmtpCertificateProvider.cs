using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Sendlix.Smtp.Relay.Options;
using SmtpServer;
using System.Security.Cryptography.X509Certificates;

namespace Sendlix.Smtp.Relay.Factorys;

public partial class SmtpCertificateProvider : ICertificateFactory
{
    private readonly Lock _syncLock = new();
    private readonly string _certPath;
    private readonly string? _certPassword;
    private readonly ILogger<SmtpCertificateProvider> _logger;
    private readonly TimeProvider _timeProvider;

    private X509Certificate2? _certificate;
    private DateTimeOffset _lastCheckedUtc = DateTimeOffset.MinValue;
    private DateTimeOffset _lastWriteTimeUtc = DateTimeOffset.MinValue;

    private static readonly TimeSpan ReloadCheckInterval = TimeSpan.FromMinutes(5);

    public SmtpCertificateProvider(IOptions<SmtpRelayOption> options, ILogger<SmtpCertificateProvider> logger, TimeProvider provider)
    {
        ArgumentNullException.ThrowIfNull(options?.Value);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.Value.ServerCertificatePath);

        _certPath = options.Value.ServerCertificatePath;
        _certPassword = options.Value.ServerCertificatePassword;
        _logger = logger;
        _timeProvider = provider;
    }

    public X509Certificate GetServerCertificate(ISessionContext sessionContext)
    {
        DateTimeOffset now = _timeProvider.GetUtcNow();

        if (_certificate is not null && now - _lastCheckedUtc < ReloadCheckInterval)
        {
            return _certificate;
        }

        lock (_syncLock)
        {
            now = _timeProvider.GetUtcNow();
            if (_certificate is not null && now - _lastCheckedUtc < ReloadCheckInterval)
            {
                return _certificate;
            }

            _lastCheckedUtc = now;
            DateTime currentWriteTimeUtc = File.GetLastWriteTimeUtc(_certPath);

            bool needsReload =
                _certificate is null ||
                currentWriteTimeUtc != _lastWriteTimeUtc ||
                now.AddDays(1) >= _certificate.NotAfter.ToUniversalTime();

            if (!needsReload)
            {
                return _certificate!;
            }

            X509Certificate2 newCert = X509CertificateLoader.LoadPkcs12FromFile(_certPath, _certPassword);

            if (now >= newCert.NotAfter.ToUniversalTime())
            {
                newCert.Dispose();
                _logger.LogCritical("SSL certificate at {Path} is expired.", _certPath);
                throw new InvalidOperationException("SSL certificate is expired.");
            }

            if (now < newCert.NotBefore.ToUniversalTime())
            {
                newCert.Dispose();
                _logger.LogCritical("SSL certificate at {Path} is not yet valid.", _certPath);
                throw new InvalidOperationException("SSL certificate is not yet valid.");
            }

            if (!newCert.HasPrivateKey)
            {
                newCert.Dispose();
                _logger.LogCritical("SSL certificate at {Path} does not contain a private key.", _certPath);
                throw new InvalidOperationException("SSL certificate is missing a private key.");
            }

            _certificate = newCert;
            _lastWriteTimeUtc = currentWriteTimeUtc;

            LogCertificateLoaded(_certificate.Thumbprint!, _certificate.NotAfter);

            return _certificate;
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Loaded SSL certificate (Thumbprint: {Thumbprint}, Expires UTC: {NotAfter:O})")]
    private partial void LogCertificateLoaded(string thumbprint, DateTime notAfter);
}