namespace EasyModels.Services;

/// <summary>
/// Keeps a model switch from cutting off answers that are still being written (PLAN step 13). Every request holds a
/// lease while it is forwarded; a switch first holds back new requests, then waits until the open leases are returned.
/// </summary>
public sealed class ForwardGate
{
    readonly object _lock = new();
    int _open;
    bool _switching;
    TaskCompletionSource _changed = NewSignal();

    static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>A lease for one request, or null while a switch is waiting or running.</summary>
    public IDisposable? TryEnter()
    {
        lock (_lock) return _switching ? null : Open();
    }

    /// <summary>A lease for one request; waits for a running switch to finish.</summary>
    public async Task<IDisposable> EnterAsync(CancellationToken ct)
    {
        while (true)
        {
            Task wait;
            lock (_lock)
            {
                if (!_switching) return Open();
                wait = _changed.Task;
            }
            await wait.WaitAsync(ct);
        }
    }

    /// <summary>Holds back new requests and waits for the open ones. Dispose the result when the switch is over.</summary>
    public async Task<Switch> BeginSwitchAsync(CancellationToken ct)
    {
        lock (_lock)
        {
            if (_switching) throw new InvalidOperationException("A model switch is already running.");
            _switching = true;
        }
        var sw = new Switch(this);
        try
        {
            while (true)
            {
                Task wait;
                lock (_lock)
                {
                    if (_open == 0) return sw;
                    wait = _changed.Task;
                }
                await wait.WaitAsync(ct);
            }
        }
        catch
        {
            sw.Dispose();
            throw;
        }
    }

    Lease Open() // call inside the lock
    {
        _open++;
        return new Lease(this);
    }

    void Change(Action change)
    {
        TaskCompletionSource signal;
        lock (_lock)
        {
            change();
            signal = _changed;
            _changed = NewSignal();
        }
        signal.TrySetResult();
    }

    sealed class Lease(ForwardGate gate) : IDisposable
    {
        int _done;
        public void Dispose() { if (Interlocked.Exchange(ref _done, 1) == 0) gate.Change(() => gate._open--); }
    }

    public sealed class Switch(ForwardGate gate) : IDisposable
    {
        int _done;

        /// <summary>A lease for the request that caused the switch, taken before others are let in.</summary>
        public IDisposable Enter() { lock (gate._lock) return gate.Open(); }

        public void Dispose() { if (Interlocked.Exchange(ref _done, 1) == 0) gate.Change(() => gate._switching = false); }
    }
}
