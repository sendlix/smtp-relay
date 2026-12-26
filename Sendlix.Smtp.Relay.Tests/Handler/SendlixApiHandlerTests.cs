using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using Moq;
using NUnit.Framework;
using Sendlix.Api.V1.Protos;
using Sendlix.Smtp.Relay.Handler;
using Sendlix.Smtp.Relay.Options;
using Sendlix.Smtp.Relay.Records;
using System.Buffers;
using System.Text;
using static Sendlix.Smtp.Relay.Handler.SendlixApiHandler;

namespace Sendlix.Smtp.Relay.Tests.Handler;

[TestFixture]
public class SendlixApiHandlerTests
{
    private IMemoryCache _memoryCache = null!;
    private Mock<Auth.AuthClient> _authClientMock = null!;
    private Mock<Email.EmailClient> _emailClientMock = null!;
    private SmtpRelayOption _options = null!;
    private SendlixApiHandler _sut = null!;

    [SetUp]
    public void SetUp()
    {
        _memoryCache = new MemoryCache(new MemoryCacheOptions());
        _authClientMock = new Mock<Auth.AuthClient>();
        _emailClientMock = new Mock<Email.EmailClient>();

        _options = new SmtpRelayOption
        {
            Header = "X-API-KEY:my-secret",
        };

        IOptions<SmtpRelayOption> optionsWrapper = Microsoft.Extensions.Options.Options.Create(_options);
        _sut = new SendlixApiHandler(optionsWrapper, _memoryCache, _authClientMock.Object, _emailClientMock.Object);
    }

    [TearDown]
    public void TearDown()
    {
        _memoryCache.Dispose();
    }

    [TestCase("")]
    [TestCase(null)]
    public async Task Login_NullOrEmptyApiKey_ThrowsArgumentException(string? apiKey)
    {
        if(apiKey is null)
            await Assert.ThrowsAsync<ArgumentNullException>(() => _sut.Login(apiKey!, CancellationToken.None));
        else
            await Assert.ThrowsAsync<ArgumentException>(() => _sut.Login(apiKey!, CancellationToken.None));
    }

    [TestCase("only-one-part")]
    [TestCase("secret.123.extra")]
    [TestCase("secret.not-a-long")]
    public async Task Login_InvalidApiKeyFormat_ThrowsArgumentException(string apiKey)
    {
        await Assert.ThrowsAsync<ArgumentException>(() => _sut.Login(apiKey, CancellationToken.None));
    }

