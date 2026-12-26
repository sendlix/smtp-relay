namespace Sendlix.Smtp.Relay.Handler;

public partial class SendlixApiHandler
{
    public class UnauthenticatedException : ArgumentException
    {
        public UnauthenticatedException(string message) : base(message)
        {
        }

        public UnauthenticatedException(string? message, string? paramName) : base(message, paramName)
        {
        }
    }
}
