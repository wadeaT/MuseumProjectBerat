# Adaptive Agent Behavior in VR Museums: Study Design

## Research Question

**Does an AI agent that adapts its interaction style based on real-time user engagement improve the museum visiting experience compared to a fixed-behavior agent?**

Sub-questions:
1. Does adaptive agent behavior lead to higher sustained engagement compared to a static agent?
2. Does adaptive agent behavior influence exploration patterns (coverage, curiosity, systematicness)?
3. Does adaptive agent behavior reduce fatigue onset during long VR sessions?
4. Do users perceive an adaptive agent as more helpful and less intrusive than a static agent?

---

## Hypotheses

### H1: Engagement Duration and Stability
**Adaptive agent users will spend a higher percentage of session time in Engaged or HighlyEngaged states compared to static agent and no-agent users.**

Rationale: The adaptive agent intervenes when disengagement is detected and withdraws when the user is engaged, creating a feedback loop that sustains attention without causing interruption fatigue.

Measure: `percentEngaged + percentHighlyEngaged` from `sessionSummary/final`

### H2: Fatigue Resistance
**Adaptive agent users will exhibit later fatigue onset (or no fatigue) compared to the other two conditions.**

Rationale: By suggesting shortcuts, changing pace, or offering highlights when the user shows declining engagement, the adaptive agent counteracts the natural fatigue curve of VR museum visits.

Measure: `fatigueDetected` (boolean) + `optimalLearningWindowEnd` (later = better) from `temporalAnalysis/summary`. Also compare engagement curve slopes in the final third of each session.

### H3: Exploration Coverage
**Adaptive agent users will visit more rooms and interact with more unique objects than static agent users.**

Rationale: Proactive guidance during disengagement directs users to unseen content, while the static agent's fixed suggestions may point to already-visited areas.

Measure: `roomsVisited` from `explorationPattern/summary`, unique object count from `objectViewingTime` collection, `completionRate` from `sessionSummary/final`.

### H4: Perceived Helpfulness vs Intrusiveness
**Adaptive agent users will rate the agent as significantly more helpful and less intrusive than static agent users.**

Rationale: Interventions timed to actual disengagement feel relevant; fixed-interval interventions feel random and potentially annoying during focused reading.

Measure: Post-session questionnaire (Agent Perception Scale, see Section 3).

---

## Section 1: Experimental Conditions

### Condition 1: Adaptive Content Only (Control)
- Existing system with no agent
- Content length adapts to engagement level via LLMAdaptiveContentManager
- All sensors and logging active
- Participant sees: museum objects, info panels, cards, badges

### Condition 2: Adaptive Content + Static Agent
- Same adaptive content system
- AI agent avatar is present in the museum
- Agent follows a **fixed intervention schedule**:
  - Appears near the user every **90 seconds**
  - Delivers a pre-scripted suggestion from a pool (e.g., "Have you seen the workshop?", "Try examining the spinning wheel")
  - Suggestions rotate through a fixed list, regardless of user state
  - Agent walks a **predefined patrol route** between interventions
  - Agent responds to direct interaction (user points at it) with generic encouragement
- Agent does NOT read engagement data
- Controls for: agent presence, intervention frequency, social presence effect

### Condition 3: Adaptive Content + Adaptive Agent
- Same adaptive content system
- AI agent avatar is present in the museum
- Agent reads engagement state from EngagementClassifier in real-time
- Agent adapts behavior based on engagement level (see Section 3 for full specification)
- Same average intervention frequency as static agent (~once per 90s), but timing is engagement-driven
- LLM generates contextual suggestions based on what the user has/hasn't seen

---

## Section 2: Dependent Variables (Mapped to Firebase)

### 2A: Behavioral Measures (Automated, from Firebase)

| Variable | Source Collection | Field(s) | Analysis |
|---|---|---|---|
| **Engagement distribution** | `sessionSummary/final` | `percentHighlyEngaged`, `percentEngaged`, `percentNeutral`, `percentDisengaged`, `percentHighlyDisengaged` | One-way ANOVA across 3 conditions |
| **Average engagement** | `sessionSummary/final` | `averageEngagement` | One-way ANOVA |
| **Engagement stability** | `sessionSummary/final` | `engagementVariance` | Lower = more stable. Kruskal-Wallis if non-normal |
| **Fatigue detection** | `temporalAnalysis/summary` | `fatigueDetected` | Chi-square test (proportion fatigued per condition) |
| **Fatigue onset time** | `temporalPatterns` | First doc with `patternType == "Fatigue"` → `sessionTime` | Survival analysis or t-test |
| **Engagement time series** | `engagementStates` (periodic) | `engagementLevel`, `smoothedScore`, `sessionTime` | Mixed-effects model with time as random slope |
| **Rooms visited** | `explorationPattern/summary` | `totalRoomsVisited` | One-way ANOVA |
| **Exploration style** | `explorationPattern/summary` | `explorationStyle` | Chi-square (Systematic/Mixed/Random distribution) |
| **Objects examined** | `objectViewingTime` | Count unique `objectId` per session | One-way ANOVA |
| **Reading engagement** | `readingTime/summary` | `finalSmoothedEngagement`, `engagedReadEvents`, `skippedReadEvents` | ANOVA + ratio analysis |
| **Curiosity score** | `explorationPattern/summary` | `curiosityScore` | One-way ANOVA |
| **Object revisitations** | `curiosityTracking` | Count docs per session | Kruskal-Wallis |
| **Content adaptation patterns** | `contentAdaptation` | `targetWordCount`, `engagementLevel` per request | Compare content length distributions |
| **Session duration** | `sessionSummary/final` | `sessionDuration` | ANOVA (do users stay longer with agent?) |
| **Cards collected** | `sessionSummary/final` | `totalCardsCollected`, `completionRate` | ANOVA |
| **Learning effectiveness** | `sessionSummary/final` | `learningEffectivenessScore` | ANOVA |

