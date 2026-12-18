using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using UnityEngine;

#if ENABLE_INPUT_SYSTEM
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.EnhancedTouch;
using UnityEngine.UI;
using Gyroscope = UnityEngine.InputSystem.Gyroscope;
#endif

[assembly: InternalsVisibleTo("NX10.Tests")]

namespace NX10Legacy
{
    internal static class NX10SystemClock
    {
        private static Func<DateTime> _utcNowOverride;

        public static DateTime UtcNow => _utcNowOverride != null ? _utcNowOverride() : DateTime.UtcNow;

        internal static void SetUtcNowForTesting(Func<DateTime> utcNowProvider)
        {
            _utcNowOverride = utcNowProvider;
        }
    }

    public class NX10TelemetryManager : MonoBehaviour
    {
        public const double MacroFeatureInactivityThresholdSeconds = 300.0;
        public const double RecentEventAddWindowSeconds = 60.0;

        private static readonly HashSet<string> _hardCurrencyNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            NX10SchemaKeys.HardCurrencies.Gold,
            NX10SchemaKeys.HardCurrencies.Diamonds,
            NX10SchemaKeys.HardCurrencies.Gems,
            NX10SchemaKeys.HardCurrencies.Rubies,
        };

        public NativeGyro nativeGyro { get; private set; }
        public NativeScale nativeScale { get; private set; }
        public NativeAccelerometer nativeAccelerometer { get; private set; }
        public NativeMagnetometer nativeMagnetometer { get; private set; }
        public NativeTouch nativeTouch { get; private set; }

        private bool canCollectTelemetryData;
        private bool isRunning;
        private bool isPaused;
        private NX10TelemetryCollectionWindow currentCollectionWindow;
        private NX10TelemetryInferenceWindow currentInferenceWindow;
        private readonly List<Coroutine> activeWorkerCoroutines = new List<Coroutine>();
        private float timer = 0.0f;

        public int SessionEventAddCount { get; private set; }
        public int SessionIapConvertedCount { get; private set; }
        public int SessionSoftCurrencySpendCount { get; private set; }
        public DateTime? TimeOfLastInterstitial { get; private set; }
        public DateTime? LastTelemetryActiveUtc => _lastTelemetryActiveUtc;

        private readonly Queue<DateTime> _eventAddTimestampsUtc = new Queue<DateTime>();
        private readonly List<NX10TouchSampleInput> _touchSampleBuffer = new List<NX10TouchSampleInput>(8);
        private NX10TouchKinematicsTracker _touchKinematics;
        private NX10LunaGateTracker _lunaGate;
        private DateTime? _lastTelemetryActiveUtc;
        private bool _pauseManagedExternally;

        internal Action onInactivityThresholdExceeded;

        public Action<string, double, List<IInputEvent>> sendTelemetryDataRequest;

        public int? gyroHZ;
        public int? accelerometerHZ;
        public int? touchHZ;
        public int? magnetometerHZ;
        public int? acquisitionWindowSize;
        public float? screenBrightnessDelta;
        public bool? compressTelemetry;

        private float lastRecordedBrightness = -1f;
        private string lastRecordedOrientation = null;

        private float dpi;

        private bool canCollectGyro => gyroHZ != null;
        private bool canCollectAccelerometer => accelerometerHZ != null;
        private bool canCollectTouch => touchHZ != null;
        private bool canOpenWindow => acquisitionWindowSize != null;
        private bool canCollectMagnetometer => magnetometerHZ != null;

        //these are used by debugmanager
        public bool CanCollectTelemetryData => canCollectTelemetryData;
        public NX10TelemetryCollectionWindow CurrentCollectionWindow => currentCollectionWindow;
        public NX10TelemetryInferenceWindow CurrentInferenceWindow => currentInferenceWindow;
        public float Timer => timer;
        public int? TouchHz => touchHZ;
        public int? AcquisitionWindowSize => acquisitionWindowSize;
        public float Dpi => dpi;