    [Test]
    public async Task Login_ValidApiKeyWithSenderScope_ReturnsTokenAndCachesResult()
    {
        AuthResponse expected = CreateAuthResponse("jwt-123", "sender", DateTimeOffset.UtcNow.AddHours(1));

        _authClientMock
            .Setup(c => c.GetJwtTokenAsync(
                It.Is<AuthRequest>(r => r.ApiKey.KeyID == 42 && r.ApiKey.Secret == "my-secret"),
                It.IsAny<Metadata>(),
                null,
                It.IsAny<CancellationToken>()))
            .Returns(CreateUnaryCall(expected));

        AuthResponse first = await _sut.Login("my-secret.42", CancellationToken.None);
        AuthResponse second = await _sut.Login("my-secret.42", CancellationToken.None);

        Assert.That(first.Token, Is.EqualTo("jwt-123"));
        Assert.That(second, Is.SameAs(first));

        _authClientMock.Verify(c => c.GetJwtTokenAsync(
            It.IsAny<AuthRequest>(),
            It.IsAny<Metadata>(),
            It.IsAny<DateTime?>(),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Test]
    public async Task Login_MissingSenderScope_ThrowsArgumentException()
    {
        AuthResponse response = CreateAuthResponse("jwt-123", "reader", DateTimeOffset.UtcNow.AddHours(1));

        _authClientMock
            .Setup(c => c.GetJwtTokenAsync(
                It.IsAny<AuthRequest>(),
                It.IsAny<Metadata>(),
                It.IsAny<DateTime?>(),
                It.IsAny<CancellationToken>()))
            .Returns(CreateUnaryCall(response));

        ArgumentException? ex = await Assert.ThrowsAsync<ArgumentException>(() =>
            _sut.Login("my-secret.42", CancellationToken.None));

        Assert.That(ex!.Message, Does.Contain("permission"));
    }

    [TestCase(StatusCode.Unauthenticated, "Invalid API key or secret")]
    [TestCase(StatusCode.PermissionDenied, "permission")]
    public async Task Login_AuthRpcDenied_ThrowsArgumentException(StatusCode statusCode, string expectedMessagePart)
    {
        RpcException rpcEx = new(new Status(statusCode, "denied"));

        _authClientMock
            .Setup(c => c.GetJwtTokenAsync(
                It.IsAny<AuthRequest>(),
                It.IsAny<Metadata>(),
                It.IsAny<DateTime?>(),
                It.IsAny<CancellationToken>()))
            .Throws(rpcEx);

        UnauthenticatedException? ex = await Assert.ThrowsAsync<UnauthenticatedException>(() =>
            _sut.Login("my-secret.42", CancellationToken.None));

        Assert.That(ex!.Message, Does.Contain(expectedMessagePart));
    }

    [Test]
    public async Task Login_OtherRpcException_ThrowsInvalidOperationException()
    {
        RpcException rpcEx = new(new Status(StatusCode.Unavailable, "down"));

        _authClientMock
            .Setup(c => c.GetJwtTokenAsync(
                It.IsAny<AuthRequest>(),
                It.IsAny<Metadata>(),
                It.IsAny<DateTime?>(),
                It.IsAny<CancellationToken>()))
            .Throws(rpcEx);

        InvalidOperationException? ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _sut.Login("my-secret.42", CancellationToken.None));

        Assert.That(ex!.InnerException, Is.SameAs(rpcEx));
    }

    [Test]
    public async Task SendEmail_SingleSegmentEml_SendsBearerHeaderAndReturnsTrue()
    {
        byte[] rawEml = Encoding.UTF8.GetBytes("Subject: Test\r\n\r\nHello");
        ReadOnlySequence<byte> eml = new(rawEml);
        UserRecord record = CreateUserRecord("jwt-token-xyz");

        EmlMailRequest? capturedRequest = null;
        Metadata? capturedHeaders = null;

        _emailClientMock
            .Setup(c => c.SendEmlEmailAsync(
                It.IsAny<EmlMailRequest>(),
                It.IsAny<Metadata>(),
                It.IsAny<DateTime?>(),
                It.IsAny<CancellationToken>()))
            .Callback<EmlMailRequest, Metadata, DateTime?, CancellationToken>((req, headers, _, _) =>
            {
                capturedRequest = req;
                capturedHeaders = headers;
            })
            .Returns(CreateUnaryCall(new SendEmailResponse()));

        bool result = await _sut.SendEmail(eml, record, CancellationToken.None);

        Assert.That(result, Is.True);
        Assert.That(capturedRequest, Is.Not.Null);
        Assert.That(capturedRequest!.Mail.ToByteArray(), Is.EqualTo(rawEml));
        Assert.That(capturedHeaders!.GetValue("Authorization"), Is.EqualTo("Bearer jwt-token-xyz"));
    }

    private static AuthResponse CreateAuthResponse(string token, string scope, DateTimeOffset expires)
    {
        AuthResponse response = new()
        {
            Token = token,
            Expires = Timestamp.FromDateTimeOffset(expires)
        };
        response.Scopes.Add(scope);
        return response;
    }

    private static UserRecord CreateUserRecord(string jwt)
    {
        AuthResponse auth = new() { Token = jwt };
        return new UserRecord { JwtToken = auth }; 
    }

    private static AsyncUnaryCall<TResponse> CreateUnaryCall<TResponse>(TResponse response)
    {
        return new AsyncUnaryCall<TResponse>(
            Task.FromResult(response),
            Task.FromResult(new Metadata()),
            () => Status.DefaultSuccess,
            () => new Metadata(),
            () => { });
    }
}