### 2B: Agent-Specific Measures (NEW — to implement)

| Variable | Source | Field(s) |
|---|---|---|
| **Agent interventions count** | New: `agentInterventions` collection | Total docs per session |
| **Intervention timing** | New: `agentInterventions` | `sessionTime`, `userEngagementLevel` at trigger |
| **Intervention type** | New: `agentInterventions` | `interventionType` (approach/suggest/guide/retreat) |
| **User response to intervention** | New: `agentInterventions` | `userFollowedSuggestion` (boolean), `engagementAfter30s` |
| **Agent proximity duration** | New: `agentPresence` collection | Time user spent near agent |
| **Intervention effectiveness** | Derived | Engagement delta: level 30s after intervention minus level at intervention |

### 2C: Self-Report Measures (Post-Session Questionnaire)

| Scale | Items | Source |
|---|---|---|
| **Agent Perception** (custom) | Helpfulness (1-7), Intrusiveness (1-7), Naturalness (1-7), Trust (1-7) | Only for Conditions 2 and 3 |
| **Presence Questionnaire** (IPQ) | Spatial Presence, Involvement, Realness | All 3 conditions |
| **System Usability Scale** (SUS) | 10 standard items | All 3 conditions |
| **Knowledge Retention** | 10 multiple-choice about museum content | All 3 conditions |
| **NASA-TLX** (cognitive load) | 6 subscales | All 3 conditions |
| **Intrinsic Motivation Inventory** (subset) | Interest/Enjoyment, Perceived Choice | All 3 conditions |

---

## Section 3: Agent Behavior Specification

### 3A: Agent States (Driven by EngagementClassifier)

```
ENGAGEMENT LEVEL          AGENT STATE           BEHAVIOR
─────────────────────────────────────────────────────────────
HighlyEngaged (4)    →    INVISIBLE         Agent moves away, stays out of sight
                                            Does NOT interrupt deep reading/examining

Engaged (3)          →    PASSIVE_NEARBY    Agent visible but at distance (4-6m)
                                            Idle animation (looking at objects itself)
                                            Responds ONLY if user initiates

Neutral (2)          →    AMBIENT           Agent at medium distance (2-4m)
                                            Subtle idle behaviors (gestures at objects)
                                            Offers brief contextual comment if user
                                            looks at agent for >2 seconds

Disengaged (1)       →    PROACTIVE         Agent approaches user (1-2m)
                                            Offers suggestion: points to unseen object
                                            or room, asks engaging question
                                            Uses LLM for contextual dialogue

HighlyDisengaged (0) →    GUIDE_MODE        Agent walks TO user, speaks proactively
                                            "Would you like me to show you something
                                            interesting nearby?"
                                            Offers to lead user to highest-value
                                            unseen content
                                            If declined, backs off to AMBIENT
```

### 3B: Intervention Logic

```
TRIGGERS (when to change agent state):
─────────────────────────────────────────
1. Engagement level changes → update agent state (with 5s hysteresis)
2. User has been Disengaged for >15 seconds → escalate to PROACTIVE
3. User has been HighlyDisengaged for >10 seconds → escalate to GUIDE_MODE
4. User starts reading (ReadingBehaviorTracker.IsReadingEngaged) → immediately retreat to INVISIBLE
5. User enters new room → agent offers brief welcome comment, then returns to engagement-based state

COOLDOWNS:
─────────────────────────────────────────
- After PROACTIVE intervention: 60s cooldown before next proactive approach
- After GUIDE_MODE intervention: 90s cooldown
- After user dismisses agent: 120s cooldown (respect user autonomy)
- Maximum interventions per session: 15 (prevents annoyance)

SUGGESTION GENERATION (LLM-powered):
─────────────────────────────────────────
Input to LLM:
  - Current room
  - Objects the user HAS examined (from objectViewingTime)
  - Objects the user has NOT examined
  - Rooms not yet visited
  - User's curiosity objects (revisited items)
  - Current engagement level and trend (from TemporalEngagementAnalyzer)

Output:
  - Natural language suggestion (1-2 sentences)
  - Target object or room to suggest
  - Tone: matches engagement state (encouraging for disengaged, curious for neutral)

Example outputs:
  - [Disengaged] "I noticed you haven't been to the workshop yet — they have a fascinating spinning wheel in there."
  - [Neutral, looking at weapon] "That rifle decoration is beautiful, isn't it? The cup on the shelf next to it has a similar pattern — want to take a closer look?"
  - [HighlyDisengaged] "Hey, would you like me to show you the three most impressive pieces in this room? I can walk you through them."
  - [Curious about object] "You keep coming back to this — I love it too. Did you know the weaving technique is over 200 years old?"
```

