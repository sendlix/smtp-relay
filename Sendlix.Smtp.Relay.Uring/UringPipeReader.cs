using Sendlix.Smtp.Relay.Uring;
using System;
using System.Buffers;
using System.IO.Pipelines;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Tasks.Sources;
namespace Sendlix.Smtp.Relay.Uring;
/// <summary>
/// PipeReader über <see cref="UringClient"/>. Der Kernel schreibt direkt in die Segmente, die der
/// Aufrufer als ReadOnlySequence bekommt (keine Kopie). Im eingeschwungenen Zustand allokiert der
/// Reader selbst nichts: Segmente, Puffer und das Warte-Objekt werden wiederverwendet.
/// </summary>
public sealed class UringPipeReader : PipeReader, IValueTaskSource<ReadResult>
{
    private const int MaxFreeSegments = 16;

    private static readonly Action<object?, CancellationToken> s_onCanceled =
        static (state, token) => ((UringPipeReader)state!).OnCanceled(token);

    private readonly UringClient _client;
    private readonly int _minimumBufferSize;
    private readonly int _minimumReadThreshold;
    private readonly Action _onReadCompleted; // einmal angelegt, für jedes I/O wiederverwendet
    private readonly object _sync = new();

    private BufferSegment? _head;
    private BufferSegment? _tail;
    private int _headIndex;

    private BufferSegment? _freeSegments;
    private int _freeSegmentCount;

    private long _totalBytesRead;
    private long _examinedOffset;
    private long _deliveredEndOffset;

    private bool _isEof;
    private bool _isCanceled;
    private bool _isCompleted;
    private ExceptionDispatchInfo? _pendingException;

    // Laufendes client.ReadAsync: Solange _ioSegment gesetzt ist, gehört dessen Puffer dem Kernel
    private BufferSegment? _ioSegment;
    private int _ioLength;
    private Task<int>? _ioTask;

    // Wartender ReadAsync-Aufrufer (ersetzt TaskCompletionSource, Task.WhenAny und ContinueWith)
    private ManualResetValueTaskSourceCore<ReadResult> _waiter = new() { RunContinuationsAsynchronously = true };
    private bool _isWaiting;
    private CancellationToken _waitToken;
    private CancellationTokenRegistration _registration;

