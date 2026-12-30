namespace Server;

public sealed class TimerManager
{
    private long _nextId = 1;

    private readonly Dictionary<long, TimerBase> _timers = new();

#if NET6_0_OR_GREATER
    private readonly PriorityQueue<TimerBase, long> _queue = new();
#else
    private readonly MinPriorityQueue<TimerBase, long> _queue = new();
#endif

    public TimerHandle Schedule<T>(
        long delayMs,
        T state,
        Action<T> callback,
        bool paused = false)
    {
        long now = TimeUtil.NowMs();

        var timer = new Timer<T>
        {
            Id = _nextId++,
            DelayMs = delayMs,
            EndTime = now + delayMs,
            State = state,
            Callback = callback
        };

        _timers.Add(timer.Id, timer);

        if (paused)
        {
            timer.RemainingTime = delayMs;
            timer.Paused = true;
        }
        else
        {
            _queue.Enqueue(timer, timer.EndTime);
        }

        return new TimerHandle(timer.Id);
    }

    public void Tick(long deltaTime)
    {
        long now = TimeUtil.NowMs();

        while (_queue.TryPeek(out var timer, out long endTime))
        {
            if (endTime > now) break;

            _queue.Dequeue();

            if (endTime != timer.EndTime) continue;
            if (!_timers.TryGetValue(timer.Id, out var current)) continue;
            if (!ReferenceEquals(timer, current)) continue;
            if (timer.Paused || timer.Cancelled) continue;

            _timers.Remove(timer.Id);

            try
            {
                timer.Invoke();
            }
            catch (Exception ex)
            {
                Console.WriteLine(ex.ToString());
            }
        }
    }

    public bool CheckHandleValid(TimerHandle handle)
    {
        if (!_timers.TryGetValue(handle.Id, out var timer)) return false;
        if (timer.Cancelled) return false;

        return true;
    }

    public bool Pause(TimerHandle handle)
    {
        if (!_timers.TryGetValue(handle.Id, out var timer)) return false;
        if (timer.Paused) return false;

        timer.RemainingTime = timer.EndTime - TimeUtil.NowMs();
        timer.Paused = true;

        return true;
    }

    public bool Resume(TimerHandle handle)
    {
        if (!_timers.TryGetValue(handle.Id, out var timer)) return false;
        if (!timer.Paused) return false;

        timer.Paused = false;
        timer.EndTime = TimeUtil.NowMs() + timer.RemainingTime;

        _queue.Enqueue(timer, timer.EndTime);

        return true;
    }

    public bool Cancel(TimerHandle handle)
    {
        if (!_timers.TryGetValue(handle.Id, out var timer)) return false;

        timer.Cancelled = true;
        _timers.Remove(handle.Id);

        return true;
    }

    public void Clear()
    {
        foreach (var timer in _timers.Values)
        {
            timer.Cancelled = true;
        }

        _timers.Clear();
        _queue.Clear();
    }

    public long RemainingTime(TimerHandle handle)
    {
        if (!_timers.TryGetValue(handle.Id, out var timer)) return 0;
        if (timer.Paused) return timer.RemainingTime;

        return Math.Max(0, timer.EndTime - TimeUtil.NowMs());
    }

    //public bool ResetDelayMs(TimerHandle handle, long delayMs)
    //{
    //    if (delayMs == 0) return false;
    //    if (!_timers.TryGetValue(handle.Id, out var timer)) return false;

    //    if (timer.Paused)
    //    {
    //        timer.DelayMs += delayMs - timer.RemainingTime;
    //        timer.RemainingTime = delayMs;
    //    }
    //    else
    //    {
    //        var newEndTime = TimeUtil.NowMs() + delayMs;
    //        timer.DelayMs += newEndTime - timer.EndTime;
    //        timer.EndTime = newEndTime;
    //    }

    //    return true;
    //}

    /// <summary>
    /// pot 전용
    /// </summary>
    public bool ResetDelayMs(TimerHandle handle, long delayMs)
    {
        if (delayMs == 0) return false;
        if (!_timers.TryGetValue(handle.Id, out var timer)) return false;

        timer.EndTime += delayMs - timer.DelayMs;
        timer.DelayMs = delayMs;

        _queue.Enqueue(timer, timer.EndTime);

        return true;
    }
}
