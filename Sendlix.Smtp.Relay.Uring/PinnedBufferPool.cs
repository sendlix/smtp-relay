

using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Numerics;
namespace Sendlix.Smtp.Relay.Uring;
/// <summary>
/// Wiederverwendbare Puffer auf dem Pinned Object Heap (POH). Der GC verschiebt sie nie,
/// das Pinning für io_uring fragmentiert deshalb den Heap nicht.
/// </summary>
internal static class PinnedBufferPool
{
    private const int MinSize = 4096;
    private const int MaxSize = 64 * 1024;
    private const int MaxRetainedBytesPerSize = 8 * 1024 * 1024;

    // 4, 8, 16, 32 und 64 KiB
    private static readonly ConcurrentQueue<byte[]>[] s_queues = [new(), new(), new(), new(), new()];

    public static byte[] Rent(int minimumSize)
    {
        if (minimumSize > MaxSize)
        {
            // Selten (sehr große sizeHints): nicht gepinnt, der UringClient pinnt selbst
            return ArrayPool<byte>.Shared.Rent(minimumSize);
        }

        int size = (int)BitOperations.RoundUpToPowerOf2((uint)Math.Max(minimumSize, MinSize));
        return s_queues[IndexOf(size)].TryDequeue(out byte[]? buffer)
            ? buffer
            : GC.AllocateUninitializedArray<byte>(size, pinned: true);
    }

    public static void Return(byte[] buffer)
    {
        if (buffer.Length > MaxSize)
        {
            ArrayPool<byte>.Shared.Return(buffer);
            return;
        }

        ConcurrentQueue<byte[]> queue = s_queues[IndexOf(buffer.Length)];
        if (queue.Count < MaxRetainedBytesPerSize / buffer.Length)
        {
            queue.Enqueue(buffer);
        }
    }

    private static int IndexOf(int size) => BitOperations.Log2((uint)size) - BitOperations.Log2(MinSize);
}
