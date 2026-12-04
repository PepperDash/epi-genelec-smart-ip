using System;

namespace PepperDash.Essentials.Plugins
{
  /// <summary>
  /// What a successful GET /audio/volume poll put into a speaker device's level and mute. Carries the reported
  /// values themselves: by the time a handler runs, a volume command may already have replaced the device's
  /// level or mute with a value the speaker has not confirmed
  /// </summary>
  public class GenelecSmartIpVolumeReportEventArgs : EventArgs
  {
    /// <summary>
    /// Creates the event args
    /// </summary>
    public GenelecSmartIpVolumeReportEventArgs(bool levelReported, double levelDb, bool muteReported, bool muted)
    {
      LevelReported = levelReported;
      LevelDb = levelDb;
      MuteReported = muteReported;
      Muted = muted;
    }

    /// <summary>
    /// The speaker's level was read and applied. False when the reply had no level, or a level write was
    /// pending or overlapped the poll (the device kept the newer value it is sending)
    /// </summary>
    public bool LevelReported { get; private set; }

    /// <summary>
    /// The level (dB) the speaker reported. Only meaningful when <see cref="LevelReported"/> is true
    /// </summary>
    public double LevelDb { get; private set; }

    /// <summary>
    /// The speaker's mute was read and applied
    /// </summary>
    public bool MuteReported { get; private set; }

    /// <summary>
    /// The mute the speaker reported. Only meaningful when <see cref="MuteReported"/> is true
    /// </summary>
    public bool Muted { get; private set; }
  }
}
