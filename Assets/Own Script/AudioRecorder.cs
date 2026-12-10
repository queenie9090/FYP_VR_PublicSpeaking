using System;
using System.Collections;
using UnityEngine;
using TMPro;
using Unity.Profiling;

public class AudioRecorder : MonoBehaviour
{
    private const double CaptureStallSeconds = 1.0;
    private const int VoiceWindowFrames = 128;
    private static readonly ProfilerMarker MicStartMarker = new ProfilerMarker("Voice.MicrophoneStart");
    private static readonly ProfilerMarker MicStopMarker = new ProfilerMarker("Voice.MicrophoneStop");
    private static readonly ProfilerMarker WavMarker = new ProfilerMarker("Voice.WavConversion");

    [SerializeField] private MicrophoneVolumeMeter micVolumeMeter;

    [Header("Optional UI Microphone Selector")]
    [Tooltip("Assign a TMP_Dropdown if you want users to pick their microphone in UI. Leave empty to use default/saved mic.")]
    [SerializeField] private TMP_Dropdown micDropdown;

    [Header("Recording Timers")]
    [Tooltip("Minimum seconds to keep recording even if no speech is detected yet.")]
    [SerializeField] private float minRecordDuration = 2.0f;

    [Tooltip("Seconds of silence allowed BEFORE the user starts speaking.")]
    [SerializeField] private float initialSilenceTimeout = 4.0f;

    [Tooltip("Seconds of silence allowed AFTER the user speaks before ending the turn.")]
    [SerializeField] private float trailingSilenceTimeout = 1.8f;

    [Tooltip("Maximum recording length per attempt.")]
    [SerializeField] private float maxAllowedDuration = 60.0f;

    [Header("Voice Activity Detection")]
    [SerializeField] private float loudnessThreshold = 0.003f;

    private bool stopRequested = false;
    private string activeMicDevice = null;
    private MicrophoneCapture sessionCapture;
    private bool captureInProgress;
    private bool captureReady;
    private bool microphoneChangeRequested;
    public bool IsCapturing => captureReady && sessionCapture?.IsRecording == true;
    internal int MicrophonePosition => sessionCapture?.Position ?? -1;
    private string userSelectedMic = null;
    private string[] displayedMicDevices = Array.Empty<string>();
    public string ActiveMicrophoneDevice => activeMicDevice;
    public string SelectedMicrophoneDevice => userSelectedMic;

    private void OnEnable()
    {
        RefreshMicrophoneDropdown();
    }

    private void OnDisable()
    {
        if (micDropdown != null)
            micDropdown.onValueChanged.RemoveListener(OnMicDropdownChanged);
        StopRecording();
    }

    /// <summary>
    /// Populates the UI dropdown with all connected microphones and restores the user's saved choice.
    /// </summary>
    public void RefreshMicrophoneDropdown()
    {
        ResolveMicrophoneDevice(refreshDropdown: true);
    }

    private void UpdateMicrophoneDropdown(string[] devices, int selectedIndex)
    {
        if (micDropdown == null) return;

        micDropdown.onValueChanged.RemoveListener(OnMicDropdownChanged);
        displayedMicDevices = devices;
        AudioAndVoiceSettingsManager.PopulateMicrophoneDropdown(micDropdown, devices, selectedIndex);
        micDropdown.onValueChanged.AddListener(OnMicDropdownChanged);
    }

    private void OnMicDropdownChanged(int index)
    {
        if (index < 0 || index >= displayedMicDevices.Length) return;
        SetSelectedMicrophone(displayedMicDevices[index]);
    }

    /// <summary>
    /// Call from any UI or settings script to set and persist the user's preferred microphone.
    /// </summary>
    public void SetSelectedMicrophone(string deviceName)
    {
        userSelectedMic = deviceName;
        AudioAndVoiceSettingsManager.SaveMicrophoneSelection(deviceName);
        if (!string.IsNullOrEmpty(activeMicDevice) &&
            !string.Equals(activeMicDevice, deviceName, StringComparison.OrdinalIgnoreCase))
        {
            if (captureInProgress)
                microphoneChangeRequested = true;
            else
                ReleaseSessionCapture();
        }
        Debug.Log($"[AudioRecorder] User selected microphone: '{deviceName}'");
    }

