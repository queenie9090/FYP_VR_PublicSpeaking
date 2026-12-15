using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using UnityEngine.UI;
using UnityEngine.SceneManagement;
using TMPro;
using UnityEngine.XR.Management;
using UnityEngine.XR.Interaction.Toolkit;
using UnityEngine.XR.Interaction.Toolkit.Interactables;
using UnityEngine.XR.Interaction.Toolkit.Locomotion.Teleportation;

public class InteractionManager : MonoBehaviour
{
    [Header("Sub-Managers")]
    [SerializeField] private OpenAIManager openAIManager;
    [SerializeField] private AudioRecorder audioRecorder;
    [SerializeField] private DialogueUIManager uiManager;
    [SerializeField] private VRPlayerSeating playerSeating;
    [SerializeField] private EyeContactTracker eyeContactTracker;
    [SerializeField] private GestureTracker gestureTracker;
    [SerializeField] private ObjectiveManager objectiveManager;
    [SerializeField] private HintUIController hintUIController;

    [Header("Session Teleportation")]
    [SerializeField] private GameObject teleportAnchorGroup;
    [SerializeField] private BaseTeleportationInteractable[] additionalTeleportTargets = Array.Empty<BaseTeleportationInteractable>();

    [Header("Session Grabbing")]
    [SerializeField] private bool lockGrabsOnSessionStart;

    [Header("Extracted Helper Components")]
    private SessionResultSaver resultSaver;
    private LocomotionController locomotionController;
    private SessionTimer sessionTimer;
    private SpeechInteractionController speechController;
    private ScenarioTransitionController transitionController;
    private HintService hintService;

    [Header("Audio Feedback")]
    [SerializeField] private AudioSource sfxAudioSource;
    [SerializeField] private AudioClip sessionCompletedClip;
    [SerializeField] private AudioClip countdownTickClip;

    [Header("Multi-NPC Setup")]
    [Tooltip("Assign all NPCs available in this scene. Leave size = 1 for single-NPC scenes.")]
    [SerializeField] private List<NPCPersona> roomNPCs = new List<NPCPersona>();
    [SerializeField] private NPCPersona currentActiveNPC;
    [SerializeField] private AudioSource fallbackNpcAudioSource;
    private int currentNPCIndex = 0;

    [Header("NPC Emotion")]
    [SerializeField] private NPCEmotionController npcEmotionController;

    private string previousEmotion = "NEUTRAL";

    [Header("UI Controls")]
    [SerializeField] private GameObject startConfigPanel;
    [SerializeField] private GameObject countdownTimerPanel;
    [SerializeField] private TMP_Text countdownTimerText;
    [SerializeField] private float preSessionCountdownSeconds = 5f;
    [SerializeField] private GameObject emotionPanel;
    [Tooltip("Overhead indicators with a fixed NPC source, shown during the session.")]
    [SerializeField] private GameObject[] npcEmotionPanels = System.Array.Empty<GameObject>();
    [SerializeField] private GameObject viewNPCFaceButton;
    [SerializeField] private Button startSessionButton;
    [SerializeField] private Button exitButton;
    [SerializeField] private ScenarioBriefingUI[] scenarioBriefingPanels;
    [SerializeField] private GameObject exitSessionPanel;


    [Header("Navigation")]
    [SerializeField] private string defaultDashboardScene = "DashboardScene";

    private ScenarioConfig activeConfig;
    private List<DialogueTurn> conversationHistory = new List<DialogueTurn>();
    private bool isSessionActive = false;
    private bool sessionLocomotionLocked;
    private XRInteractionManager[] sessionGrabManagers;
    private XRGrabInteractable npcFacePanelGrab;
    private bool sceneComponentsReady;
    private bool speechRecoveryPending;
    private bool isSavingSession = false;
    private bool sessionSaveFailed;
    private bool closeSessionPending;
    private string sessionSaveOwner;

    private int totalFillerWordsDetected = 0;
    private bool leaveAfterSessionEnds = false;
    private WarningPanelManager sessionHandoffPanel;
    private const float SessionHandoffSeconds = 3f;
    private string sessionCompletionStatus = "Completed";
    private Coroutine initiationCoroutine;
    private Coroutine activeSpeechLoopCoroutine;
    private Coroutine activeRecordingCoroutine;

    private void Awake()
    {
        if (startSessionButton != null)
            startSessionButton.onClick.AddListener(OnUserConfirmedStart);
    }

    private void OnDestroy()
    {
        if (startSessionButton != null)
            startSessionButton.onClick.RemoveListener(OnUserConfirmedStart);

        if (sessionGrabManagers != null)
        {
            foreach (var manager in sessionGrabManagers)
                if (manager != null) manager.interactableRegistered -= OnSessionGrabRegistered;
        }
    }

    private void Start()
    {
        if (exitSessionPanel != null)
        {
            var cue = exitSessionPanel.GetComponent<ExitConfirmationCue>();
            if (cue == null) cue = exitSessionPanel.AddComponent<ExitConfirmationCue>();
            cue.Configure(sfxAudioSource, sessionCompletedClip);
        }
        EnsureHelpersExist();
        // Hands off OpenXR editor init to ScenarioTransitionController
        transitionController.InitializeXRForEditor(this, InitializeSceneComponents);
    }

    private void InitializeSceneComponents()
    {
        Debug.Log("[InteractionManager] InitializeSceneComponents ran");
        InitScenarioConfig();

        EnsureHelpersExist();

        sceneComponentsReady = true;

        SetLocomotionEnabled(true);

        TutorialPanelManager tutorialManager = FindObjectOfType<TutorialPanelManager>();
        if (tutorialManager != null)
        {
            string modeStr = UserSession.InputMode;
            InputMode mode = (!string.IsNullOrEmpty(modeStr) && modeStr.Contains("Hand"))
                ? InputMode.HandTracking
                : InputMode.Controller;

            tutorialManager.InitializeForInputMode(mode);
        }

        if (eyeContactTracker != null && roomNPCs != null)
        {
            eyeContactTracker.SetTargetNPCs(roomNPCs);
        }

        if (roomNPCs != null && roomNPCs.Count > 0)
        {
            SelectActiveNPC(roomNPCs[0]);
        }

        //if (exitButton != null) exitButton.onClick.AddListener(ExitSession);

        if (hintUIController == null)
            hintUIController = FindObjectOfType<HintUIController>();


        if (startSessionButton != null)
        {
            if (uiManager != null) uiManager.SetStatus("Press 'Start Conversation' to begin.");
        }
    }

