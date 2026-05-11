using UnityEngine;
using TMPro;

/// <summary>
/// AGENT SPEECH BUBBLE — UI component for displaying agent messages.
///
/// Attach to a child Canvas of the agent prefab with a TextMeshProUGUI element.
/// The bubble auto-hides after the specified duration and always faces the player.
///
/// Setup in Unity:
///   1. Create a World Space Canvas as child of agent
///   2. Add a background panel + TextMeshProUGUI text
///   3. Assign the text component to this script
///   4. Canvas should have small scale (~0.005)
/// </summary>
public class AgentSpeechBubble : MonoBehaviour
{
    [Header("References")]
    [Tooltip("TextMeshProUGUI component for the message text")]
    public TextMeshProUGUI messageText;

    [Tooltip("The panel/background to show/hide")]
    public GameObject bubblePanel;

    [Header("Settings")]
    [Tooltip("Offset above the agent")]
    public Vector3 offset = new Vector3(0, 0.5f, 0);

    [Tooltip("Fade out speed")]
    public float fadeSpeed = 2f;

    // Internal
    private float hideTime = 0f;
    private bool isShowing = false;
    private Transform playerCamera;
    private CanvasGroup canvasGroup;

    void Start()
    {
        // Find player camera for billboard effect
        if (Camera.main != null)
            playerCamera = Camera.main.transform;

        canvasGroup = GetComponent<CanvasGroup>();
        if (canvasGroup == null)
            canvasGroup = gameObject.AddComponent<CanvasGroup>();

        Hide();
    }

    void Update()
    {
        if (!isShowing) return;

        // Billboard — face text toward the player camera
        // Canvas text renders on -Z face, so we look AWAY from player
        if (playerCamera != null)
        {
            Vector3 awayDir = transform.position - playerCamera.position;
            awayDir.y = 0;
            if (awayDir.sqrMagnitude > 0.01f)
            {
                transform.rotation = Quaternion.LookRotation(awayDir);
            }
        }

        // Auto-hide after duration
        if (Time.time >= hideTime)
        {
            if (canvasGroup != null)
            {
                canvasGroup.alpha -= fadeSpeed * Time.deltaTime;
                if (canvasGroup.alpha <= 0f)
                {
                    Hide();
                }
            }
            else
            {
                Hide();
            }
        }
    }

    /// <summary>
    /// Show a message for the specified duration.
    /// </summary>
    public void ShowMessage(string message, float duration = 6f)
    {
        if (messageText != null)
            messageText.text = message;

        if (bubblePanel != null)
            bubblePanel.SetActive(true);

        if (canvasGroup != null)
            canvasGroup.alpha = 1f;

        hideTime = Time.time + duration;
        isShowing = true;
        gameObject.SetActive(true);
    }

    /// <summary>
    /// Immediately hide the speech bubble.
    /// </summary>
    public void Hide()
    {
        isShowing = false;

        if (bubblePanel != null)
            bubblePanel.SetActive(false);

        if (canvasGroup != null)
            canvasGroup.alpha = 0f;
    }

    /// <summary>
    /// Check if currently showing a message.
    /// </summary>
    public bool IsShowing() => isShowing;
}
