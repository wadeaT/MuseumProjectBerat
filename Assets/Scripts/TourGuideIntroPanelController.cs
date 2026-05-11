using UnityEngine;
using UnityEngine.UI;
using System.Collections;
using UnityEngine.InputSystem;

/// <summary>
/// Controller for the static "Tour Guide Intro" panel that appears AFTER the
/// existing IntroPanel (welcome / instructions panel) finishes closing.
///
/// Hierarchy expected (set up manually in the scene):
///   TourGuideIntroPanel (this script lives here)
///       └─ Panel
///             ├─ AvatarImage
///             └─ MessageText (assigned by hand in the inspector — this script
///                             does NOT generate or modify the text)
///
/// Behavior:
///   - Starts hidden.
///   - Shows ONCE per session via ShowPanel() (called from IntroPanel.cs once
///     the welcome intro fades out).
///   - Closes via the Got It button OR the same Escape / Space / Enter input
///     pattern used by IntroPanel.
///   - Optional CanvasGroup fade in/out using unscaled time so it works while
///     the game is paused.
///
/// Scope guarantee: this script does NOT touch movement, NavMesh,
/// EnergyWispVisual, particles, trail, Firebase logging, engagement scoring,
/// the speech-bubble GPT pipeline, or AgentInterventionPanel.
/// </summary>
public class TourGuideIntroPanelController : MonoBehaviour
{
    public static TourGuideIntroPanelController Instance { get; private set; }

    [Header("UI References")]
    [Tooltip("The root GameObject of the tour-guide intro panel. Will be SetActive(false) on Awake.")]
    public GameObject tourGuideIntroPanel;

    [Tooltip("Optional CanvasGroup on the panel root for fade in/out. If null, the panel just toggles SetActive.")]
    public CanvasGroup canvasGroup;

    [Tooltip("Optional 'Got It' button — pressing it closes the panel.")]
    public Button gotItButton;

    [Header("Settings")]
    [Tooltip("Pause the game while the tour-guide intro is showing.")]
    public bool pauseGameWhileShowing = true;

    [Tooltip("If true, only show once per session. Recommended.")]
    public bool oneShotPerSession = true;

    [Tooltip("Auto-show this panel on Start(). Use this when the panel is your PRIMARY intro (no other IntroPanel in the scene).")]
    public bool showOnStart = true;

    [Tooltip("Optional small delay before auto-showing on Start() (unscaled seconds). Helpful if other singletons need a frame to wake up.")]
    public float showOnStartDelay = 0f;

    [Header("Experimental Condition Gating")]
    [Tooltip("Only auto-show for participants in the AdaptiveFull (orb / agent) condition. Control / odd-numbered participants skip the intro entirely. Manual ShowPanel() calls bypass this gate.")]
    public bool agentConditionOnly = true;

    [Tooltip("Max seconds to wait for ExperimentConditionManager to finish assigning the condition before deciding whether to show. The manager configures itself in Update() once PlayerManager.userId is set, which can race with Start().")]
    public float conditionResolveTimeout = 5f;

    [Header("Animation")]
    public float fadeInDuration = 0.5f;
    public float fadeOutDuration = 0.3f;

    [Header("Debug")]
    public bool showDebugLogs = true;

    private bool isShowing = false;
    private bool hasShown = false;
    private InputAction closeAction;

