using UnityEngine;
using System.Collections;
using System.Collections.Generic;

/// <summary>
/// STATIC AGENT BEHAVIOR — Condition 2 (engagement-blind control).
///
/// The static agent:
///   - Follows the player at a fixed distance
///   - Delivers a pre-scripted suggestion every 90 seconds
///   - Does NOT read engagement data
///   - Rotates through a pool of ~15 generic suggestions
///   - Responds to direct interaction with generic encouragement
///
/// This component works WITH MuseumAgentController (which handles
/// movement and visibility), but OVERRIDES the engagement-driven
/// state logic. The controller's Update detects StaticAgent condition
/// and skips adaptive logic, while this component manages interventions.
///
/// Controls for: agent presence, intervention frequency, social effect.
/// </summary>
public class AgentStaticBehavior : MonoBehaviour
{
    // ============================================================================
    // CONFIGURATION
    // ============================================================================

    [Header("Intervention Timing")]
    [Tooltip("Seconds between each scripted suggestion")]
    public float interventionInterval = 90f;

    [Tooltip("Random variance (+/- seconds) to avoid robotic regularity")]
    public float intervalVariance = 10f;

    [Header("Follow Distance")]
    [Tooltip("Static agent follows at this distance")]
    public float followDistance = 4f;

    [Header("Debug")]
    public bool showDebugLogs = true;

    // ============================================================================
    // SUGGESTION POOL
    // ============================================================================

    private readonly List<string> suggestionPool = new List<string>
    {
        "Have you explored the bedroom yet?",
        "The kitchen has some interesting cooking tools.",
        "Try looking at the decorations on the walls.",
        "There are hidden cards around — keep an eye out!",
        "The workshop has weaving equipment from the Ottoman era.",
        "Check out the fireplace area.",
        "The ceiling decorations in this room are beautiful.",
        "There's a nice view from the balcony.",
        "Have you noticed the patterns on the rugs?",
        "The guest room has some unique furniture pieces.",
        "Try examining the items on the shelves.",
        "There are interesting details on the wooden carvings.",
        "The archive room has historical documents.",
        "Look closely at the metalwork — the craftsmanship is incredible.",
        "Have you collected any badges yet? Try examining more objects!"
    };

    private readonly string genericResponse = "Feel free to explore! Let me know if you need anything.";

    // ============================================================================
    // INTERNAL STATE
    // ============================================================================

    private float nextInterventionTime = 0f;
    private int suggestionIndex = 0;
    private int interventionCount = 0;
    private MuseumAgentController agentController;
    private Coroutine returnToPassiveRoutine;

    // ============================================================================
    // UNITY LIFECYCLE
    // ============================================================================

    void Start()
    {
        agentController = GetComponent<MuseumAgentController>();

        // Only enable for StaticAgent condition
        if (ExperimentConditionManager.Instance == null ||
            ExperimentConditionManager.Instance.condition != ExperimentCondition.StaticAgent)
        {
            enabled = false;
            return;
        }

        // Set first intervention with slight delay
        ScheduleNextIntervention();

        // Shuffle suggestion pool for variety between participants
        ShuffleSuggestions();

        // Set agent to passive follow mode
        if (agentController != null)
        {
            agentController.SetState(AgentState.Passive);
        }

        if (showDebugLogs)
            Debug.Log("[AgentStaticBehavior] Static agent initialized — fixed 90s intervention cycle");
    }

    void Update()
    {
        // Acclimation gate: suppress scheduled interventions during the warm-up
        // window. We DON'T reschedule nextInterventionTime here — we just delay
        // delivery by one frame at a time. Once acclimation ends the next timer
        // tick fires normally.
        if (SessionPhaseManager.Instance != null && SessionPhaseManager.Instance.IsAcclimating())
        {
            return;
        }

        if (Time.time >= nextInterventionTime)
        {
            DeliverNextSuggestion();
            ScheduleNextIntervention();
        }
    }

