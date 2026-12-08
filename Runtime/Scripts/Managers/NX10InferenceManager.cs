using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Unity.InferenceEngine;
using UnityEngine;
using UnityEngine.Events;

namespace NX10
{
    public class NX10InferenceManager : MonoBehaviour
    {
        [Tooltip("Optional model name override. Leave empty to auto-select the first adPropensity model from the session.")]
        [SerializeField] private string modelNameOverride = "";

        [Tooltip("Optional model version override. Leave empty to match any version or auto-select from the session.")]
        [SerializeField] private string modelVersionOverride = "";

        [Tooltip("Optional custom file name on disk. Leave empty to infer from URL.")]
        [SerializeField] private string customFileName = "";

        [Tooltip("If true, bypasses any locally cached version and downloads a fresh copy.")]
        [SerializeField] private bool forceRedownload = false;

        public string ModelNameOverride
        {
            get => modelNameOverride;
            set => modelNameOverride = value;
        }

        public string ModelVersionOverride
        {
            get => modelVersionOverride;
            set => modelVersionOverride = value;
        }

        [Header("Backend Configuration")]
        [SerializeField] private BackendType backendType = BackendType.GPUCompute;
        [SerializeField] private string cacheFolderName = "ModelCache";

        [Header("Events")]
        public UnityEvent<float> OnDownloadProgressChanged;
        public UnityEvent OnModelReady;
        public UnityEvent<string> OnModelLoadFailed;

        public NX10InferenceModelService Service { get; private set; }
        public bool IsReady => Service != null && Service.IsReady;

        private CancellationTokenSource _cts;

        private Coroutine _activeInferenceRoutine;
        public bool IsInferring => _activeInferenceRoutine != null;

        private NX10TelemetryManager _telemetryManager;
        private NX10NetworkingManager _networkingManager;
        private NX10SDKSession currentSession => _networkingManager.CurrentSession;
        private NX10TelemetryInferenceWindow inferenceWindow => _telemetryManager.CurrentInferenceWindow;

        private DateTime sessionStartTime;
        public DateTime DeploymentSessionStartTimeUtc => sessionStartTime;

        private const string historicalMedianEventAddPerMinKey = "historical-median-event-add-per-minute";
        private const string interstitalQuitCountKey = "interstitial-quit-count";
        private const string completedSessionCountKey = "completed-session-count";
        private const string interstitalCountKey = "interstitial-ad-count";
        private const string historicalMedianActiveSecondsKey = "historical-median-active-seconds";

        private static readonly HashSet<string> _aliasedCloudMetricKeys = new HashSet<string>(StringComparer.Ordinal)
        {
            historicalMedianEventAddPerMinKey,
            interstitalQuitCountKey,
            completedSessionCountKey,
            interstitalCountKey,
            historicalMedianActiveSecondsKey,
        };

        private void Awake()
        {
            Service = new NX10InferenceModelService(backendType, cacheFolderName);

            Service.OnDownloadProgress += progress => OnDownloadProgressChanged?.Invoke(progress);
            Service.OnModelLoaded += () => OnModelReady?.Invoke();
            Service.OnError += error => OnModelLoadFailed?.Invoke(error);
        }

        public void Initialise(NX10TelemetryManager telemetryManager, NX10NetworkingManager networkingManager)
        {
            _telemetryManager = telemetryManager;
            _networkingManager = networkingManager;

            sessionStartTime = NX10SystemClock.UtcNow;
        }

        public void OnSessionStarted()
        {
            sessionStartTime = NX10SystemClock.UtcNow;
        }

        public void OnDeploymentSessionRestarted()
        {
            sessionStartTime = NX10SystemClock.UtcNow;
        }

        public async Task<bool> InitializeModelAsync(string modelUrl)
        {
            if (string.IsNullOrWhiteSpace(modelUrl))
            {
                Debug.LogError("[NX10] Model URL is empty.", this);
                return false;
            }

            _cts?.Cancel();
            _cts?.Dispose();
            _cts = new CancellationTokenSource();

            string fileName = string.IsNullOrWhiteSpace(customFileName) ? null : customFileName;

            return await Service.LoadFromUrlAsync(modelUrl, fileName, forceRedownload, _cts.Token);
        }

