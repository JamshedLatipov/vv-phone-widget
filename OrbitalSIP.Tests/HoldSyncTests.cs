using OrbitalSIP.Views;
using Xunit;

namespace OrbitalSIP.Tests;

public class HoldSyncTests
{
    [Theory]
    [InlineData(false, true, true)]
    [InlineData(true, false, false)]
    public void A_panel_that_disagrees_with_the_service_takes_the_service_state(bool view, bool service, bool expected) =>
        Assert.Equal(expected, HoldSync.Decide(view, service));

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public void A_panel_that_agrees_changes_nothing(bool view, bool service) => Assert.Null(HoldSync.Decide(view, service));
}