    private void EnsureHelpersExist()
    {
        if (resultSaver == null) resultSaver = GetComponent<SessionResultSaver>() ?? gameObject.AddComponent<SessionResultSaver>();
        if (locomotionController == null) locomotionController = GetComponent<LocomotionController>() ?? gameObject.AddComponent<LocomotionController>();
        if (sessionTimer == null) sessionTimer = GetComponent<SessionTimer>() ?? gameObject.AddComponent<SessionTimer>();

        if (speechController == null)
        {
            speechController = GetComponent<SpeechInteractionController>() ?? gameObject.AddComponent<SpeechInteractionController>();
            speechController.InitializeDependencies(openAIManager, audioRecorder, uiManager);
        }

        if (transitionController == null) transitionController = GetComponent<ScenarioTransitionController>() ?? gameObject.AddComponent<ScenarioTransitionController>();

        if (hintService == null)
        {
            hintService = GetComponent<HintService>() ?? gameObject.AddComponent<HintService>();
            hintService.Initialize(openAIManager);
        }

        if (hintUIController == null)
            hintUIController = FindObjectOfType<HintUIController>();
    }

    public void SetLocomotionEnabled(bool enabled)
    {
        if (locomotionController == null)
            locomotionController = GetComponent<LocomotionController>() ?? gameObject.AddComponent<LocomotionController>();

        locomotionController.SetLocomotionEnabled(enabled && !sessionLocomotionLocked);
    }

    private void SetSessionLocomotionLocked(bool locked)
    {
        if (sessionLocomotionLocked == locked) return;

        sessionLocomotionLocked = locked;
        SetLocomotionEnabled(!locked);

        if (teleportAnchorGroup != null)
            teleportAnchorGroup.SetActive(!locked);

        foreach (var target in additionalTeleportTargets)
        {
            if (target != null)
                target.enabled = !locked;
        }
    }

    private void LockSessionGrabs()
    {
        if (!lockGrabsOnSessionStart || sessionGrabManagers != null) return;

        sessionGrabManagers = FindObjectsByType<XRInteractionManager>(FindObjectsInactive.Include, FindObjectsSortMode.None);
        foreach (var manager in sessionGrabManagers)
            manager.interactableRegistered += OnSessionGrabRegistered;

        foreach (var root in gameObject.scene.GetRootGameObjects())
        {
            foreach (var grab in root.GetComponentsInChildren<XRGrabInteractable>(true))
                DisableSessionGrab(grab);
        }
    }

    private void OnSessionGrabRegistered(InteractableRegisteredEventArgs args)
    {
        if (args.interactableObject is XRGrabInteractable grab && grab.gameObject.scene == gameObject.scene)
            DisableSessionGrab(grab);
    }

    internal void RegisterNpcFacePanelGrab(XRGrabInteractable grab)
    {
        npcFacePanelGrab = grab;
    }

    private void DisableSessionGrab(XRGrabInteractable grab)
    {
        if (grab == null || !grab.enabled) return;
        if (grab == npcFacePanelGrab || (hintUIController != null && grab.gameObject == hintUIController.HintPanelRoot))
            return;

        bool wasHeld = grab.isSelected;
        grab.enabled = false; // XRI cancels the selection and restores the Rigidbody's drop settings.

        // Clear momentum carried by a held prop at the transition. Ordinary physics can continue.
        if (wasHeld && grab != null && grab.TryGetComponent<Rigidbody>(out var body) && !body.isKinematic)
        {
            body.linearVelocity = Vector3.zero;
            body.angularVelocity = Vector3.zero;
        }
    }

    private void InitScenarioConfig()
    {
        string currentSceneName = SceneManager.GetActiveScene().name;
        bool isTutorial = UserSession.IsRunningTutorial || currentSceneName == "TutorialScene";

        if (isTutorial)
        {
            activeConfig = new ScenarioConfig
            {
                scenario = "TutorialScene",
                topic = "System Calibration",
                difficulty = "Easy",
                participantRole = "Trainee",
                persona = "VR Guide",
                sessionObjective = "Guide the user to test their microphone. Ask the user to introduce themselves, state their name, and describe how they are feeling today in 1-2 sentences.",
                maxTurnLimit = 2,
                sessionStartSignal = "Start Tutorial"
            };
        }
        else
        {
            activeConfig = UserSession.SelectedScenarioConfig ?? new ScenarioConfig();
        }

        if (scenarioBriefingPanels != null)
        {
            foreach (var briefingUI in scenarioBriefingPanels)
            {
                if (briefingUI != null)
                    briefingUI.SetupBriefing(activeConfig);
            }
        }

        if (!isTutorial && objectiveManager != null)
        {
            objectiveManager.SetPanelActive(true);
        }

        if (countdownTimerPanel != null)
        {
            countdownTimerPanel.SetActive(false);
        }

        SetEmotionPanelsVisible(false);

        if (viewNPCFaceButton != null)
        {
            viewNPCFaceButton.SetActive(false);
        }
    }


