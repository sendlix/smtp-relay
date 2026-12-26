using System.Net.Http.Headers;
using System.Reflection;

namespace Sendlix.Smtp.Relay.Clients
{
    public class GrpcHttpRelayHandler : DelegatingHandler
    {
        private readonly ProductInfoHeaderValue _userAgent;

        public GrpcHttpRelayHandler(string userAgent)
        {
            string version = Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "unknown";
            _userAgent = new ProductInfoHeaderValue(new ProductHeaderValue(userAgent, version));
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            request.Headers.UserAgent.Clear();
            request.Headers.UserAgent.Add(_userAgent);

            return base.SendAsync(request, cancellationToken);
        }
    }
}
