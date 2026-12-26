using Google.Protobuf;
using Grpc.Core;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using Sendlix.Api.V1.Protos;
using Sendlix.Smtp.Relay.Options;
using Sendlix.Smtp.Relay.Records;
using System.Buffers;
using System.Security.Cryptography;
using System.Text;

namespace Sendlix.Smtp.Relay.Handler;

public partial class SendlixApiHandler(IOptions<SmtpRelayOption> options, IMemoryCache memoryCache, Auth.AuthClient authClient, Email.EmailClient emailClient) : IHandler
{
    private SmtpRelayOption Options => options.Value;

    public async Task<AuthResponse> Login(string apikey, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(apikey, nameof(apikey));

        ReadOnlySpan<char> passwordSpan = apikey.AsSpan();
        MemoryExtensions.SpanSplitEnumerator<char> split = passwordSpan.Split('.');

        bool a = split.MoveNext();
        Range secret = split.Current;
        bool b = split.MoveNext();
        Range keyId = split.Current;

        if (a == false || b == false || split.MoveNext())
        {
            throw new ArgumentException("Password must be in the format <secret>.<keyId>", nameof(apikey));
        }

        using IMemoryOwner<byte> memory = MemoryPool<byte>.Shared.Rent(SHA256.HashSizeInBytes);
        using (IMemoryOwner<byte> passwordMemory = MemoryPool<byte>.Shared.Rent(passwordSpan.Length))
        {
            int written = Encoding.ASCII.GetBytes(passwordSpan, passwordMemory.Memory.Span); 
            SHA256.HashData(passwordMemory.Memory.Span[..written], memory.Memory.Span);
            CryptographicOperations.ZeroMemory(passwordMemory.Memory.Span);
        }

        AuthResponse? authResponse = await memoryCache.GetOrCreateAsync("key:" + Convert.ToBase64String(memory.Memory.Span[..SHA256.HashSizeInBytes]), async (e) =>
        {
            if (!long.TryParse(apikey.AsSpan()[keyId], out long keyIdLong))
                throw new ArgumentException("KeyId must be a valid long", nameof(apikey));

            ApiKey apiKey = new()
            {
                KeyID = keyIdLong,
                Secret = apikey[secret]
            };

            AuthResponse token = await RetrieveJwtToken(apiKey, cancellationToken);
            //API allows a clock skew of 5 minutes no need to buffer the expiration time. We can use the expiration time as is.
            e.AbsoluteExpiration = token.Expires.ToDateTimeOffset();
            return token;
        });

        return authResponse ?? throw new InvalidOperationException("Failed to retrieve JWT token");
    }

    private async Task<AuthResponse> RetrieveJwtToken(ApiKey apiKey, CancellationToken token)
    {
        AuthRequest request = new()
        {
            ApiKey = apiKey,
        };

        try
        {
            AuthResponse res = await authClient.GetJwtTokenAsync(request, Options.AuthMetadata, cancellationToken: token);
            if (!res.Scopes.Contains("sender"))
                throw new ArgumentException("API key does not have permission to access the SMTP relay", nameof(apiKey));

            return res;
        }
        catch (RpcException ex) when (ex.StatusCode == StatusCode.Unauthenticated)
        {
            throw new UnauthenticatedException("Invalid API key or secret", nameof(apiKey));
        }
        catch (RpcException ex) when (ex.StatusCode == StatusCode.PermissionDenied)
        {
            throw new UnauthenticatedException("API key does not have permission to access the SMTP relay", nameof(apiKey));
        }
        catch (RpcException ex)
        {
            throw new InvalidOperationException($"Failed to retrieve JWT token: {ex.Status.Detail}", ex);
        }

    }


    public async Task<bool> SendEmail(ReadOnlySequence<byte> eml, UserRecord record, CancellationToken cancellationToken)
    {
        EmlMailRequest mail = new()
        {
            AdditionalInfos = record.AdditionalInfos,
            Mail = eml.IsSingleSegment ? UnsafeByteOperations.UnsafeWrap(eml.First) : ByteString.CopyFrom(eml.ToArray())
        };

        Metadata entries = new()
        {
            { "Authorization", $"Bearer {record.JwtToken.Token}" }
        };

        _ = await emailClient.SendEmlEmailAsync(mail, entries, cancellationToken: cancellationToken);
        return true;

    }
}
