using System.Collections;
using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// AGENT ATTENTION DIRECTOR — Perceptual highlight subsystem.
///
/// In the current engagement-aware-highlighting study this is the ONLY user-
/// facing intervention surface. Both groups call into it through the same API;
/// they only differ in *who* triggers it:
///
///   • Adaptive group → MuseumAgentController (engagement-driven)
///   • Control group  → NonAdaptiveHighlightPolicy (timer + room dwell)
///
/// What this director owns:
///   1. Glow the target via its GuidedHighlight component.
///   2. Hold the highlight for [highlightMinDuration, highlightMaxDuration],
///      dismissing early on user gaze (≥ targetLookDotThreshold for
///      gazeToDismissSeconds), interaction, or room change.
///   3. Track follow-through (gaze + open + latency) over a 15s window.
///   4. Write paired Firebase rows: highlightIntervention + highlightFollowThrough.
///
/// What this director DOES NOT do (deliberate, current study):
///   • Does NOT show a speech bubble. The avatar surface is retired.
///   • Does NOT cosmetically rotate the agent. The agent is invisible.
///   • Does NOT touch NavMeshAgent destinations or paths.
///   • Does NOT modify EngagementClassifier or scoring.
///
/// Place a single instance in the scene — it is a singleton and DontDestroyOnLoad.
/// </summary>
public class AgentAttentionDirector : MonoBehaviour
{
    public static AgentAttentionDirector Instance { get; private set; }

    // ============================================================================
    // CONFIGURATION
    // ============================================================================

    [Header("Selection Gates")]
    [Tooltip("Maximum distance (metres) from the user's head to a candidate target. Anything farther is rejected — the perceptual cue is useless if the target is in another room or out of sight.")]
    public float maxTargetDistance = 6f;

    [Tooltip("Minimum distance (metres) from the user's head to a candidate target. Too-close targets are ignored — the user is probably already attending to them.")]
    public float minTargetDistance = 0.6f;

    [Header("Selection Scoring")]
    [Tooltip("Bonus weight for a target the user has not opened in this session. Highest-priority signal — we'd rather direct attention to something new than re-highlight what was just seen.")]
    public float notYetInteractedBonus = 100f;

    [Tooltip("Bonus weight for a target whose roomID matches the user's current room (HiddenCard.roomID). InteractiveObjects don't carry roomID — for them the distance gate serves as the implicit room filter.")]
    public float roomMatchBonus = 50f;

    [Tooltip("Penalty per metre of distance — closer targets are preferred. score -= distance * distancePenalty.")]
    public float distancePenalty = 5f;

    [Header("Persistent Highlight Lifecycle")]
    [Tooltip("Minimum seconds a highlight stays visible. Protects against the cue disappearing before the user has had a chance to notice it.")]
    public float highlightMinDuration = 4f;

    [Tooltip("Hard upper bound on how long the highlight visual stays active. After this elapses the visual is dismissed regardless of gaze/interaction.")]
    public float highlightMaxDuration = 15f;

    [Tooltip("Once the user has accumulated this many continuous-ish seconds of looking at the target (head-dot ≥ targetLookDotThreshold), the highlight is dismissed — but only after highlightMinDuration has elapsed.")]
    public float gazeToDismissSeconds = 1.5f;

    [Tooltip("Head-to-target dot threshold above which the user is considered 'looking at' the target. 0.85 ≈ 32° cone — empirically tight enough to mean 'attending' rather than 'in peripheral vision'.")]
    public float targetLookDotThreshold = 0.85f;

    [Header("Global Cooldown (shared across both policies)")]
    [Tooltip("Lower bound (seconds) on the global cooldown after the last highlight ends, before another highlight may fire. Used by both Control and Adaptive policies so cue frequency is comparable across groups. The actual per-trigger cooldown is sampled uniformly in [globalHighlightCooldownMin, globalHighlightCooldownMax].")]
    public float globalHighlightCooldownMin = 60f;

    [Tooltip("Upper bound (seconds) on the global cooldown. See globalHighlightCooldownMin.")]
    public float globalHighlightCooldownMax = 90f;

