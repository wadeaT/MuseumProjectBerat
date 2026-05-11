using UnityEngine;
using System.Collections.Generic;

/// <summary>
/// SESSION PHASE MANAGER
///
/// Marks the first N seconds of a session as the "acclimation" phase.
/// During this window:
///   - Adaptive agent interventions are suppressed
///   - Agent state is capped at Passive (no Ambient/Proactive/Guide)
///   - Trackers continue collecting data normally
///   - Logs can be tagged with phase = "acclimation" for later filtering
///
/// Rationale: In VR museum studies, the first ~2 minutes are confounded with
/// tutorial/orientation behaviour (learning the laser pointer, room-scale
/// movement, HMD comfort). Engagement measurements during this window are
/// noisy and should not drive adaptive behaviour. Researcher can still inspect
/// the data post-hoc by filtering on the phase tag.
///
/// Attach this component to a bootstrap GameObject in the scene; the singleton
/// sets sessionStartTime in Start() and runs silently otherwise.
/// </summary>
public class SessionPhaseManager : MonoBehaviour
{
    public static SessionPhaseManager Instance { get; private set; }

    [Header("Acclimation Window")]
    [Tooltip("Seconds from session start that count as acclimation. Default 120s.")]
    [Range(0f, 600f)]
    public float acclimationDurationSeconds = 120f;

    [Header("Debug")]
    public bool showDebugLogs = true;

    private float sessionStartTime = 0f;
    private bool hasSessionStarted = false;
    private bool lastReportedAcclimation = true;

    // Phase tag strings — kept as constants so loggers can reference them without typos.
    public const string PHASE_ACCLIMATION = "acclimation";
    public const string PHASE_MAIN = "main";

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
        // If StartSession() isn't explicitly called, record scene-load time as session start.
        // This is safe for a single-session-per-scene design.
        if (!hasSessionStarted)
            StartSession();
    }

    void Update()
    {
        // One-shot transition log so researchers can see the phase boundary in the console.
        bool nowAcclimating = IsAcclimating();
        if (lastReportedAcclimation && !nowAcclimating)
        {
            lastReportedAcclimation = false;
            if (showDebugLogs)
                Debug.Log($"[SessionPhaseManager] ✅ Acclimation ended at t={Time.time - sessionStartTime:F1}s — phase: main");

            // Best-effort Firebase logging of the phase boundary. Non-fatal if unavailable.
            LogPhaseTransitionToFirebase();
        }
    }

    // ============================================================================
    // PUBLIC API
    // ============================================================================

    /// <summary>
    /// Explicitly mark the beginning of the session. Usually called by a bootstrap
    /// flow (e.g. after consent/UI warm-up). Optional — Start() will call this too.
    /// </summary>
    public void StartSession()
    {
        sessionStartTime = Time.time;
        hasSessionStarted = true;
        lastReportedAcclimation = acclimationDurationSeconds > 0f;

        if (showDebugLogs)
            Debug.Log($"[SessionPhaseManager] Session start recorded. Acclimation window: {acclimationDurationSeconds}s");
    }

    /// <summary>
    /// True while the session is still inside the acclimation window.
    /// Adaptive behaviour (agent interventions, proactive state escalation) must
    /// consult this and suppress themselves while it returns true.
    /// </summary>
    public bool IsAcclimating()
    {
        if (!hasSessionStarted) return true;  // Fail-safe: treat pre-start as acclimating.
        return (Time.time - sessionStartTime) < acclimationDurationSeconds;
    }

    /// <summary>
    /// Returns "acclimation" or "main" — suitable for tagging a log payload.
    /// </summary>
    public string GetPhase()
    {
        return IsAcclimating() ? PHASE_ACCLIMATION : PHASE_MAIN;
    }

    /// <summary>
    /// Seconds elapsed since session start. Useful for log tagging.
    /// </summary>
    public float GetSessionElapsedSeconds()
    {
        if (!hasSessionStarted) return 0f;
        return Time.time - sessionStartTime;
    }

    /// <summary>
    /// Seconds remaining in the acclimation window. Returns 0 once main phase begins.
    /// </summary>
    public float GetAcclimationRemainingSeconds()
    {
        if (!hasSessionStarted) return acclimationDurationSeconds;
        float remaining = acclimationDurationSeconds - (Time.time - sessionStartTime);
        return Mathf.Max(0f, remaining);
    }

    // ============================================================================
    // FIREBASE LOGGING
    // ============================================================================

    async void LogPhaseTransitionToFirebase()
    {
        if (!FirebaseLogger.HasSession) return;

        try
        {
            var data = new Dictionary<string, object>
            {
                { "fromPhase", PHASE_ACCLIMATION },
                { "toPhase", PHASE_MAIN },
                { "transitionTime", Time.time },
                { "acclimationDurationSeconds", acclimationDurationSeconds }
            };

            await FirebaseLogger.LogSessionData("sessionPhase", data, callerTag: "[SessionPhaseManager]");
        }
        catch (System.Exception e)
        {
            Debug.LogWarning($"[SessionPhaseManager] Failed to log phase transition: {e.Message}");
        }
    }
}
