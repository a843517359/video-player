namespace LocalPlayer.Infrastructure;

/// <summary>
/// Serial, UI-independent visibility rules for the fullscreen controls.
/// Callers supply monotonic millisecond timestamps and pointer hit-test results.
/// </summary>
public sealed class FullscreenOverlayVisibilityPolicy
{
    private const long HideDelayMilliseconds = 2600;
    private bool active;
    private bool suspended;
    private bool bottomArmed;
    private long lastInteraction;

    public bool IsVisible { get; private set; }
    public bool IsManuallyHidden { get; private set; }
    public bool IsDragging { get; private set; }

    public void Enter(long now)
    {
        active = true;
        suspended = false;
        IsManuallyHidden = false;
        IsDragging = false;
        bottomArmed = true;
        Show(now);
    }

    public void Exit()
    {
        active = false;
        suspended = false;
        IsVisible = false;
        IsManuallyHidden = false;
        IsDragging = false;
        bottomArmed = false;
    }

    /// <summary>Explicitly reveal the controls, clearing a manual hide.</summary>
    public void Show(long now)
    {
        if (!active || suspended) return;
        IsVisible = true;
        IsManuallyHidden = false;
        bottomArmed = true;
        lastInteraction = now;
    }

    public void HideManually(bool pointerAtBottomEdge)
    {
        if (!active || suspended) return;
        IsVisible = false;
        IsManuallyHidden = true;
        IsDragging = false;
        // A hide click at the edge must not be undone by the very next poll.
        bottomArmed = !pointerAtBottomEdge;
    }

    public void Toggle(long now, bool pointerAtBottomEdge)
    {
        if (!active || suspended) return;
        if (IsVisible) HideManually(pointerAtBottomEdge);
        else Show(now);
    }

    public void BeginDrag(long now)
    {
        if (!active || suspended) return;
        Show(now);
        IsDragging = true;
    }

    public void EndDrag(long now)
    {
        IsDragging = false;
        if (active && !suspended && IsVisible)
            lastInteraction = now;
    }

    /// <summary>Hide while inactive without losing the user's manual hide.</summary>
    public void Suspend()
    {
        if (!active) return;
        suspended = true;
        IsVisible = false;
        IsDragging = false;
    }

    public void Resume(long now)
    {
        if (!active) return;
        suspended = false;
        if (!IsManuallyHidden) Show(now);
    }

    public void Evaluate(long now, bool pointerMoved, bool pointerInside, bool pointerAtBottomEdge, bool interacting)
    {
        if (!active || suspended) return;

        if (IsManuallyHidden)
        {
            if (!pointerInside || !pointerAtBottomEdge)
                bottomArmed = true;
            if (bottomArmed && pointerMoved && pointerInside && pointerAtBottomEdge)
                Show(now);
            return;
        }

        if (pointerMoved && pointerInside)
            Show(now);
        if (IsDragging || interacting)
        {
            if (IsVisible) lastInteraction = now;
            return;
        }
        if (IsVisible && now >= lastInteraction && now - lastInteraction >= HideDelayMilliseconds)
            IsVisible = false;
    }
}
