using UnityEngine;
using UnityEngine.Networking;
using System.Collections;
using System.Collections.Generic;
using System.Text;

/// <summary>
/// AGENT SUGGESTION ENGINE — LLM-powered contextual suggestions.
///
/// Generates natural-language suggestions for the adaptive agent based on:
///   - Current room
///   - Objects examined / not examined
///   - Rooms visited / not visited
///   - Engagement level and trend
///   - Curiosity objects (revisited items)
///
/// Uses the same OpenAI API as LLMAdaptiveContentManager but with
/// agent-specific prompts. Falls back to pre-written suggestions
/// if the API is unavailable.
///
/// Only active for Condition 3 (AdaptiveAgent).
/// </summary>
public class AgentSuggestionEngine : MonoBehaviour
{
    public static AgentSuggestionEngine Instance { get; private set; }

    // ============================================================================
    // CONFIGURATION
    // ============================================================================

    [Header("OpenAI API")]
    [Tooltip("API key — loaded from LLMAdaptiveContentManager if available")]
    [SerializeField] private string apiKeyFallback = "";

    [Tooltip("Model for suggestion generation")]
    public string modelName = "gpt-3.5-turbo";

    [Tooltip("API timeout (seconds)")]
    public float apiTimeout = 15f;

    [Header("Debug")]
    public bool showDebugLogs = true;

    // ============================================================================
    // KNOWN ROOMS AND OBJECTS
    // ============================================================================

    // All rooms in the museum (matches CuriosityTracker adjacency)
    private readonly List<string> allRooms = new List<string>
    {
        "balcony", "bedroom", "guest_room", "kitchen", "workshop", "archive"
    };

    // Fallback suggestions per engagement level (used when API fails)
    private readonly Dictionary<EngagementLevel, List<string>> fallbackSuggestions = new Dictionary<EngagementLevel, List<string>>
    {
        { EngagementLevel.Disengaged, new List<string> {
            "I noticed you haven't been to the {room} yet — there are some fascinating items in there.",
            "The {room} has some of the most interesting pieces in the museum. Want to take a look?",
            "You might enjoy the {room} — it's one of the highlights of this house."
        }},
        { EngagementLevel.HighlyDisengaged, new List<string> {
            "Would you like me to show you the three most impressive pieces nearby?",
            "I know a shortcut to something really interesting — shall I lead the way?",
            "There's a hidden card nearby that most visitors miss. Want a hint?"
        }},
        { EngagementLevel.Neutral, new List<string> {
            "That's an interesting piece, isn't it? There's a similar one in the {room}.",
            "If you liked this, you might enjoy what's in the {room}.",
            "Have you noticed the details on the ceiling? They tell a story."
        }}
    };

    // API endpoint
    private const string API_URL = "https://api.openai.com/v1/chat/completions";
    private string apiKey;

    // Callback type
    public delegate void SuggestionCallback(string suggestion, string targetObject);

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
        // Try to get API key from LLMAdaptiveContentManager
        if (LLMAdaptiveContentManager.Instance != null)
        {
            // Use reflection or a shared config — for now, use fallback
            apiKey = apiKeyFallback;
        }
        else
        {
            apiKey = apiKeyFallback;
        }