    private string ResolveMicrophoneDevice(bool refreshDropdown = false)
    {
        string[] devices = VoiceMicTrace.Devices() ?? Array.Empty<string>();
        // Refresh the preference in case Settings changed since this component was enabled.
        userSelectedMic = AudioAndVoiceSettingsManager.GetSavedMicrophone();
        int selectedIndex = AudioAndVoiceSettingsManager.ResolveMicrophoneIndex(devices, userSelectedMic);
        if (refreshDropdown)
            UpdateMicrophoneDropdown(devices, selectedIndex);

        return selectedIndex >= 0 ? devices[selectedIndex] : null;
    }

    // This checks availability without opening or interrupting a microphone.
    public bool IsMicrophoneAvailable()
    {
        try { return !string.IsNullOrEmpty(ResolveMicrophoneDevice()); }
        catch (Exception ex)
        {
            Debug.LogWarning("[AudioRecorder] Unable to check microphone availability: " + ex.Message);
            return false;
        }
    }

    public void RequestStopRecording()
    {
        stopRequested = true;
    }

    public IEnumerator RecordUserSpeechRoutine(Action<byte[], float, float> onRecordingComplete,
        Action<float, float> onProgress = null, Action onReady = null, Action onPreparing = null)
    {
        bool restart;
        do
        {
            restart = false;
            yield return RecordUserSpeechAttempt(onRecordingComplete, onProgress, onReady, onPreparing, () => restart = true);
        } while (restart);
    }

