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

    public override void Update()
    {
        // Kept: This non-blocking read is a major improvement and prevents freezes.
        if (_eyeDataChannel.Reader.TryRead(out var data))
        {
            _lastFrameTicks = Environment.TickCount64;

            // Changed: Apply gaze data and then filter it correctly.
            if (data.Left.GazeDirectionIsValid)
            {
                var gaze = data.Left.GazeDirection.ToVRCFT().FlipXCoordinates();
                if (_noiseFilterLeftX != null && _noiseFilterLeftY != null)
                {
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
                    gaze.x = _noiseFilterRightX.FilterValue(gaze.x);
                    gaze.y = _noiseFilterRightY.FilterValue(gaze.y);
                }
                UnifiedTracking.Data.Eye.Right.Gaze = gaze;
            }

            if (data.Left.OpennessIsValid)
                UnifiedTracking.Data.Eye.Left.Openness = data.Left.Openness;
            if (data.Right.OpennessIsValid)
                UnifiedTracking.Data.Eye.Right.Openness = data.Right.Openness;

            if (data.Left.PupilDiameterIsValid)
                UnifiedTracking.Data.Eye.Left.PupilDiameter_MM = data.Left.PupilDiameterMm;
            if (data.Right.PupilDiameterIsValid)
                UnifiedTracking.Data.Eye.Right.PupilDiameter_MM = data.Right.PupilDiameterMm;

            // Kept: This is good logic for maintaining pupil dilation state.
            const float minPupilDiameterThreshold = 1f;
            if (data.Left.PupilDiameterIsValid && data.Right.PupilDiameterIsValid &&
                data.Left.PupilDiameterMm > minPupilDiameterThreshold &&
                data.Right.PupilDiameterMm > minPupilDiameterThreshold)
            {
                _minValidPupilDiameterMm = Math.Min(_minValidPupilDiameterMm,
                    (data.Left.PupilDiameterMm + data.Right.PupilDiameterMm) / 2.0);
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
            if (age > 1000)
            {
                UnifiedTracking.Data.Eye.Left.Openness = 1f;
                UnifiedTracking.Data.Eye.Right.Openness = 1f;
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