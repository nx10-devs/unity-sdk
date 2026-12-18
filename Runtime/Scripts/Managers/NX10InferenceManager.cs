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

namespace NX10Legacy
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

        private readonly List<NX10InferenceInputSummary> _lastUsedInputs = new List<NX10InferenceInputSummary>();
        public IReadOnlyList<NX10InferenceInputSummary> LastUsedInputs => _lastUsedInputs;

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
                _lastUsedInputs.Clear();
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

            var preparedSummaries = new Dictionary<string, NX10InferenceInputSummary>(16, StringComparer.Ordinal);
            Dictionary<string, Tensor> tensors = BuildInputTensors(snapshotMs, Service?.ModelInputNameSet, preparedSummaries);

            //LogInferenceInputsToFile(tensors);

            _activeInferenceRoutine = StartCoroutine(
                Service.Predict(
                    results =>
                    {
                        _activeInferenceRoutine = null;
                        RecordLastUsedInputs(preparedSummaries);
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

        private void RecordLastUsedInputs(Dictionary<string, NX10InferenceInputSummary> preparedSummaries)
        {
            _lastUsedInputs.Clear();
            if (preparedSummaries == null || preparedSummaries.Count == 0)
                return;

            IReadOnlyList<string> boundNames = Service?.LastBoundInputNames;
            if (boundNames != null && boundNames.Count > 0)
            {
                for (int i = 0; i < boundNames.Count; i++)
                {
                    string name = boundNames[i];
                    if (preparedSummaries.TryGetValue(name, out NX10InferenceInputSummary summary))
                    {
                        _lastUsedInputs.Add(summary);
                    }
                }
            }
            else
            {
                foreach (var kvp in preparedSummaries)
                {
                    _lastUsedInputs.Add(kvp.Value);
                }
            }
        }

        internal void ClearLastUsedInputs()
        {
            _lastUsedInputs.Clear();
        }

        internal Dictionary<string, Tensor> BuildInputTensors(
            double snapshotMs,
            ISet<string> requiredInputs = null,
            Dictionary<string, NX10InferenceInputSummary> summaries = null)
        {
            DateTime nowUtc = NX10SystemClock.UtcNow;
            var tensors = new Dictionary<string, Tensor>(16);

            if (ShouldIncludeInput(requiredInputs, "acc_raw"))
                AddArrayTensor(tensors, summaries, "acc_raw", GetAccelArray(snapshotMs));
            if (ShouldIncludeInput(requiredInputs, "gyro_raw"))
                AddArrayTensor(tensors, summaries, "gyro_raw", GetGyroArray(snapshotMs));
            if (ShouldIncludeInput(requiredInputs, "touch_raw"))
                AddArrayTensor(tensors, summaries, "touch_raw", GetTouchArray(snapshotMs));
            if (ShouldIncludeInput(requiredInputs, "mag_raw"))
                AddArrayTensor(tensors, summaries, "mag_raw", GetMagArray(snapshotMs));
            if (ShouldIncludeInput(requiredInputs, "prior_interstitial_count"))
                AddScalarTensor(tensors, summaries, "prior_interstitial_count", GetPriorInterstitialValue());
            if (ShouldIncludeInput(requiredInputs, "prior_interstitial_quit_count"))
                AddScalarTensor(tensors, summaries, "prior_interstitial_quit_count", GetPriorInterstitialQuitValue());
            if (ShouldIncludeInput(requiredInputs, "prior_sessions_count"))
                AddScalarTensor(tensors, summaries, "prior_sessions_count", GetPriorSessionsValue());
            if (ShouldIncludeInput(requiredInputs, "historical_median_active_seconds"))
                AddScalarTensor(tensors, summaries, "historical_median_active_seconds", GetHistoricalMedianActiveSecondsValue());
            if (ShouldIncludeInput(requiredInputs, "seconds_since_previous_interstitial"))
                AddScalarTensor(tensors, summaries, "seconds_since_previous_interstitial", GetTimeSincePrevIntValue(nowUtc));
            if (ShouldIncludeInput(requiredInputs, "current_session_event_add_prior_count"))
                AddScalarTensor(tensors, summaries, "current_session_event_add_prior_count", GetCurrentSessionEventAddPriorCount());
            if (ShouldIncludeInput(requiredInputs, "recent_60s_event_add_count"))
                AddScalarTensor(tensors, summaries, "recent_60s_event_add_count", ComputeRecent60sEventAddCount(nowUtc));
            if (ShouldIncludeInput(requiredInputs, "curr_session_iap_converted_prior"))
                AddScalarTensor(tensors, summaries, "curr_session_iap_converted_prior", GetCurrentSessionIapConvertedPriorValue());
            if (ShouldIncludeInput(requiredInputs, "curr_session_soft_currency_spend_prior"))
                AddScalarTensor(tensors, summaries, "curr_session_soft_currency_spend_prior", GetCurrentSessionSoftCurrencySpendPriorValue());
            if (ShouldIncludeInput(requiredInputs, "elapsed_session_seconds"))
                AddScalarTensor(tensors, summaries, "elapsed_session_seconds", GetSessionTimeSecondsValue(nowUtc));
            if (ShouldIncludeInput(requiredInputs, "historical_median_event_add_per_active_minute"))
                AddScalarTensor(tensors, summaries, "historical_median_event_add_per_active_minute", GetHistoricalMedianEventAddPerMinValue());
            if (ShouldIncludeInput(requiredInputs, "is_ios"))
                AddScalarTensor(tensors, summaries, "is_ios", GetIsIosValue());

            bool needTouchEma = ShouldIncludeInput(requiredInputs, "touch_ema_10s");
            bool needZDur = ShouldIncludeInput(requiredInputs, "z_dur_ema_15s");
            bool needHasZDur = ShouldIncludeInput(requiredInputs, "has_z_dur_ema_15s");
            bool needZRad = ShouldIncludeInput(requiredInputs, "z_rad_ema_15s");
            bool needHasZRad = ShouldIncludeInput(requiredInputs, "has_z_rad_ema_15s");

            if (needTouchEma || needZDur || needHasZDur || needZRad || needHasZRad)
            {
                NX10TouchKinematicsSnapshot touchSnap = _telemetryManager != null
                    ? _telemetryManager.GetTouchKinematicsSnapshot(nowUtc)
                    : default;

                if (needTouchEma)
                    AddScalarTensor(tensors, summaries, "touch_ema_10s", touchSnap.TouchEma10s);
                if (needZDur)
                    AddScalarTensor(tensors, summaries, "z_dur_ema_15s", touchSnap.ZDurEma15s);
                if (needHasZDur)
                    AddScalarTensor(tensors, summaries, "has_z_dur_ema_15s", touchSnap.HasZDurEma15s);
                if (needZRad)
                    AddScalarTensor(tensors, summaries, "z_rad_ema_15s", touchSnap.ZRadEma15s);
                if (needHasZRad)
                    AddScalarTensor(tensors, summaries, "has_z_rad_ema_15s", touchSnap.HasZRadEma15s);
            }

            PopulateDynamicCloudMetricTensors(tensors, requiredInputs, summaries);

            return tensors;
        }

        private static void AddScalarTensor(
            Dictionary<string, Tensor> tensors,
            Dictionary<string, NX10InferenceInputSummary> summaries,
            string name,
            float value)
        {
            tensors[name] = CreateScalarTensor(value);
            if (summaries != null)
            {
                summaries[name] = new NX10InferenceInputSummary(name, 1, value);
            }
        }

        private static void AddArrayTensor(
            Dictionary<string, Tensor> tensors,
            Dictionary<string, NX10InferenceInputSummary> summaries,
            string name,
            float[] values)
        {
            tensors[name] = new Tensor<float>(new TensorShape(values.Length), values);
            if (summaries != null)
            {
                float? scalar = values.Length == 1 ? (float?)values[0] : null;
                summaries[name] = new NX10InferenceInputSummary(name, values.Length, scalar);
            }
        }

        private void PopulateDynamicCloudMetricTensors(
            Dictionary<string, Tensor> tensors,
            ISet<string> requiredInputs,
            Dictionary<string, NX10InferenceInputSummary> summaries = null)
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
                        AddScalarTensor(tensors, summaries, requiredInput, metricValue);
                    }
                    else
                    {
                        Debug.LogWarning($"[NX10] Cloud metric '{requiredInput}' not found in session; defaulting to 0.");
                        AddScalarTensor(tensors, summaries, requiredInput, 0f);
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
                        AddScalarTensor(tensors, summaries, tensorName, kvp.Value);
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

        private float GetHistoricalMedianEventAddPerMinValue() =>
            currentSession != null ? currentSession.GetMetric(historicalMedianEventAddPerMinKey) : 0f;

        private float GetHistoricalMedianActiveSecondsValue() =>
            currentSession != null ? currentSession.GetMetric(historicalMedianActiveSecondsKey) : 0f;

        private float GetPriorInterstitialValue() =>
            currentSession != null ? currentSession.GetMetric(interstitalCountKey) : 0f;

        private float GetPriorInterstitialQuitValue() =>
            currentSession != null ? currentSession.GetMetric(interstitalQuitCountKey) : 0f;

        private float GetPriorSessionsValue() =>
            currentSession != null ? currentSession.GetMetric(completedSessionCountKey) : 0f;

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

        private float GetCurrentSessionIapConvertedPriorValue() =>
            _telemetryManager != null ? _telemetryManager.SessionIapConvertedCount : 0f;

        private float GetCurrentSessionSoftCurrencySpendPriorValue() =>
            _telemetryManager != null ? _telemetryManager.SessionSoftCurrencySpendCount : 0f;

        private float GetTimeSincePrevIntValue(DateTime nowUtc)
        {
            DateTime? lastInterstitial = inferenceWindow != null
                ? inferenceWindow.timeOfLastInterstitial
                : _telemetryManager?.TimeOfLastInterstitial;

            if (lastInterstitial != null)
            {
                TimeSpan spanSinceLastInt = nowUtc - lastInterstitial.Value;
                return Mathf.Max(0f, (float)spanSinceLastInt.TotalSeconds);
            }

            return -1f;
        }

        private float GetSessionTimeSecondsValue(DateTime nowUtc)
        {
            TimeSpan sessionSpan = nowUtc - sessionStartTime;
            return Mathf.Max(0f, (float)sessionSpan.TotalSeconds);
        }

        internal float GetIsIosValue()
        {
#if UNITY_IOS
            return 1.0f;
#else
            return 0.0f;
#endif
        }

        private float[] GetAccelArray(double snapshotMs) =>
            inferenceWindow != null ? inferenceWindow.BuildAccelTensorData(snapshotMs) : new float[5];

        private float[] GetGyroArray(double snapshotMs) =>
            inferenceWindow != null ? inferenceWindow.BuildGyroTensorData(snapshotMs) : new float[5];

        private float[] GetMagArray(double snapshotMs) =>
            inferenceWindow != null ? inferenceWindow.BuildMagTensorData(snapshotMs) : new float[5];

        private float[] GetTouchArray(double snapshotMs) =>
            inferenceWindow != null ? inferenceWindow.BuildTouchTensorData(snapshotMs) : new float[7];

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