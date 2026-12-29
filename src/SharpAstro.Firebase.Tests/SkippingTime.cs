using Microsoft.Extensions.Time.Testing;

namespace SharpAstro.Firebase.Tests;

/// <summary>A clock on which every wait is over at once and has taken its time, so a test of a quarter of an
/// hour's waiting takes none. It keeps what was waited for.</summary>
internal sealed class SkippingTime : FakeTimeProvider
{
    public List<TimeSpan> Waits { get; } = [];

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        Waits.Add(dueTime);
        var timer = base.CreateTimer(callback, state, dueTime, period);
        Advance(dueTime);
        return timer;
    }
}
