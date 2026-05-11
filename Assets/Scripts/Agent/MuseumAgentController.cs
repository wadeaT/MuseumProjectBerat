using UnityEngine;
using UnityEngine.AI;
using System.Collections.Generic;

/// <summary>
/// MUSEUM AGENT CONTROLLER — Main state machine for the AI museum guide.
///
/// 5 agent states driven by EngagementClassifier:
///   HighlyEngaged → INVISIBLE     (stay out of sight)
///   Engaged       → PASSIVE       (visible at distance, idle)
///   Neutral       → AMBIENT       (medium distance, subtle gestures)
///   Disengaged    → PROACTIVE     (approach, offer suggestion)
///   HighlyDiseng. → GUIDE         (walk to user, offer guided tour)
///
/// The controller handles:
///   - State transitions with hysteresis
///   - Positioning relative to the player
///   - Cooldown management
///   - Delegation to AgentSuggestionEngine for content
///   - Firebase logging via AgentFirebaseLogger
///
/// Attach to the agent prefab. Requires a child with the visual model.
/// The ExperimentConditionManager determines if this is adaptive or static.
/// </summary>
public class MuseumAgentController : MonoBehaviour
{
    public static MuseumAgentController Instance { get; private set; }

    // ============================================================================
    // CONFIGURATION
    // ============================================================================

    [Header("Agent State")]
    [Tooltip("Current agent behavior state")]
    public AgentState currentState = AgentState.Invisible;

    [Header("Player Reference")]
    [Tooltip("Assign the player transform, or it will be found by tag")]
    public Transform playerTransform;

    [Tooltip("HMD / Main Camera transform — used for visibility checks so the agent tracks where the player LOOKS, not where the rig faces. Falls back to Camera.main.")]
    public Transform headTransform;

    [Header("Distance Settings (meters)")]
    [Tooltip("Distance when PASSIVE")]
    public float passiveDistance = 5f;

    [Tooltip("Distance when AMBIENT")]
    public float ambientDistance = 3f;

    [Tooltip("Distance when PROACTIVE")]
    public float proactiveDistance = 1.5f;

    [Tooltip("Distance when INVISIBLE (move away)")]
    public float invisibleDistance = 10f;

    [Header("Movement")]
    [Tooltip("Agent movement speed (m/s) for AMBIENT states (Passive, Ambient). Keep low (≤1.2) so users can see it move.")]
    public float moveSpeed = 1f;

    [Tooltip("Agent movement speed (m/s) for INTERVENTION states (Proactive, Guide). Slightly faster catch-up, but should still feel grounded.")]
    public float interventionSpeed = 1.2f;

    [Tooltip("Hard upper cap on navAgent.speed regardless of state. Prevents stale Inspector values or future code paths from making the agent fly.")]
    public float maxSpeedCap = 1.5f;

    [Tooltip("How quickly agent rotates to face target")]
    public float rotationSpeed = 3f;

    [Tooltip("Seconds before agent picks a new position — higher = more stable")]
    public float repositionCooldownDuration = 10f;

    [Tooltip("How far the player must walk before agent follows (meters)")]
    public float playerMoveThreshold = 3f;

    [Tooltip("Degrees from player forward — agent stays inside this cone so it's always visible")]
    public float visibilityAngle = 35f;

    [Tooltip("Seconds agent can be out of player view before forcing a reposition")]
    public float outOfViewTolerance = 1.5f;

    [Tooltip("Layers the agent treats as walls when sanity-checking a candidate position. Default = everything; deselect Player / IgnoreRaycast / UI / your XR rig layer to prevent self-hits.")]
    public LayerMask wallRaycastMask = ~0;

    [Header("NavMesh Targeting")]
    [Tooltip("Radius for NavMesh.SamplePosition when validating a movement candidate. Tight (≈0.30m) so we don't snap across thin walls into a different room.")]
    [SerializeField] private float navMeshSampleRadius = 0.30f;

    [Tooltip("Maximum allowed distance between the requested candidate and the NavMesh-snapped point. If the snap moves further than this, the candidate is rejected — prevents the 'sampled to a far-away NavMesh cell across a wall' failure mode.")]
    [SerializeField] private float maxSampleDrift = 0.30f;

    [Header("Timing")]
    [Tooltip("Seconds before engagement change triggers state change")]
    public float stateChangeHysteresis = 5f;

    [Tooltip("Unified cooldown after a successful intervention (seconds). Used in highlight-only mode where the perceptual highlight is the only intervention surface — replaces the legacy proactiveCooldown/guideCooldown branch. AgentAttentionDirector enforces its own global cooldown on top of this; this value should be ≤ the director's max so the controller doesn't gate before the director sees the next attempt.")]
    public float interventionCooldown = 60f;

    [Tooltip("Brief retry delay after the director declines an intervention (no eligible target / cooldown / already active). Stops the controller hammering TryHighlight every frame while still letting it try again soon when conditions change (room change, new target activated, etc.).")]
    public float declineRetryDelay = 5f;

    [Tooltip("Cooldown after PROACTIVE intervention (seconds). Legacy — only used when experimentHighlightOnlyMode is false.")]
    public float proactiveCooldown = 60f;

    [Tooltip("Cooldown after GUIDE intervention (seconds). Legacy — only used when experimentHighlightOnlyMode is false.")]
    public float guideCooldown = 90f;

    [Tooltip("Cooldown after user dismisses agent (seconds)")]
    public float dismissCooldown = 120f;

    [Tooltip("Max interventions per session")]
    public int maxInterventionsPerSession = 15;

    [Tooltip("Suppress interventions if the user opened an object/card within this many seconds. Prevents the agent from pestering a user who is actively engaging with content. Lowered from 15→10 so the agent gets a fighting chance early in the session — a 0.69s accidental touch shouldn't grant a 15-second pestering shield.")]
    public float minSecondsSinceLastContentOpen = 10f;

    [Header("Escalation Timers")]
    [Tooltip("Seconds of sustained Disengaged before escalating to PROACTIVE")]
    public float disengagedEscalationTime = 15f;

    [Tooltip("Seconds of sustained HighlyDisengaged before escalating to GUIDE")]
    public float highlyDisengagedEscalationTime = 10f;

    [Header("Interaction")]
    [Tooltip("Seconds user must look at agent to trigger ambient comment")]
    public float gazeInteractionThreshold = 2f;

    [Header("Visual")]
    [Tooltip("The agent's visual model (child object)")]
    public GameObject agentVisual;

    [Tooltip("The speech bubble UI for suggestions (legacy fallback — used when agentPanel is unassigned, and for lightweight ambient comments)")]
    public AgentSpeechBubble speechBubble;

    [Tooltip("Front-of-user intervention panel (standalone scene canvas — not a child of the agent). If assigned OR AgentInterventionPanel.Instance exists in the scene, it replaces the speech bubble as the primary suggestion surface. Leave empty to keep the old bubble-only flow.")]
    public AgentInterventionPanel agentPanel;

    [Header("Speech Bubble (ambient comments)")]
    [Tooltip("Minimum seconds between any two ambient speech-bubble messages. Acts as a safety floor, not the main pacing knob — the ambient loop's interval (ambientRoomFactIntervalMin/Max) is the dominant rate. Keep this lower than ambientRoomFactIntervalMin or the loop will be starved.")]
    [SerializeField] private float speechBubbleCooldown = 10f;

    [Tooltip("Minimum seconds before the SAME room can welcome again, even if the player exits and re-enters quickly. Prevents 'welcome to the kitchen' spam when the user crosses back and forth.")]
    [SerializeField] private float roomWelcomeRevisitCooldown = 60f;

    [Tooltip("Delay after entering a room before the welcome bubble plays. Lets the room-discovery UI (fireworks + room name) breathe first.")]
    [SerializeField] private float roomWelcomeDelay = 1.5f;

    [Tooltip("Duration the ambient room speech bubble stays visible.")]
    [SerializeField] private float roomWelcomeDuration = 5f;

    [Tooltip("Lower bound (seconds) on the gap between ambient GPT room comments after the welcome.")]
    [SerializeField] private float ambientRoomFactIntervalMin = 12f;

    [Tooltip("Upper bound (seconds) on the gap between ambient GPT room comments after the welcome.")]
    [SerializeField] private float ambientRoomFactIntervalMax = 18f;

    [Tooltip("How long an ambient GPT room comment stays visible on the bubble.")]
    [SerializeField] private float ambientRoomFactDuration = 7f;

    [Tooltip("If true, the bubble welcome AND the ongoing ambient loop both ask AgentSuggestionEngine.RequestRoomAmbientComment (GPT). If false, the welcome falls back to the fixed-pool RequestRoomWelcome and no ambient loop runs.")]
    [SerializeField] private bool useGPTForAmbientSpeech = true;

    [Tooltip("Maximum agent-to-player distance (metres) for the speech bubble to show. Beyond this the agent is considered too far for the user to read the bubble.")]
    [SerializeField] private float speechBubbleMaxDistance = 4.0f;

    [Tooltip("Minimum dot(headForward, agentDirection) to consider the agent 'in front of' the user. 0 = anywhere within 90° cone of the head, 0.15 = slightly inside that cone (default), 1 = exactly forward.")]
    [SerializeField] private float speechBubbleVisibilityDotThreshold = 0.15f;

    [Tooltip("Maximum seconds to wait after entering a room for the agent to catch up before giving up on the room welcome. If the agent never reaches a near+visible state within this window, the welcome is skipped and the ambient loop will pick up later.")]
    [SerializeField] private float roomWelcomeMaxWaitForAgent = 8f;

    [Header("Animation")]
    [Tooltip("Animator on the character model (auto-found if not set)")]
    public Animator agentAnimator;

    [Tooltip("Animator parameter name for movement speed")]
    public string speedParameterName = "Speed";

    [Header("Debug")]
    public bool showDebugLogs = true;

    // ============================================================================
    // INTERNAL STATE
    // ============================================================================

    // Engagement tracking
    //   lastEngagementLevel      — raw current level from the classifier. Kept fresh
    //                              every frame, used for Firebase logs where we want
    //                              the user's actual state at the moment of logging.
    //   pendingEngagementLevel   — the most recent raw level that has started a hold
    //                              window. Reset whenever the raw level changes.
    //   validatedEngagementLevel — the level that has survived the hysteresis window.
    //                              This is what drives state-machine transitions.
    private EngagementLevel lastEngagementLevel = EngagementLevel.Neutral;
    private EngagementLevel pendingEngagementLevel = EngagementLevel.Neutral;
    private EngagementLevel validatedEngagementLevel = EngagementLevel.Neutral;
    private float engagementHoldTimer = 0f;
    private float disengagedDuration = 0f;
    private float highlyDisengagedDuration = 0f;

