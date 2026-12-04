// linked into the nullable-enabled test project; the plugin itself does not use nullable annotations
#nullable disable

namespace PepperDash.Essentials.Plugins
{
  /// <summary>
  /// Decides how loudly to log a failed REST request, so a speaker that keeps refusing the same request
  /// (e.g. 401 on every poll after its login was changed) logs one Warning instead of one per poll.
  /// The first failure of a request/status pair is a Warning; identical repeats are Debug until a request
  /// succeeds, which is logged once at Information and re-arms the Warning.
  /// Pure logic (no Crestron dependencies) so it can be unit tested.
  /// </summary>
  public class GenelecSmartIpFailureLog
  {
    private readonly object sync = new object();
    private string lastFailure;

    /// <summary>
    /// Records a failed request. Returns true when it should be logged at Warning (it differs from the last
    /// failure since a success), false when it repeats that failure and should be logged at Debug
    /// </summary>
    /// <param name="method">HTTP method, e.g. "GET"</param>
    /// <param name="path">request path, e.g. "/public/v1/device/pwr"</param>
    /// <param name="status">HTTP status code</param>
    public bool ShouldWarn(string method, string path, int status)
    {
      var failure = string.Format("{0} {1} {2}", method, path, status);
      lock (sync)
      {
        if (failure == lastFailure) return false;
        lastFailure = failure;
        return true;
      }
    }

    /// <summary>
    /// Records a successful request. Returns the failure it ends (e.g. "GET /public/v1/device/pwr 401") so
    /// the recovery can be logged once, or null when nothing was failing
    /// </summary>
    public string Succeeded()
    {
      lock (sync)
      {
        var ended = lastFailure;
        lastFailure = null;
        return ended;
      }
    }

    /// <summary>
    /// True for statuses that mean the speaker rejected the login (401 Unauthorized, 403 Forbidden)
    /// </summary>
    public static bool IsAuthFailure(int status)
    {
      return status == 401 || status == 403;
    }
  }
}
