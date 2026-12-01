using System;
using System.Threading.Tasks;
using UnityEngine;

internal abstract class MicrophoneCapture : IDisposable
{
    internal const int SpeechSampleRate = 16000;
    internal const double StartupTimeoutSeconds = 3.5;

    internal abstract int Frames { get; }
    internal abstract int Channels { get; }
    internal abstract int SampleRate { get; }
    internal abstract int Position { get; }
    internal abstract bool IsRecording { get; }
    internal virtual string Error => null;

    internal static MicrophoneCapture Open(string device, int bufferSeconds, int sampleRate)
    {
#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
        return new WindowsMicrophoneCapture(device, bufferSeconds, sampleRate);
#else
        var clip = VoiceMicTrace.Start(device, bufferSeconds, sampleRate, true);
        return clip != null ? new UnityMicrophoneCapture(device, clip) : null;
#endif
    }

    internal abstract bool Read(float[] samples, int startFrame);

    internal bool ReadRecent(float[] samples)
    {
        if (!IsRecording) return false;
        int position = Position;
        int frameCount = samples.Length / Channels;
        if (position < 0 || position >= Frames || frameCount > Frames) return false;
        return Read(samples, (position - frameCount + Frames) % Frames);
    }

    internal abstract Task<byte[]> EncodeTurnAsync(int startFrame, int frameCount);
    public abstract void Dispose();

#if !UNITY_EDITOR_WIN && !UNITY_STANDALONE_WIN
    private sealed class UnityMicrophoneCapture : MicrophoneCapture
    {
        private readonly string device;
        private readonly AudioClip clip;

        internal UnityMicrophoneCapture(string device, AudioClip clip)
        {
            this.device = device;
            this.clip = clip;
        }

        internal override int Frames => clip.samples;
        internal override int Channels => clip.channels;
        internal override int SampleRate => clip.frequency;
        internal override int Position => VoiceMicTrace.Position(device);
        internal override bool IsRecording => VoiceMicTrace.IsRecording(device);
        internal override bool Read(float[] samples, int startFrame) => VoiceMicTrace.ReadClip(clip, samples, startFrame);

        internal override Task<byte[]> EncodeTurnAsync(int startFrame, int frameCount)
        {
            var samples = SavWav.ReadSamples(clip, startFrame, frameCount);
            int channels = Channels;
            int rate = SampleRate;
            return Task.Run(() => SavWav.EncodePcm16(samples, channels, rate));
        }

        public override void Dispose()
        {
            try
            {
                if (IsRecording) VoiceMicTrace.End(device);
            }
            finally { UnityEngine.Object.Destroy(clip); }
        }
    }
#endif
}
