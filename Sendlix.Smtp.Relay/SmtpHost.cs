using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Sendlix.Smtp.Relay.Options;
using SmtpServer;
using System.Net.Sockets;

namespace Sendlix.Smtp.Relay;

public partial class SmtpHost(
    IOptions<SmtpRelayOption> options,
    ILogger<SmtpHost> logger,
    IServiceProvider service,
    ICertificateFactory? factory = null) : BackgroundService
{
    private const int DefaultMaxMessageSizeBytes = 9 * 1024 * 1024;
    private SmtpServer.SmtpServer? _smtpServer;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        SmtpRelayOption relayOptions = options.Value;

        SmtpServerOptionsBuilder serverOptions = new SmtpServerOptionsBuilder()
            .ServerName("Sendlix SMTP Relay")
            .MaxMessageSize(DefaultMaxMessageSizeBytes);

        int[] ports = relayOptions.Port.HasValue ? [relayOptions.Port.Value] : [587, 465];

        foreach (int port in ports)
        {
            bool useImplicitTls = factory is not null && port == 465;

            EndpointDefinitionBuilder endpoint = new EndpointDefinitionBuilder()
                .Port(port)
                .AuthenticationRequired(true)
                .SessionTimeout(TimeSpan.FromSeconds(60))
                .AllowUnsecureAuthentication(factory is null);

            if (factory is not null)
            {
                endpoint
                    .Certificate(factory)
                    .IsSecure(useImplicitTls);
            }
            else
            {
                logger.LogWarning("Port {Port} runs without TLS and allows unsecure authentication", port);
            }

            serverOptions.Endpoint(endpoint.Build());
            if (logger.IsEnabled(LogLevel.Information))
                logger.LogInformation(
                    "Listening on port {Port} (TLS: {TlsMode})",
                    port,
                    factory is null ? "off" : useImplicitTls ? "implicit" : "starttls");

        }

        _smtpServer = new SmtpServer.SmtpServer(serverOptions.Build(), service);

        _smtpServer.SessionCreated += (_, _) => logger.LogDebug("Session created");
        _smtpServer.SessionCompleted += (_, _) => logger.LogDebug("Session completed");
        _smtpServer.SessionFaulted += (_, e) =>
        {
            if (e.Exception is IOException || e.Exception is SocketException)
                LogSessionIoFault(e.Exception.Message, e.Exception);
            else
                logger.LogError(e.Exception, "SMTP session faulted: {Message}", e.Exception?.Message);
        };

        await _smtpServer.StartAsync(stoppingToken);
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "SMTP session I/O fault: {Message}")]
    private partial void LogSessionIoFault(string message, Exception ex);

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        _smtpServer?.Shutdown();
        await base.StopAsync(cancellationToken);
    }
}