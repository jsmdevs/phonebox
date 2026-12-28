using PhoneBox.Agent;
using Xunit;

namespace PhoneBox.Agent.Tests;

/// <summary>Fork patch: the uptime counts from the last time the PC was switched on, also with Windows' Fast Startup.</summary>
public sealed class PowerOnTimeTests
{
    private static readonly DateTime Now = new(2026, 12, 28, 1, 8, 3, DateTimeKind.Utc);
    private static readonly long Week = (long)TimeSpan.FromDays(7).TotalMilliseconds;

    [Fact]
    public void AFastStartupCountsFromThatStart()
    {
        var on = Now.AddHours(-8);
        Assert.Equal(TimeSpan.FromHours(8).TotalMilliseconds, Week - PowerOnTime.StartTick(Week, Now, on));
    }

    [Fact]
    public void WithoutAUsableEventItIsTheTimeSinceTheLastFullStart()
    {
        Assert.Equal(0, PowerOnTime.StartTick(Week, Now, null));
        Assert.Equal(0, PowerOnTime.StartTick(Week, Now, Now.AddMinutes(5)));
        Assert.Equal(0, PowerOnTime.StartTick(Week, Now, Now.AddDays(-8)));
    }
}
