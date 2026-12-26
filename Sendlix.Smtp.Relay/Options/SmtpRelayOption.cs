using Grpc.Core;
using System.Text.RegularExpressions;

namespace Sendlix.Smtp.Relay.Options;

public class SmtpRelayOption
{
    public string ListenAddress { get; set; } = "127.0.0.1";
    public int? Port { get; set; }
    public string? ServerCertificatePath { get; set; }
    public string? ServerCertificatePassword { get; set; }
    public string[] AuthorizedSenders
    {
        get => authorizedSenders;
        set
        {
            authorizedSenders = value;
            if (value.Length != 0)
                authorizedSendersRegex = new(() => new Regex(string.Join("|", AuthorizedSenders), RegexOptions.Compiled | RegexOptions.IgnoreCase));
            else
                authorizedSendersRegex = null;
        }
    }
    public string Header { get; set; } = "";
    private string[] authorizedSenders = [];

    public Metadata AuthMetadata
    {
        get
        {
            string[] s = Header.Split(":");
            return s.Length == 2 ? new() { { s[0], s[1] } } : [];
        }
    }
    private Lazy<Regex>? authorizedSendersRegex = null;
    public Regex? AuthorizedSendersRegex => authorizedSendersRegex?.Value;



}
