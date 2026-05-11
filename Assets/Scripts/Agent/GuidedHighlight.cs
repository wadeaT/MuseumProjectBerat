using UnityEngine;

/// <summary>
/// GUIDED HIGHLIGHT — Drop-on-target component for the AgentAttentionDirector.
///
/// Provides two visual paths for a perceptual highlight cue, plus an opt-in
/// flag so designers can authorise individual artifacts as agent targets.
///
/// Path A (preferred) — child glow GameObject toggle:
///   Assign `glowVisual` to a child GameObject (a billboard sprite, a halo
///   ring, a particle, an outline mesh — anything purely visual). The
///   director simply SetActive's it on and off. This is the cheapest and
///   most reliable path on Quest 3 and is recommended for production.
///
/// Path B (fallback) — emission color boost on existing material:
///   When `glowVisual` is null AND `targetRenderer` (or the auto-found
///   first Renderer) is set, the component animates the renderer's
///   instanced material `_EmissionColor` from the original colour to a
///   configurable colour over the duration. Reverts on hide. Skipped
///   silently if the material lacks an emission property — common for
///   URP/Unlit shaders — so this never throws on a misconfigured target.
///
/// Both paths are coroutine-driven and respect cancellation via
/// HideHighlight, so multiple highlight requests are safe to interleave.
///
/// SCOPE BOUNDARY:
///   • Does NOT modify InteractiveObject / HiddenCard logic.
///   • Does NOT replace existing controller-highlight visuals.
///   • Pure visual cue — no gameplay behaviour.
/// </summary>
public class GuidedHighlight : MonoBehaviour
{
    [Header("Opt-In")]
    [Tooltip("If false, the AgentAttentionDirector skips this object when picking a highlight target. Useful for highlights that exist for cinematic reasons but should never be auto-selected by the agent.")]
    public bool agentTargetable = true;

    [Tooltip("Optional human-readable label sent to the agent's speech-bubble line. If empty, the GameObject's name is cleaned (underscores → spaces, '(Clone)' stripped) and used.")]
    public string displayName = "";

    [Header("Path A — Child Glow Visual (preferred)")]
    [Tooltip("Child GameObject toggled active during the highlight. Quest-friendly, allocation-free, and safe with any shader. If assigned, Path A is used and Path B is ignored.")]
    public GameObject glowVisual;

    [Header("Path B — Emission Boost (fallback)")]
    [Tooltip("Renderer whose instanced material's _EmissionColor is animated. Auto-found from the first Renderer on this GameObject or its children if left empty. Path B only runs when glowVisual is null.")]
    public Renderer targetRenderer;

    [Tooltip("Colour the renderer's emission animates to during the highlight.")]
    public Color emissionColor = new Color(1f, 0.8f, 0.3f, 1f);

    [Tooltip("Multiplier on emissionColor. Higher = brighter glow. Quest 3 tone-map clips above ~3, so keep ≤ 3 to avoid blown-out whites.")]
    [Range(0f, 3f)]
    public float emissionIntensity = 1.5f;

    [Tooltip("Seconds to fade emission in / out at the start / end of the highlight (Path B only). Fade is clamped to 40 percent of the total duration so a 1s highlight still gets a clean envelope.")]
    public float emissionFadeTime = 0.25f;

    [Header("Spatial Audio (optional, shared across both groups)")]
    [Tooltip("AudioSource on a child of this object that plays a subtle spatial chime when the highlight starts. Null = no audio for this object. Recommended setup: child GameObject with AudioSource at SpatialBlend=1, PlayOnAwake=false, Volume 0.2-0.4, MinDistance≈0.5, MaxDistance≈6-8, Logarithmic rolloff.")]
    [SerializeField] private AudioSource highlightAudio;

    [Tooltip("Master switch for the spatial-audio cue on this object. When false, audio is skipped even if highlightAudio is assigned. Both Control and Adaptive groups receive identical audio behaviour — only the trigger policy differs.")]
    [SerializeField] private bool playSpatialAudio = true;

