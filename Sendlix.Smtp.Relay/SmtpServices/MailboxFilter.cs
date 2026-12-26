using Sendlix.Smtp.Relay.Records;
using SmtpServer;
using SmtpServer.Mail;
using SmtpServer.Storage;

namespace Sendlix.Smtp.Relay.SmtpServices
{
    public class MailboxFilter : IMailboxFilter
    {
        public Task<bool> CanAcceptFromAsync(ISessionContext context, IMailbox from, int size, CancellationToken cancellationToken)
        {
            UserRecord client = context.GetSendlixClient();
            return Task.FromResult(client.JwtToken.Domains.Contains(from.Host));
        }

        public Task<bool> CanDeliverToAsync(ISessionContext context, IMailbox to, IMailbox from, CancellationToken cancellationToken)
        {
            return Task.FromResult(true);
        }
    }
}