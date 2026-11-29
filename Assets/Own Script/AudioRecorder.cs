using System;
using System.Buffers;
using System.Collections;
using System.Threading.Tasks;
using UnityEngine;
using TMPro;
using Unity.Profiling;

public class AudioRecorder : MonoBehaviour
{
    private const string SavedMicPrefKey = AudioAndVoiceSettingsManager.KEY_MIC_NAME;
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
    private AudioClip sessionClip;
    private bool captureInProgress;
    private bool microphoneChangeRequested;
    public bool IsCapturing => captureInProgress && !string.IsNullOrEmpty(activeMicDevice) && VoiceMicTrace.IsRecording(activeMicDevice);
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
        int expectedValue = selectedIndex >= 0 ? selectedIndex : devices.Length;
        int expectedCount = devices.Length + (selectedIndex < 0 ? 1 : 0);
        if (micDropdown.value != expectedValue || micDropdown.options.Count != expectedCount ||
            !devices.AsSpan().SequenceEqual(displayedMicDevices))
        {
            displayedMicDevices = devices;
            AudioAndVoiceSettingsManager.PopulateMicrophoneDropdown(micDropdown, devices, selectedIndex);
        }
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
        PlayerPrefs.SetString(SavedMicPrefKey, deviceName ?? "");
        PlayerPrefs.Save();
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

    internal IEnumerator PrepareSessionCapture()
    {
        // Let the countdown render before the driver opens the microphone.
        yield return null;
        if (!isActiveAndEnabled || captureInProgress || sessionClip != null) yield break;

        string device = ResolveRecordingDevice();
        if (!string.IsNullOrEmpty(device))
            OpenSessionCapture(device);
    }

    private string ResolveRecordingDevice()
    {
        try { return ResolveMicrophoneDevice(refreshDropdown: true); }
        catch (Exception ex)
        {
            Debug.LogWarning("[AudioRecorder] Could not check microphones: " + ex.Message);
            return null;
        }
    }

    private void OpenSessionCapture(string device)
    {
        ReleaseSessionCapture();
        activeMicDevice = device;
        Debug.Log($"[AudioRecorder] Opening session microphone: '{activeMicDevice}'");
        int bufferSeconds = Mathf.Max(1, Mathf.CeilToInt(maxAllowedDuration) + 2);
        try
        {
            using (MicStartMarker.Auto())
                sessionClip = VoiceMicTrace.Start(activeMicDevice, bufferSeconds, 16000, true);
        }
        catch (Exception ex)
        {
            Debug.LogWarning("[AudioRecorder] The microphone could not start: " + ex.Message);
        }
    }

    public IEnumerator RecordUserSpeechRoutine(Action<byte[], float, float> onRecordingComplete, Action<float, float> onProgress = null)
    {
        bool restart;
        do
        {
            restart = false;
            yield return RecordUserSpeechAttempt(onRecordingComplete, onProgress, () => restart = true);
        } while (restart);
    }