    public void OnUserConfirmedStart()
    {
        if (!isActiveAndEnabled || isSavingSession || sessionSaveFailed) return;
        if (isSessionActive) return;
        if (initiationCoroutine != null) return;
        if (!sceneComponentsReady)
        {
            RestoreTutorialStartPanel();
            ShowSpeechProblem("The session is still preparing. Please try again.");
            return;
        }
        if (audioRecorder == null || !audioRecorder.IsMicrophoneAvailable())
        {
            RestoreTutorialStartPanel();
            ShowSpeechProblem("No microphone detected. Connect a microphone, then try again.");
            return;
        }
        Debug.Log("[InteractionManager] OnUserConfirmedStart called");
        if (startSessionButton != null)
            startSessionButton.interactable = false;

        if (startConfigPanel != null)
            startConfigPanel.SetActive(false);

        LockSessionGrabs();

        // 1. Snap player into position FIRST while offsets and transforms are clear
        if (playerSeating != null)
            playerSeating.SnapPlayerToChair();

        // 2. Disable locomotion SECOND so player cannot walk out of the chair
        SetSessionLocomotionLocked(true);

        if (initiationCoroutine != null) StopCoroutine(initiationCoroutine);
        initiationCoroutine = StartCoroutine(HandsFreeSessionInitiationRoutine());
    }

    private IEnumerator HandsFreeSessionInitiationRoutine()
    {
        int totalSeconds = Mathf.Max(1, Mathf.CeilToInt(preSessionCountdownSeconds));

        if (countdownTimerPanel != null)
            countdownTimerPanel.SetActive(true);

        if (uiManager != null)
            uiManager.SetStatus("Get ready...");

        for (int i = totalSeconds; i > 0; i--)
        {
            if (countdownTimerText != null)
                countdownTimerText.text = i.ToString();

            if (countdownTickClip != null && sfxAudioSource != null)
                sfxAudioSource.PlayOneShot(countdownTickClip);

            yield return new WaitForSeconds(1.0f);
        }

        if (countdownTimerPanel != null)
            countdownTimerPanel.SetActive(false);

        if (uiManager != null)
            uiManager.SetStatus("Session Started");

        initiationCoroutine = null;
        StartCommunicationSession();
    }

    private void SetEmotionPanelsVisible(bool visible)
    {
        if (emotionPanel != null) emotionPanel.SetActive(visible);
        foreach (var panel in npcEmotionPanels)
            if (panel != null) panel.SetActive(visible);
    }

    private void StartCommunicationSession()
    {
        UserSession.LastSessionEndedBeforeStart = false;
        UserSession.LastSessionAbortReason = "";

        if (IsClassroomPair) SelectActiveNPC(roomNPCs[0]);
        isSessionActive = true;
        if (gameObject.scene.name == "Hall") GetComponent<HallAudienceCelebration>()?.OnSessionStarted();
        sessionSaveFailed = false;
        sessionSaveOwner = null;
        conversationHistory.Clear();
        if (uiManager != null) uiManager.RenderDialogue(conversationHistory);

        ArmTransitDetector transitDetector = FindObjectOfType<ArmTransitDetector>();
        Debug.Log($"[DEBUG] transitDetector found: {transitDetector != null}");
        if (transitDetector != null)
        {
            transitDetector.SetZonesActive(true);
            Debug.Log("[DEBUG] SetZonesActive(true) called");
        }

        if (uiManager != null)
        {
            uiManager.gameObject.SetActive(true);
        }

        if (hintUIController != null)
        {
            hintUIController.SyncInputModeFromUserSession();
            hintUIController.SetDialogueState(true);
        }

        SetEmotionPanelsVisible(true);
        sessionTimer.ResetTimer();
        totalFillerWordsDetected = 0;
        if (viewNPCFaceButton != null) viewNPCFaceButton.SetActive(true);
        previousEmotion = "NEUTRAL";

        NPCEmotionSessionManager.EnsureInstance().StartNewSession();
        sessionCompletionStatus = "Completed";

        if (npcEmotionController != null) npcEmotionController.SetEmotion("NEUTRAL", 0);
        if (eyeContactTracker != null) eyeContactTracker.StartTracking();
        if (gestureTracker != null)
        {
            gestureTracker.ResetTracker();
            gestureTracker.StartTracking();
        }
        if (hintUIController != null) hintUIController.ResetHintCount();
        if (uiManager != null && activeConfig != null) uiManager.InitTurnCounter(activeConfig.maxTurnLimit);

        StartCoroutine(TrackSessionTimerRoutine());
        if (activeSpeechLoopCoroutine != null) StopCoroutine(activeSpeechLoopCoroutine);
        activeSpeechLoopCoroutine = StartCoroutine(HandsFreeSpeechInteractionLoop());
    }

    public IReadOnlyList<NPCPersona> RoomNPCs => roomNPCs;
    public NPCEmotionController CurrentEmotionController => npcEmotionController;
    public bool IsSessionActive => isSessionActive;
    public bool IsPlayerCapturing => audioRecorder != null && audioRecorder.IsCapturing;
    public bool IsNpcSpeechPlaying(NPCEmotionController source) => speechController != null && speechController.IsPlayingSpeechFor(source);
    public bool IsAnyNpcSpeechPlaying => speechController != null && speechController.IsSpeechPlaying;

    private IEnumerator TrackSessionTimerRoutine()
    {
        while (isSessionActive)
        {
            sessionTimer.UpdateElapsedTime(Time.deltaTime);
            uiManager.UpdateTimerDisplay(sessionTimer.ElapsedTimeSeconds);
            yield return null;
        }
    }

    private IEnumerator HandsFreeSpeechInteractionLoop()
    {
        while (isSessionActive)
        {
            AudioSource activeAudio = (currentActiveNPC != null && currentActiveNPC.npcAudioSource != null)
                ? currentActiveNPC.npcAudioSource
                : fallbackNpcAudioSource;

            while (activeAudio != null && activeAudio.isPlaying)
            {
                uiManager.SetStatus($"{currentActiveNPC?.name ?? "NPC"} Speaking...");
                yield return null;
            }

            if (!isSessionActive) yield break;

            int nextTurnNumber = NextTurnNumber();

            string userTranscript = "";
            float speechDuration = 0f, silenceDuration = 0f;
            int historyCountBeforeCapture = conversationHistory.Count;
            bool captureDone = false;
            bool fatalError = false;

            yield return StartCoroutine(speechController.CaptureUserTurnWithRetriesRoutine(
                conversationHistory,
                fillers => totalFillerWordsDetected += fillers,
                (transcript, sDuration, silDuration) => {
                    userTranscript = transcript;
                    speechDuration = sDuration;
                    silenceDuration = silDuration;
                    captureDone = true;
                },
                () => {
                    fatalError = true;
                    captureDone = true;
                },
                onListeningAttemptStarted: () => SetNPCBodyActivity(NPCBodyActivity.LISTENING, nextTurnNumber),
                shouldCancel: () => !isSessionActive
            ));

            if (!isSessionActive) yield break;
            if (fatalError || !captureDone)
            {
                EnterSpeechRecovery(speechController.LastCaptureError);
                activeSpeechLoopCoroutine = null;
                yield break;
            }

            if (conversationHistory.Count > historyCountBeforeCapture && conversationHistory[conversationHistory.Count - 1].speaker == "User")
                conversationHistory[conversationHistory.Count - 1].turnNumber = nextTurnNumber;
            sessionTimer.RecordTurnDurations(speechDuration, silenceDuration);
            yield return ProcessLLMTurnRoutine(userTranscript);
        }
    }

