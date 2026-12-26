using Sendlix.Smtp.Relay.Handler;
using Sendlix.Smtp.Relay.Records;
using SmtpServer;
using SmtpServer.Protocol;
using SmtpServer.Storage;
using System.Buffers;

namespace Sendlix.Smtp.Relay.SmtpServices
{
    internal class MessageStore(IHandler handler) : IMessageStore
    {
        public async Task<SmtpResponse> SaveAsync(ISessionContext context, IMessageTransaction transaction, ReadOnlySequence<byte> buffer, CancellationToken cancellationToken)
        {
            UserRecord client = context.GetSendlixClient();
            await handler.SendEmail(buffer, client, cancellationToken);
            return SmtpResponse.Ok;
        }
    }
}
