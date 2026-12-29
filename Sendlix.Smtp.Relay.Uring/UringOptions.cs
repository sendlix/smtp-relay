using System;
using System.Collections.Generic;
using System.Text;

namespace Sendlix.Smtp.Relay.Uring
{
    public class UringOptions
    {
        public nuint RingCount { get; set; } = 1;
    }
}
