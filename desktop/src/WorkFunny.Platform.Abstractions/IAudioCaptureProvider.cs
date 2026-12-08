namespace WorkFunny.Platform.Abstractions;

public sealed record AudioCaptureFormat(
    int SampleRate = 16000,
    int BitsPerSample = 16,
    int Channels = 1,
    int BufferMilliseconds = 32);

public enum AudioCaptureState
{
    Idle = 0,
    Listening = 1,
    Stopped = 2,
    Faulted = 3
}

/// <summary>
/// Cross-platform microphone PCM audio capture abstraction
/// (NAudio WinMM on Windows, AVAudioEngine on macOS, PulseAudio/ALSA on Linux).
/// </summary>
public interface IAudioCaptureProvider : IDisposable
{
    bool IsSupported { get; }

    AudioCaptureState State { get; }

    AudioCaptureFormat Format { get; }

    event Action<ReadOnlyMemory<byte>>? AudioDataAvailable;

    event Action<Exception?>? CaptureStopped;

    void Start(AudioCaptureFormat? format = null);

    void Stop();
}