    private IEnumerator ProcessLLMTurnRoutine(string userTranscript)
    {
        // If speech was blank/silent, pass explicit silence context to LLM so PromptBuilder's Silence rule activates
        string formattedTranscript = string.IsNullOrWhiteSpace(userTranscript)
            ? "[Silence / No Response Provided]"
            : userTranscript;

        uiManager.SetStatus("NPC Thinking...");
        //int turnCounter = (conversationHistory.Count / 2) + 1;
        int turnCounter = NextTurnNumber() - 1;
        int expectedTurnNumber = turnCounter + 1;
        SetNPCBodyActivity(NPCBodyActivity.THINKING, expectedTurnNumber);

        LLMResponse response = null;
        bool hallAudienceReactions = SceneManager.GetActiveScene().name == "Hall";
        HallNPCRealismScreen hallScreen = hallAudienceReactions ? GetComponent<HallNPCRealismScreen>() : null;
        NPCEmotionController hallAudienceA = hallScreen != null ? hallScreen.AudienceA : null;
        NPCEmotionController hallAudienceB = hallScreen != null ? hallScreen.AudienceB : null;
        string fallbackEmotion = EmotionIntensityClassifier.IsSupported(previousEmotion)
            ? previousEmotion.Trim().ToUpperInvariant() : "NEUTRAL";
        for (int attempt = 0; attempt < 2; attempt++)
        {
            LLMResponse candidate = null;
            bool llmDone = false;
            bool llmTimedOut = false;
            string multiNpcRoster = hallAudienceReactions ? null : BuildMultiNpcRoster();
            string prompt = PromptBuilder.BuildSystemPrompt(activeConfig, turnCounter, previousEmotion,
                hallAudienceReactions, SafeAudienceEmotion(hallAudienceA), SafeAudienceEmotion(hallAudienceB), multiNpcRoster);
            if (npcEmotionController != null && npcEmotionController.SensitiveEmotionReactions && multiNpcRoster == null)
                prompt += "\nA professional can show happiness at a success, sadness at a loss, anger at a personal insult, nervousness under pressure, or thoughtfulness when weighing alternatives, even while speaking calmly. Respond naturally to the context; routine disagreement alone is insufficient.";
            if (IsClassroomPair || hallAudienceReactions)
                prompt += "\nRe-evaluate each character independently on this turn. A small new cue is enough: encouragement may reassure, a personal loss may sadden, blame may anger, pressure may worry, a dilemma may prompt reflection. Let the newest meaningful cue outweigh the previous mood. Keep the same label when it still fits.";
            if (IsClassroomPair)
                prompt += "\nEither student may speak first. For a single speaker, also include the top-level JSON field listener_emotion with the silent classmate's independent reaction (one supported emotion). Omit it when both speak.";
            if (attempt > 0)
                prompt += "\nReassess the emotion using the participant's actual context. Return one valid JSON response with a supported emotion.";
            StartCoroutine(openAIManager.SendChatRequest(prompt, conversationHistory, formattedTranscript,
                res => { if (!llmTimedOut && !llmDone) { candidate = res; llmDone = true; } },
                err => { if (!llmTimedOut && !llmDone) { Debug.LogError($"[LLM Error] {err}"); llmDone = true; } },
                true, () => this == null || !isSessionActive || llmTimedOut));
            float deadline = Time.realtimeSinceStartup + 55f;
            while (!llmDone && isSessionActive && Time.realtimeSinceStartup < deadline) yield return null;
            if (!isSessionActive) yield break;
            if (!llmDone)
            {
                llmTimedOut = true;
                Debug.LogWarning("[LLM] Request timed out.");
                // Give the cancelled request time to abort before starting a retry.
                yield return null;
            }
            if (candidate == null)
            {
                if (attempt == 0)
                {
                    Debug.LogWarning("[LLM] Response failed; retrying once.");
                    continue;
                }
                break;
            }
            if (IsClassroomPair)
            {
                if (!HasValidClassroomSpeakers(candidate.npc_responses))
                {
                    response = null;
                    Debug.LogWarning("[Classroom] Expected one or two distinct students from the room roster.");
                    continue;
                }
                var firstSpeaker = ResolveSpeaker(candidate.npc_responses[0].speaker_name, currentActiveNPC);
                fallbackEmotion = SafeAudienceEmotion(EmotionSource(firstSpeaker));
            }
            response = candidate;
            if (!EmotionIntensityClassifier.NeedsReassessment(candidate.rawPrimaryEmotion, fallbackEmotion, userTranscript)) break;
            Debug.LogWarning(EmotionIntensityClassifier.IsSupported(candidate.rawPrimaryEmotion)
                ? "[Emotion Validation] Reassessing an emotion change without participant input."
                : "[Emotion Validation] Reassessing an unsupported emotion label.");
            if (attempt == 1)
            {
                response.emotion = fallbackEmotion;
                Debug.LogWarning("[Emotion Validation] Reassessment failed; retaining the previous valid emotion.");
            }
        }
        if (!isSessionActive) yield break;   // session was closed while waiting for the LLM
        if (response == null || response.npc_responses == null || response.npc_responses.Count == 0)
        {
            Debug.LogWarning("[ProcessLLMTurnRoutine] LLM returned null or empty response.");
            uiManager.SetStatus("NPC didn't hear that. Listening...");
            yield return new WaitForSeconds(1.5f);
            yield break;
        }
        if (EmotionIntensityClassifier.NeedsReassessment(response.emotion, fallbackEmotion, userTranscript))
            response.emotion = fallbackEmotion;

        // Check that the response belongs to the expected turn.
        if (response.turn_number != expectedTurnNumber)
        {
            Debug.LogWarning(
                $"Unexpected turn_number: {response.turn_number}. " +
                $"Expected: {expectedTurnNumber}"
            );

            // Correct the number instead of rejecting, so the user's turn is not lost
            response.turn_number = expectedTurnNumber;
        }

        // The first line retains the existing turn-level reassessment and Hall behaviour.
        response.npc_responses[0].emotion = response.emotion;
        NPCPersona primaryNPC = currentActiveNPC;
        bool firstLine = true;
        foreach (var line in response.npc_responses)
        {
            if (!isSessionActive) yield break;
            if (line == null || string.IsNullOrWhiteSpace(line.dialogue)) continue;
            NPCPersona speaker = ResolveSpeaker(line.speaker_name, primaryNPC);
            if (speaker != null && speaker != currentActiveNPC) SelectActiveNPC(speaker);
            string speakerName = speaker != null
                ? (!string.IsNullOrWhiteSpace(speaker.characterName) ? speaker.characterName : speaker.name)
                : "NPC";
            string validatedEmotion = line.emotion;
            if (!EmotionIntensityClassifier.IsSupported(validatedEmotion)) validatedEmotion = "NEUTRAL";
            bool judgeBecameHappy = firstLine && hallScreen != null && npcEmotionController == hallScreen.Judge &&
                validatedEmotion == "HAPPY" && previousEmotion != "HAPPY";
            if (firstLine) previousEmotion = validatedEmotion;
            int emotionIntensity = EmotionIntensityClassifier.Classify(validatedEmotion, userTranscript, line.dialogue,
                IsClassroomPair || hallAudienceReactions || (npcEmotionController != null && npcEmotionController.SensitiveEmotionReactions));
            if (npcEmotionController != null)
            {
                if (IsClassroomPair || hallAudienceReactions)
                    npcEmotionController.ApplyConversationReaction(validatedEmotion, emotionIntensity);
                else npcEmotionController.SetEmotion(validatedEmotion, emotionIntensity);
            }
            if (IsClassroomPair && response.npc_responses.Count == 1)
            {
                var listener = roomNPCs[0] == speaker ? roomNPCs[1] : roomNPCs[0];
                ApplySilentReaction(EmotionSource(listener), response.listener_emotion, userTranscript);
            }
            if (IsClassroomPair)
                RecordClassroomEmotions(expectedTurnNumber, speaker, response.npc_responses.Count == 1);
            else if (hallScreen == null || npcEmotionController != hallScreen.Judge)
                NPCEmotionSessionManager.Instance?.RecordEmotion(expectedTurnNumber, speakerName, validatedEmotion, emotionIntensity);

            if (firstLine && hallAudienceReactions)
            {
                ApplySilentReaction(hallAudienceA, response.audience_a_emotion, userTranscript);
                ApplySilentReaction(hallAudienceB, response.audience_b_emotion, userTranscript);
                if (hallScreen != null)
                {
                    RecordHallEmotion(expectedTurnNumber, "Judge", hallScreen.Judge);
                    RecordHallEmotion(expectedTurnNumber, "Audience Member A", hallAudienceA);
                    RecordHallEmotion(expectedTurnNumber, "Audience Member B", hallAudienceB);
                }
                if (judgeBecameHappy) GetComponent<HallAudienceCelebration>()?.OnJudgeHappy();
            }
            bool startHint = firstLine;
            firstLine = false;
            conversationHistory.Add(new DialogueTurn { speaker = speakerName, dialogue = line.dialogue, turnNumber = expectedTurnNumber });
            uiManager.RenderDialogueWithPartialLatest(conversationHistory, "");
            if (startHint && hintUIController != null) hintUIController.OnNewTurnStarted();
            uiManager.SetStatus("Generating NPC speech...");
            yield return StartCoroutine(speechController.PlayNPCAudioRoutine(
                line.dialogue, speaker, fallbackNpcAudioSource, expectedTurnNumber,
                onPartialTextUpdated: partial => {
                    if (uiManager != null) uiManager.RenderDialogueWithPartialLatest(conversationHistory, partial);
                }, emotion: validatedEmotion, intensity: emotionIntensity));
        }

        if (!isSessionActive) yield break;   // closed during NPC audio (CloseSession already saved)

        bool isFinalTurn = activeConfig != null && expectedTurnNumber >= activeConfig.maxTurnLimit;
        if (isFinalTurn || response.end_conversation)
        {
            if (hallAudienceReactions) GetComponent<HallAudienceCelebration>()?.OnSessionCompleted();
            isSessionActive = false;
            StopMetricCollection();
            CalculateAndSaveResults();
            yield break;
        }

        if (!IsClassroomPair)
        {
            SelectNextNPC();
        }

        uiManager.SetStatus("Recording...");
    }

