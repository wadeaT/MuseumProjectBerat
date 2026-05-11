using UnityEngine;

/// <summary>
/// NON-ADAPTIVE HIGHLIGHT POLICY — Control group only.
///
/// In the engagement-aware-highlighting study the Control group must receive
/// perceptual highlights at a comparable rate to the Adaptive group, but
/// without using engagement signals to decide WHEN to fire. This policy
/// provides the "dumb" trigger logic: a fixed room-dwell timer plus the
/// shared global cooldown enforced by AgentAttentionDirector.
///
/// Trigger contract:
///   • Player has been in the current room ≥ fixedRoomDwellBeforeHighlight seconds
///   • AgentAttentionDirector.CanFireNow() (cooldown elapsed, not already active)
///   • A target is selectable in the current room
///
/// When all three hold, this script calls
///   AgentAttentionDirector.TryHighlight(currentRoom, n, level,
///       triggerReason: "fixed_room_dwell",
///       highlightMode:  "non_adaptive");
///
/// Engagement is still tracked + logged in the Control group (for post-hoc
/// comparability) but it is NEVER read by this policy. Only the dwell timer
/// and the global cooldown gate the trigger.
///
/// Design notes:
///   • Lives as a separate MonoBehaviour so the Control logic is not entangled
///     with MuseumAgentController. The controller is fully disabled for the
///     Control group; this script is what runs instead.
///   • Subscribes to room-change notifications (RoomTimer →
///     NotifyRoomChanged) the same way MuseumAgentController does. The dwell
///     timer resets when the player enters a new room.
///   • Reads engagement level only to ATTACH it to the log for descriptive
///     analysis (engagementLevelAtTrigger). The trigger decision itself is
///     dwell + cooldown.
///   • Does NOT touch NavMesh, the avatar, speech bubble, GPT, or the panel —
///     the perceptual highlight is the only intervention surface.
/// </summary>
public class NonAdaptiveHighlightPolicy : MonoBehaviour
{
    public static NonAdaptiveHighlightPolicy Instance { get; private set; }

    [Header("Trigger Timing (Control group only)")]
    [Tooltip("Seconds the player must remain in the current room before a non-adaptive highlight is allowed. Resets on room change. Combined with AgentAttentionDirector's global cooldown, this paces the cue at a rate comparable to the Adaptive group.")]
    public float fixedRoomDwellBeforeHighlight = 20f;

    [Tooltip("Optional acclimation delay at session start. Suppresses any non-adaptive highlight until this many seconds have elapsed since enable, regardless of room dwell. Mirrors the SessionPhaseManager acclimation gate the controller uses.")]
    public float sessionAcclimationSeconds = 120f;

    [Tooltip("Hard cap on how many highlights this policy will fire in a session. Mirrors maxInterventionsPerSession on the controller so the two groups can fire roughly the same number of cues.")]
    public int maxHighlightsPerSession = 15;

    [Header("Debug")]
    public bool showDebugLogs = true;

    // ── Runtime state ──────────────────────────────────────────────────────────
    private string currentRoom = "";
    private float roomEnterTime = 0f;
    private float sessionStartTime = 0f;
    private int highlightCount = 0;
    private bool hasFiredForCurrentRoom = false;

    // ============================================================================
    // UNITY LIFECYCLE
    // ============================================================================

    void Awake()
    {
        if (Instance == null)
        {
            Instance = this;
            DontDestroyOnLoad(gameObject);
        }
        else
        {
            Destroy(gameObject);
            return;
        }
    }

    void Start()
    {
        sessionStartTime = Time.time;
        roomEnterTime = Time.time;

        // This policy only runs for the Control group. AdaptiveFull triggers
        // come from MuseumAgentController; legacy NoAgent / StaticAgent fall
        // through here too and are correctly disabled.
        if (ExperimentConditionManager.Instance != null &&
            !ExperimentConditionManager.Instance.ShouldRunControlHighlightLoop)
        {
            if (showDebugLogs)
            {
                string cond = ExperimentConditionManager.Instance.condition.ToString();
                Debug.Log($"[NonAdaptiveHighlightPolicy] Disabled — condition={cond} is not Control. The Adaptive group fires highlights from MuseumAgentController instead.");
            }
            enabled = false;
        }
    }

