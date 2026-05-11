using System;
using System.Collections;
using TMPro;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.UI;

/// <summary>
/// MEASUREMENT STAGE (UI Component): Object Information Panel
/// 
/// Responsibilities:
/// 1. Display object information to user
/// 2. Measure viewing duration accurately (unscaled time)
/// 3. Report reading events to ReadingBehaviorTracker for closed-loop adaptation
/// 4. Fire OnPanelClosed event for other listeners
/// 
/// Flow:
/// Panel Opens → User views content → Panel Closes → Report to ReadingBehaviorTracker → 
/// EngagementClassifier updates → Next panel adapts content length
/// </summary>
public class ObjectInfoUI : MonoBehaviour
{
    public static ObjectInfoUI Instance { get; private set; }

    [Header("UI References")]
    public GameObject infoPanel;
    public TextMeshProUGUI objectTitleText;
    public TextMeshProUGUI objectDescriptionText;
    public UnityEngine.UI.Button closeButton;
    public UnityEngine.UI.Image objectImage;

    [Header("Animation Settings")]
    public float fadeInDuration = 0.3f;
    public float fadeOutDuration = 0.2f;
    public bool autoCloseAfterSeconds = false;
    public float autoCloseDelay = 5f;

    [Tooltip("Panel starts at this scale and eases up to 1.0 while fading in — set 1.0 to disable the pop-in.")]
    [Range(0.5f, 1f)] public float startScale = 0.88f;
    [Tooltip("Child RectTransform that gets scaled for the pop-in. Leave empty to scale infoPanel itself.")]
    public Transform scaleTarget;

    [Header("Reading Time Analysis")]
    [Tooltip("Average words per minute for reading speed estimation")]
    public float averageWordsPerMinute = 250f; // VR CALIBRATED: Increased from 200 for faster skimming

    [Tooltip("Minimum time (seconds) to consider content was actually read")]
    public float minimumReadTime = 1.5f; // VR CALIBRATED: Reduced from 2f

    [Header("Debug")]
    public bool showDebugLogs = true;

    // Events for tracking (used by InteractiveObject and other listeners)
    public event Action<string, string, float, bool> OnPanelClosed; // (objectId, objectName, duration, wasLikelyRead)

    // Fires the moment the panel finishes its fade-in. Subscribers (e.g.
    // AgentAttentionDirector follow-through tracking) need the OPEN event,
    // not just CLOSE — a participant who opens the highlighted object and
    // is still reading when the follow-through window ends would otherwise
    // be miscounted as "did not open" because the close event hasn't fired yet.
    public event Action<string, string> OnPanelOpened; // (objectId, objectName)

    private CanvasGroup panelCanvasGroup;
    private bool isShowing = false;
    private Coroutine autoCloseCoroutine;
    // Tracks an in-flight CloseInfoRoutine so a rapid re-open during the fade-out
    // window can cancel it instead of getting silently eaten by the close completing.
    private Coroutine closeRoutine;

    // Reading time tracking
    private float showStartTime = 0f;
    private string currentObjectId = "";
    private string currentObjectName = "";
    private string currentContent = "";
    private int currentWordCount = 0;
    private float estimatedReadTime = 0f;
    private bool wasAutoClose = false;

    void Awake()
    {
        if (Instance == null)
        {
            Instance = this;
        }
        else
        {
            Destroy(gameObject);
            return;
        }

        if (infoPanel != null)
        {
            panelCanvasGroup = infoPanel.GetComponent<CanvasGroup>();
            if (panelCanvasGroup == null)
            {
                panelCanvasGroup = infoPanel.AddComponent<CanvasGroup>();
            }
        }

        if (closeButton != null)
        {
            closeButton.onClick.AddListener(CloseInfo);
        }

        // Default the scale target to the panel itself if the user didn't assign one.
        if (scaleTarget == null && infoPanel != null)
            scaleTarget = infoPanel.transform;
    }

    void Start()
    {
        if (infoPanel != null)
        {
            infoPanel.SetActive(false);
        }
    }

