#if WINDOWS
using System.Diagnostics.Eventing.Reader;
#endif

namespace PhoneBox.Agent;

/// <summary>
/// Fork patch: how long the computer has been on, counted from the last time it was switched on. Windows' own counter
/// (GetTickCount64) counts from the last full start: with Fast Startup on, "Shut down" hibernates the kernel, so the
/// counter goes on through the nights the computer was off and the panel said "7 d" for a PC started this morning.
/// Windows writes an event at every start (Kernel-Boot 27: full, Fast Startup or from hibernation); the time is counted
/// from the newest one. Sleep writes none, so the time goes on through it.
/// </summary>
internal static class PowerOnTime
{
    /// <summary>The tick count at which the computer was switched on; 0 (the last full start) when the event's time can't
    /// be right: none found, in the future, or before the last full start (an old event, the newer ones being gone).</summary>
    internal static long StartTick(long tickMs, DateTime nowUtc, DateTime? switchedOnUtc)
    {
        if (switchedOnUtc is not { } on) return 0;
        var ago = (nowUtc - on).TotalMilliseconds;
        return ago < 0 || ago >= tickMs ? 0 : tickMs - (long)ago;
    }

#if WINDOWS
    private const string Query = "*[System[Provider[@Name='Microsoft-Windows-Kernel-Boot'] and (EventID=27)]]";
    // read again now and then: the agent lives through a hibernation, and at sign-in the event may not be written yet
    private const long RefreshMs = 60_000;
    private static long _startTick, _readAt;
    private static Task? _reading;

    /// <summary>Seconds since the computer was switched on. Called by the sampler alone, once a second.</summary>
    public static long UptimeSeconds()
    {
        var tick = Environment.TickCount64;
        if (_reading is null || (_reading.IsCompleted && tick - _readAt >= RefreshMs))
        {
            var first = _reading is null;
            _readAt = tick;
            _reading = Task.Run(Read);
            if (first) _reading.Wait(2000); // no wrong time in the first seconds; a slow event log doesn't hold the sampler
        }
        return Math.Max(0, Environment.TickCount64 - Interlocked.Read(ref _startTick)) / 1000;
    }

    private static void Read()
    {
        try
        {
            using var reader = new EventLogReader(new EventLogQuery("System", PathType.LogName, Query) { ReverseDirection = true });
            using var newest = reader.ReadEvent();
            Interlocked.Exchange(ref _startTick, StartTick(Environment.TickCount64, DateTime.UtcNow, newest?.TimeCreated?.ToUniversalTime()));
        }
        catch (Exception) { /* the event log can't be read: the last good start stays, or Windows' own counter */ }
    }
#endif
}