    // Cooldowns
    private float cooldownEndTime = 0f;
    private float lastDeclineTime = -1000f;
    private int interventionCount = 0;

    // Positioning — natural movement
    private Vector3 targetPosition;
    private bool isMovingToTarget = false;
    private Vector3 lastPlayerPosition;
    private float repositionCooldown = 0f;
    private float idleWaitTime = 0f;
    private bool hasChosenSpot = false;
    private float preferredSide = 1f;   // +1 = right, -1 = left — chosen once, kept stable
    private float outOfViewTimer = 0f;  // How long the agent has been outside player FOV

    // Navigation & Animation
    private NavMeshAgent navAgent;
    private Vector3 lastFramePosition;
    private float currentSpeed = 0f;
    private bool hasValidSpeedParam = false;

    // Gaze interaction
    private float playerGazeOnAgentTime = 0f;

    // Room tracking
    private string currentRoom = "unknown";

    // Active suggestion
    private bool hasPendingSuggestion = false;
    private string pendingSuggestionText = "";

    // Trigger reason stashed for OnSuggestionReady — the LLM request is async so we
    // can't pass the reason through as a parameter without widening the callback.
    private string lastInterventionTrigger = "";

    // Cosmetic look-at — set by AgentAttentionDirector when it fires a
    // perceptual highlight. UpdateMovement's rotation block honours this
    // override for the configured duration; never touches navAgent.SetDestination
    // and therefore never affects walking. Pure transform.rotation overlay.
    private Transform cosmeticLookAtTarget = null;
    private float cosmeticLookAtUntil = 0f;

    // Ambient speech-bubble pacing
    //   speechBubbleNextAvailable — Time.time after which the next ambient bubble is allowed.
    //                               Strong interventions ignore this gate when SHOWING but
    //                               always push it forward so an ambient room-welcome can't
    //                               replace the intervention bubble half a second later.
    //   lastSpeechBubbleRoom      — last room we welcomed; combined with lastRoomWelcomeTime
    //                               to suppress rapid re-entry spam.
    //   lastRoomWelcomeTime       — Time.time of the last room-welcome bubble (per-room).
    private float speechBubbleNextAvailable = 0f;
    private string lastSpeechBubbleRoom = "";
    private float lastRoomWelcomeTime = -1000f;

    // Ambient comment cycle (GPT path).
    //   AmbientCommentCycle         — the rotation order for commentType passed to
    //                                  AgentSuggestionEngine.RequestRoomAmbientComment.
    //   ambientCommentIndexByRoom   — per-room counter so each room cycles independently
    //                                  across visits; the welcome consumes one slot too.
    //   ambientFactLoopCoroutine    — handle for the running ambient loop, so we can
    //                                  StopCoroutine the moment the room changes.
    private static readonly string[] AmbientCommentCycle = { "intro", "object", "history", "culture", "craft", "observation" };
    private readonly Dictionary<string, int> ambientCommentIndexByRoom = new Dictionary<string, int>();
    private Coroutine ambientFactLoopCoroutine;