    /// <summary>
    /// Show object information panel with tracking
    /// </summary>
    public void ShowObjectInfo(string title, string description, Sprite image = null)
    {
        ShowObjectInfo("", title, description, image);
    }

    /// <summary>
    /// Show object information panel with explicit object ID for tracking
    /// </summary>
    public void ShowObjectInfo(string objectId, string title, string description, Sprite image = null)
    {
        // ✨ Responsiveness: if a previous close is mid-fade, abort it. The close events
        // (ReportReadingEvent, OnPanelClosed, RegisterActiveContentClose) already fired
        // at the start of CloseInfoRoutine, so cancelling the coroutine here is safe —
        // it just lets the new open take over instead of waiting for the fade-out to
        // finish (which would otherwise eat the click and force a second press).
        if (closeRoutine != null)
        {
            StopCoroutine(closeRoutine);
            closeRoutine = null;
        }

        if (isShowing)
        {
            UpdateContent(objectId, title, description, image);
            return;
        }

        // Store for tracking
        currentObjectId = objectId;
        currentObjectName = title;
        currentContent = description;
        currentWordCount = CountWords(description);
        estimatedReadTime = CalculateEstimatedReadTime(currentWordCount);
        wasAutoClose = false;

        StartCoroutine(ShowInfoRoutine(title, description, image));
    }

    IEnumerator ShowInfoRoutine(string title, string description, Sprite image)
    {
        isShowing = true;
        showStartTime = Time.unscaledTime; // Use unscaled time for accurate tracking

        if (objectTitleText != null)
            objectTitleText.text = title;

        if (objectDescriptionText != null)
            objectDescriptionText.text = description;

        if (objectImage != null && image != null)
        {
            objectImage.sprite = image;
            objectImage.gameObject.SetActive(true);
        }
        else if (objectImage != null)
        {
            objectImage.gameObject.SetActive(false);
        }

        infoPanel.SetActive(true);

        // Fade in from whatever alpha we're currently at — usually 0 (panel was hidden),
        // but on a cancelled-close re-open it might be mid-fade (e.g. 0.5). Continuing
        // from there gives a smooth crossfade into the new content instead of a snap.
        float startAlpha = panelCanvasGroup != null ? panelCanvasGroup.alpha : 0f;

        yield return StartCoroutine(FadePanel(startAlpha, 1f, fadeInDuration));

        if (showDebugLogs)
        {
            Debug.Log($"📖 [ObjectInfoUI] Panel opened: '{title}' ({currentWordCount} words, est. {estimatedReadTime:F1}s read time)");
        }

        // Notify subscribers that the panel is fully visible. Critical for the
        // AgentAttentionDirector's follow-through metric — see OnPanelOpened
        // declaration for the full rationale.
        OnPanelOpened?.Invoke(currentObjectId, currentObjectName);

        if (autoCloseAfterSeconds)
        {
            autoCloseCoroutine = StartCoroutine(AutoCloseRoutine());
        }
    }

    void UpdateContent(string objectId, string title, string description, Sprite image)
    {
        // Report previous content viewing before updating
        if (!string.IsNullOrEmpty(currentObjectName) && currentWordCount > 1)
        {
            float previousDuration = Time.unscaledTime - showStartTime;
            bool wasLikelyRead = DetermineIfLikelyRead(previousDuration);

            // Report to ReadingBehaviorTracker
            ReportReadingEvent(previousDuration, wasLikelyRead);

            if (showDebugLogs)
            {
                Debug.Log($"📖 [ObjectInfoUI] Content updated (previous: {previousDuration:F1}s, likely read: {wasLikelyRead})");
            }
        }

        // Update tracking for new content
        currentObjectId = objectId;
        currentObjectName = title;
        currentContent = description;
        currentWordCount = CountWords(description);
        estimatedReadTime = CalculateEstimatedReadTime(currentWordCount);
        showStartTime = Time.unscaledTime; // Reset timer for new content

        if (objectTitleText != null)
            objectTitleText.text = title;

        if (objectDescriptionText != null)
            objectDescriptionText.text = description;

        if (objectImage != null && image != null)
        {
            objectImage.sprite = image;
            objectImage.gameObject.SetActive(true);
        }

        if (autoCloseAfterSeconds && autoCloseCoroutine != null)
        {
            StopCoroutine(autoCloseCoroutine);
            autoCloseCoroutine = StartCoroutine(AutoCloseRoutine());
        }
    }

