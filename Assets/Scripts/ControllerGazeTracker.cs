using UnityEngine;
using System.Collections.Generic;
using UnityEngine.XR.Interaction.Toolkit.Interactors;

/// <summary>
/// CONTROLLER-BASED GAZE TRACKER
/// 
/// Problem: HeadTrackingAnalyzer tracks where the HEAD looks, but users 
/// interact with CONTROLLER laser pointer. So "gaze" detection fails.
/// 
/// Solution: Track what the CONTROLLER is pointing at as the "gaze" target.
/// This is what users actually focus on in laser-pointer VR interaction.
/// 
/// This component provides gaze data to EngagementClassifier based on 
/// controller pointing behavior, not head direction.
/// </summary>
public class ControllerGazeTracker : MonoBehaviour
{
    public static ControllerGazeTracker Instance { get; private set; }

    [Header("Controller References")]
    [Tooltip("Right controller transform (drag Near-Far Interactor or controller here)")]
    public Transform rightControllerTransform;

    [Tooltip("Left controller transform (optional backup)")]
    public Transform leftControllerTransform;

    // XR Ray Interactor reference (auto-found)
    private XRRayInteractor rightRayInteractor;
    private XRRayInteractor leftRayInteractor;

    [Header("Raycast Settings")]
    [Tooltip("How far to raycast for gaze detection")]
    public float raycastDistance = 15f;

    [Tooltip("Layer mask for gaze-able objects")]
    public LayerMask gazeLayerMask;

    [Header("Gaze Thresholds")]
    [Tooltip("Seconds pointing at same object to count as 'focused gaze'")]
    public float focusedGazeThreshold = 2.0f; // Lower than head gaze - controller pointing is intentional

    [Tooltip("Grace period before resetting target (prevents flicker)")]
    public float gazeResetGracePeriod = 0.3f;

    [Header("Content-Only Filtering (thesis: separates VR novelty gaze from content gaze)")]
    [Tooltip("Seconds of hits on non-content (walls, agent, decorations) before dwell begins to decay. Brief crossings don't reset the episode.")]
    public float nonContentGracePeriod = 0.5f;

    [Tooltip("Dwell-decay multiplier when hitting non-content: 2 means 1s on a wall burns 2s of accumulated content dwell.")]
    public float nonContentDecayMultiplier = 2f;

    [Header("Debug")]
    public bool showDebugLogs = true;
    public bool showDebugRay = true;

    // Current state — RAW
    //   currentTarget is the literal name of whatever the laser is pointing at
    //   (walls, the agent, decorations, artifacts — all of it). Kept unfiltered
    //   so external consumers that need a raw signal (e.g. MuseumAgentController's
    //   "is the player looking at me" detection) continue to work.
    private string currentTarget = "";

    // Current state — CONTENT
    //   currentContentTarget is set only when the raycast hits an InteractiveObject
    //   or HiddenCard. This is what drives currentDwellTime / the engagement
    //   signal. When the laser is on non-content, currentContentTarget is "" and
    //   dwell no longer accumulates (and decays after a short grace period).
    private string currentContentTarget = "";
    private string lastContentTarget = "";
    private float currentDwellTime = 0f;
    private float timeSinceLastHit = 0f;
    private float timeOnNonContent = 0f;
    private float totalGazeDuration = 0f;

    // Statistics
    private Dictionary<string, float> objectGazeTimes = new Dictionary<string, float>();
    private int gazeEventCount = 0;