    // State timers for Firebase
    private float stateStartTime = 0f;
    private float lastProximityLogTime = 0f;
    private float proximityLogInterval = 5f;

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
        }
    }

    void Start()
    {
        // Find player if not assigned
        if (playerTransform == null)
        {
            GameObject player = GameObject.FindGameObjectWithTag("Player");
            if (player != null)
                playerTransform = player.transform;
        }

        if (playerTransform == null)
        {
            Debug.LogError("[MuseumAgentController] No player found! Agent disabled.");
            enabled = false;
            return;
        }

        // 2-group engagement-aware-highlight study: this controller runs ONLY for
        // the AdaptiveFull group (engagement-driven highlight triggering). The
        // Control group's highlights are fired by NonAdaptiveHighlightPolicy on a
        // dwell+cooldown timer instead, so the controller is fully disabled for
        // them. Legacy NoAgent / StaticAgent values also fall through here.
        if (ExperimentConditionManager.Instance != null &&
            !ExperimentConditionManager.Instance.ShouldRunAdaptiveHighlightLoop)
        {
            if (showDebugLogs)
                Debug.Log($"[MuseumAgentController] {ExperimentConditionManager.Instance.condition} — controller disabled (Control group uses NonAdaptiveHighlightPolicy)");
            SetAgentVisible(false);
            enabled = false;
            return;
        }

        // Highlight-only mode: even in AdaptiveFull the avatar mesh + speech bubble
        // are retired confounds. Force the visual child off here so the controller
        // can still tick (engagement tracking + TryHighlight) without the orb
        // appearing in the user's space.
        if (ExperimentConditionManager.Instance != null &&
            ExperimentConditionManager.Instance.experimentHighlightOnlyMode)
        {
            SetAgentVisible(false);
            if (speechBubble != null) speechBubble.gameObject.SetActive(false);
            if (agentPanel != null) agentPanel.gameObject.SetActive(false);
            if (showDebugLogs)
                Debug.Log("[MuseumAgentController] Highlight-only mode: avatar visual + speech bubble + panel disabled");
        }

        // ──────────────────────────────────────────────────────────────────────
        // NavMeshAgent setup
        //
        //   Two categories of settings:
        //
        //   (A) CONTROLLER CONTRACT — always enforced even when an existing
        //       component is present. The movement logic in UpdateMovement
        //       rotates `transform` manually via Quaternion.Slerp; if
        //       updateRotation/angularSpeed weren't pinned the NavMeshAgent
        //       would fight that rotation every frame.
        //
        //   (B) SENSIBLE DEFAULTS — only applied when we just AddComponent'd a
        //       fresh NavMeshAgent. If the prefab/scene already has one, we
        //       respect whatever values were authored in the Inspector
        //       (radius, height, stoppingDistance, acceleration, avoidance,
        //       autoBraking, baseOffset). This matters because tuning radius
        //       below 0.3 is required when doorways are tight — overwriting
        //       it from code broke door connectivity.
        // ──────────────────────────────────────────────────────────────────────
        bool navAgentWasNew = false;
        navAgent = GetComponent<NavMeshAgent>();
        if (navAgent == null)
        {
            navAgent = gameObject.AddComponent<NavMeshAgent>();
            navAgentWasNew = true;
        }

        // (A) Controller-contract settings — always enforce.
        //     The manual rotation Slerp in UpdateMovement requires these.
        navAgent.updateRotation = false;
        navAgent.angularSpeed = 0f;

        // (B) Defaults — only when the component is brand new. Existing
        //     Inspector values are preserved otherwise.
        if (navAgentWasNew)
        {
            navAgent.speed = GetCurrentMoveSpeed();
            navAgent.acceleration = 8f;
            navAgent.stoppingDistance = 0.2f;
            navAgent.radius = 0.3f;
            navAgent.height = 1.7f;
            navAgent.baseOffset = 0f;
            navAgent.obstacleAvoidanceType = ObstacleAvoidanceType.MedQualityObstacleAvoidance;
            navAgent.avoidancePriority = 50;
            navAgent.autoBraking = true;
        }

        if (showDebugLogs)
        {
            Debug.Log(
                $"[MuseumAgentController][nav] NavMeshAgent initialised " +
                $"(newlyCreated={navAgentWasNew}) — " +
                $"radius={navAgent.radius:F3}, height={navAgent.height:F2}, " +
                $"stoppingDistance={navAgent.stoppingDistance:F2}, speed={navAgent.speed:F2}, " +
                $"acceleration={navAgent.acceleration:F2}, baseOffset={navAgent.baseOffset:F2}, " +
                $"avoidance={navAgent.obstacleAvoidanceType}, priority={navAgent.avoidancePriority}, " +
                $"autoBraking={navAgent.autoBraking}, isOnNavMesh={navAgent.isOnNavMesh}");
        }

        // Fall back to the main camera (HMD) for gaze-direction checks
        if (headTransform == null && Camera.main != null)
            headTransform = Camera.main.transform;

        // Auto-find Animator if not assigned
        if (agentAnimator == null && agentVisual != null)
            agentAnimator = agentVisual.GetComponentInChildren<Animator>();

        // Root motion fights NavMeshAgent → foot-sliding / jitter. Force it off.
        if (agentAnimator != null)
            agentAnimator.applyRootMotion = false;

        // Check if the animator has the speed parameter, or find any usable float param
        if (agentAnimator != null)
        {
            // First try the configured name
            foreach (AnimatorControllerParameter param in agentAnimator.parameters)
            {
                if (param.name == speedParameterName && param.type == AnimatorControllerParameterType.Float)
                {
                    hasValidSpeedParam = true;
                    break;
                }
            }
            // If not found, try to auto-detect a float parameter
            if (!hasValidSpeedParam)
            {
                string paramList = "";
                foreach (AnimatorControllerParameter param in agentAnimator.parameters)
                {
                    paramList += param.name + "(" + param.type + "), ";
                    // Auto-use first float parameter we find
                    if (!hasValidSpeedParam && param.type == AnimatorControllerParameterType.Float)
                    {
                        speedParameterName = param.name;
                        hasValidSpeedParam = true;
                        if (showDebugLogs)
                            Debug.Log($"[MuseumAgentController] Auto-detected animator param: '{param.name}'");
                    }
                }
                if (!hasValidSpeedParam && showDebugLogs)
                    Debug.LogWarning($"[MuseumAgentController] No float animator param found. Available: {paramList}");
            }
        }

        // Pick a side once at start — agent will stay on this side consistently
        preferredSide = Random.value > 0.5f ? 1f : -1f;

        // Initialize
        SetState(AgentState.Passive);
        stateStartTime = Time.time;
        lastPlayerPosition = playerTransform.position;
        lastFramePosition = transform.position;

        if (showDebugLogs)
            Debug.Log("[MuseumAgentController] Agent initialized — starting in PASSIVE state");
    }

    void Update()
    {
        if (playerTransform == null) return;

        // Static agent uses AgentStaticBehavior — skip engagement-driven logic
        if (ExperimentConditionManager.Instance != null &&
            ExperimentConditionManager.Instance.condition == ExperimentCondition.StaticAgent)
        {
            // Static behavior is handled by AgentStaticBehavior component
            UpdateMovement();
            UpdateAnimation();
            UpdateProximityLogging();
            return;
        }

        // === ADAPTIVE AGENT LOGIC ===
        UpdateEngagementTracking();
        UpdateStateFromEngagement();
        UpdateGazeInteraction();

        // Skip movement/NavMesh entirely when the avatar visual is hidden
        // (highlight-only mode). The orb has nothing to render and no place to
        // be — running NavMesh pathfinding here just produces "no NavMesh
        // within 0.30m" log spam against unreachable retreat targets while the
        // user is reading. Re-enable by flipping experimentHighlightOnlyMode off.
        bool highlightOnlyMode = ExperimentConditionManager.Instance != null &&
                                 ExperimentConditionManager.Instance.experimentHighlightOnlyMode;
        if (!highlightOnlyMode)
            UpdateMovement();

        UpdateAnimation();
        UpdateProximityLogging();
    }

    // ============================================================================
    // ENGAGEMENT-DRIVEN STATE UPDATES (Adaptive Agent only)
    // ============================================================================

    void UpdateEngagementTracking()
    {
        if (EngagementClassifier.Instance == null) return;

        EngagementLevel currentLevel = EngagementClassifier.Instance.GetEngagementLevel();

        // Track sustained disengagement for escalation
        if (currentLevel == EngagementLevel.Disengaged)
        {
            disengagedDuration += Time.deltaTime;
            highlyDisengagedDuration = 0f;
        }
        else if (currentLevel == EngagementLevel.HighlyDisengaged)
        {
            highlyDisengagedDuration += Time.deltaTime;
            disengagedDuration = 0f;
        }
        else
        {
            disengagedDuration = 0f;
            highlyDisengagedDuration = 0f;
        }

        // Proper hysteresis:
        //   - When the raw level changes, start a fresh pending window (timer = 0).
        //   - While the raw level stays stable AND differs from the validated level,
        //     accumulate time until it clears the hysteresis threshold.
        //   - On promotion, pending becomes the new validated level.
        //   - If the raw level matches the validated level already, nothing to do.
        // This guarantees the state machine only ever acts on a level that has been
        // stable for at least `stateChangeHysteresis` seconds.
        if (currentLevel != pendingEngagementLevel)
        {
            pendingEngagementLevel = currentLevel;
            engagementHoldTimer = 0f;
        }
        else if (pendingEngagementLevel != validatedEngagementLevel)
        {
            engagementHoldTimer += Time.deltaTime;
            if (engagementHoldTimer >= stateChangeHysteresis)
            {
                validatedEngagementLevel = pendingEngagementLevel;
                engagementHoldTimer = 0f;
            }
        }

        lastEngagementLevel = currentLevel;   // Keep raw level fresh for logging.
    }

    void UpdateStateFromEngagement()
    {
        if (EngagementClassifier.Instance == null) return;

        // Acclimation gate: in the first N seconds (default 120s) the engagement
        // signal is confounded with VR-novelty behaviour (learning the laser,
        // looking around, HMD comfort). We suppress escalations entirely and cap
        // the state at Passive so the agent never intervenes based on noisy data.
        bool acclimating = SessionPhaseManager.Instance != null
            && SessionPhaseManager.Instance.IsAcclimating();

        // Immediate retreat: user starts reading → go INVISIBLE now.
        //
        // IMPORTANT: Use EngagementClassifier.IsRecentlyReading() (which respects the
        // phantom-reading gate in EvaluateReadingCriterion) — NOT the raw
        // ReadingBehaviorTracker.IsReadingEngaged(). The raw tracker fires false
        // positives whenever the user lingers near a wall/decoration without ever
        // opening content; calling it directly here defeated the gate, warped the
        // agent to Invisible every frame, and silently swallowed every intervention
        // before TriggerIntervention had a chance to run. The classifier-side
        // accessor only reports reading when HasVerifiedRecentContentInteraction()
        // is true (active content open, or within verifiedReadingWindow seconds of
        // a close), so phantom reading no longer hides the agent.
        if (EngagementClassifier.Instance != null &&
            EngagementClassifier.Instance.IsRecentlyReading())
        {
            if (currentState != AgentState.Invisible)
            {
                SetState(AgentState.Invisible);
                if (showDebugLogs)
                    Debug.Log("[MuseumAgentController] User reading (verified) → INVISIBLE (immediate)");
            }
            return;
        }

        // Check cooldown — don't escalate during cooldown
        bool onCooldown = Time.time < cooldownEndTime;

        // Escalation: sustained disengagement (fully suppressed during acclimation)
        if (!acclimating && !onCooldown && interventionCount < maxInterventionsPerSession)
        {
            if (highlyDisengagedDuration >= highlyDisengagedEscalationTime &&
                currentState != AgentState.Guide)
            {
                SetState(AgentState.Guide);
                TriggerIntervention("guide_escalation");
                return;
            }

            if (disengagedDuration >= disengagedEscalationTime &&
                currentState != AgentState.Proactive && currentState != AgentState.Guide)
            {
                SetState(AgentState.Proactive);
                TriggerIntervention("proactive_escalation");
                return;
            }
        }

        // Normal engagement-driven transitions — driven by the validated level,
        // which UpdateEngagementTracking only promotes after the hysteresis window.
        AgentState targetState = MapEngagementToState(validatedEngagementLevel);

        // State capping:
        //   - Acclimation → cap at Passive (stricter: no Ambient-level approach either)
        //   - Cooldown    → cap at Ambient (existing behaviour)
        if (acclimating && (int)targetState > (int)AgentState.Passive)
        {
            targetState = AgentState.Passive;
        }
        else if (onCooldown && (int)targetState > (int)AgentState.Ambient)
        {
            targetState = AgentState.Ambient;
        }

        if (targetState != currentState)
        {
            SetState(targetState);
        }

        // ──────────────────────────────────────────────────────────────────────
        // SLOW-PATH (TIME-IN-STATE) ESCALATION
        // ──────────────────────────────────────────────────────────────────────
        // The FAST-PATH block above (lines ~411–428) fires TriggerIntervention only
        // when the raw highlyDisengagedDuration / disengagedDuration timers cross
        // BEFORE the natural mapping path moves us into Guide / Proactive. In
        // practice these raw timers RESET on every level bounce (the raw engagement
        // level jitters Disengaged ⇄ HighlyDisengaged every updateInterval≈2s for
        // a passively-disengaged user), so they almost never accumulate 10+ continuous
        // seconds. Meanwhile the validatedEngagementLevel — post hysteresis — is
        // stable, so the mapping path silently promotes the agent to Guide / Proactive
        // without firing an intervention. Once that happens, `currentState == Guide`
        // and the fast path's `currentState != AgentState.Guide` guard blocks it
        // forever — interventions never fire and the panel never appears.
        //
        // This second block catches that case via time-in-state. If the agent has
        // been visibly in Guide / Proactive for the configured escalation duration,
        // fire the intervention regardless of how we got there. Once fired,
        // TriggerIntervention sets cooldownEndTime + interventionCount, so the
        // `!onCooldown && interventionCount < max` guards above prevent runaway
        // re-firing on subsequent ticks.
        //
        // Time-in-state (Time.time - stateStartTime) is the right signal here because
        // the validatedEngagementLevel + hysteresis system already enforces "the
        // user is sustainedly disengaged" before the mapping path promotes us — by
        // the time we're in Guide, that's the system's verdict, not raw-signal noise.
        if (!acclimating && !onCooldown && interventionCount < maxInterventionsPerSession)
        {
            float timeInCurrentState = Time.time - stateStartTime;

            if (currentState == AgentState.Guide &&
                timeInCurrentState >= highlyDisengagedEscalationTime)
            {
                TriggerIntervention("guide_sustained");
                return;
            }

            if (currentState == AgentState.Proactive &&
                timeInCurrentState >= disengagedEscalationTime)
            {
                TriggerIntervention("proactive_sustained");
                return;
            }
        }
    }

    AgentState MapEngagementToState(EngagementLevel level)
    {
        switch (level)
        {
            case EngagementLevel.HighlyEngaged:
                return AgentState.Invisible;
            case EngagementLevel.Engaged:
                return AgentState.Passive;
            case EngagementLevel.Neutral:
                return AgentState.Ambient;
            case EngagementLevel.Disengaged:
                return AgentState.Proactive;
            case EngagementLevel.HighlyDisengaged:
                return AgentState.Guide;
            default:
                return AgentState.Ambient;
        }
    }

    // ============================================================================
    // GAZE INTERACTION
    // ============================================================================

    void UpdateGazeInteraction()
    {
        if (currentState == AgentState.Invisible) return;

        // Check if player is looking at agent (controller gaze)
        bool playerLookingAtAgent = false;

        if (ControllerGazeTracker.Instance != null)
        {
            string target = ControllerGazeTracker.Instance.GetCurrentTarget();
            if (target == gameObject.name)
                playerLookingAtAgent = true;
        }

        if (playerLookingAtAgent)
        {
            playerGazeOnAgentTime += Time.deltaTime;

            // Ambient state: offer comment after sustained gaze
            if (currentState == AgentState.Ambient &&
                playerGazeOnAgentTime >= gazeInteractionThreshold &&
                !hasPendingSuggestion)
            {
                TriggerIntervention("gaze_interaction");
            }
        }
        else
        {
            // Decay instead of instant reset — 0.5s of looking away loses 1s of gaze time.
            // This prevents VR head-jitter from resetting a nearly-complete gaze interaction.
            playerGazeOnAgentTime = Mathf.Max(0f, playerGazeOnAgentTime - Time.deltaTime * 2f);
        }
    }

    // ============================================================================
    // INTERVENTIONS
    // ============================================================================

    void TriggerIntervention(string triggerReason)
    {
        // Acclimation suppression: no interventions during the first N seconds.
        // This also catches gaze-interaction triggers where the user happens to
        // look at the agent during warm-up — we don't want the agent to respond
        // until real data has accumulated.
        if (SessionPhaseManager.Instance != null && SessionPhaseManager.Instance.IsAcclimating())
        {
            if (showDebugLogs)
                Debug.Log($"[MuseumAgentController] Intervention suppressed during acclimation ({triggerReason})");
            return;
        }

        // Guard: don't overlap with pending LLM request
        if (hasPendingSuggestion)
        {
            if (showDebugLogs)
                Debug.Log("[MuseumAgentController] Pending suggestion — skipping intervention");
            return;
        }

        if (interventionCount >= maxInterventionsPerSession)
        {
            if (showDebugLogs)
                Debug.Log("[MuseumAgentController] Max interventions reached — suppressing");
            return;
        }

        // No-recent-content-open guard: if the user just opened an artifact, they
        // are actively engaging — suppress the intervention entirely rather than
        // interrupting. Applies to all trigger reasons (escalation, gaze, etc.)
        // because the user's state is what matters, not how we got here.
        if (EngagementClassifier.Instance != null)
        {
            float sinceOpen = EngagementClassifier.Instance.GetTimeSinceLastContentOpen();
            if (sinceOpen < minSecondsSinceLastContentOpen)
            {
                if (showDebugLogs)
                    Debug.Log($"[MuseumAgentController] Intervention suppressed ({triggerReason}) — content opened {sinceOpen:F1}s ago (< {minSecondsSinceLastContentOpen}s)");
                return;
            }
        }

        // Highlight-only mode: don't burn an intervention slot or 60s cooldown
        // before we know the director will accept. We try the director first
        // (sync), then commit count + cooldown only on success — and short-
        // circuit early on a recent decline so we don't hammer per frame.
        bool highlightOnlyMode = ExperimentConditionManager.Instance != null &&
                                 ExperimentConditionManager.Instance.experimentHighlightOnlyMode;
        if (highlightOnlyMode && Time.time < lastDeclineTime + declineRetryDelay)
        {
            if (showDebugLogs)
                Debug.Log($"[MuseumAgentController] Intervention skipped ({triggerReason}) — director recently declined; retrying after {(lastDeclineTime + declineRetryDelay - Time.time):F1}s");
            return;
        }

        // Soft lock so a parallel tick can't re-enter while we're processing.
        // Reset on every early bail below.
        hasPendingSuggestion = true;
        lastInterventionTrigger = triggerReason;

        EngagementLevel level = EngagementClassifier.Instance != null
            ? EngagementClassifier.Instance.GetEngagementLevel()
            : EngagementLevel.Neutral;

        // ──────────────────────────────────────────────────────────────────────
        // PERCEPTUAL-FIRST PATH (Adaptive group only)
        //
        //   Linguistic interventions (panel text, bubble lines suggesting other
        //   rooms) move behaviour weakly in 20-min VR sessions. Perceptual cues
        //   — a glow on a nearby artifact + a 12-word "look at the chest" line
        //   + the orb turning toward it — recruit the orienting reflex, which
        //   actually moves head/body toward the cued direction.
        //
        //   We try AgentAttentionDirector first. When it picks a target it OWNS
        //   the speech-bubble surface for this trigger end-to-end (visual
        //   highlight + bubble line + cosmetic rotate + 15s follow-through
        //   tracking) and we deliberately do NOT also fire the LLM panel /
        //   bubble. Stacking both surfaces produces a bubble race and confuses
        //   the user about what the agent wants them to attend to.
        //
        //   The director short-circuits when ExperimentConditionManager.HasAgent
        //   is false, so the control group always falls through to the existing
        //   linguistic path below — both groups still receive interventions, but
        //   only the adaptive group gets the perceptual surface.
        // ──────────────────────────────────────────────────────────────────────
        string highlightTarget = null;
        if (AgentAttentionDirector.Instance != null)
        {
            // Map the controller's engagement level to the spec's adaptive
            // trigger taxonomy. The Firebase row distinguishes recovery
            // (disengaged → bring them back) from neutral_curiosity (mild
            // attention nudge), so analysis can split "rescue" highlights
            // from "interest" highlights without re-deriving from level.
            string adaptiveTriggerReason;
            string adaptiveHighlightMode;
            switch (level)
            {
                case EngagementLevel.HighlyDisengaged:
                    adaptiveTriggerReason = "highly_disengaged_recovery";
                    adaptiveHighlightMode = "recovery";
                    break;
                case EngagementLevel.Disengaged:
                    adaptiveTriggerReason = "disengaged_recovery";
                    adaptiveHighlightMode = "recovery";
                    break;
                default:
                    adaptiveTriggerReason = "neutral_curiosity";
                    adaptiveHighlightMode = "adaptive";
                    break;
            }

            highlightTarget = AgentAttentionDirector.Instance.TryHighlight(
                currentRoom, interventionCount + 1, level,
                adaptiveTriggerReason, adaptiveHighlightMode);
        }

        bool perceptualFired = !string.IsNullOrEmpty(highlightTarget);

        // Highlight-only mode + director declined = no surface to fire. Don't
        // burn an intervention slot or trigger the unified cooldown — record
        // the decline timestamp so the throttle above suppresses per-frame
        // re-attempts, then bail. The user gets another chance shortly.
        if (highlightOnlyMode && !perceptualFired)
        {
            hasPendingSuggestion = false;
            lastDeclineTime = Time.time;
            if (showDebugLogs)
                Debug.Log($"[MuseumAgentController] Intervention skipped ({triggerReason}) — director declined (no eligible target / cooldown). Slot returned, retry after {declineRetryDelay}s.");
            return;
        }

        // Commit the slot + cooldown only now that we know something will fire.
        // In highlight-only mode this is a single unified value; in legacy
        // mode it still branches on Guide/Proactive so the future avatar
        // study can flip the flag back without a refactor.
        interventionCount++;
        float cooldown = highlightOnlyMode
            ? interventionCooldown
            : (currentState == AgentState.Guide ? guideCooldown : proactiveCooldown);
        cooldownEndTime = Time.time + cooldown;

        if (perceptualFired || highlightOnlyMode)
        {
            // In the highlight-only study the linguistic LLM panel surface is
            // retired regardless of whether the highlight actually fired. We
            // never fall through to RequestSuggestion — both groups must see
            // identical static text and a glow-only intervention surface.
            hasPendingSuggestion = false;

            if (showDebugLogs && perceptualFired)
                Debug.Log($"[MuseumAgentController] Perceptual highlight fired (target=\"{highlightTarget}\")");
        }
        else if (AgentSuggestionEngine.Instance != null)
        {
            // Legacy linguistic-fallback path — only reachable if the
            // experimentHighlightOnlyMode flag is OFF (a future study revives
            // the avatar). Kept compiling so we can flip the flag back without
            // a refactor.
            AgentSuggestionEngine.Instance.RequestSuggestion(level, currentRoom, OnSuggestionReady);
        }
        else
        {
            hasPendingSuggestion = false; // No engine available, reset guard
        }

        // Snapshot pre-intervention state. Captured here (after all gates pass) so
        // the values reflect the moment the agent decided to intervene, before any
        // user reaction. Passed by value into the window coroutine so back-to-back
        // interventions can't clobber each other's baselines.
        float baselineSmoothedScore = EngagementClassifier.Instance != null
            ? EngagementClassifier.Instance.GetSmoothedEngagementScore() : 0f;
        float baselineContentScore = EngagementClassifier.Instance != null
            ? EngagementClassifier.Instance.GetContentEngagementScore() : 0f;
        float baselineExplorationScore = EngagementClassifier.Instance != null
            ? EngagementClassifier.Instance.GetExplorationEngagementScore() : 0f;
        int baselineOpens = EngagementClassifier.Instance != null
            ? EngagementClassifier.Instance.GetTotalContentOpens() : 0;

        // Log intervention with full pre-state context (timestamp added by Firebase server).
        AgentFirebaseLogger.LogIntervention(
            interventionType: currentState.ToString(),
            triggerReason: triggerReason,
            engagementLevel: lastEngagementLevel,
            interventionNumber: interventionCount,
            currentRoom: currentRoom,
            contentEngagementScore: baselineContentScore,
            explorationEngagementScore: baselineExplorationScore
        );

        // Schedule post-window measurement (20s later) with captured baselines.
        StartCoroutine(LogInterventionWindowDelayed(
            delay: 20f,
            interventionNumber: interventionCount,
            baselineRoom: currentRoom,
            baselineLevel: lastEngagementLevel,
            baselineSmoothedScore: baselineSmoothedScore,
            baselineOpens: baselineOpens
        ));

        if (showDebugLogs)
        {
            Debug.Log($"[MuseumAgentController] INTERVENTION #{interventionCount}: {triggerReason} → {currentState} (cooldown {cooldown}s)");
        }
    }

    void OnSuggestionReady(string suggestion, string targetObject)
    {
        // If agent went invisible or suggestion is empty while LLM was processing, abort
        if (currentState == AgentState.Invisible || string.IsNullOrEmpty(suggestion))
        {
            hasPendingSuggestion = false;
            if (showDebugLogs && currentState == AgentState.Invisible)
                Debug.Log("[MuseumAgentController] Suggestion arrived but agent is now Invisible — discarding");
            return;
        }

        pendingSuggestionText = suggestion;

        // Primary surface: the contextual front-of-user panel. Prefer the serialized
        // reference, then the scene-level Instance (lets the panel live anywhere in
        // the scene without being wired on the agent prefab). The speech bubble is
        // ADDITIONAL — it always shows on interventions when assigned, so users who
        // aren't directly looking at the panel still get a world-space cue above the
        // agent. The two surfaces complement each other; they don't replace.
        AgentInterventionPanel panel = agentPanel != null ? agentPanel : AgentInterventionPanel.Instance;
        bool usingPanel = panel != null;
        if (usingPanel)
        {
            panel.Show(suggestion);
        }

        if (speechBubble != null)
        {
            if (showDebugLogs)
                Debug.Log("[AgentSpeechBubble] Showing intervention suggestion");
            // Strong interventions bypass the ambient cooldown gate when SHOWING, but
            // they push the cooldown forward so a room-welcome bubble can't overwrite
            // them right after. The 6f duration matches the spec for intervention text;
            // the panel's own dismiss flow still runs independently.
            speechBubble.ShowMessage(suggestion, 6f);
            speechBubbleNextAvailable = Time.time + speechBubbleCooldown;
        }

        // Log the raw suggestion (text + target). interventionNumber lets analysis
        // join this row to the matching intervention + interventionWindow rows.
        AgentFirebaseLogger.LogSuggestion(suggestion, targetObject, currentState, interventionCount);

        // Additionally, when the panel surfaced the message, log the richer context
        // snapshot (dual-axis engagement scores, current room, suggested target) so
        // we can correlate panel-era interventions with engagement outcomes.
        if (usingPanel)
        {
            float contentScore = EngagementClassifier.Instance != null
                ? EngagementClassifier.Instance.GetContentEngagementScore() : 0f;
            float explorationScore = EngagementClassifier.Instance != null
                ? EngagementClassifier.Instance.GetExplorationEngagementScore() : 0f;

            AgentFirebaseLogger.LogPanelIntervention(
                triggerReason: lastInterventionTrigger,
                currentRoom: currentRoom,
                suggestedTarget: targetObject,
                contentEngagementScore: contentScore,
                explorationEngagementScore: explorationScore,
                agentState: currentState,
                interventionNumber: interventionCount
            );
        }

        if (showDebugLogs)
        {
            string surface = usingPanel ? "panel" : "bubble";
            Debug.Log($"[MuseumAgentController] Suggestion ({surface}): \"{suggestion}\" → target: {targetObject}");
        }

        // Clear after display time
        StartCoroutine(ClearPendingSuggestionDelayed(10f));
    }

    System.Collections.IEnumerator ClearPendingSuggestionDelayed(float delay)
    {
        yield return new WaitForSeconds(delay);
        hasPendingSuggestion = false;
        pendingSuggestionText = "";
    }

    /// <summary>
    /// Waits `delay` seconds after an intervention to capture the post-window
    /// behavior snapshot. Baselines are passed as parameters (not read from
    /// instance fields) so overlapping interventions each carry their own
    /// pre-state. Emits both the legacy `postEffect` doc and the new richer
    /// `interventionWindow` doc — the window doc is what reconstructs whether
    /// behavior changed (opens, reading, engagement deltas).
    /// </summary>
    System.Collections.IEnumerator LogInterventionWindowDelayed(
        float delay,
        int interventionNumber,
        string baselineRoom,
        EngagementLevel baselineLevel,
        float baselineSmoothedScore,
        int baselineOpens)
    {
        yield return new WaitForSeconds(delay);
        if (EngagementClassifier.Instance == null) yield break;

        EngagementLevel postLevel = EngagementClassifier.Instance.GetEngagementLevel();
        float postScore = EngagementClassifier.Instance.GetSmoothedEngagementScore();
        int postOpens = EngagementClassifier.Instance.GetTotalContentOpens();

        float readingScore = ReadingBehaviorTracker.Instance != null
            ? ReadingBehaviorTracker.Instance.GetReadingEngagementScore() : 0f;
        bool readingNow = ReadingBehaviorTracker.Instance != null
            && ReadingBehaviorTracker.Instance.IsReadingEngaged();

        // Legacy post-effect log — kept for any existing dashboards / analysis.
        AgentFirebaseLogger.LogPostInterventionEffect(postLevel, postScore, interventionNumber);

        // New window log: opens during the window, reading state, full deltas.
        AgentFirebaseLogger.LogInterventionWindow(
            interventionNumber: interventionNumber,
            currentRoom: baselineRoom,
            preLevel: baselineLevel,
            postLevel: postLevel,
            preSmoothedScore: baselineSmoothedScore,
            postSmoothedScore: postScore,
            opensDuringWindow: postOpens - baselineOpens,
            readingEngagementAtEnd: readingScore,
            wasReadingAtEnd: readingNow,
            windowSeconds: delay
        );
    }

    /// <summary>
    /// Called when user dismisses the agent (e.g., gesture or button).
    /// Applies the longer dismiss cooldown and retreats.
    /// </summary>
    public void OnUserDismiss()
    {
        cooldownEndTime = Time.time + dismissCooldown;
        SetState(AgentState.Passive);

        AgentFirebaseLogger.LogIntervention(
            interventionType: "dismissed",
            triggerReason: "user_dismiss",
            engagementLevel: lastEngagementLevel,
            interventionNumber: interventionCount
        );

        if (showDebugLogs)
            Debug.Log("[MuseumAgentController] User dismissed agent — 120s cooldown");
    }

    // ============================================================================
    // MOVEMENT & POSITIONING
    //
    //  Uses NavMeshAgent for proper floor walking, wall avoidance, and
    //  obstacle avoidance. The agent will navigate around furniture, walls,
    //  and stay on walkable surfaces automatically.
    // ============================================================================

    void UpdateMovement()
    {
        if (playerTransform == null || navAgent == null || !navAgent.isOnNavMesh) return;

        // ──────────────────────────────────────────────────────────────────────
        // INVISIBLE: simply back away if too close. Nothing else to do.
        // Even the "back away" target goes through path validation so the agent
        // never tries to walk through a wall to retreat.
        // ──────────────────────────────────────────────────────────────────────
        if (currentState == AgentState.Invisible)
        {
            Vector3 awayDir = transform.position - playerTransform.position;
            awayDir.y = 0;
            if (awayDir.sqrMagnitude > 0.01f && awayDir.magnitude < invisibleDistance * 0.6f)
            {
                Vector3 awayCandidate = transform.position + awayDir.normalized * 3f;
                if (TryFindValidTarget(awayCandidate, "invisible-away", out Vector3 awayTarget))
                {
                    navAgent.SetDestination(awayTarget);
                    isMovingToTarget = true;
                    if (showDebugLogs)
                    {
                        string statusNote = navAgent.pathPending
                            ? $"{navAgent.pathStatus} [stale: new path still computing]"
                            : navAgent.pathStatus.ToString();
                        Debug.Log(
                            $"[MuseumAgentController][nav] SetDestination (invisible-away) → {awayTarget} " +
                            $"| isOnNavMesh={navAgent.isOnNavMesh}, pathPending={navAgent.pathPending}, " +
                            $"pathStatus={statusNote}, speed={navAgent.speed:F2}, " +
                            $"radius={navAgent.radius:F3}, stoppingDistance={navAgent.stoppingDistance:F2}");
                    }
                }
                else
                {
                    // No valid retreat path — already invisible, so just stay put.
                    navAgent.ResetPath();
                    isMovingToTarget = false;
                }
            }
            else
            {
                navAgent.ResetPath();
                isMovingToTarget = false;
            }
            navAgent.speed = GetCurrentMoveSpeed();
            return;
        }

        // ──────────────────────────────────────────────────────────────────────
        // VISIBLE STATES — simple "wander near the player in the same room"
        //
        //   What the user actually asked for (verbatim):
        //     "check what room im at now, enter it and wander around me"
        //
        //   Earlier versions piled on 5+ reposition triggers (out-of-view,
        //   too-close, player-moved-N-meters, too-far, no-spot) AND a 2×
        //   speedMultiplier when out-of-view. The combined effect was the
        //   "flying / through walls / random fast jumps" behaviour the user
        //   complained about: a head turn would push the spot out of the FOV
        //   cone, which fired a reposition, which the agent then ran toward at
        //   2× speed — every 1.5s.
        //
        //   New rule: pick a new spot ONLY when there's a real reason.
        //     1) No spot yet (first frame, just changed state, just changed room
        //        via OnRoomChanged() which sets hasChosenSpot=false).
        //     2) Idle (already arrived) AND the cooldown has elapsed
        //        → relaxed wander to a new nearby spot.
        //     3) Player walked far away (> 2× comfort distance) AND cooldown
        //        elapsed → catch up at normal walking pace.
        //
        //   Deliberately removed:
        //     • Out-of-view reposition trigger (head turns no longer move agent).
        //     • Too-close (<0.6m) trigger (we already place spots ≥ 1.2m).
        //     • playerMovedDist trigger (room change covers the meaningful case).
        //     • 2× speedMultiplier (single, predictable walking pace).
        // ──────────────────────────────────────────────────────────────────────
        Vector3 toPlayer = playerTransform.position - transform.position;
        toPlayer.y = 0;
        float currentDist = toPlayer.magnitude;
        float maxDist = GetMaxComfortDistance();

        if (repositionCooldown > 0f)
            repositionCooldown -= Time.deltaTime;

        // Detect arrival (or unsalvageable path) so we can sit idle until cooldown.
        if (isMovingToTarget && !navAgent.pathPending)
        {
            if (navAgent.remainingDistance <= navAgent.stoppingDistance ||
                navAgent.pathStatus == NavMeshPathStatus.PathPartial ||
                navAgent.pathStatus == NavMeshPathStatus.PathInvalid)
            {
                isMovingToTarget = false;
                if (navAgent.pathStatus != NavMeshPathStatus.PathComplete && showDebugLogs)
                    Debug.LogWarning($"[MuseumAgentController] NavMesh path incomplete ({navAgent.pathStatus}) — stopping at current position");
            }
        }

        bool needNewSpot = false;
        if (!hasChosenSpot)
            needNewSpot = true;
        else if (!isMovingToTarget && repositionCooldown <= 0f)
            needNewSpot = true;                                     // idle wander
        else if (currentDist > maxDist * 2f && repositionCooldown <= 0f)
            needNewSpot = true;                                     // catch-up

        if (needNewSpot)
        {
            // ──────────────────────────────────────────────────────────────────
            // PATH-VALIDATED TARGET SELECTION
            //
            //   Old behaviour (caused the "walks through walls" bug):
            //     • Sample NavMesh near the chosen point with TIGHT 1m, then
            //       WIDE 3m, then 3m around the PLAYER.
            //     • Whatever sampled successfully became the destination.
            //
            //   The wide-3m fallbacks could (and did) snap the destination to
            //   a NavMesh point in a neighbouring room — across a thin wall.
            //   The agent then either drove a long detour through the doorway
            //   (looking like teleporting) or, when the room geometry confused
            //   the mesh, visually clipped the wall.
            //
            //   New behaviour:
            //     1. ChooseNaturalPosition gives a candidate in the view cone,
            //        already wall-aware via NavMesh.Raycast.
            //     2. TryFindValidTarget samples TIGHT (1m only) AND validates
            //        with NavMesh.CalculatePath — destination is rejected
            //        unless path.status == PathComplete.
            //     3. If primary fails, TryFindFallbackTarget tries 3 alternate
            //        bearings inside the same view cone, each path-validated.
            //     4. If everything fails, the agent stays where it is. We
            //        deliberately do NOT fall back to the player's position
            //        because the player can be flush against a wall and the
            //        sample would snap to the wrong side.
            // ──────────────────────────────────────────────────────────────────
            Vector3 chosen = ChooseNaturalPosition();

            if (showDebugLogs)
                Debug.Log($"[MuseumAgentController][nav] needNewSpot — chosen target: {chosen} (state={currentState}, dist={currentDist:F2}m)");

            Vector3 validTarget;
            bool gotValid = TryFindValidTarget(chosen, "primary", out validTarget)
                            || TryFindFallbackTarget(out validTarget);

            if (gotValid)
            {
                targetPosition = validTarget;
                navAgent.SetDestination(targetPosition);
                isMovingToTarget = true;
                if (showDebugLogs)
                {
                    // pathStatus reads the *previous* request's status while
                    // pathPending=True. The newly-set destination is already
                    // validated as PathComplete just above (TryFindValidTarget),
                    // so pathStatus here is informational about the prior path.
                    string statusNote = navAgent.pathPending
                        ? $"{navAgent.pathStatus} [stale: new path still computing]"
                        : navAgent.pathStatus.ToString();
                    Debug.Log(
                        $"[MuseumAgentController][nav] SetDestination → {targetPosition} " +
                        $"| isOnNavMesh={navAgent.isOnNavMesh}, pathPending={navAgent.pathPending}, " +
                        $"pathStatus={statusNote}, speed={navAgent.speed:F2}, " +
                        $"radius={navAgent.radius:F3}, stoppingDistance={navAgent.stoppingDistance:F2}");
                }
            }
            else
            {
                if (showDebugLogs)
                    Debug.LogWarning("[MuseumAgentController][nav] No NavMesh-reachable spot in view cone — staying in place this cycle");
                isMovingToTarget = false;
            }

            lastPlayerPosition = playerTransform.position;
            repositionCooldown = repositionCooldownDuration;
            hasChosenSpot = true;
        }

        // Per-state speed, clamped by maxSpeedCap. Routed through
        // GetCurrentMoveSpeed() so the cap can't be bypassed by any future
        // code path or stale Inspector value.
        navAgent.speed = isMovingToTarget ? GetCurrentMoveSpeed() : 0f;

        // Rotation: face MOVEMENT direction while walking (so the forward-walk
        // animation matches actual motion — no crab-walking), face the PLAYER
        // when idle or speaking. Threshold 0.1 prevents end-of-walk micro-
        // corrections from twitching rotation; zero-vector guard keeps
        // LookRotation from snapping when faceDir collapses to ~0.
        if (currentDist > 0.3f)
        {
            // Cosmetic look-at takes precedence: when the AgentAttentionDirector
            // fires a perceptual highlight it asks the orb to face the target
            // for a short window. Pure rotation overlay — does not touch
            // navAgent.SetDestination or alter walking direction. Falls through
            // to the normal velocity/player choice the moment the window expires.
            Vector3 faceDir;
            bool cosmeticActive = cosmeticLookAtTarget != null && Time.time < cosmeticLookAtUntil;
            if (cosmeticActive)
            {
                Vector3 toLook = cosmeticLookAtTarget.position - transform.position;
                toLook.y = 0;
                faceDir = toLook.sqrMagnitude > 0.01f ? toLook.normalized : toPlayer.normalized;
            }
            else
            {
                Vector3 vel = navAgent.velocity;
                vel.y = 0;
                bool isWalking = isMovingToTarget && vel.sqrMagnitude > 0.1f;
                faceDir = (isWalking && !hasPendingSuggestion)
                    ? vel.normalized
                    : toPlayer.normalized;
            }

            if (faceDir.sqrMagnitude > 0.01f)
            {
                float rotSpeed = (hasPendingSuggestion || cosmeticActive)
                    ? rotationSpeed * 2f
                    : rotationSpeed;
                Quaternion targetRot = Quaternion.LookRotation(faceDir);
                transform.rotation = Quaternion.Slerp(transform.rotation, targetRot, rotSpeed * Time.deltaTime);
            }
        }
    }

    Vector3 ChooseNaturalPosition()
    {
        // Never allow the chosen spot to land on top of the player.
        float targetDist = Mathf.Max(1.2f, GetTargetDistance());

        // Use the HMD's forward (where the player is actually LOOKING) — in VR the
        // rig's forward often doesn't change while the head turns, so using
        // playerTransform.forward places the agent outside the actual field of view.
        Transform viewTf = headTransform != null ? headTransform : playerTransform;
        Vector3 playerForward = viewTf.forward;
        playerForward.y = 0;
        playerForward.Normalize();

        // All positions stay within visibilityAngle of the player's forward direction
        // so the agent is always in the player's field of view. preferredSide biases
        // left or right without pushing outside the view cone.
        float angle;
        if (currentState == AgentState.Proactive || currentState == AgentState.Guide || hasPendingSuggestion)
            angle = visibilityAngle * 0.3f * preferredSide;   // close to centre
        else if (currentState == AgentState.Passive)
            angle = visibilityAngle * 0.8f * preferredSide;   // near edge of cone
        else
            angle = visibilityAngle * 0.5f * preferredSide;   // mid-cone (ambient)

        Vector3 dir = Quaternion.Euler(0, angle, 0) * playerForward;

        // Same-room defence: NavMesh.Raycast traces the straight line from player
        // to the candidate spot and reports the first NavMesh edge it crosses (i.e.
        // a wall). If the line crosses an edge, pull the spot back to just before
        // it. Unlike Physics.Raycast, NavMesh.Raycast can't be fooled by the agent's
        // own collider, the XR rig, or scenery on non-NavMesh layers — it only sees
        // the navigation mesh, so this is the right tool for "is there a wall
        // between the player and the spot?".
        Vector3 candidate = playerTransform.position + dir * targetDist;
        if (NavMesh.Raycast(playerTransform.position, candidate, out NavMeshHit edgeHit, NavMesh.AllAreas))
        {
            // Stand at least 0.5m shy of the edge, but never closer than the
            // minimum personal-space distance (1.2m) — otherwise the agent ends
            // up in the player's face when the player is near a wall.
            targetDist = Mathf.Max(1.2f, edgeHit.distance - 0.5f);
        }

        return playerTransform.position + dir * targetDist;
    }

    // ────────────────────────────────────────────────────────────────────────
    // PATH-VALIDATED TARGET HELPERS
    //
    //   These are the gate that prevents the agent from walking through walls.
    //   The contract:
    //     • Sample candidate to the NavMesh with a TIGHT 1.0m radius only.
    //     • Compute the path with NavMesh.CalculatePath from the agent's
    //       current position.
    //     • Reject unless path.status == PathComplete.
    //
    //   Why tight-only sampling:
    //     A 3m+ radius can snap a candidate from inside a wall into a NavMesh
    //     cell on the OTHER side of that wall. Even though the eventual path
    //     might be PathComplete (via a doorway), the visual result looks like
    //     teleporting and, on borderline geometry, can clip the wall.
    //
    //   Why CalculatePath gating:
    //     PathPartial/PathInvalid is what NavMeshAgent reports when the
    //     destination is on a disconnected mesh island or no walkable corridor
    //     exists. Driving toward such a destination causes the agent to push
    //     against walls (the NavMeshAgent driver clamps to the closest edge,
    //     which can read as "clipped through" if the wall is thin or the
    //     baked mesh straddles it).
    // ────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Validate a candidate world position. Returns true and outputs the
    /// NavMesh-snapped position if (a) a NavMesh point exists within 1m of the
    /// candidate AND (b) a complete NavMesh path connects the agent's current
    /// position to that snapped point.
    /// </summary>
    bool TryFindValidTarget(Vector3 candidate, string label, out Vector3 valid)
    {
        valid = Vector3.zero;

        // Step 1 — Tight sampling using the configurable navMeshSampleRadius
        // (default 0.30m). A wider radius lets SamplePosition snap across thin
        // walls into another room's NavMesh cell, which is the bug we're
        // closing here. No wide fallback.
        if (!NavMesh.SamplePosition(candidate, out NavMeshHit hit, navMeshSampleRadius, NavMesh.AllAreas))
        {
            if (showDebugLogs)
                Debug.Log($"[MuseumAgentController][nav] '{label}' REJECT: no NavMesh within {navMeshSampleRadius:F2}m of candidate {candidate}");
            return false;
        }

        // Step 1b — Drift gate. Even within the configured radius, a sample
        // can land on a NavMesh point on the wrong side of a thin wall (sample
        // radius is a 3D distance and the closest cell may be across a 0.1m
        // wall). Reject anything that drifts more than maxSampleDrift from the
        // intended candidate. This is the upstream version of "did the snap
        // move us into a different room?".
        float sampleDrift = Vector3.Distance(candidate, hit.position);
        if (sampleDrift > maxSampleDrift)
        {
            if (showDebugLogs)
                Debug.Log($"[MuseumAgentController][nav] '{label}' REJECT: sampled point drift too large ({sampleDrift:F2}m) candidate={candidate} sampled={hit.position}");
            return false;
        }

        if (showDebugLogs)
            Debug.Log($"[MuseumAgentController][nav] '{label}' candidate={candidate} → sampled={hit.position} (drift={sampleDrift:F2}m)");

        // Step 2 — Pin the path source onto the NavMesh too. If the agent has
        // drifted slightly off-mesh (slope edge, pivot vs. footprint), raw
        // transform.position can produce a false-negative path calculation.
        Vector3 pathSource = transform.position;
        if (NavMesh.SamplePosition(transform.position, out NavMeshHit srcHit, 0.5f, NavMesh.AllAreas))
            pathSource = srcHit.position;

        // Step 3 — Path validation. PathComplete is the only acceptable status.
        NavMeshPath path = new NavMeshPath();
        bool calc = NavMesh.CalculatePath(pathSource, hit.position, NavMesh.AllAreas, path);

        if (!calc)
        {
            if (showDebugLogs)
                Debug.Log($"[MuseumAgentController][nav] '{label}' REJECT: CalculatePath returned false (source={pathSource}, target={hit.position})");
            return false;
        }

        if (path.status != NavMeshPathStatus.PathComplete)
        {
            if (showDebugLogs)
                Debug.Log($"[MuseumAgentController][nav] '{label}' REJECT: path status={path.status} (need PathComplete) corners={path.corners.Length}");
            return false;
        }

        if (showDebugLogs)
            Debug.Log($"[MuseumAgentController][nav] '{label}' ACCEPT: PathComplete with {path.corners.Length} corners → target={hit.position}");

        valid = hit.position;
        return true;
    }

    /// <summary>
    /// If the primary candidate failed validation, try a few alternate bearings
    /// inside the same view cone — each independently path-validated. This
    /// gives the agent a second/third chance without resorting to the
    /// "snap-to-anywhere-near-the-player" fallback that caused the wall
    /// glitches in the first place.
    /// </summary>
    bool TryFindFallbackTarget(out Vector3 valid)
    {
        valid = Vector3.zero;

        Transform viewTf = headTransform != null ? headTransform : playerTransform;
        Vector3 fwd = viewTf.forward;
        fwd.y = 0;
        if (fwd.sqrMagnitude < 0.01f)
        {
            if (showDebugLogs)
                Debug.Log("[MuseumAgentController][nav] fallback: view forward is zero, skipping");
            return false;
        }
        fwd.Normalize();

        float baseDist = Mathf.Max(1.2f, GetTargetDistance());

        // Alternates, in order of preference:
        //   centre of cone @ full distance        (most likely clear sight-line)
        //   opposite preferred side @ full dist   (other half of the cone)
        //   close-centre @ 60% distance           (last resort — get nearer)
        float[] altAngles    = { 0f,                             -visibilityAngle * 0.5f * preferredSide, 0f };
        float[] altDistances = { baseDist,                       baseDist,                                baseDist * 0.6f };
        string[] altLabels   = { "fallback-centre",              "fallback-opposite",                     "fallback-close" };

        for (int i = 0; i < altAngles.Length; i++)
        {
            Vector3 dir = Quaternion.Euler(0, altAngles[i], 0) * fwd;
            float dist = altDistances[i];

            // Pull back if a NavMesh edge (wall) sits between player and candidate.
            Vector3 candidate = playerTransform.position + dir * dist;
            if (NavMesh.Raycast(playerTransform.position, candidate, out NavMeshHit edgeHit, NavMesh.AllAreas))
            {
                dist = Mathf.Max(1.2f, edgeHit.distance - 0.5f);
                candidate = playerTransform.position + dir * dist;
            }

            if (TryFindValidTarget(candidate, altLabels[i], out valid))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Resolves the current navAgent.speed value based on agent state, then
    /// clamps to maxSpeedCap. Centralises speed selection so no other code path
    /// can quietly push the agent past the cap (e.g. stale Inspector values,
    /// future state-specific tweaks, or animation-driven overrides).
    ///
    /// Ambient states (Invisible / Passive / Ambient) → moveSpeed
    /// Intervention states (Proactive / Guide)        → interventionSpeed
    /// Always clamped by maxSpeedCap.
    /// </summary>
    float GetCurrentMoveSpeed()
    {
        float stateSpeed;
        switch (currentState)
        {
            case AgentState.Proactive:
            case AgentState.Guide:
                stateSpeed = interventionSpeed;
                break;
            case AgentState.Invisible:
            case AgentState.Passive:
            case AgentState.Ambient:
            default:
                stateSpeed = moveSpeed;
                break;
        }
        return Mathf.Min(stateSpeed, maxSpeedCap);
    }

    bool IsInPlayerView()
    {
        if (playerTransform == null) return false;
        // Use HMD transform if assigned — in VR the head rotates freely and the rig's
        // forward is often wrong for "what the player can see".
        Transform viewTf = headTransform != null ? headTransform : playerTransform;
        Vector3 viewForward = viewTf.forward;
        viewForward.y = 0;
        Vector3 toAgent = transform.position - viewTf.position;
        toAgent.y = 0;
        if (toAgent.sqrMagnitude < 0.01f) return true;
        float angle = Vector3.Angle(viewForward, toAgent);
        return angle < visibilityAngle;
    }

    void UpdateAnimation()
    {
        if (agentAnimator == null) return;

        // Horizontal velocity only — Y drift (slopes, baseOffset snapping) must not
        // feed the walk blend or the legs will animate while the agent is vertically stationary.
        Vector3 vel = navAgent != null ? navAgent.velocity : Vector3.zero;
        vel.y = 0;
        float actualSpeed = vel.magnitude;
        lastFramePosition = transform.position;

        // Smooth to avoid jitter
        currentSpeed = Mathf.Lerp(currentSpeed, actualSpeed, 10f * Time.deltaTime);

        if (hasValidSpeedParam)
            agentAnimator.SetFloat(speedParameterName, currentSpeed < 0.05f ? 0f : currentSpeed);
    }

    float GetTargetDistance()
    {
        switch (currentState)
        {
            case AgentState.Invisible: return invisibleDistance;
            case AgentState.Passive: return passiveDistance;
            case AgentState.Ambient: return ambientDistance;
            case AgentState.Proactive: return proactiveDistance;
            case AgentState.Guide: return proactiveDistance;
            default: return passiveDistance;
        }
    }

    float GetMaxComfortDistance()
    {
        return GetTargetDistance() * 1.5f;
    }

    float GetMinComfortDistance()
    {
        return GetTargetDistance() * 0.4f;
    }

    // ============================================================================
    // STATE MANAGEMENT
    // ============================================================================

    public void SetState(AgentState newState)
    {
        if (newState == currentState) return;

        AgentState previousState = currentState;
        float timeInPreviousState = Time.time - stateStartTime;

        // Log state change
        AgentFirebaseLogger.LogStateChange(previousState, newState, timeInPreviousState, lastEngagementLevel);

        currentState = newState;
        stateStartTime = Time.time;
        hasChosenSpot = false; // Force new position for new state

        // Update visual
        bool visible = newState != AgentState.Invisible;
        SetAgentVisible(visible);

        if (showDebugLogs)
        {
            Debug.Log($"[MuseumAgentController] State: {previousState} → {newState} (was in {previousState} for {timeInPreviousState:F1}s)");
        }
    }

    void SetAgentVisible(bool visible)
    {
        // In the engagement-aware-highlight study the avatar mesh is never
        // visible — both groups receive a perceptual cue ON THE ARTIFACT, not
        // on the avatar. The controller still ticks (engagement tracking +
        // TryHighlight) but the visual child stays off so the orb doesn't
        // confound the highlight surface.
        if (ExperimentConditionManager.Instance != null &&
            ExperimentConditionManager.Instance.experimentHighlightOnlyMode)
            visible = false;

        if (agentVisual != null)
            agentVisual.SetActive(visible);
    }

    // ============================================================================
    // PROXIMITY LOGGING
    // ============================================================================

    void UpdateProximityLogging()
    {
        if (Time.time - lastProximityLogTime < proximityLogInterval) return;
        lastProximityLogTime = Time.time;

        if (playerTransform == null) return;

        float distance = Vector3.Distance(transform.position, playerTransform.position);
        AgentFirebaseLogger.LogPresence(currentState, distance, currentRoom);
    }

    // ============================================================================
    // PUBLIC API
    // ============================================================================

    public AgentState GetCurrentState() => currentState;
    public int GetInterventionCount() => interventionCount;
    public bool IsOnCooldown() => Time.time < cooldownEndTime;
    public float GetDistanceToPlayer() => playerTransform != null
        ? Vector3.Distance(transform.position, playerTransform.position) : float.MaxValue;

    /// <summary>
    /// Set a temporary look-at override. While `Time.time` is below the
    /// computed expiry, UpdateMovement's rotation block faces `target`
    /// instead of the velocity / player direction. Pure transform.rotation
    /// interp — never touches NavMeshAgent.SetDestination, never alters
    /// the destination, never affects walking. Used by AgentAttentionDirector
    /// to make the orb turn toward a highlighted artifact during a perceptual
    /// intervention. Calling with a null target or non-positive duration
    /// is a no-op.
    /// </summary>
    public void SetCosmeticLookAt(Transform target, float duration)
    {
        if (target == null || duration <= 0f) return;
        cosmeticLookAtTarget = target;
        cosmeticLookAtUntil = Time.time + duration;
    }

    /// <summary>
    /// Push the ambient speech-bubble cooldown forward so an ambient room
    /// comment can't immediately overwrite a perceptual cue's bubble line.
    /// Called by AgentAttentionDirector after it shows a highlight bubble.
    /// Mirrors the cooldown push that OnSuggestionReady applies after a
    /// linguistic intervention surfaces — keeps the two paths symmetric.
    /// </summary>
    public void NotifyAmbientCooldown()
    {
        speechBubbleNextAvailable = Time.time + speechBubbleCooldown;
    }

    /// <summary>
    /// Called by RoomTimer when player enters a new room.
    /// Can be added to RoomTimer.NotifyTrackersOfRoomChange().
    /// </summary>
    public void OnRoomChanged(string newRoom)
    {
        string previousRoom = currentRoom;
        currentRoom = newRoom;

        // Immediately follow the player to the new room
        hasChosenSpot = false;
        repositionCooldown = 0f;
        isMovingToTarget = false;

        // Cancel any ambient fact loop tied to the previous room — we don't want
        // a "by the way, in the kitchen…" comment to fire after the visitor has
        // already walked into the workshop.
        if (ambientFactLoopCoroutine != null)
        {
            StopCoroutine(ambientFactLoopCoroutine);
            ambientFactLoopCoroutine = null;
        }

        // Cancel any active perceptual highlight tied to the previous room.
        // The user has clearly moved on, and continuing to glow an artifact in
        // a room they've left would be both confusing and useless. The
        // director also flushes a follow-through row early on cancel, so we
        // never end up with dangling intervention rows in Firebase.
        if (AgentAttentionDirector.Instance != null)
        {
            AgentAttentionDirector.Instance.NotifyRoomChanged(newRoom);
        }

        // The RoomDiscoveryUI (fireworks + room name) still owns the dramatic
        // room-entry surface. The agent's room-welcome bubble + ambient GPT loop
        // are RETIRED in the engagement-aware-highlight study — both groups must
        // see identical static text and the glow-only intervention surface. The
        // bubble/GPT path is gated below; it remains compiled so a future study
        // can flip experimentHighlightOnlyMode off and revive it.
        bool highlightOnlyMode = ExperimentConditionManager.Instance != null &&
                                 ExperimentConditionManager.Instance.experimentHighlightOnlyMode;
        if (!highlightOnlyMode && !string.IsNullOrEmpty(newRoom))
        {
            StartCoroutine(PlayRoomWelcomeBubble(newRoom));

            if (useGPTForAmbientSpeech)
            {
                ambientFactLoopCoroutine = StartCoroutine(AmbientRoomFactLoop(newRoom));
            }
        }

        if (showDebugLogs)
            Debug.Log($"[MuseumAgentController] Room changed: {previousRoom} → {newRoom}");
    }

    /// <summary>
    /// Wait a short beat, then dispatch to the GPT room-ambient path (intro slot)
    /// or — when GPT mode is disabled — to the legacy fixed-pool RequestRoomWelcome.
    /// Gates run BEFORE the engine call so we don't waste an API request that we
    /// would only end up suppressing. Display-time gates run again in the callback.
    ///
    ///   1. speechBubble is assigned
    ///   2. The player is still in the same room (room may have changed during delay)
    ///   3. Agent is not Invisible (don't speak from out-of-sight)
    ///   4. Global ambient cooldown has elapsed
    ///   5. The same room hasn't been welcomed within roomWelcomeRevisitCooldown
    ///   6. No other speech bubble is currently showing (interventions take priority)
    /// </summary>
    private System.Collections.IEnumerator PlayRoomWelcomeBubble(string targetRoom)
    {
        yield return new WaitForSeconds(roomWelcomeDelay);

        if (speechBubble == null) yield break;
        if (currentRoom != targetRoom) yield break;
        if (currentState == AgentState.Invisible) yield break;

        if (Time.time < speechBubbleNextAvailable)
        {
            if (showDebugLogs)
                Debug.Log("[AgentSpeechBubble] Skipped: cooldown active");
            yield break;
        }

        if (lastSpeechBubbleRoom == targetRoom &&
            Time.time - lastRoomWelcomeTime < roomWelcomeRevisitCooldown)
        {
            if (showDebugLogs)
                Debug.Log("[AgentSpeechBubble] Skipped: cooldown active");
            yield break;
        }

        if (speechBubble.IsShowing())
        {
            if (showDebugLogs)
                Debug.Log("[AgentSpeechBubble] Skipped: cooldown active");
            yield break;
        }

        if (AgentSuggestionEngine.Instance == null) yield break;

        // Visibility / proximity poll — the welcome should not fire while the agent
        // is still catching up from the previous room. We wait up to
        // roomWelcomeMaxWaitForAgent seconds for the agent to be both close AND
        // roughly in front of the player. Crucially, the GPT call is only issued
        // AFTER this gate passes, so we don't waste API requests on bubbles the
        // user can't see.
        if (!IsAgentVisibleAndNear())
        {
            if (showDebugLogs)
                Debug.Log("[AgentSpeechBubble] Waiting for agent to be visible before room welcome");

            float pollDeadline = Time.time + roomWelcomeMaxWaitForAgent;
            while (Time.time < pollDeadline)
            {
                yield return new WaitForSeconds(0.25f);

                // Bail out cleanly if the world moved on while we were waiting.
                if (currentRoom != targetRoom) yield break;
                if (currentState == AgentState.Invisible) yield break;
                if (speechBubble == null) yield break;

                if (IsAgentVisibleAndNear()) break;
            }

            if (!IsAgentVisibleAndNear())
            {
                if (showDebugLogs)
                    Debug.Log("[AgentSpeechBubble] Skipped room welcome: agent not visible/near enough");
                yield break;
            }
        }

        if (showDebugLogs)
            Debug.Log("[AgentSpeechBubble] Agent visible, requesting room welcome");

        if (useGPTForAmbientSpeech)
        {
            // GPT path — request the next slot in the rotation (typically "intro" on
            // first visit, but the per-room counter persists across visits so a
            // returning visitor doesn't always hear the same opener). The cycle
            // index is consumed only AFTER the visibility gate passes, so a skipped
            // welcome doesn't burn the intro slot for that room.
            string type = ConsumeNextCommentType(targetRoom);
            string requestedRoom = targetRoom;

            if (showDebugLogs)
                Debug.Log($"[AgentSpeechBubble] Requesting GPT ambient comment for room={targetRoom}, type={type}");

            AgentSuggestionEngine.Instance.RequestRoomAmbientComment(targetRoom, type, (msg, _) =>
            {
                HandleAmbientCommentReady(msg, requestedRoom, isWelcome: true);
            });
        }
        else
        {
            // Legacy fixed-pool path — keeps the bubble feature usable when GPT is
            // disabled in the Inspector or no API key is present.
            AgentSuggestionEngine.Instance.RequestRoomWelcome(targetRoom, OnRoomWelcomeReady);
        }
    }

    /// <summary>
    /// Ongoing GPT ambient-comment loop while the player stays in the same room.
    /// Cycles through commentType (intro → object → history → culture → craft →
    /// observation, then repeats) per-room, and re-checks every gate at display
    /// time so a stale callback can't leak speech into a different room.
    /// Cancelled by OnRoomChanged via StopCoroutine.
    /// </summary>
    private System.Collections.IEnumerator AmbientRoomFactLoop(string targetRoom)
    {
        // Let the welcome land first — wait long enough that the welcome bubble is
        // visible (or has been suppressed) before we even consider the next slot.
        yield return new WaitForSeconds(roomWelcomeDelay + Mathf.Max(2f, ambientRoomFactDuration * 0.4f));

        while (currentRoom == targetRoom)
        {
            float wait = Random.Range(ambientRoomFactIntervalMin, ambientRoomFactIntervalMax);
            yield return new WaitForSeconds(wait);

            // Stop conditions — room change ends the loop entirely; transient gates
            // (invisible / showing / cooldown) just skip this iteration.
            if (currentRoom != targetRoom) yield break;
            if (speechBubble == null) yield break;
            if (AgentSuggestionEngine.Instance == null) yield break;

            if (currentState == AgentState.Invisible) continue;

            if (speechBubble.IsShowing())
            {
                if (showDebugLogs)
                    Debug.Log("[AgentSpeechBubble] Skipped ambient comment: bubble already showing");
                continue;
            }

            if (Time.time < speechBubbleNextAvailable)
            {
                if (showDebugLogs)
                    Debug.Log("[AgentSpeechBubble] Skipped: cooldown active");
                continue;
            }

            // Visibility / proximity gate — the agent might be far behind the user
            // (still catching up after a fast movement) or on the other side of a
            // wall. Skip this iteration silently and try again on the next tick;
            // the next interval will roll fresh and the cycle slot is preserved
            // because we haven't called ConsumeNextCommentType yet.
            if (!IsAgentVisibleAndNear())
            {
                if (showDebugLogs)
                    Debug.Log("[AgentSpeechBubble] Skipped ambient comment: agent not visible/near enough");
                continue;
            }

            string type = ConsumeNextCommentType(targetRoom);
            string requestedRoom = targetRoom;

            if (showDebugLogs)
                Debug.Log($"[AgentSpeechBubble] Requesting GPT ambient comment for room={targetRoom}, type={type}");

            AgentSuggestionEngine.Instance.RequestRoomAmbientComment(targetRoom, type, (msg, _) =>
            {
                HandleAmbientCommentReady(msg, requestedRoom, isWelcome: false);
            });
        }
    }

    /// <summary>
    /// Unified callback for both the welcome (isWelcome=true) and the ambient loop
    /// (isWelcome=false). Re-validates EVERY display-time gate, because the GPT
    /// call is async and the world may have moved on while the request was in flight.
    /// </summary>
    void HandleAmbientCommentReady(string message, string requestedRoom, bool isWelcome)
    {
        if (string.IsNullOrEmpty(message) || speechBubble == null) return;

        // Room may have changed during the GPT call — don't speak about a room the player left.
        if (currentRoom != requestedRoom)
        {
            if (showDebugLogs)
                Debug.Log("[AgentSpeechBubble] Skipped ambient comment: room changed");
            return;
        }

        // Don't speak from invisible.
        if (currentState == AgentState.Invisible) return;

        // Don't interrupt an existing bubble (intervention or earlier ambient still up).
        if (speechBubble.IsShowing())
        {
            if (showDebugLogs)
                Debug.Log("[AgentSpeechBubble] Skipped ambient comment: bubble already showing");
            return;
        }

        // Cooldown floor — handles the rare race where two requests landed close together.
        if (Time.time < speechBubbleNextAvailable)
        {
            if (showDebugLogs)
                Debug.Log("[AgentSpeechBubble] Skipped: cooldown active");
            return;
        }

        float duration = isWelcome ? roomWelcomeDuration : ambientRoomFactDuration;
        speechBubble.ShowMessage(message, duration);
        speechBubbleNextAvailable = Time.time + speechBubbleCooldown;
        lastSpeechBubbleRoom = currentRoom;
        lastRoomWelcomeTime = Time.time;

        if (showDebugLogs)
            Debug.Log($"[AgentSpeechBubble] Showing GPT ambient comment: {message}");
    }

    /// <summary>
    /// Legacy non-GPT welcome callback — used only when useGPTForAmbientSpeech=false.
    /// </summary>
    void OnRoomWelcomeReady(string welcome, string targetObject)
    {
        if (string.IsNullOrEmpty(welcome) || speechBubble == null) return;
        if (currentState == AgentState.Invisible) return;

        if (showDebugLogs)
            Debug.Log($"[AgentSpeechBubble] Showing room welcome for: {currentRoom}");

        speechBubble.ShowMessage(welcome, roomWelcomeDuration);
        speechBubbleNextAvailable = Time.time + speechBubbleCooldown;
        lastSpeechBubbleRoom = currentRoom;
        lastRoomWelcomeTime = Time.time;
    }

    /// <summary>
    /// Returns the next commentType for this room (intro → object → history →
    /// culture → craft → observation, then repeats), advancing the per-room counter.
    /// Each room rotates independently so visiting the kitchen twice in a session
    /// won't replay the same slot.
    /// </summary>
    string ConsumeNextCommentType(string room)
    {
        if (string.IsNullOrEmpty(room)) room = "unknown";
        if (!ambientCommentIndexByRoom.TryGetValue(room, out int idx)) idx = 0;
        string t = AmbientCommentCycle[idx % AmbientCommentCycle.Length];
        ambientCommentIndexByRoom[room] = idx + 1;
        return t;
    }

    /// <summary>
    /// True when the agent is close enough to the player AND roughly inside the
    /// player's view cone — i.e. the speech bubble would actually be readable.
    ///
    /// Used as the gate for ambient bubbles (welcome + loop) so we never speak to
    /// an empty hallway while the agent is still pathing toward the player. The
    /// distance check kills "agent stuck behind a wall in the previous room" cases;
    /// the dot-product check kills "agent next to me but behind my back" cases.
    ///
    /// Strong interventions DO NOT use this gate — they go through OnSuggestionReady,
    /// which is unchanged.
    /// </summary>
    bool IsAgentVisibleAndNear()
    {
        if (playerTransform == null) return false;

        // Distance gate.
        float distance = Vector3.Distance(transform.position, playerTransform.position);
        if (distance > speechBubbleMaxDistance) return false;

        // Visibility (dot-product) gate. Prefer headTransform (HMD) — in VR, the
        // head rotates freely and the rig's forward is often wrong for "what the
        // user can see right now". Falls back to playerTransform if headTransform
        // is unassigned and Camera.main couldn't be found at Start.
        Transform viewTf = headTransform != null ? headTransform : playerTransform;
        Vector3 toAgent = transform.position - viewTf.position;
        if (toAgent.sqrMagnitude < 0.0001f) return true; // standing on top of each other → consider visible
        toAgent.Normalize();
        float dot = Vector3.Dot(viewTf.forward, toAgent);
        return dot >= speechBubbleVisibilityDotThreshold;
    }

    /// <summary>
    /// Log final session summary for this agent.
    /// Call from FirebaseManager.EndSession or EndOfSessionSummary.
    /// </summary>
    public void LogSessionSummary()
    {
        AgentFirebaseLogger.LogSessionSummary(interventionCount, currentRoom);
    }
}

// ============================================================================
// ENUMS
// ============================================================================

/// <summary>
/// Agent behavior states, ordered by intrusiveness (low → high).
/// Maps 1:1 to EngagementLevel (inverted).
/// </summary>
public enum AgentState
{
    Invisible = 0,     // Out of sight — user is deeply engaged
    Passive = 1,       // Visible at distance — idle animation
    Ambient = 2,       // Medium distance — subtle gestures
    Proactive = 3,     // Close — offers suggestions
    Guide = 4          // Very close — actively guides user
}