    private IEnumerator RecordUserSpeechAttempt(Action<byte[], float, float> onRecordingComplete,
        Action<float, float> onProgress, Action onReady, Action onPreparing, Action onDeviceChanged)
    {
        stopRequested = false;
        microphoneChangeRequested = false;
        onPreparing?.Invoke();
        string requestedDevice = null;
        try { requestedDevice = ResolveMicrophoneDevice(refreshDropdown: true); }
        catch (Exception ex) { Debug.LogWarning("[AudioRecorder] Could not check microphones: " + ex.Message); }

        if (string.IsNullOrEmpty(requestedDevice))
        {
            ReleaseSessionCapture();
            Debug.LogWarning("[AudioRecorder] No valid microphone device found!");
            onRecordingComplete?.Invoke(null, 0f, 0f);
            yield break;
        }

        if (!string.IsNullOrEmpty(userSelectedMic) &&
            !string.Equals(requestedDevice, userSelectedMic, StringComparison.OrdinalIgnoreCase))
        {
            Debug.LogWarning($"[AudioRecorder] Selected microphone '{userSelectedMic}' is unavailable; using '{requestedDevice}'.");
        }

        bool reuse = sessionCapture != null && string.Equals(activeMicDevice, requestedDevice, StringComparison.OrdinalIgnoreCase)
            && sessionCapture.IsRecording;
        if (!reuse)
        {
            ReleaseSessionCapture();
            activeMicDevice = requestedDevice;
            Debug.Log($"[AudioRecorder] Opening session microphone: '{activeMicDevice}'");
            int bufferSeconds = Mathf.Max(1, Mathf.CeilToInt(maxAllowedDuration) + 2);
            try
            {
                using (MicStartMarker.Auto())
                    sessionCapture = MicrophoneCapture.Open(activeMicDevice, bufferSeconds, MicrophoneCapture.SpeechSampleRate);
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[AudioRecorder] The microphone could not start: " + ex.Message);
                sessionCapture = null;
            }
        }
        var recordedCapture = sessionCapture;
        if (recordedCapture == null)
        {
            Debug.LogWarning("[AudioRecorder] The microphone could not start recording.");
            ReleaseSessionCapture();
            onRecordingComplete?.Invoke(null, 0f, 0f);
            yield break;
        }

        captureInProgress = true;
        // A newly opened recording starts at zero; a reused ring starts at its current write position.
        int startPosition = reuse ? recordedCapture.Position : 0;
        if (startPosition < 0 || startPosition >= recordedCapture.Frames)
        {
            captureInProgress = false;
            Debug.LogError("[AudioRecorder] Microphone returned an invalid starting position.");
            ReleaseSessionCapture();
            onRecordingComplete?.Invoke(null, 0f, 0f);
            yield break;
        }
        // A listed or open endpoint may still be waiting for its first samples.
        double readyDeadline = Time.realtimeSinceStartupAsDouble +
            (reuse ? CaptureStallSeconds : MicrophoneCapture.StartupTimeoutSeconds);
        int readyPosition = -1;
        while (sessionCapture == recordedCapture && !stopRequested && !microphoneChangeRequested)
        {
            bool recording = recordedCapture.IsRecording;
            if (recording)
            {
                int position = recordedCapture.Position;
                if (position >= 0 && position < recordedCapture.Frames && position != startPosition)
                {
                    readyPosition = position;
                    break;
                }
            }
            if ((reuse && !recording) || recordedCapture.Error != null || Time.realtimeSinceStartupAsDouble >= readyDeadline) break;
            yield return null;
        }
        if (sessionCapture != recordedCapture)
        {
            onRecordingComplete?.Invoke(null, 0f, 0f);
            yield break;
        }
        if (microphoneChangeRequested && !stopRequested)
        {
            RestartForSelectedMicrophone(onDeviceChanged);
            yield break;
        }
        if (readyPosition < 0)
        {
            if (!stopRequested)
                Debug.LogWarning($"[AudioRecorder] Microphone '{activeMicDevice}' failed to start: {recordedCapture.Error ?? "no samples received"}.");
            CloseCapture();
            onRecordingComplete?.Invoke(null, 0f, 0f);
            yield break;
        }

        // Keep the samples already written, without charging driver warm-up against the ring's duration.
        double captureStarted = Time.realtimeSinceStartupAsDouble -
            (double)FramesSince(startPosition, readyPosition, recordedCapture.Frames) / recordedCapture.SampleRate;
        captureReady = true;
        if (micVolumeMeter != null)
            micVolumeMeter.SetCapture(recordedCapture);
        onReady?.Invoke();

        float recordStartTime = Time.time;
        float firstSpeechTime = -1f;
        bool hasDetectedSpeech = false;

        float silenceTimer = 0.0f;
        float pauseDuration = 0.0f;
        float totalRecordingTimer = 0.0f;
        float[] sampleBuffer = new float[VoiceWindowFrames * recordedCapture.Channels];
        int lastAdvancingPosition = readyPosition;
        double lastAdvanceTime = Time.realtimeSinceStartupAsDouble;
        // Higher sensitivity means quieter speech can cross the detection threshold.
        // A value of 1 preserves the original threshold; zero remains a usable minimum.
        float sensitivity = Mathf.Max(0.1f, PlayerPrefs.GetFloat(AudioAndVoiceSettingsManager.KEY_MIC_SENS, 1f));
        float effectiveThreshold = loudnessThreshold / sensitivity;

        var pollDelay = new WaitForSecondsRealtime(0.1f);
        while (sessionCapture == recordedCapture && totalRecordingTimer < maxAllowedDuration && !stopRequested && !microphoneChangeRequested)
        {
            yield return pollDelay;
            if (sessionCapture != recordedCapture || stopRequested || microphoneChangeRequested) break;

            double now = Time.realtimeSinceStartupAsDouble;
            if (Time.timeScale == 0f)
            {
                lastAdvanceTime = now;
                continue;
            }
            totalRecordingTimer += 0.1f;
            onProgress?.Invoke(totalRecordingTimer, maxAllowedDuration);

            bool recording = recordedCapture.IsRecording;
            int currentMicPos = recording ? recordedCapture.Position : -1;
            bool validPosition = currentMicPos >= 0 && currentMicPos < recordedCapture.Frames;
            bool advanced = validPosition && currentMicPos != lastAdvancingPosition;
            if (advanced)
            {
                lastAdvancingPosition = currentMicPos;
                lastAdvanceTime = now;
            }
            if (!recording || now - lastAdvanceTime >= CaptureStallSeconds)
            {
                Debug.LogWarning($"[AudioRecorder] Microphone '{activeMicDevice}' stopped advancing during capture: {recordedCapture.Error ?? "no new samples"}.");
                CloseCapture();
                onRecordingComplete?.Invoke(null, 0f, 0f);
                yield break;
            }

            // Count the last window of fresh audio even when it straddles the end of the clip.
            if (advanced && TryGetVoiceWindowStart(startPosition, currentMicPos, recordedCapture.Frames, out int micPos) &&
                recordedCapture.Read(sampleBuffer, micPos))
            {
                float sum = 0f;
                for (int i = 0; i < sampleBuffer.Length; i++) sum += Mathf.Abs(sampleBuffer[i]);
                bool heardVoice = sum / sampleBuffer.Length > effectiveThreshold;
                if (heardVoice)
                {
                    if (hasDetectedSpeech)
                    {
                        // A pause belongs to the answer only when speech resumes after it.
                        pauseDuration += silenceTimer;
                    }
                    else
                    {
                        hasDetectedSpeech = true;
                        firstSpeechTime = Time.time;
                    }

                    silenceTimer = 0f;
                }
                else
                {
                    silenceTimer += 0.1f;
                }
            }

            // Never cut off during the minimum grace window
            if (totalRecordingTimer >= minRecordDuration)
            {
                float activeSilenceLimit = hasDetectedSpeech ? trailingSilenceTimeout : initialSilenceTimeout;
                if (silenceTimer >= activeSilenceLimit)
                {
                    Debug.Log($"[AudioRecorder] Stopping recording (hasDetectedSpeech={hasDetectedSpeech}, silence={silenceTimer:F1}s, total={totalRecordingTimer:F1}s).");
                    break;
                }
            }
        }

        if (sessionCapture != recordedCapture)
        {
            onRecordingComplete?.Invoke(null, 0f, 0f);
            yield break;
        }
        if (microphoneChangeRequested && !stopRequested)
        {
            RestartForSelectedMicrophone(onDeviceChanged);
            yield break;
        }

        int lastMicPosition = recordedCapture.Position;
        bool deviceStillRecording = recordedCapture.IsRecording;
        captureReady = false;

        if (micVolumeMeter != null)
            micVolumeMeter.SetCapture(null);

        if (!deviceStillRecording)
        {
            Debug.LogWarning("[AudioRecorder] Microphone stopped during capture; closing the stale session.");
            CloseCapture();
            onRecordingComplete?.Invoke(null, 0f, 0f);
            yield break;
        }

        float endTime = Time.time;
        float initialSilenceDuration = hasDetectedSpeech
            ? Mathf.Max(0f, firstSpeechTime - recordStartTime)
            : (endTime - recordStartTime);
        float reportedSilenceDuration = initialSilenceDuration + pauseDuration;
        float speechDuration = hasDetectedSpeech
            ? Mathf.Max(0f, endTime - firstSpeechTime)
            : 0f;

        var conversionTimer = System.Diagnostics.Stopwatch.StartNew();
        // The microphone remains open between turns. GetData wraps at the end of the clip.
        int capturedFrames = lastMicPosition >= 0 && lastMicPosition < recordedCapture.Frames
            ? FramesSince(startPosition, lastMicPosition, recordedCapture.Frames) : 0;
        double elapsedCapture = Time.realtimeSinceStartupAsDouble - captureStarted;
        if (elapsedCapture >= (double)recordedCapture.Frames / recordedCapture.SampleRate || capturedFrames <= 0)
        {
            Debug.LogWarning("[AudioRecorder] Capture buffer was empty or overwritten; discarding this turn.");
            CloseCapture();
            onRecordingComplete?.Invoke(null, 0f, 0f);
            yield break;
        }
        System.Threading.Tasks.Task<byte[]> conversion = null;
        try
        {
            using (WavMarker.Auto()) conversion = recordedCapture.EncodeTurnAsync(startPosition, capturedFrames);
        }
        catch (Exception ex)
        {
            Debug.LogError("[AudioRecorder] Could not read recorded audio: " + ex.Message);
        }
        if (conversion == null)
        {
            captureInProgress = false;
            onRecordingComplete?.Invoke(null, 0f, 0f);
            yield break;
        }
        while (!conversion.IsCompleted) yield return null;
        if (sessionCapture != recordedCapture)
        {
            onRecordingComplete?.Invoke(null, 0f, 0f);
            yield break;
        }
        if (microphoneChangeRequested && !stopRequested)
        {
            RestartForSelectedMicrophone(onDeviceChanged);
            yield break;
        }
        captureInProgress = false;
        if (conversion.IsFaulted || conversion.IsCanceled)
        {
            Debug.LogWarning("[AudioRecorder] WAV conversion failed: " +
                (conversion.Exception?.GetBaseException().Message ?? "cancelled"));
            onRecordingComplete?.Invoke(null, 0f, 0f);
            yield break;
        }
        byte[] wavBytes = conversion.Result;
        Debug.Log($"[VoicePerf] audio conversion ms={conversionTimer.Elapsed.TotalMilliseconds:F1} bytes={wavBytes.Length} frame={Time.frameCount}");
        float finalSilenceDuration = hasDetectedSpeech ? silenceTimer : 0f;
        Debug.Log($"[SilenceTiming] Recording attempt (voice detected: {hasDetectedSpeech}) | " +
                  $"Before speaking: {initialSilenceDuration:F3}s | Pauses while speaking: {pauseDuration:F3}s | " +
                  $"Final silence (excluded): {finalSilenceDuration:F3}s | Counted silence: {reportedSilenceDuration:F3}s");
        onRecordingComplete?.Invoke(wavBytes, speechDuration, reportedSilenceDuration);
    }

