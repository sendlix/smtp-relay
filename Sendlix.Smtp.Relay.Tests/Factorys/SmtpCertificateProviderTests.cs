using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Sendlix.Smtp.Relay.Factorys;
using Sendlix.Smtp.Relay.Options;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using MOptions = Microsoft.Extensions.Options.Options;

namespace Sendlix.Smtp.Relay.Tests.Factorys;

[TestFixture]
public class SmtpCertificateProviderTests
{
    private string _tempDir = null!;
    private string _certPath = null!;
    private FakeTimeProvider _timeProvider = null!;

    [SetUp]
    public void SetUp()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"smtp_cert_tests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _certPath = Path.Combine(_tempDir, "server.pfx");
        _timeProvider = new FakeTimeProvider(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));
    }

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Test]
    public void Constructor_ThrowsArgumentNullException_WhenOptionsValueIsNull()
    {
        IOptions<SmtpRelayOption> options = MOptions.Create<SmtpRelayOption>(null!);

        Assert.Throws<ArgumentNullException>(() =>
            new SmtpCertificateProvider(options, NullLogger<SmtpCertificateProvider>.Instance, _timeProvider));
    }

    [TestCase(null)]
    [TestCase("")]
    [TestCase("   ")]
    public void Constructor_ThrowsArgumentException_WhenPathIsNullOrWhitespace(string? path)
    {
        IOptions<SmtpRelayOption> options = MOptions.Create(new SmtpRelayOption
        {
            ServerCertificatePath = path!
        });

        if (path is null)
            Assert.Throws<ArgumentNullException>(() =>
                new SmtpCertificateProvider(options, NullLogger<SmtpCertificateProvider>.Instance, _timeProvider));
        else
            Assert.Throws<ArgumentException>(() =>
                new SmtpCertificateProvider(options, NullLogger<SmtpCertificateProvider>.Instance, _timeProvider));
    }

    [Test]
    public void GetServerCertificate_LoadsValidCertificateWithoutPassword()
    {
        DateTimeOffset now = _timeProvider.GetUtcNow();
        string expectedThumbprint = CreateAndSaveCertificate(_certPath, now.AddDays(-1), now.AddDays(30));

        SmtpCertificateProvider sut = CreateProvider();

        X509Certificate result = sut.GetServerCertificate(null!);

        Assert.That(result, Is.Not.Null);
        Assert.That(result.GetCertHashString(), Is.EqualTo(expectedThumbprint));
    }

    [Test]
    public void GetServerCertificate_LoadsValidCertificateWithPassword()
    {
        const string password = "TestPassword123!";
        DateTimeOffset now = _timeProvider.GetUtcNow();
        string expectedThumbprint = CreateAndSaveCertificate(_certPath, now.AddDays(-1), now.AddDays(30), password);

        SmtpCertificateProvider sut = CreateProvider(password);

        X509Certificate result = sut.GetServerCertificate(null!);

        Assert.That(result, Is.Not.Null);
        Assert.That(result.GetCertHashString(), Is.EqualTo(expectedThumbprint));
    }

    [Test]
    public void GetServerCertificate_ReturnsCachedCertificate_WithinReloadInterval()
    {
        DateTimeOffset now = _timeProvider.GetUtcNow();
        CreateAndSaveCertificate(_certPath, now.AddDays(-1), now.AddDays(30));

        SmtpCertificateProvider sut = CreateProvider();
        X509Certificate first = sut.GetServerCertificate(null!);

        // Zertifikat ersetzen, aber nur 4 Minuten vorspulen (unter dem 5-Minuten-Intervall)
        CreateAndSaveCertificate(_certPath, now.AddDays(-1), now.AddDays(60));
        File.SetLastWriteTimeUtc(_certPath, now.UtcDateTime.AddMinutes(1));
        _timeProvider.Advance(TimeSpan.FromMinutes(4));

        X509Certificate second = sut.GetServerCertificate(null!);

        Assert.That(ReferenceEquals(first, second), Is.True);
    }

    [Test]
    public void GetServerCertificate_ReloadsCertificate_WhenFileChangedAfterInterval()
    {
        DateTimeOffset now = _timeProvider.GetUtcNow();
        string firstThumbprint = CreateAndSaveCertificate(_certPath, now.AddDays(-1), now.AddDays(30));

        SmtpCertificateProvider sut = CreateProvider();
        X509Certificate first = sut.GetServerCertificate(null!);

        // Neue Datei schreiben und LastWriteTimeUtc sicher ändern
        string secondThumbprint = CreateAndSaveCertificate(_certPath, now.AddDays(-1), now.AddDays(60));
        File.SetLastWriteTimeUtc(_certPath, File.GetLastWriteTimeUtc(_certPath).AddMinutes(10));
        _timeProvider.Advance(TimeSpan.FromMinutes(5));

        X509Certificate second = sut.GetServerCertificate(null!);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(first.GetCertHashString(), Is.EqualTo(firstThumbprint));
            Assert.That(second.GetCertHashString(), Is.EqualTo(secondThumbprint));
            Assert.That(ReferenceEquals(first, second), Is.False);
        }
    }

    [Test]
    public void GetServerCertificate_DoesNotReload_WhenUnchangedAndNotExpiringSoon()
    {
        DateTimeOffset now = _timeProvider.GetUtcNow();
        CreateAndSaveCertificate(_certPath, now.AddDays(-1), now.AddDays(30));

        SmtpCertificateProvider sut = CreateProvider();
        X509Certificate first = sut.GetServerCertificate(null!);

        _timeProvider.Advance(TimeSpan.FromMinutes(10));

        X509Certificate second = sut.GetServerCertificate(null!);

        Assert.That(ReferenceEquals(first, second), Is.True);
    }

    [Test]
    public void GetServerCertificate_ReloadsCertificate_WhenExpiringWithinOneDay()
    {
        DateTimeOffset now = _timeProvider.GetUtcNow();
        CreateAndSaveCertificate(_certPath, now.AddDays(-1), now.AddHours(12));

        SmtpCertificateProvider sut = CreateProvider();
        X509Certificate first = sut.GetServerCertificate(null!);

        _timeProvider.Advance(TimeSpan.FromMinutes(6));

        X509Certificate second = sut.GetServerCertificate(null!);

        Assert.That(ReferenceEquals(first, second), Is.False);
    }

    [Test]
    public void GetServerCertificate_ThrowsInvalidOperationException_WhenExpired()
    {
        DateTimeOffset now = _timeProvider.GetUtcNow();
        CreateAndSaveCertificate(_certPath, now.AddDays(-10), now.AddDays(-1));

        SmtpCertificateProvider sut = CreateProvider();

        Assert.That(() => sut.GetServerCertificate(null!),
            Throws.InvalidOperationException.With.Message.Contains("expired"));
    }

    [Test]
    public void GetServerCertificate_ThrowsInvalidOperationException_WhenNotYetValid()
    {
        DateTimeOffset now = _timeProvider.GetUtcNow();
        CreateAndSaveCertificate(_certPath, now.AddDays(1), now.AddDays(30));

        SmtpCertificateProvider sut = CreateProvider();

        Assert.That(() => sut.GetServerCertificate(null!),
            Throws.InvalidOperationException.With.Message.Contains("not yet valid"));
    }

    [Test]
    public void GetServerCertificate_ThrowsInvalidOperationException_WhenPrivateKeyIsMissing()
    {
        DateTimeOffset now = _timeProvider.GetUtcNow();
        CreateAndSaveCertificate(_certPath, now.AddDays(-1), now.AddDays(30), includePrivateKey: false);

        SmtpCertificateProvider sut = CreateProvider();

        Assert.That(() => sut.GetServerCertificate(null!),
            Throws.InvalidOperationException.With.Message.Contains("private key"));
    }

    private SmtpCertificateProvider CreateProvider(string? password = null)
    {
        IOptions<SmtpRelayOption> options = MOptions.Create(new SmtpRelayOption
        {
            ServerCertificatePath = _certPath,
            ServerCertificatePassword = password
        });

        return new SmtpCertificateProvider(options, NullLogger<SmtpCertificateProvider>.Instance, _timeProvider);
    }

    private static string CreateAndSaveCertificate(
        string path,
        DateTimeOffset notBefore,
        DateTimeOffset notAfter,
        string? password = null,
        bool includePrivateKey = true)
    {
        using RSA rsa = RSA.Create(2048);
        CertificateRequest request = new("CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);

        using X509Certificate2 certWithKey = request.CreateSelfSigned(notBefore, notAfter);

        byte[] pfxBytes;
        if (includePrivateKey)
        {
            pfxBytes = certWithKey.Export(X509ContentType.Pfx, password);
        }
        else
        {
            // Nur öffentlichen Teil als PKCS#12 exportieren (ohne Private Key)
            using X509Certificate2 publicOnly = X509CertificateLoader.LoadCertificate(certWithKey.RawData);
            pfxBytes = publicOnly.Export(X509ContentType.Pfx, password);
        }

        File.WriteAllBytes(path, pfxBytes);
        return certWithKey.Thumbprint;
    }
}