    private IEnumerator RecordUserSpeechAttempt(Action<byte[], float, float> onRecordingComplete, Action<float, float> onProgress, Action onDeviceChanged)
    {
        stopRequested = false;
        microphoneChangeRequested = false;
        string requestedDevice = ResolveRecordingDevice();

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

        bool reuse = sessionClip != null && string.Equals(activeMicDevice, requestedDevice, StringComparison.OrdinalIgnoreCase)
            && VoiceMicTrace.IsRecording(activeMicDevice);
        if (!reuse)
            OpenSessionCapture(requestedDevice);
        AudioClip recordedClip = sessionClip;
        if (recordedClip == null)
        {
            Debug.LogWarning("[AudioRecorder] The microphone could not start recording.");
            onRecordingComplete?.Invoke(null, 0f, 0f);
            yield break;
        }

        captureInProgress = true;
        // A newly opened recording starts at zero; a reused ring starts at its current write position.
        int startPosition = reuse ? VoiceMicTrace.Position(activeMicDevice) : 0;
        if (startPosition < 0 || startPosition >= recordedClip.samples)
        {
            captureInProgress = false;
            Debug.LogError("[AudioRecorder] Microphone returned an invalid starting position.");
            ReleaseSessionCapture();
            onRecordingComplete?.Invoke(null, 0f, 0f);
            yield break;
        }
        double captureStarted = Time.realtimeSinceStartupAsDouble;

        if (micVolumeMeter != null)
            micVolumeMeter.EnableVolumeMeter(true, recordedClip, activeMicDevice);

        // Confirm that the driver is actually advancing, including when reusing the ring buffer.
        float initWait = 0f;
        while (VoiceMicTrace.IsRecording(activeMicDevice) &&
               VoiceMicTrace.Position(activeMicDevice) == startPosition && initWait < 2f && !stopRequested && !microphoneChangeRequested)
        {
            initWait += Time.unscaledDeltaTime;
            yield return null;
        }
        if (microphoneChangeRequested && !stopRequested)
        {
            RestartForSelectedMicrophone(onDeviceChanged);
            yield break;
        }
        int readyPosition = VoiceMicTrace.Position(activeMicDevice);
        if (!stopRequested && (!VoiceMicTrace.IsRecording(activeMicDevice) || readyPosition < 0 || readyPosition == startPosition))
        {
            Debug.LogWarning($"[AudioRecorder] Microphone '{activeMicDevice}' did not produce samples. Closing capture so it can be reopened.");
            captureInProgress = false;
            if (micVolumeMeter != null) micVolumeMeter.EnableVolumeMeter(false, null, null);
            ReleaseSessionCapture();
            onRecordingComplete?.Invoke(null, 0f, 0f);
            yield break;
        }

        float recordStartTime = Time.time;
        float firstSpeechTime = -1f;
        bool hasDetectedSpeech = false;

        float silenceTimer = 0.0f;
        float totalRecordingTimer = 0.0f;
        float[] sampleBuffer = new float[128];
        // Higher sensitivity means quieter speech can cross the detection threshold.
        // A value of 1 preserves the original threshold; zero remains a usable minimum.
        float sensitivity = Mathf.Max(0.1f, PlayerPrefs.GetFloat(AudioAndVoiceSettingsManager.KEY_MIC_SENS, 1f));
        float effectiveThreshold = loudnessThreshold / sensitivity;

        while (totalRecordingTimer < maxAllowedDuration && !stopRequested && !microphoneChangeRequested)
        {
            yield return new WaitForSeconds(0.1f);
            if (microphoneChangeRequested) break;

            if (Time.timeScale > 0f)
            {
                totalRecordingTimer += 0.1f;
                onProgress?.Invoke(totalRecordingTimer, maxAllowedDuration);
            }

            bool heardVoiceThisTick = false;

            if (VoiceMicTrace.IsRecording(activeMicDevice) && recordedClip != null)
            {
                int currentMicPos = VoiceMicTrace.Position(activeMicDevice);
                if (currentMicPos >= 128)
                {
                    int micPos = currentMicPos - 128;
                    if (micPos >= 0 && micPos + 128 <= recordedClip.samples)
                    {
                        VoiceMicTrace.ReadClip(recordedClip, sampleBuffer, micPos);
                        float sum = 0.0f;
                        for (int i = 0; i < 128; i++) sum += Mathf.Abs(sampleBuffer[i]);
                        float averageLoudness = sum / 128.0f;

                        if (averageLoudness > effectiveThreshold)
                        {
                            heardVoiceThisTick = true;
                            if (!hasDetectedSpeech)
                            {
                                hasDetectedSpeech = true;
                                firstSpeechTime = Time.time;
                            }
                        }
                    }
                }
            }

            if (heardVoiceThisTick)
                silenceTimer = 0.0f;
            else
                silenceTimer += 0.1f;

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

        if (microphoneChangeRequested && !stopRequested)
        {
            RestartForSelectedMicrophone(onDeviceChanged);
            yield break;
        }

        int lastMicPosition = VoiceMicTrace.Position(activeMicDevice);
        bool deviceStillRecording = VoiceMicTrace.IsRecording(activeMicDevice);
        captureInProgress = false;

        if (micVolumeMeter != null)
            micVolumeMeter.EnableVolumeMeter(false, null, null);

        if (!deviceStillRecording)
        {
            Debug.LogWarning("[AudioRecorder] Microphone stopped during capture; closing the stale session.");
            ReleaseSessionCapture();
            onRecordingComplete?.Invoke(null, 0f, 0f);
            yield break;
        }

        float endTime = Time.time;
        float initialSilenceDuration = hasDetectedSpeech
            ? Mathf.Max(0f, firstSpeechTime - recordStartTime)
            : (endTime - recordStartTime);
        float speechDuration = hasDetectedSpeech
            ? Mathf.Max(0f, endTime - firstSpeechTime)
            : 0f;

        var conversionTimer = System.Diagnostics.Stopwatch.StartNew();
        // The microphone remains open between turns. GetData wraps at the end of the clip.
        int capturedFrames = lastMicPosition >= 0 && lastMicPosition < recordedClip.samples
            ? (lastMicPosition - startPosition + recordedClip.samples) % recordedClip.samples : 0;
        double elapsedCapture = Time.realtimeSinceStartupAsDouble - captureStarted;
        if (elapsedCapture >= (double)recordedClip.samples / recordedClip.frequency || capturedFrames <= 0)
        {
            Debug.LogWarning("[AudioRecorder] Capture buffer was empty or overwritten; discarding this turn.");
            ReleaseSessionCapture();
            onRecordingComplete?.Invoke(null, 0f, 0f);
            yield break;
        }
        Task<byte[]> conversion = null;
        try
        {
            using (WavMarker.Auto())
                conversion = ReadAndEncodeTurn(recordedClip, startPosition, capturedFrames);
        }
        catch (Exception ex)
        {
            Debug.LogError("[AudioRecorder] Could not read recorded audio: " + ex.Message);
        }
        if (conversion == null)
        {
            onRecordingComplete?.Invoke(null, 0f, 0f);
            yield break;
        }
        while (!conversion.IsCompleted) yield return null;
        if (conversion.IsFaulted || conversion.IsCanceled)
        {
            Debug.LogError("[AudioRecorder] WAV conversion failed.");
            onRecordingComplete?.Invoke(null, 0f, 0f);
            yield break;
        }
        byte[] wavBytes = conversion.Result;
        Debug.Log($"[VoicePerf] audio conversion ms={conversionTimer.Elapsed.TotalMilliseconds:F1} bytes={wavBytes.Length} frame={Time.frameCount}");
        onRecordingComplete?.Invoke(wavBytes, speechDuration, initialSilenceDuration);
    }

    private static Task<byte[]> ReadAndEncodeTurn(AudioClip clip, int startFrame, int frameCount)
    {
        int channels = clip.channels;
        int frequency = clip.frequency;
        int sampleCount = checked(frameCount * channels);
        float[] samples = ArrayPool<float>.Shared.Rent(sampleCount);
        try
        {
            SavWav.ReadSamples(clip, startFrame, samples.AsSpan(0, sampleCount));
            // The encoder owns the rented buffer even if the recording coroutine is cancelled.
            return Task.Run(() =>
            {
                try { return SavWav.EncodePcm16(samples.AsSpan(0, sampleCount), channels, frequency); }
                finally { ArrayPool<float>.Shared.Return(samples, clearArray: true); }
            });
        }
        catch
        {
            ArrayPool<float>.Shared.Return(samples, clearArray: true);
            throw;
        }
    }

    private void RestartForSelectedMicrophone(Action onDeviceChanged)
    {
        captureInProgress = false;
        if (micVolumeMeter != null) micVolumeMeter.EnableVolumeMeter(false, null, null);
        Debug.Log("[AudioRecorder] Selection changed during capture; restarting the turn with the selected microphone.");
        ReleaseSessionCapture();
        onDeviceChanged?.Invoke();
    }

    public void StopRecording()
    {
        stopRequested = true;
        StopAllCoroutines();
        captureInProgress = false;

        ReleaseSessionCapture();

        if (micVolumeMeter != null)
        {
            micVolumeMeter.EnableVolumeMeter(false, null, null);
        }
    }

    private void ReleaseSessionCapture()
    {
        try
        {
            if (!string.IsNullOrEmpty(activeMicDevice) && VoiceMicTrace.IsRecording(activeMicDevice))
            {
                using (MicStopMarker.Auto()) VoiceMicTrace.End(activeMicDevice);
                Debug.Log("[AudioRecorder] Session microphone closed.");
            }
        }
        catch (Exception ex) { Debug.LogWarning("[AudioRecorder] Could not close microphone: " + ex.Message); }
        finally
        {
            if (sessionClip != null) Destroy(sessionClip);
            sessionClip = null;
            activeMicDevice = null;
        }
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
    internal static bool ReadClip(AudioClip clip, Span<float> samples, int offset) { using (new Scope(ReadMarker, "AudioClip.GetData")) return clip.GetData(samples, offset); }
    internal static void DeviceCaps(string device, out int min, out int max) { using (new Scope(CapsMarker, "Microphone.GetDeviceCaps")) Microphone.GetDeviceCaps(device, out min, out max); }
    internal static AudioClip Start(string device, int seconds, int rate, bool loop) { using (new Scope(StartMarker, "Microphone.Start")) return Microphone.Start(device, loop, seconds, rate); }
    internal static void End(string device) { using (new Scope(EndMarker, "Microphone.End")) Microphone.End(device); }
}
