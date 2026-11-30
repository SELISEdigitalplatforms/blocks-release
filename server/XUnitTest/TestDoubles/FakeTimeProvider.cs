using System;

namespace XUnitTest.TestDoubles;

/// <summary>
/// A clock that stands still at <see cref="Now"/>, for code that takes a <see cref="TimeProvider"/>. Its timestamps
/// follow <see cref="Now"/> too, so elapsed time moves only through <see cref="Advance"/>.
/// </summary>
internal sealed class FakeTimeProvider : TimeProvider
{
    public FakeTimeProvider(DateTimeOffset now) => Now = now;

    public DateTimeOffset Now { get; set; }

    public override DateTimeOffset GetUtcNow() => Now;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override long GetTimestamp() => Now.UtcTicks;

    public void Advance(TimeSpan by) => Now += by;
}