        private void Awake()
        {
            lastRecordedBrightness = -1;
            lastRecordedOrientation = null;

            nativeGyro = GetComponent<NativeGyro>();
            nativeAccelerometer = GetComponent<NativeAccelerometer>();
            nativeMagnetometer = GetComponent<NativeMagnetometer>();
            nativeScale = GetComponent<NativeScale>();
            nativeTouch = GetComponent<NativeTouch>();

            string baselinePath = Path.Combine(Application.persistentDataPath, "TouchKinematics", "baseline_v1.json");
            _touchKinematics = new NX10TouchKinematicsTracker(baselinePath);
            MakeLunaGate();

#if ENABLE_INPUT_SYSTEM
            if (Gyroscope.current != null)
                InputSystem.EnableDevice(Gyroscope.current);

            if (Accelerometer.current != null)
                InputSystem.EnableDevice(Accelerometer.current);

            if (MagneticFieldSensor.current != null) 
                InputSystem.EnableDevice(MagneticFieldSensor.current);

            EnhancedTouchSupport.Enable();

#elif ENABLE_LEGACY_INPUT_MANAGER

            if (SystemInfo.supportsGyroscope)
                Input.gyro.enabled = true;

            Input.compass.enabled = true;
#endif
        }

        private void OnEnable()
        {
            isRunning = true;

            if (canCollectTelemetryData && !isPaused)
            {
                StartSensorWorkers();
            }

#if UNITY_EDITOR && ENABLE_INPUT_SYSTEM

            TouchSimulation.Enable();
#endif
        }

        private void OnDisable()
        {
            isRunning = false;
            StopSensorWorkers();
        }

        private void OnDestroy()
        {
            _touchKinematics?.SaveBaseline();
            SaveLunaGate();
            StopSensorWorkers();
        }

        internal void SetPauseManagedExternally(bool managedExternally)
        {
            _pauseManagedExternally = managedExternally;
        }

        private void OnApplicationPause(bool pauseStatus)
        {
            if (_pauseManagedExternally)
                return;

            HandleApplicationPause(pauseStatus);
        }

        public void HandleApplicationPause(bool pauseStatus)
        {
            if (pauseStatus == isPaused)
                return;

            isPaused = pauseStatus;

            if (!canCollectTelemetryData)
            {
                return;
            }

            if (pauseStatus)
            {
                _touchKinematics?.ClearActiveGestures();
                _touchKinematics?.SaveBaseline();
                PauseLunaGate();
                StopSensorWorkers();
                EndTelemetryCollectionWindow();
                _lastTelemetryActiveUtc = NX10SystemClock.UtcNow;
            }
            else if (isRunning)
            {
                _lastTelemetryActiveUtc = NX10SystemClock.UtcNow;
                StartTelemetryCollectionWindow();
                StartSensorWorkers();
            }
        }

        private void Update()
        {
            if (!canCollectTelemetryData || isPaused)
                return;

            if (HasExceededInactivityThreshold())
            {
                onInactivityThresholdExceeded?.Invoke();
            }

            DateTime nowUtc = NX10SystemClock.UtcNow;
            _lastTelemetryActiveUtc = nowUtc;
            PruneExpiredEventAddTimestamps(nowUtc);
            _touchKinematics?.AdvanceActiveTime(Math.Min(Time.unscaledDeltaTime, 1.0f));

            UpdateTelemetryCollectionWindow();

            if (currentCollectionWindow != null)
            {
                CheckAndCollectBrightnessData();
                CheckAndCollectOrientationData();
            }

            if (currentInferenceWindow != null)
            {
                currentInferenceWindow.PruneOldEvents();
            }
        }

        public void SetTelemetryVariables(int? gyroHz, int? accelerometerHz, int? touchHz, int? magnetometerHz, float? screenBrightnessDelta, int? acquisitionWindowSize, bool? compressTelemetry, float dpi)
        {
            this.gyroHZ = gyroHz;
            this.accelerometerHZ = accelerometerHz;
            this.touchHZ = touchHz;
            this.magnetometerHZ = magnetometerHz;
            this.screenBrightnessDelta = screenBrightnessDelta;
            this.acquisitionWindowSize = acquisitionWindowSize;
            this.compressTelemetry = compressTelemetry;

            this.dpi = dpi;

            nativeTouch.Initialise(nativeScale, dpi);
        }

        private IEnumerator CollectionWorker(float frequency, System.Action collectionMethod)
        {
            float interval = 1f / frequency;
            var wait = new WaitForSecondsRealtime(interval);

            while (isRunning)
            {
                if (canCollectTelemetryData && !isPaused && currentCollectionWindow != null)
                {
                    collectionMethod.Invoke();
                }
                yield return wait;
            }
        }

        private void UpdateTelemetryCollectionWindow()
        {
            if (!canOpenWindow)
                return;

            if (!canCollectTelemetryData || currentCollectionWindow == null)
                return;

            timer += Time.deltaTime;

            if (timer > acquisitionWindowSize.Value)
            {
                StartTelemetryCollectionWindow();
            }
        }

