using System.Collections;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

/// <summary>
/// AGENT INTERVENTION PANEL — contextual suggestion UI for the museum guide agent.
///
/// This is a FRONT-OF-USER panel, not attached to the 3D agent. It follows the same
/// setup pattern as ObjectInfoUI / HiddenCard's detail panel: a standalone Canvas
/// that appears directly in the user's view when shown. The 3D agent continues to
/// walk around the scene as usual; only the *suggestion message* surfaces on this
/// panel so the user is sure to read it.
///
/// Driven by MuseumAgentController.OnSuggestionReady. The controller prefers its
/// serialized `agentPanel` reference; if unassigned, it falls back to the static
/// `Instance` (set in Awake) so a scene-level panel still works even if the agent
/// prefab wasn't wired to it. If no panel exists at all, the controller falls back
/// to the legacy speech bubble.
///
/// Setup in Unity (mirror your ObjectInfo / HiddenCard canvas setup):
///   1. Create a Canvas in the scene with the same render mode you use for
///      ObjectInfoUI (Screen Space - Camera, World Space attached in front of the
///      XR rig, etc.). Do NOT put it as a child of the 3D agent.
///   2. Add a panel big enough to read comfortably, with a transparent or
///      semi-transparent background.
///   3. Inside it, add an Image for the agent avatar and a TextMeshProUGUI for
///      the suggestion text. Optionally add a dismiss Button.
///   4. Attach this component to the Canvas root; wire panelRoot, avatarImage,
///      messageText, and (optionally) dismissButton.
///   5. Drag the GameObject into MuseumAgentController.agentPanel, or rely on the
///      Instance fallback.
/// </summary>
public class AgentInterventionPanel : MonoBehaviour
{
    public static AgentInterventionPanel Instance { get; private set; }

    [Header("UI References")]
    [Tooltip("Root panel toggled on/off around each message. Must have (or will receive) a CanvasGroup.")]
    public GameObject panelRoot;

    [Tooltip("Agent avatar image. Optional — leave empty if the panel has no avatar slot.")]
    public Image avatarImage;

    [Tooltip("Message text. Required.")]
    public TextMeshProUGUI messageText;

    [Tooltip("Optional dismiss button. When clicked, hides the panel early and notifies MuseumAgentController.OnUserDismiss for the longer cooldown.")]
    public Button dismissButton;

    [Header("Animation")]
    public float fadeInDuration = 0.35f;
    public float fadeOutDuration = 0.3f;

    [Tooltip("Seconds the panel stays fully visible before auto-closing.")]
    [Range(4f, 10f)] public float autoCloseDelay = 7f;

    [Tooltip("Panel starts at this scale and eases to 1.0 during the fade-in (subtle pop).")]
    [Range(0.5f, 1f)] public float startScale = 0.92f;

    [Tooltip("Transform that gets scaled during fade. Defaults to panelRoot if empty.")]
    public Transform scaleTarget;

    [Header("Debug")]
    public bool showDebugLogs = false;

    // Internal state
    private CanvasGroup canvasGroup;
    private Coroutine animRoutine;
    private Coroutine autoCloseRoutine;
    private bool isShowing = false;

    void Awake()
    {
        // Singleton fallback — controller uses serialized ref first, Instance second.
        if (Instance == null)
        {
            Instance = this;
        }
        else if (Instance != this)
        {
            Debug.LogWarning("[AgentInterventionPanel] Multiple instances detected — keeping the first.");
        }

        if (panelRoot != null)
        {
            canvasGroup = panelRoot.GetComponent<CanvasGroup>();
            if (canvasGroup == null)
                canvasGroup = panelRoot.AddComponent<CanvasGroup>();
        }

        if (scaleTarget == null && panelRoot != null)
            scaleTarget = panelRoot.transform;

        if (dismissButton != null)
            dismissButton.onClick.AddListener(OnDismissClicked);
    }

    void Start()
    {
        if (panelRoot != null)
            panelRoot.SetActive(false);
    }

    /// <summary>
    /// Show a contextual suggestion. Pass a non-null sprite to override the current
    /// avatar; pass -1 for duration to use the configured autoCloseDelay.
    /// </summary>
    public void Show(string message, Sprite avatarSprite = null, float duration = -1f)
    {
        if (panelRoot == null)
        {
            Debug.LogWarning("[AgentInterventionPanel] panelRoot not assigned — cannot show message.");
            return;
        }

        if (messageText != null) messageText.text = message;
        if (avatarImage != null && avatarSprite != null) avatarImage.sprite = avatarSprite;

        float effectiveDuration = duration > 0f ? duration : autoCloseDelay;

        // Restart animations cleanly — if a previous suggestion is still fading in
        // or awaiting auto-close, kill it so this new one owns the panel.
        if (animRoutine != null) StopCoroutine(animRoutine);
        if (autoCloseRoutine != null) StopCoroutine(autoCloseRoutine);
        animRoutine = StartCoroutine(ShowRoutine(effectiveDuration));
    }

