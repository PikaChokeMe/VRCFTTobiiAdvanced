using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using VRCFaceTracking;
using VRCFaceTracking.Core.Params.Data;

namespace TobiiAdvanced;

public class TobiiAdvanced : ExtTrackingModule
{
    private BrokenEye.Client? _beClient;
    private Tobii.Client? _tobiiClient;
    
    // Changed: Declare four filters, one for each axis of each eye.
    private LowPassFilter? _noiseFilterRightX;
    private LowPassFilter? _noiseFilterRightY;
    private LowPassFilter? _noiseFilterLeftX;
    private LowPassFilter? _noiseFilterLeftY;

    public override (bool SupportsEye, bool SupportsExpression) Supported => (true, false);

    public override (bool eyeSuccess, bool expressionSuccess) Initialize(bool eyeAvailable,
        bool expressionAvailable)
    {
        Logger.LogInformation("Initializing module...");

        Logger.LogInformation("Loading configuration...");

        var config = LoadConfig();

        Logger.LogInformation($"Configuration: {JsonSerializer.Serialize(config)}");

        if (config.NoiseFilterSamples > 0)
        {
            Logger.LogInformation("Creating noise filters...");

            // Changed: Initialize four filters instead of two.
            _noiseFilterRightX = new LowPassFilter(config.NoiseFilterSamples);
            _noiseFilterRightY = new LowPassFilter(config.NoiseFilterSamples);
            _noiseFilterLeftX = new LowPassFilter(config.NoiseFilterSamples);
            _noiseFilterLeftY = new LowPassFilter(config.NoiseFilterSamples);
        }

        Logger.LogInformation("Try use BrokenEye API...");
        _beClient = new BrokenEye.Client(Logger);
        if (_beClient.Connect("127.0.0.1", config.BrokenEyePort))
        {
            ModuleInformation = new ModuleMetadata()
            {
                Name = "BrokenEye",
            };

            Logger.LogInformation("Connected to Broken Eye server!");

            _beClient.OnData += UpdateEyeData;

            return (true, false);
        }

        Logger.LogInformation("Failed to connect to Broken Eye server...");

        Logger.LogInformation("Try use Tobii API...");
        _tobiiClient = new Tobii.Client(Logger);
        if (_tobiiClient.Connect())
        {
            ModuleInformation = new ModuleMetadata()
            {
                Name = "TobiiAdvanced",
            };

            Logger.LogInformation("Connected to Tobii API!");

            _tobiiClient.OnData += UpdateEyeData;

            return (true, false);
        }

        Logger.LogInformation("Failed to connect to Tobii...");

        return (false, false);
    }

    private readonly Channel<EyeData> _eyeDataChannel = Channel.CreateUnbounded<EyeData>();

    private void UpdateEyeData(EyeData data)
    {
        _eyeDataChannel.Writer.TryWrite(data);
    }

    private double _minValidPupilDiameterMm = 999f;

    private long _lastFrameTicks = 0;

    // fields (class-level)
    private float _leftOpen = 1f, _rightOpen = 1f;
    private long _leftOpenTs, _rightOpenTs;
    private const float NeutralOpen = 0.9f;     // tweak if your avatar “rests” a bit more closed
    private const int   EyeHoldMs   = 150;      // how long to keep last value before decaying
    private const float OpenAlpha   = 0.25f;    // EMA for valid samples
    
    // for reconnection
    private bool _hadLongGap; // true once we've been without frames for > gapMs
    private const int LongGapMs = 1000;

    // helper
    static float Clamp01(float v) => v < 0f ? 0f : (v > 1f ? 1f : v);
    static float Lerp(float a, float b, float t) => a + (b - a) * t;
    static float EMA(float prev, float next, float alpha) => prev + (next - prev) * alpha;
    
    // Defensive cleaner for vendor junk during validity flaps
    static float Clean01(float v, float fallback)
    {
        if (float.IsNaN(v) || float.IsInfinity(v)) return fallback;
        return Clamp01(v);
    }
    