### 3C: Static Agent Behavior (Condition 2 — Control)

```
FIXED BEHAVIOR (engagement-blind):
─────────────────────────────────────────
- Agent patrols a fixed route through the museum
- Every 90 seconds, approaches user regardless of state
- Delivers next suggestion from pre-written rotation:
    1. "Have you explored the bedroom?"
    2. "The kitchen has interesting cooking tools."
    3. "Try looking at the decorations on the walls."
    4. "There are hidden cards around — keep an eye out!"
    5. "The workshop has weaving equipment from the Ottoman era."
    6. "Check out the fireplace area."
    7. "The ceiling decorations in this room are beautiful."
    8. "There's a nice view from the balcony."
    ... (pool of ~15 generic suggestions)
- Same avatar model and voice as adaptive agent
- Same animation set
- Responds to direct interaction with: "Feel free to explore! Let me know if you need anything."
```

### 3D: Agent Avatar Design

```
APPEARANCE:
- Floating/flying small companion (NOT humanoid — avoids uncanny valley)
- Suggested: stylized glowing orb with subtle face, or small bird/firefly
- Fits museum aesthetic (warm, historical)
- Size: small enough to not block view (~0.3m diameter)

MOVEMENT:
- Smooth floating locomotion (no walking animation needed)
- NavMesh-based pathfinding OR simple follow with obstacle avoidance
- Subtle hovering idle animation

COMMUNICATION:
- Text bubble above agent (localized, matches system language)
- Optional: TTS audio for accessibility
- Gesture animations: point at objects, wave, beckon
- Glow color indicates state (subtle, not distracting):
    - Dim/transparent: INVISIBLE/PASSIVE
    - Soft warm glow: AMBIENT
    - Brighter pulse: PROACTIVE/GUIDE
```

---

## Section 4: Study Protocol

### Participants
- Target: 60-75 participants (20-25 per condition)
- Between-subjects design (each participant in ONE condition)
- Random assignment (extend ExperimentConditionManager: participantNumber % 3)
- Recruitment: university students, museum visitors, VR enthusiasts

### Session Flow
```
1. Welcome & consent form (5 min)
2. VR headset fitting + controller tutorial (5 min)
3. Demographics questionnaire (in-VR, existing LoginUI) (2 min)
4. Free museum exploration (15-20 min, timed)
5. End-of-session summary auto-generated
6. Remove headset
7. Post-session questionnaire (paper or tablet) (10 min)
   - Knowledge retention quiz
   - SUS, IPQ, NASA-TLX
   - Agent perception (Conditions 2 & 3 only)
   - Open-ended: "How did you feel about the museum guide?" (Conditions 2 & 3)
8. Debrief (5 min)

Total: ~45 minutes per participant
```

### Condition Assignment
```csharp
// Extend ExperimentConditionManager:
// participantNumber % 3 == 0 → NoAgent (adaptive content only)
// participantNumber % 3 == 1 → StaticAgent
// participantNumber % 3 == 2 → AdaptiveAgent
```

---

## Section 5: Expected Contributions

1. **Empirical evidence** that adaptive agent behavior (not just agent presence) improves VR museum engagement
2. **A reusable framework** for engagement-driven agent behavior adaptation in VR
3. **Design guidelines** for when and how AI agents should intervene in exploratory VR environments
4. **Comparison data** showing the relative contribution of content adaptation vs behavioral adaptation

### Target Venues
| Venue | Deadline | Type | Why |
|---|---|---|---|
| ACM CHI 2027 | Sep 2026 | Conference (top-tier HCI) | Novel VR + AI agent + adaptive behavior |
| ACM IUI 2027 | Oct 2026 | Conference (top adaptive UI) | Perfect fit: intelligent user interfaces |
| Int'l J. Human-Computer Studies | Rolling | Q1 Journal | Thorough study with behavioral data |
| IEEE VR 2027 | ~Nov 2026 | Conference (top VR) | VR-specific contribution |
| Computers & Education | Rolling | Q1 Journal | If framing around museum learning |