    public void CloseInfo()
    {
        if (!isShowing) return;

        if (autoCloseCoroutine != null)
        {
            StopCoroutine(autoCloseCoroutine);
            autoCloseCoroutine = null;
        }

        // Track the routine so ShowObjectInfo() can cancel it if a re-open lands during fade-out.
        closeRoutine = StartCoroutine(CloseInfoRoutine());
    }

    IEnumerator CloseInfoRoutine()
    {
        // Calculate reading metrics before closing
        float viewDuration = Time.unscaledTime - showStartTime;
        bool wasLikelyRead = DetermineIfLikelyRead(viewDuration);

        if (showDebugLogs)
        {
            string readStatus = wasLikelyRead ? "✅ LIKELY READ" : "❌ SKIPPED/SKIMMED";
            Debug.Log($"📖 [ObjectInfoUI] Panel closing: '{currentObjectName}'");
            Debug.Log($"   Duration: {viewDuration:F1}s (estimated: {estimatedReadTime:F1}s)");
            Debug.Log($"   Word count: {currentWordCount}");
            Debug.Log($"   Status: {readStatus}");
            Debug.Log($"   Close type: {(wasAutoClose ? "Auto-close" : "Manual")}");
        }

        // ✅ CRITICAL: Report to ReadingBehaviorTracker for closed-loop adaptation
        ReportReadingEvent(viewDuration, wasLikelyRead);

        // Fire event for external tracking (InteractiveObject, etc.)
        OnPanelClosed?.Invoke(currentObjectId, currentObjectName, viewDuration, wasLikelyRead);

        // ✅ Pair with RegisterActiveContentOpen() so EngagementClassifier clears its
        // activeContentOpen flag (and the contentOpenGazeFloor / phantom-reading gate).
        // Without this the classifier kept reading "user is still inside a panel" for
        // the rest of the session, which is exactly what produced the false
        // HighlyEngaged reading at session end during deliberate disengagement.
        if (EngagementClassifier.Instance != null)
        {
            EngagementClassifier.Instance.RegisterActiveContentClose(currentObjectId);
        }

        // ✨ Mark logically closed NOW (before the fade) so a re-open during the fade
        // window goes through the fresh-open path instead of UpdateContent (which
        // would otherwise fire a duplicate reading event for content we just reported).
        // The fade still runs visually below; cancelling it mid-flight via closeRoutine
        // is safe because all reporting/state mutation is already done.
        isShowing = false;
        currentObjectId = "";
        currentObjectName = "";
        currentContent = "";
        currentWordCount = 0;
        estimatedReadTime = 0f;

        // Fade out panel (visual only — logical state already reset above)
        yield return StartCoroutine(FadePanel(1f, 0f, fadeOutDuration));

        if (infoPanel != null) infoPanel.SetActive(false);
        closeRoutine = null;
    }

    IEnumerator AutoCloseRoutine()
    {
        yield return new WaitForSecondsRealtime(autoCloseDelay);
        wasAutoClose = true;
        CloseInfo();
    }

    IEnumerator FadePanel(float startAlpha, float endAlpha, float duration)
    {
        if (panelCanvasGroup == null)
            yield break;

        // Drive scale in lockstep with alpha: alpha 0 → startScale, alpha 1 → 1.0.
        // Opening (0→1) grows from startScale to 1.0; closing (1→0) shrinks back.
        float s0 = Mathf.Lerp(startScale, 1f, startAlpha);
        float s1 = Mathf.Lerp(startScale, 1f, endAlpha);
        if (scaleTarget != null)
            scaleTarget.localScale = new Vector3(s0, s0, s0);

        float elapsed = 0f;

        while (elapsed < duration)
        {
            elapsed += Time.unscaledDeltaTime;
            float t = elapsed / duration;
            t = Mathf.SmoothStep(0f, 1f, t);
            panelCanvasGroup.alpha = Mathf.Lerp(startAlpha, endAlpha, t);
            if (scaleTarget != null)
            {
                float s = Mathf.Lerp(s0, s1, t);
                scaleTarget.localScale = new Vector3(s, s, s);
            }
            yield return null;
        }

        panelCanvasGroup.alpha = endAlpha;
        if (scaleTarget != null)
            scaleTarget.localScale = new Vector3(s1, s1, s1);
    }