    public override void Update()
    {
        // Kept: This non-blocking read is a major improvement and prevents freezes.
        if (_eyeDataChannel.Reader.TryRead(out var data))
        {
            long nowMs = Environment.TickCount64;   // you were using nowMs without defining it
            
            if (_hadLongGap)
            {
                OnRecenterOrReconnect(data);
                _hadLongGap = false;
            }
            
            _lastFrameTicks = nowMs;

            // Changed: Apply gaze data and then filter it correctly.
            if (data.Left.GazeDirectionIsValid)
            {
                var gaze = data.Left.GazeDirection.ToVRCFT().FlipXCoordinates();
                
                if (_noiseFilterLeftX != null && _noiseFilterLeftY != null)
                {
                    // (Optional) clamp inputs to sane domain before filtering
                    gaze.x = MathF.Max(-1f, MathF.Min(1f, gaze.x));
                    gaze.y = MathF.Max(-1f, MathF.Min(1f, gaze.y));

                    // Feed filter (invalid frames never reach here—good)
                    gaze.x = _noiseFilterLeftX.FilterValue(gaze.x);
                    gaze.y = _noiseFilterLeftY.FilterValue(gaze.y);
                }
                UnifiedTracking.Data.Eye.Left.Gaze = gaze;
            }

            if (data.Right.GazeDirectionIsValid)
            {
                var gaze = data.Right.GazeDirection.ToVRCFT().FlipXCoordinates();
                
                if (_noiseFilterRightX != null && _noiseFilterRightY != null)
                {
                    gaze.x = MathF.Max(-1f, MathF.Min(1f, gaze.x));
                    gaze.y = MathF.Max(-1f, MathF.Min(1f, gaze.y));
                    gaze.x = _noiseFilterRightX.FilterValue(gaze.x);
                    gaze.y = _noiseFilterRightY.FilterValue(gaze.y);
                }
                UnifiedTracking.Data.Eye.Right.Gaze = gaze;
            }

            // per-frame Update with EyeData data and a monotonic timestamp "nowMs"
            if (data.Left.OpennessIsValid)
            {
                _leftOpen   = EMA(_leftOpen,  Clean01(data.Left.Openness, _leftOpen), OpenAlpha);
                _leftOpenTs = nowMs;
            }
            else if (nowMs - _leftOpenTs > EyeHoldMs)
            {
                _leftOpen = Lerp(_leftOpen, NeutralOpen, 0.5f); // drift to neutral, not stuck
            }

            if (data.Right.OpennessIsValid)
            {
                _rightOpen   = EMA(_rightOpen, Clean01(data.Right.Openness, _rightOpen), OpenAlpha);
                _rightOpenTs = nowMs;
            }
            else if (nowMs - _rightOpenTs > EyeHoldMs)
            {
                _rightOpen = Lerp(_rightOpen, NeutralOpen, 0.5f);
            }

            UnifiedTracking.Data.Eye.Left.Openness  = _leftOpen;
            UnifiedTracking.Data.Eye.Right.Openness = _rightOpen;

            // Pupils (guard junk)
            if (data.Left.PupilDiameterIsValid && !float.IsNaN(data.Left.PupilDiameterMm))
                UnifiedTracking.Data.Eye.Left.PupilDiameter_MM = data.Left.PupilDiameterMm;
            if (data.Right.PupilDiameterIsValid && !float.IsNaN(data.Right.PupilDiameterMm))
                UnifiedTracking.Data.Eye.Right.PupilDiameter_MM = data.Right.PupilDiameterMm;

            // Your min-dilation tracking (optional to reset on recenter)
            const float minPupilDiameterThreshold = 1f;
            if (data.Left.PupilDiameterIsValid && data.Right.PupilDiameterIsValid &&
                data.Left.PupilDiameterMm > minPupilDiameterThreshold &&
                data.Right.PupilDiameterMm > minPupilDiameterThreshold)
            {
                _minValidPupilDiameterMm = Math.Min(
                    _minValidPupilDiameterMm,
                    (data.Left.PupilDiameterMm + data.Right.PupilDiameterMm) / 2.0f
                );
            }
            if (data.Left.PupilDiameterIsValid || data.Right.PupilDiameterIsValid)
            {
                UnifiedTracking.Data.Eye._minDilation = (float)_minValidPupilDiameterMm;
            }

            UpdateEyeExpressions(ref UnifiedTracking.Data.Shapes, data);
        }
        else
        {
            // Kept: This fallback prevents eyes getting stuck when data stream stops.
            var age = Environment.TickCount64 - _lastFrameTicks;
            
            if (age > LongGapMs)
            {
                // Mark that we've crossed the "long gap" threshold.
                // We'll do the real reset on the first good frame after this.
                _hadLongGap = true;

                // While we're gapped, bias toward neutral/open so you don't sit in a squint.
                // If you prefer an immediate snap, keep your previous hard set to 1f.
                _leftOpen  = Lerp(_leftOpen,  1f, 0.5f);
                _rightOpen = Lerp(_rightOpen, 1f, 0.5f);
                UnifiedTracking.Data.Eye.Left.Openness  = _leftOpen;
                UnifiedTracking.Data.Eye.Right.Openness = _rightOpen;
            }
        }
    }