        public void RunInference(Action<float[]> onResult, float maxMsPerFrame = 2.5f)
        {
            if (!IsReady)
            {
                Debug.LogWarning("[NX10] Cannot start inference: Model is not ready.", this);
                onResult?.Invoke(null);
                return;
            }

            if (IsInferring)
            {
                Debug.LogWarning("[NX10] Previous multi-frame inference is still running. Ignoring request.", this);
                onResult?.Invoke(null);
                return;
            }

            double snapshotMs = inferenceWindow != null
                ? inferenceWindow.PruneAndCaptureTimestampMs()
                : 0.0;

            Dictionary<string, Tensor> tensors = BuildInputTensors(snapshotMs, Service?.ModelInputNameSet);

            //LogInferenceInputsToFile(tensors);

            _activeInferenceRoutine = StartCoroutine(
                Service.Predict(
                    results =>
                    {
                        _activeInferenceRoutine = null;
                        onResult?.Invoke(results);

                        foreach (var tensor in tensors.Values)
                        {
                            tensor?.Dispose();
                        }
                    },
                    maxMsPerFrame,
                    tensors
                )
            );
        }

        internal Dictionary<string, Tensor> BuildInputTensors(double snapshotMs, ISet<string> requiredInputs = null)
        {
            DateTime nowUtc = NX10SystemClock.UtcNow;
            var tensors = new Dictionary<string, Tensor>(16);

            if (ShouldIncludeInput(requiredInputs, "acc_raw"))
                tensors["acc_raw"] = GetAccelTensor(snapshotMs);
            if (ShouldIncludeInput(requiredInputs, "gyro_raw"))
                tensors["gyro_raw"] = GetGyroTensor(snapshotMs);
            if (ShouldIncludeInput(requiredInputs, "touch_raw"))
                tensors["touch_raw"] = GetTouchTensor(snapshotMs);
            if (ShouldIncludeInput(requiredInputs, "mag_raw"))
                tensors["mag_raw"] = GetMagTensor(snapshotMs);
            if (ShouldIncludeInput(requiredInputs, "prior_interstitial_count"))
                tensors["prior_interstitial_count"] = GetPriorInterstitialTensor();
            if (ShouldIncludeInput(requiredInputs, "prior_interstitial_quit_count"))
                tensors["prior_interstitial_quit_count"] = GetPriorInterstitialQuitTensor();
            if (ShouldIncludeInput(requiredInputs, "prior_sessions_count"))
                tensors["prior_sessions_count"] = GetPriorSessionsTensor();
            if (ShouldIncludeInput(requiredInputs, "historical_median_active_seconds"))
                tensors["historical_median_active_seconds"] = GetHistoricalMedianActiveSecondsTensor();
            if (ShouldIncludeInput(requiredInputs, "seconds_since_previous_interstitial"))
                tensors["seconds_since_previous_interstitial"] = GetTimeSincePrevIntTensor(nowUtc);
            if (ShouldIncludeInput(requiredInputs, "current_session_event_add_prior_count"))
                tensors["current_session_event_add_prior_count"] = GetCurrentSessionEventAddPriorCountTensor();
            if (ShouldIncludeInput(requiredInputs, "recent_60s_event_add_count"))
                tensors["recent_60s_event_add_count"] = GetRecent60sEventAddCountTensor(nowUtc);
            if (ShouldIncludeInput(requiredInputs, "curr_session_iap_converted_prior"))
                tensors["curr_session_iap_converted_prior"] = GetCurrentSessionIapConvertedPriorTensor();
            if (ShouldIncludeInput(requiredInputs, "curr_session_soft_currency_spend_prior"))
                tensors["curr_session_soft_currency_spend_prior"] = GetCurrentSessionSoftCurrencySpendPriorTensor();
            if (ShouldIncludeInput(requiredInputs, "elapsed_session_seconds"))
                tensors["elapsed_session_seconds"] = GetSessionTimeSecondsTensor(nowUtc);
            if (ShouldIncludeInput(requiredInputs, "historical_median_event_add_per_active_minute"))
                tensors["historical_median_event_add_per_active_minute"] = GetHistoricalMedianEventAddPerMinTensor();
            if (ShouldIncludeInput(requiredInputs, "is_ios"))
                tensors["is_ios"] = GetIsIosTensor();

            PopulateDynamicCloudMetricTensors(tensors, requiredInputs);

            return tensors;
        }

