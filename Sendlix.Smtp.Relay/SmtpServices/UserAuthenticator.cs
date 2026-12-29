using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Sendlix.Api.V1.Protos;
using Sendlix.Smtp.Relay.Handler;
using Sendlix.Smtp.Relay.Options;
using Sendlix.Smtp.Relay.Records;
using SmtpServer;
using SmtpServer.Authentication;
using SmtpServer.Protocol;
using System.Diagnostics.CodeAnalysis;
using System.Text.RegularExpressions;
using static Sendlix.Smtp.Relay.Handler.SendlixApiHandler;

namespace Sendlix.Smtp.Relay.SmtpServices;

public partial class UserAuthenticator(IHandler handler, ILogger<UserAuthenticator> logger, IOptions<SmtpRelayOption> smtpConfig) : IUserAuthenticator
{
    public async Task<bool> AuthenticateAsync(ISessionContext context, string user, string password, CancellationToken cancellationToken)
    {
        try
        {
            if (!user.StartsWith("X-API-KEY", StringComparison.Ordinal))
                ThrowInvalidUsernameFormatException();

            AuthResponse authResponse = await handler.Login(apikey: password, cancellationToken);

            if (!UserRecord.TryFrom(authResponse, user, out UserRecord record))
                ThrowInvalidUsernameFormatException();

            Regex? regex = smtpConfig.Value.GetAuthorizedSendersRegex();
            if (regex is not null && !regex.IsMatch(authResponse.UserId))
            {
                LogUserAuthenticationFailedReason(authResponse.UserId, regex.ToString());
                return false;
            }

            context.SetSendlixClient(record);
            return true;
        }
        catch (UnauthenticatedException ex)
        {
            LogUserUnauthenticated(ex);
        }
        catch (Exception ex) when (ex is not (SmtpResponseException or OperationCanceledException))
        {
            LogUserAuthenticationFailed(ex);
        }

        return false;
    }


    [LoggerMessage(Level = LogLevel.Warning, Message = "User authentication failed")]
    private partial void LogUserAuthenticationFailed(Exception ex);

    [LoggerMessage(Level = LogLevel.Debug, Message = "User authentication failed for user {User} because of {Regex}")]
    private partial void LogUserAuthenticationFailedReason(string user, string regex);

    [LoggerMessage(Level = LogLevel.Debug, Message = "User unauthenticated")]
    private partial void LogUserUnauthenticated(Exception ex);

    [DoesNotReturn]
    private static void ThrowInvalidUsernameFormatException()
    {
        throw new SmtpResponseException(new SmtpResponse(SmtpReplyCode.AuthenticationFailed, "Invalid username format. Expected format: 'X-API-KEY[;category=\"<category>\"][;verification=(sync|async)]'"));
    }

}
