using FluentAssertions;
using Xunit;

namespace PepperDash.Essentials.Plugins.Tests;

public class FailureLogTests
{
  private const string Pwr = "http://192.0.2.10:9000/public/v1/device/pwr";
  private const string Vol = "http://192.0.2.10:9000/public/v1/audio/volume";

  [Fact]
  public void First_Failure_Warns_And_Identical_Repeats_Do_Not()
  {
    var log = new GenelecSmartIpFailureLog();

    log.ShouldWarn("GET", Pwr, 401).Should().BeTrue();
    log.ShouldWarn("GET", Pwr, 401).Should().BeFalse();
    log.ShouldWarn("GET", Pwr, 401).Should().BeFalse();
  }

  [Fact]
  public void A_Different_Status_Or_Request_Warns_Again()
  {
    var log = new GenelecSmartIpFailureLog();

    log.ShouldWarn("GET", Pwr, 401).Should().BeTrue();
    log.ShouldWarn("GET", Pwr, 500).Should().BeTrue();
    log.ShouldWarn("PUT", Vol, 500).Should().BeTrue();
    log.ShouldWarn("PUT", Vol, 500).Should().BeFalse();
  }

  [Fact]
  public void Interleaved_Failures_Each_Warn_Once_Until_A_Success()
  {
    // polls and volume writes share one client: A -> B -> A must not warn for A twice
    var log = new GenelecSmartIpFailureLog();

    log.ShouldWarn("GET", Pwr, 401).Should().BeTrue();
    log.ShouldWarn("PUT", Vol, 401).Should().BeTrue();
    log.ShouldWarn("GET", Pwr, 401).Should().BeFalse();
    log.ShouldWarn("PUT", Vol, 401).Should().BeFalse();
  }

  [Fact]
  public void Success_Reports_Every_Failure_It_Ends_In_First_Seen_Order()
  {
    var log = new GenelecSmartIpFailureLog();
    log.ShouldWarn("GET", Pwr, 401);
    log.ShouldWarn("PUT", Vol, 401);
    log.ShouldWarn("GET", Pwr, 401);

    log.Succeeded().Should().Be("GET " + Pwr + " 401; PUT " + Vol + " 401");
    log.ShouldWarn("PUT", Vol, 401).Should().BeTrue();
  }

  [Fact]
  public void Success_Reports_The_Failure_It_Ends_And_Rearms_The_Warning()
  {
    var log = new GenelecSmartIpFailureLog();
    log.ShouldWarn("GET", Pwr, 401);
    log.ShouldWarn("GET", Pwr, 401);

    log.Succeeded().Should().Be("GET " + Pwr + " 401");
    log.ShouldWarn("GET", Pwr, 401).Should().BeTrue();
  }

  [Fact]
  public void Success_With_Nothing_Failing_Returns_Null()
  {
    var log = new GenelecSmartIpFailureLog();

    log.Succeeded().Should().BeNull();
    log.ShouldWarn("GET", Pwr, 401);
    log.Succeeded().Should().NotBeNull();
    log.Succeeded().Should().BeNull();
  }

  [Theory]
  [InlineData(401, true)]
  [InlineData(403, true)]
  [InlineData(400, false)]
  [InlineData(404, false)]
  [InlineData(500, false)]
  public void Auth_Failures_Are_401_And_403(int status, bool expected)
  {
    GenelecSmartIpFailureLog.IsAuthFailure(status).Should().Be(expected);
  }
}