    [Header("Follow-Through Window")]
    [Tooltip("Seconds after the highlight starts during which we record whether the user engaged the target. The visual may be dismissed earlier; the behavioural tracking continues until this window ends.")]
    public float followThroughWindow = 15f;

    [Tooltip("Total seconds inside the window during which the head-dot must exceed targetLookDotThreshold to count as a follow-through 'gaze'. Sums across the window — does not need to be continuous.")]
    public float gazeRequiredSeconds = 1.5f;

    [Header("Debug")]
    public bool showDebugLogs = true;

    // ============================================================================
    // STATE
    // ============================================================================

    private float lastHighlightEndTime = -1000f;
    private float currentCooldownDuration = 0f;
    private bool isHighlightActive = false;
    private GuidedHighlight currentTarget;
    private string currentTargetId = "";
    private string currentTargetType = "";
    private string currentTargetName = "";
    private string currentRoomId = "";
    private string currentTriggerReason = "";
    private string currentHighlightMode = "";
    private EngagementLevel currentEngagementAtTrigger = EngagementLevel.Neutral;
    private float currentHighlightStartTime;
    private int currentInterventionNumber = -1;

    // Follow-through tracking — reset at the start of every highlight.
    private Coroutine highlightLifecycleCoroutine;
    private Coroutine followThroughCoroutine;
    private bool followUserOpenedTarget = false;
    private bool followUserGazedAtTarget = false;
    private float followLatencyToInteraction = float.NaN;
    private float followGazeAccumulatedSeconds = 0f;

    // Subscriptions — tracked so we can detach cleanly and re-subscribe if the
    // singletons spin up after our Start (scene order isn't guaranteed).
    private bool subscribedToObjectInfo = false;
    private bool subscribedToCardDiscovery = false;

