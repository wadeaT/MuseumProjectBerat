using UnityEngine;
using System.Collections.Generic;

/// <summary>
/// AGENT FIREBASE LOGGER — Centralized logging for agent system.
///
/// Writes to two Firebase collections:
///   agentInterventions — each suggestion/interaction event
///   agentPresence      — periodic proximity + state snapshots
///
/// All methods are static for easy access from any agent component.
/// Uses FirebaseLogger.LogSessionData for session-scoped writes.
/// </summary>
public static class AgentFirebaseLogger
{
    private const string INTERVENTIONS_COLLECTION = "agentInterventions";
    private const string PRESENCE_COLLECTION = "agentPresence";
    private const string CALLER_TAG = "[AgentFirebaseLogger]";

    // ============================================================================
    // INTERVENTION LOGGING
    // ============================================================================

    /// <summary>
    /// Log an agent intervention event (approach, suggestion, guide, dismiss).
    ///
    /// Optional rich-context params (currentRoom / contentEngagementScore /
    /// explorationEngagementScore) are added to the document only when the caller
    /// supplies them. This keeps the dismiss / static-agent call sites compatible
    /// without forcing them to compute fields they don't have.
    /// </summary>
    public static async void LogIntervention(
        string interventionType,
        string triggerReason,
        EngagementLevel engagementLevel,
        int interventionNumber,
        string currentRoom = null,
        float? contentEngagementScore = null,
        float? explorationEngagementScore = null)
    {
        if (!FirebaseLogger.HasSession) return;

        try
        {
            var data = new Dictionary<string, object>
            {
                { "interventionType", interventionType },
                { "triggerReason", triggerReason },
                { "engagementLevel", engagementLevel.ToString() },
                { "engagementScore", (int)engagementLevel },
                { "interventionNumber", interventionNumber },
                { "condition", GetConditionString() }
            };

            // Add smoothed engagement score if available
            if (EngagementClassifier.Instance != null)
            {
                data["smoothedScore"] = EngagementClassifier.Instance.GetSmoothedEngagementScore();
            }

            // Add engagement trend if available
            if (TemporalEngagementAnalyzer.Instance != null)
            {
                data["engagementTrend"] = TemporalEngagementAnalyzer.Instance.GetCurrentTrend().ToString();
            }

            // Optional rich-context fields — only written when the caller supplies them.
            if (currentRoom != null) data["currentRoom"] = currentRoom;
            if (contentEngagementScore.HasValue) data["contentEngagementScore"] = contentEngagementScore.Value;
            if (explorationEngagementScore.HasValue) data["explorationEngagementScore"] = explorationEngagementScore.Value;

            string docId = FirebaseLogger.GenerateDocId("intervention");
            await FirebaseLogger.LogSessionData(INTERVENTIONS_COLLECTION, data, docId, CALLER_TAG);
        }
        catch (System.Exception e)
        {
            Debug.LogError($"{CALLER_TAG} LogIntervention error: {e.Message}");
        }
    }

    /// <summary>
    /// Log the suggestion text and target object for a delivered suggestion.
    /// `interventionNumber` (optional) lets analysis join this row to the matching
    /// `intervention` and `interventionWindow` documents for the same event.
    /// </summary>
    public static async void LogSuggestion(
        string suggestionText,
        string targetObject,
        AgentState agentState,
        int interventionNumber = -1)
    {
        if (!FirebaseLogger.HasSession) return;

        try
        {
            var data = new Dictionary<string, object>
            {
                { "suggestionText", suggestionText },
                { "targetObject", targetObject },
                { "agentState", agentState.ToString() },
                { "condition", GetConditionString() }
            };

            if (interventionNumber >= 0) data["interventionNumber"] = interventionNumber;

            string docId = FirebaseLogger.GenerateDocId("suggestion");
            await FirebaseLogger.LogSessionData(INTERVENTIONS_COLLECTION, data, docId, CALLER_TAG);
        }
        catch (System.Exception e)
        {
            Debug.LogError($"{CALLER_TAG} LogSuggestion error: {e.Message}");
        }
    }

