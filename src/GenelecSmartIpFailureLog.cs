// linked into the nullable-enabled test project; the plugin itself does not use nullable annotations
#nullable disable

using System;
using System.Collections.Generic;

namespace PepperDash.Essentials.Plugins
{
  /// <summary>
  /// Decides how loudly to log a failed REST request, so a speaker that keeps refusing requests (e.g. 401 on every
  /// poll and every volume write after its login was changed) logs one Warning per request/status instead of one
  /// per attempt. Each request/status pair is a Warning the first time it fails and Debug on every repeat until a
  /// request succeeds, which is logged once at Information and re-arms the Warnings. Polls and volume writes share
  /// one client, so every pair seen since the last success is remembered, not just the latest.
  /// Pure logic (no Crestron dependencies) so it can be unit tested.
  /// </summary>
  public class GenelecSmartIpFailureLog
  {
    private readonly object sync = new object();
    private readonly List<string> failures = new List<string>();   // in first-seen order, for the recovery line
    private readonly HashSet<string> seen = new HashSet<string>(StringComparer.Ordinal);

    /// <summary>
    /// Records a failed request. Returns true when it should be logged at Warning (this request/status hasn't
    /// failed since the last success), false when it repeats one that has and should be logged at Debug
    /// </summary>
    /// <param name="method">HTTP method, e.g. "GET"</param>
    /// <param name="path">request path, e.g. "/public/v1/device/pwr"</param>
    /// <param name="status">HTTP status code</param>
    public bool ShouldWarn(string method, string path, int status)
    {
      var failure = string.Format("{0} {1} {2}", method, path, status);
      lock (sync)
      {
        if (!seen.Add(failure)) return false;
        failures.Add(failure);
        return true;
      }
    }

    /// <summary>
    /// Records a successful request. Returns the failures it ends (e.g. "GET /public/v1/device/pwr 401", several
    /// joined with "; ") so the recovery can be logged once, or null when nothing was failing
    /// </summary>
    public string Succeeded()
    {
      lock (sync)
      {
        if (failures.Count == 0) return null;
        var ended = string.Join("; ", failures);
        failures.Clear();
        seen.Clear();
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
