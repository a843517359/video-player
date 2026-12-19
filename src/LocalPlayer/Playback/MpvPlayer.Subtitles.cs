using System.Globalization;
using LocalPlayer.Subtitles;

namespace LocalPlayer.Playback;

public sealed partial class MpvPlayer : ISubtitlePlayback
{
    private bool _waitingForSubtitles;
    private long _subtitleRevision;
    private ulong _secondaryTextObserver;
    private ulong _overlaySizeObserver;
    private SubtitleStyleSettings? _secondaryStyle;
    private bool _usingSecondaryOverlay;
    private const string SecondaryOverlayId = "2197";

    void ISubtitlePlayback.AddSubtitleTrack(string path) => AddExistingSubtitle(path, select: false);
    void ISubtitlePlayback.SelectSubtitlePair(long primary, long secondary) => SelectSubtitlePair(primary, secondary);

    void ISubtitlePlayback.SetDelay(bool secondary, double seconds)
    {
        if (secondary) SetSecondarySubtitleDelay(seconds);
        else SetSubtitleDelay(seconds);
    }

    void ISubtitlePlayback.ApplyStyle(bool secondary, SubtitleStyleSettings? style)
    {
        if (secondary) ApplySecondaryStyle(style);
        else ApplySubtitleStyle(style ?? throw new ArgumentNullException(nameof(style)));
    }

    void ISubtitlePlayback.FinishSubtitleStartup(PlaybackSession session)
    {
        lock (_gate)
        {
            if (_waitingForSubtitles && IsCurrentSession(session)) SetPause(false);
        }
    }

    IReadOnlyList<SubtitleTrack> ISubtitlePlayback.GetSubtitleTracks()
    {
        lock (_gate)
        {
            EnsureInitialized();
            _subtitleTracksDirty = true;
            return ReadSubtitleTracks();
        }
    }

    // Read the other track inside the same lock as the change. A periodic
    // playback snapshot can predate one or more user actions.
    bool ISubtitlePlayback.ChangeSubtitleTrack(long id, bool secondary, out bool promoted)
    {
        lock (_gate)
        {
            EnsureInitialized();
            var currentPrimary = (long)ReadNumber("sid", -1);
            var currentSecondary = (long)ReadNumber("secondary-sid", -1);
            promoted = !secondary && id > 0 && id == currentSecondary;
            if (secondary && id > 0 && id == currentPrimary) return false;
            SelectSubtitlePair(secondary ? currentPrimary : id, secondary ? id : currentSecondary);
            return true;
        }
    }

    internal PlayerSnapshot ReadSubtitleSnapshot(PlayerSnapshot snapshot)
    {
        lock (_gate)
        {
            EnsureInitialized();
            return snapshot with
            {
                SubtitleTracks = ReadSubtitleTracks(),
                SelectedSubtitleId = (long)ReadNumber("sid", -1),
                SelectedSecondarySubtitleId = (long)ReadNumber("secondary-sid", -1),
                SubtitleRevision = _subtitleRevision
            };
        }
    }

    private void SelectSubtitlePair(long primary, long secondary)
    {
        lock (_gate)
        {
            EnsureInitialized();
            _subtitleRevision++;
            if (primary == secondary) secondary = -1;
            var previous = (long)ReadNumber("secondary-sid", -1);
            if (previous > 0 && previous != secondary) SelectSecondarySubtitle(-1);
            if ((long)ReadNumber("sid", -1) != primary) SelectSubtitle(primary);
            if (secondary > 0 && previous != secondary) SelectSecondarySubtitle(secondary);
            UpdateSecondaryRendering();
        }
    }

    internal void SetSecondarySubtitleDelay(double seconds)
    {
        EnsureFinite(seconds, nameof(seconds));
        ChangeProperty("secondary-sub-delay", Number(seconds));
    }

    // The native secondary decoder provides timing, seeking and encoding. Its
    // font/colour options are shared with the primary track, so draw only
    // explicitly customised text in a separate ASS overlay. Native ASS drawings
    // and bitmap tracks stay native unless the user opts into plain ASS text.
    internal void ApplySecondaryStyle(SubtitleStyleSettings? style)
    {
        lock (_gate)
        {
            _secondaryStyle = style?.Normalize();
            if (_initialized && !_disposed) UpdateSecondaryRendering();
        }
    }

