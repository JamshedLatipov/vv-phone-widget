using OrbitalSIP.Models;
using OrbitalSIP.Services.PhoneLink;
using Xunit;

namespace OrbitalSIP.Tests;

public class TransferKindMapTests
{
    [Fact] public void Extension_maps_to_extension() => Assert.Equal(TransferTargetKind.Extension, SipPhoneLinkHost.MapKind(TransferTargetKindWire.Extension));
    [Fact] public void Queue_maps_to_queue() => Assert.Equal(TransferTargetKind.Queue, SipPhoneLinkHost.MapKind(TransferTargetKindWire.Queue));
    [Fact] public void Unknown_value_throws_instead_of_becoming_an_extension() =>
        Assert.Throws<ArgumentOutOfRangeException>(() => SipPhoneLinkHost.MapKind((TransferTargetKindWire)99));
}