    // Firebase logging
    private float lastFirebaseLogTime = 0f;
    private float firebaseLogInterval = 2f;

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
        }
    }

    void Start()
    {
        // Auto-find controller if not assigned
        if (rightControllerTransform == null)
        {
            rightControllerTransform = FindControllerTransform("Right");
        }

        if (leftControllerTransform == null)
        {
            leftControllerTransform = FindControllerTransform("Left");
        }

        // Setup layer mask.
        // CHANGED (thesis): removed "Default" from the default mask. Including
        // the Default layer meant the raycast could hit walls, floors, and
        // generic props — accumulating dwell on non-informative surfaces.
        // Only the Interactable layer contributes to engagement gaze now.
        if (gazeLayerMask.value == 0)
        {
            gazeLayerMask = LayerMask.GetMask("Interactable");
        }

        if (showDebugLogs)
        {
            Debug.Log("✅ [ControllerGazeTracker] Initialized - Tracking CONTROLLER pointing as gaze");
            Debug.Log($"   Right Controller: {(rightControllerTransform != null ? rightControllerTransform.name : "NOT FOUND")}");
            Debug.Log($"   Focus threshold: {focusedGazeThreshold}s");
            Debug.Log($"   XRRayInteractor: {(rightRayInteractor != null ? "FOUND" : "NOT FOUND")} (uses actual laser hit)");
            if (rightControllerTransform == null && leftControllerTransform == null)
                Debug.LogError("[ControllerGazeTracker] NO CONTROLLERS FOUND - Gaze tracking will not work!");
        }
    }

    /// <summary>
    /// Startup-only fallback: searches scene hierarchy for controller transforms.
    /// Uses GameObject.Find which is O(n) and path-dependent, but only runs once
    /// at Start when serialized references are not assigned in the Inspector.
    /// Prefer assigning rightControllerTransform/leftControllerTransform in Inspector.
    /// </summary>
    Transform FindControllerTransform(string hand)
    {
        // Search paths for XRI 3.0+ Near-Far Interactor
        string[] searchNames = {
            $"{hand} Controller/Near-Far Interactor",
            $"Camera Offset/{hand} Controller/Near-Far Interactor",
            $"XR Origin (XR Rig)/Camera Offset/{hand} Controller/Near-Far Interactor",
            $"{hand} Controller",
            $"{hand}Hand Controller",
            $"Camera Offset/{hand} Controller",
            $"XR Origin (XR Rig)/Camera Offset/{hand} Controller"
        };

        foreach (string name in searchNames)
        {
            GameObject obj = GameObject.Find(name);
            if (obj != null)
            {
                // Try to get XRRayInteractor component
                XRRayInteractor rayInteractor = obj.GetComponent<XRRayInteractor>();
                if (rayInteractor == null)
                    rayInteractor = obj.GetComponentInChildren<XRRayInteractor>();

                if (rayInteractor != null)
                {
                    if (hand == "Right") rightRayInteractor = rayInteractor;
                    else leftRayInteractor = rayInteractor;
                    Debug.Log($"[ControllerGazeTracker] Found {hand} XRRayInteractor: {obj.name}");
                }
                else
                {
                    Debug.Log($"[ControllerGazeTracker] Found {hand} controller: {obj.name} (no XRRayInteractor)");
                }
                return obj.transform;
            }
        }

        // Last resort: search all XRRayInteractors
        var allRayInteractors = FindObjectsByType<XRRayInteractor>(FindObjectsSortMode.None);
        foreach (var interactor in allRayInteractors)
        {
            if (interactor.name.ToLower().Contains(hand.ToLower()))
            {
                if (hand == "Right") rightRayInteractor = interactor;
                else leftRayInteractor = interactor;
                Debug.Log($"[ControllerGazeTracker] Found {hand} via XRRayInteractor search: {interactor.name}");
                return interactor.transform;
            }
        }

        Debug.LogWarning($"[ControllerGazeTracker] Could not find {hand} controller automatically");
        return null;
    }

    void Update()
    {
        UpdateControllerGaze();

        // Periodic Firebase logging
        if (Time.time - lastFirebaseLogTime >= firebaseLogInterval)
        {
            lastFirebaseLogTime = Time.time;
            LogGazeToFirebase();
        }
    }

    void UpdateControllerGaze()
    {
        Transform activeController = GetActiveController();
        if (activeController == null) return;

        RaycastHit hit;
        bool hasHit = false;

        // Try XRRayInteractor's actual hit first (more accurate for Near-Far Interactor).
        // Note: the XRRayInteractor uses its own layer mask — our non-content filter
        // therefore lives in IdentifyContentTarget below, so wall hits are filtered out
        // no matter which raycast path returned them.
        XRRayInteractor activeRay = rightRayInteractor ?? leftRayInteractor;
        if (activeRay != null && activeRay.TryGetCurrent3DRaycastHit(out hit))
        {
            hasHit = true;
        }
        else
        {
            // Fallback: manual raycast from controller
            Ray ray = new Ray(activeController.position, activeController.forward);
            if (showDebugRay)
            {
                Debug.DrawRay(ray.origin, ray.direction * raycastDistance,
                    !string.IsNullOrEmpty(currentContentTarget) ? Color.green : Color.yellow);
            }
            hasHit = Physics.Raycast(ray, out hit, raycastDistance, gazeLayerMask, QueryTriggerInteraction.Collide);
        }

        // Classify: is the hit content (artifact/card) or something else (wall, agent, prop)?
        string contentTargetName = "";
        string rawTargetName = "";
        if (hasHit)
        {
            contentTargetName = IdentifyContentTarget(hit);   // "" when not content
            rawTargetName = hit.collider.gameObject.name;     // always populated when we hit
        }

        // Always report the RAW target. External consumers (e.g. MuseumAgentController's
        // "is the user looking at me" check) rely on this — even when the hit is the agent
        // itself, which is non-content for engagement purposes.
        currentTarget = rawTargetName;

        bool hasContentHit = !string.IsNullOrEmpty(contentTargetName);

        if (hasContentHit)
        {
            // Hit a content artifact — this is the only path that drives dwell/engagement.
            timeSinceLastHit = 0f;
            timeOnNonContent = 0f;

            if (contentTargetName == lastContentTarget)
            {
                // Same artifact — accumulate
                currentDwellTime += Time.deltaTime;
                totalGazeDuration += Time.deltaTime;

                if (!objectGazeTimes.ContainsKey(contentTargetName))
                    objectGazeTimes[contentTargetName] = 0f;
                objectGazeTimes[contentTargetName] += Time.deltaTime;
            }
            else
            {
                // New artifact — start a new episode
                if (showDebugLogs && !string.IsNullOrEmpty(lastContentTarget))
                {
                    Debug.Log($"🎯 [ControllerGazeTracker] Content target changed: {lastContentTarget} ({currentDwellTime:F1}s) → {contentTargetName}");
                }

                lastContentTarget = contentTargetName;
                currentDwellTime = Time.deltaTime;
                gazeEventCount++;
            }

            currentContentTarget = contentTargetName;
        }
        else if (hasHit)
        {
            // Hit non-content (wall, agent, prop) — no dwell accumulation.
            // Short glances across non-content are tolerated via nonContentGracePeriod;
            // sustained off-artifact gaze then *decays* dwell rather than resetting it,
            // so users who briefly look at decoration before returning to the artifact
            // keep their episode, but users who wander off lose it.
            timeSinceLastHit = 0f;      // we did hit something — just not content
            timeOnNonContent += Time.deltaTime;

            if (timeOnNonContent >= nonContentGracePeriod && currentDwellTime > 0f)
            {
                currentDwellTime = Mathf.Max(0f, currentDwellTime - Time.deltaTime * nonContentDecayMultiplier);

                if (currentDwellTime <= 0.01f)
                {
                    if (!string.IsNullOrEmpty(currentContentTarget) && showDebugLogs)
                    {
                        Debug.Log($"🎯 [ControllerGazeTracker] Content dwell decayed to 0 — gaze is on non-content");
                    }
                    currentContentTarget = "";
                    lastContentTarget = "";
                    currentDwellTime = 0f;
                }
            }
        }
        else
        {
            // No hit at all — existing grace period before clearing.
            timeSinceLastHit += Time.deltaTime;

            if (timeSinceLastHit >= gazeResetGracePeriod)
            {
                if (!string.IsNullOrEmpty(currentContentTarget) && showDebugLogs)
                {
                    Debug.Log($"🎯 [ControllerGazeTracker] Gaze ended: {currentContentTarget} (dwelled {currentDwellTime:F1}s)");
                }

                currentContentTarget = "";
                currentDwellTime = 0f;
                lastContentTarget = "";
                timeOnNonContent = 0f;
            }
        }
    }

    /// <summary>
    /// Returns the artifact ID at the hit point when the hit is content
    /// (InteractiveObject.name or HiddenCard.cardID), or "" when the hit is on
    /// non-content geometry (walls, floors, decorations, the AI agent, etc.).
    ///
    /// This is the key thesis change: dwell on non-content no longer accumulates,
    /// so the engagement signal reflects attention to museum content rather than
    /// attention to the VR environment itself.
    /// </summary>
    string IdentifyContentTarget(RaycastHit hit)
    {
        InteractiveObject io = hit.collider.GetComponentInParent<InteractiveObject>();
        if (io != null) return io.gameObject.name;

        HiddenCard card = hit.collider.GetComponentInParent<HiddenCard>();
        if (card != null) return card.cardID;

        return "";
    }

    Transform GetActiveController()
    {
        // Prefer right controller
        if (rightControllerTransform != null && rightControllerTransform.gameObject.activeInHierarchy)
            return rightControllerTransform;

        if (leftControllerTransform != null && leftControllerTransform.gameObject.activeInHierarchy)
            return leftControllerTransform;

        return null;
    }

    // ============================================================================
    // PUBLIC API - Used by EngagementClassifier
    // ============================================================================

    /// <summary>
    /// Check if user has focused gaze on an object (controller pointing)
    /// This replaces HeadTrackingAnalyzer.GetGazeDuration() for engagement
    /// </summary>
    public bool IsGazeFocused()
    {
        return currentDwellTime >= focusedGazeThreshold;
    }

    /// <summary>
    /// Get current gaze/pointing duration on target
    /// </summary>
    public float GetGazeDuration()
    {
        return currentDwellTime;
    }

    /// <summary>
    /// Get the RAW target the controller is currently pointing at — including
    /// walls, the AI agent, and decorations. Use this only when you need the
    /// literal hit (e.g. "is the user pointing at the agent?"). For engagement-
    /// related queries use GetCurrentContentTarget() instead.
    /// </summary>
    public string GetCurrentTarget()
    {
        return currentTarget;
    }

    /// <summary>
    /// Get the current CONTENT target (InteractiveObject name or HiddenCard ID),
    /// or empty string when gaze is on non-content. This is the artifact-level
    /// signal used by ArtifactEpisodeLogger and by engagement-consuming code.
    /// </summary>
    public string GetCurrentContentTarget()
    {
        return currentContentTarget;
    }

    /// <summary>
    /// Check if controller is pointing at specific object (raw match — includes
    /// non-content targets).
    /// </summary>
    public bool IsPointingAt(string objectId)
    {
        return currentTarget == objectId;
    }

    /// <summary>
    /// Check if controller is currently pointing at the given content artifact.
    /// </summary>
    public bool IsGazingAtContent(string artifactId)
    {
        return currentContentTarget == artifactId;
    }

    /// <summary>
    /// Get total time spent pointing at objects this session
    /// </summary>
    public float GetTotalGazeTime()
    {
        return totalGazeDuration;
    }

    /// <summary>
    /// Get gaze time for specific object
    /// </summary>
    public float GetObjectGazeTime(string objectId)
    {
        return objectGazeTimes.ContainsKey(objectId) ? objectGazeTimes[objectId] : 0f;
    }

    /// <summary>
    /// Get number of distinct gaze events (target changes)
    /// </summary>
    public int GetGazeEventCount()
    {
        return gazeEventCount;
    }

    // ============================================================================
    // FIREBASE LOGGING
    // ============================================================================

    async void LogGazeToFirebase()
    {
        if (!FirebaseLogger.HasSession)
            return;

        // Only log CONTENT gaze — wall/floor/agent hits are no longer recorded.
        // This keeps the analysis dataset focused on artifact attention.
        if (string.IsNullOrEmpty(currentContentTarget))
            return;

        try
        {
            var data = new Dictionary<string, object>
            {
                { "contentTarget", currentContentTarget },
                { "rawTarget", currentTarget },
                { "dwellTime", currentDwellTime },
                { "isFocused", IsGazeFocused() },
                { "totalGazeTime", totalGazeDuration },
                { "gazeEventCount", gazeEventCount },
                { "phase", SessionPhaseManager.Instance != null
                    ? SessionPhaseManager.Instance.GetPhase()
                    : SessionPhaseManager.PHASE_MAIN }
            };

            string docId = FirebaseLogger.GenerateDocId("controller_gaze");
            await FirebaseLogger.LogSessionData("controllerGaze", data, docId, "[ControllerGazeTracker]");

            if (showDebugLogs)
            {
                Debug.Log($"📊 [ControllerGazeTracker] Logged content gaze: {currentContentTarget} ({currentDwellTime:F1}s, focused: {IsGazeFocused()})");
            }
        }
        catch (System.Exception e)
        {
            Debug.LogError($"[ControllerGazeTracker] Firebase error: {e.Message}");
        }
    }
}