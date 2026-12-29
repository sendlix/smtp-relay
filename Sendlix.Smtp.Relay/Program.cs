using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Sendlix.Api.V1.Protos;
using Sendlix.Smtp.Relay;
using Sendlix.Smtp.Relay.Clients;
using Sendlix.Smtp.Relay.Factorys;
using Sendlix.Smtp.Relay.Handler;
using Sendlix.Smtp.Relay.Options;
using Sendlix.Smtp.Relay.Uring;
using SmtpServer;
using SmtpServer.Authentication;
using SmtpServer.Storage;
using MailboxFilter = Sendlix.Smtp.Relay.SmtpServices.MailboxFilter;
using MessageStore = Sendlix.Smtp.Relay.SmtpServices.MessageStore;
using UserAuthenticator = Sendlix.Smtp.Relay.SmtpServices.UserAuthenticator;


HostApplicationBuilder builder = Host.CreateApplicationBuilder(args);

builder.Logging.AddSimpleConsole(options =>
{
    options.TimestampFormat = "yyyy-MM-dd HH:mm:ss ";
});

builder.Services.AddOptions<SmtpRelayOption>().BindConfiguration("");
builder.Services.AddSingleton<IMessageStore, MessageStore>();
builder.Services.AddSingleton<IUserAuthenticator, UserAuthenticator>();
builder.Services.AddSingleton<IMailboxFilter, MailboxFilter>();
builder.Services.AddMemoryCache();

if(builder.Configuration.GetValue<string>("io_engine") == "io_uring")
{
    builder.Services.AddUringRelay();
}


foreach (string httpClient in new string[] { "email", "auth" })
{
    builder.Services.AddHttpClient(httpClient)
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
    {
        EnableMultipleHttp2Connections = true,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    })
    .AddHttpMessageHandler(() => new GrpcHttpRelayHandler("sendlix-smtp-relay"));
}

builder.Services.AddGrpcClient<Auth.AuthClient>("email", (o) => { o.Address = new Uri("https://api.sendlix.com"); });
builder.Services.AddGrpcClient<Email.EmailClient>("auth", (o) => { o.Address = new Uri("https://api.sendlix.com"); });

if (builder.Configuration.GetValue<string>("ServerCertificatePath") is string certPath && !string.IsNullOrEmpty(certPath))
{
    builder.Services.AddSingleton(TimeProvider.System);
    builder.Services.AddSingleton<ICertificateFactory, SmtpCertificateProvider>();
}

bool testMode = builder.Configuration.GetValue<bool>("TestMode");

if (testMode)
    builder.Services.AddSingleton<IHandler, TestHandler>();
else
    builder.Services.AddSingleton<IHandler, SendlixApiHandler>();


builder.Services.AddHostedService<SmtpHost>();

IHost app = builder.Build();

ILogger<Program> logger = app.Services.GetRequiredService<ILogger<Program>>();

logger.LogInformation("Starting Sendlix SMTP Relay");

if (testMode)
    logger.LogWarning("Test mode is enabled. Emails will not be sent to Sendlix API.");

await app.RunAsync();