    [Tooltip("If false, the audio source plays once at highlight start (one-shot chime). If true, the source loops softly for the full highlight duration and is stopped when the highlight is dismissed.")]
    [SerializeField] private bool loopAudioWhileHighlighted = false;

    // ───────────────────────────────────────────────────────────────────
    // INTERNALS
    // ───────────────────────────────────────────────────────────────────
    private Coroutine activeRoutine;
    private Material instancedMat;
    private Color originalEmission;
    private bool capturedOriginalEmission = false;
    private static readonly int EMISSION_ID = Shader.PropertyToID("_EmissionColor");

    void Awake()
    {
        // Default the display name from the cleaned GameObject name so designers
        // don't have to fill in the field for the common case.
        if (string.IsNullOrEmpty(displayName))
            displayName = CleanGameObjectName(gameObject.name);

        // Auto-find a renderer for Path B fallback. We only use this if the
        // designer didn't wire glowVisual — Path A always wins when present.
        if (targetRenderer == null)
            targetRenderer = GetComponentInChildren<Renderer>();

        // Path A safety: if a glow visual is assigned and is currently active,
        // turn it off — the highlight starts hidden.
        if (glowVisual != null && glowVisual.activeSelf)
            glowVisual.SetActive(false);
    }

    /// <summary>
    /// Begin a highlight that auto-hides after `duration` seconds. Safe to call
    /// while an existing highlight is running — the previous routine is stopped
    /// and the new one takes over cleanly.
    /// </summary>
    public void ShowHighlight(float duration)
    {
        if (activeRoutine != null)
        {
            StopCoroutine(activeRoutine);
            activeRoutine = null;
            // Snap back to base before starting a new fade so we don't carry
            // half-faded emission state into the next run. ResetVisuals also
            // stops any audio left over from the previous highlight.
            ResetVisuals();
        }

        // Spatial audio cue. Plays once or loops based on loopAudioWhileHighlighted.
        // Identical for Control and Adaptive groups — the cue is a property of the
        // highlight surface, not the trigger policy, so it can't introduce a
        // between-group confound.
        PlayHighlightAudio();

        activeRoutine = StartCoroutine(HighlightRoutine(Mathf.Max(0.1f, duration)));
    }

    /// <summary>
    /// Hide the highlight immediately and reset visual state. No-op if not active.
    /// </summary>
    public void HideHighlight()
    {
        if (activeRoutine != null)
        {
            StopCoroutine(activeRoutine);
            activeRoutine = null;
        }
        ResetVisuals();
    }

    /// <summary>
    /// Cleaned label for the agent's speech-bubble line. Falls back to a
    /// cleaned version of the GameObject name when displayName is empty.
    /// </summary>
    public string GetDisplayName()
    {
        return string.IsNullOrEmpty(displayName)
            ? CleanGameObjectName(gameObject.name)
            : displayName;
    }

    System.Collections.IEnumerator HighlightRoutine(float duration)
    {
        // ── Path A: child glow toggle ──────────────────────────────────────
        // Cheapest, most predictable, and always safe — no shader assumptions.
        if (glowVisual != null)
        {
            glowVisual.SetActive(true);
            yield return new WaitForSeconds(duration);
            glowVisual.SetActive(false);
            activeRoutine = null;
            yield break;
        }

        // ── Path B: emission animation on the renderer's instanced material ─
        // Only runs when Path A wasn't wired up. Skips silently when the
        // material lacks _EmissionColor (URP/Unlit, custom shaders without
        // emission), so misconfigured targets degrade to "no visual" rather
        // than throwing. The director still sees the highlight as fired.
        if (targetRenderer == null)
        {
            yield return new WaitForSeconds(duration);
            activeRoutine = null;
            yield break;
        }

        // First-use lazy capture — we don't allocate an instanced material
        // unless this object is actually highlighted at least once. Accessing
        // .material (not .sharedMaterial) instances on first read; subsequent
        // reads return the same instance.
        if (instancedMat == null)
        {
            instancedMat = targetRenderer.material;
            if (instancedMat.HasProperty(EMISSION_ID))
            {
                originalEmission = instancedMat.GetColor(EMISSION_ID);
                capturedOriginalEmission = true;
            }
            else
            {
                // No emission property — nothing we can do visually.
                yield return new WaitForSeconds(duration);
                activeRoutine = null;
                yield break;
            }
        }

        Color targetEmission = emissionColor * emissionIntensity;
        float fade = Mathf.Min(emissionFadeTime, duration * 0.4f);

        // Fade in.
        float t = 0f;
        while (t < fade)
        {
            t += Time.deltaTime;
            float k = Mathf.Clamp01(t / fade);
            instancedMat.SetColor(EMISSION_ID, Color.Lerp(originalEmission, targetEmission, k));
            yield return null;
        }
        instancedMat.SetColor(EMISSION_ID, targetEmission);

        // Hold.
        float hold = duration - 2f * fade;
        if (hold > 0f) yield return new WaitForSeconds(hold);

        // Fade out.
        t = 0f;
        while (t < fade)
        {
            t += Time.deltaTime;
            float k = Mathf.Clamp01(t / fade);
            instancedMat.SetColor(EMISSION_ID, Color.Lerp(targetEmission, originalEmission, k));
            yield return null;
        }
        instancedMat.SetColor(EMISSION_ID, originalEmission);

        activeRoutine = null;
    }

