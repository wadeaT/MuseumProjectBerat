using System.Collections;
using System.Collections.Generic;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

/// <summary>
/// Room Discovery UI — shows a "new room discovered" popup with an avatar face,
/// the room's name, a short description, and a fireworks particle burst when
/// the player enters a room for the first time.
///
/// Triggered from RoomTimer.NotifyTrackersOfRoomChange() — no other wiring needed.
/// Each room only shows once per session by default.
/// </summary>
public class RoomDiscoveryUI : MonoBehaviour
{
    public static RoomDiscoveryUI Instance { get; private set; }

    [Header("UI References")]
    public GameObject discoveryPanel;
    public Image avatarImage;
    public TextMeshProUGUI roomNameText;
    public TextMeshProUGUI roomDescriptionText;

    [Header("Fireworks")]
    [Tooltip("Particle System that plays when the panel appears. Optional — leave empty for no FX.")]
    public ParticleSystem fireworks;

    [Header("Animation")]
    public float fadeInDuration = 0.4f;
    public float fadeOutDuration = 0.3f;
    [Tooltip("Seconds the panel stays open before auto-closing. 0 = never auto-close.")]
    public float autoCloseDelay = 6f;

    [Tooltip("Panel starts at this scale and eases to 1.0 during the fade-in.")]
    [Range(0.5f, 1f)] public float startScale = 0.9f;

    [Tooltip("Transform that gets scaled — defaults to discoveryPanel if empty.")]
    public Transform scaleTarget;

    [Header("Behavior")]
    [Tooltip("Only show the popup the first time the player enters each room.")]
    public bool firstTimeOnly = true;

    [Header("Debug")]
    public bool showDebugLogs = true;

    private CanvasGroup panelCanvasGroup;
    private Coroutine animRoutine;
    private Coroutine autoCloseRoutine;
    private readonly HashSet<string> discoveredRooms = new HashSet<string>();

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

        if (discoveryPanel != null)
        {
            panelCanvasGroup = discoveryPanel.GetComponent<CanvasGroup>();
            if (panelCanvasGroup == null)
                panelCanvasGroup = discoveryPanel.AddComponent<CanvasGroup>();
        }

        if (scaleTarget == null && discoveryPanel != null)
            scaleTarget = discoveryPanel.transform;
    }

    void Start()
    {
        if (discoveryPanel != null)
            discoveryPanel.SetActive(false);
    }

    /// <summary>
    /// Trigger a room discovery popup. Called by RoomTimer.
    /// </summary>
    public void ShowRoomDiscovery(string roomId, string roomName, string description, Sprite avatar = null)
    {
        if (firstTimeOnly && discoveredRooms.Contains(roomId))
        {
            if (showDebugLogs)
                Debug.Log($"[RoomDiscoveryUI] '{roomId}' already discovered — skipping");
            return;
        }
        discoveredRooms.Add(roomId);

        if (roomNameText != null) roomNameText.text = roomName;
        if (roomDescriptionText != null) roomDescriptionText.text = description;
        if (avatarImage != null)
        {
            if (avatar != null)
            {
                avatarImage.sprite = avatar;
                avatarImage.gameObject.SetActive(true);
            }
            else
            {
                avatarImage.gameObject.SetActive(false);
            }
        }

        if (animRoutine != null) StopCoroutine(animRoutine);
        if (autoCloseRoutine != null) StopCoroutine(autoCloseRoutine);
        animRoutine = StartCoroutine(ShowRoutine());
    }

    public void CloseRoomDiscovery()
    {
        if (animRoutine != null) StopCoroutine(animRoutine);
        animRoutine = StartCoroutine(CloseRoutine());
    }

    IEnumerator ShowRoutine()
    {
        discoveryPanel.SetActive(true);
        if (panelCanvasGroup != null) panelCanvasGroup.alpha = 0f;
        yield return FadePanel(0f, 1f, fadeInDuration);

        // Play fireworks once the panel is visible
        if (fireworks != null)
        {
            fireworks.gameObject.SetActive(true);
            fireworks.Play(true);
        }

        if (showDebugLogs)
            Debug.Log("[RoomDiscoveryUI] Panel opened");

        if (autoCloseDelay > 0f)
            autoCloseRoutine = StartCoroutine(AutoCloseRoutine());
    }

    IEnumerator AutoCloseRoutine()
    {
        yield return new WaitForSecondsRealtime(autoCloseDelay);
        CloseRoomDiscovery();
    }

    IEnumerator CloseRoutine()
    {
        yield return FadePanel(panelCanvasGroup != null ? panelCanvasGroup.alpha : 1f, 0f, fadeOutDuration);
        if (fireworks != null) fireworks.Stop();
        discoveryPanel.SetActive(false);
        animRoutine = null;
    }

    IEnumerator FadePanel(float fromA, float toA, float duration)
    {
        if (panelCanvasGroup == null) yield break;

        float s0 = Mathf.Lerp(startScale, 1f, fromA);
        float s1 = Mathf.Lerp(startScale, 1f, toA);
        if (scaleTarget != null)
            scaleTarget.localScale = new Vector3(s0, s0, s0);

        float elapsed = 0f;
        while (elapsed < duration)
        {
            elapsed += Time.unscaledDeltaTime;
            float k = Mathf.SmoothStep(0f, 1f, elapsed / duration);
            panelCanvasGroup.alpha = Mathf.Lerp(fromA, toA, k);
            if (scaleTarget != null)
            {
                float s = Mathf.Lerp(s0, s1, k);
                scaleTarget.localScale = new Vector3(s, s, s);
            }
            yield return null;
        }

        panelCanvasGroup.alpha = toA;
        if (scaleTarget != null)
            scaleTarget.localScale = new Vector3(s1, s1, s1);
    }
}
