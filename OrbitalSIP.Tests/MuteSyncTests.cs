using OrbitalSIP.Views;
using Xunit;

namespace OrbitalSIP.Tests;

public class MuteSyncTests
{
    [Fact] public void View_unmuted_service_muted_repaints_as_muted() => Assert.True(MuteSync.Decide(false, true));
    [Fact] public void View_muted_service_unmuted_repaints_as_unmuted() => Assert.False(MuteSync.Decide(true, false));

    /// <summary>Agreement means nothing to repaint — and therefore no OnMuteToggled, which would loop back into SetMuted.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Agreement_changes_nothing(bool state) => Assert.Null(MuteSync.Decide(state, state));
}