    private void StopMetricCollection()
    {
        if (eyeContactTracker != null) eyeContactTracker.StopTracking();
        if (gestureTracker != null) gestureTracker.StopTracking();

        ArmTransitDetector det = FindObjectOfType<ArmTransitDetector>();
        if (det != null) det.SetZonesActive(false);
    }

    /// ALGORITHM 7: Hand Gesture Hint Activation Callback Method
    /// Invoked when GestureTracker detects an Open Palm > 1.0s.
    public void TriggerHintActivation()
    {
        if (hintService != null)
        {
            hintService.TriggerHintActivation(isSessionActive, activeConfig, conversationHistory, hintUIController, uiManager);
        }
    }

    public void PrefetchHintForCurrentTurn()
    {
        if (hintService != null)
        {
            hintService.TriggerHintActivation(isSessionActive, activeConfig, conversationHistory, hintUIController, uiManager, isBackgroundPrefetch: true);
        }
    }

    private void CalculateAndSaveResults()
    {
        if (isSavingSession) return;
        // Tutorial is calibration, not a saved training result. Keep its history in
        // memory but do not initialize the shared dashboard/save workflow.
        if (SceneManager.GetActiveScene().name == "TutorialScene")
        {
            SetNPCBodyActivity(NPCBodyActivity.IDLE);
            NPCEmotionSessionManager.Instance?.FinishBodyEventCollection();
            OnSessionCompletedSequence();
            return;
        }
        string currentAuthId = UserSession.AuthClient?.Auth?.CurrentUser?.Id
                    ?? UserSession.AuthClient?.Auth?.CurrentSession?.User?.Id;
        if (sessionSaveFailed && (sessionSaveOwner != UserSession.CurrentUserId || currentAuthId != sessionSaveOwner))
        {
            if (uiManager != null) uiManager.SetStatus("Sign in as the original session owner to retry saving.");
            return;
        }

        if (!sessionSaveFailed) sessionSaveOwner = UserSession.CurrentUserId;
        else if (leaveAfterSessionEnds) ShowSessionExitPreparation();
        isSavingSession = true;
        SetNPCBodyActivity(NPCBodyActivity.IDLE);

        resultSaver.ProcessAndSaveResults(
            activeConfig, conversationHistory, sessionTimer.ElapsedTimeSeconds,
            sessionTimer.TotalSpeakingTimeSeconds, sessionTimer.TotalSilenceTimeSeconds, totalFillerWordsDetected,
            sessionTimer.StartTimestamp,
            eyeContactTracker, gestureTracker, hintUIController, uiManager,
            onComplete: () => {
                if (this == null) return;
                isSavingSession = false;
                sessionSaveFailed = false;
                OnSessionCompletedSequence();
            },
            sessionStatus: sessionCompletionStatus,
            onFailure: error => {
                if (this == null) return;
                isSavingSession = false;
                sessionSaveFailed = true;
                if (sessionHandoffPanel != null) sessionHandoffPanel.HideSessionHandoff();
                if (uiManager != null) uiManager.SetStatus("Save failed. Results retained; exit again to retry.");
                if (exitSessionPanel != null) exitSessionPanel.SetActive(true);
            },
            requireAuthenticatedSave: sessionSaveFailed
        );
    }