        private void CheckAndCollectBrightnessData()
        {
            float currentBrightness = Screen.brightness;

            if (currentBrightness < 0f) currentBrightness = 0.5f;

            if (lastRecordedBrightness < 0f || Mathf.Abs(currentBrightness - lastRecordedBrightness) >= screenBrightnessDelta)
            {
                double offset = Math.Round(currentCollectionWindow.Offset().TotalMilliseconds, 3, MidpointRounding.AwayFromZero);

                currentCollectionWindow.inputEvents.Add(new BrightnessEvent
                {
                    timestampOffsetMs = offset,
                    screenBrightness = (float)Math.Round(currentBrightness, 2, MidpointRounding.AwayFromZero)
                });

                lastRecordedBrightness = currentBrightness;
            }
        }

        private void CheckAndCollectOrientationData()
        {
            DeviceOrientation physicalOrientation = Input.deviceOrientation;
            string currentOrientation = MapDeviceOrientation(physicalOrientation);

            if (lastRecordedOrientation == null || lastRecordedOrientation != currentOrientation)
            {
                double offset = Math.Round(currentCollectionWindow.Offset().TotalMilliseconds, 3, MidpointRounding.AwayFromZero);

                currentCollectionWindow.inputEvents.Add(new OrientationEvent
                {
                    timestampOffsetMs = offset,
                    screenOrientation = currentOrientation
                });

                lastRecordedOrientation = currentOrientation;
            }
        }

        private string MapDeviceOrientation(DeviceOrientation orientation)
        {
            switch (orientation)
            {
                case DeviceOrientation.Portrait:
                    return "vertical-up";
                case DeviceOrientation.PortraitUpsideDown:
                    return "vertical-down";
                case DeviceOrientation.LandscapeLeft:
                    return "horizontal-down"; 
                case DeviceOrientation.LandscapeRight:
                    return "horizontal-up";   
                default:
                    return "vertical-up";
            }
        }

        public void OnSessionStarted()
        {
            SessionEventAddCount = 0;
            SessionIapConvertedCount = 0;
            SessionSoftCurrencySpendCount = 0;
            TimeOfLastInterstitial = null;
            _eventAddTimestampsUtc.Clear();
            _touchKinematics?.ResetSessionState();
            ResetLunaGateSession();
            _lastTelemetryActiveUtc = NX10SystemClock.UtcNow;
        }

        public bool HasExceededInactivityThreshold()
        {
            if (!_lastTelemetryActiveUtc.HasValue)
                return false;

            return (NX10SystemClock.UtcNow - _lastTelemetryActiveUtc.Value).TotalSeconds > MacroFeatureInactivityThresholdSeconds;
        }

        public void ResetDeploymentSessionFeatures()
        {
            SessionEventAddCount = 0;
            SessionIapConvertedCount = 0;
            SessionSoftCurrencySpendCount = 0;
            TimeOfLastInterstitial = null;
            _eventAddTimestampsUtc.Clear();
            _touchKinematics?.ResetSessionState();
            ResetLunaGateSession();
            _lastTelemetryActiveUtc = NX10SystemClock.UtcNow;

            if (currentInferenceWindow != null)
            {
                StartTelemetryInferenceWindow();
            }
        }

        public void SetTelemetryCollection(bool canCollect)
        {
            if (!NX10Manager.Instance.IsSessionValid && canCollect)
            {
                Debug.LogError("NX10 Manager not initialised, ensure it is before starting a collection window");
                return;
            }

            if (!canOpenWindow)
                return;

            bool wasCollecting = canCollectTelemetryData;
            canCollectTelemetryData = canCollect;

            if (canCollect)
            {
                _lastTelemetryActiveUtc = NX10SystemClock.UtcNow;
                StartTelemetryInferenceWindow();
                StartTelemetryCollectionWindow();
                if (!isPaused)
                {
                    StartSensorWorkers();
                }
            }
            else
            {
                _touchKinematics?.ClearActiveGestures();
                _touchKinematics?.SaveBaseline();
                PauseLunaGate();
                StopSensorWorkers();
                EndTelemetryCollectionWindow();
                EndTelemetryInferenceWindow();

                if (wasCollecting && !isPaused)
                {
                    _lastTelemetryActiveUtc = NX10SystemClock.UtcNow;
                }
            }
        }

