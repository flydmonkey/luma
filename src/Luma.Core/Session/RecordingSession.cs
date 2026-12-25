namespace Luma.Core.Session;

public sealed class RecordingSession
{
    private readonly IRecordingEngine _engine;
    private readonly object _gate = new();
    private readonly SemaphoreSlim _operation = new(1, 1);
    private SessionPhase _phase = SessionPhase.Idle;
    private bool _awaitingIdle;

    public RecordingSession(IRecordingEngine engine)
    {
        _engine = engine;
    }

    public SessionPhase Phase
    {
        get
        {
            lock (_gate)
            {
                ReconcileStop();
                return _phase;
            }
        }
    }

    public async Task StartAsync(RecordingRequest request, CancellationToken token = default)
    {
        await _operation.WaitAsync(token).ConfigureAwait(false);
        try
        {
            lock (_gate)
            {
                ReconcileStop();
                if (_phase != SessionPhase.Idle)
                {
                    throw new InvalidOperationException(Localization.CoreText.T("session.busy"));
                }

                _phase = SessionPhase.Recording;
            }

            try
            {
                await _engine.StartAsync(request, token).ConfigureAwait(false);
            }
            catch
            {
                SetPhase(SessionPhase.Idle);
                throw;
            }
        }
        finally
        {
            _operation.Release();
        }
    }

    public async Task PauseAsync()
    {
        await _operation.WaitAsync().ConfigureAwait(false);
        try
        {
            RequirePhase(SessionPhase.Recording, Localization.CoreText.T("session.pause.idle"));
            await _engine.PauseAsync().ConfigureAwait(false);
            SetPhase(SessionPhase.Paused);
        }
        finally
        {
            _operation.Release();
        }
    }

    public async Task ResumeAsync()
    {
        await _operation.WaitAsync().ConfigureAwait(false);
        try
        {
            RequirePhase(SessionPhase.Paused, Localization.CoreText.T("session.resume.idle"));
            await _engine.ResumeAsync().ConfigureAwait(false);
            SetPhase(SessionPhase.Recording);
        }
        finally
        {
            _operation.Release();
        }
    }

    // Keep one stop operation alive through a slow native drain or file check.
    // Notify on the caller's synchronization context without cancelling the pipe read.
    public async Task<RecordingResult> StopWithNoticeAsync(TimeSpan delay, Action notify)
    {
        var stop = StopAsync();
        try
        {
            return await stop.WaitAsync(delay);
        }
        catch (TimeoutException)
        {
            if (!stop.IsCompleted) notify();
            return await stop;
        }
    }

    public async Task<RecordingResult> StopAsync()
    {
        await _operation.WaitAsync().ConfigureAwait(false);
        try
        {
            RequirePhase([SessionPhase.Recording, SessionPhase.Paused], Localization.CoreText.T("session.stop.idle"));
            SetPhase(SessionPhase.Processing);

            try
            {
                return await _engine.StopAsync().ConfigureAwait(false);
            }
            finally
            {
                lock (_gate)
                {
                    _phase = _engine.GetStatus().Phase;
                    _awaitingIdle = _phase == SessionPhase.Processing;
                }
            }
        }
        finally
        {
            _operation.Release();
        }
    }

    public EngineStatus GetStatus()
    {
        lock (_gate)
        {
            var status = _engine.GetStatus();
            ReconcileStop(status);
            if (_phase is SessionPhase.Recording or SessionPhase.Paused
                && status.Phase is SessionPhase.Recording or SessionPhase.Paused)
            {
                _phase = status.Phase;
            }
            return status;
        }
    }

    // Only a stop that has already returned can be reconciled this way. The
    // native host goes idle before file validation and remuxing have completed.
    private void ReconcileStop(EngineStatus? status = null)
    {
        if (_awaitingIdle && (status ?? _engine.GetStatus()).Phase == SessionPhase.Idle)
        {
            _awaitingIdle = false;
            _phase = SessionPhase.Idle;
        }
    }

    private void RequirePhase(SessionPhase expected, string message) => RequirePhase([expected], message);

    private void RequirePhase(SessionPhase[] expected, string message)
    {
        lock (_gate)
        {
            if (!expected.Contains(_phase))
            {
                throw new InvalidOperationException(message);
            }
        }
    }

    private void SetPhase(SessionPhase phase)
    {
        lock (_gate)
        {
            _phase = phase;
        }
    }
}