    void Update()
    {
        // Allow closing after short delay to prevent immediate closure
        if (isShowing && Time.unscaledTime > showStartTime + 0.5f)
        {
            if (Keyboard.current != null &&
                (Keyboard.current[Key.Escape].wasPressedThisFrame ||
                 Keyboard.current[Key.E].wasPressedThisFrame))
            {
                CloseInfo();
            }
        }
    }

    // ============================================================================
    // READING TIME ANALYSIS
    // ============================================================================

    int CountWords(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return 0;

        return text.Split(new char[] { ' ', '\n', '\r', '\t' },
            StringSplitOptions.RemoveEmptyEntries).Length;
    }

    float CalculateEstimatedReadTime(int wordCount)
    {
        if (wordCount <= 0)
            return minimumReadTime;

        float estimatedSeconds = (wordCount / averageWordsPerMinute) * 60f;
        estimatedSeconds *= 1.2f; // Add buffer for processing/comprehension

        return Mathf.Max(estimatedSeconds, minimumReadTime);
    }

    bool DetermineIfLikelyRead(float viewDuration)
    {
        if (viewDuration < minimumReadTime)
            return false;

        if (viewDuration >= estimatedReadTime * 0.4f) // VR CALIBRATED: Reduced from 0.5f
            return true;

        // For short content, be more lenient
        if (currentWordCount <= 30 && viewDuration >= 2f) // VR CALIBRATED: Reduced from 3f
            return true;

        if (currentWordCount <= 75 && viewDuration >= 3f) // VR CALIBRATED: Reduced from 5f
            return true;

        return false;
    }

    // ============================================================================
    // CLOSED-LOOP INTEGRATION
    // ============================================================================

    /// <summary>
    /// Report reading event to ReadingBehaviorTracker for engagement adaptation
    /// This is the key integration point for the closed-loop system
    /// </summary>
    void ReportReadingEvent(float viewDuration, bool wasLikelyRead)
    {
        if (currentWordCount <= 1 || string.IsNullOrEmpty(currentContent) || currentContent == "Loading...")
        {
            if (showDebugLogs)
                Debug.Log($"[ObjectInfoUI] Skipping reading report for placeholder content (wordCount={currentWordCount})");
            return;
        }

        if (ReadingBehaviorTracker.Instance == null)
        {
            if (showDebugLogs)
            {
                Debug.LogWarning("[ObjectInfoUI] ReadingBehaviorTracker not found - reading event not reported for adaptation");
            }
            return;
        }

        // Create reading event data
        ReadingEventData eventData = new ReadingEventData
        {
            contentName = currentObjectName,
            contentType = "Object",
            viewDuration = viewDuration,
            estimatedReadTime = estimatedReadTime,
            wordCount = currentWordCount,
            wasLikelyRead = wasLikelyRead
        };

        // Report to tracker (this feeds into EngagementClassifier)
        ReadingBehaviorTracker.Instance.OnContentViewed(eventData);

        if (showDebugLogs)
        {
            Debug.Log($"🔄 [ObjectInfoUI] Reading event reported to tracker → affects next content adaptation");
        }
    }

    // ============================================================================
    // PUBLIC API
    // ============================================================================

    public bool IsShowing => isShowing;

    public float GetCurrentViewDuration()
    {
        if (!isShowing)
            return 0f;
        return Time.unscaledTime - showStartTime;
    }

    public string GetCurrentObjectName()
    {
        return currentObjectName;
    }
}