        public void RecordEvent(string eventName, Dictionary<string, object> eventData, string outcome = null)
        {
            if (!string.IsNullOrEmpty(eventName))
            {
                DateTime nowUtc = NX10SystemClock.UtcNow;

                if (eventName == NX10SchemaKeys.Events.AdStarted &&
                    eventData != null &&
                    eventData.TryGetValue(NX10SchemaKeys.Metadata.Type, out object type) &&
                    type != null &&
                    string.Equals(type.ToString(), NX10SchemaKeys.AdTypes.Interstitial, StringComparison.OrdinalIgnoreCase))
                {
                    TimeOfLastInterstitial = nowUtc;
                }

                if (string.Equals(eventName, NX10SchemaKeys.Events.InAppPurchase, StringComparison.Ordinal) &&
                    string.Equals(outcome, nameof(NX10Manager.Outcome.Converted), StringComparison.OrdinalIgnoreCase))
                {
                    SessionIapConvertedCount++;
                }
                else if (string.Equals(eventName, NX10SchemaKeys.Events.VirtualCurrencySpent, StringComparison.Ordinal) &&
                         !IsHardCurrencyEvent(eventData))
                {
                    SessionSoftCurrencySpendCount++;
                }

                SessionEventAddCount++;
                PruneExpiredEventAddTimestamps(nowUtc);
                _eventAddTimestampsUtc.Enqueue(nowUtc);
            }

            currentInferenceWindow?.RecordEvent(eventName, eventData);
        }

        internal static bool IsHardCurrencyEvent(Dictionary<string, object> eventData)
        {
            if (eventData == null || eventData.Count == 0)
                return false;

            if (TryGetMetadataValueIgnoreCase(eventData, NX10SchemaKeys.Metadata.IsHardCurrency, out object explicitFlag) &&
                explicitFlag != null)
            {
                if (explicitFlag is bool boolFlag)
                    return boolFlag;
                if (explicitFlag is string strFlag && bool.TryParse(strFlag.Trim(), out bool parsedBool))
                    return parsedBool;
                if (explicitFlag is sbyte || explicitFlag is byte || explicitFlag is short ||
                    explicitFlag is ushort || explicitFlag is int || explicitFlag is uint ||
                    explicitFlag is long || explicitFlag is ulong)
                {
                    return Convert.ToInt64(explicitFlag) != 0L;
                }
            }

            string currencyToken = null;
            if (TryGetMetadataValueIgnoreCase(eventData, NX10SchemaKeys.Metadata.Currency, out object currencyObj) &&
                currencyObj != null)
            {
                currencyToken = currencyObj.ToString()?.Trim();
            }

            if (string.IsNullOrEmpty(currencyToken) &&
                TryGetMetadataValueIgnoreCase(eventData, NX10SchemaKeys.Metadata.Type, out object typeObj) &&
                typeObj != null)
            {
                currencyToken = typeObj.ToString()?.Trim();
            }

            if (string.IsNullOrEmpty(currencyToken))
            {
                currencyToken = "soft";
            }

            return _hardCurrencyNames.Contains(currencyToken);
        }

        private static bool TryGetMetadataValueIgnoreCase(Dictionary<string, object> dict, string key, out object value)
        {
            if (dict.TryGetValue(key, out value))
                return true;

            foreach (var kvp in dict)
            {
                if (string.Equals(kvp.Key, key, StringComparison.OrdinalIgnoreCase))
                {
                    value = kvp.Value;
                    return true;
                }
            }

            value = null;
            return false;
        }

        public int GetRecentEventAddCount(DateTime nowUtc, double windowSeconds = RecentEventAddWindowSeconds)
        {
            if (windowSeconds < 0.0)
                return 0;

            PruneExpiredEventAddTimestamps(nowUtc);

            if (windowSeconds >= RecentEventAddWindowSeconds)
                return _eventAddTimestampsUtc.Count;

            int count = 0;
            foreach (DateTime timestampUtc in _eventAddTimestampsUtc)
            {
                if ((nowUtc - timestampUtc).TotalSeconds <= windowSeconds)
                {
                    count++;
                }
            }

            return count;
        }

        private void PruneExpiredEventAddTimestamps(DateTime nowUtc)
        {
            while (_eventAddTimestampsUtc.Count > 0 &&
                   (nowUtc - _eventAddTimestampsUtc.Peek()).TotalSeconds > RecentEventAddWindowSeconds)
            {
                _eventAddTimestampsUtc.Dequeue();
            }
        }

        public void RecordAttribute(string attributeKey)
        {
            currentInferenceWindow?.RecordAttribute(attributeKey);
        }