        private void PopulateDynamicCloudMetricTensors(Dictionary<string, Tensor> tensors, ISet<string> requiredInputs)
        {
            if (currentSession == null)
                return;

            if (requiredInputs != null && requiredInputs.Count > 0)
            {
                foreach (string requiredInput in requiredInputs)
                {
                    if (string.IsNullOrEmpty(requiredInput) || tensors.ContainsKey(requiredInput))
                        continue;

                    if (TryResolveCloudMetric(requiredInput, out float metricValue))
                    {
                        tensors[requiredInput] = CreateScalarTensor(metricValue);
                    }
                    else
                    {
                        Debug.LogWarning($"[NX10] Cloud metric '{requiredInput}' not found in session; defaulting to 0.");
                        tensors[requiredInput] = CreateScalarTensor(0f);
                    }
                }
            }
            else if (currentSession.Metrics != null && currentSession.Metrics.Count > 0)
            {
                foreach (var kvp in currentSession.Metrics)
                {
                    if (string.IsNullOrEmpty(kvp.Key) || _aliasedCloudMetricKeys.Contains(kvp.Key))
                        continue;

                    string tensorName = kvp.Key.IndexOf('-') >= 0 ? kvp.Key.Replace('-', '_') : kvp.Key;
                    if (!tensors.ContainsKey(tensorName))
                    {
                        tensors[tensorName] = CreateScalarTensor(kvp.Value);
                    }
                }
            }
        }

        private bool TryResolveCloudMetric(string inputName, out float value)
        {
            if (currentSession != null && !string.IsNullOrEmpty(inputName))
            {
                if (currentSession.TryGetMetric(inputName, out value))
                    return true;

                if (inputName.IndexOf('_') >= 0 &&
                    currentSession.TryGetMetric(inputName.Replace('_', '-'), out value))
                {
                    return true;
                }

                if (inputName.IndexOf('-') >= 0 &&
                    currentSession.TryGetMetric(inputName.Replace('-', '_'), out value))
                {
                    return true;
                }
            }

            value = 0f;
            return false;
        }

        private static Tensor<float> CreateScalarTensor(float value)
        {
            return new Tensor<float>(new TensorShape(1), new float[1] { value });
        }

        private static bool ShouldIncludeInput(ISet<string> requiredInputs, string inputName)
        {
            return requiredInputs == null || requiredInputs.Count == 0 || requiredInputs.Contains(inputName);
        }

        internal Dictionary<string, float[]> CaptureTensorArraysForTesting(double snapshotMs = 0.0, ISet<string> requiredInputs = null)
        {
            Dictionary<string, Tensor> tensors = BuildInputTensors(snapshotMs, requiredInputs);
            var snapshot = new Dictionary<string, float[]>(tensors.Count);

            try
            {
                foreach (var kvp in tensors)
                {
                    if (kvp.Value is Tensor<float> floatTensor)
                    {
                        snapshot[kvp.Key] = floatTensor.DownloadToArray();
                    }
                }
            }
            finally
            {
                foreach (var tensor in tensors.Values)
                {
                    tensor?.Dispose();
                }
            }

            return snapshot;
        }

        private Tensor<float> GetHistoricalMedianEventAddPerMinTensor()
        {
            float value = currentSession != null ? currentSession.GetMetric(historicalMedianEventAddPerMinKey) : 0f;
            float[] tensorArray = new float[1]
            {
                value
            };

            return new Tensor<float>(new TensorShape(1), tensorArray);
        }

