namespace SengokuDispatcher.API;

/// <summary>Owns a library worker and its dependency scope for the host lifetime.</summary>
public sealed class HostedServiceDriver<TWorker>(IServiceScopeFactory scopes) : BackgroundService, IAsyncDisposable
    where TWorker : class, IHostedService
{
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private readonly CancellationTokenSource _stopRequested = new();
    private AsyncServiceScope? _scope;
    private TWorker? _worker;
    private CancellationTokenSource? _workerCancellation;
    private bool _startRequested;
    private bool _stopped;
    private bool _disposed;

    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        await _lifecycle.WaitAsync(cancellationToken);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _stopRequested.Token.ThrowIfCancellationRequested();
            if (_startRequested) throw new InvalidOperationException("The worker has already been started.");
            _startRequested = true;
            _workerCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stopRequested.Token);
            _scope = scopes.CreateAsyncScope();
            _worker = _scope.Value.ServiceProvider.GetRequiredService<TWorker>();
            // .NET 10 schedules all of ExecuteAsync in the background. Complete owned-worker
            // startup here, and recheck cancellation after potentially slow dependency resolution.
            _workerCancellation.Token.ThrowIfCancellationRequested();
            await _worker.StartAsync(_workerCancellation.Token);
            _workerCancellation.Token.ThrowIfCancellationRequested();
            await base.StartAsync(_workerCancellation.Token);
        }
        finally { _lifecycle.Release(); }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (_worker is BackgroundService background && background.ExecuteTask != null)
        {
            // Propagate worker failures to the host's BackgroundServiceExceptionBehavior.
            await background.ExecuteTask;
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        // Signal startup before waiting for it, so a worker waiting on cancellation can finish.
        RequestStop();
        await _lifecycle.WaitAsync(cancellationToken);
        try
        {
            if (_stopped || _disposed) return;
            _stopped = true;
            try
            {
                if (_worker != null) await _worker.StopAsync(cancellationToken);
            }
            finally { await base.StopAsync(cancellationToken); }
        }
        finally { _lifecycle.Release(); }
    }

    public override void Dispose()
    {
        RequestStop();
        base.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        RequestStop();
        await _lifecycle.WaitAsync();
        try
        {
            if (_disposed) return;
            _disposed = true;
            try
            {
                base.Dispose();
                if (_scope.HasValue) await _scope.Value.DisposeAsync();
            }
            finally
            {
                _scope = null;
                _workerCancellation?.Dispose();
                _stopRequested.Dispose();
            }
        }
        finally { _lifecycle.Release(); }
    }

    private void RequestStop()
    {
        try { _stopRequested.Cancel(); }
        // Stop/dispose may race or be repeated after the owned scope has been disposed.
        catch (ObjectDisposedException) { }
    }
}