    /// <summary>
    /// "Close Session" / "End Conversation" Button: 
    /// Stops dialogue, saves metrics, and leaves the player in the room with the Exit Waypoint ON.
    /// </summary>
    public void CloseSession()
    {
        if (closeSessionPending) return;
        if (sessionSaveFailed && !isSavingSession)
        {
            CalculateAndSaveResults();
            return;
        }
        // GUARD: Prevent re-entry while a save sequence is actively running
        if (isSavingSession)
        {
            Debug.LogWarning("[InteractionManager] CloseSession ignored: Session save already in progress.");
            return;
        }

        speechRecoveryPending = false;
        FindFirstObjectByType<WarningPanelManager>()?.DismissRecovery();

        if (SceneManager.GetActiveScene().name == "Hall") GetComponent<HallAudienceCelebration>()?.StopReactions();

        SetNPCBodyActivity(NPCBodyActivity.IDLE);
        if (speechController != null) speechController.CancelPendingSpeech();
        if (hintService != null) hintService.CancelPendingHints();

        if (activeSpeechLoopCoroutine != null)
        {
            StopCoroutine(activeSpeechLoopCoroutine);
            activeSpeechLoopCoroutine = null;
        }

        if (initiationCoroutine != null)
        {
            StopCoroutine(initiationCoroutine);
            initiationCoroutine = null;
            if (countdownTimerPanel != null) countdownTimerPanel.SetActive(false);
        }

        if (currentActiveNPC != null && currentActiveNPC.npcAudioSource != null)
        {
            currentActiveNPC.npcAudioSource.Stop();
            Animator anim = currentActiveNPC.GetComponent<Animator>();
            if (anim != null) anim.SetBool("IsTalking", false);
        }       

        if (fallbackNpcAudioSource != null)
        {
            fallbackNpcAudioSource.Stop();
        }

        closeSessionPending = true;
        StartCoroutine(FinishClosingSessionRoutine());
    }

    private void ShowSpeechProblem(string message)
    {
        if (uiManager != null) { uiManager.ShowUI(); uiManager.SetStatus(message); }
        var warning = FindFirstObjectByType<WarningPanelManager>();
        if (warning != null)
            warning.ShowWarning(message,
                startSessionButton != null ? startSessionButton.transform as RectTransform : null,
                exitButton != null ? exitButton.transform as RectTransform : null);
    }

    private void EnterSpeechRecovery(string error)
    {
        speechRecoveryPending = true;
        if (audioRecorder != null) audioRecorder.StopRecording();
        ShowRecoveryMessage((error ?? "Speech input failed.") + " Press Retry, or exit to end the session.");
    }

    private void ShowRecoveryMessage(string message)
    {
        if (uiManager != null) { uiManager.ShowUI(); uiManager.SetStatus(message); }
        var warning = FindFirstObjectByType<WarningPanelManager>();
        if (warning != null)
            warning.ShowRecovery(message, startSessionButton, RetrySpeech);
        else
            Debug.LogError("[InteractionManager] Recovery warning panel is unavailable.");
    }

    private void RetrySpeech()
    {
        if (!speechRecoveryPending || !isSessionActive || isSavingSession || activeSpeechLoopCoroutine != null) return;
        if (audioRecorder == null || !audioRecorder.IsMicrophoneAvailable())
        {
            ShowRecoveryMessage("No microphone detected. Connect a microphone, then press Retry, or exit to end the session.");
            return;
        }

        speechRecoveryPending = false;
        FindFirstObjectByType<WarningPanelManager>()?.DismissRecovery();
        if (uiManager != null) uiManager.SetStatus("Retrying speech...");
        activeSpeechLoopCoroutine = StartCoroutine(HandsFreeSpeechInteractionLoop());
    }

