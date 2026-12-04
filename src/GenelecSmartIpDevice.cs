using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Crestron.SimplSharpPro.DeviceSupport;
using Newtonsoft.Json.Linq;
using PepperDash.Core;
using PepperDash.Core.Logging;
using PepperDash.Essentials.Core;
using PepperDash.Essentials.Core.Bridges;
using PepperDash.Essentials.Core.DeviceInfo;
using PepperDash.Essentials.Core.DeviceTypeInterfaces;
using DeviceInfoModel = PepperDash.Essentials.Core.DeviceInfo.DeviceInfo;

namespace PepperDash.Essentials.Plugins
{
  /// <summary>
  /// Genelec Smart IP loudspeaker controlled over the unicast REST API.
  /// Mobile control messengers (volume, power, inputs, comm monitor, device info) are created automatically
  /// by Essentials for the core interfaces implemented here; SIMPL control is available through the EISC bridge.
  /// </summary>
  public class GenelecSmartIpDevice : EssentialsBridgeableDevice,
      IBasicVolumeWithFeedback,
      IHasPowerControlWithFeedback,
      IHasInputs<string>,
      ICommunicationMonitor,
      IDeviceInfoProvider,
      IDspPresets
  {
    private const string StateActive = "ACTIVE";
    private const string StateStandby = "STANDBY";
    private const int MaxRampSteps = 200;

    private readonly GenelecSmartIpPropertiesConfig config;
    private readonly GenelecSmartIpRestClient rest;
    private readonly GenelecSmartIpInputs inputs = new GenelecSmartIpInputs();
    private readonly List<GenelecSmartIpInputItem> inputOrder = new List<GenelecSmartIpInputItem>();
    private readonly GenelecSmartIpCommunicationMonitor monitor;
    private readonly object stateLock = new object();
    private readonly object levelLock = new object();   // level writes vs. applying a polled level
    private int levelWriteGeneration;                  // bumped by every level write (under levelLock)
    private readonly double? fixedLevelDb;
    private readonly GenelecSmartIpLatestValueSender<double> levelSender;
    private readonly Dictionary<string, GenelecSmartIpPresetConfig> presets;
    private GenelecSmartIpInputItem fixedInputItem;
    private bool fixedInputCorrecting;

    private Timer pollTimer;
    private Timer rampTimer;
    private int polling;
    private int rampSteps;
    private int deviceInfoStale = 1;

    // 0-65535 scaling range; replaced as a whole (one reference write) when a multicast group lends its range
    private volatile VolumeRange range;
    private string rangeGroupKey;                      // group whose range is in use, null when it is the config's

    private double levelDb;
    private bool muted;
    private string powerState = string.Empty;
    private string model = string.Empty;

    /// <summary>
    /// Creates the device
    /// </summary>
    public GenelecSmartIpDevice(string key, string name, GenelecSmartIpPropertiesConfig config)
        : base(key, name)
    {
      this.config = config;

      rest = new GenelecSmartIpRestClient(this, config.Host, config.Port, config.Username, config.Password, config.RequestTimeoutMs);
      monitor = new GenelecSmartIpCommunicationMonitor(this);
      // volume writes: latest value wins, one request in flight
      levelSender = new GenelecSmartIpLatestValueSender<double>(
          db => rest.PutAsync("/audio/volume", new { level = db }),
          ex => this.LogError(ex, "Volume send failed: {Message}", ex.Message));

      range = new VolumeRange(config.VolumeMinDb, config.VolumeMaxDb);
      levelDb = range.MinDb;

      bool rejected;
      fixedLevelDb = GenelecSmartIpVolumeScaling.NormalizeFixedLevel(config.FixedLevelDb, out rejected);
      if (rejected)
      {
        this.LogWarning("fixedLevelDb {Level} is outside {Min}..{Max} dB; ignoring it, volume stays under normal control",
            config.FixedLevelDb, GenelecSmartIpVolumeScaling.ApiMinDb, GenelecSmartIpVolumeScaling.ApiMaxDb);
      }
      else if (fixedLevelDb.HasValue)
      {
        this.LogInformation("Level fixed at {Level} dB (fixedLevelDb); volume commands will be ignored", fixedLevelDb.Value);
      }

      presets = GenelecSmartIpPresets.Normalize(config.Presets, problem => this.LogWarning("{Problem}", problem));
      Presets = GenelecSmartIpPresetItem.BuildList(presets);

      DeviceInfo = new DeviceInfoModel { IpAddress = config.Host };

      PowerIsOnFeedback = new BoolFeedback("PowerIsOn", () => powerState == StateActive);
      PowerIsOffFeedback = new BoolFeedback("PowerIsOff", () => powerState != StateActive);
      MuteFeedback = new BoolFeedback("Mute", () => muted);
      MuteIsOffFeedback = new BoolFeedback("MuteIsOff", () => !muted);
      VolumeLevelFeedback = new IntFeedback("VolumeLevel", () =>
      {
        var r = range;
        return GenelecSmartIpVolumeScaling.ToScaled(levelDb, r.MinDb, r.MaxDb);
      });
      CurrentInputIndexFeedback = new IntFeedback("CurrentInputIndex", () =>
          inputOrder.FindIndex(i => i.Key == inputs.CurrentItem) + 1);
      CurrentInputNameFeedback = new StringFeedback("CurrentInputName", () =>
      {
        var item = inputOrder.FirstOrDefault(i => i.Key == inputs.CurrentItem);
        return item != null ? item.Name : string.Empty;
      });
      ModelFeedback = new StringFeedback("Model", () => model);

      BuildInputs();
      ResolveFixedInput();

      inputs.CurrentItemChanged += (s, e) =>
      {
        CurrentInputIndexFeedback.FireUpdate();
        CurrentInputNameFeedback.FireUpdate();
      };
    }

    #region Properties

    /// <summary>
    /// Level/mute presets from the "presets" config (keys match case-insensitively)
    /// </summary>
    public Dictionary<string, IKeyName> Presets { get; private set; }

    /// <inheritdoc />
    public BoolFeedback PowerIsOnFeedback { get; private set; }

    /// <summary>
    /// True when the speaker is not ACTIVE (STANDBY, ISS_SLEEP, PWR_FAIL or unknown)
    /// </summary>
    public BoolFeedback PowerIsOffFeedback { get; private set; }

    /// <inheritdoc />
    public BoolFeedback MuteFeedback { get; private set; }

    /// <summary>
    /// Inverse of MuteFeedback
    /// </summary>
    public BoolFeedback MuteIsOffFeedback { get; private set; }

    /// <inheritdoc />
    public IntFeedback VolumeLevelFeedback { get; private set; }

    /// <summary>
    /// 1-based position (config order) of the current input, 0 when the device's input set matches no item
    /// </summary>
    public IntFeedback CurrentInputIndexFeedback { get; private set; }

    /// <summary>
    /// Name of the current input, empty when unmatched
    /// </summary>
    public StringFeedback CurrentInputNameFeedback { get; private set; }

    /// <summary>
    /// Model name reported by /device/id
    /// </summary>
    public StringFeedback ModelFeedback { get; private set; }

    /// <inheritdoc />
    public ISelectableItems<string> Inputs { get { return inputs; } }

    /// <inheritdoc />
    public StatusMonitorBase CommunicationMonitor { get { return monitor; } }

    /// <inheritdoc />
    public DeviceInfoModel DeviceInfo { get; private set; }

    /// <inheritdoc />
    public event DeviceInfoChangeHandler DeviceInfoChanged;

    /// <summary>
    /// Last level (dB) read from or sent to the speaker. Used by the multicast group to compare members
    /// </summary>
    public double LevelDb { get { return levelDb; } }

    /// <summary>
    /// True when fixedLevelDb is set: the speaker ignores volume commands and puts its level back each poll
    /// </summary>
    public bool HasFixedLevel { get { return fixedLevelDb.HasValue; } }

    /// <summary>
    /// True once a power poll has returned a state. Until then PowerIsOnFeedback reads false whatever the speaker
    /// is doing, so a toggle based on it could send BOOT (a reboot) to speakers that are already on
    /// </summary>
    public bool PowerStateKnown { get { return !string.IsNullOrEmpty(powerState); } }

    /// <summary>
    /// Level (dB) that maps to 0 on this speaker's 0-65535 volume scale: the config's volumeMinDb, or its
    /// multicast group's when the config sets no range
    /// </summary>
    public double VolumeMinDb { get { return range.MinDb; } }

    /// <summary>
    /// Level (dB) that maps to 65535 on this speaker's 0-65535 volume scale (see <see cref="VolumeMinDb"/>)
    /// </summary>
    public double VolumeMaxDb { get { return range.MaxDb; } }

    /// <summary>
    /// Offers a multicast group's volume range to this speaker (a member of that group). The speaker takes it
    /// unless its config sets volumeMinDb/volumeMaxDb or it already uses another group's range, so the group
    /// and the speaker report the same 0-65535 value for a level. Returns what happened, for the group to log
    /// </summary>
    public GroupRangeDecision OfferGroupVolumeRange(string groupKey, double minDb, double maxDb)
    {
      GroupRangeDecision decision;
      lock (levelLock)
      {
        var current = range;
        decision = GenelecSmartIpVolumeScaling.DecideGroupRange(config.VolumeRangeConfigured, rangeGroupKey, groupKey,
            current.MinDb, current.MaxDb, minDb, maxDb);
        if (decision != GroupRangeDecision.Adopt) return decision;

        rangeGroupKey = groupKey;
        range = new VolumeRange(minDb, maxDb);
      }

      this.LogInformation("Using multicast group {Group}'s volume range {Min}..{Max} dB (no volumeMinDb/volumeMaxDb in config)",
          groupKey, minDb, maxDb);
      VolumeLevelFeedback.FireUpdate();
      return decision;
    }

    /// <summary>
    /// The speaker's multicast group address (volIp from GET /network/ipv4), or null until device info is read
    /// </summary>
    public string MulticastAddress { get; private set; }

    /// <summary>
    /// The speaker's multicast group port (volPort from GET /network/ipv4), or null until device info is read
    /// </summary>
    public int? MulticastPort { get; private set; }

    /// <summary>
    /// Raised after every successful GET /audio/volume, including when nothing changed, once <see cref="LevelDb"/>
    /// and MuteFeedback hold what the speaker reported. Feedback change events can't tell a real report from a
    /// constructor default or a value that happens to equal it, so the multicast group learns from this instead
    /// </summary>
    public event EventHandler<GenelecSmartIpVolumeReportEventArgs> VolumeReported;

    #endregion

    #region Lifecycle

    /// <inheritdoc />
    protected override void Initialize()
    {
      base.Initialize();

      this.LogInformation("Starting poll of {Host}:{Port} every {PollMs} ms", config.Host, config.Port, config.PollTimeMs);
      pollTimer = new Timer(_ => Poll(), null, 0, Math.Max(1000, config.PollTimeMs));
    }

    /// <summary>
    /// Polls the device. Only /device/pwr is read in standby since other endpoints may not respond.
    /// </summary>
    public void Poll()
    {
      // skip if a previous poll is still in flight
      if (Interlocked.Exchange(ref polling, 1) == 1) return;

      Task.Run(async () =>
      {
        try
        {
          await RefreshAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
          this.LogError(ex, "Poll failed: {Message}", ex.Message);
          ReportPollFailure();
        }
        finally
        {
          Interlocked.Exchange(ref polling, 0);
        }
      });
    }

    private async Task RefreshAsync()
    {
      var pwr = await rest.GetAsync("/device/pwr").ConfigureAwait(false);
      if (pwr == null)
      {
        ReportPollFailure();
        return;
      }

      monitor.ReportSuccess();
      SetPowerState((string)pwr["state"]);

      if (powerState != StateActive) return;

      // A level write queued, in flight or started while this GET runs makes the polled level older than ours.
      // Snapshot before the GET; ApplyVolume re-checks under levelLock, the same lock SetLevelDb takes.
      int writeGeneration;
      bool settledBefore;
      lock (levelLock)
      {
        writeGeneration = levelWriteGeneration;
        settledBefore = LevelSettledLocked();
      }

      var vol = await rest.GetAsync("/audio/volume").ConfigureAwait(false);
      if (vol != null)
      {
        ApplyVolume(vol, settledBefore, writeGeneration);
      }

      if (vol != null && fixedLevelDb.HasValue)
      {
        await EnforceFixedLevelAsync(vol, fixedLevelDb.Value).ConfigureAwait(false);
      }

      var inp = await rest.GetAsync("/audio/inputs").ConfigureAwait(false);
      if (inp != null) ApplyInputs(inp);

      if (inp != null && fixedInputItem != null)
      {
        await EnforceFixedInputAsync(inp, fixedInputItem).ConfigureAwait(false);
      }

      if (Volatile.Read(ref deviceInfoStale) == 1)
      {
        await RefreshDeviceInfoAsync().ConfigureAwait(false);
      }
    }

    private void ReportPollFailure()
    {
      monitor.ReportFailure();
      // the speaker may have rebooted or been swapped; re-read identity once it is back
      Interlocked.Exchange(ref deviceInfoStale, 1);
    }

    #endregion

    #region Device info

    /// <summary>
    /// Marks device info stale and polls. Identity endpoints are only read while the speaker is ACTIVE.
    /// </summary>
    public void UpdateDeviceInfo()
    {
      Interlocked.Exchange(ref deviceInfoStale, 1);
      Poll();
    }

    private async Task RefreshDeviceInfoAsync()
    {
      var id = await rest.GetAsync("/device/id").ConfigureAwait(false);
      var info = await rest.GetAsync("/device/info").ConfigureAwait(false);
      // response includes the auth string; never log it
      var net = await rest.GetAsync("/network/ipv4").ConfigureAwait(false);

      if (id == null || info == null)
      {
        this.LogDebug("Device info not available yet; will retry on next poll");
        return;
      }

      DeviceInfo = new DeviceInfoModel
      {
        IpAddress = config.Host,
        HostName = net != null ? (string)net["hostname"] : null,
        MacAddress = (string)id["mac"],
        SerialNumber = (string)id["barcode"],
        FirmwareVersion = (string)info["fwId"]
      };

      model = (string)id["model"] ?? (string)info["model"] ?? string.Empty;

      // multicast group membership, for the multicast group device's commissioning check (only these two
      // fields are kept from the response; its credentials are never stored or logged)
      if (net != null)
      {
        MulticastAddress = (string)net["volIp"];
        var port = net["volPort"];
        MulticastPort = port != null && (port.Type == JTokenType.Integer || port.Type == JTokenType.Float)
            ? (int?)(int)port
            : null;
      }

      Interlocked.Exchange(ref deviceInfoStale, net == null ? 1 : 0);

      this.LogInformation("Device info: model {Model}, serial {Serial}, firmware {Firmware}, API {ApiVer}",
          model, DeviceInfo.SerialNumber, DeviceInfo.FirmwareVersion, (string)info["apiVer"]);

      ModelFeedback.FireUpdate();

      var handler = DeviceInfoChanged;
      if (handler != null) handler(this, new DeviceInfoEventArgs(DeviceInfo));
    }

    #endregion

    #region State application

    private void SetPowerState(string state)
    {
      state = state ?? string.Empty;
      if (state == powerState) return;
      powerState = state;
      this.LogDebug("Power state: {State}", state);
      PowerIsOnFeedback.FireUpdate();
      PowerIsOffFeedback.FireUpdate();
    }

    private void ApplyVolume(JObject vol, bool settledBefore, int writeGeneration)
    {
      var lvl = vol["level"];
      var levelApplied = false;
      var reportedLevel = 0.0;
      if (lvl != null && lvl.Type != JTokenType.Null)
      {
        lock (levelLock)
        {
          // keep ours if a write was pending before the GET, or started (or finished) while it ran
          if (settledBefore && writeGeneration == levelWriteGeneration && LevelSettledLocked())
          {
            reportedLevel = (double)lvl;
            levelDb = reportedLevel;
            levelApplied = true;
          }
        }
        // outside the lock: handlers (e.g. a group) may take their own locks and call back into SetVolume
        if (levelApplied) VolumeLevelFeedback.FireUpdate();
      }

      var mute = vol["mute"];
      var muteApplied = mute != null && mute.Type == JTokenType.Boolean;
      var reportedMute = muteApplied && (bool)mute;
      if (muteApplied)
      {
        muted = reportedMute;
        FireMuteFeedbacks();
      }

      // the reported values travel in the args: a command may change levelDb/muted before the handler runs
      var handler = VolumeReported;
      if (handler != null && (levelApplied || muteApplied))
        handler(this, new GenelecSmartIpVolumeReportEventArgs(levelApplied, reportedLevel, muteApplied, reportedMute));
    }

    /// <summary>No ramp running and no level write queued or in flight. Call under levelLock</summary>
    private bool LevelSettledLocked()
    {
      return Volatile.Read(ref rampSteps) == 0 && !levelSender.IsBusy;
    }

    private void ApplyInputs(JObject inp)
    {
      var arr = inp["input"] as JArray;
      if (arr == null) return;

      var selected = new HashSet<string>(arr.Select(t => (string)t), StringComparer.OrdinalIgnoreCase);

      var match = inputOrder.FirstOrDefault(i => selected.SetEquals(i.SmartIpInputs));

      inputs.CurrentItem = match != null ? match.Key : string.Empty;
    }

    #endregion

    #region Power

    /// <inheritdoc />
    public void PowerOn()
    {
      // ACTIVE always wakes the device from STANDBY / ISS_SLEEP
      SendPower(StateActive);
    }

    /// <inheritdoc />
    public void PowerOff()
    {
      SendPower(StateStandby);
    }

    /// <inheritdoc />
    public void PowerToggle()
    {
      if (PowerIsOnFeedback.BoolValue) PowerOff(); else PowerOn();
    }

    private void SendPower(string state)
    {
      Task.Run(async () =>
      {
        if (await rest.PutAsync("/device/pwr", new { state }).ConfigureAwait(false))
        {
          SetPowerState(state);
          // give the device a moment, then confirm the real state
          await Task.Delay(1000).ConfigureAwait(false);
          Poll();
        }
      });
    }

    #endregion

    #region Volume / mute

    /// <inheritdoc />
    public void SetVolume(ushort level)
    {
      if (IgnoreForFixedLevel("SetVolume")) return;
      // convert with the same range snapshot that clamps it (under levelLock, which range adoption also takes)
      SetLevel(r => GenelecSmartIpVolumeScaling.ToDb(level, r.MinDb, r.MaxDb));
    }

    /// <summary>
    /// True (and logged) when fixedLevelDb is set, so volume commands are dropped instead of fighting it
    /// </summary>
    private bool IgnoreForFixedLevel(string command)
    {
      if (!fixedLevelDb.HasValue) return false;
      this.LogDebug("{Command} ignored: level is fixed at {Level} dB (fixedLevelDb)", command, fixedLevelDb.Value);
      return true;
    }

    /// <summary>
    /// Puts the speaker back to fixedLevelDb when the polled level differs (or is missing)
    /// </summary>
    private async Task EnforceFixedLevelAsync(JObject vol, double target)
    {
      var lvl = vol["level"];
      var current = lvl != null && lvl.Type != JTokenType.Null ? (double?)(double)lvl : null;
      if (current.HasValue && !GenelecSmartIpVolumeScaling.NeedsFixedLevel(current.Value, target)) return;

      this.LogInformation("Applying fixed level {Level} dB (speaker reported {Current})",
          target, current.HasValue ? current.Value.ToString("0.0") : "no level");

      if (await rest.PutAsync("/audio/volume", new { level = target }).ConfigureAwait(false))
      {
        levelDb = target;
        VolumeLevelFeedback.FireUpdate();
      }
      // on failure the next poll tries again
    }

    private void SetLevelDb(double db)
    {
      SetLevel(r => db);
    }

    /// <summary>
    /// Works out the target level from the current range, clamps it to that same range and queues the write, all
    /// under levelLock, so a range adopted from a multicast group can't land between conversion, clamping and
    /// queueing. Feedback fires after the lock is released
    /// </summary>
    private void SetLevel(Func<VolumeRange, double> target)
    {
      lock (levelLock)
      {
        var r = range;
        var db = GenelecSmartIpVolumeScaling.Clamp(target(r), r.MinDb, r.MaxDb);
        // a poll whose GET overlaps this write sees a new generation (or a busy sender) and drops its level
        levelWriteGeneration++;
        levelDb = db;
        levelSender.Post(db);
      }
      VolumeLevelFeedback.FireUpdate();
    }

    /// <inheritdoc />
    public void VolumeUp(bool pressRelease)
    {
      Ramp(pressRelease, config.VolumeStepDb);
    }

    /// <inheritdoc />
    public void VolumeDown(bool pressRelease)
    {
      Ramp(pressRelease, -config.VolumeStepDb);
    }

    private void Ramp(bool press, double stepDb)
    {
      lock (stateLock)
      {
        StopRamp();
        if (!press) return;
        if (IgnoreForFixedLevel(stepDb > 0 ? "VolumeUp" : "VolumeDown")) return;

        Interlocked.Exchange(ref rampSteps, 1);
        rampTimer = new Timer(_ =>
        {
          // safety: never ramp forever if the release is lost
          if (Interlocked.Increment(ref rampSteps) > MaxRampSteps)
          {
            lock (stateLock) StopRamp();
            return;
          }
          SetLevelDb(levelDb + stepDb);
        }, null, 0, Math.Max(100, config.VolumeRampIntervalMs));
      }
    }

    private void StopRamp()
    {
      if (rampTimer != null)
      {
        rampTimer.Dispose();
        rampTimer = null;
      }
      Interlocked.Exchange(ref rampSteps, 0);
    }

    /// <inheritdoc />
    public void MuteOn()
    {
      SetMute(true);
    }

    /// <inheritdoc />
    public void MuteOff()
    {
      SetMute(false);
    }

    /// <inheritdoc />
    public void MuteToggle()
    {
      SetMute(!muted);
    }

    /// <summary>
    /// Recalls a configured level/mute preset (e.g. a room's startup preset): the level is written like SetVolume
    /// (clamped to volumeMinDb..volumeMaxDb; ignored with fixedLevelDb) and the mute like MuteOn/MuteOff, only for
    /// the fields the preset has. An unknown key is logged and ignored
    /// </summary>
    public void RecallPreset(string key)
    {
      if (!presets.ContainsKey((key ?? string.Empty).Trim()))
      {
        this.LogWarning("RecallPreset: no preset '{Key}' (configured: {Presets})", key,
            presets.Count > 0 ? string.Join(", ", presets.Keys) : "none");
        return;
      }
      this.LogInformation("Recalling preset '{Key}'", key);
      var r = range;
      GenelecSmartIpPresets.Recall(presets, key, r.MinDb, r.MaxDb,
          db =>
          {
            if (IgnoreForFixedLevel("RecallPreset level")) return;
            lock (stateLock) StopRamp();
            SetLevelDb(db);
          },
          SetMute);
    }

    private void SetMute(bool mute)
    {
      muted = mute;
      FireMuteFeedbacks();
      Task.Run(() => rest.PutAsync("/audio/volume", new { mute }));
    }

    private void FireMuteFeedbacks()
    {
      MuteFeedback.FireUpdate();
      MuteIsOffFeedback.FireUpdate();
    }

    #endregion

    #region Inputs

    private void BuildInputs()
    {
      var cfg = config.Inputs != null && config.Inputs.Count > 0
          ? config.Inputs
          : GenelecSmartIpPropertiesConfig.DefaultInputs();

      foreach (var kvp in cfg)
      {
        if (kvp.Value == null || kvp.Value.Inputs == null || kvp.Value.Inputs.Count == 0)
        {
          this.LogWarning("Input {Key} has no \"inputs\" configured; skipping", kvp.Key);
          continue;
        }

        var item = new GenelecSmartIpInputItem(
            kvp.Key,
            string.IsNullOrEmpty(kvp.Value.Name) ? kvp.Key : kvp.Value.Name,
            kvp.Value.Inputs,
            SelectInput);

        inputs.Items[kvp.Key] = item;
        inputOrder.Add(item);
      }

      if (inputOrder.Count > GenelecSmartIpBridgeJoinMap.MaxInputs)
      {
        this.LogWarning("{Count} inputs configured; only the first {Max} are available on the bridge",
            inputOrder.Count, GenelecSmartIpBridgeJoinMap.MaxInputs);
      }
    }

    /// <summary>
    /// Selects an input by 1-based position in config order. Out-of-range values are ignored
    /// </summary>
    public void SelectInput(int index)
    {
      if (index < 1 || index > inputOrder.Count) return;
      SelectInput(inputOrder[index - 1]);
    }

    /// <summary>
    /// Resolves fixedInput against the configured input items; a key that names no item is ignored
    /// </summary>
    private void ResolveFixedInput()
    {
      bool notFound;
      var key = GenelecSmartIpInputMatch.ResolveKey(config.FixedInput, inputOrder.Select(i => i.Key), out notFound);
      if (notFound)
      {
        this.LogWarning("fixedInput '{FixedInput}' is not one of the configured inputs ({Keys}); ignoring it, inputs stay under normal control",
            config.FixedInput, string.Join(", ", inputOrder.Select(i => i.Key)));
        return;
      }
      if (key == null) return;

      var item = inputOrder.First(i => i.Key == key);
      var invalid = GenelecSmartIpInputMatch.InvalidInputNames(item.SmartIpInputs);
      if (invalid.Count > 0)
      {
        // a PUT with these would fail on every poll; reject up front like an unknown key
        this.LogWarning("fixedInput '{Key}' has invalid input name(s) {Invalid} (valid: {Valid}); ignoring it, inputs stay under normal control",
            key, string.Join(", ", invalid), string.Join(", ", GenelecSmartIpInputMatch.ValidInputNames));
        return;
      }

      fixedInputItem = item;
      this.LogInformation("Input fixed to {Key} ({Inputs}) (fixedInput); input-select commands will be ignored",
          fixedInputItem.Key, string.Join("+", fixedInputItem.SmartIpInputs));
    }

    /// <summary>
    /// Puts the speaker back on the fixed input when the polled input set differs
    /// </summary>
    private async Task EnforceFixedInputAsync(JObject inp, GenelecSmartIpInputItem item)
    {
      var arr = inp["input"] as JArray;
      var current = arr != null ? arr.Select(t => (string)t).ToList() : new List<string>();
      if (GenelecSmartIpInputMatch.SameSet(current, item.SmartIpInputs))
      {
        fixedInputCorrecting = false;
        return;
      }

      // Information on the first correction after the speaker was matching; Debug while it keeps
      // retrying (e.g. the speaker accepts the PUT but doesn't change), so the log doesn't flood
      var reported = current.Count > 0 ? string.Join("+", current) : "none";
      if (!fixedInputCorrecting)
        this.LogInformation("Applying fixed input {Key} ({Inputs}); speaker reported {Current}",
            item.Key, string.Join("+", item.SmartIpInputs), reported);
      else
        this.LogDebug("Still applying fixed input {Key}; speaker reported {Current}", item.Key, reported);
      fixedInputCorrecting = true;

      // Feedback stays driven by the inputs GET: a speaker can acknowledge the PUT without changing,
      // so CurrentItem is not set here. The next poll confirms the correction (or retries it).
      await rest.PutAsync("/audio/inputs", new { input = item.SmartIpInputs }).ConfigureAwait(false);
    }

    private void SelectInput(GenelecSmartIpInputItem item)
    {
      if (fixedInputItem != null)
      {
        this.LogDebug("Input select {Key} ignored: input is fixed to {Fixed} (fixedInput)", item.Key, fixedInputItem.Key);
        return;
      }

      Task.Run(async () =>
      {
        if (await rest.PutAsync("/audio/inputs", new { input = item.SmartIpInputs }).ConfigureAwait(false))
        {
          inputs.CurrentItem = item.Key;
        }
      });
    }

    #endregion

    #region Bridge

    /// <inheritdoc />
    public override void LinkToApi(BasicTriList trilist, uint joinStart, string joinMapKey, EiscApiAdvanced bridge)
    {
      var joinMap = new GenelecSmartIpBridgeJoinMap(joinStart);

      if (bridge != null)
      {
        bridge.AddJoinMap(Key, joinMap);
      }

      var customJoins = JoinMapHelper.TryGetJoinMapAdvancedForDevice(joinMapKey);
      if (customJoins != null)
      {
        joinMap.SetCustomJoinData(customJoins);
      }

      this.LogDebug("Linking to Trilist {Id}", trilist.ID.ToString("X"));
      this.LogInformation("Linking to Bridge Type {Type}", GetType().Name);

      // online / comm status
      monitor.IsOnlineFeedback.LinkInputSig(trilist.BooleanInput[joinMap.IsOnline.JoinNumber]);
      monitor.StatusChange += (s, a) =>
          trilist.UShortInput[joinMap.CommunicationStatus.JoinNumber].UShortValue = (ushort)a.Status;

      // power
      trilist.SetSigTrueAction(joinMap.PowerOn.JoinNumber, PowerOn);
      trilist.SetSigTrueAction(joinMap.PowerOff.JoinNumber, PowerOff);
      trilist.SetSigTrueAction(joinMap.PowerToggle.JoinNumber, PowerToggle);
      PowerIsOnFeedback.LinkInputSig(trilist.BooleanInput[joinMap.PowerOn.JoinNumber]);
      PowerIsOffFeedback.LinkInputSig(trilist.BooleanInput[joinMap.PowerOff.JoinNumber]);

      // volume / mute
      trilist.SetBoolSigAction(joinMap.VolumeUp.JoinNumber, VolumeUp);
      trilist.SetBoolSigAction(joinMap.VolumeDown.JoinNumber, VolumeDown);
      trilist.SetUShortSigAction(joinMap.Volume.JoinNumber, SetVolume);
      VolumeLevelFeedback.LinkInputSig(trilist.UShortInput[joinMap.Volume.JoinNumber]);

      trilist.SetSigTrueAction(joinMap.MuteToggle.JoinNumber, MuteToggle);
      trilist.SetSigTrueAction(joinMap.MuteOn.JoinNumber, MuteOn);
      trilist.SetSigTrueAction(joinMap.MuteOff.JoinNumber, MuteOff);
      MuteFeedback.LinkInputSig(trilist.BooleanInput[joinMap.MuteToggle.JoinNumber]);
      MuteFeedback.LinkInputSig(trilist.BooleanInput[joinMap.MuteOn.JoinNumber]);
      MuteIsOffFeedback.LinkInputSig(trilist.BooleanInput[joinMap.MuteOff.JoinNumber]);

      // inputs
      trilist.SetUShortSigAction(joinMap.InputSelectIndex.JoinNumber, v => SelectInput((int)v));
      CurrentInputIndexFeedback.LinkInputSig(trilist.UShortInput[joinMap.InputSelectIndex.JoinNumber]);
      CurrentInputNameFeedback.LinkInputSig(trilist.StringInput[joinMap.CurrentInputName.JoinNumber]);

      var inputCount = Math.Min(inputOrder.Count, (int)GenelecSmartIpBridgeJoinMap.MaxInputs);
      for (var i = 0; i < inputCount; i++)
      {
        var item = inputOrder[i];
        var digitalJoin = (uint)(joinMap.InputSelect.JoinNumber + i);

        trilist.SetSigTrueAction(digitalJoin, () => SelectInput(item));
        item.ItemUpdated += (s, e) => trilist.BooleanInput[digitalJoin].BoolValue = item.IsSelected;
      }

      // device info
      ModelFeedback.LinkInputSig(trilist.StringInput[joinMap.Model.JoinNumber]);
      DeviceInfoChanged += (d, a) => SetDeviceInfoJoins(trilist, joinMap);

      UpdateBridge(trilist, joinMap, inputCount);

      trilist.OnlineStatusChange += (o, a) =>
      {
        if (!a.DeviceOnLine) return;
        UpdateBridge(trilist, joinMap, inputCount);
      };
    }

    private void UpdateBridge(BasicTriList trilist, GenelecSmartIpBridgeJoinMap joinMap, int inputCount)
    {
      trilist.SetString(joinMap.DeviceName.JoinNumber, Name);
      trilist.UShortInput[joinMap.CommunicationStatus.JoinNumber].UShortValue = (ushort)monitor.Status;

      for (var i = 0; i < inputCount; i++)
      {
        trilist.SetString((uint)(joinMap.InputNames.JoinNumber + i), inputOrder[i].Name);
        trilist.BooleanInput[(uint)(joinMap.InputSelect.JoinNumber + i)].BoolValue = inputOrder[i].IsSelected;
      }

      SetDeviceInfoJoins(trilist, joinMap);

      monitor.IsOnlineFeedback.FireUpdate();
      PowerIsOnFeedback.FireUpdate();
      PowerIsOffFeedback.FireUpdate();
      VolumeLevelFeedback.FireUpdate();
      FireMuteFeedbacks();
      CurrentInputIndexFeedback.FireUpdate();
      CurrentInputNameFeedback.FireUpdate();
      ModelFeedback.FireUpdate();
    }

    private void SetDeviceInfoJoins(BasicTriList trilist, GenelecSmartIpBridgeJoinMap joinMap)
    {
      var info = DeviceInfo;
      trilist.SetString(joinMap.SerialNumber.JoinNumber, info.SerialNumber ?? string.Empty);
      trilist.SetString(joinMap.FirmwareVersion.JoinNumber, info.FirmwareVersion ?? string.Empty);
      trilist.SetString(joinMap.MacAddress.JoinNumber, info.MacAddress ?? string.Empty);
      trilist.SetString(joinMap.IpAddress.JoinNumber, info.IpAddress ?? string.Empty);
    }

    #endregion

    /// <summary>
    /// The dB range the 0-65535 volume scale spans; immutable so it can be swapped in one write
    /// </summary>
    private sealed class VolumeRange
    {
      public VolumeRange(double minDb, double maxDb)
      {
        MinDb = minDb;
        MaxDb = maxDb;
      }

      public double MinDb { get; private set; }

      public double MaxDb { get; private set; }
    }
  }
}
