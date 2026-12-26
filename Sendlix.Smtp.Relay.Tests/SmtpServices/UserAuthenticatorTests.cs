using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using Sendlix.Api.V1.Protos;
using Sendlix.Smtp.Relay.Handler;
using Sendlix.Smtp.Relay.Options;
using Sendlix.Smtp.Relay.Records;
using Sendlix.Smtp.Relay.SmtpServices;
using SmtpServer;
using SmtpServer.Protocol;
using static Sendlix.Smtp.Relay.Handler.SendlixApiHandler;

namespace Sendlix.Smtp.Relay.Tests.SmtpServices;

[TestFixture]
public class UserAuthenticatorTests
{
    private Mock<IHandler> _handlerMock = null!;
    private Mock<ILogger<UserAuthenticator>> _loggerMock = null!;
    private Mock<IOptions<SmtpRelayOption>> _optionsMock = null!;
    private Mock<ISessionContext> _contextMock = null!;
    private SmtpRelayOption _smtpConfig = null!;
    private UserAuthenticator _sut = null!;

    [SetUp]
    public void SetUp()
    {
        _handlerMock = new Mock<IHandler>();
        _loggerMock = new Mock<ILogger<UserAuthenticator>>();
        _optionsMock = new Mock<IOptions<SmtpRelayOption>>();
        _contextMock = new Mock<ISessionContext>();

        _contextMock.Setup(c => c.Properties).Returns(new Dictionary<string, object>());

        _smtpConfig = new SmtpRelayOption
        {
            AuthorizedSenders = []
        };

        _optionsMock.Setup(x => x.Value).Returns(_smtpConfig);

        _sut = new UserAuthenticator(
            _handlerMock.Object,
            _loggerMock.Object,
            _optionsMock.Object);
    }

    [Test]
    public async Task AuthenticateAsync_ValidUserAndPassword_ReturnsTrueAndSetsClient()
    {
        // Arrange
        const string user = "X-API-KEY;verification=sync";
        const string password = "secret-api-key";
        AuthResponse authResponse = CreateValidAuthResponse("user-123"); 

        _handlerMock
            .Setup(h => h.Login(password, It.IsAny<CancellationToken>()))
            .ReturnsAsync(authResponse);


        // Act
        bool result = await _sut.AuthenticateAsync(_contextMock.Object, user, password, CancellationToken.None);

        // Assert
        Assert.That(result, Is.True);
        _handlerMock.Verify(h => h.Login(password, It.IsAny<CancellationToken>()), Times.Once);
        _contextMock.Verify(c => c.Properties, Times.Once);
    }

    [Test]
    public async Task AuthenticateAsync_UsernameWithoutPrefix_ThrowsSmtpResponseExceptionWithoutCallingLogin()
    {
        // Arrange
        const string invalidUser = "INVALID-USER";
        const string password = "secret-api-key";

        // Act & Assert
        SmtpResponseException? ex = await Assert.ThrowsAsync<SmtpResponseException>(async () =>
            await _sut.AuthenticateAsync(_contextMock.Object, invalidUser, password, CancellationToken.None));

        Assert.That(ex!.Response.ReplyCode, Is.EqualTo(SmtpReplyCode.AuthenticationFailed));
        _handlerMock.Verify(h => h.Login(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        _contextMock.Verify(c => c.Properties, Times.Never);
    }

    [Test]
    public async Task AuthenticateAsync_InvalidUsernameFormatAfterLogin_ThrowsSmtpResponseException()
    {
        // Arrange
        const string invalidFormatUser = "X-API-KEY;invalid-option=foo";
        const string password = "secret-api-key";
        AuthResponse authResponse = CreateValidAuthResponse("user-123"); 

        _handlerMock
            .Setup(h => h.Login(password, It.IsAny<CancellationToken>()))
            .ReturnsAsync(authResponse);

        // Act & Assert
        SmtpResponseException? ex = await Assert.ThrowsAsync<SmtpResponseException>(async () =>
            await _sut.AuthenticateAsync(_contextMock.Object, invalidFormatUser, password, CancellationToken.None));

        Assert.That(ex!.Response.ReplyCode, Is.EqualTo(SmtpReplyCode.AuthenticationFailed));
        _contextMock.Verify(c => c.Properties, Times.Never);
    }

    [Test]
    public async Task AuthenticateAsync_UserIdMatchesAuthorizedRegex_ReturnsTrue()
    {
        // Arrange
        const string user = "X-API-KEY";
        const string password = "secret-api-key";
        _smtpConfig.AuthorizedSenders = ["^allowed-.*$"];

        _handlerMock
            .Setup(h => h.Login(password, It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateValidAuthResponse("allowed-user-1"));

        // Act
        bool result = await _sut.AuthenticateAsync(_contextMock.Object, user, password, CancellationToken.None);

        // Assert
        Assert.That(result, Is.True);
        _contextMock.Verify(c => c.Properties, Times.Once);
    }

    [Test]
    public async Task AuthenticateAsync_UserIdDoesNotMatchAuthorizedRegex_ReturnsFalse()
    {
        // Arrange
        const string user = "X-API-KEY";
        const string password = "secret-api-key";
        _smtpConfig.AuthorizedSenders = ["^allowed-.*$"];

        _handlerMock
            .Setup(h => h.Login(password, It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateValidAuthResponse("blocked-user-1"));

        // Act
        bool result = await _sut.AuthenticateAsync(_contextMock.Object, user, password, CancellationToken.None);

        // Assert
        Assert.That(result, Is.False);
        _contextMock.Verify(c => c.Properties, Times.Never);
    }

    [Test]
    public async Task AuthenticateAsync_HandlerThrowsUnauthenticatedException_ReturnsFalse()
    {
        // Arrange
        const string user = "X-API-KEY";
        const string password = "wrong-api-key";

        _handlerMock
            .Setup(h => h.Login(password, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new UnauthenticatedException("Invalid API key"));

        // Act
        bool result = await _sut.AuthenticateAsync(_contextMock.Object, user, password, CancellationToken.None);

        // Assert
        Assert.That(result, Is.False);
        _contextMock.Verify(c => c.Properties, Times.Never);
    }

    [Test]
    public async Task AuthenticateAsync_HandlerThrowsUnexpectedException_ReturnsFalse()
    {
        // Arrange
        const string user = "X-API-KEY";
        const string password = "secret-api-key";

        _handlerMock
            .Setup(h => h.Login(password, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Boom"));

        // Act
        bool result = await _sut.AuthenticateAsync(_contextMock.Object, user, password, CancellationToken.None);

        // Assert
        Assert.That(result, Is.False);
        _contextMock.Verify(c => c.Properties, Times.Never);
    }

    [Test]
    public async Task AuthenticateAsync_HandlerThrowsOperationCanceledException_PropagatesException()
    {
        // Arrange
        const string user = "X-API-KEY";
        const string password = "secret-api-key";
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        _handlerMock
            .Setup(h => h.Login(password, cts.Token))
            .ThrowsAsync(new OperationCanceledException(cts.Token));

        // Act & Assert
        await Assert.ThrowsAsync<OperationCanceledException>(async () =>
              await _sut.AuthenticateAsync(_contextMock.Object, user, password, cts.Token));

        _contextMock.Verify(c => c.Properties, Times.Never);
    }

    private static AuthResponse CreateValidAuthResponse(string userId)
    {
        return new AuthResponse
        {
            UserId = userId
        };
    }
}