        if (showDebugLogs)
            Debug.Log("[AgentSuggestionEngine] Initialized — " +
                (string.IsNullOrEmpty(apiKey) ? "NO API KEY (fallback mode)" : "API key loaded"));
    }

    // ============================================================================
    // PUBLIC API
    // ============================================================================

    /// <summary>
    /// Request a contextual suggestion based on engagement and environment.
    /// Calls LLM asynchronously, falls back to pre-written on failure.
    /// </summary>
    public void RequestSuggestion(EngagementLevel engagementLevel, string currentRoom, SuggestionCallback callback)
    {
        // Gather context
        AgentContext context = GatherContext(currentRoom);

        if (!string.IsNullOrEmpty(apiKey))
        {
            StartCoroutine(RequestLLMSuggestion(engagementLevel, context, callback));
        }
        else
        {
            // Fallback mode
            string suggestion = GetFallbackSuggestion(engagementLevel, context);
            callback?.Invoke(suggestion, context.suggestedRoom);
        }
    }

    /// <summary>
    /// Request a brief room welcome comment.
    /// </summary>
    public void RequestRoomWelcome(string roomName, SuggestionCallback callback)
    {
        string welcome = GetRoomWelcome(roomName);
        callback?.Invoke(welcome, "");
    }

    // ============================================================================
    // ROOM AMBIENT COMMENT (GPT, on-demand)
    // ============================================================================
    //
    // Drives the world-space speech bubble above the agent. Unlike RequestSuggestion
    // (which leans on engagement state and may suggest moving to other rooms), this
    // generator is anchored to the current room and a chosen comment "type" so the
    // bubble cycles through varied talking points without ever steering the visitor
    // away from where they are. Falls back to a small generic pool only if the GPT
    // call fails — fixed pools are NOT the main content source here.
    //
    // commentType ∈ {intro, object, history, architecture, culture, craft, observation}
    //   intro        — warm one-line welcome naming the room and its household role
    //   object       — point out a kind of object that belongs here
    //   history      — brief generational/historical note about this kind of room
    //   architecture — remark on Albanian architecture/craftsmanship visible here
    //   culture      — small Albanian cultural detail tied to this room
    //   craft        — traditional Albanian craft (weaving, copper, silver, textile…)
    //   observation  — gentle sensory observation about being in this room

    private const int RECENT_AMBIENT_MAX = 5;
    private readonly Queue<string> recentAmbientMessages = new Queue<string>();

    /// <summary>
    /// On-demand GPT room comment for the speech bubble. Calls the LLM with a
    /// Berat/Albania-specific system prompt, includes the last few shown messages
    /// as a "do not repeat" list, and rejects exact duplicates. On any failure
    /// (no API key, network error, empty parse, duplicate response) returns a
    /// short generic fallback line.
    /// </summary>
    public void RequestRoomAmbientComment(string currentRoom, string commentType, SuggestionCallback callback)
    {
        if (string.IsNullOrEmpty(commentType)) commentType = "observation";

        if (!string.IsNullOrEmpty(apiKey))
        {
            StartCoroutine(RequestLLMRoomAmbient(currentRoom, commentType, callback));
        }
        else
        {
            if (showDebugLogs)
                Debug.LogWarning("[AgentSuggestionEngine] No API key — using ambient fallback");
            Debug.Log("[AgentSpeechBubble] GPT failed, using fallback");
            string fb = GetAmbientFallback(currentRoom);
            RememberAmbientMessage(fb);
            callback?.Invoke(fb, "");
        }
    }

    IEnumerator RequestLLMRoomAmbient(string room, string type, SuggestionCallback callback)
    {
        string systemPrompt = BuildAmbientSystemPrompt();
        string userPrompt   = BuildAmbientUserPrompt(room, type);

        var requestPayload = new OpenAIRequest
        {
            model = modelName,
            // Hard token cap is the second line of defence against long bubbles —
            // the system prompt asks for ≤16 words; max_tokens=35 makes overruns
            // physically impossible (35 tokens ≈ 25–28 short words worst case).
            max_tokens = 35,
            temperature = 0.8f,
            messages = new[]
            {
                new OpenAIMessage { role = "system", content = systemPrompt },
                new OpenAIMessage { role = "user",   content = userPrompt }
            }
        };
        byte[] bodyRaw = Encoding.UTF8.GetBytes(JsonUtility.ToJson(requestPayload));

        using (UnityWebRequest request = new UnityWebRequest(API_URL, "POST"))
        {
            request.uploadHandler   = new UploadHandlerRaw(bodyRaw);
            request.downloadHandler = new DownloadHandlerBuffer();
            request.SetRequestHeader("Content-Type", "application/json");
            request.SetRequestHeader("Authorization", "Bearer " + apiKey);
            request.timeout = (int)apiTimeout;

            yield return request.SendWebRequest();

            if (request.result == UnityWebRequest.Result.Success)
            {
                string responseText = request.downloadHandler.text;
                string message = ParseLLMResponse(responseText);

                if (string.IsNullOrEmpty(message))
                {
                    if (showDebugLogs)
                        Debug.LogWarning("[AgentSuggestionEngine] Empty LLM ambient response — using fallback");
                    Debug.Log("[AgentSpeechBubble] GPT failed, using fallback");
                    string fb = GetAmbientFallback(room);
                    RememberAmbientMessage(fb);
                    callback?.Invoke(fb, "");
                    yield break;
                }

                // Reject exact duplicates against the recent window — even with the
                // "do not repeat" prompt instruction, GPT occasionally echoes a line.
                if (recentAmbientMessages.Contains(message))
                {
                    if (showDebugLogs)
                        Debug.LogWarning("[AgentSuggestionEngine] Duplicate LLM ambient — using fallback");
                    Debug.Log("[AgentSpeechBubble] GPT failed, using fallback");
                    string fb = GetAmbientFallback(room);
                    RememberAmbientMessage(fb);
                    callback?.Invoke(fb, "");
                    yield break;
                }

                RememberAmbientMessage(message);
                callback?.Invoke(message, "");

                if (showDebugLogs)
                    Debug.Log($"[AgentSuggestionEngine] LLM ambient ({type}) for {room}: \"{message}\"");
            }
            else
            {
                if (showDebugLogs)
                    Debug.LogWarning($"[AgentSuggestionEngine] LLM ambient failed ({request.error}) — using fallback");
                Debug.Log("[AgentSpeechBubble] GPT failed, using fallback");
                string fb = GetAmbientFallback(room);
                RememberAmbientMessage(fb);
                callback?.Invoke(fb, "");
            }
        }
    }

    string BuildAmbientSystemPrompt()
    {
        return "You are a museum guide companion in a VR experience of the Berat Ethnographic Museum in Albania. " +
               "Your topics: Albanian ethnographic heritage, traditional domestic life, architecture, objects, crafts, textiles, " +
               "kitchen tools, hospitality, family life, weaving, copper work, silver work, everyday household culture.\n" +
               "STRICT RULES — follow every one:\n" +
               "1. Return ONLY ONE short sentence.\n" +
               "2. Maximum 16 words.\n" +
               "3. No long explanations.\n" +
               "4. Never reply with two sentences.\n" +
               "5. Avoid commas if possible.\n" +
               "6. Sound like a real museum guide whispering a quick fact.\n" +
               "7. Keep it specific to the current room in the Berat Ethnographic Museum.\n" +
               "8. Do not suggest other rooms. Do not give motivational talk. Never say 'as an AI'.\n" +
               "9. Never reference Bosnia or Bosnian culture.\n" +
               "Examples of ideal length and tone:\n" +
               "- \"Hospitality shaped how this guest room was arranged.\"\n" +
               "- \"This kitchen shows the rhythm of daily family life.\"\n" +
               "- \"These tools reflect Berat's handmade craft traditions.\"\n" +
               "Reply with ONE sentence only. Nothing else.";
    }

    string BuildAmbientUserPrompt(string room, string commentType)
    {
        string roomReadable = FormatRoomName(room);
        StringBuilder sb = new StringBuilder();
        sb.AppendLine($"The visitor is currently in: {roomReadable}.");
        sb.AppendLine($"Comment type: {commentType} — {GetCommentTypeGuidance(commentType)}");

        if (recentAmbientMessages.Count > 0)
        {
            sb.AppendLine("Do not repeat or paraphrase any of these recent messages:");
            foreach (string msg in recentAmbientMessages)
                sb.AppendLine($"- \"{msg}\"");
        }

        // Keep this final instruction extremely tight — long user prompts often
        // pull the model toward longer answers. We restate the hard limit here so
        // it's the last thing in context before generation.
        sb.AppendLine($"Write ONE short sentence (max 16 words) about the {roomReadable}. No second sentence. No commas if avoidable.");
        return sb.ToString();
    }

    string GetCommentTypeGuidance(string type)
    {
        switch (type)
        {
            case "intro":
                return "a warm one-line welcome that names the room and its purpose in a Berat household";
            case "object":
                return "point out a kind of object that would belong here in a Berat ethnographic home";
            case "history":
                return "share a brief historical or generational note tied to this kind of room in Albanian tradition";
            case "architecture":
                return "remark on a piece of traditional Albanian architecture or craftsmanship visible in this room";
            case "culture":
                return "share a small Albanian cultural detail — hospitality, family life, custom — connected to this room";
            case "craft":
                return "mention a traditional Albanian craft that belongs in this room (weaving, copper, silver, textile, woodwork)";
            case "observation":
                return "make a gentle, sensory observation about what it might feel like to be in this room";
            default:
                return "share a short, warm comment about the room";
        }
    }

    void RememberAmbientMessage(string msg)
    {
        if (string.IsNullOrEmpty(msg)) return;
        recentAmbientMessages.Enqueue(msg);
        while (recentAmbientMessages.Count > RECENT_AMBIENT_MAX)
            recentAmbientMessages.Dequeue();
    }

    // Small generic Albanian/Berat fallback pool — used ONLY when GPT fails.
    // Kept short and generic so it never becomes the dominant content source.
    private static readonly string[] AmbientGenericFallback = new[]
    {
        "These rooms still carry the warmth of everyday Albanian household life.",
        "In Berat, even small details were shaped by hand and by tradition.",
        "Take a slow look — Albanian homes were built for closeness and craft.",
        "Notice the work of generations: woven, hammered, carved, kept.",
        "This space belongs to a long story of Berat's domestic culture."
    };

    string GetAmbientFallback(string room)
    {
        // Prefer a slot keyed loosely by room hash so the same room tends to land
        // on the same fallback line first — feels less "random spam" than pure RNG.
        int seed = string.IsNullOrEmpty(room) ? 0 : Mathf.Abs(room.GetHashCode());
        return AmbientGenericFallback[seed % AmbientGenericFallback.Length];
    }

    // ============================================================================
    // HIGHLIGHT LINE (perceptual cue companion)
    // ============================================================================
    //
    // Drives the speech-bubble line that pairs with an AgentAttentionDirector
    // visual highlight. This is intentionally NOT the same prompt as the
    // ambient bubble (anchored to the room) or the disengagement intervention
    // (1–2 sentences with broader suggestions). The job here is dirt-simple:
    // direct attention to a specific named artifact in ≤ 12 words. The line
    // plays alongside a glow on that artifact and the agent rotating to face
    // it — the orienting reflex does the heavy lifting; the line just labels.
    //
    // Strict word cap is enforced in three places, defence-in-depth:
    //   1. The system prompt declares "Maximum 12 words. Hard cap."
    //   2. max_tokens=25 makes a runaway generation physically impossible.
    //   3. A post-parse word-count guard rejects anything > 14 words and
    //      falls back to a template — better a stable fallback than a
    //      bubble that drowns the highlight.

    // Small generic fallback pool — used when the LLM is unavailable or
    // produced an unusable line. The {0} slot is replaced with the target's
    // display name. Kept short (≤ 9 words each) so the cap never trips.
    private static readonly string[] HighlightFallbackTemplates = new[]
    {
        "Have a look at the {0}.",
        "Take a closer look at the {0}.",
        "Notice the {0} on your right.",
        "The {0} is worth a glance.",
        "See the {0} just ahead."
    };

    /// <summary>
    /// Request a short ≤ 12-word speech-bubble line that names `targetName` and
    /// directs the visitor's attention to it. Used by AgentAttentionDirector
    /// when it fires a perceptual highlight intervention. Falls back to a
    /// template line on any failure path.
    /// </summary>
    public void RequestHighlightLine(string targetName, string room, SuggestionCallback callback)
    {
        if (string.IsNullOrEmpty(targetName)) targetName = "this artifact";

        if (!string.IsNullOrEmpty(apiKey))
        {
            StartCoroutine(RequestLLMHighlight(targetName, room, callback));
        }
        else
        {
            if (showDebugLogs)
                Debug.LogWarning("[AgentSuggestionEngine] No API key — using highlight fallback");
            callback?.Invoke(GetHighlightFallback(targetName), targetName);
        }
    }

    IEnumerator RequestLLMHighlight(string targetName, string room, SuggestionCallback callback)
    {
        string systemPrompt = BuildHighlightSystemPrompt();
        string userPrompt   = BuildHighlightUserPrompt(targetName, room);

        var requestPayload = new OpenAIRequest
        {
            model = modelName,
            // 25 tokens ≈ 18 short words — leaves no room for GPT to ignore
            // the 12-word target while still allowing a clean sentence.
            max_tokens = 25,
            temperature = 0.7f,
            messages = new[]
            {
                new OpenAIMessage { role = "system", content = systemPrompt },
                new OpenAIMessage { role = "user",   content = userPrompt }
            }
        };
        byte[] bodyRaw = Encoding.UTF8.GetBytes(JsonUtility.ToJson(requestPayload));

        using (UnityWebRequest request = new UnityWebRequest(API_URL, "POST"))
        {
            request.uploadHandler   = new UploadHandlerRaw(bodyRaw);
            request.downloadHandler = new DownloadHandlerBuffer();
            request.SetRequestHeader("Content-Type", "application/json");
            request.SetRequestHeader("Authorization", "Bearer " + apiKey);
            request.timeout = (int)apiTimeout;

            yield return request.SendWebRequest();

            if (request.result == UnityWebRequest.Result.Success)
            {
                string responseText = request.downloadHandler.text;
                string message = ParseLLMResponse(responseText);

                if (string.IsNullOrEmpty(message))
                {
                    if (showDebugLogs)
                        Debug.LogWarning("[AgentSuggestionEngine] Empty LLM highlight response — using fallback");
                    callback?.Invoke(GetHighlightFallback(targetName), targetName);
                    yield break;
                }

                // Soft length guard — if GPT produced a runaway line despite the
                // 25-token cap, fall back to the template. We can't reliably
                // trim mid-sentence in a way that doesn't sound broken, so a
                // clean template is preferable to a chopped GPT line.
                if (CountWords(message) > 14)
                {
                    if (showDebugLogs)
                        Debug.LogWarning($"[AgentSuggestionEngine] Highlight line too long ({CountWords(message)} words) — using fallback");
                    callback?.Invoke(GetHighlightFallback(targetName), targetName);
                    yield break;
                }

                callback?.Invoke(message, targetName);

                if (showDebugLogs)
                    Debug.Log($"[AgentSuggestionEngine] LLM highlight line for '{targetName}' in {room}: \"{message}\"");
            }
            else
            {
                if (showDebugLogs)
                    Debug.LogWarning($"[AgentSuggestionEngine] LLM highlight failed ({request.error}) — using fallback");
                callback?.Invoke(GetHighlightFallback(targetName), targetName);
            }
        }
    }

    string BuildHighlightSystemPrompt()
    {
        return "You are a museum guide companion in a VR experience of the Berat Ethnographic Museum in Albania. " +
               "Your task: produce ONE short speech-bubble line that directs the visitor's attention to a specific named " +
               "artifact they are standing near. The line plays alongside a visual highlight on the artifact, so it must be " +
               "short, action-oriented, and name the artifact.\n" +
               "STRICT RULES — follow every one:\n" +
               "1. Maximum 12 words. Hard cap. Never exceed.\n" +
               "2. ONE sentence only. No second sentence. No semicolons.\n" +
               "3. Always name the artifact (use the exact name provided).\n" +
               "4. Be action-oriented: 'Look at...', 'Notice...', 'See the...', 'Have a look at...'.\n" +
               "5. Do not explain history. Do not teach. Just direct attention.\n" +
               "6. Never reference Bosnia or Bosnian culture.\n" +
               "7. Never mention engagement, attention, distraction, or the visitor's behaviour.\n" +
               "8. Never say 'as an AI'. No meta-commentary.\n" +
               "Examples of ideal length and tone:\n" +
               "- \"Have a look at the carved chest beside you.\"\n" +
               "- \"Notice the brass coffee set on the shelf.\"\n" +
               "- \"See the woven cushion in the corner.\"\n" +
               "Reply with ONE short sentence only. Nothing else.";
    }

    string BuildHighlightUserPrompt(string targetName, string room)
    {
        string roomReadable = FormatRoomName(room);
        StringBuilder sb = new StringBuilder();
        sb.AppendLine($"Visitor location: {roomReadable}");
        sb.AppendLine($"Target artifact name: {targetName}");
        // Restate the cap last — long user prompts pull the model toward longer
        // answers, so the hard limit sits closest to generation.
        sb.AppendLine($"Write ONE short sentence (max 12 words) directing the visitor's attention to the {targetName}. Use that exact name.");
        return sb.ToString();
    }

    string GetHighlightFallback(string targetName)
    {
        // Stable per-target slot so the same artifact tends to land on the
        // same fallback line — feels less "random spam" than pure RNG.
        int seed = string.IsNullOrEmpty(targetName) ? 0 : Mathf.Abs(targetName.GetHashCode());
        string template = HighlightFallbackTemplates[seed % HighlightFallbackTemplates.Length];
        return string.Format(template, targetName);
    }

    static int CountWords(string s)
    {
        if (string.IsNullOrEmpty(s)) return 0;
        int count = 0;
        bool inWord = false;
        for (int i = 0; i < s.Length; i++)
        {
            if (char.IsWhiteSpace(s[i])) inWord = false;
            else if (!inWord) { inWord = true; count++; }
        }
        return count;
    }

    // ============================================================================
    // CONTEXT GATHERING
    // ============================================================================

    AgentContext GatherContext(string currentRoom)
    {
        var context = new AgentContext();
        context.currentRoom = currentRoom;

        // Get visited rooms from CuriosityTracker
        if (CuriosityTracker.Instance != null)
        {
            var roomSeq = CuriosityTracker.Instance.GetRoomSequence();
            context.visitedRooms = new HashSet<string>(roomSeq);
            context.explorationStyle = CuriosityTracker.Instance.GetExplorationStyle().ToString();
            context.curiosityScore = CuriosityTracker.Instance.GetCuriosityScore();
        }

        // Find unvisited rooms
        context.unvisitedRooms = new List<string>();
        foreach (string room in allRooms)
        {
            if (!context.visitedRooms.Contains(room))
                context.unvisitedRooms.Add(room);
        }

        // Suggest the nearest unvisited room (or random if all visited)
        if (context.unvisitedRooms.Count > 0)
        {
            context.suggestedRoom = context.unvisitedRooms[0]; // Simple: first unvisited
        }
        else
        {
            context.suggestedRoom = allRooms[Random.Range(0, allRooms.Count)];
        }

        // Get engagement trend
        if (TemporalEngagementAnalyzer.Instance != null)
        {
            context.trend = TemporalEngagementAnalyzer.Instance.GetCurrentTrend();
        }

        return context;
    }

    // ============================================================================
    // LLM SUGGESTION (OpenAI API)
    // ============================================================================

    IEnumerator RequestLLMSuggestion(EngagementLevel level, AgentContext context, SuggestionCallback callback)
    {
        string systemPrompt = BuildSystemPrompt(level);
        string userPrompt = BuildUserPrompt(level, context);

        // Build the request through a typed serializable object — JsonUtility handles
        // all string escaping (quotes, newlines, backslashes, unicode) correctly so we
        // don't have to maintain a hand-rolled EscapeJson. Also eliminates the class of
        // bug where a prompt containing special characters produced malformed JSON.
        var requestPayload = new OpenAIRequest
        {
            model = modelName,
            max_tokens = 80,
            temperature = 0.7f,
            messages = new[]
            {
                new OpenAIMessage { role = "system", content = systemPrompt },
                new OpenAIMessage { role = "user",   content = userPrompt }
            }
        };
        byte[] bodyRaw = Encoding.UTF8.GetBytes(JsonUtility.ToJson(requestPayload));

        using (UnityWebRequest request = new UnityWebRequest(API_URL, "POST"))
        {
            request.uploadHandler = new UploadHandlerRaw(bodyRaw);
            request.downloadHandler = new DownloadHandlerBuffer();
            request.SetRequestHeader("Content-Type", "application/json");
            request.SetRequestHeader("Authorization", "Bearer " + apiKey);
            request.timeout = (int)apiTimeout;

            yield return request.SendWebRequest();

            if (request.result == UnityWebRequest.Result.Success)
            {
                string response = request.downloadHandler.text;
                string suggestion = ParseLLMResponse(response);
                callback?.Invoke(suggestion, context.suggestedRoom);

                if (showDebugLogs)
                    Debug.Log($"[AgentSuggestionEngine] LLM suggestion: \"{suggestion}\"");
            }
            else
            {
                Debug.LogWarning($"[AgentSuggestionEngine] LLM failed ({request.error}) — using fallback");
                string fallback = GetFallbackSuggestion(level, context);
                callback?.Invoke(fallback, context.suggestedRoom);
            }
        }
    }

    string BuildSystemPrompt(EngagementLevel level)
    {
        return "You are a friendly museum guide companion in a VR experience of the Berat Ethnographic Museum in Albania. " +
               "Generate a SHORT (1-2 sentences) suggestion for the visitor. " +
               "Be warm, conversational, and specific to museum objects in an Albanian ethnographic home. " +
               "Match your tone to the visitor's engagement:\n" +
               "- Disengaged: enthusiastic, redirect attention to something exciting\n" +
               "- HighlyDisengaged: gentle, offer direct help or a guided highlight\n" +
               "- Neutral: curious, point out interesting connections\n" +
               "Never be pushy or condescending. Never mention engagement levels. Never reference Bosnia or Bosnian culture.";
    }

    string BuildUserPrompt(EngagementLevel level, AgentContext context)
    {
        StringBuilder sb = new StringBuilder();
        sb.AppendLine($"Visitor is in: {context.currentRoom}");
        sb.AppendLine($"Engagement: {level}");
        sb.AppendLine($"Trend: {context.trend}");

        if (context.unvisitedRooms.Count > 0)
            sb.AppendLine($"Rooms NOT yet visited: {string.Join(", ", context.unvisitedRooms)}");
        else
            sb.AppendLine("All rooms visited.");

        sb.AppendLine($"Exploration style: {context.explorationStyle}");
        sb.AppendLine($"Curiosity score: {context.curiosityScore:F0}/100");
        sb.AppendLine("\nGenerate ONE short suggestion (1-2 sentences).");

        return sb.ToString();
    }

    string ParseLLMResponse(string json)
    {
        try
        {
            OpenAIResponse response = JsonUtility.FromJson<OpenAIResponse>(json);
            if (response == null || response.choices == null || response.choices.Length == 0)
            {
                Debug.LogWarning("[AgentSuggestionEngine] Empty or null choices in OpenAI response");
                return "";
            }
            return response.choices[0].message.content.Trim();
        }
        catch (System.Exception e)
        {
            Debug.LogError($"[AgentSuggestionEngine] Parse error: {e.Message}\nRaw response: {json}");
            return "";
        }
    }

    // ============================================================================
    // FALLBACK SUGGESTIONS
    // ============================================================================

    string GetFallbackSuggestion(EngagementLevel level, AgentContext context)
    {
        // Find appropriate level (fall back to Neutral if exact level not in pool)
        EngagementLevel lookupLevel = level;
        if (!fallbackSuggestions.ContainsKey(lookupLevel))
            lookupLevel = EngagementLevel.Neutral;

        if (!fallbackSuggestions.ContainsKey(lookupLevel))
            return "There's so much to see — take your time exploring!";

        var pool = fallbackSuggestions[lookupLevel];
        string template = pool[Random.Range(0, pool.Count)];

        // Replace {room} with suggested room
        string roomName = FormatRoomName(context.suggestedRoom);
        return template.Replace("{room}", roomName);
    }

    // Per-room rotation index — bumped each time we serve a welcome for that room.
    // Drives a stable cycle (intro → detail → observation → intro …) instead of
    // random pulls, so the player never hears the same line twice in a row, and the
    // first time they enter a room they always get its dedicated INTRO line.
    private readonly Dictionary<string, int> roomWelcomeIndex = new Dictionary<string, int>();

    // Stable, room-specific welcome pools. Three lines per room, ordered so index 0
    // is the introduction, index 1 is one interesting detail, index 2 is a gentle
    // observation. Pools are short (≤2 short sentences) and don't reference random
    // rooms — ambient bubbles stay anchored to where the player actually is.
    //
    // Keys are normalised through NormalizeRoomKey() so "Guest Room", "guest_room",
    // "GuestRoom", and "guestroom" all resolve to the same pool.
    private static readonly Dictionary<string, string[]> roomWelcomePools = new Dictionary<string, string[]>
    {
        { "balcony", new[] {
            "Welcome to the balcony — the best view of the courtyard is from here.",
            "The wooden railings here were carved by hand, generations ago.",
            "It's a quiet spot. Take a moment if you'd like."
        }},
        { "bedroom", new[] {
            "This is the bedroom — the most private space in the house.",
            "The chest at the foot of the bed once held a bride's dowry.",
            "It feels intimate in here. The family kept their treasures close."
        }},
        { "guestroom", new[] {
            "Welcome to the guest room, where visitors were honoured with the finest pieces.",
            "Guests sat on these decorated cushions — there were no chairs.",
            "Hospitality was sacred here. Notice how the room is dressed."
        }},
        { "kitchen", new[] {
            "This is the kitchen — the heart of the household.",
            "The brass coffee set on display was used for daily ceremonies.",
            "You can almost smell the bread that used to bake here."
        }},
        { "workshop", new[] {
            "Welcome to the workshop, where the family's tools and crafts lived.",
            "Each of these tools was passed down through generations.",
            "Imagine the work that took place here — slow, careful, deliberate."
        }},
        { "archive", new[] {
            "This is the archive — the family's memory in document form.",
            "The leather-bound books on the shelves are over a hundred years old.",
            "Quiet rooms like this one hold the most stories."
        }},
        { "corridor", new[] {
            "The corridor connects every room — feel free to wander.",
            "The patterned floor here was meant to guide guests through respectfully.",
            "Take your time. Every door leads somewhere worth seeing."
        }},
        { "room1", new[] {
            "Welcome to Room 1 — a good place to begin your visit.",
            "Many visitors find something that surprises them in this room.",
            "Have a slow look around. There's more here than meets the eye."
        }},
        { "workroom", new[] {
            "This is the work room, where the everyday business of the house took place.",
            "The objects here were used daily — they tell the story of routine life.",
            "It's a humble room, but it has its own quiet beauty."
        }}
    };

    string GetRoomWelcome(string roomName)
    {
        string key = NormalizeRoomKey(roomName);

        // Room-specific stable pool path.
        if (!string.IsNullOrEmpty(key) && roomWelcomePools.TryGetValue(key, out string[] pool) && pool != null && pool.Length > 0)
        {
            roomWelcomeIndex.TryGetValue(key, out int idx);
            string line = pool[idx % pool.Length];
            roomWelcomeIndex[key] = idx + 1;
            return line;
        }

        // Generic fallback (still stable — same line each time for the same unknown
        // room id, no random churn). Prefer a softer "Welcome to ..." over the old
        // randomised pool so unrecognised rooms still feel intentional.
        string formatted = FormatRoomName(roomName);
        return $"Welcome to the {formatted}. Take your time looking around.";
    }

    /// <summary>
    /// Normalises a room id for pool lookup. Lowercases and strips spaces, hyphens,
    /// and underscores so "Guest Room", "guest_room", "GuestRoom" → "guestroom".
    /// </summary>
    static string NormalizeRoomKey(string roomId)
    {
        if (string.IsNullOrEmpty(roomId)) return "";
        var sb = new StringBuilder(roomId.Length);
        for (int i = 0; i < roomId.Length; i++)
        {
            char c = roomId[i];
            if (c == ' ' || c == '_' || c == '-') continue;
            sb.Append(char.ToLowerInvariant(c));
        }
        return sb.ToString();
    }

    string FormatRoomName(string roomId)
    {
        if (string.IsNullOrEmpty(roomId)) return "next room";
        return roomId.Replace("_", " ");
    }

    // ============================================================================
    // HELPER TYPES
    // ============================================================================

    struct AgentContext
    {
        public string currentRoom;
        public HashSet<string> visitedRooms;
        public List<string> unvisitedRooms;
        public string suggestedRoom;
        public string explorationStyle;
        public float curiosityScore;
        public EngagementTrend trend;
    }

    // ============================================================================
    // OPENAI REQUEST / RESPONSE TYPES
    // ============================================================================

    [System.Serializable]
    class OpenAIRequest
    {
        public string model;
        public int max_tokens;
        public float temperature;
        public OpenAIMessage[] messages;
    }

    [System.Serializable]
    class OpenAIResponse
    {
        public OpenAIChoice[] choices;
    }

    [System.Serializable]
    class OpenAIChoice
    {
        public OpenAIMessage message;
    }

    // Used for BOTH requests (role + content) and responses (content is what we read).
    // `role` is harmlessly serialized as "" on responses — OpenAI tolerates the extra field.
    [System.Serializable]
    class OpenAIMessage
    {
        public string role;
        public string content;
    }
}
