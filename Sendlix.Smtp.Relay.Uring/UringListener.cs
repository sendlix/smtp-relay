namespace Sendlix.Smtp.Relay.Uring
{
    using System.Net;
    using System.Runtime.CompilerServices;
    using System.Runtime.InteropServices;

    record R(TaskCompletionSource<UringClient> tcs, nint handle);

    public partial class UringListener
    {
        internal const string LibName = "liburing";

        [LibraryImport(LibName)]
        [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
        public static partial nint server_create();

        [LibraryImport(LibName)]
        [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
        public static partial void server_destroy(nint srv);

        [LibraryImport(LibName)]
        [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
        public static partial int server_start_listener(nint srv, ushort port, ref readonly byte ipBytes, nuint numRings);

        [LibraryImport(LibName)]
        [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
        public static unsafe partial int server_add_accept(
            nint srv,
            delegate* unmanaged[Cdecl]<int, nint, void> callback,
            nint userData);

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static void CreateAcceptCallback(int clientFd, nint userData)
        {
            GCHandle gcHandle = GCHandle.FromIntPtr(userData);
            try
            {
                R r = (R)gcHandle.Target!;
                r.tcs.TrySetResult(new UringClient(clientFd, r.handle));
            }
            finally
            {
                gcHandle.Free();
            }
        }

        private IntPtr _handle;

        private UringListener(IntPtr handle)
        {
            _handle = handle;
        }

        public static UringListener StartListener(IPEndPoint iPEndPoint, nuint numRings)
        {
            Span<byte> bytes = stackalloc byte[4];

            if (!iPEndPoint.Address.TryWriteBytes(bytes, out _))
            {
                throw new InvalidOperationException($"Failed to write IP address {iPEndPoint.Address} to bytes");
            }

            nint server = server_create();
            int handle = server_start_listener(server, (ushort)iPEndPoint.Port, in MemoryMarshal.GetReference(bytes), numRings);

            if (handle != 0)
            {
                server_destroy(server);
                throw new InvalidOperationException("Failed to start listener");
            }

            return new UringListener(server);
        }

        public async Task<UringClient> AcceptAsync()
        {
            TaskCompletionSource<UringClient> tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
            R state = new(tcs, _handle);
            GCHandle gcHandle = GCHandle.Alloc(state);

            unsafe
            {
                int result = server_add_accept(_handle, &CreateAcceptCallback, GCHandle.ToIntPtr(gcHandle));
                if (result != 0)
                {
                    gcHandle.Free();
                    throw new InvalidOperationException("Failed to accept connection");
                }
            }

            return await tcs.Task;
        }
    }
}