    private void ObserveSecondaryText(ref ulong observer)
    {
        _secondaryTextObserver = observer++;
        _overlaySizeObserver = observer++;
        _engine.ObserveProperty(_secondaryTextObserver, "secondary-sub-text", 0, "监听第二字幕");
        _engine.ObserveProperty(_overlaySizeObserver, "osd-dimensions", 0, "监听画面尺寸");
    }

    private void UpdateSecondaryRendering()
    {
        var id = (long)ReadNumber("secondary-sid", -1);
        var codec = id > 0 ? ReadSubtitleTracks().FirstOrDefault(item => item.Id == id)?.Codec : null;
        var custom = _secondaryStyle is not null && codec switch
        {
            "subrip" or "srt" or "webvtt" or "mov_text" or "text" or "microdvd" or "sami" => true,
            "ass" or "ssa" => _secondaryStyle.OverrideAssStyles,
            _ => false
        };
        if (!custom)
        {
            ClearSecondaryOverlay();
            return;
        }
        if (!_usingSecondaryOverlay)
        {
            SetProperty("secondary-sub-visibility", "no");
            _usingSecondaryOverlay = true;
        }
        RefreshSecondaryOverlay();
    }

    private void ClearSecondaryOverlay()
    {
        if (!_usingSecondaryOverlay) return;
        SetProperty("secondary-sub-visibility", "yes");
        _usingSecondaryOverlay = false;
        CommandCore("osd-overlay", SecondaryOverlayId, "none", "");
    }

    private void RefreshSecondaryOverlay()
    {
        if (!_usingSecondaryOverlay || _secondaryStyle is null || !_initialized || _disposed) return;
        try
        {
            var text = ReadString("secondary-sub-text");
            if (string.IsNullOrWhiteSpace(text))
            {
                CommandCore("osd-overlay", SecondaryOverlayId, "none", "");
                return;
            }

            var width = ReadNumber("osd-width");
            var height = ReadNumber("osd-height");
            var virtualWidth = width > 0 && height > 0 ? (int)Math.Round(width * 720 / height) : 1280;
            var line = SecondaryAssLine(_secondaryStyle, text, virtualWidth);
            CommandCore("osd-overlay", SecondaryOverlayId, "ass-events", line,
                virtualWidth.ToString(CultureInfo.InvariantCulture), "720");
        }
        catch (InvalidOperationException ex)
        {
            // A renderer that cannot draw the overlay must still show the text.
            try { ClearSecondaryOverlay(); } catch (InvalidOperationException) { }
            _errors.Enqueue(new PlaybackFailure(_currentSession, "第二字幕已尝试恢复原始样式：" + ex.Message) { IsFatal = false });
        }
    }

    private static string SecondaryAssLine(SubtitleStyleSettings style, string text, int width)
    {
        static string Color(string hex, int component)
        {
            var opacity = hex.Length == 9 ? Convert.ToByte(hex.Substring(1, 2), 16) : 255;
            return $"\\{component}c&H{hex[^2..]}{hex[^4..^2]}{hex[^6..^4]}&\\{component}a&H{255 - opacity:X2}&";
        }
        // Never interpret plain subtitle contents or font names as ASS tags.
        var font = style.FontFamily.Replace("\\", "").Replace("{", "").Replace("}", "");
        var plain = text.Replace("\\", "\\\u200B").Replace("{", "\\{").Replace("}", "\\}").ReplaceLineEndings("\\N");
        var upper = style.VerticalPosition <= 50;
        var y = 10 + 7 * style.VerticalPosition;
        var tags = $"\\an{(upper ? 8 : 2)}\\pos({width / 2},{Number(y)})\\fn{font}\\fs{Number(style.FontSize)}" +
            $"\\b{(style.Bold ? 1 : 0)}\\shad0\\bord{Number(style.OutlineSize)}" +
            Color(style.TextColor, 1) + Color(style.OutlineColor, 3);
        return "{" + tags + "}" + plain;
    }
}