    /// <summary>
    /// Log a panel-surface intervention with the full engagement context snapshot.
    /// This is the richer counterpart to LogIntervention, written whenever the new
    /// AgentInterventionPanel actually surfaces a message. Captures the dual-axis
    /// engagement scores, the current room, and the suggested target artifact so
    /// post-hoc analysis can correlate *why* the agent intervened with *what* it
    /// suggested and whether the user engaged afterwards.
    /// </summary>
    public static async void LogPanelIntervention(
        string triggerReason,
        string currentRoom,
        string suggestedTarget,
        float contentEngagementScore,
        float explorationEngagementScore,
        AgentState agentState,
        int interventionNumber)
    {
        if (!FirebaseLogger.HasSession) return;

        try
        {
            var data = new Dictionary<string, object>
            {
                { "interventionType", "panel" },
                { "triggerReason", triggerReason ?? "" },
                { "currentRoom", currentRoom ?? "" },
                { "suggestedTarget", suggestedTarget ?? "" },
                { "contentEngagementScore", contentEngagementScore },
                { "explorationEngagementScore", explorationEngagementScore },
                { "agentState", agentState.ToString() },
                { "interventionNumber", interventionNumber },
                { "condition", GetConditionString() }
            };

            // Add engagement level + smoothed score for parity with LogIntervention.
            if (EngagementClassifier.Instance != null)
            {
                data["engagementLevel"] = EngagementClassifier.Instance.GetEngagementLevel().ToString();
                data["smoothedScore"] = EngagementClassifier.Instance.GetSmoothedEngagementScore();
            }

            string docId = FirebaseLogger.GenerateDocId("panelIntervention");
            await FirebaseLogger.LogSessionData(INTERVENTIONS_COLLECTION, data, docId, CALLER_TAG);
        }
        catch (System.Exception e)
        {
            Debug.LogError($"{CALLER_TAG} LogPanelIntervention error: {e.Message}");
        }
    }

    // ============================================================================
    // STATE CHANGE LOGGING
    // ============================================================================

    /// <summary>
    /// Log agent state transitions (for analyzing behavior patterns).
    /// </summary>
    public static async void LogStateChange(
        AgentState previousState,
        AgentState newState,
        float timeInPreviousState,
        EngagementLevel engagementLevel)
    {
        if (!FirebaseLogger.HasSession) return;

        try
        {
            var data = new Dictionary<string, object>
            {
                { "previousState", previousState.ToString() },
                { "newState", newState.ToString() },
                { "timeInPreviousState", timeInPreviousState },
                { "engagementLevel", engagementLevel.ToString() },
                { "condition", GetConditionString() }
            };

            string docId = FirebaseLogger.GenerateDocId("stateChange");
            await FirebaseLogger.LogSessionData(PRESENCE_COLLECTION, data, docId, CALLER_TAG);
        }
        catch (System.Exception e)
        {
            Debug.LogError($"{CALLER_TAG} LogStateChange error: {e.Message}");
        }
    }

    // ============================================================================
    // PRESENCE LOGGING (periodic)
    // ============================================================================

    /// <summary>
    /// Log periodic agent presence snapshot (proximity, state, room).
    /// Called every ~5 seconds by MuseumAgentController.
    /// </summary>
    public static async void LogPresence(
        AgentState agentState,
        float distanceToPlayer,
        string currentRoom)
    {
        if (!FirebaseLogger.HasSession) return;

        try
        {
            var data = new Dictionary<string, object>
            {
                { "agentState", agentState.ToString() },
                { "distanceToPlayer", distanceToPlayer },
                { "currentRoom", currentRoom },
                { "condition", GetConditionString() }
            };

            // Add engagement context
            if (EngagementClassifier.Instance != null)
            {
                data["engagementLevel"] = EngagementClassifier.Instance.GetEngagementLevel().ToString();
                data["smoothedScore"] = EngagementClassifier.Instance.GetSmoothedEngagementScore();
            }

            string docId = FirebaseLogger.GenerateDocId("presence");
            await FirebaseLogger.LogSessionData(PRESENCE_COLLECTION, data, docId, CALLER_TAG);
        }
        catch (System.Exception e)
        {
            Debug.LogError($"{CALLER_TAG} LogPresence error: {e.Message}");
        }
    }

    // ============================================================================
    // POST-INTERVENTION WINDOW (behavioral delta)
    // ============================================================================