    public UringPipeReader(UringClient client, int minimumBufferSize = 4096)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(minimumBufferSize);
        _minimumBufferSize = minimumBufferSize;
        _minimumReadThreshold = Math.Min(1024, minimumBufferSize);
        _onReadCompleted = OnReadCompleted;
    }

    public override void AdvanceTo(SequencePosition consumed) => AdvanceTo(consumed, consumed);

    public override void AdvanceTo(SequencePosition consumed, SequencePosition examined)
    {
        lock (_sync)
        {
            if (_isCompleted)
            {
                return;
            }

            // Positionen eines leeren Ergebnisses (EOF oder Abbruch ohne Daten): nichts zu tun
            if (IsEmptyPosition(consumed) && IsEmptyPosition(examined))
            {
                return;
            }

            if (_head is null)
            {
                throw new InvalidOperationException("Cannot advance to a non-empty position on an empty buffer.");
            }

            if (consumed.GetObject() is not BufferSegment consumedSegment ||
                examined.GetObject() is not BufferSegment examinedSegment)
            {
                throw new InvalidOperationException("Invalid SequencePosition for this PipeReader.");
            }

            int consumedIndex = consumed.GetInteger();
            int examinedIndex = examined.GetInteger();

            if ((uint)consumedIndex > (uint)consumedSegment.End)
            {
                throw new ArgumentOutOfRangeException(nameof(consumed));
            }

            if ((uint)examinedIndex > (uint)examinedSegment.End)
            {
                throw new ArgumentOutOfRangeException(nameof(examined));
            }

            long consumedOffset = consumedSegment.RunningIndex + consumedIndex;
            long examinedOffset = examinedSegment.RunningIndex + examinedIndex;

            if (consumedOffset < _head.RunningIndex + _headIndex)
            {
                throw new InvalidOperationException("Cannot move consumed position backwards.");
            }

            if (consumedOffset > examinedOffset)
            {
                throw new ArgumentOutOfRangeException(nameof(consumed), "consumed cannot be after examined.");
            }

            if (examinedOffset > _deliveredEndOffset)
            {
                throw new InvalidOperationException("Cannot advance past the last returned buffer.");
            }

            _examinedOffset = examinedOffset;

            // Normalisieren, falls consumed exakt am Ende eines nicht-letzten Segments steht
            while (consumedSegment != _tail &&
                   consumedIndex == consumedSegment.End &&
                   consumedSegment.NextSegment is { } next)
            {
                consumedSegment = next;
                consumedIndex = 0;
            }

            // Vollständig konsumierte Segmente zurückgeben
            while (_head is not null && _head != consumedSegment)
            {
                BufferSegment done = _head;
                _head = done.NextSegment;
                Recycle(done);
            }

            if (consumedSegment == _tail && consumedIndex == _tail.End && _tail != _ioSegment)
            {
                Recycle(_tail);
                _head = null;
                _tail = null;
                _headIndex = 0;
                return;
            }

            _head = consumedSegment;
            _headIndex = consumedIndex;
        }
    }

    public override void CancelPendingRead()
    {
        lock (_sync)
        {
            if (_isCompleted)
            {
                return;
            }

            if (_isWaiting)
            {
                _isWaiting = false;
                _waiter.SetResult(CreateReadResultLocked(isCanceled: true));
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

            // Den Puffer, in den der Kernel gerade schreibt, gibt erst OnReadCompleted zurück
            for (BufferSegment? segment = _head; segment is not null;)
            {
                BufferSegment? next = segment.NextSegment;
                if (segment != _ioSegment)
                {
                    Recycle(segment);
                }

                segment = next;
            }

            _head = null;
            _tail = null;
            _headIndex = 0;

            if (_isWaiting)
            {
                _isWaiting = false;
                _waiter.SetResult(new ReadResult(ReadOnlySequence<byte>.Empty, isCanceled: false, isCompleted: true));
            }
        }
    }

    public override bool TryRead(out ReadResult result)
    {
        lock (_sync)
        {
            ThrowIfCompletedLocked();
            return TryReadLocked(out result);
        }
    }

    public override ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return ValueTask.FromCanceled<ReadResult>(cancellationToken);
        }

        ValueTask<ReadResult> pending;
        Memory<byte> destination;

        lock (_sync)
        {
            ThrowIfCompletedLocked();

            if (_isWaiting)
            {
                throw new InvalidOperationException("A ReadAsync operation is already in progress.");
            }

            if (TryReadLocked(out ReadResult result))
            {
                return new ValueTask<ReadResult>(result);
            }

            pending = BeginWaitLocked(cancellationToken);

            // Nach einem abgebrochenen ReadAsync läuft das I/O evtl. noch: dessen Ergebnis abwarten
            if (_ioSegment is not null)
            {
                return pending;
            }

            destination = PrepareReadLocked();
        }

        StartRead(destination);
        return pending;
    }

    ReadResult IValueTaskSource<ReadResult>.GetResult(short token)
    {
        if (_waiter.GetStatus(token) != ValueTaskSourceStatus.Pending)
        {
            // Außerhalb des Locks: Dispose wartet auf einen laufenden Callback, und der nimmt den Lock
            _registration.Dispose();
            _registration = default;
        }

        return _waiter.GetResult(token);
    }

    ValueTaskSourceStatus IValueTaskSource<ReadResult>.GetStatus(short token) => _waiter.GetStatus(token);

    void IValueTaskSource<ReadResult>.OnCompleted(
        Action<object?> continuation,
        object? state,
        short token,
        ValueTaskSourceOnCompletedFlags flags) => _waiter.OnCompleted(continuation, state, token, flags);

    // Außerhalb des Locks: Der Lock des Readers darf nicht mit Locks im UringClient verschachtelt werden
    private void StartRead(Memory<byte> destination)
    {
        Task<int> task;
        try
        {
            task = _client.ReadAsync(destination);
        }
        catch (Exception ex)
        {
            task = Task.FromException<int>(ex);
        }

        _ioTask = task;

        if (task.IsCompleted)
        {
            OnReadCompleted();
        }
        else
        {
            task.ConfigureAwait(false).GetAwaiter().UnsafeOnCompleted(_onReadCompleted);
        }
    }

    // Läuft genau einmal pro I/O, auch wenn der wartende ReadAsync vorher abgebrochen wurde
    private void OnReadCompleted()
    {
        int bytesRead = 0;
        Exception? error = null;

        try
        {
            bytesRead = _ioTask!.GetAwaiter().GetResult();
            if ((uint)bytesRead > (uint)_ioLength)
            {
                throw new InvalidOperationException($"client.ReadAsync returned invalid byte count: {bytesRead}.");
            }
        }
        catch (Exception ex)
        {
            error = ex;
        }

        lock (_sync)
        {
            BufferSegment segment = _ioSegment!;
            _ioSegment = null;
            _ioTask = null;

            if (_isCompleted)
            {
                Recycle(segment);
                return;
            }

            if (error is null && bytesRead > 0)
            {
                AppendLocked(segment, bytesRead);
            }
            else
            {
                _isEof |= error is null;
                ReleaseUnusedLocked(segment);
            }

            if (_isWaiting)
            {
                _isWaiting = false;
                if (error is null)
                {
                    _waiter.SetResult(CreateReadResultLocked(isCanceled: false));
                }
                else
                {
                    _waiter.SetException(error);
                }
            }
            else if (error is not null)
            {
                _pendingException = ExceptionDispatchInfo.Capture(error);
            }
        }
    }

    private void OnCanceled(CancellationToken token)
    {
        lock (_sync)
        {
            // Veraltete Registrierungen eines früheren Aufrufs ignorieren
            if (!_isWaiting || _waitToken != token)
            {
                return;
            }

            _isWaiting = false;
            _waiter.SetException(new OperationCanceledException(token));
        }
    }

    private ValueTask<ReadResult> BeginWaitLocked(CancellationToken cancellationToken)
    {
        _waiter.Reset();
        _isWaiting = true;
        _waitToken = cancellationToken;
        var pending = new ValueTask<ReadResult>(this, _waiter.Version);
        _registration = cancellationToken.CanBeCanceled
            ? cancellationToken.UnsafeRegister(s_onCanceled, this)
            : default;
        return pending;
    }

    private bool TryReadLocked(out ReadResult result)
    {
        if (_pendingException is { } exception)
        {
            _pendingException = null;
            exception.Throw();
        }

        if (_isCanceled)
        {
            _isCanceled = false;
            result = CreateReadResultLocked(isCanceled: true);
            return true;
        }

        if (_totalBytesRead > _examinedOffset || _isEof)
        {
            result = CreateReadResultLocked(isCanceled: false);
            return true;
        }

        result = default;
        return false;
    }

    private Memory<byte> PrepareReadLocked()
    {
        BufferSegment? segment = _tail;
        if (segment is null || segment.Array.Length - segment.End < _minimumReadThreshold)
        {
            segment = RentSegment();
        }

        _ioSegment = segment;
        Memory<byte> destination = segment.Array.AsMemory(segment.End);
        _ioLength = destination.Length;
        return destination;
    }

    private void AppendLocked(BufferSegment segment, int bytesRead)
    {
        if (segment == _tail)
        {
            segment.Commit(bytesRead);
        }
        else
        {
            segment.SetRunningIndex(_totalBytesRead);
            segment.Commit(bytesRead);

            if (_tail is null)
            {
                _head = segment;
                _headIndex = 0;
            }
            else
            {
                _tail.SetNext(segment);
            }

            _tail = segment;
        }

        _totalBytesRead += bytesRead;
    }

    private void ReleaseUnusedLocked(BufferSegment segment)
    {
        if (segment != _tail)
        {
            Recycle(segment); // frischer, nie verketteter Puffer
        }
        else if (_head == _tail && _headIndex == _tail.End)
        {
            Recycle(segment);
            _head = null;
            _tail = null;
            _headIndex = 0;
        }
    }

    private BufferSegment RentSegment()
    {
        BufferSegment segment;
        if (_freeSegments is { } free)
        {
            segment = free;
            _freeSegments = free.NextFree;
            _freeSegmentCount--;
        }
        else
        {
            segment = new BufferSegment();
        }

        segment.Attach(PinnedBufferPool.Rent(_minimumBufferSize));
        return segment;
    }

    private void Recycle(BufferSegment segment)
    {
        PinnedBufferPool.Return(segment.Detach());
        if (_freeSegmentCount < MaxFreeSegments)
        {
            segment.NextFree = _freeSegments;
            _freeSegments = segment;
            _freeSegmentCount++;
        }
    }

    private ReadResult CreateReadResultLocked(bool isCanceled)
    {
        ReadOnlySequence<byte> buffer = _head is null || (_head == _tail && _headIndex == _tail!.End)
            ? ReadOnlySequence<byte>.Empty
            : new ReadOnlySequence<byte>(_head, _headIndex, _tail!, _tail!.End);

        _deliveredEndOffset = _totalBytesRead;
        return new ReadResult(buffer, isCanceled, _isEof);
    }

    private void ThrowIfCompletedLocked()
    {
        if (_isCompleted)
        {
            throw new InvalidOperationException("Reading is not allowed after reader was completed.");
        }
    }

    private static bool IsEmptyPosition(SequencePosition position) =>
        position.GetObject() is null or byte[] { Length: 0 };

    private sealed class BufferSegment : ReadOnlySequenceSegment<byte>
    {
        public byte[] Array { get; private set; } = [];
        public int End { get; private set; }
        public BufferSegment? NextFree { get; set; }
        public BufferSegment? NextSegment => (BufferSegment?)Next;

        public void Attach(byte[] array)
        {
            Array = array;
            NextFree = null;
        }

        public void SetRunningIndex(long runningIndex) => RunningIndex = runningIndex;

        public void SetNext(BufferSegment next) => Next = next;

        public void Commit(int count)
        {
            End += count;
            Memory = Array.AsMemory(0, End);
        }

        public byte[] Detach()
        {
            byte[] array = Array;
            Array = [];
            End = 0;
            Memory = default;
            Next = null;
            RunningIndex = 0;
            return array;
        }
    }
}