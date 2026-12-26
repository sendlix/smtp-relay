using Sendlix.Api.V1.Protos;
using Sendlix.Smtp.Relay.Records;
using System.Buffers;
using System.Text;

namespace Sendlix.Smtp.Relay.Handler
{
    public class TestHandler : IHandler
    {
        // { "domain": "example.com" }
        public const string JWT = ".eyAiZG9tYWluIjogImV4YW1wbGUuY29tIiB9.";

        public Task<AuthResponse> Login(string apikey, CancellationToken cancellationToken)
        {
            return Task.FromResult(new AuthResponse()
            {
                Token = JWT,
                Expires = Google.Protobuf.WellKnownTypes.Timestamp.FromDateTime(DateTime.UtcNow.AddHours(1)),
                Domains = { "example.com" },
                UserId = "test"
            });
        }

        public Task<bool> SendEmail(ReadOnlySequence<byte> eml, UserRecord record, CancellationToken cancellationToken)
        {
            return Task.FromResult(true);
            Console.WriteLine("-------------------- Email --------------------");
            Console.WriteLine(Encoding.UTF8.GetString(eml));
            Console.WriteLine("------------------ End Email ------------------");
            return Task.FromResult(true);
        }
    }
}