        private Tensor<float> GetHistoricalMedianActiveSecondsTensor()
        {
            float value = currentSession != null ? currentSession.GetMetric(historicalMedianActiveSecondsKey) : 0f;
            float[] tensorArray = new float[1]
            {
                value
            };

            return new Tensor<float>(new TensorShape(1), tensorArray);
        }

        private Tensor<float> GetPriorInterstitialTensor()
        {
            float priorInterstitialCount = currentSession != null ? currentSession.GetMetric(interstitalCountKey) : 0f;
            float[] tensorArray = new float[1]
            {
                priorInterstitialCount
            };

            return new Tensor<float>(new TensorShape(1), tensorArray);
        }

        private Tensor<float> GetPriorInterstitialQuitTensor()
        {
            float priorInterstitialQuitCount = currentSession != null ? currentSession.GetMetric(interstitalQuitCountKey) : 0f;
            float[] tensorArray = new float[1]
            {
                priorInterstitialQuitCount
            };

            return new Tensor<float>(new TensorShape(1), tensorArray);
        }

        private Tensor<float> GetPriorSessionsTensor()
        {
            float priorSessionsCount = currentSession != null ? currentSession.GetMetric(completedSessionCountKey) : 0f;
            float[] tensorArray = new float[1]
            {
                priorSessionsCount
            };

            return new Tensor<float>(new TensorShape(1), tensorArray);
        }

        internal int GetCurrentSessionEventAddPriorCount()
        {
            return inferenceWindow != null
                ? inferenceWindow.eventAddCount
                : (_telemetryManager != null ? _telemetryManager.SessionEventAddCount : 0);
        }

        internal int ComputeRecent60sEventAddCount(DateTime nowUtc)
        {
            double elapsedSessionSeconds = (nowUtc - sessionStartTime).TotalSeconds;
            if (elapsedSessionSeconds < NX10TelemetryManager.RecentEventAddWindowSeconds)
            {
                return GetCurrentSessionEventAddPriorCount();
            }

            return _telemetryManager != null
                ? _telemetryManager.GetRecentEventAddCount(nowUtc, NX10TelemetryManager.RecentEventAddWindowSeconds)
                : 0;
        }

        private Tensor<float> GetCurrentSessionEventAddPriorCountTensor()
        {
            float currentSessionEventAddPriorCount = GetCurrentSessionEventAddPriorCount();

            float[] tensorArray = new float[1]
            {
                currentSessionEventAddPriorCount
            };

            return new Tensor<float>(new TensorShape(1), tensorArray);
        }

        private Tensor<float> GetRecent60sEventAddCountTensor(DateTime nowUtc)
        {
            float recent60sEventAddCount = ComputeRecent60sEventAddCount(nowUtc);

            float[] tensorArray = new float[1]
            {
                recent60sEventAddCount
            };

            return new Tensor<float>(new TensorShape(1), tensorArray);
        }

        private Tensor<float> GetCurrentSessionIapConvertedPriorTensor()
        {
            float count = _telemetryManager != null ? _telemetryManager.SessionIapConvertedCount : 0;
            return CreateScalarTensor(count);
        }

        private Tensor<float> GetCurrentSessionSoftCurrencySpendPriorTensor()
        {
            float count = _telemetryManager != null ? _telemetryManager.SessionSoftCurrencySpendCount : 0;
            return CreateScalarTensor(count);
        }

        private Tensor<float> GetTimeSincePrevIntTensor(DateTime nowUtc)
        {
            DateTime? lastInterstitial = inferenceWindow != null
                ? inferenceWindow.timeOfLastInterstitial
                : _telemetryManager?.TimeOfLastInterstitial;

            if (lastInterstitial != null)
            {
                TimeSpan spanSinceLastInt = nowUtc - lastInterstitial.Value;
                float[] tensorArray = new float[1]
                {
                    Mathf.Max(0f, (float)spanSinceLastInt.TotalSeconds)
                };

                return new Tensor<float>(new TensorShape(1), tensorArray);
            }

            float[] fallbackArray = new float[1];
            fallbackArray[0] = -1;
            return new Tensor<float>(new TensorShape(1), fallbackArray);
        }

