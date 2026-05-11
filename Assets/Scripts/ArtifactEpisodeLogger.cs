using UnityEngine;
using System.Collections.Generic;

/// <summary>
/// ARTIFACT EPISODE LOGGER
///
/// Aggregates per-artifact user behaviour into discrete "episodes" that are
/// easy to analyse in a thesis. An episode begins when the user's controller
/// gaze first lands on a content target (InteractiveObject or HiddenCard) and
/// ends when the user stops gazing at it for a configurable timeout.
///
/// Fields captured per episode:
///   - artifactId             : name of InteractiveObject or cardID of HiddenCard
///   - firstGazeTime          : session-relative seconds of first gaze
///   - totalGazeDuration      : accumulated dwell time on the artifact
///   - contentOpenCount       : how many times the detail UI was opened
///   - totalContentOpenDur    : sum of seconds the UI was open
///   - revisitNumber          : 1 for first encounter, 2+ for revisits
///   - sessionPhase           : "acclimation" or "main" at episode start
///
/// Design notes:
///   - Polls ControllerGazeTracker at a fixed cadence (1 Hz by default) rather
///     than subscribing to events, to avoid coupling with code we don't own.
///   - Content-open / close are driven externally via RegisterContentOpen and
///     RegisterContentClose (call sites: InteractionManagerNearFar for open,
///     any UI close handler for close). Open auto-times-out after
///     `contentOpenAutoCloseSeconds` so a missed close event doesn't poison the log.
///   - Does NOT duplicate CuriosityTracker or ReadingBehaviorTracker logic —
///     this is a *summarisation* layer on top of the existing trackers.
/// </summary>
public class ArtifactEpisodeLogger : MonoBehaviour
{
    public static ArtifactEpisodeLogger Instance { get; private set; }

    [Header("Episode Boundaries")]
    [Tooltip("Seconds of gaze elsewhere before the current episode is closed.")]
    public float episodeIdleTimeoutSeconds = 5f;

    [Tooltip("Max seconds to assume a content UI stays open if no explicit close arrives.")]
    public float contentOpenAutoCloseSeconds = 90f;

    [Header("Sampling")]
    [Tooltip("Polling interval for the current gaze target.")]
    public float pollInterval = 1f;

    [Header("Debug")]
    public bool showDebugLogs = true;
    public bool showDetailedLogs = false;

    // ============================================================================
    // INTERNAL STATE
    // ============================================================================

    private class Episode
    {
        public string artifactId;
        public float startTime;
        public float firstGazeTime;
        public float lastGazeTime;
        public float totalGazeDuration;
        public int contentOpenCount;
        public float totalContentOpenDuration;
        public float currentOpenStart;
        public bool contentCurrentlyOpen;
        public int revisitNumber;
        public string sessionPhaseAtStart;
    }

    private Episode currentEpisode;
    private float lastPollTime = 0f;
    private string lastPolledTarget = "";

