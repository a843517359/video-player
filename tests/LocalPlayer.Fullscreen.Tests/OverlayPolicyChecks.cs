using LocalPlayer.Infrastructure;

internal static class OverlayPolicyChecks
{
    public static IReadOnlyList<(string Name, Action Test)> Cases =>
    [
        ("Overlay policy stays inactive before enter and after exit", () =>
        {
            FullscreenOverlayVisibilityPolicy policy = new();
            policy.Show(0);
            policy.Toggle(0, false);
            policy.Evaluate(0, true, true, true, true);
            Require(!policy.IsVisible, "Inactive policy unexpectedly revealed controls.");
            policy.Enter(0);
            policy.Exit();
            policy.Resume(1000);
            policy.BeginDrag(1000);
            policy.Evaluate(1000, true, true, true, false);
            Require(!policy.IsVisible && !policy.IsDragging, "Exited policy unexpectedly reactivated.");
        }),
        ("Automatic controls hide at the 2600 ms idle deadline", () =>
        {
            FullscreenOverlayVisibilityPolicy policy = Enter(1000);
            Evaluate(policy, 3599);
            Require(policy.IsVisible, "Controls hid before the deadline.");
            Evaluate(policy, 3600);
            Require(!policy.IsVisible && !policy.IsManuallyHidden, "Idle hiding must be automatic, not manual.");
        }),
        ("Ordinary in-viewport movement reveals automatically hidden controls", () =>
        {
            FullscreenOverlayVisibilityPolicy policy = Enter(0);
            Evaluate(policy, 3000);
            policy.Evaluate(4000, true, true, false, false);
            Require(policy.IsVisible, "Ordinary movement did not reveal automatic controls.");
            Evaluate(policy, 6599);
            Require(policy.IsVisible, "Movement did not restart the inactivity deadline.");
        }),
        ("Pointer movement outside the video neither reveals controls nor refreshes idle time", () =>
        {
            FullscreenOverlayVisibilityPolicy policy = Enter(0);
            policy.Evaluate(2000, true, false, false, false);
            Evaluate(policy, 2600);
            policy.Evaluate(4000, true, false, false, false);
            Require(!policy.IsVisible, "Movement on another monitor affected the overlay.");
        }),
        ("Manual hiding ignores ordinary pointer motion and hover state", () =>
        {
            FullscreenOverlayVisibilityPolicy policy = Enter(0);
            policy.HideManually(false);
            policy.Evaluate(100, true, true, false, false);
            policy.Evaluate(5000, true, true, false, true);
            Require(!policy.IsVisible && policy.IsManuallyHidden, "Ordinary movement undid a manual hide.");
        }),
        ("H toggle explicitly restores manually hidden controls", () =>
        {
            FullscreenOverlayVisibilityPolicy policy = Enter(0);
            policy.Toggle(100, false);
            Require(!policy.IsVisible && policy.IsManuallyHidden, "First H toggle must hide manually.");
            policy.Toggle(200, false);
            Require(policy.IsVisible && !policy.IsManuallyHidden, "Second H toggle must explicitly reveal controls.");
            Evaluate(policy, 2799);
            Require(policy.IsVisible, "Explicit reveal must restart the deadline.");
        }),
        ("A hide click already at the bottom edge cannot immediately rebound", () =>
        {
            FullscreenOverlayVisibilityPolicy policy = Enter(0);
            policy.HideManually(true);
            policy.Evaluate(100, true, true, true, false);
            policy.Evaluate(200, true, true, true, false);
            Require(!policy.IsVisible, "Remaining at the bottom edge immediately undid hiding.");
            policy.Evaluate(300, true, true, false, false);
            Require(!policy.IsVisible, "Leaving the bottom edge must arm, not reveal.");
            policy.Evaluate(400, true, true, true, false);
            Require(policy.IsVisible && !policy.IsManuallyHidden, "Bottom-edge reentry did not restore controls.");
        }),
        ("A stationary pointer is not a deliberate bottom-edge reentry", () =>
        {
            FullscreenOverlayVisibilityPolicy policy = Enter(0);
            policy.HideManually(false);
            policy.Evaluate(100, false, true, true, false);
            Require(!policy.IsVisible, "A stationary pointer undid manual hiding.");
            policy.Evaluate(200, true, false, true, false);
            Require(!policy.IsVisible, "An edge coordinate outside the viewport undid manual hiding.");
            policy.Evaluate(300, true, true, true, false);
            Require(policy.IsVisible, "A deliberate in-viewport bottom-edge movement was not recognized.");
        }),
        ("Deactivate and reactivate preserve a manual hide", () =>
        {
            FullscreenOverlayVisibilityPolicy policy = Enter(0);
            policy.HideManually(true);
            policy.Suspend();
            policy.Show(100);
            policy.Evaluate(200, true, true, false, false);
            policy.Resume(300);
            policy.Evaluate(400, true, true, false, false);
            Require(!policy.IsVisible && policy.IsManuallyHidden, "Reactivation cleared the user's manual hide.");
        }),
        ("Reactivation reveals automatically hidden controls without inheriting stale drag state", () =>
        {
            FullscreenOverlayVisibilityPolicy policy = Enter(0);
            policy.BeginDrag(100);
            policy.Suspend();
            Require(!policy.IsVisible && !policy.IsDragging, "Suspension left an active drag.");
            policy.Resume(1000);
            Require(policy.IsVisible && !policy.IsManuallyHidden, "Ordinary reactivation did not show controls.");
            Evaluate(policy, 3599);
            Require(policy.IsVisible, "Reactivation inherited an old timeout.");
        }),
        ("Dragging prevents autohide and completion starts a fresh timeout", () =>
        {
            FullscreenOverlayVisibilityPolicy policy = Enter(0);
            policy.BeginDrag(100);
            Evaluate(policy, 20000);
            Require(policy.IsVisible && policy.IsDragging, "An active drag was automatically hidden.");
            policy.EndDrag(21000);
            Evaluate(policy, 23599);
            Require(policy.IsVisible && !policy.IsDragging, "Drag completion did not restart the timeout.");
            Evaluate(policy, 23600);
            Require(!policy.IsVisible, "Controls did not hide after the post-drag deadline.");
        }),
        ("Hover and active interaction keep visible controls alive", () =>
        {
            FullscreenOverlayVisibilityPolicy policy = Enter(0);
            policy.Evaluate(10000, false, true, false, true);
            Require(policy.IsVisible, "Active interaction was hidden.");
            Evaluate(policy, 12599);
            Require(policy.IsVisible, "Interaction did not refresh the deadline.");
            Evaluate(policy, 12600);
            Require(!policy.IsVisible, "Interaction left controls visible indefinitely.");
        }),
        ("Manual hide interrupts dragging and late drag completion cannot reveal it", () =>
        {
            FullscreenOverlayVisibilityPolicy policy = Enter(0);
            policy.BeginDrag(10);
            policy.HideManually(false);
            policy.EndDrag(100);
            Evaluate(policy, 5000);
            Require(!policy.IsVisible && policy.IsManuallyHidden && !policy.IsDragging, "A late drag event undid manual hiding.");
        }),
        ("A new fullscreen session resets manual hiding and stale interaction state", () =>
        {
            FullscreenOverlayVisibilityPolicy policy = Enter(0);
            policy.HideManually(true);
            policy.Exit();
            policy.Exit();
            policy.Enter(10000);
            Require(policy.IsVisible && !policy.IsManuallyHidden && !policy.IsDragging, "New fullscreen session inherited old hidden state.");
            Evaluate(policy, 12599);
            Require(policy.IsVisible, "New session inherited an old timeout.");
        }),
    ];

    private static FullscreenOverlayVisibilityPolicy Enter(long now)
    {
        FullscreenOverlayVisibilityPolicy policy = new();
        policy.Enter(now);
        return policy;
    }

    private static void Evaluate(FullscreenOverlayVisibilityPolicy policy, long now) => policy.Evaluate(now, false, true, false, false);
    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