        private Tensor<float> GetSessionTimeSecondsTensor(DateTime nowUtc)
        {
            TimeSpan sessionSpan = nowUtc - sessionStartTime;
            float[] tensorArray = new float[1]
            {
                Mathf.Max(0f, (float)sessionSpan.TotalSeconds)
            };

            return new Tensor<float>(new TensorShape(1), tensorArray);
        }

        private Tensor<float> GetIsIosTensor()
        {
            float isIos = 0.0f;
#if UNITY_IOS
            isIos = 1.0f;
#endif

            float[] tensorArray = new float[1]
            {
                isIos
            };

            return new Tensor<float>(new TensorShape(1), tensorArray);
        }

        private Tensor<float> GetAccelTensor(double snapshotMs)
        {
            float[] flatAccel = inferenceWindow != null
                ? inferenceWindow.BuildAccelTensorData(snapshotMs)
                : new float[5];

            return new Tensor<float>(new TensorShape(flatAccel.Length), flatAccel);
        }

        private Tensor<float> GetGyroTensor(double snapshotMs)
        {
            float[] flatGyro = inferenceWindow != null
                ? inferenceWindow.BuildGyroTensorData(snapshotMs)
                : new float[5];

            return new Tensor<float>(new TensorShape(flatGyro.Length), flatGyro);
        }

        private Tensor<float> GetMagTensor(double snapshotMs)
        {
            float[] flatMag = inferenceWindow != null
                ? inferenceWindow.BuildMagTensorData(snapshotMs)
                : new float[5];

            return new Tensor<float>(new TensorShape(flatMag.Length), flatMag);
        }

        private Tensor<float> GetTouchTensor(double snapshotMs)
        {
            float[] flatTouch = inferenceWindow != null
                ? inferenceWindow.BuildTouchTensorData(snapshotMs)
                : new float[7];

            return new Tensor<float>(new TensorShape(flatTouch.Length), flatTouch);
        }

        /// <summary>
        /// Clears local disk cache for this service's cache directory.
        /// </summary>
        public void ClearModelCache()
        {
            Service?.ClearCache();
            Debug.Log("[NX10] Model cache directory cleared.", this);
        }

        private void OnDestroy()
        {
            _cts?.Cancel();
            _cts?.Dispose();
            _cts = null;

            Service?.Dispose();
        }

        private void LogInferenceInputsToFile(Dictionary<string, Tensor> tensors)
        {
            try
            {
                string logDirectory = Path.Combine(Application.persistentDataPath, "InferenceLogs");
                if (!Directory.Exists(logDirectory))
                {
                    Directory.CreateDirectory(logDirectory);
                }

                string filePath = Path.Combine(logDirectory, $"inference_inputs_{DateTime.UtcNow:yyyy-MM-dd}.txt");

                var sb = new StringBuilder();
                sb.AppendLine($"==================================================");
                sb.AppendLine($"Timestamp (UTC): {DateTime.UtcNow:yyyy-MM-dd HH:mm:ss.fff}");
                sb.AppendLine($"Frame Count: {Time.frameCount}");
                sb.AppendLine($"--------------------------------------------------");

                foreach (var kvp in tensors)
                {
                    string tensorName = kvp.Key;
                    Tensor tensor = kvp.Value;

                    if (tensor is Tensor<float> floatTensor)
                    {
                        float[] values = floatTensor.DownloadToArray();
                        sb.AppendLine($"Input: {tensorName} | Shape: {tensor.shape} | Count: {values.Length}");
                        sb.AppendLine($"Values: [{string.Join(", ", values)}]");
                    }
                    else
                    {
                        sb.AppendLine($"Input: {tensorName} | Shape: {tensor?.shape.ToString() ?? "null"} (Non-float or null tensor)");
                    }
                    sb.AppendLine();
                }

                sb.AppendLine(); 

                File.AppendAllText(filePath, sb.ToString());
            }
            catch (Exception ex)
            {
                Debug.LogError($"[NX10] Failed to write inference inputs to file: {ex.Message}");
            }
        }
    }
}