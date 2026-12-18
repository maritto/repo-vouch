using System.Collections.Concurrent;

namespace RepoVouch.Infrastructure.Worker;

/// <summary>In-process registry of running checks, so an operator cancel can interrupt the review.</summary>
public sealed class RunningChecks
{
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _map = new(StringComparer.Ordinal);

    public Handle Register(string requestId)
    {
        var cts = new CancellationTokenSource();
        _map[requestId] = cts;
        return new Handle(this, requestId, cts);
    }

    public void Cancel(string requestId)
    {
        if (_map.TryGetValue(requestId, out var cts))
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    public sealed class Handle(RunningChecks owner, string id, CancellationTokenSource cts) : IDisposable
    {
        public CancellationToken Token => cts.Token;
        public bool IsCancellationRequested => cts.IsCancellationRequested;

        public void Dispose()
        {
            owner._map.TryRemove(new KeyValuePair<string, CancellationTokenSource>(id, cts));
            cts.Dispose();
        }
    }
}

/// <summary>Wakes idle worker loops when a request is queued.</summary>
public sealed class WorkerSignal
{
    private TaskCompletionSource _tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public void Notify() => Interlocked.Exchange(ref _tcs, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();

    public async Task WaitAsync(TimeSpan timeout, CancellationToken ct)
    {
        var signal = Volatile.Read(ref _tcs).Task;
        await Task.WhenAny(signal, Task.Delay(timeout, ct)).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
    }
}
