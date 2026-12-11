using System;

namespace SizeChange;

// Animation is optional feedback. A missing game API must not unwind growth
// accounting, retry every frame, or log the same failure thousands of times.
internal sealed class GrowthAnimationSafety
{
    internal string? Failure { get; private set; }

    internal string? Run(Func<string?> play, Action<Exception> report)
    {
        if (Failure != null) return Failure;
        try { return play(); }
        catch (Exception ex)
        {
            Failure = "Growth animation paused: " + ex.GetBaseException().Message;
            try { report(ex); } catch { /* Logging must not interrupt growth either. */ }
            return Failure;
        }
    }

    internal void Retry() => Failure = null;
}