    void Awake()
    {
        // Simple singleton — last one wins. The panel is scene-scoped so we do
        // NOT mark DontDestroyOnLoad here.
        if (Instance != null && Instance != this)
        {
            Destroy(this);
            return;
        }
        Instance = this;

        // Fall back to the GameObject this script is attached to if the panel
        // root isn't dragged in. Prevents the "everything stuck and no visible
        // panel" failure mode when the Inspector ref is missing.
        if (tourGuideIntroPanel == null)
        {
            tourGuideIntroPanel = gameObject;
            if (showDebugLogs) Debug.Log("[TourGuideIntroPanelController] tourGuideIntroPanel was not assigned — defaulting to this.gameObject.");
        }

        // Try to grab a CanvasGroup automatically if not assigned.
        if (canvasGroup == null && tourGuideIntroPanel != null)
        {
            canvasGroup = tourGuideIntroPanel.GetComponent<CanvasGroup>();
        }

        // Hook up Got It button.
        if (gotItButton != null)
        {
            gotItButton.onClick.AddListener(HidePanel);
        }

        // Wire up Escape / Space / Enter close input — same triple as IntroPanel.
        SetupInputActions();

        // Start hidden — but be VERY careful not to disable the GameObject this
        // script lives on, because that would prevent Start() from running and
        // the panel would never auto-show. Three cases:
        //   1) Panel ref points at a DIFFERENT GameObject  → safe to SetActive(false).
        //   2) Panel ref points at OUR OWN GameObject AND we have a CanvasGroup
        //      → hide via CanvasGroup (alpha/interactable/raycasts) and leave
        //        the GameObject active so Start() still runs.
        //   3) Panel ref points at OUR OWN GameObject AND no CanvasGroup
        //      → leave active for one frame; ShowPanel() in Start() takes over.
        //        Warn the user so they fix the setup.
        if (tourGuideIntroPanel != null && tourGuideIntroPanel != gameObject)
        {
            tourGuideIntroPanel.SetActive(false);
            if (canvasGroup != null) canvasGroup.alpha = 0f;
        }
        else if (canvasGroup != null)
        {
            canvasGroup.alpha = 0f;
            canvasGroup.interactable = false;
            canvasGroup.blocksRaycasts = false;
        }
        else
        {
            if (showDebugLogs)
            {
                Debug.LogWarning("[TourGuideIntroPanelController] Panel ref equals this.gameObject and no CanvasGroup is present. " +
                                 "Leaving panel active to keep this script alive. Recommended fix: drag the inner 'Panel' child into the " +
                                 "Tour Guide Intro Panel field so Awake can hide IT instead of the script's host.");
            }
        }
    }

    void SetupInputActions()
    {
        closeAction = new InputAction(
            name: "CloseTourGuideIntro",
            binding: "<Keyboard>/escape"
        );
        closeAction.AddBinding("<Keyboard>/space");
        closeAction.AddBinding("<Keyboard>/enter");
        closeAction.performed += OnCloseInput;
    }

    void Start()
    {
        if (showOnStart)
        {
            StartCoroutine(AutoShowFlow());
        }
    }

    /// <summary>
    /// Auto-show pipeline: optional baseline delay → resolve experimental
    /// condition → gate on agent group → ShowPanel() or skip.
    /// Manual ShowPanel() calls (e.g. from another script) bypass this entirely.
    /// </summary>
    IEnumerator AutoShowFlow()
    {
        // 1. Baseline delay so other singletons can finish waking up.
        if (showOnStartDelay > 0f)
        {
            yield return new WaitForSecondsRealtime(showOnStartDelay);
        }

        // 2. Gate on experimental condition.
        if (agentConditionOnly)
        {
            // ExperimentConditionManager assigns the condition in its Update()
            // once PlayerManager.userId is available — that can land a frame or
            // two after our Start(). Poll until participantNumber > 0
            // (assignment complete) or the timeout expires.
            float deadline = Time.realtimeSinceStartup + Mathf.Max(0f, conditionResolveTimeout);
            while (Time.realtimeSinceStartup < deadline)
            {
                if (ExperimentConditionManager.Instance != null
                    && ExperimentConditionManager.Instance.participantNumber > 0)
                {
                    break;
                }
                yield return null;
            }

            bool managerReady = ExperimentConditionManager.Instance != null
                                && ExperimentConditionManager.Instance.participantNumber > 0;
            bool hasAgent = managerReady && ExperimentConditionManager.Instance.HasAgent;

            if (!hasAgent)
            {
                if (showDebugLogs)
                {
                    string reason;
                    if (ExperimentConditionManager.Instance == null)
                    {
                        reason = "ExperimentConditionManager.Instance is null after timeout";
                    }
                    else if (!managerReady)
                    {
                        reason = "participantNumber not assigned in time (login may have stalled)";
                    }
                    else
                    {
                        reason = $"condition={ExperimentConditionManager.Instance.condition} " +
                                 $"(P{ExperimentConditionManager.Instance.participantNumber:D3} → control / no orb)";
                    }
                    Debug.Log($"[TourGuideIntroPanelController] Skipping tour-guide intro — {reason}.");
                }

                // Consume the one-shot guard so any later stray ShowPanel() call
                // is also a no-op for this control-group session.
                hasShown = true;
                yield break;
            }

            if (showDebugLogs)
            {
                Debug.Log($"[TourGuideIntroPanelController] AdaptiveFull condition detected " +
                          $"(P{ExperimentConditionManager.Instance.participantNumber:D3}) — showing tour-guide intro.");
            }
        }

        // 3. Show.
        ShowPanel();
    }

