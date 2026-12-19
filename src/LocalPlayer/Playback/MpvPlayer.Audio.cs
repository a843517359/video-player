namespace LocalPlayer.Playback;

public sealed partial class MpvPlayer
{
    private readonly AudioController _audio;

    public bool AudioOutputFailed
    {
        get { lock (_gate) return _currentSession is not null && _audio.OutputFailed; }
    }

    /// <summary>Requested device ID. "auto" follows the system default device.</summary>
    public string CurrentAudioDevice
    {
        get { lock (_gate) return _audio.GetDevice(_initialized && !_disposed); }
    }

    /// <summary>Actual audio output driver, such as wasapi, rather than a hardware ID.</summary>
    public string CurrentAudioOutput
    {
        get { lock (_gate) return _initialized && !_disposed ? _audio.CurrentOutput : ""; }
    }

    public void SetAudioPreference(string? language, string? title)
    {
        lock (_gate) _audio.SetPreference(language, title);
    }

    public IReadOnlyList<AudioDeviceInfo> GetAudioDevices()
    {
        lock (_gate)
        {
            EnsureInitialized();
            return _audio.GetDevices();
        }
    }

    public IReadOnlyList<AudioTrackInfo> GetAudioTracks()
    {
        lock (_gate)
        {
            EnsureInitialized();
            return _audio.GetTracks();
        }
    }

    public void SelectAudioTrack(long id)
    {
        if (id < -1 || id == 0) throw new ArgumentOutOfRangeException(nameof(id));
        lock (_gate)
        {
            EnsureInitialized();
            _audio.SelectTrack(id);
        }
    }

    public void SetVolume(double volume)
    {
        EnsureFinite(volume, nameof(volume));
        lock (_gate)
        {
            EnsureInitialized();
            _audio.SetVolume(volume);
        }
    }

    public void SetAudioDevice(string device)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(device);
        if (device.Contains('\0')) throw new ArgumentException("音频设备名称无效。", nameof(device));
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _audio.SetDevice(device, _initialized, _currentSession);
        }
    }

    public void SetAudioChannelMode(string mode)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _audio.SetChannelMode(mode, _initialized);
        }
    }

    public void SetAudioDelay(double seconds)
    {
        EnsureFinite(seconds, nameof(seconds));
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _audio.SetDelay(seconds, _initialized);
        }
    }

    private void ResetAudioOutputState() => _audio.ResetFile();
    private void PrepareAudioTrack(PlaybackSession session) => _audio.PrepareTrack(session);
    private void CheckAudioOutput(PlayerSnapshot snapshot) => _audio.CheckOutput(snapshot);
    private void RefreshAudioChannelFilterCore() => _audio.RefreshChannelFilter(_currentSession);

    private void RefreshAudioChannelFilter()
    {
        lock (_gate) if (_initialized && !_disposed) RefreshAudioChannelFilterCore();
    }
}
