using UnityEngine;
using UnityEngine.UI;

public class MicrophoneVolumeMeter : MonoBehaviour
{
    [Header("UI Visual References")]
    [SerializeField] private Image blueFillImage;

    [Header("Volume Sensitivity Settings")]
    [SerializeField] private float sensitivity = 30.0f;
    [SerializeField] private float smoothness = 15.0f;

    private MicrophoneCapture activeCapture;
    private float[] sampleBuffer = new float[128];

    private void Update()
    {
        if (blueFillImage == null || activeCapture == null) return;

        float currentLoudness = GetMicLoudness() * sensitivity;
        blueFillImage.fillAmount = Mathf.Lerp(blueFillImage.fillAmount, Mathf.Clamp01(currentLoudness), Time.deltaTime * smoothness);
    }

    private float GetMicLoudness()
    {
        if (!activeCapture.ReadRecent(sampleBuffer)) return 0f;

        float sum = 0.0f;
        for (int i = 0; i < sampleBuffer.Length; i++)
        {
            sum += sampleBuffer[i] * sampleBuffer[i];
        }

        return Mathf.Sqrt(sum / sampleBuffer.Length);
    }

    internal void SetCapture(MicrophoneCapture capture)
    {
        activeCapture = capture;
        if (capture != null)
        {
            int sampleCount = 128 * capture.Channels;
            if (sampleBuffer.Length != sampleCount) sampleBuffer = new float[sampleCount];
        }
        else if (blueFillImage != null)
        {
            blueFillImage.fillAmount = 0.0f;
        }
    }
}
