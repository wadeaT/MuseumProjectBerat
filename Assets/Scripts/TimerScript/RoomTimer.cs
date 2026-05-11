using UnityEngine;

[RequireComponent(typeof(Collider))]
public class RoomTimer : MonoBehaviour
{
    public string roomId;
    public TimerUI timerUI;

    [Header("Room Discovery Popup")]
    [Tooltip("Shown at the top of the discovery popup, e.g. 'Hall of Antiquities'")]
    public string roomDisplayName;
    [Tooltip("Short 1–2 sentence blurb shown under the room name")]
    [TextArea(2, 4)] public string roomDescription;
    [Tooltip("Optional avatar sprite — leave empty to hide the avatar image")]
    public Sprite avatarSprite;

    private float enterTime;
    private bool inside;

    void OnTriggerEnter(Collider other)
    {
        if (inside || !other.CompareTag("Player")) return;
        inside = true;
        enterTime = Time.time;

        if (timerUI) timerUI.StartTimer();

        // ✅ NEW: Notify all trackers of room change
        NotifyTrackersOfRoomChange();

        Debug.Log($"Entered {roomId}");
    }

    void OnTriggerExit(Collider other)
    {
        if (!inside || !other.CompareTag("Player")) return;
        inside = false;

        float timeSpent = Time.time - enterTime;
        if (timerUI) timerUI.StopTimer();

        Debug.Log($"Exited {roomId} after {timeSpent:F2}s");
        RoomTimerManager.Instance.ReportRoomTime(roomId, timeSpent);
    }

    // ✅ NEW METHOD: Notify all trackers when room changes
    void NotifyTrackersOfRoomChange()
    {
        // Notify HandProximityTracker
        if (HandProximityTracker.Instance != null)
        {
            HandProximityTracker.Instance.SetCurrentRoom(roomId);
        }

        // Notify HeadTrackingAnalyzer
        if (HeadTrackingAnalyzer.Instance != null)
        {
            HeadTrackingAnalyzer.Instance.SetCurrentRoom(roomId);
        }

        // Notify CuriosityTracker
        if (CuriosityTracker.Instance != null)
        {
            CuriosityTracker.Instance.OnRoomEntered(roomId);
        }

        // Notify AI Agent (Adaptive group) — controller is disabled for the
        // Control group so this is a no-op there.
        if (MuseumAgentController.Instance != null)
        {
            MuseumAgentController.Instance.OnRoomChanged(roomId);
        }

        // Notify NonAdaptiveHighlightPolicy (Control group). Disabled for the
        // Adaptive group so this is a no-op there. Either way, exactly one of
        // these two paths is live in any given session.
        if (NonAdaptiveHighlightPolicy.Instance != null)
        {
            NonAdaptiveHighlightPolicy.Instance.OnRoomChanged(roomId);
        }

        // Room discovery popup (first-time-only handled inside the UI)
        if (RoomDiscoveryUI.Instance != null)
        {
            string displayName = string.IsNullOrEmpty(roomDisplayName) ? roomId : roomDisplayName;
            RoomDiscoveryUI.Instance.ShowRoomDiscovery(roomId, displayName, roomDescription, avatarSprite);
        }

        Debug.Log($"🏛️ [RoomTimer] Notified trackers: Now in {roomId}");
    }
}