    // artifactId → number of episodes already closed for this artifact
    private readonly Dictionary<string, int> episodeCountPerArtifact = new Dictionary<string, int>();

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
        if (showDebugLogs)
            Debug.Log("[ArtifactEpisodeLogger] Initialized — tracking per-artifact episodes");
    }

    void Update()
    {
        if (Time.time - lastPollTime < pollInterval) return;
        lastPollTime = Time.time;

        PollGazeTarget();
        CheckAutoCloseContent();
    }

    // ============================================================================
    // GAZE POLLING — drives episode boundaries
    // ============================================================================

    void PollGazeTarget()
    {
        string contentTarget = "";
        if (ControllerGazeTracker.Instance != null)
        {
            // Uses the content-filtered target (empty string when gaze is on walls/agent/etc).
            contentTarget = ControllerGazeTracker.Instance.GetCurrentContentTarget();
        }

        if (!string.IsNullOrEmpty(contentTarget))
        {
            OnContentGaze(contentTarget);
        }
        else
        {
            OnNonContentGaze();
        }

        lastPolledTarget = contentTarget;
    }

    void OnContentGaze(string artifactId)
    {
        // Episode entry / continuation.
        if (currentEpisode == null || currentEpisode.artifactId != artifactId)
        {
            // Close any existing episode before starting a new one.
            if (currentEpisode != null)
                CloseCurrentEpisode("target_changed");

            StartEpisode(artifactId);
        }

        // Accumulate gaze within the current episode.
        // We add the poll interval (not Time.deltaTime) because we only sample periodically.
        currentEpisode.totalGazeDuration += pollInterval;
        currentEpisode.lastGazeTime = Time.time;
    }

    void OnNonContentGaze()
    {
        if (currentEpisode == null) return;

        // Episode idles out if we've been off-target long enough.
        float idleFor = Time.time - currentEpisode.lastGazeTime;
        if (idleFor >= episodeIdleTimeoutSeconds)
        {
            CloseCurrentEpisode("idle_timeout");
        }
    }

    void StartEpisode(string artifactId)
    {
        int previousCount = episodeCountPerArtifact.TryGetValue(artifactId, out int c) ? c : 0;

        currentEpisode = new Episode
        {
            artifactId = artifactId,
            startTime = Time.time,
            firstGazeTime = Time.time,
            lastGazeTime = Time.time,
            totalGazeDuration = 0f,
            contentOpenCount = 0,
            totalContentOpenDuration = 0f,
            currentOpenStart = 0f,
            contentCurrentlyOpen = false,
            revisitNumber = previousCount + 1,
            sessionPhaseAtStart = SessionPhaseManager.Instance != null
                ? SessionPhaseManager.Instance.GetPhase()
                : SessionPhaseManager.PHASE_MAIN
        };

        if (showDetailedLogs)
            Debug.Log($"[ArtifactEpisodeLogger] Episode start: {artifactId} (visit #{currentEpisode.revisitNumber}, phase={currentEpisode.sessionPhaseAtStart})");
    }

    void CloseCurrentEpisode(string reason)
    {
        if (currentEpisode == null) return;

        // If content was still open when the episode closes, finalize its duration.
        if (currentEpisode.contentCurrentlyOpen)
        {
            currentEpisode.totalContentOpenDuration += (Time.time - currentEpisode.currentOpenStart);
            currentEpisode.contentCurrentlyOpen = false;
        }

        // Bump revisit counter for this artifact.
        episodeCountPerArtifact[currentEpisode.artifactId] = currentEpisode.revisitNumber;

        // Log to Firebase — fire and forget.
        LogEpisodeToFirebase(currentEpisode, reason);

        if (showDebugLogs)
        {
            Debug.Log(
                $"[ArtifactEpisodeLogger] Episode end: {currentEpisode.artifactId} " +
                $"(gaze {currentEpisode.totalGazeDuration:F1}s, opens={currentEpisode.contentOpenCount}, " +
                $"openDur={currentEpisode.totalContentOpenDuration:F1}s, visit#{currentEpisode.revisitNumber}, reason={reason})");
        }

        currentEpisode = null;
    }

    // ============================================================================
    // CONTENT OPEN / CLOSE — driven externally
    // ============================================================================

    /// <summary>
    /// Called when the user actively opens the detail UI for an artifact.
    /// Call site: InteractionManagerNearFar.TryInteract (success branch).
    /// </summary>
    public void RegisterContentOpen(string artifactId)
    {
        if (string.IsNullOrEmpty(artifactId)) return;

        // If the open happened without a preceding gaze episode (e.g. user clicks
        // immediately after focus), start an episode on-the-fly.
        if (currentEpisode == null || currentEpisode.artifactId != artifactId)
        {
            if (currentEpisode != null)
                CloseCurrentEpisode("content_opened_different_artifact");
            StartEpisode(artifactId);
        }

        currentEpisode.contentOpenCount++;
        currentEpisode.currentOpenStart = Time.time;
        currentEpisode.contentCurrentlyOpen = true;
        currentEpisode.lastGazeTime = Time.time;  // Open counts as "attention on" for idle timer.

        if (showDetailedLogs)
            Debug.Log($"[ArtifactEpisodeLogger] Content open: {artifactId} (open #{currentEpisode.contentOpenCount})");
    }

    /// <summary>
    /// Called when the user closes the detail UI (or it auto-dismisses).
    /// Safe to call even if no open was registered — it's a no-op.
    /// </summary>
    public void RegisterContentClose(string artifactId)
    {
        if (currentEpisode == null) return;
        if (!currentEpisode.contentCurrentlyOpen) return;
        if (currentEpisode.artifactId != artifactId) return;

        float duration = Time.time - currentEpisode.currentOpenStart;
        currentEpisode.totalContentOpenDuration += duration;
        currentEpisode.contentCurrentlyOpen = false;
        currentEpisode.lastGazeTime = Time.time;

        if (showDetailedLogs)
            Debug.Log($"[ArtifactEpisodeLogger] Content close: {artifactId} (duration {duration:F1}s)");
    }

    /// <summary>
    /// Backup: if RegisterContentClose is never called (e.g. missed UI wiring), auto-close
    /// after contentOpenAutoCloseSeconds so episodes don't carry phantom open time.
    /// </summary>
    void CheckAutoCloseContent()
    {
        if (currentEpisode == null) return;
        if (!currentEpisode.contentCurrentlyOpen) return;

        float openFor = Time.time - currentEpisode.currentOpenStart;
        if (openFor >= contentOpenAutoCloseSeconds)
        {
            if (showDebugLogs)
                Debug.LogWarning($"[ArtifactEpisodeLogger] Auto-close: {currentEpisode.artifactId} open for {openFor:F0}s — capping");

            RegisterContentClose(currentEpisode.artifactId);
        }
    }

    // ============================================================================
    // PUBLIC API — optional queries
    // ============================================================================

    public int GetRevisitCount(string artifactId)
    {
        return episodeCountPerArtifact.TryGetValue(artifactId, out int c) ? c : 0;
    }

    public string GetActiveArtifactId()
    {
        return currentEpisode != null ? currentEpisode.artifactId : "";
    }

    /// <summary>
    /// Force-close whatever episode is active. Useful at session end so the last
    /// episode is flushed to Firebase.
    /// </summary>
    public void FlushCurrentEpisode()
    {
        if (currentEpisode != null)
            CloseCurrentEpisode("session_flush");
    }

    // ============================================================================
    // FIREBASE LOGGING
    // ============================================================================

    async void LogEpisodeToFirebase(Episode ep, string endReason)
    {
        if (!FirebaseLogger.HasSession) return;

        try
        {
            var data = new Dictionary<string, object>
            {
                { "artifactId", ep.artifactId },
                { "revisitNumber", ep.revisitNumber },
                { "startTime", ep.startTime },
                { "firstGazeTime", ep.firstGazeTime },
                { "lastGazeTime", ep.lastGazeTime },
                { "episodeDuration", ep.lastGazeTime - ep.startTime },
                { "totalGazeDuration", ep.totalGazeDuration },
                { "contentOpenCount", ep.contentOpenCount },
                { "totalContentOpenDuration", ep.totalContentOpenDuration },
                { "openedAtLeastOnce", ep.contentOpenCount > 0 },
                { "sessionPhaseAtStart", ep.sessionPhaseAtStart },
                { "endReason", endReason }
            };

            string docId = FirebaseLogger.GenerateDocId($"episode_{ep.artifactId}_{ep.revisitNumber}");
            await FirebaseLogger.LogSessionData("artifactEpisodes", data, docId, "[ArtifactEpisodeLogger]");
        }
        catch (System.Exception e)
        {
            Debug.LogError($"[ArtifactEpisodeLogger] Failed to log episode: {e.Message}");
        }
    }

    void OnDisable()
    {
        // Best-effort flush on disable so shutdown doesn't lose the last episode.
        FlushCurrentEpisode();
    }
}
