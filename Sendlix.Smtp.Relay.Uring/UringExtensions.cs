using Microsoft.Extensions.DependencyInjection;
using SmtpServer.Net;
using System;
using System.Collections.Generic;
using System.Text;

namespace Sendlix.Smtp.Relay.Uring
{
    public static class UringExtensions
    {
        public static void AddUringRelay(this IServiceCollection services)
        {
            if(OperatingSystem.IsLinux() && Environment.OSVersion.Version >= new Version(5, 6))
            {
                services.AddSingleton<IEndpointListenerFactory, UringEndpointListenerFactory>();
                services.AddOptions<UringOptions>().BindConfiguration("uring");
            }
            else
            {
                throw new PlatformNotSupportedException("io_uring is only supported on Linux with kernel version >= 5.6");
            }
        }
    }
}