    void ResetVisuals()
    {
        if (glowVisual != null && glowVisual.activeSelf)
            glowVisual.SetActive(false);

        if (instancedMat != null && capturedOriginalEmission)
            instancedMat.SetColor(EMISSION_ID, originalEmission);

        // Stop the spatial cue alongside the visual reset so HideHighlight,
        // overlapping ShowHighlight calls, and OnDisable all leave audio in
        // a clean state without each path having to remember to call it.
        StopHighlightAudio();
    }

    // ───────────────────────────────────────────────────────────────────
    // SPATIAL AUDIO
    // ───────────────────────────────────────────────────────────────────

    /// <summary>
    /// Play the configured spatial audio cue. No-op when disabled or unassigned —
    /// objects without a HighlightAudio child still highlight normally, just
    /// without the audio component of the cue. Both groups in the experiment
    /// receive the same behaviour because the surface is shared.
    /// </summary>
    void PlayHighlightAudio()
    {
        if (!playSpatialAudio) return;
        if (highlightAudio == null) return;

        // Set loop based on the per-instance flag every play, so the same audio
        // source can be re-used across one-shot and loop modes if a designer
        // changes it at runtime in the Inspector.
        highlightAudio.loop = loopAudioWhileHighlighted;

        // Stop first so a re-trigger restarts cleanly rather than overlapping.
        if (highlightAudio.isPlaying) highlightAudio.Stop();
        highlightAudio.Play();

        Debug.Log($"[GuidedHighlight] Spatial audio played for {GetDisplayName()}");
    }

    /// <summary>
    /// Stop the configured spatial audio cue. No-op when unassigned or already
    /// silent. Called from ResetVisuals so HideHighlight, OnDisable, and the
    /// overlap path in ShowHighlight all behave consistently.
    /// </summary>
    void StopHighlightAudio()
    {
        if (highlightAudio == null) return;
        if (!highlightAudio.isPlaying) return;

        highlightAudio.Stop();
        Debug.Log($"[GuidedHighlight] Spatial audio stopped for {GetDisplayName()}");
    }

    void OnDisable()
    {
        // Safety: if the GameObject is disabled mid-highlight (object pooling,
        // scene unload, designer toggling activeSelf), leave the material in
        // its original state so the next visit isn't permanently lit.
        ResetVisuals();
        activeRoutine = null;
    }

    /// <summary>
    /// Cleans a GameObject name into something readable for a speech bubble.
    /// Strips "(Clone)", replaces underscores with spaces, trims whitespace.
    /// Returns "this artifact" if the result is empty.
    /// </summary>
    static string CleanGameObjectName(string raw)
    {
        if (string.IsNullOrEmpty(raw)) return "this artifact";
        string cleaned = raw.Replace("(Clone)", "").Replace("_", " ").Trim();
        return string.IsNullOrEmpty(cleaned) ? "this artifact" : cleaned;
    }
}
