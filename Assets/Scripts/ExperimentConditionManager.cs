using UnityEngine;

/// <summary>
/// Manages experimental conditions for the user study.
///
/// CURRENT STUDY (2-group A/B — engagement-aware highlighting):
///   The avatar / speech-bubble / GPT-guide / adaptive-text-length surfaces have
///   been retired as confounds. The ONLY thing that differs between the two groups
///   is the trigger policy for the visual artifact highlight:
///
///     odd  → Control       — "non_adaptive" / dumb timed highlight policy
///     even → AdaptiveFull  — "adaptive" engagement-aware highlight policy
///
///   Both groups see:
///     • the same museum content
///     • the same eligible highlight objects
///     • the same glow visual + same min/max highlight duration
///     • the same gaze-to-dismiss behaviour
///     • the same GLOBAL cooldown range, so cue frequency is comparable
///     • NO avatar, NO speech bubble, NO GPT room comments, STATIC text only
///
///   Engagement is still tracked + logged in BOTH groups so we have comparable
///   telemetry, but only the Adaptive group USES engagement to decide *when* to
///   highlight.
///
/// Legacy enum values (NoAgent / StaticAgent / AdaptiveAgent) are kept so older
/// scene references / data still compile, but no participant is ever assigned to
/// them by this manager.
/// </summary>
public class ExperimentConditionManager : MonoBehaviour
{
    public static ExperimentConditionManager Instance { get; private set; }

    [Header("Experimental Condition")]
    [Tooltip("Which condition is this participant in? (set automatically from login)")]
    public ExperimentCondition condition = ExperimentCondition.Control;

    [Header("Participant Info")]
    [Tooltip("Participant number (extracted from login code like P001, P002)")]
    public int participantNumber = 0;

    [Header("Experiment Mode (HARD SWITCH)")]
    [Tooltip("Master switch for the engagement-aware-highlight study. When true: avatar visuals OFF, speech bubble OFF, GPT room comments OFF, adaptive text length OFF. The two groups differ ONLY in highlight trigger policy. Leave true for the current study; flip to false only if the avatar surface is ever revived.")]
    public bool experimentHighlightOnlyMode = true;

    [Tooltip("Disables the avatar guide surface (speech bubble, GPT comments, intervention panel). Tied to experimentHighlightOnlyMode by default; exposed separately so future studies can mix-and-match.")]
    public bool enableAvatarGuide = false;

    [Header("Debug")]
    public bool showDebugLogs = true;

    // ── Public accessors ────────────────────────────────────────────────────────

    /// <summary>True for the engagement-aware highlight policy (AdaptiveFull only).</summary>
    public bool IsAdaptiveHighlightPolicy => condition == ExperimentCondition.AdaptiveFull;

    /// <summary>True for the dumb / timed highlight policy (Control only).</summary>
    public bool IsControlHighlightPolicy  => condition == ExperimentCondition.Control;

    /// <summary>
    /// In the new study, the perceptual highlight surface runs in BOTH groups —
    /// only the trigger policy differs. The legacy "HasAgent" semantic
    /// ("show the avatar / run the controller") collapses to false for both
    /// groups, because the avatar is never visible. Old call sites that gate on
    /// HasAgent to disable the avatar surface still get the right answer.
    /// </summary>
    public bool HasAgent => !experimentHighlightOnlyMode && condition == ExperimentCondition.AdaptiveFull;

    /// <summary>
    /// True when the engagement-aware highlight policy should drive
    /// AgentAttentionDirector (i.e. AdaptiveFull, regardless of whether the
    /// avatar is visible). Read by MuseumAgentController to decide whether to
    /// keep its engagement-driven trigger loop alive.
    /// </summary>
    public bool ShouldRunAdaptiveHighlightLoop => IsAdaptiveHighlightPolicy;

