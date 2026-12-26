using Sendlix.Api.V1.Protos;
using System.Text.RegularExpressions;

namespace Sendlix.Smtp.Relay.Records
{
    public readonly partial record struct UserRecord(AuthResponse JwtToken, string? Category, EmailVerification EmailVerification)
    {
        public static bool TryFrom(AuthResponse jwtToken, string username, out UserRecord record)
        {
            Match match = UsernameApiKeyRegex().Match(username);

            string? category = null;
            EmailVerification verification = EmailVerification.Async;
            if (match.Success)
            {
                if (match.Groups[1].Success)
                {
                    category = match.Groups[1].Value;
                }
                if (match.Groups[2].Value == "sync")
                {
                    verification = EmailVerification.Sync;
                }
            }
            else
            {
                record = default;
                return false;
            }

            record = new(jwtToken, category, verification);

            return true;
        }

        public AdditionalInfos AdditionalInfos
        {
            get
            {
                AdditionalInfos infos = new()
                {
                    EmailVerification = EmailVerification,
                };

                if (!string.IsNullOrWhiteSpace(Category))
                    infos.Category = Category;

                return infos;
            }
        }

        [GeneratedRegex(@"^X-API-KEY(?:;category=""([\w-]+)"")?(?:;verification=(sync|async))?$")]
        private static partial Regex UsernameApiKeyRegex();

    }
}