    void OnEnable()
    {
        closeAction?.Enable();
    }

    void OnDisable()
    {
        closeAction?.Disable();
    }

    void OnDestroy()
    {
        if (closeAction != null)
        {
            closeAction.performed -= OnCloseInput;
            closeAction.Dispose();
            closeAction = null;
        }

        if (gotItButton != null)
        {
            gotItButton.onClick.RemoveListener(HidePanel);
        }

        if (Instance == this)
        {
            Instance = null;
        }
    }

    private void OnCloseInput(InputAction.CallbackContext context)
    {
        if (isShowing)
        {
            HidePanel();
        }
    }

    /// <summary>
    /// Show the tour-guide intro panel. Safe to call multiple times — guarded
    /// by hasShown when oneShotPerSession is true.
    /// </summary>
    public void ShowPanel()
    {
        if (tourGuideIntroPanel == null)
        {
            if (showDebugLogs) Debug.LogWarning("[TourGuideIntroPanelController] tourGuideIntroPanel is not assigned.");
            return;
        }

        if (isShowing) return;
        if (oneShotPerSession && hasShown) return;

        if (showDebugLogs) Debug.Log("[TourGuideIntroPanelController] ShowPanel()");

        StopAllCoroutines();
        StartCoroutine(ShowRoutine());
    }

    /// <summary>
    /// Hide the tour-guide intro panel.
    /// </summary>
    public void HidePanel()
    {
        if (!isShowing) return;

        if (showDebugLogs) Debug.Log("[TourGuideIntroPanelController] HidePanel()");

        StopAllCoroutines();
        StartCoroutine(HideRoutine());
    }

    IEnumerator ShowRoutine()
    {
        isShowing = true;
        hasShown = true;

        if (pauseGameWhileShowing)
        {
            Time.timeScale = 0f;
        }

        // Make the panel visible. Always SetActive(true) — safe whether the
        // panel ref is our own GameObject or a child.
        if (tourGuideIntroPanel != null && !tourGuideIntroPanel.activeSelf)
        {
            tourGuideIntroPanel.SetActive(true);
        }

        if (canvasGroup != null)
        {
            canvasGroup.interactable = true;
            canvasGroup.blocksRaycasts = true;
            canvasGroup.alpha = 0f;

            float elapsed = 0f;
            while (elapsed < fadeInDuration)
            {
                elapsed += Time.unscaledDeltaTime;
                canvasGroup.alpha = Mathf.Lerp(0f, 1f, elapsed / Mathf.Max(0.0001f, fadeInDuration));
                yield return null;
            }
            canvasGroup.alpha = 1f;
        }
    }

    IEnumerator HideRoutine()
    {
        if (canvasGroup != null)
        {
            float startAlpha = canvasGroup.alpha;
            float elapsed = 0f;
            while (elapsed < fadeOutDuration)
            {
                elapsed += Time.unscaledDeltaTime;
                canvasGroup.alpha = Mathf.Lerp(startAlpha, 0f, elapsed / Mathf.Max(0.0001f, fadeOutDuration));
                yield return null;
            }
            canvasGroup.alpha = 0f;
            canvasGroup.interactable = false;
            canvasGroup.blocksRaycasts = false;
        }

        // Only SetActive(false) if the panel ref is a child / sibling — never
        // self-disable the script's host (would break ResetOneShotGuard /
        // future re-shows).
        if (tourGuideIntroPanel != null && tourGuideIntroPanel != gameObject)
        {
            tourGuideIntroPanel.SetActive(false);
        }

        if (pauseGameWhileShowing && Time.timeScale == 0f)
        {
            Time.timeScale = 1f;
        }

        isShowing = false;
    }

    /// <summary>
    /// Optional helper — lets debug tooling (or a developer console) reset the
    /// one-shot guard so the panel can be re-shown for testing.
    /// </summary>
    public void ResetOneShotGuard()
    {
        hasShown = false;
    }
}