    /// <summary>Hide the panel (still uses the fade-out animation).</summary>
    public void Hide()
    {
        if (!isShowing) return;
        if (animRoutine != null) StopCoroutine(animRoutine);
        if (autoCloseRoutine != null) StopCoroutine(autoCloseRoutine);
        animRoutine = StartCoroutine(HideRoutine());
    }

    public bool IsShowing() => isShowing;

    void OnDismissClicked()
    {
        if (showDebugLogs) Debug.Log("[AgentInterventionPanel] Dismissed by user");
        Hide();

        // Matches the existing OnUserDismiss semantics — user said "enough", so the
        // controller applies its longer dismissCooldown and retreats to Passive.
        if (MuseumAgentController.Instance != null)
            MuseumAgentController.Instance.OnUserDismiss();
    }

    IEnumerator ShowRoutine(float duration)
    {
        panelRoot.SetActive(true);
        isShowing = true;

        if (canvasGroup != null) canvasGroup.alpha = 0f;
        yield return FadePanel(0f, 1f, fadeInDuration);

        if (showDebugLogs) Debug.Log("[AgentInterventionPanel] Shown");

        autoCloseRoutine = StartCoroutine(AutoCloseRoutine(duration));
    }

    IEnumerator AutoCloseRoutine(float duration)
    {
        yield return new WaitForSecondsRealtime(duration);
        yield return HideRoutine();
    }

    IEnumerator HideRoutine()
    {
        float fromAlpha = canvasGroup != null ? canvasGroup.alpha : 1f;
        yield return FadePanel(fromAlpha, 0f, fadeOutDuration);
        if (panelRoot != null) panelRoot.SetActive(false);
        isShowing = false;
        animRoutine = null;
        autoCloseRoutine = null;
    }

    IEnumerator FadePanel(float fromA, float toA, float duration)
    {
        if (canvasGroup == null) yield break;

        float s0 = Mathf.Lerp(startScale, 1f, fromA);
        float s1 = Mathf.Lerp(startScale, 1f, toA);
        if (scaleTarget != null)
            scaleTarget.localScale = new Vector3(s0, s0, s0);

        float elapsed = 0f;
        while (elapsed < duration)
        {
            elapsed += Time.unscaledDeltaTime;
            float k = Mathf.SmoothStep(0f, 1f, elapsed / duration);
            canvasGroup.alpha = Mathf.Lerp(fromA, toA, k);
            if (scaleTarget != null)
            {
                float s = Mathf.Lerp(s0, s1, k);
                scaleTarget.localScale = new Vector3(s, s, s);
            }
            yield return null;
        }

        canvasGroup.alpha = toA;
        if (scaleTarget != null)
            scaleTarget.localScale = new Vector3(s1, s1, s1);
    }

    void OnDestroy()
    {
        if (dismissButton != null)
            dismissButton.onClick.RemoveListener(OnDismissClicked);

        if (Instance == this)
            Instance = null;
    }

    // ────────────────────────────────────────────────────────────────────────
    // EDITOR-ONLY DEBUG HOOKS
    // Right-click the AgentInterventionPanel component header in the Inspector
    // (in Play Mode) to fire these. Bypasses the agent state machine entirely
    // so we can isolate "does the panel itself render?" from "does the agent
    // trigger logic ever call us?". Remove or guard with #if UNITY_EDITOR
    // before shipping the build if you want the methods stripped.
    // ────────────────────────────────────────────────────────────────────────

    [ContextMenu("DEBUG: Show Test Panel")]
    public void DebugShowTestPanel()
    {
        Debug.Log($"[AgentInterventionPanel] DEBUG diagnostic — " +
                  $"panelRoot={(panelRoot != null ? panelRoot.name : "<NULL>")}, " +
                  $"canvasGroup={(canvasGroup != null ? "OK" : "<NULL>")}, " +
                  $"messageText={(messageText != null ? "OK" : "<NULL>")}, " +
                  $"avatarImage={(avatarImage != null ? "OK" : "<NULL>")}, " +
                  $"scaleTarget={(scaleTarget != null ? scaleTarget.name : "<NULL>")}, " +
                  $"isShowing={isShowing}, " +
                  $"Instance={(Instance == this ? "self" : Instance == null ? "<NULL>" : "OTHER")}");

        if (panelRoot == null)
        {
            Debug.LogError("[AgentInterventionPanel] DEBUG: panelRoot is NULL — cannot show. Wire it in the Inspector.");
            return;
        }

        Show("DEBUG: if you can read this, the AgentInterventionPanel is wired and rendering. Will auto-close in a few seconds.");
    }

    [ContextMenu("DEBUG: Hide Panel")]
    public void DebugHidePanel()
    {
        Debug.Log("[AgentInterventionPanel] DEBUG: forcing Hide()");
        Hide();
    }
}