    /// <summary>
    /// Log a snapshot of the 20–30s window after an intervention so we can tell
    /// whether behavior changed. Captures opens during the window, current reading
    /// engagement, and pre/post engagement scores. Joins to the matching
    /// `intervention` document via `interventionNumber`.
    /// </summary>
    public static async void LogInterventionWindow(
        int interventionNumber,
        string currentRoom,
        EngagementLevel preLevel,
        EngagementLevel postLevel,
        float preSmoothedScore,
        float postSmoothedScore,
        int opensDuringWindow,
        float readingEngagementAtEnd,
        bool wasReadingAtEnd,
        float windowSeconds)
    {
        if (!FirebaseLogger.HasSession) return;

        try
        {
            var data = new Dictionary<string, object>
            {
                { "interventionNumber", interventionNumber },
                { "currentRoom", currentRoom ?? "" },
                { "preLevel", preLevel.ToString() },
                { "postLevel", postLevel.ToString() },
                { "preSmoothedScore", preSmoothedScore },
                { "postSmoothedScore", postSmoothedScore },
                { "smoothedScoreDelta", postSmoothedScore - preSmoothedScore },
                { "engagementLevelDelta", (int)postLevel - (int)preLevel },
                { "opensDuringWindow", opensDuringWindow },
                { "readingEngagementAtEnd", readingEngagementAtEnd },
                { "wasReadingAtEnd", wasReadingAtEnd },
                { "windowSeconds", windowSeconds },
                { "condition", GetConditionString() }
            };

            string docId = FirebaseLogger.GenerateDocId("interventionWindow");
            await FirebaseLogger.LogSessionData(INTERVENTIONS_COLLECTION, data, docId, CALLER_TAG);
        }
        catch (System.Exception e)
        {
            Debug.LogError($"{CALLER_TAG} LogInterventionWindow error: {e.Message}");
        }
    }

    // ============================================================================
    // POST-INTERVENTION EFFECT (key paper metric)
    // ============================================================================

    /// <summary>
    /// Log engagement state 20 seconds after an intervention.
    /// Comparing pre-intervention vs post-intervention engagement is the
    /// primary measure of agent effectiveness for the paper.
    /// </summary>
    public static async void LogPostInterventionEffect(
        EngagementLevel postEngagementLevel,
        float postSmoothedScore,
        int interventionNumber)
    {
        if (!FirebaseLogger.HasSession) return;

        try
        {
            var data = new Dictionary<string, object>
            {
                { "postEngagementLevel", postEngagementLevel.ToString() },
                { "postEngagementScore", (int)postEngagementLevel },
                { "postSmoothedScore", postSmoothedScore },
                { "interventionNumber", interventionNumber },
                { "measurementDelay", 20f },
                { "condition", GetConditionString() }
            };

            // Add trend if available
            if (TemporalEngagementAnalyzer.Instance != null)
            {
                data["postTrend"] = TemporalEngagementAnalyzer.Instance.GetCurrentTrend().ToString();
            }

            string docId = FirebaseLogger.GenerateDocId("postEffect");
            await FirebaseLogger.LogSessionData(INTERVENTIONS_COLLECTION, data, docId, CALLER_TAG);
        }
        catch (System.Exception e)
        {
            Debug.LogError($"{CALLER_TAG} LogPostInterventionEffect error: {e.Message}");
        }
    }

    // ============================================================================
    // HIGHLIGHT INTERVENTION (perceptual cue surface)
    // ============================================================================

    /// <summary>
    /// Log a perceptual-highlight intervention fired by the AgentAttentionDirector.
    /// Distinct from the LLM-bubble / panel intervention so analysis can split
    /// the two surfaces. Joined to the controller's parent intervention row by
    /// `interventionNumber` — a single trigger writes:
    ///   • LogIntervention (controller)         — the trigger context
    ///   • LogHighlightIntervention (this)      — the cue itself
    ///   • LogHighlightFollowThrough (this)     — the user's response
    /// </summary>
    public static async void LogHighlightIntervention(
        string targetName,
        string targetType,
        string roomId,
        EngagementLevel engagementLevel,
        int interventionNumber,
        string triggerReason = "",
        string highlightMode = "")
    {
        if (!FirebaseLogger.HasSession) return;

        try
        {
            var data = new Dictionary<string, object>
            {
                { "interventionType", "highlight" },
                { "targetName", targetName ?? "" },
                { "targetType", targetType ?? "" },
                { "currentRoom", roomId ?? "" },
                { "roomName", roomId ?? "" },
                { "engagementLevel", engagementLevel.ToString() },
                { "engagementLevelAtTrigger", engagementLevel.ToString() },
                { "engagementScore", (int)engagementLevel },
                { "interventionNumber", interventionNumber },
                { "triggerReason", triggerReason ?? "" },
                { "highlightMode", highlightMode ?? "" },
                { "condition", GetConditionString() },
                { "participantId", GetParticipantIdString() },
                { "timestamp", System.DateTime.UtcNow.ToString("o") }
            };

            if (EngagementClassifier.Instance != null)
                data["smoothedScore"] = EngagementClassifier.Instance.GetSmoothedEngagementScore();

            string docId = FirebaseLogger.GenerateDocId("highlightIntervention");
            await FirebaseLogger.LogSessionData(INTERVENTIONS_COLLECTION, data, docId, CALLER_TAG);
        }
        catch (System.Exception e)
        {
            Debug.LogError($"{CALLER_TAG} LogHighlightIntervention error: {e.Message}");
        }
    }

