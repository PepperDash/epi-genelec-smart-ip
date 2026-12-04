using FluentAssertions;
using Xunit;

namespace PepperDash.Essentials.Plugins.Tests;

public class GroupRangeTests
{
  private const string Group = "room-audio";

  [Fact]
  public void Member_Without_Own_Range_Adopts_The_Group_Range()
  {
    GenelecSmartIpVolumeScaling.DecideGroupRange(false, null, Group, -130, 0, -60, 0)
        .Should().Be(GroupRangeDecision.Adopt);
  }

  [Fact]
  public void Member_Readopts_From_The_Same_Group_On_Reactivation()
  {
    GenelecSmartIpVolumeScaling.DecideGroupRange(false, "ROOM-AUDIO", Group, -60, 0, -60, 0)
        .Should().Be(GroupRangeDecision.Adopt);
  }

  [Fact]
  public void Configured_Range_Wins_Over_The_Group()
  {
    GenelecSmartIpVolumeScaling.DecideGroupRange(true, null, Group, -130, 0, -60, 0)
        .Should().Be(GroupRangeDecision.KeepsConfiguredRange);
  }

  [Fact]
  public void Configured_Range_Equal_To_The_Group_Is_Not_Reported()
  {
    GenelecSmartIpVolumeScaling.DecideGroupRange(true, null, Group, -60, 0, -60.04, 0)
        .Should().Be(GroupRangeDecision.AlreadyMatches);
  }

  [Fact]
  public void First_Group_Wins_When_A_Second_Group_Differs()
  {
    GenelecSmartIpVolumeScaling.DecideGroupRange(false, "other-group", Group, -60, 0, -80, 0)
        .Should().Be(GroupRangeDecision.KeepsOtherGroupRange);
  }

  [Fact]
  public void Second_Group_With_The_Same_Range_Is_Not_Reported()
  {
    GenelecSmartIpVolumeScaling.DecideGroupRange(false, "other-group", Group, -60, 0, -60, 0)
        .Should().Be(GroupRangeDecision.AlreadyMatches);
  }

  [Theory]
  [InlineData(-60, 0, -60, 0, true)]
  [InlineData(-60, 0, -60.04, 0, true)]
  [InlineData(-60, 0, -60.1, 0, false)]
  [InlineData(-60, 0, -60, -6, false)]
  public void SameRange_Uses_The_Devices_Resolution(double minA, double maxA, double minB, double maxB, bool expected)
  {
    GenelecSmartIpVolumeScaling.SameRange(minA, maxA, minB, maxB).Should().Be(expected);
  }

  [Fact]
  public void Adopted_Range_Makes_Group_And_Member_Report_The_Same_Level()
  {
    // -30.6 dB is 32112 on a -60..0 group but 50109 on a member left at the -130..0 default;
    // once the member adopts -60..0 it reports 32112 too
    GenelecSmartIpVolumeScaling.ToScaled(-30.6, -130, 0).Should().Be(50109);
    GenelecSmartIpVolumeScaling.ToScaled(-30.6, -60, 0).Should().Be(32112);
  }
}
