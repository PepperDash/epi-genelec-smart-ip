// linked into the nullable-enabled test project; the plugin itself does not use nullable annotations
#nullable disable

using System;

namespace PepperDash.Essentials.Plugins
{
  /// <summary>
  /// Pure-logic dB &lt;-&gt; 0-65535 scaling helpers (no Crestron dependencies so they can be unit tested)
  /// </summary>
  public static class GenelecSmartIpVolumeScaling
  {
    /// <summary>
    /// Converts a dB level to the linear 0-65535 scale used by IBasicVolumeWithFeedback
    /// </summary>
    public static ushort ToScaled(double levelDb, double minDb, double maxDb)
    {
      if (maxDb <= minDb) return 0;
      var pct = (levelDb - minDb) / (maxDb - minDb);
      pct = Math.Max(0, Math.Min(1, pct));
      return (ushort)Math.Round(pct * 65535.0);
    }

    /// <summary>
    /// Converts a 0-65535 scaled level to dB, rounded to the device's 0.1 dB resolution
    /// </summary>
    public static double ToDb(ushort scaled, double minDb, double maxDb)
    {
      var db = minDb + (scaled / 65535.0) * (maxDb - minDb);
      return Math.Round(db, 1);
    }

    /// <summary>
    /// Clamps a dB value to the configured range, rounded to 0.1 dB
    /// </summary>
    public static double Clamp(double db, double minDb, double maxDb)
    {
      return Math.Round(Math.Max(minDb, Math.Min(maxDb, db)), 1);
    }

    /// <summary>
    /// Lowest level the unicast API accepts (dB)
    /// </summary>
    public const double ApiMinDb = -200.0;

    /// <summary>
    /// Highest level the unicast API accepts (dB)
    /// </summary>
    public const double ApiMaxDb = 0.0;

    /// <summary>
    /// Validates an optional fixed level: null stays null (feature off); a value inside the API range is
    /// rounded to the device's 0.1 dB resolution; anything else (out of range, NaN, infinity) returns null
    /// and sets <paramref name="rejected"/>
    /// </summary>
    public static double? NormalizeFixedLevel(double? db, out bool rejected)
    {
      rejected = false;
      if (!db.HasValue) return null;

      var v = db.Value;
      if (double.IsNaN(v) || double.IsInfinity(v) || v < ApiMinDb || v > ApiMaxDb)
      {
        rejected = true;
        return null;
      }

      return Math.Round(v, 1);
    }

    /// <summary>
    /// True when the device level differs from the fixed level by more than half the 0.1 dB resolution
    /// </summary>
    public static bool NeedsFixedLevel(double currentDb, double fixedDb)
    {
      return Math.Abs(currentDb - fixedDb) > 0.05;
    }

    /// <summary>
    /// True when two volume ranges are the same to the device's 0.1 dB resolution
    /// </summary>
    public static bool SameRange(double minA, double maxA, double minB, double maxB)
    {
      return Math.Abs(minA - minB) <= 0.05 && Math.Abs(maxA - maxB) <= 0.05;
    }

    /// <summary>
    /// Decides whether a multicast group member takes the group's volume range
    /// </summary>
    /// <param name="memberConfiguredRange">the member's config sets volumeMinDb or volumeMaxDb</param>
    /// <param name="memberRangeGroup">key of the group whose range the member already uses, or null</param>
    /// <param name="groupKey">key of the group offering its range</param>
    /// <param name="memberMin">the member's current range (dB)</param>
    /// <param name="memberMax">the member's current range (dB)</param>
    /// <param name="groupMin">the group's range (dB)</param>
    /// <param name="groupMax">the group's range (dB)</param>
    public static GroupRangeDecision DecideGroupRange(bool memberConfiguredRange, string memberRangeGroup, string groupKey,
        double memberMin, double memberMax, double groupMin, double groupMax)
    {
      var same = SameRange(memberMin, memberMax, groupMin, groupMax);

      if (memberConfiguredRange)
        return same ? GroupRangeDecision.AlreadyMatches : GroupRangeDecision.KeepsConfiguredRange;

      if (memberRangeGroup != null && !string.Equals(memberRangeGroup, groupKey, StringComparison.OrdinalIgnoreCase))
        return same ? GroupRangeDecision.AlreadyMatches : GroupRangeDecision.KeepsOtherGroupRange;

      return GroupRangeDecision.Adopt;
    }
  }

  /// <summary>
  /// Outcome of <see cref="GenelecSmartIpVolumeScaling.DecideGroupRange"/>
  /// </summary>
  public enum GroupRangeDecision
  {
    /// <summary>The member takes the group's range (its config sets none, and no other group's range is in use)</summary>
    Adopt,

    /// <summary>The member's range already equals the group's; nothing to change or report</summary>
    AlreadyMatches,

    /// <summary>The member's config sets its own range, which differs from the group's; it keeps it</summary>
    KeepsConfiguredRange,

    /// <summary>The member already uses a different group's range, which differs from this one; it keeps it</summary>
    KeepsOtherGroupRange
  }
}
