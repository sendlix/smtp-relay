using Sendlix.Smtp.Relay.Uring;
using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO.Pipelines;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Tasks.Sources;
namespace Sendlix.Smtp.Relay.Uring;
/// <summary>
/// PipeWriter über <see cref="UringClient"/>. WriteAsync übergibt den Speicher des Aufrufers direkt an
/// den Client (keine Kopie). Im eingeschwungenen Zustand allokiert der Writer selbst nichts.
/// </summary>
public partial class UringPipeWriter : PipeWriter, IValueTaskSource<FlushResult>
{
    // Bis zu dieser Größe ist Anhängen an bereits gepufferte Daten billiger als ein zweiter I/O-Auftrag
    private const int CopyThreshold = 512;

    private static readonly Action<object?, CancellationToken> s_onCanceled =
        static (state, token) => ((UringPipeWriter)state!).OnCanceled(token);

    private readonly UringClient _client;
    private readonly int _minimumBufferSize;
    private readonly Action _onWriteCompleted;
    private readonly object _sync = new();
    private readonly Queue<Chunk> _queue = new();

    private byte[]? _buffer;    // aktueller Puffer für GetMemory/Advance
    private int _length;
    private int _committed;     // so viele Einträge vorne in der Queue sind geflusht und dürfen raus
    private long _unflushedBytes;

    private bool _isCanceled;
    private bool _isCompleted;
    private bool _isCompleting;
    private ExceptionDispatchInfo? _pendingException;

    // Sende-Schleife: höchstens ein client.WriteAsync gleichzeitig
    private bool _isWriting;
    private Task? _writeTask;
    private Chunk _inFlight;

    // Wartender Flush-Aufrufer (ersetzt TaskCompletionSource, Task.WhenAny und ContinueWith)
    private ManualResetValueTaskSourceCore<FlushResult> _waiter = new() { RunContinuationsAsynchronously = true };
    private bool _isWaiting;
    private bool _waiterBorrowsMemory; // Speicher des Aufrufers: Das Warten darf nicht vorzeitig enden
    private CancellationToken _waitToken;
    private CancellationTokenRegistration _registration;

