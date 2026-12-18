using Newtonsoft.Json;
using System;
using System.Collections.Generic;

namespace NX10Legacy
{
    [Serializable]
    public class SessionStartResponse
    {
        public SessionStartData data;
    }

    [Serializable]
    public class MetricsRefreshResponse
    {
        public MetricsRefreshData data;
    }

    [Serializable]
    public class MetricsRefreshData
    {
        public Dictionary<string, float> metrics;
    }

    [Serializable]
    public class SessionStartData
    {
        public string token;
        public DeviceConfig deviceConfig;
        public List<EndpointInfo> endpoints;
        public InferenceModels models;
        public Dictionary<string, float> metrics;
    }

    [Serializable]
    public class EndpointInfo
    {
        public string location;
        public string type;
        public string version;
    }

    [Serializable]
    public class DeviceConfig
    {
        public SaaqConfig saaq;
        public Sensors sensor;
        public DeviceSettings device;
        public ActivtyThresholds activity;
    }

    [Serializable]
    public class SaaqConfig
    {
        public float? saaqPollingPeriodSeconds;
    }

    [Serializable]
    public class Sensors
    {
        public int? touchSampleHz;
        public int? gyroscopeSampleHz;
        public int? accelerometerSampleHz;
        public int? acquisitionWindowSize;
        public int? magnetometerSampleHz;
        public float? screenBrightnessDelta;
        public bool? compressTelemetry;
    }

    [Serializable]
    public class DeviceSettings
    {
        public Dictionary<string, float> deviceModelToDpiMap;
    }

    [Serializable]
    public class ActivtyThresholds
    {
        public Dictionary<string, float> thresholds;
    }

    [Serializable]
    public class InferenceModels
    {
        public List<ModelDefinition> adPropensity;
        public List<ModelDefinition> purchasePropensity;
    }

    [Serializable]
    public class ModelDefinition
    {
        public string name;
        public string version;
        public string downloadUrl;
        public List<string> arguments;

        [JsonProperty("model-threshold")]
        public float? modelThreshold;
    }
}