    private void RestoreTutorialStartPanel()
    {
        // The tutorial's persistent button callback hides its parent first.
        if (SceneManager.GetActiveScene().name == "TutorialScene" &&
            startSessionButton != null && startSessionButton.transform.parent != null)
            startSessionButton.transform.parent.gameObject.SetActive(true);
    }

    private IEnumerator FinishClosingSessionRoutine()
    {
        // Let the UI render and the audio system begin the cue before the driver closes the microphone.
        yield return new WaitForSecondsRealtime(0.2f);

        if (audioRecorder != null)
        {
            audioRecorder.StopRecording();
        }

        StopMetricCollection();
        closeSessionPending = false;

        SetEmotionPanelsVisible(false);
        if (startConfigPanel != null) startConfigPanel.SetActive(false);

        // Save results only if session is active AND at least one dialogue turn occurred
        if (isSessionActive && conversationHistory != null && conversationHistory.Count > 0)
        {
            sessionCompletionStatus = "Incomplete"; // User ended chat early
            isSessionActive = false;
            CalculateAndSaveResults();
        }
        else
        {
            // Leaving after an already completed conversation must not replace
            // its result with the dashboard's "no session started" state.
            if (conversationHistory == null || conversationHistory.Count == 0)
            {
                UserSession.LastSessionEndedBeforeStart = true;
                UserSession.LastSessionAbortReason = "Session ended early before any conversation took place. No metrics were recorded.";
            }
            if (uiManager != null) uiManager.SetStatus("Chat ended.");
            isSessionActive = false;
            OnSessionCompletedSequence();
        }
    }

    /// <summary>
    /// "Exit Session" Button: Finishes the session and hands off to the dashboard.
    /// </summary>
    public void ExitSession()
    {
        if (isExiting) return;
        leaveAfterSessionEnds = true;
        if (sessionSaveFailed) { CalculateAndSaveResults(); return; }
        ShowSessionExitPreparation();
        // The existing completion callback will navigate after preparation finishes.
        if (isSavingSession) return;
        CloseSession();
    }

    private void OnSessionCompletedSequence()
    {
        isSessionActive = false;
        isSavingSession = false;

        if (SceneManager.GetActiveScene().name == "TutorialScene")
            NPCEmotionSessionManager.Instance?.FinishBodyEventCollection();

        if (uiManager != null)
        {
            uiManager.HideTurnCounter();
            uiManager.SetStatus(""); // Clear status text
            uiManager.HideUI();
        }

        if (hintUIController != null)
        {
            hintUIController.HideHintCanvas();
            hintUIController.SetDialogueState(false);   // stops "Generating AI hint..." hanging after the session
        }

        if (audioRecorder != null)
        {
            audioRecorder.StopRecording();
        }

        SetEmotionPanelsVisible(false);

        if (viewNPCFaceButton != null)
        {
            viewNPCFaceButton.SetActive(false);
        }

        if (startConfigPanel != null)
        {
            startConfigPanel.SetActive(false);
        }

        if (objectiveManager != null)
        {
            objectiveManager.EnableExitWaypointOnly();
        }

        SetSessionLocomotionLocked(false);

        bool isTutorial = UserSession.IsRunningTutorial;

        if (uiManager != null)
        {
            uiManager.HideTurnCounter();
        }

        if (leaveAfterSessionEnds)
        {
            leaveAfterSessionEnds = false;
            ExecuteSceneTransition();
        }
        else
        {
            if (exitSessionPanel != null)
            {
                exitSessionPanel.SetActive(true); // Pops up the exit panel in VR space
            }
        }
    }

    private bool isExiting = false;

    // Call this method when the player interacts with or walks into the Exit Door / Zone
    public void ExecuteSceneTransition()
    {
        if (isExiting) return;
        // Exit controls and door triggers must not bypass the session-ending path.
        if (isSessionActive || isSavingSession || sessionSaveFailed || initiationCoroutine != null)
        {
            ExitSession();
            return;
        }

        // If the player walked out the exit door without ever starting a session
        if (conversationHistory == null || conversationHistory.Count == 0)
        {
            UserSession.LastSessionEndedBeforeStart = true;
            UserSession.LastSessionAbortReason = "Session ended early before starting. No session data was saved.";
        }

        isExiting = true;
        if (exitSessionPanel != null) exitSessionPanel.SetActive(false);
        StartCoroutine(ExecuteSceneTransitionRoutine());
    }

    private IEnumerator ExecuteSceneTransitionRoutine()
    {
        while (isSavingSession)
        {
            if (uiManager != null) uiManager.SetStatus("Saving progress... Please wait.");
            yield return new WaitForSeconds(0.5f);
        }
        isSessionActive = false;

        if (ShowSessionExitHandoff("<b>Session ended</b>\n<size=80%>You can take off your headset now.\nContinue on the PC.</size>", notify: true))
            yield return new WaitForSecondsRealtime(SessionHandoffSeconds);

        yield return transitionController.ExecuteSceneTransitionRoutine(activeConfig, uiManager);
    }

    private void ShowSessionExitPreparation()
    {
        if (exitSessionPanel != null) exitSessionPanel.SetActive(false);
        ShowSessionExitHandoff("<b>Session ended</b>\nPreparing your results...");
    }

    private bool ShowSessionExitHandoff(string message, bool notify = false)
    {
        if (UserSession.IsRunningTutorial || SceneManager.GetActiveScene().name == "TutorialScene" ||
            activeConfig?.scenario == "TutorialScene") return false;

        if (sessionHandoffPanel == null)
            sessionHandoffPanel = FindFirstObjectByType<WarningPanelManager>();
        return sessionHandoffPanel != null && sessionHandoffPanel.ShowSessionHandoff(message, notify);
    }

    private static string SafeAudienceEmotion(NPCEmotionController audience)
    {
        return audience != null && EmotionIntensityClassifier.IsSupported(audience.currentEmotion)
            ? audience.currentEmotion.Trim().ToUpperInvariant() : "NEUTRAL";
    }