        public void RecordAttributes(IEnumerable<string> attributeKeys)
        {
            currentInferenceWindow?.RecordAttributes(attributeKeys);
        }

        private void StartTelemetryInferenceWindow()
        {
            if (currentInferenceWindow != null)
                EndTelemetryInferenceWindow();

            currentInferenceWindow = new NX10TelemetryInferenceWindow()
            {
                startTimestamp = NX10SystemClock.UtcNow,
                eventAddCount = SessionEventAddCount,
                timeOfLastInterstitial = TimeOfLastInterstitial,
            };
        }

        private void EndTelemetryInferenceWindow()
        {
            if (currentInferenceWindow == null) return;

            currentInferenceWindow.Dispose();
            currentInferenceWindow = null;
        }

        private void StartSensorWorkers()
        {
            StopSensorWorkers();

            if (canCollectGyro)
                activeWorkerCoroutines.Add(StartCoroutine(CollectionWorker(gyroHZ.Value, CollectGyroData)));

            if (canCollectAccelerometer)
                activeWorkerCoroutines.Add(StartCoroutine(CollectionWorker(accelerometerHZ.Value, CollectAccelData)));

            if (canCollectMagnetometer)
                activeWorkerCoroutines.Add(StartCoroutine(CollectionWorker(magnetometerHZ.Value, CollectMagData)));

            if (canCollectTouch)
                activeWorkerCoroutines.Add(StartCoroutine(CollectionWorker(touchHZ.Value, CollectTouchDataV2)));
        }

        private void StopSensorWorkers()
        {
            for (int i = 0; i < activeWorkerCoroutines.Count; i++)
            {
                if (activeWorkerCoroutines[i] != null)
                {
                    StopCoroutine(activeWorkerCoroutines[i]);
                }
            }
            activeWorkerCoroutines.Clear();
        }

        private void StartTelemetryCollectionWindow()
        {
            if (currentCollectionWindow != null)
                EndTelemetryCollectionWindow();

            currentCollectionWindow = new NX10TelemetryCollectionWindow()
            {
                startTimestamp = NX10SystemClock.UtcNow,
                inputEvents = new List<IInputEvent>()
            };
        }

        private void EndTelemetryCollectionWindow()
        {
            if (currentCollectionWindow == null) return;

            SendTelemetryData(currentCollectionWindow.startTimestampISO);

            currentCollectionWindow.Dispose();
            currentCollectionWindow = null;
            timer = 0;
        }

        private void SendTelemetryData(string timestamp)
        {
            if (!NX10Manager.Instance.IsSessionValid)
                return;

            if(currentCollectionWindow.inputEvents.Count >= 6)
                sendTelemetryDataRequest?.Invoke(timestamp, currentCollectionWindow.Offset().TotalMilliseconds, currentCollectionWindow.inputEvents);
        }

        private void CollectGyroData()
        {
            if (!nativeGyro.GyroSupported)
                return;

            Vector3 rotationRate = nativeGyro.GyroRotationRate;
            double offsetCollection = Math.Round(currentCollectionWindow.Offset().TotalMilliseconds, 3, MidpointRounding.AwayFromZero);

            currentCollectionWindow.inputEvents.Add(new GyroEvent
            {
                timestampOffsetMs = offsetCollection,
                x = rotationRate.x,
                y = rotationRate.y,
                z = rotationRate.z,
            });

            currentInferenceWindow?.RecordGyro(rotationRate);
            LunaGateGyro(rotationRate);
        }

        private void CollectAccelData()
        {
            if (!nativeAccelerometer.AccSupported)
                return;

            Vector3 acceleration = nativeAccelerometer.AccAcceleration;
            double offset = Math.Round(currentCollectionWindow.Offset().TotalMilliseconds, 3, MidpointRounding.AwayFromZero);

            currentCollectionWindow.inputEvents.Add(new AccelerometerEvent
            {
                timestampOffsetMs = offset,
                x = acceleration.x,
                y = acceleration.y,
                z = acceleration.z
            });

            currentInferenceWindow?.RecordAccel(acceleration);
            LunaGateAccel(acceleration);
        }

        private void CollectMagData()
        {
            if (!nativeMagnetometer.MagSupported)
                return;

            Vector3 rawMag = nativeMagnetometer.RawMag;
            double offset = Math.Round(currentCollectionWindow.Offset().TotalMilliseconds, 3, MidpointRounding.AwayFromZero);

            currentCollectionWindow.inputEvents.Add(new MagnetometerEvent
            {
                timestampOffsetMs = offset,
                x = rawMag.x,
                y = rawMag.y,
                z = rawMag.z,
            });

            currentInferenceWindow?.RecordMag(rawMag);
        }