    public UringPipeWriter(UringClient client, int minimumBufferSize = 4096)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(minimumBufferSize);
        _minimumBufferSize = minimumBufferSize;
        _onWriteCompleted = OnWriteCompleted;
    }

    public override bool CanGetUnflushedBytes => true;

    public override long UnflushedBytes
    {
        get
        {
            lock (_sync)
            {
                return _unflushedBytes;
            }
        }
    }

    public override Memory<byte> GetMemory(int sizeHint = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(sizeHint);

        lock (_sync)
        {
            ThrowIfCompletedLocked();
            int required = Math.Max(sizeHint, 1);

            // Freien Platz weiterverwenden, damit kleine Schreibvorgänge gebündelt werden
            if (_buffer is null || _buffer.Length - _length < required)
            {
                QueueBufferLocked();
                ReturnBufferLocked(); // nur noch relevant, wenn der Puffer leer und zu klein war
                _buffer = PinnedBufferPool.Rent(Math.Max(_minimumBufferSize, required));
            }

            return _buffer.AsMemory(_length);
        }
    }

    public override Span<byte> GetSpan(int sizeHint = 0) => GetMemory(sizeHint).Span;

    public override void Advance(int bytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(bytes);

        lock (_sync)
        {
            ThrowIfCompletedLocked();

            if (bytes == 0)
            {
                return;
            }

            if (_buffer is null || bytes > _buffer.Length - _length)
            {
                throw new InvalidOperationException(
                    "Cannot advance past the end of the buffer, which was allocated by GetMemory or GetSpan.");
            }

            _length += bytes;
            _unflushedBytes += bytes;
        }
    }

    /// <summary>
    /// Zero Copy: <paramref name="source"/> geht direkt an client.WriteAsync. Der Speicher muss gültig
    /// bleiben, bis der ValueTask abgeschlossen ist. Deshalb wirken CancellationToken und
    /// CancelPendingFlush bei direkten Writes nicht mitten im laufenden I/O.
    /// </summary>
    public override ValueTask<FlushResult> WriteAsync(
        ReadOnlyMemory<byte> source,
        CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return ValueTask.FromCanceled<FlushResult>(cancellationToken);
        }

        ValueTask<FlushResult> pending = default;
        bool copy;
        bool startWriting = false;

        lock (_sync)
        {
            ThrowIfNotReadyLocked();

            bool coalesce = _length > 0 &&
                            source.Length <= CopyThreshold &&
                            source.Length <= _buffer!.Length - _length;

            // Steht ein Abbruch an, wird nicht gewartet: Dann darf source nicht festgehalten werden
            copy = source.IsEmpty || coalesce || _isCanceled;

            if (copy)
            {
                if (!source.IsEmpty)
                {
                    this.Write(source.Span);
                }
            }
            else
            {
                QueueBufferLocked(); // Gepuffertes zuerst, damit die Reihenfolge stimmt
                _queue.Enqueue(new Chunk(source, Pooled: null));
                _unflushedBytes += source.Length;
                _committed = _queue.Count;

                pending = BeginWaitLocked(borrowsMemory: true, CancellationToken.None);
                startWriting = !_isWriting;
                _isWriting = true;
            }
        }

        if (copy)
        {
            return FlushAsync(cancellationToken);
        }

        if (startWriting)
        {
            WriteQueued();
        }

        return pending;
    }

    public override ValueTask<FlushResult> FlushAsync(CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return ValueTask.FromCanceled<FlushResult>(cancellationToken);
        }

        ValueTask<FlushResult> pending;
        bool startWriting;

        lock (_sync)
        {
            ThrowIfNotReadyLocked();

            if (_isCanceled)
            {
                _isCanceled = false;
                return new ValueTask<FlushResult>(new FlushResult(isCanceled: true, isCompleted: false));
            }

            QueueBufferLocked();
            _committed = _queue.Count;

            if (_committed == 0 && !_isWriting)
            {
                return default; // nichts zu tun: IsCanceled = false, IsCompleted = false
            }

            pending = BeginWaitLocked(borrowsMemory: false, cancellationToken);
            startWriting = !_isWriting;
            _isWriting = true;
        }

        if (startWriting)
        {
            WriteQueued();
        }

        return pending;
    }

    public override void CancelPendingFlush()
    {
        lock (_sync)
        {
            if (_isCompleted || _isCompleting)
            {
                return;
            }

            if (_isWaiting && !_waiterBorrowsMemory)
            {
                _isWaiting = false;
                _waiter.SetResult(new FlushResult(isCanceled: true, isCompleted: false));
            }
            else
            {
                _isCanceled = true;
            }
        }
    }

    public override void Complete(Exception? exception = null)
    {
        lock (_sync)
        {
            if (_isCompleted)
            {
                return;
            }

            _isCompleted = true;

            DropQueuedLocked();
            ReturnBufferLocked();
            _unflushedBytes = 0;

            // Solange der Kernel Speicher des Aufrufers liest, endet dessen WriteAsync erst in WriteQueued
            if (_isWaiting && !_inFlight.IsBorrowed)
            {
                _isWaiting = false;
                _waiter.SetResult(new FlushResult(isCanceled: false, isCompleted: true));
            }
        }
    }

    public override async ValueTask CompleteAsync(Exception? exception = null)
    {
        if (exception is not null)
        {
            Complete(exception);
            return;
        }

        lock (_sync)
        {
            if (_isCompleted)
            {
                return;
            }

            ThrowIfFlushingLocked();
            _isCompleting = true; // CancelPendingFlush darf das abschließende Senden nicht abbrechen
            _isCanceled = false;
        }

        try
        {
            await FlushAsync().ConfigureAwait(false);
            Complete();
        }
        catch (Exception ex)
        {
            Complete(ex);
            throw;
        }
    }

    FlushResult IValueTaskSource<FlushResult>.GetResult(short token)
    {
        if (_waiter.GetStatus(token) != ValueTaskSourceStatus.Pending)
        {
            // Außerhalb des Locks: Dispose wartet auf einen laufenden Callback, und der nimmt den Lock
            _registration.Dispose();
            _registration = default;
        }

        return _waiter.GetResult(token);
    }

    ValueTaskSourceStatus IValueTaskSource<FlushResult>.GetStatus(short token) => _waiter.GetStatus(token);

    void IValueTaskSource<FlushResult>.OnCompleted(
        Action<object?> continuation,
        object? state,
        short token,
        ValueTaskSourceOnCompletedFlags flags) => _waiter.OnCompleted(continuation, state, token, flags);

    // Sendet alle geflushten Einträge nacheinander. client.WriteAsync läuft außerhalb des Locks.
    private void WriteQueued()
    {
        while (true)
        {
            Chunk chunk;
            lock (_sync)
            {
                if (_committed == 0)
                {
                    _isWriting = false;
                    CompleteDrainedLocked();
                    return;
                }

                _committed--;
                chunk = _inFlight = _queue.Dequeue();
            }

            Task task;
            try
            {
                task = _client.WriteAsync(chunk.Data);
            }
            catch (Exception ex)
            {
                task = Task.FromException(ex);
            }

            _writeTask = task;

            if (!task.IsCompleted)
            {
                task.ConfigureAwait(false).GetAwaiter().UnsafeOnCompleted(_onWriteCompleted);
                return;
            }

            FinishWrite();
        }
    }

    private void OnWriteCompleted()
    {
        FinishWrite();
        WriteQueued();
    }

    private void FinishWrite()
    {
        Exception? error = null;
        try
        {
            _writeTask!.GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            error = ex;
        }

        lock (_sync)
        {
            Chunk chunk = _inFlight;
            _inFlight = default;
            _writeTask = null;

            if (chunk.Pooled is not null)
            {
                PinnedBufferPool.Return(chunk.Pooled);
            }

            if (_isCompleted)
            {
                return;
            }

            _unflushedBytes -= chunk.Data.Length;

            if (error is null)
            {
                return;
            }

            DropQueuedLocked(); // Nach einem Fehler nichts hinterhersenden: Der Datenstrom hätte eine Lücke

            if (_isWaiting)
            {
                _isWaiting = false;
                _waiter.SetException(error);
            }
            else
            {
                _pendingException = ExceptionDispatchInfo.Capture(error);
            }
        }
    }

    private void CompleteDrainedLocked()
    {
        if (!_isWaiting)
        {
            return;
        }

        _isWaiting = false;
        bool canceled = _isCanceled; // nur bei direkten Writes möglich, siehe CancelPendingFlush
        _isCanceled = false;
        _waiter.SetResult(new FlushResult(canceled, _isCompleted));
    }

    private void OnCanceled(CancellationToken token)
    {
        lock (_sync)
        {
            // Veraltete Registrierungen eines früheren Aufrufs ignorieren
            if (!_isWaiting || _waiterBorrowsMemory || _waitToken != token)
            {
                return;
            }

            _isWaiting = false;
            _waiter.SetException(new OperationCanceledException(token));
        }
    }

    private ValueTask<FlushResult> BeginWaitLocked(bool borrowsMemory, CancellationToken cancellationToken)
    {
        _waiter.Reset();
        _isWaiting = true;
        _waiterBorrowsMemory = borrowsMemory;
        _waitToken = cancellationToken;
        var pending = new ValueTask<FlushResult>(this, _waiter.Version);
        _registration = cancellationToken.CanBeCanceled
            ? cancellationToken.UnsafeRegister(s_onCanceled, this)
            : default;
        return pending;
    }

    private void QueueBufferLocked()
    {
        if (_length == 0)
        {
            return;
        }

        _queue.Enqueue(new Chunk(_buffer.AsMemory(0, _length), _buffer));
        _buffer = null;
        _length = 0;
    }

    private void ReturnBufferLocked()
    {
        if (_buffer is null)
        {
            return;
        }

        PinnedBufferPool.Return(_buffer);
        _buffer = null;
        _length = 0;
    }

    private void DropQueuedLocked()
    {
        while (_queue.TryDequeue(out Chunk chunk))
        {
            _unflushedBytes -= chunk.Data.Length;
            if (chunk.Pooled is not null)
            {
                PinnedBufferPool.Return(chunk.Pooled);
            }
        }

        _committed = 0;
    }

    private void ThrowIfCompletedLocked()
    {
        if (_isCompleted)
        {
            throw new InvalidOperationException("Writing is not allowed after writer was completed.");
        }
    }

    private void ThrowIfFlushingLocked()
    {
        if (_isWaiting)
        {
            throw new InvalidOperationException("A FlushAsync operation is already in progress.");
        }
    }

    private void ThrowIfNotReadyLocked()
    {
        ThrowIfCompletedLocked();
        ThrowIfFlushingLocked();

        if (_pendingException is { } exception)
        {
            _pendingException = null;
            exception.Throw();
        }
    }

    // Pooled ist null, wenn Data dem Aufrufer von WriteAsync gehört
    private readonly record struct Chunk(ReadOnlyMemory<byte> Data, byte[]? Pooled)
    {
        public bool IsBorrowed => Pooled is null && !Data.IsEmpty;
    }
}