    private static void RecordHallEmotion(int turn, string name, NPCEmotionController source)
    {
        if (source != null && source.isActiveAndEnabled)
            NPCEmotionSessionManager.Instance?.RecordEmotion(turn, name, source.currentEmotion, source.emotionIntensity);
    }

    private void ApplySilentReaction(NPCEmotionController audience, string rawEmotion, string participantText)
    {
        if (audience == null || !audience.isActiveAndEnabled || audience == npcEmotionController)
            return;
        if (!EmotionIntensityClassifier.TryClassifyHallAudience(rawEmotion, participantText, out string emotion, out int intensity))
        {
            Debug.Log("[NPC Emotion] Listener reaction unavailable; current emotion retained.");
            return;
        }
        audience.ApplyConversationReaction(emotion, intensity);
    }

    public void SelectActiveNPC(NPCPersona targetNPC)
    {
        if (targetNPC == null) return;
        SetNPCBodyActivity(NPCBodyActivity.IDLE);
        currentActiveNPC = targetNPC;
        var targetEmotion = targetNPC.GetComponentInParent<NPCEmotionController>() ??
            targetNPC.GetComponentInChildren<NPCEmotionController>();
        npcEmotionController = targetEmotion;
        if (emotionPanel != null)
        {
            var indicator = emotionPanel.GetComponentInChildren<NPCEmotionIndicatorUI>(true);
            if (indicator != null) indicator.SetEmotionSource(targetEmotion);
        }
        if (targetEmotion == null)
            Debug.LogWarning("[InteractionManager] Selected NPC has no emotion controller.", targetNPC);

        if (eyeContactTracker != null && (roomNPCs == null || roomNPCs.Count <= 1))
        {
            if (targetNPC.facialCollider != null)
                eyeContactTracker.SetTargetFacialCollider(targetNPC.facialCollider);

            eyeContactTracker.SetEyeContactIcon(targetNPC.eyeContactIcon);
        }

        if (roomNPCs.Contains(targetNPC))
        {
            currentNPCIndex = roomNPCs.IndexOf(targetNPC);
        }
    }

    private bool IsClassroomPair => gameObject.scene.name == "Classroom" && roomNPCs != null &&
        roomNPCs.Count == 2 && roomNPCs[0] != null && roomNPCs[1] != null;

    private bool HasValidClassroomSpeakers(List<NPCTurnLine> lines)
    {
        if (lines == null || lines.Count < 1 || lines.Count > 2) return false;
        var seen = new HashSet<NPCPersona>();
        foreach (var line in lines)
        {
            if (line == null) return false;
            var fallback = lines.Count == 1 && string.IsNullOrWhiteSpace(line.speaker_name) ? currentActiveNPC : null;
            var speaker = ResolveSpeaker(line.speaker_name, fallback);
            if (speaker == null || !seen.Add(speaker)) return false;
        }
        return true;
    }

    private static NPCEmotionController EmotionSource(NPCPersona npc) =>
        npc.GetComponentInParent<NPCEmotionController>() ?? npc.GetComponentInChildren<NPCEmotionController>();

    private void RecordClassroomEmotions(int turn, NPCPersona speaker, bool includeListener)
    {
        foreach (var npc in roomNPCs)
        {
            if (npc != speaker && !includeListener) continue;
            var source = EmotionSource(npc);
            if (source == null) continue;
            NPCEmotionSessionManager.Instance?.RecordEmotion(turn, npc.characterName,
                source.currentEmotion, source.emotionIntensity, npc == speaker ? null : "Listening");
        }
    }

    public void SelectNextNPC()
    {
        if (roomNPCs == null || roomNPCs.Count <= 1) return;
        currentNPCIndex = (currentNPCIndex + 1) % roomNPCs.Count;
        SelectActiveNPC(roomNPCs[currentNPCIndex]);
    }

    private int NextTurnNumber()
    {
        int completed = 0;
        foreach (var turn in conversationHistory)
            if (turn != null && turn.speaker != "User")
                completed = Math.Max(completed, turn.turnNumber > 0 ? turn.turnNumber : completed + 1);
        return completed + 1;
    }

    private NPCPersona ResolveSpeaker(string name, NPCPersona fallback)
    {
        if (!string.IsNullOrWhiteSpace(name) && roomNPCs != null)
            foreach (var npc in roomNPCs)
                if (npc != null && (string.Equals(npc.characterName, name.Trim(), StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(npc.name, name.Trim(), StringComparison.OrdinalIgnoreCase))) return npc;
        return fallback;
    }

    private string BuildMultiNpcRoster()
    {
        if (roomNPCs == null || roomNPCs.Count <= 1) return null;

        var lines = new List<string>();
        int index = 1;
        foreach (var npc in roomNPCs)
        {
            if (npc == null) continue;
            string npcName = !string.IsNullOrWhiteSpace(npc.characterName) ? npc.characterName : npc.name;
            var emotionCtrl = npc.GetComponentInParent<NPCEmotionController>() ?? npc.GetComponentInChildren<NPCEmotionController>();
            string prevEmo = SafeAudienceEmotion(emotionCtrl); // Reuses your existing safe emotion helper!
            lines.Add($"{index++}. Name: {npcName} | Role: {activeConfig.persona} | Previous Emotion: {prevEmo}");
        }

        return lines.Count > 1 ? string.Join("\n", lines) : null;
    }

    private void SetNPCBodyActivity(NPCBodyActivity activity, int turnNumber = 0)
    {
        NPCEmotionSessionManager.Instance?.SetRealismContext(npcEmotionController,
            currentActiveNPC != null ? currentActiveNPC.name : null, activity.ToString(), turnNumber);
        if (currentActiveNPC != null)
        {
            currentActiveNPC.GetComponentInParent<NPCBodyAnimation>()?.SetActivity(activity, turnNumber);
            currentActiveNPC.GetComponentInParent<NPCEyeContactController>()?.SetActivity(activity);
        }
    }
}