    private static bool TryGetVoiceWindowStart(int turnStart, int position, int clipFrames, out int offset)
    {
        offset = 0;
        int freshFrames = FramesSince(turnStart, position, clipFrames);
        if (freshFrames < VoiceWindowFrames) return false;
        offset = (position - VoiceWindowFrames + clipFrames) % clipFrames;
        return true;
    }

    private static int FramesSince(int start, int position, int clipFrames)
    {
        return (position - start + clipFrames) % clipFrames;
    }

    private void RestartForSelectedMicrophone(Action onDeviceChanged)
    {
        captureInProgress = false;
        if (micVolumeMeter != null) micVolumeMeter.SetCapture(null);
        Debug.Log("[AudioRecorder] Selection changed during capture; restarting the turn with the selected microphone.");
        ReleaseSessionCapture();
        onDeviceChanged?.Invoke();
    }

    public void StopRecording()
    {
        stopRequested = true;
        StopAllCoroutines();
        CloseCapture();
    }

    private void CloseCapture()
    {
        captureInProgress = false;

        ReleaseSessionCapture();

        if (micVolumeMeter != null)
        {
            micVolumeMeter.SetCapture(null);
        }
    }

    private void ReleaseSessionCapture()
    {
        captureReady = false;
        var closing = sessionCapture;
        sessionCapture = null;
        activeMicDevice = null;
        if (closing == null) return;
        try
        {
            using (MicStopMarker.Auto()) closing.Dispose();
        }
        catch (Exception ex) { Debug.LogWarning("[AudioRecorder] Could not close microphone: " + ex.Message); }
    }
}

