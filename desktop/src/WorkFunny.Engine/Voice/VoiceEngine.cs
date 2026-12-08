using SherpaOnnx;
using WorkFunny.Contracts.Dto;
using WorkFunny.Engine.Models;

namespace WorkFunny.Engine.Voice;

/// <summary>
/// Pure .NET 10 offline streaming speech-to-text engine powered by k2-fsa/sherpa-onnx + Silero VAD.
/// Accepts 16kHz mono 16-bit PCM frames and emits voice.partial, voice.final, and voice.level events.
/// </summary>
public sealed class VoiceEngine : IDisposable
{
    public const int SampleRate = 16000;
    private const int VadWindowSize = 512;

    private readonly ModelDownloadService _modelDownloader;
    private readonly object _lock = new();
    private readonly List<float> _vadBuffer = new(VadWindowSize * 2);

    private OnlineRecognizer? _recognizer;
    private OnlineStream? _stream;
    private VoiceActivityDetector? _vad;
    private string? _loadedModelDir;
    private string _lastPartial = string.Empty;
    private bool _autoSend;
    private bool _isRunning;
    private int _levelThrottleTick;

    public VoiceEngine(ModelDownloadService modelDownloader)
    {
        _modelDownloader = modelDownloader ?? throw new ArgumentNullException(nameof(modelDownloader));
    }

    public bool IsRunning => _isRunning;
    public bool AutoSend => _autoSend;

    public event Action<VoicePartialEvent>? PartialRecognized;
    public event Action<VoiceFinalEvent>? FinalRecognized;
    public event Action<VoiceLevelEvent>? AudioLevelUpdated;

    public VoiceStatusDto GetStatus()
        => new(
            _modelDownloader.IsModelInstalled(ModelIds.SherpaOnnx),
            _isRunning,
            _modelDownloader.GetModelDirectory(ModelIds.SherpaOnnx));

    public void Start(bool autoSend = false)
    {
        lock (_lock)
        {
            var dir = _modelDownloader.GetModelDirectory(ModelIds.SherpaOnnx);
            if (!ModelDownloadService.TryResolveSherpaFiles(dir, out var files) || files is null)
            {
                throw new InvalidOperationException("离线语音识别模型尚未下载，请先完成按需下载。");
            }

            EnsureEnginesLoadedLocked(dir, files);

            _stream?.Dispose();
            _stream = _recognizer!.CreateStream();
            _vad?.Reset();
            _vadBuffer.Clear();
            _lastPartial = string.Empty;
            _autoSend = autoSend;
            _isRunning = true;
        }
    }

    public void FeedPcm16(ReadOnlySpan<byte> pcm16Bytes)
    {
        if (pcm16Bytes.Length < 2)
        {
            return;
        }

        var sampleCount = pcm16Bytes.Length / 2;
        var samples = new float[sampleCount];
        for (var i = 0; i < sampleCount; i++)
        {
            short s = (short)(pcm16Bytes[i * 2] | (pcm16Bytes[i * 2 + 1] << 8));
            samples[i] = s / 32768.0f;
        }

        FeedSamples(samples);
    }

    public void FeedSamples(float[] samples)
    {
        if (samples is null || samples.Length == 0)
        {
            return;
        }

        var rms = ComputeRmsLevel(samples);
        var nowTick = Environment.TickCount;
        if (unchecked(nowTick - _levelThrottleTick) >= 50)
        {
            _levelThrottleTick = nowTick;
            AudioLevelUpdated?.Invoke(new VoiceLevelEvent(rms));
        }

        string? partialToEmit = null;
        string? finalToEmit = null;
        var speechDetected = true;

        lock (_lock)
        {
            if (!_isRunning || _recognizer is null || _stream is null)
            {
                return;
            }

            if (_vad is not null)
            {
                _vadBuffer.AddRange(samples);
                while (_vadBuffer.Count >= VadWindowSize)
                {
                    var window = _vadBuffer.GetRange(0, VadWindowSize).ToArray();
                    _vadBuffer.RemoveRange(0, VadWindowSize);
                    _vad.AcceptWaveform(window);
                }
                speechDetected = _vad.IsSpeechDetected();
            }

            _stream.AcceptWaveform(SampleRate, samples);
            while (_recognizer.IsReady(_stream))
            {
                _recognizer.Decode(_stream);
            }

            var currentText = (_recognizer.GetResult(_stream)?.Text ?? string.Empty).Trim();
            if (!string.Equals(currentText, _lastPartial, StringComparison.Ordinal))
            {
                _lastPartial = currentText;
                if (!string.IsNullOrEmpty(currentText))
                {
                    partialToEmit = currentText;
                }
            }

            var endpointReached = _recognizer.IsEndpoint(_stream);
            var vadSegmentClosed = false;
            if (_vad is not null && !_vad.IsEmpty())
            {
                while (!_vad.IsEmpty())
                {
                    _vad.Pop();
                }
                vadSegmentClosed = true;
            }

            if ((endpointReached || vadSegmentClosed) && !string.IsNullOrWhiteSpace(_lastPartial))
            {
                finalToEmit = _lastPartial;
                _lastPartial = string.Empty;
                _recognizer.Reset(_stream);
            }
        }

        if (partialToEmit is not null)
        {
            PartialRecognized?.Invoke(new VoicePartialEvent(partialToEmit, speechDetected));
        }

        if (finalToEmit is not null)
        {
            FinalRecognized?.Invoke(new VoiceFinalEvent(finalToEmit, _autoSend));
        }
    }

