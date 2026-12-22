namespace AutoPvpSeriesGrind.Core.LimitBreak;

// Watches each enemy's HP over a short window, so a target losing HP fast enough to die before the limit break
// lands can be passed over instead of wasting the charge on a kill someone else gets.
internal sealed class HpTracker
{
    private const long WindowMs = 1000;
    private const long MinimumSpanMs = 250;
    private const long PruneStaleAfterMs = 5000;
    private const double DoomedWithinMs = 1200;

    private readonly Dictionary<ulong, Window> windows = [];
    private readonly List<ulong> staleIds = [];
    private long lastPruneAtMs;

    // The middle sample becomes the old one once the next is due, so the measured span slides between half a window
    // and a full one instead of restarting from nothing.
    private readonly record struct Window(uint OldHp, long OldAtMs, uint MidHp, long MidAtMs, uint NewHp, long NewAtMs);

    public void Sample(ulong entityId, uint hp, long nowMs)
    {
        if (!windows.TryGetValue(entityId, out var window) || nowMs - window.NewAtMs > WindowMs)
        {
            window = new Window(hp, nowMs, hp, nowMs, hp, nowMs);
        }
        else if (nowMs - window.MidAtMs >= WindowMs / 2)
        {
            window = new Window(window.MidHp, window.MidAtMs, hp, nowMs, hp, nowMs);
        }
        else
        {
            window = window with { NewHp = hp, NewAtMs = nowMs };
        }

        windows[entityId] = window;

        if (nowMs - lastPruneAtMs > PruneStaleAfterMs)
        {
            Prune(nowMs);
            lastPruneAtMs = nowMs;
        }
    }

    public bool IsDoomed(ulong entityId, uint currentHp)
    {
        if (!windows.TryGetValue(entityId, out var window) || window.NewHp >= window.OldHp)
        {
            return false;
        }

        var spanMs = window.NewAtMs - window.OldAtMs;
        if (spanMs < MinimumSpanMs)
        {
            return false;
        }

        var hpPerMs = (double)(window.OldHp - window.NewHp) / spanMs;
        return currentHp / hpPerMs < DoomedWithinMs;
    }

    private void Prune(long nowMs)
    {
        staleIds.Clear();
        foreach (var (entityId, window) in windows)
        {
            if (nowMs - window.NewAtMs > PruneStaleAfterMs)
            {
                staleIds.Add(entityId);
            }
        }

        for (var staleIndex = 0; staleIndex < staleIds.Count; staleIndex++)
        {
            windows.Remove(staleIds[staleIndex]);
        }
    }
}