    // Per-session interaction memory — drives the "not yet interacted" bonus.
    private readonly HashSet<string> openedObjectIds = new HashSet<string>();
    private readonly HashSet<string> openedCardIds = new HashSet<string>();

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
        TrySubscribePanelEvents();
    }

    void Update()
    {
        // Late subscription — ObjectInfoUI / CardDiscoveryUI singletons may
        // come online after this director's Start runs.
        if (!subscribedToObjectInfo || !subscribedToCardDiscovery)
            TrySubscribePanelEvents();
    }

    void OnDestroy()
    {
        if (subscribedToObjectInfo && ObjectInfoUI.Instance != null)
        {
            ObjectInfoUI.Instance.OnPanelClosed -= OnObjectPanelClosed;
            ObjectInfoUI.Instance.OnPanelOpened -= OnObjectPanelOpened;
        }
        if (subscribedToCardDiscovery && CardDiscoveryUI.Instance != null)
        {
            CardDiscoveryUI.Instance.OnCardClosed -= OnCardClosed;
            CardDiscoveryUI.Instance.OnCardOpened -= OnCardOpened;
        }
    }

    // ============================================================================
    // PUBLIC API — called by the active highlight policy
    // ============================================================================

    /// <summary>
    /// Returns true if the global cooldown has elapsed AND no highlight is
    /// currently active. Both Control and Adaptive policies should consult
    /// this before sampling targets so we don't waste a SelectTarget pass on
    /// a moment we couldn't have fired anyway.
    /// </summary>
    public bool CanFireNow()
    {
        if (isHighlightActive) return false;
        if (Time.time < lastHighlightEndTime + currentCooldownDuration) return false;
        return true;
    }

    public bool IsHighlightActive => isHighlightActive;

    /// <summary>
    /// Try to fire a perceptual highlight. Returns the chosen target's display
    /// name when a highlight was successfully started, or null if the director
    /// declined (cooldown, no eligible target, already running).
    ///
    /// `triggerReason` and `highlightMode` are written verbatim into the Firebase
    /// `highlightIntervention` row so analysis can split adaptive vs. non-adaptive
    /// trigger sources without inferring the policy from the condition field.
    ///
    /// Expected values:
    ///   triggerReason  ∈ {"static_timer", "fixed_room_dwell",
    ///                     "neutral_curiosity",
    ///                     "disengaged_recovery", "highly_disengaged_recovery"}
    ///   highlightMode  ∈ {"non_adaptive", "adaptive", "recovery"}
    /// </summary>
    public string TryHighlight(
        string currentRoom,
        int interventionNumber,
        EngagementLevel engagementLevel,
        string triggerReason,
        string highlightMode)
    {
        if (Time.time < lastHighlightEndTime + currentCooldownDuration)
        {
            float remaining = (lastHighlightEndTime + currentCooldownDuration) - Time.time;
            Debug.Log($"[HighlightPolicy] Highlight skipped: cooldown active ({remaining:F1}s remaining)");
            return null;
        }

        if (isHighlightActive)
        {
            Debug.Log("[HighlightPolicy] Highlight skipped: already active");
            return null;
        }

        GuidedHighlight target = SelectTarget(currentRoom);
        if (target == null)
        {
            Debug.Log("[HighlightPolicy] Highlight skipped: no eligible target in current room");
            return null;
        }

        string displayName = target.GetDisplayName();
        string targetId = ResolveTargetId(target);
        string targetType = ResolveTargetType(target);

        StartHighlight(
            target, targetId, targetType, displayName,
            currentRoom, interventionNumber, engagementLevel,
            triggerReason ?? "", highlightMode ?? "");
        return displayName;
    }

    /// <summary>
    /// Called when the user changes room. Cancels any active highlight and
    /// flushes the follow-through row early so we don't have a dangling
    /// intervention.
    ///
    /// Same-room re-triggers (user briefly steps out of and back into the
    /// same room, or any caller re-fires the room notification with the
    /// same room name) are ignored: the highlighted target is still in the
    /// room the user is in, so cancelling would be wrong.
    /// </summary>
    public void NotifyRoomChanged(string newRoom)
    {
        if (!isHighlightActive) return;

        if (!string.IsNullOrEmpty(newRoom) && newRoom == currentRoomId)
        {
            if (showDebugLogs)
                Debug.Log($"[AgentAttentionDirector] Same-room re-trigger ({newRoom}) — highlight kept active");
            return;
        }

        if (showDebugLogs)
            Debug.Log($"[AgentAttentionDirector] Cancelling highlight — user changed room to {newRoom}");
        CancelActiveHighlight(reason: "room_changed");
    }

    // ============================================================================
    // TARGET SELECTION
    // ============================================================================

    GuidedHighlight SelectTarget(string currentRoom)
    {
        Vector3 headPos = ResolveHeadPosition();

        GuidedHighlight best = null;
        float bestScore = float.MinValue;

        // Enumerate every GuidedHighlight in the scene. O(n) over the (small)
        // set of designer-tagged artifacts — fine for a one-shot selection that
        // fires at most once every 60-90s.
        GuidedHighlight[] candidates = FindObjectsByType<GuidedHighlight>(FindObjectsSortMode.None);

        foreach (var c in candidates)
        {
            if (c == null) continue;
            if (!c.agentTargetable) continue;
            if (!c.gameObject.activeInHierarchy) continue;

            float distance = Vector3.Distance(headPos, c.transform.position);
            if (distance > maxTargetDistance) continue;
            if (distance < minTargetDistance) continue;

            float score = -(distance * distancePenalty);

            HiddenCard hc = c.GetComponent<HiddenCard>();
            if (hc != null && !string.IsNullOrEmpty(hc.roomID) && hc.roomID == currentRoom)
                score += roomMatchBonus;

            string targetId = ResolveTargetId(c);
            bool alreadyOpened;
            if (hc != null)
                alreadyOpened = openedCardIds.Contains(hc.cardID) || hc.IsDiscovered();
            else
                alreadyOpened = openedObjectIds.Contains(targetId);

            if (!alreadyOpened) score += notYetInteractedBonus;

            if (score > bestScore)
            {
                bestScore = score;
                best = c;
            }
        }

        if (showDebugLogs && best != null)
            Debug.Log($"[AgentAttentionDirector] Selected target '{best.GetDisplayName()}' with score {bestScore:F1} (from {candidates.Length} candidates)");

        return best;
    }

    // ============================================================================
    // HIGHLIGHT EXECUTION
    // ============================================================================

    void StartHighlight(
        GuidedHighlight target,
        string targetId,
        string targetType,
        string displayName,
        string currentRoom,
        int interventionNumber,
        EngagementLevel engagementLevel,
        string triggerReason,
        string highlightMode)
    {
        currentTarget = target;
        currentTargetId = targetId;
        currentTargetType = targetType;
        currentTargetName = displayName;
        currentRoomId = currentRoom ?? "";
        currentTriggerReason = triggerReason;
        currentHighlightMode = highlightMode;
        currentEngagementAtTrigger = engagementLevel;
        currentInterventionNumber = interventionNumber;
        currentHighlightStartTime = Time.time;
        isHighlightActive = true;

        followUserOpenedTarget = false;
        followUserGazedAtTarget = false;
        followLatencyToInteraction = float.NaN;
        followGazeAccumulatedSeconds = 0f;

        // 1. Visual highlight on the target itself. Use the configured max
        //    duration as a hard ceiling — the lifecycle coroutine will dismiss
        //    early via HideHighlight() once the gaze/interaction/min-duration
        //    contract is satisfied.
        target.ShowHighlight(highlightMaxDuration);

        // 2. Firebase log: highlight intervention row. Includes triggerReason +
        //    highlightMode so analysis can split policies cleanly.
        AgentFirebaseLogger.LogHighlightIntervention(
            targetName: displayName,
            targetType: targetType,
            roomId: currentRoom,
            engagementLevel: engagementLevel,
            triggerReason: triggerReason,
            highlightMode: highlightMode,
            interventionNumber: interventionNumber);

        // 3. Begin the persistent-highlight lifecycle (handles min duration, gaze
        //    dismiss, max duration cap) and the parallel follow-through tracking.
        if (highlightLifecycleCoroutine != null) StopCoroutine(highlightLifecycleCoroutine);
        highlightLifecycleCoroutine = StartCoroutine(HighlightLifecycleRoutine());

        if (followThroughCoroutine != null) StopCoroutine(followThroughCoroutine);
        followThroughCoroutine = StartCoroutine(FollowThroughRoutine(interventionNumber));

        // [HighlightPolicy] tagged log per spec — one of the standard messages.
        string policyTag = ResolvePolicyTagForLog(triggerReason, highlightMode);
        Debug.Log($"[HighlightPolicy] {policyTag} target=\"{displayName}\" room={currentRoom} interv#{interventionNumber} engagement={engagementLevel}");
    }

    string ResolvePolicyTagForLog(string triggerReason, string highlightMode)
    {
        switch (triggerReason)
        {
            case "static_timer":
            case "fixed_room_dwell":
                return "Control timed highlight triggered";
            case "neutral_curiosity":
                return "Adaptive neutral curiosity highlight triggered";
            case "disengaged_recovery":
                return "Adaptive disengaged recovery highlight triggered";
            case "highly_disengaged_recovery":
                return "Adaptive highly-disengaged recovery highlight triggered";
            default:
                return $"Highlight triggered (mode={highlightMode}, reason={triggerReason})";
        }
    }

    /// <summary>
    /// Persistent-highlight lifecycle:
    ///   • Hold for at least highlightMinDuration.
    ///   • After that, dismiss as soon as the user gazes at the target for
    ///     gazeToDismissSeconds OR opens/interacts with it.
    ///   • Hard cap at highlightMaxDuration.
    /// </summary>
    IEnumerator HighlightLifecycleRoutine()
    {
        float startTime = Time.time;
        float minEnd = startTime + highlightMinDuration;
        float maxEnd = startTime + highlightMaxDuration;

        // Independent gaze accumulator for the dismiss gate. We deliberately
        // keep this separate from the follow-through `followGazeAccumulatedSeconds`
        // so the two metrics don't entangle: this one resets when the user
        // looks away, the other one *sums* without resetting.
        float dismissGazeAccum = 0f;
        Transform head;

        while (Time.time < maxEnd && isHighlightActive)
        {
            // Gaze dismiss only after the minimum duration elapses.
            if (Time.time >= minEnd && currentTarget != null)
            {
                head = ResolveHeadTransform();
                if (head != null)
                {
                    Vector3 toTarget = currentTarget.transform.position - head.position;
                    if (toTarget.sqrMagnitude > 0.0001f)
                    {
                        toTarget.Normalize();
                        float dot = Vector3.Dot(head.forward, toTarget);
                        if (dot >= targetLookDotThreshold)
                        {
                            dismissGazeAccum += Time.deltaTime;
                            if (dismissGazeAccum >= gazeToDismissSeconds)
                            {
                                if (showDebugLogs)
                                    Debug.Log($"[AgentAttentionDirector] Highlight dismissed by gaze ({dismissGazeAccum:F2}s of looking)");
                                break;
                            }
                        }
                        else
                        {
                            // Brief glances away shouldn't reset hard — decay so
                            // small VR head jitter doesn't cancel a near-complete
                            // dismiss window.
                            dismissGazeAccum = Mathf.Max(0f, dismissGazeAccum - Time.deltaTime);
                        }
                    }
                }
            }

            // Open/interaction also dismisses (after min duration). The
            // followUserOpenedTarget flag is flipped by the panel/card
            // close subscribers as soon as the user opens the highlighted
            // target's UI.
            if (Time.time >= minEnd && followUserOpenedTarget)
            {
                if (showDebugLogs)
                    Debug.Log("[AgentAttentionDirector] Highlight dismissed by interaction");
                break;
            }

            yield return null;
        }

        if (currentTarget != null)
            currentTarget.HideHighlight();

        highlightLifecycleCoroutine = null;
        // Note: do NOT call FinishHighlight here. The follow-through coroutine
        // continues for the full followThroughWindow (15s) regardless of the
        // visual lifecycle, so it owns the "intervention is complete" call.
    }

    IEnumerator FollowThroughRoutine(int interventionNumber)
    {
        float endTime = Time.time + followThroughWindow;

        while (Time.time < endTime && (isHighlightActive || true))
        {
            // Gaze sample — head forward dotted with direction-to-target.
            // We always run for the full follow-through window even after the
            // visual is dismissed, so post-cue gaze still counts.
            if (currentTarget != null)
            {
                Transform head = ResolveHeadTransform();
                if (head != null)
                {
                    Vector3 toTarget = currentTarget.transform.position - head.position;
                    if (toTarget.sqrMagnitude > 0.0001f)
                    {
                        toTarget.Normalize();
                        float dot = Vector3.Dot(head.forward, toTarget);
                        if (dot >= targetLookDotThreshold)
                        {
                            followGazeAccumulatedSeconds += Time.deltaTime;
                            if (!followUserGazedAtTarget &&
                                followGazeAccumulatedSeconds >= gazeRequiredSeconds)
                            {
                                followUserGazedAtTarget = true;
                                if (showDebugLogs)
                                    Debug.Log($"[AgentAttentionDirector] Follow-through: user GAZED at target ({followGazeAccumulatedSeconds:F2}s accumulated)");
                            }
                        }
                    }
                }
            }

            yield return null;
        }

        FinishHighlight(interventionNumber);
    }

    void FinishHighlight(int interventionNumber)
    {
        // Defensive: the lifecycle coroutine should have hidden the highlight
        // already, but if it was killed externally (scene unload, controller
        // disable) make sure we leave the visual in a clean state.
        if (currentTarget != null)
            currentTarget.HideHighlight();

        AgentFirebaseLogger.LogHighlightFollowThrough(
            interventionNumber: interventionNumber,
            triggerReason: currentTriggerReason,
            highlightMode: currentHighlightMode,
            roomId: currentRoomId,
            targetName: currentTargetName,
            engagementLevelAtTrigger: currentEngagementAtTrigger,
            userOpenedTarget: followUserOpenedTarget,
            userGazedAtTarget: followUserGazedAtTarget,
            latencyToInteraction: followLatencyToInteraction);

        Debug.Log($"[HighlightPolicy] Highlight follow-through logged interv#{interventionNumber} opened={followUserOpenedTarget} gazed={followUserGazedAtTarget} latency={(float.IsNaN(followLatencyToInteraction) ? -1f : followLatencyToInteraction):F2}s");

        ClearHighlightState();
    }

    void CancelActiveHighlight(string reason)
    {
        if (!isHighlightActive) return;

        if (highlightLifecycleCoroutine != null)
        {
            StopCoroutine(highlightLifecycleCoroutine);
            highlightLifecycleCoroutine = null;
        }
        if (followThroughCoroutine != null)
        {
            StopCoroutine(followThroughCoroutine);
            followThroughCoroutine = null;
        }

        // Still log a follow-through row even on cancel — we don't want
        // dangling intervention rows with no companion.
        AgentFirebaseLogger.LogHighlightFollowThrough(
            interventionNumber: currentInterventionNumber,
            triggerReason: currentTriggerReason,
            highlightMode: currentHighlightMode,
            roomId: currentRoomId,
            targetName: currentTargetName,
            engagementLevelAtTrigger: currentEngagementAtTrigger,
            userOpenedTarget: followUserOpenedTarget,
            userGazedAtTarget: followUserGazedAtTarget,
            latencyToInteraction: followLatencyToInteraction);

        if (currentTarget != null)
            currentTarget.HideHighlight();

        if (showDebugLogs)
            Debug.Log($"[AgentAttentionDirector] Cancelled active highlight ({reason})");

        ClearHighlightState();
    }

    void ClearHighlightState()
    {
        lastHighlightEndTime = Time.time;
        // Sample a fresh global cooldown for the next opportunity. Using a
        // uniformly-sampled value in [min, max] keeps Control and Adaptive
        // groups comparable on cue frequency without making the cadence so
        // regular it feels mechanical.
        currentCooldownDuration = Random.Range(globalHighlightCooldownMin, globalHighlightCooldownMax);

        isHighlightActive = false;
        currentTarget = null;
        currentTargetId = "";
        currentTargetType = "";
        currentTargetName = "";
        currentRoomId = "";
        currentTriggerReason = "";
        currentHighlightMode = "";
        currentInterventionNumber = -1;
    }

    // ============================================================================
    // OPENED-CONTENT SUBSCRIPTIONS
    // ============================================================================

    void TrySubscribePanelEvents()
    {
        if (!subscribedToObjectInfo && ObjectInfoUI.Instance != null)
        {
            ObjectInfoUI.Instance.OnPanelClosed += OnObjectPanelClosed;
            ObjectInfoUI.Instance.OnPanelOpened += OnObjectPanelOpened;
            subscribedToObjectInfo = true;
            if (showDebugLogs)
                Debug.Log("[AgentAttentionDirector] Subscribed to ObjectInfoUI panel events (open + close)");
        }
        if (!subscribedToCardDiscovery && CardDiscoveryUI.Instance != null)
        {
            CardDiscoveryUI.Instance.OnCardClosed += OnCardClosed;
            CardDiscoveryUI.Instance.OnCardOpened += OnCardOpened;
            subscribedToCardDiscovery = true;
            if (showDebugLogs)
                Debug.Log("[AgentAttentionDirector] Subscribed to CardDiscoveryUI events (open + close)");
        }
    }

    void OnObjectPanelOpened(string objectId, string objectName)
    {
        // The OPEN event is the canonical "user opened the highlighted object"
        // signal for follow-through metrics. Without this, a participant who
        // opens the panel and is still reading when the 15s follow-through
        // window expires would be miscounted as opened=False — the close
        // event won't have fired yet. Latency is also correctly measured
        // from highlight start to panel open, not to panel close (which
        // would inflate latency by the entire reading duration).
        if (!isHighlightActive) return;

        if (string.Equals(objectId, currentTargetId, System.StringComparison.OrdinalIgnoreCase))
        {
            followUserOpenedTarget = true;
            if (float.IsNaN(followLatencyToInteraction))
                followLatencyToInteraction = Time.time - currentHighlightStartTime;

            if (showDebugLogs)
                Debug.Log($"[AgentAttentionDirector] Follow-through: user OPENED highlighted object '{objectId}' (latency={followLatencyToInteraction:F2}s)");
        }
        else if (float.IsNaN(followLatencyToInteraction))
        {
            // First "meaningful open" of any kind during the window — record
            // latency even when it wasn't the highlighted target so analysis
            // can distinguish "didn't engage with anything" from "engaged
            // with a different artifact than the cued one".
            followLatencyToInteraction = Time.time - currentHighlightStartTime;
        }
    }

    void OnObjectPanelClosed(string objectId, string objectName, float duration, bool wasLikelyRead)
    {
        if (!string.IsNullOrEmpty(objectId)) openedObjectIds.Add(objectId);

        // Defence-in-depth: if the OPEN event was missed for some reason
        // (UI singleton came online late, event subscription race), the close
        // event still flips the flag. The IsNaN guards keep the open-time
        // latency from being overwritten with close-time latency when both
        // events fire in order.
        if (!isHighlightActive) return;

        if (string.Equals(objectId, currentTargetId, System.StringComparison.OrdinalIgnoreCase))
        {
            if (!followUserOpenedTarget)
            {
                followUserOpenedTarget = true;
                if (showDebugLogs)
                    Debug.Log($"[AgentAttentionDirector] Follow-through (close fallback): user OPENED highlighted object '{objectId}'");
            }
            if (float.IsNaN(followLatencyToInteraction))
                followLatencyToInteraction = Time.time - currentHighlightStartTime;
        }
        else if (float.IsNaN(followLatencyToInteraction))
        {
            followLatencyToInteraction = Time.time - currentHighlightStartTime;
        }
    }

    void OnCardOpened(string cardId, string title)
    {
        // Card-side mirror of OnObjectPanelOpened — see that method for the
        // full rationale. Open is the canonical "user engaged with the cued
        // target" signal; close-only tracking under-counts opens that haven't
        // closed before the 15s follow-through window ends.
        if (!isHighlightActive) return;

        if (string.Equals(cardId, currentTargetId, System.StringComparison.OrdinalIgnoreCase))
        {
            followUserOpenedTarget = true;
            if (float.IsNaN(followLatencyToInteraction))
                followLatencyToInteraction = Time.time - currentHighlightStartTime;

            if (showDebugLogs)
                Debug.Log($"[AgentAttentionDirector] Follow-through: user OPENED highlighted card '{cardId}' (latency={followLatencyToInteraction:F2}s)");
        }
        else if (float.IsNaN(followLatencyToInteraction))
        {
            followLatencyToInteraction = Time.time - currentHighlightStartTime;
        }
    }

    void OnCardClosed(string cardId, float duration, bool wasLikelyRead)
    {
        if (!string.IsNullOrEmpty(cardId)) openedCardIds.Add(cardId);

        // Defence-in-depth fallback (see OnObjectPanelClosed for rationale).
        if (!isHighlightActive) return;

        if (string.Equals(cardId, currentTargetId, System.StringComparison.OrdinalIgnoreCase))
        {
            if (!followUserOpenedTarget)
            {
                followUserOpenedTarget = true;
                if (showDebugLogs)
                    Debug.Log($"[AgentAttentionDirector] Follow-through (close fallback): user OPENED highlighted card '{cardId}'");
            }
            if (float.IsNaN(followLatencyToInteraction))
                followLatencyToInteraction = Time.time - currentHighlightStartTime;
        }
        else if (float.IsNaN(followLatencyToInteraction))
        {
            followLatencyToInteraction = Time.time - currentHighlightStartTime;
        }
    }

    // ============================================================================
    // RESOLVERS
    // ============================================================================

    string ResolveTargetId(GuidedHighlight g)
    {
        HiddenCard hc = g.GetComponent<HiddenCard>();
        if (hc != null && !string.IsNullOrEmpty(hc.cardID)) return hc.cardID;
        return g.gameObject.name;
    }

    string ResolveTargetType(GuidedHighlight g)
    {
        if (g.GetComponent<HiddenCard>() != null) return "card";
        if (g.GetComponent<InteractiveObject>() != null) return "object";
        return "generic";
    }

    Transform ResolveHeadTransform()
    {
        if (MuseumAgentController.Instance != null &&
            MuseumAgentController.Instance.headTransform != null)
            return MuseumAgentController.Instance.headTransform;
        if (Camera.main != null) return Camera.main.transform;
        return null;
    }

    Vector3 ResolveHeadPosition()
    {
        Transform t = ResolveHeadTransform();
        if (t != null) return t.position;
        if (MuseumAgentController.Instance != null &&
            MuseumAgentController.Instance.playerTransform != null)
            return MuseumAgentController.Instance.playerTransform.position;
        return Vector3.zero;
    }
}
