using System.Collections;
using UnityEngine;
using UnityEngine.UI;
using TMPro;

public class PopupPanel : MonoBehaviour
{
    [Header("UI Refs")]
    [SerializeField] private CanvasGroup canvasGroup;
    [SerializeField] private TextMeshProUGUI titleText;
    [SerializeField] private TextMeshProUGUI bodyText;
    [SerializeField] private Image photo;
    [SerializeField] private Button closeButton;

    [Tooltip("Child transform that holds all visual content — this is what gets scaled during the pop-in animation. Defaults to self.")]
    [SerializeField] private Transform contentRoot;

    [Header("Animation")]
    [Tooltip("Fade + scale duration in seconds")]
    [SerializeField] private float fadeDuration = 0.25f;
    [SerializeField] private float startScale = 0.85f;
    [SerializeField] private float endScale = 1.0f;

    [Header("Billboard")]
    [Tooltip("Lock pitch/roll, rotate only around Y. Much more comfortable in VR than a fully free billboard.")]
    [SerializeField] private bool yAxisOnly = true;
    [Tooltip("Higher = snappier rotation toward the camera")]
    [SerializeField] private float billboardLerp = 8f;

    private Camera cam;
    private Coroutine animRoutine;

    void Awake()
    {
        cam = Camera.main;
        if (contentRoot == null) contentRoot = transform;
        if (canvasGroup == null) canvasGroup = GetComponent<CanvasGroup>();
        if (canvasGroup == null) canvasGroup = gameObject.AddComponent<CanvasGroup>();
        if (closeButton != null) closeButton.onClick.AddListener(Hide);

        HideInstant();
    }

    void LateUpdate()
    {
        if (cam == null) cam = Camera.main;
        if (cam == null) return;

        Vector3 toCam = transform.position - cam.transform.position;
        if (yAxisOnly) toCam.y = 0f;
        if (toCam.sqrMagnitude < 0.0001f) return;

        Quaternion target = Quaternion.LookRotation(toCam.normalized);
        transform.rotation = Quaternion.Slerp(transform.rotation, target, billboardLerp * Time.deltaTime);
    }

    public void SetContent(string title, string body, Sprite sprite)
    {
        if (titleText) titleText.text = title;
        if (bodyText) bodyText.text = body;

        if (photo)
        {
            if (sprite != null)
            {
                photo.sprite = sprite;
                photo.gameObject.SetActive(true);
            }
            else
            {
                photo.gameObject.SetActive(false);
            }
        }
    }

    public void ShowAt(Vector3 worldPos)
    {
        transform.position = worldPos;

        // Snap billboard to face camera immediately on open so the pop-in
        // doesn't start mid-rotation.
        if (cam == null) cam = Camera.main;
        if (cam != null)
        {
            Vector3 toCam = transform.position - cam.transform.position;
            if (yAxisOnly) toCam.y = 0f;
            if (toCam.sqrMagnitude > 0.0001f)
                transform.rotation = Quaternion.LookRotation(toCam.normalized);
        }

        Show();
    }

    public void Show()
    {
        gameObject.SetActive(true);
        if (animRoutine != null) StopCoroutine(animRoutine);
        animRoutine = StartCoroutine(Animate(0f, 1f, startScale, endScale, disableAtEnd: false));
    }

    public void Hide()
    {
        if (!gameObject.activeInHierarchy) return;
        if (animRoutine != null) StopCoroutine(animRoutine);
        float curScale = contentRoot != null ? contentRoot.localScale.x : 1f;
        animRoutine = StartCoroutine(Animate(canvasGroup.alpha, 0f, curScale, startScale, disableAtEnd: true));
    }

    private IEnumerator Animate(float fromA, float toA, float fromS, float toS, bool disableAtEnd)
    {
        canvasGroup.interactable = false;
        canvasGroup.blocksRaycasts = false;

        float t = 0f;
        while (t < fadeDuration)
        {
            t += Time.unscaledDeltaTime;
            float k = Mathf.Clamp01(t / fadeDuration);
            // Ease-out cubic — feels premium, settles smoothly
            float e = 1f - Mathf.Pow(1f - k, 3f);

            canvasGroup.alpha = Mathf.Lerp(fromA, toA, e);
            float s = Mathf.Lerp(fromS, toS, e);
            if (contentRoot != null) contentRoot.localScale = new Vector3(s, s, s);
            yield return null;
        }

        canvasGroup.alpha = toA;
        if (contentRoot != null) contentRoot.localScale = new Vector3(toS, toS, toS);

        if (disableAtEnd)
        {
            gameObject.SetActive(false);
        }
        else
        {
            canvasGroup.interactable = true;
            canvasGroup.blocksRaycasts = true;
        }
        animRoutine = null;
    }

    private void HideInstant()
    {
        canvasGroup.alpha = 0f;
        canvasGroup.interactable = false;
        canvasGroup.blocksRaycasts = false;
        if (contentRoot != null)
            contentRoot.localScale = new Vector3(startScale, startScale, startScale);
        gameObject.SetActive(false);
    }
}