// Temporary investigation instrumentation. Unity microphone and AudioClip APIs stay on the calling thread.
internal static class VoiceMicTrace
{
    private static readonly ProfilerMarker DevicesMarker = new ProfilerMarker("Voice.MicDevices");
    private static readonly ProfilerMarker PositionMarker = new ProfilerMarker("Voice.MicPosition");
    private static readonly ProfilerMarker StateMarker = new ProfilerMarker("Voice.MicIsRecording");
    private static readonly ProfilerMarker ReadMarker = new ProfilerMarker("Voice.AudioClipGetData");
    private static readonly ProfilerMarker StartMarker = new ProfilerMarker("Voice.MicStartCall");
    private static readonly ProfilerMarker EndMarker = new ProfilerMarker("Voice.MicEndCall");
    private static readonly ProfilerMarker CapsMarker = new ProfilerMarker("Voice.MicDeviceCaps");

    internal struct Scope : IDisposable
    {
        private ProfilerMarker.AutoScope marker;
#if UNITY_EDITOR || DEVELOPMENT_BUILD
        private long start;
        private string operation;
#endif
        internal Scope(ProfilerMarker profilerMarker, string name)
        {
            marker = profilerMarker.Auto();
#if UNITY_EDITOR || DEVELOPMENT_BUILD
            operation = name;
            start = System.Diagnostics.Stopwatch.GetTimestamp();
#endif
        }
        public void Dispose()
        {
#if UNITY_EDITOR || DEVELOPMENT_BUILD
            double elapsedMs = (System.Diagnostics.Stopwatch.GetTimestamp() - start) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
#endif
            marker.Dispose();
#if UNITY_EDITOR || DEVELOPMENT_BUILD
            if (elapsedMs >= 10.0)
                Debug.LogWarning($"[VoiceOp] {operation} main-thread ms={elapsedMs:F2} frame={Time.frameCount} time={Time.realtimeSinceStartupAsDouble:F3}");
#endif
        }
    }

    internal static string[] Devices() { using (new Scope(DevicesMarker, "Microphone.devices")) return Microphone.devices; }
    internal static int Position(string device) { using (new Scope(PositionMarker, "Microphone.GetPosition")) return Microphone.GetPosition(device); }
    internal static bool IsRecording(string device) { using (new Scope(StateMarker, "Microphone.IsRecording")) return Microphone.IsRecording(device); }
    internal static bool ReadClip(AudioClip clip, float[] samples, int offset) { using (new Scope(ReadMarker, "AudioClip.GetData")) return clip.GetData(samples, offset); }
    internal static void DeviceCaps(string device, out int min, out int max) { using (new Scope(CapsMarker, "Microphone.GetDeviceCaps")) Microphone.GetDeviceCaps(device, out min, out max); }
    internal static AudioClip Start(string device, int seconds, int rate, bool loop) { using (new Scope(StartMarker, "Microphone.Start")) return Microphone.Start(device, loop, seconds, rate); }
    internal static void End(string device) { using (new Scope(EndMarker, "Microphone.End")) Microphone.End(device); }
}