        public NX10TouchKinematicsSnapshot GetTouchKinematicsSnapshot(DateTime nowUtc)
        {
            return _touchKinematics != null ? _touchKinematics.GetSnapshot(nowUtc) : default;
        }

        internal void SetTouchKinematicsForTesting(NX10TouchKinematicsTracker tracker)
        {
            _touchKinematics = tracker;
        }

        internal void RecordTouchKinematicsPoll(IList<NativeTouch.TouchObject> touches, DateTime nowUtc)
        {
            if (_touchKinematics == null)
                return;

            _touchSampleBuffer.Clear();
            if (touches != null)
            {
                for (int i = 0; i < touches.Count; i++)
                {
                    NativeTouch.TouchObject t = touches[i];
                    _touchSampleBuffer.Add(new NX10TouchSampleInput(t.touchId, t.touchType, t.touchRadius));
                }
            }

            _touchKinematics.ProcessTouchPoll(_touchSampleBuffer, nowUtc);
        }

        private void CollectTouchDataV2()
        {
            List<NativeTouch.TouchObject> touches = nativeTouch.Touches;
            if (_touchKinematics != null && (touches.Count > 0 || _touchKinematics.HasActiveTouches))
            {
                RecordTouchKinematicsPoll(touches, NX10SystemClock.UtcNow);
            }

            if (touches.Count == 0)
                return;

            double offset = Math.Round(currentCollectionWindow.Offset().TotalMilliseconds, 3, MidpointRounding.AwayFromZero);

            for (int i = 0; i < touches.Count; i++)
            {
                NativeTouch.TouchObject touchObject = touches[i];
                currentCollectionWindow.inputEvents.Add(new TouchInputEventV2
                {
                    timestampOffsetMs = offset,
                    touchId = touchObject.touchId,
                    touchType = touchObject.touchType,
                    touchObject = null,
                    xMm = touchObject.x,
                    yMm = touchObject.y,
                    touchRadiusMm = touchObject.touchRadius
                });
            }

            currentInferenceWindow?.RecordTouches(touches);
        }

        private static double LunaGateNow()
        {
            return System.Diagnostics.Stopwatch.GetTimestamp() / (double)System.Diagnostics.Stopwatch.Frequency;
        }

        private void MakeLunaGate()
        {
            try
            {
                string path = Path.Combine(Application.persistentDataPath, "LunaGate", "baseline_v1.json");
                _lunaGate = new NX10LunaGateTracker(path, nativeGyro != null && nativeGyro.GyroSupported);
            }
            catch
            {
                _lunaGate = null;
            }
        }

        internal void SetLunaGateForTesting(NX10LunaGateTracker tracker)
        {
            _lunaGate = tracker;
        }

        // Nothing that the gate's tracker throws may reach a caller: a tracker that threw is dropped, and reads as not ready.
        internal NX10LunaReading ReadLunaGate()
        {
            try
            {
                if (_lunaGate != null)
                    return _lunaGate.Read(LunaGateNow());
            }
            catch
            {
                _lunaGate = null;
            }

            return NX10LunaReading.NotReady(NX10LunaGate.WhyError);
        }

        internal void ResetLunaGateBaseline()
        {
            if (_lunaGate == null)
            {
                MakeLunaGate();
            }

            try { _lunaGate?.ResetBaseline(); } catch { _lunaGate = null; }
        }

        private void LunaGateAccel(Vector3 sample)
        {
            try { _lunaGate?.AddAccel(LunaGateNow(), sample.x, sample.y, sample.z); } catch { _lunaGate = null; }
        }

        private void LunaGateGyro(Vector3 sample)
        {
            try { _lunaGate?.AddGyro(LunaGateNow(), sample.x, sample.y, sample.z); } catch { _lunaGate = null; }
        }

        private void SaveLunaGate()
        {
            try { _lunaGate?.SaveBaseline(); } catch { _lunaGate = null; }
        }

        private void PauseLunaGate()
        {
            try { _lunaGate?.OnPause(); } catch { _lunaGate = null; }
        }

        private void ResetLunaGateSession()
        {
            try { _lunaGate?.ResetSessionState(); } catch { _lunaGate = null; }
        }
    }
}