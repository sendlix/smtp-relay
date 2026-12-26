using Sendlix.Api.V1.Protos;
using Sendlix.Smtp.Relay.Records;
using System.Buffers;

namespace Sendlix.Smtp.Relay.Handler
{
    public interface IHandler
    {
        public Task<AuthResponse> Login(string apikey, CancellationToken cancellationToken);
        public Task<bool> SendEmail(ReadOnlySequence<byte> eml, UserRecord record, CancellationToken cancellationToken);

    }
}
