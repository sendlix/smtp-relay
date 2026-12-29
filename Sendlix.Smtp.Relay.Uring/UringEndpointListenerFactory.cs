using Microsoft.Extensions.Options;
using SmtpServer;
using SmtpServer.IO;
using SmtpServer.Net;
using System.IO.Pipelines;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;

namespace Sendlix.Smtp.Relay.Uring
{
    internal class UringEndpointListenerFactory(IOptions<UringOptions> options) : IEndpointListenerFactory
    {
        public IEndpointListener CreateListener(IEndpointDefinition endpointDefinition)
        {
            UringListener listener = UringListener.StartListener(endpointDefinition.Endpoint, options.Value.RingCount);
            return new UringEndpointListener(endpointDefinition, listener);
        }
    }

    public class UringEndpointListener(IEndpointDefinition endpointDefinition, UringListener listener) : IEndpointListener
    {
        public void Dispose()
        {
        }

        public async Task<ISecurableDuplexPipe> GetPipeAsync(ISessionContext context, CancellationToken cancellationToken)
        {
            UringClient client = await listener.AcceptAsync();
            return new ClientDuplexPipe(client);
        }
    }



    public class ClientDuplexPipe(UringClient client) : ISecurableDuplexPipe
    {
        public bool IsSecure => false;

        public SslProtocols SslProtocol => throw new NotImplementedException();

        private readonly UringPipeReader input = new(client);

        public PipeReader Input => input;

        private readonly UringPipeWriter output = new(client);

        public PipeWriter Output => output;

        public void Dispose()
        {
            client.Dispose();
        }

        public Task UpgradeAsync(X509Certificate certificate, SslProtocols protocols, CancellationToken cancellationToken = default)
        {
            throw new NotImplementedException();
        }



    }

}
