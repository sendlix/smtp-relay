namespace Sendlix.Smtp.Relay.Uring
{

    using System.Buffers;
    using System.Net;
    using System.Runtime.CompilerServices;
    using System.Runtime.InteropServices;

    public partial class UringClient(int socket_fd, IntPtr handle) : IDisposable
    {
        [LibraryImport(UringListener.LibName)]
        [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
        public static unsafe partial int server_add_write(
            nint srv,
            int clientFd,
            void* data,
            int size,
            delegate* unmanaged[Cdecl]<int, int, nint, void> callback,
            nint userData);

        [LibraryImport(UringListener.LibName)]
        [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
        public static unsafe partial int server_add_read(
            nint srv,
            int clientFd,
            void* buffer,
            int length,
            delegate* unmanaged[Cdecl]<int, nint, int, nint, void> callback,
            nint userData,
            int flags);

        [LibraryImport(UringListener.LibName)]
        [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
        public static partial void server_close_fd(int fd);

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static void CreateReadCallback(int clientFd, nint data, int bytesRead, nint userData)
        {
            GCHandle gcHandle = GCHandle.FromIntPtr(userData);
            try
            {
                TaskCompletionSource<int> tcs = (TaskCompletionSource<int>)gcHandle.Target!;
                tcs.TrySetResult(bytesRead);
            }
            finally
            {
                gcHandle.Free();
            }
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static void CreateWriteCallback(int clientFd, int bytesWritten, nint userData)
        {
            GCHandle gcHandle = GCHandle.FromIntPtr(userData);
            try
            {
                TaskCompletionSource tcs = (TaskCompletionSource)gcHandle.Target!;
                tcs.TrySetResult();
            }
            finally
            {
                gcHandle.Free();
            }
        }

        public async Task WriteAsync(ReadOnlyMemory<byte> data)
        {
            TaskCompletionSource tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
            using MemoryHandle memHandle = data.Pin();
            GCHandle gcHandle = GCHandle.Alloc(tcs);

            unsafe
            {
                int result = server_add_write(
                    handle,
                    socket_fd,
                    memHandle.Pointer,
                    data.Length,
                    &CreateWriteCallback,
                    GCHandle.ToIntPtr(gcHandle));

                if (result != 0)
                {
                    gcHandle.Free();
                    throw new InvalidOperationException("Failed to write data");
                }
            }

            await tcs.Task;
        }

        public async Task<int> ReadAsync(Memory<byte> buffer)
        {
            TaskCompletionSource<int> tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
            using MemoryHandle memHandle = buffer.Pin();
            GCHandle gcHandle = GCHandle.Alloc(tcs);

            unsafe
            {
                int result = server_add_read(
                    handle,
                    socket_fd,
                    memHandle.Pointer,
                    buffer.Length,
                    &CreateReadCallback,
                    GCHandle.ToIntPtr(gcHandle),
                    0);

                if (result != 0)
                {
                    gcHandle.Free();
                    throw new InvalidOperationException("Failed to read data");
                }
            }

            return await tcs.Task;
        }

        public void Dispose()
        {
            Close();
            GC.SuppressFinalize(this);
        }

        public void Close()
        {
            server_close_fd(socket_fd);
        }
    }
}