    /// <summary>
    /// True when the dumb / timer-based highlight policy should drive
    /// AgentAttentionDirector. Read by NonAdaptiveHighlightPolicy.
    /// </summary>
    public bool ShouldRunControlHighlightLoop => IsControlHighlightPolicy;

    // Legacy compat — retired, kept so older code paths still resolve cleanly.
    public bool HasAdaptiveAgent => false;
    public bool HasStaticAgent   => false;
    public bool IsAdaptiveCondition => IsAdaptiveHighlightPolicy;
    public bool IsStaticCondition   => IsControlHighlightPolicy;

    private bool hasBeenConfigured = false;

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

        // Keep enableAvatarGuide locked to experimentHighlightOnlyMode so a designer
        // who flips one in the Inspector doesn't end up with a half-on avatar by
        // accident. The two flags exist as separate fields only for future flexibility.
        if (experimentHighlightOnlyMode) enableAvatarGuide = false;

        if (showDebugLogs)
            Debug.Log("[ExperimentConditionManager] Waiting for participant login...");
    }

    void Update()
    {
        // Wait for PlayerManager to have a userId (from login)
        if (!hasBeenConfigured && PlayerManager.Instance != null && !string.IsNullOrEmpty(PlayerManager.Instance.userId))
        {
            ConfigureFromParticipantCode(PlayerManager.Instance.userId);
            hasBeenConfigured = true;
        }
    }

    /// <summary>
    /// Configure condition based on participant code from login.
    /// </summary>
    public void ConfigureFromParticipantCode(string participantCode)
    {
        participantNumber = ExtractParticipantNumber(participantCode);

        if (participantNumber == 0)
        {
            Debug.LogError($"[ExperimentConditionManager] Could not extract number from '{participantCode}'");
            return;
        }

        AssignConditionByParticipantNumber();

        if (showDebugLogs)
        {
            string policy = IsAdaptiveHighlightPolicy ? "ADAPTIVE (engagement-aware)" : "CONTROL (timed)";
            Debug.Log($"╔═══════════════════════════════════════════╗");
            Debug.Log($"║  PARTICIPANT CODE: {participantCode}");
            Debug.Log($"║  PARTICIPANT NUMBER: {participantNumber}");
            Debug.Log($"║  EXPERIMENT CONDITION: {condition.ToString().ToUpper()}");
            Debug.Log($"║  HIGHLIGHT POLICY: {policy}");
            Debug.Log($"║  Avatar Guide: {(enableAvatarGuide ? "ENABLED" : "DISABLED (highlight-only mode)")}");
            Debug.Log($"║  Adaptive Text Length: DISABLED (static baseline for both groups)");
            Debug.Log($"║  Data Collection: ENABLED (both groups)");
            Debug.Log($"╚═══════════════════════════════════════════╝");
        }

        // Engagement trackers stay on for both groups so we have comparable telemetry.
        ConfigureEngagementTracking();

        LogConditionToFirebase();
    }

    /// <summary>
    /// Extract participant number from code like "P001", "P015", "001", "15", etc.
    /// </summary>
    int ExtractParticipantNumber(string code)
    {
        if (string.IsNullOrEmpty(code))
            return 0;

        string digitsOnly = "";
        foreach (char c in code)
        {
            if (char.IsDigit(c))
                digitsOnly += c;
        }

        return int.TryParse(digitsOnly, out int number) ? number : 0;
    }

    /// <summary>
    /// 2-group assignment by participant number parity.
    ///   odd  → Control       (non-adaptive timed highlight policy)
    ///   even → AdaptiveFull  (engagement-aware highlight policy)
    /// </summary>
    void AssignConditionByParticipantNumber()
    {
        bool isEven = (participantNumber % 2) == 0;
        condition = isEven ? ExperimentCondition.AdaptiveFull : ExperimentCondition.Control;

        if (showDebugLogs)
        {
            Debug.Log($"[ExperimentConditionManager] Auto-assigned P{participantNumber:D3} (parity={(isEven ? "even" : "odd")}) to {condition}");
        }
    }

    /// <summary>
    /// Enable engagement tracking for BOTH groups so post-hoc analysis can compare
    /// engagement signals across conditions.
    /// </summary>
    void ConfigureEngagementTracking()
    {
        if (HandProximityTracker.Instance != null)
        {
            HandProximityTracker.Instance.enabled = true;
            if (showDebugLogs)
                Debug.Log("[ExperimentConditionManager] HandProximityTracker ENABLED (data collection)");
        }

        if (HeadTrackingAnalyzer.Instance != null)
        {
            HeadTrackingAnalyzer.Instance.enabled = true;
            if (showDebugLogs)
                Debug.Log("[ExperimentConditionManager] HeadTrackingAnalyzer ENABLED (data collection)");
        }

        if (EngagementClassifier.Instance != null)
        {
            EngagementClassifier.Instance.enabled = true;
            if (showDebugLogs)
                Debug.Log("[ExperimentConditionManager] EngagementClassifier ENABLED (data collection)");
        }

        if (showDebugLogs)
        {
            string policy = IsAdaptiveHighlightPolicy ? "ADAPTIVE" : "CONTROL";
            Debug.Log($"[ExperimentConditionManager] Tracking ON, HighlightPolicy={policy}, AvatarGuide={(enableAvatarGuide ? "ON" : "OFF")}");
        }
    }

    /// <summary>
    /// Log which condition this participant is in to Firebase.
    /// </summary>
    async void LogConditionToFirebase()
    {
        if (!FirebaseLogger.IsReady)
            return;

        try
        {
            string highlightMode = IsAdaptiveHighlightPolicy ? "adaptive" : "non_adaptive";

            var data = new System.Collections.Generic.Dictionary<string, object>
            {
                { "condition", condition.ToString() },
                { "participantNumber", participantNumber },
                { "highlightMode", highlightMode },
                { "experimentHighlightOnlyMode", experimentHighlightOnlyMode },
                { "avatarGuideEnabled", enableAvatarGuide },
                { "adaptiveTextEnabled", false },
                { "trackingEnabled", true },
                { "experimentDesign", "engagementAwareHighlighting2groupAB" }
            };

            await FirebaseLogger.LogUserData("experimentInfo", data, "condition", "[ExperimentConditionManager]");

            await FirebaseLogger.MergeUserRoot(new System.Collections.Generic.Dictionary<string, object>
            {
                { "groupAssignment", condition.ToString() },
                { "highlightMode", highlightMode }
            }, "[ExperimentConditionManager]");

            if (showDebugLogs)
                Debug.Log($"[ExperimentConditionManager] Logged condition to Firebase: {condition} (highlightMode={highlightMode})");
        }
        catch (System.Exception e)
        {
            Debug.LogError($"[ExperimentConditionManager] Failed to log condition: {e.Message}");
        }
    }

    /// <summary>
    /// Adaptive content generation is DISABLED for the current study — both groups
    /// must see identical baseline text so the highlight-policy effect isn't confounded
    /// by reduced cognitive load from shorter adapted text. LLMAdaptiveContentManager
    /// already serves the static medium-length string when this returns false.
    /// </summary>
    public bool ShouldAdaptContent()
    {
        return false;
    }
}

/// <summary>
/// Experimental conditions.
///
/// ACTIVE values (used by the current 2-group highlight-policy study):
///   Control       — odd participants. Non-adaptive timed highlight policy.
///   AdaptiveFull  — even participants. Engagement-aware highlight policy.
///
/// DEPRECATED values kept only so legacy data and AgentStaticBehavior still
/// compile. The current ExperimentConditionManager never assigns these.
/// </summary>
public enum ExperimentCondition
{
    Control,        // Active: odd participants
    AdaptiveFull,   // Active: even participants

    // ── Deprecated (3-condition design, retired) ──
    NoAgent,
    StaticAgent,
    AdaptiveAgent
}
