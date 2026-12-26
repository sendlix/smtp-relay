using Sendlix.Smtp.Relay.Records;
using SmtpServer;
using System;
using System.Collections.Generic;
using System.Text;

namespace Sendlix.Smtp.Relay.SmtpServices
{
    public static class SessionContextExtensions
    {
        public const string SendlixClientKey = "SendlixClient";


        public static UserRecord GetSendlixClient(this ISessionContext context)
        {
            return context.Properties.TryGetValue(SendlixClientKey, out object? value) && value is UserRecord record
                ? record
                : throw new InvalidOperationException("SendlixClient not found in session context.");
        }

        public static void SetSendlixClient(this ISessionContext context, UserRecord record)
        {
            context.Properties[SendlixClientKey] = record;
        }
    }
}
