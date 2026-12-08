using NAudio.Wave;
using WorkFunny.Contracts.Dto;
using WorkFunny.Engine.Models;
using WorkFunny.Engine.Voice;

namespace WorkFunny.Host.Services;

/// <summary>
/// Captures 16kHz mono 16-bit PCM microphone audio via NAudio and streams it into VoiceEngine (sherpa-onnx + Silero VAD).
/// Automatically downloads the sherpa-onnx model pack on first use via ModelDownloadService.
/// </summary>
public sealed class VoiceCaptureService : IDisposable
{
    private readonly VoiceEngine _voiceEngine;
    private readonly ModelDownloadService _modelDownloader;
    private readonly object _captureLock = new();

    private WaveInEvent? _waveIn;
    private bool _disposed;

    public VoiceCaptureService(VoiceEngine voiceEngine, ModelDownloadService modelDownloader)
    {
        _voiceEngine = voiceEngine ?? throw new ArgumentNullException(nameof(voiceEngine));
        _modelDownloader = modelDownloader ?? throw new ArgumentNullException(nameof(modelDownloader));
    }

    public event Action<ModelDownloadProgressEvent>? ModelDownloadProgress;
    public event Action<VoiceStateEvent>? StateChanged;

    public VoiceStatusDto GetStatus() => _voiceEngine.GetStatus();

    public async Task<VoiceStatusDto> EnsureModelAsync(string? apiBaseUrl = null, CancellationToken ct = default)
    {
        await _modelDownloader.EnsureModelAsync(
            ModelIds.SherpaOnnx,
            apiBaseUrl,
            progress => ModelDownloadProgress?.Invoke(progress),
            ct).ConfigureAwait(false);
        return GetStatus();
    }

    public async Task<VoiceStatusDto> StartAsync(bool autoSend = false, string? apiBaseUrl = null, CancellationToken ct = default)
    {
        if (!_modelDownloader.IsModelInstalled(ModelIds.SherpaOnnx))
        {
            StateChanged?.Invoke(new VoiceStateEvent(false, "downloading", "正在按需下载离线语音模型…"));
            await EnsureModelAsync(apiBaseUrl, ct).ConfigureAwait(false);
        }

        lock (_captureLock)
        {
            if (_disposed)
            {
                throw new ObjectDisposedException(nameof(VoiceCaptureService));
            }

            StopCaptureLocked();

            _voiceEngine.Start(autoSend);

            var waveIn = new WaveInEvent
            {
                WaveFormat = new WaveFormat(VoiceEngine.SampleRate, 16, 1),
                BufferMilliseconds = 32,
                NumberOfBuffers = 3
            };
            waveIn.DataAvailable += OnAudioDataAvailable;
            waveIn.RecordingStopped += OnRecordingStopped;

            try
            {
                waveIn.StartRecording();
                _waveIn = waveIn;
            }
            catch
            {
                waveIn.DataAvailable -= OnAudioDataAvailable;
                waveIn.RecordingStopped -= OnRecordingStopped;
                waveIn.Dispose();
                _voiceEngine.Stop();
                throw;
            }
        }

        StateChanged?.Invoke(new VoiceStateEvent(true, "listening", "正在聆听…"));
        return GetStatus();
    }

    public VoiceStatusDto Stop()
    {
        lock (_captureLock)
        {
            StopCaptureLocked();
        }

        _voiceEngine.Stop();
        StateChanged?.Invoke(new VoiceStateEvent(false, "idle", "语音输入已停止"));
        return GetStatus();
    }

    private void OnAudioDataAvailable(object? sender, WaveInEventArgs e)
    {
        if (e.BytesRecorded <= 0)
        {
            return;
        }

        try
        {
            _voiceEngine.FeedPcm16(e.Buffer.AsSpan(0, e.BytesRecorded));
        }
        catch
        {
            // Keep audio callback resilient
        }
    }

    private void OnRecordingStopped(object? sender, StoppedEventArgs e)
    {
        if (e.Exception is not null)
        {
            StateChanged?.Invoke(new VoiceStateEvent(false, "error", e.Exception.Message));
        }
    }

    private void StopCaptureLocked()
    {
        if (_waveIn is null)
        {
            return;
        }

        var waveIn = _waveIn;
        _waveIn = null;
        waveIn.DataAvailable -= OnAudioDataAvailable;
        waveIn.RecordingStopped -= OnRecordingStopped;
        try
        {
            waveIn.StopRecording();
        }
        catch
        {
            // Ignore device already stopped
        }
        waveIn.Dispose();
    }

    public void Dispose()
    {
        lock (_captureLock)
        {
            if (_disposed) return;
            _disposed = true;
            StopCaptureLocked();
        }
        _voiceEngine.Dispose();
    }
}
