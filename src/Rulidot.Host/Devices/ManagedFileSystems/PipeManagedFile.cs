using System.Buffers;
using System.IO.Pipelines;

namespace Rulidot.Devices;

/// <summary>
/// <see cref="ManagedFile.FromPipe"/>: an open file whose reads take what the application wrote to its Output and whose
/// writes go to its Input, whatever the offsets (as <see cref="ManagedDevice.FromPipe"/>'s files, without readiness).
/// </summary>
internal sealed class PipeManagedFile : ManagedFile
{
    private readonly Pipe _input;  // what the guest writes
    private readonly Pipe _output; // what the guest reads
    private readonly CancellationTokenSource _closed = new();
    // A pipe's reader and writer each take one call at a time
    private readonly SemaphoreSlim _reading = new(1, 1), _writing = new(1, 1);
    private readonly Task _serve;
    private volatile bool _ended;
    // The last write's flush, while the application has not read enough of the input (under _writing)
    private Task<FlushResult>? _inputFlush;

    public PipeManagedFile(Func<IDuplexPipe, CancellationToken, Task> serve, PipeOptions options)
    {
        _input = new Pipe(options);
        _output = new Pipe(options);
        var pipe = new DuplexPipe(_input.Reader, _output.Writer);
        _serve = Task.Run(() => serve(pipe, _closed.Token));
        _ = _serve.ContinueWith(static (t, s) => ((PipeManagedFile)s!).Ended(t), this, CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private void Ended(Task serve)
    {
        Exception? error = serve.Exception?.InnerException;
        if (error is OperationCanceledException && _closed.IsCancellationRequested) error = null;
        _ended = true;
        // What the application wrote stays readable, then the end of the file (or its error)
        _output.Writer.Complete(error);
        _input.Reader.Complete();
    }

    public override async ValueTask<int> ReadAsync(long offset, Memory<byte> buffer, CancellationToken cancellationToken)
    {
        if (buffer.IsEmpty) return 0;
        await _reading.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var reader = _output.Reader;
            while (true)
            {
                var result = await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
                var data = result.Buffer;
                if (data.IsEmpty)
                {
                    reader.AdvanceTo(data.End);
                    if (result.IsCompleted) return 0;
                    continue;
                }
                int n = (int)Math.Min(data.Length, buffer.Length);
                data.Slice(0, n).CopyTo(buffer.Span);
                reader.AdvanceTo(data.GetPosition(n));
                return n;
            }
        }
        finally
        {
            _reading.Release();
        }
    }

    public override async ValueTask<int> WriteAsync(long offset, ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
    {
        if (data.IsEmpty) return 0;
        await _writing.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_inputFlush is { } pending)
            {
                // The application has not read enough of the last write yet
                await pending.WaitAsync(cancellationToken).ConfigureAwait(false);
                _inputFlush = null;
                if (pending.Result.IsCompleted) throw new FileSystemException(LinuxErrno.EPIPE);
            }
            if (_ended) throw new FileSystemException(LinuxErrno.EPIPE);
            var writer = _input.Writer;
            writer.Write(data.Span);
            // Without the token: the bytes are taken whatever happens to the caller
            var flush = writer.FlushAsync(CancellationToken.None);
            if (flush.IsCompleted)
            {
                if (flush.Result.IsCompleted) throw new FileSystemException(LinuxErrno.EPIPE);
                return data.Length;
            }
            _inputFlush = flush.AsTask();
            return data.Length;
        }
        finally
        {
            _writing.Release();
        }
    }

    public override async ValueTask DisposeAsync()
    {
        // The end of the input after what the guest wrote, then the token
        _input.Writer.Complete();
        _output.Reader.Complete();
        _closed.Cancel();
        try
        {
            await _serve.ConfigureAwait(false);
        }
        catch
        {
            // The guest has gone: nobody reads the error
        }
    }

    private sealed class DuplexPipe(PipeReader input, PipeWriter output) : IDuplexPipe
    {
        public PipeReader Input => input;
        public PipeWriter Output => output;
    }
}