    public string? Stop()
    {
        string? flushedFinal = null;

        lock (_lock)
        {
            if (!_isRunning)
            {
                return null;
            }

            _isRunning = false;
            if (_recognizer is not null && _stream is not null)
            {
                try
                {
                    // Append 0.5s trailing silence so the decoder flushes final characters cleanly
                    _stream.AcceptWaveform(SampleRate, new float[SampleRate / 2]);
                    _stream.InputFinished();
                    while (_recognizer.IsReady(_stream))
                    {
                        _recognizer.Decode(_stream);
                    }
                    var remaining = (_recognizer.GetResult(_stream)?.Text ?? string.Empty).Trim();
                    if (!string.IsNullOrWhiteSpace(remaining))
                    {
                        flushedFinal = remaining;
                    }
                }
                catch
                {
                    if (!string.IsNullOrWhiteSpace(_lastPartial))
                    {
                        flushedFinal = _lastPartial;
                    }
                }
            }

            _lastPartial = string.Empty;
            _vadBuffer.Clear();
            _stream?.Dispose();
            _stream = null;
        }

        if (flushedFinal is not null)
        {
            FinalRecognized?.Invoke(new VoiceFinalEvent(flushedFinal, _autoSend));
        }

        return flushedFinal;
    }

    internal static OnlineRecognizerConfig BuildRecognizerConfig(ModelDownloadService.SherpaModelFiles files)
    {
        var config = new OnlineRecognizerConfig();
        config.FeatConfig.SampleRate = SampleRate;
        config.FeatConfig.FeatureDim = 80;

        if (!string.IsNullOrWhiteSpace(files.EncoderPath) &&
            !string.IsNullOrWhiteSpace(files.DecoderPath) &&
            !string.IsNullOrWhiteSpace(files.JoinerPath))
        {
            config.ModelConfig.Transducer.Encoder = files.EncoderPath;
            config.ModelConfig.Transducer.Decoder = files.DecoderPath;
            config.ModelConfig.Transducer.Joiner = files.JoinerPath;
        }
        else if (!string.IsNullOrWhiteSpace(files.ParaformerEncoderPath) &&
                 !string.IsNullOrWhiteSpace(files.ParaformerDecoderPath))
        {
            config.ModelConfig.Paraformer.Encoder = files.ParaformerEncoderPath;
            config.ModelConfig.Paraformer.Decoder = files.ParaformerDecoderPath;
        }

        config.ModelConfig.Tokens = files.TokensPath;
        config.ModelConfig.NumThreads = 2;
        config.ModelConfig.Provider = "cpu";
        config.ModelConfig.Debug = 0;

        config.DecodingMethod = "greedy_search";
        config.EnableEndpoint = 1;
        config.Rule1MinTrailingSilence = 2.0f;
        config.Rule2MinTrailingSilence = 1.0f;
        config.Rule3MinUtteranceLength = 20.0f;
        return config;
    }

    internal static double ComputeRmsLevel(ReadOnlySpan<float> samples)
    {
        if (samples.Length == 0)
        {
            return 0;
        }

        double sumSq = 0;
        for (var i = 0; i < samples.Length; i++)
        {
            sumSq += samples[i] * samples[i];
        }
        var rms = Math.Sqrt(sumSq / samples.Length);
        return Math.Round(Math.Clamp(rms * 5.0, 0.0, 1.0), 3);
    }

    private void EnsureEnginesLoadedLocked(string dir, ModelDownloadService.SherpaModelFiles files)
    {
        if (_recognizer is not null && string.Equals(_loadedModelDir, dir, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _stream?.Dispose();
        _stream = null;
        _recognizer?.Dispose();
        _recognizer = null;
        _vad?.Dispose();
        _vad = null;

        var recConfig = BuildRecognizerConfig(files);
        _recognizer = new OnlineRecognizer(recConfig);

        if (!string.IsNullOrWhiteSpace(files.VadModelPath) && File.Exists(files.VadModelPath))
        {
            var vadConfig = new VadModelConfig();
            vadConfig.SileroVad.Model = files.VadModelPath;
            vadConfig.SileroVad.Threshold = 0.5f;
            vadConfig.SileroVad.MinSilenceDuration = 0.45f;
            vadConfig.SileroVad.MinSpeechDuration = 0.25f;
            vadConfig.SileroVad.WindowSize = VadWindowSize;
            vadConfig.SampleRate = SampleRate;
            vadConfig.NumThreads = 1;
            vadConfig.Provider = "cpu";
            _vad = new VoiceActivityDetector(vadConfig, 60.0f);
        }

        _loadedModelDir = dir;
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _isRunning = false;
            _stream?.Dispose();
            _stream = null;
            _recognizer?.Dispose();
            _recognizer = null;
            _vad?.Dispose();
            _vad = null;
        }
    }
}