    private void UpdateEyeExpressions(ref UnifiedExpressionShape[] data, EyeData external)
    {
        data[3].Weight = external.Left.Wide;
        data[2].Weight = external.Right.Wide;
        data[1].Weight = external.Left.Squeeze;
        data[0].Weight = external.Right.Squeeze;
        data[9].Weight = external.Left.Wide;
        data[11].Weight = external.Left.Wide;
        data[8].Weight = external.Right.Wide;
        data[10].Weight = external.Right.Wide;
        data[5].Weight = external.Left.Squeeze;
        data[7].Weight = external.Left.Squeeze;
        data[4].Weight = external.Right.Squeeze;
        data[6].Weight = external.Right.Squeeze;
    }

    // optional: expose a reset hook you can call on reconnect/recenter
    private void OnRecenterOrReconnect(EyeData snapshot)
    {
        long now = Environment.TickCount64;

        // Reset openness state
        _leftOpen = _rightOpen = 1f;
        _leftOpenTs = _rightOpenTs = now;

        // Prime gaze filters with last known valid gaze (or 0 if unknown)
        float lx = 0f, ly = 0f, rx = 0f, ry = 0f;

        if (snapshot.Left.GazeDirectionIsValid)
        {
            var g = snapshot.Left.GazeDirection.ToVRCFT().FlipXCoordinates();
            lx = g.x; ly = g.y;
        }
        if (snapshot.Right.GazeDirectionIsValid)
        {
            var g = snapshot.Right.GazeDirection.ToVRCFT().FlipXCoordinates();
            rx = g.x; ry = g.y;
        }

        _noiseFilterLeftX?.Reset(lx);
        _noiseFilterLeftY?.Reset(ly);
        _noiseFilterRightX?.Reset(rx);
        _noiseFilterRightY?.Reset(ry);

        // If you track this for normalization
        _minValidPupilDiameterMm = float.PositiveInfinity;
    }
    
    public override void Teardown()
    {
        _beClient?.Dispose();
        _tobiiClient?.Dispose();
    }

    public class Config
    {
        [JsonInclude]
        [JsonPropertyName("noise_filter_samples")]
        public int NoiseFilterSamples = 15;

        [JsonInclude]
        [JsonPropertyName("brokeneye_port")]
        public int BrokenEyePort = 5555;
    }

    private Config LoadConfig()
    {
        const string filePath = "config.json";
        var assemblyPath = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
        if (assemblyPath == null)
        {
            Logger.LogError("Failed to get assembly path to load configuration.");
            return new Config();
        }

        try
        {
            var jsonString = File.ReadAllText(Path.Combine(assemblyPath, filePath));
            return JsonSerializer.Deserialize<Config>(jsonString) ?? new Config();
        }
        catch (Exception ex)
        {
            Logger.LogError($"Failed to load configuration: {ex.Message}");
            return new Config();
        }
    }
}