    /// <summary>
    /// Log the follow-through outcome of a highlight intervention. Joined back
    /// to the LogHighlightIntervention row via `interventionNumber`. Three
    /// behavioural outcomes are recorded:
    ///   • userOpenedTarget       — user opened the highlighted object's panel/card
    ///   • userGazedAtTarget      — head-dot ≥ 0.85 for ≥ 1.5s within 15s window
    ///   • latencyToInteraction   — seconds from highlight to first meaningful open,
    ///                              or -1 when no interaction occurred (see hadInteractionInWindow flag).
    /// </summary>
    public static async void LogHighlightFollowThrough(
        int interventionNumber,
        bool userOpenedTarget,
        bool userGazedAtTarget,
        float latencyToInteraction,
        string triggerReason = "",
        string highlightMode = "",
        string roomId = "",
        string targetName = "",
        EngagementLevel engagementLevelAtTrigger = EngagementLevel.Neutral)
    {
        if (!FirebaseLogger.HasSession) return;

        try
        {
            // NaN serialisation is brittle in some Firebase client libraries —
            // write a -1 sentinel and a separate boolean for safer querying.
            bool hadInteraction = !float.IsNaN(latencyToInteraction);

            var data = new Dictionary<string, object>
            {
                { "eventType", "highlightFollowThrough" },
                { "interventionNumber", interventionNumber },
                { "userOpenedTarget", userOpenedTarget },
                { "userGazedAtTarget", userGazedAtTarget },
                { "hadInteractionInWindow", hadInteraction },
                { "latencyToInteraction", hadInteraction ? latencyToInteraction : -1f },
                { "triggerReason", triggerReason ?? "" },
                { "highlightMode", highlightMode ?? "" },
                { "currentRoom", roomId ?? "" },
                { "roomName", roomId ?? "" },
                { "targetName", targetName ?? "" },
                { "engagementLevelAtTrigger", engagementLevelAtTrigger.ToString() },
                { "condition", GetConditionString() },
                { "participantId", GetParticipantIdString() },
                { "timestamp", System.DateTime.UtcNow.ToString("o") }
            };

            string docId = FirebaseLogger.GenerateDocId("highlightFollowThrough");
            await FirebaseLogger.LogSessionData(INTERVENTIONS_COLLECTION, data, docId, CALLER_TAG);
        }
        catch (System.Exception e)
        {
            Debug.LogError($"{CALLER_TAG} LogHighlightFollowThrough error: {e.Message}");
        }
    }

    // ============================================================================
    // SESSION SUMMARY
    // ============================================================================

    /// <summary>
    /// Log final agent session summary. Call at end of session.
    /// </summary>
    public static async void LogSessionSummary(int totalInterventions, string lastRoom)
    {
        if (!FirebaseLogger.HasSession) return;

        try
        {
            var data = new Dictionary<string, object>
            {
                { "totalInterventions", totalInterventions },
                { "lastRoom", lastRoom },
                { "condition", GetConditionString() }
            };

            await FirebaseLogger.MergeSessionData(INTERVENTIONS_COLLECTION, data, "summary", CALLER_TAG);
        }
        catch (System.Exception e)
        {
            Debug.LogError($"{CALLER_TAG} LogSessionSummary error: {e.Message}");
        }
    }

    // ============================================================================
    // HELPERS
    // ============================================================================

    static string GetConditionString()
    {
        if (ExperimentConditionManager.Instance != null)
            return ExperimentConditionManager.Instance.condition.ToString();
        return "Unknown";
    }

    static string GetParticipantIdString()
    {
        if (PlayerManager.Instance != null && !string.IsNullOrEmpty(PlayerManager.Instance.userId))
            return PlayerManager.Instance.userId;
        return "";
    }
}