    // ============================================================================
    // INTERVENTION DELIVERY
    // ============================================================================

    void DeliverNextSuggestion()
    {
        if (agentController == null) return;
        if (interventionCount >= agentController.maxInterventionsPerSession) return;

        interventionCount++;
        string suggestion = suggestionPool[suggestionIndex % suggestionPool.Count];
        suggestionIndex++;

        // Briefly move closer for delivery
        if (agentController != null)
        {
            agentController.SetState(AgentState.Ambient);
        }

        // Show speech bubble
        if (agentController.speechBubble != null)
        {
            agentController.speechBubble.ShowMessage(suggestion, 6f);
        }

        // Log to Firebase
        AgentFirebaseLogger.LogIntervention(
            interventionType: "static_scheduled",
            triggerReason: "fixed_timer",
            engagementLevel: EngagementClassifier.Instance != null
                ? EngagementClassifier.Instance.GetEngagementLevel()
                : EngagementLevel.Neutral,
            interventionNumber: interventionCount
        );

        AgentFirebaseLogger.LogSuggestion(suggestion, "", AgentState.Ambient);

        if (showDebugLogs)
        {
            Debug.Log($"[AgentStaticBehavior] Suggestion #{interventionCount}: \"{suggestion}\"");
        }

        // Return to passive after delivery.
        // Coroutine (not Invoke) so the delayed callback is tied to this MonoBehaviour's
        // lifecycle — on disable or destroy the coroutine is killed automatically, and
        // we can't accidentally touch a destroyed agentController reference.
        if (returnToPassiveRoutine != null) StopCoroutine(returnToPassiveRoutine);
        returnToPassiveRoutine = StartCoroutine(ReturnToPassiveDelayed(5f));
    }

    IEnumerator ReturnToPassiveDelayed(float delay)
    {
        yield return new WaitForSeconds(delay);
        ReturnToPassive();
        returnToPassiveRoutine = null;
    }

    void ReturnToPassive()
    {
        if (agentController != null)
        {
            agentController.SetState(AgentState.Passive);
        }
    }

    void OnDisable()
    {
        // Belt-and-braces: Unity already stops coroutines on disable, but clearing the
        // handle prevents a stale reference if this component is re-enabled later.
        if (returnToPassiveRoutine != null)
        {
            StopCoroutine(returnToPassiveRoutine);
            returnToPassiveRoutine = null;
        }
    }

    // ============================================================================
    // DIRECT INTERACTION (user points at agent)
    // ============================================================================

    /// <summary>
    /// Called when user interacts with the static agent directly.
    /// Returns generic encouragement (engagement-blind).
    /// </summary>
    public void OnUserInteraction()
    {
        if (agentController != null && agentController.speechBubble != null)
        {
            agentController.speechBubble.ShowMessage(genericResponse, 4f);
        }

        AgentFirebaseLogger.LogIntervention(
            interventionType: "static_response",
            triggerReason: "user_initiated",
            engagementLevel: EngagementClassifier.Instance != null
                ? EngagementClassifier.Instance.GetEngagementLevel()
                : EngagementLevel.Neutral,
            interventionNumber: interventionCount
        );

        if (showDebugLogs)
            Debug.Log("[AgentStaticBehavior] User interaction → generic response");
    }

    // ============================================================================
    // HELPERS
    // ============================================================================

    void ScheduleNextIntervention()
    {
        float variance = Random.Range(-intervalVariance, intervalVariance);
        nextInterventionTime = Time.time + interventionInterval + variance;
    }

    void ShuffleSuggestions()
    {
        // Fisher-Yates shuffle
        for (int i = suggestionPool.Count - 1; i > 0; i--)
        {
            int j = Random.Range(0, i + 1);
            string temp = suggestionPool[i];
            suggestionPool[i] = suggestionPool[j];
            suggestionPool[j] = temp;
        }
    }
}