    void Update()
    {
        if (AgentAttentionDirector.Instance == null) return;

        // Acclimation gate — match the controller's session-warmup behaviour so
        // both groups have a comparable "no-fire" window at the start.
        if (Time.time - sessionStartTime < sessionAcclimationSeconds) return;

        // Only one highlight per room — once we've fired in this room, wait
        // for a room change. This complements (does not replace) the global
        // cooldown enforced inside AgentAttentionDirector.
        if (hasFiredForCurrentRoom) return;

        if (highlightCount >= maxHighlightsPerSession) return;

        if (string.IsNullOrEmpty(currentRoom)) return;

        // Room dwell gate — must have been in the same room for at least
        // fixedRoomDwellBeforeHighlight seconds.
        float dwell = Time.time - roomEnterTime;
        if (dwell < fixedRoomDwellBeforeHighlight) return;

        // Global cooldown gate — shared with the Adaptive policy so cue
        // frequency is comparable across groups.
        if (!AgentAttentionDirector.Instance.CanFireNow())
        {
            // The director already debug-logged why; stay quiet here to avoid
            // log spam every frame while the cooldown ticks down.
            return;
        }

        // All gates passed — fire the non-adaptive highlight.
        EngagementLevel level = EngagementClassifier.Instance != null
            ? EngagementClassifier.Instance.GetEngagementLevel()
            : EngagementLevel.Neutral;

        int interventionNumber = highlightCount + 1;

        string target = AgentAttentionDirector.Instance.TryHighlight(
            currentRoom: currentRoom,
            interventionNumber: interventionNumber,
            engagementLevel: level,
            triggerReason: "fixed_room_dwell",
            highlightMode: "non_adaptive");

        if (!string.IsNullOrEmpty(target))
        {
            highlightCount++;
            hasFiredForCurrentRoom = true;

            if (showDebugLogs)
            {
                Debug.Log($"[NonAdaptiveHighlightPolicy] Fired non-adaptive highlight #{interventionNumber}: room={currentRoom} target=\"{target}\" dwell={dwell:F1}s engagement={level}");
            }
        }
        else
        {
            // Director declined (no eligible target in current room). Don't
            // mark hasFiredForCurrentRoom — let us try again on the next
            // Update once a target becomes selectable. The global cooldown
            // gate and the dwell gate above prevent spamming.
            if (showDebugLogs && Time.frameCount % 120 == 0)
                Debug.Log("[HighlightPolicy] Highlight skipped: no eligible target in current room");
        }
    }

    // ============================================================================
    // ROOM-CHANGE NOTIFICATION (called from RoomTimer)
    // ============================================================================

    /// <summary>
    /// Called by RoomTimer.NotifyTrackersOfRoomChange when the player enters a
    /// new room. Resets the dwell timer and the per-room fire flag.
    /// </summary>
    public void OnRoomChanged(string newRoom)
    {
        if (string.IsNullOrEmpty(newRoom)) return;
        if (newRoom == currentRoom) return;

        // Cancel any active highlight when the user changes room — we do this
        // even though the AgentAttentionDirector's MuseumAgentController-side
        // notifier already does it, so the Control group still gets a clean
        // cancel when the controller is disabled.
        if (AgentAttentionDirector.Instance != null)
        {
            AgentAttentionDirector.Instance.NotifyRoomChanged(newRoom);
        }

        currentRoom = newRoom;
        roomEnterTime = Time.time;
        hasFiredForCurrentRoom = false;

        if (showDebugLogs)
            Debug.Log($"[NonAdaptiveHighlightPolicy] Room changed → {newRoom} (dwell timer reset)");
    }

    // ============================================================================
    // PUBLIC ACCESSORS (for debug + tests)
    // ============================================================================

    public int GetHighlightCount() => highlightCount;
    public string GetCurrentRoom() => currentRoom;
    public float GetCurrentDwellSeconds() => Time.time - roomEnterTime;
    public bool HasFiredForCurrentRoom() => hasFiredForCurrentRoom;
}
